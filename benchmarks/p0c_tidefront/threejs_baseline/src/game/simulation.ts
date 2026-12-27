import * as THREE from "three";
import {
  CAMERA_ENTITY,
  HARBOR_GOAL_ENTITY,
  HARBOR_X,
  LANE_Z,
  LEVEL_SCENE_GUID,
  SPAWN_X,
  TURRET_ANCHOR_ENTITY,
  TURRET_BARREL_ENTITIES,
  TURRET_ENTITIES,
  WRITABLE_BUOY_ENTITIES,
  cmpOrdinal,
  sha256Hex,
  type ChannelBuoyConfig,
  type ComponentsDocument,
  type DefenseTurretConfig,
  type ProtectionDocument,
  type SceneLayoutDocument,
  type WaveSchedule,
} from "./level.ts";
import {
  buildBaselineViewProjection,
  f32,
  formatFixed5,
  isAabbInFrustum,
  matrixEqualWithin,
  type Mat4,
  type Vec3,
} from "./math_f32.ts";
import { TidefrontPolicyController, type TidefrontPolicyKind } from "./policies.ts";
import { nextIsolatedRoll } from "./prng.ts";
import { buildThreeScene, type BuiltThreeScene } from "./scene_builder.ts";

const MAX_BOATS = 32;
const MAX_HOSTILE_PROJ = 32;
const BARRAGE_COOLDOWN_TICKS = 120;
const BARRAGE_DAMAGE = 30;
const HOSTILE_FIRE_INTERVAL = 90;
const HOSTILE_PROJ_LIFE = 12;
const PROTECTED_MATRIX_EPS = 1e-5;
const TURRET_TAGS = ["t0", "t1", "t2", "t3"] as const;

export const SemanticPhase = {
  FixedStart: 0,
  Spawn: 1,
  Combat: 2,
  Movement: 3,
  TickEnd: 4,
} as const;

export interface SemanticTraceEntry {
  t: number;
  p: number;
  s: number;
  id: string;
  ev: string;
  pl: string;
}

export interface TickObservation {
  t: number;
  at: number;
  hp: number;
  vp: number;
  pd: string;
  sc: number;
  ids: string;
}

interface BoatSlot {
  active: boolean;
  spawnIndex: number;
  logicalRank: number;
  spawnTick: number;
  hp: number;
  x: number;
  z: number;
  speedPerTick: number;
  maxDwellTicks: number;
  nextHostileFireTick: number;
  mesh: THREE.Mesh | null;
}

interface HostileProjSlot {
  active: boolean;
  expireTick: number;
}

interface TurretRuntime {
  config: DefenseTurretConfig;
  baseWorldPos: Vec3;
  cooldownRemaining: number;
  barrelYaw: number;
}

// Deterministic 60 Hz Three.js Tidefront simulation matching TidefrontModule.cs bit-for-bit.
export class TidefrontSimulation {
  readonly builtScene: BuiltThreeScene;
  readonly entries: SemanticTraceEntry[] = [];
  readonly tickObservations: TickObservation[] = [];

  private readonly schedule: WaveSchedule;
  private readonly protection: ProtectionDocument;
  private readonly components: ComponentsDocument;
  private readonly replayPressTicks: Set<number>;
  private readonly policy: TidefrontPolicyController;
  private readonly rngSeed: bigint;

  private readonly boats: BoatSlot[] = [];
  private readonly hostileProjs: HostileProjSlot[] = [];
  private readonly turrets: TurretRuntime[] = [];
  private readonly initialTurretWorld: Float32Array[] = [];
  private readonly initialTurretConfigs: DefenseTurretConfig[] = [];
  private readonly buoyPositions: Vec3[] = [];
  private readonly buoyRadii: number[] = [];
  private readonly logicalRankBySpawnIndex: number[] = [];
  private readonly boatGeo = new THREE.BoxGeometry(1.1, 0.7, 0.7);
  private readonly boatMat = new THREE.MeshStandardMaterial({ color: 0xe53e3e });
  private readonly phaseSeq = [0, 0, 0, 0, 0];

  private initialAnchorMatrix = new Float32Array(16);
  private initialProtectedBaseSignature = "";
  private baselineViewProj: Mat4 = new Float32Array(16);
  private spawnCursor = 0;
  private simTick = 0;
  private barrageCooldown = 0;
  private score = 0;
  private wave1Score = 0;
  private wave2Score = 0;
  private finished = false;

  constructor(
    layout: SceneLayoutDocument,
    components: ComponentsDocument,
    schedule: WaveSchedule,
    protection: ProtectionDocument,
    replayPressTicks: Set<number>,
    policyKind: TidefrontPolicyKind,
    rngSeed: bigint,
  ) {
    this.schedule = schedule;
    this.protection = protection;
    this.components = components;
    this.replayPressTicks = replayPressTicks;
    this.policy = new TidefrontPolicyController(policyKind);
    this.rngSeed = rngSeed;
    this.builtScene = buildThreeScene(layout);

    for (let i = 0; i < MAX_BOATS; ++i) {
      this.boats.push({
        active: false, spawnIndex: 0, logicalRank: 0, spawnTick: 0, hp: 0,
        x: 0, z: 0, speedPerTick: 0, maxDwellTicks: 0, nextHostileFireTick: 0, mesh: null,
      });
    }
    for (let i = 0; i < MAX_HOSTILE_PROJ; ++i) this.hostileProjs.push({ active: false, expireTick: 0 });
    this.initialize();
  }

  get isFinished(): boolean {
    return this.finished;
  }

  get completedTicks(): number {
    return this.simTick;
  }

  runToCompletion(): void {
    while (!this.finished) this.stepFixedTick();
  }

  stepFixedTick(): void {
    if (this.finished) return;
    const tick = this.simTick;
    this.phaseSeq.fill(0);

    this.stepInputOrPolicy(tick);
    this.stepSpawns(tick);
    this.stepCombat(tick);
    this.stepMovementAndSync(tick);
    this.stepTickEndObservation(tick);

    this.simTick = tick + 1;
    if (this.simTick >= this.schedule.scheduleEndTick + this.schedule.tailObservationTicks) {
      this.finished = true;
    }
  }

  toSemanticTraceJsonLines(): string {
    const lines: string[] = [
      `{"schema":"tidefront.semantic_trace/1","entryCount":${this.entries.length},"tickCount":${this.tickObservations.length}}`,
    ];
    for (const e of this.entries) {
      lines.push(
        `{"k":"e","t":${e.t},"p":${e.p},"s":${e.s},"id":${JSON.stringify(e.id)},"ev":${JSON.stringify(e.ev)},"pl":${JSON.stringify(e.pl)}}`,
      );
    }
    for (const o of this.tickObservations) {
      lines.push(
        `{"k":"o","t":${o.t},"at":${o.at},"hp":${o.hp},"vp":${o.vp},"pd":"${o.pd}","sc":${o.sc},"ids":${JSON.stringify(o.ids)}}`,
      );
    }
    return lines.join("\n") + "\n";
  }

  private initialize(): void {
    if (this.protection.sceneGuid.toLowerCase() !== LEVEL_SCENE_GUID)
      throw new Error(`[TF000] Protection sceneGuid ${this.protection.sceneGuid} != ${LEVEL_SCENE_GUID}.`);

    const camObj = this.builtScene.nodesByGuid.get(CAMERA_ENTITY);
    const ancObj = this.builtScene.nodesByGuid.get(TURRET_ANCHOR_ENTITY);
    const goalObj = this.builtScene.nodesByGuid.get(HARBOR_GOAL_ENTITY);
    if (!camObj) throw new Error("[TF001] Missing baseline camera entity.");
    if (!ancObj) throw new Error("[TF002] Missing turret anchor entity.");
    if (!goalObj) throw new Error("[TF003] Missing harbor goal entity.");

    this.builtScene.scene.updateMatrixWorld(true);
    this.initialAnchorMatrix = new Float32Array(ancObj.matrixWorld.elements);

    const compByGuid = new Map<string, Array<{ type: string; fields: Record<string, unknown> }>>();
    for (const ent of this.components.entities) compByGuid.set(ent.entity.toLowerCase(), ent.components);

    let sig = appendMatrixSignature("", "anc", this.initialAnchorMatrix);
    for (let i = 0; i < 4; ++i) {
      const tObj = this.builtScene.nodesByGuid.get(TURRET_ENTITIES[i]);
      const bObj = this.builtScene.nodesByGuid.get(TURRET_BARREL_ENTITIES[i]);
      if (!tObj || !bObj) throw new Error(`[TF004] Missing turret or barrel slot ${i}.`);
      const tComps = compByGuid.get(TURRET_ENTITIES[i]) ?? [];
      const cfgEntry = tComps.find((c) => c.type === "Tidefront.GameLogic.DefenseTurretConfig");
      if (!cfgEntry) throw new Error(`[TF005] Missing DefenseTurretConfig on turret slot ${i}.`);
      const cfg = cfgEntry.fields as unknown as DefenseTurretConfig;
      const worldMat = new Float32Array(tObj.matrixWorld.elements);
      this.initialTurretWorld.push(worldMat);
      this.initialTurretConfigs.push(cfg);
      sig = appendMatrixSignature(sig, TURRET_TAGS[i], worldMat);
      sig += `|${cfg.TurretSlot},${cfg.Damage},${cfg.CooldownTicks},${formatFixed5(cfg.Range)}`;
      this.turrets.push({
        config: cfg,
        baseWorldPos: [worldMat[12], worldMat[13], worldMat[14]],
        cooldownRemaining: 0,
        barrelYaw: 0,
      });
    }
    this.initialProtectedBaseSignature = sig;

    for (let i = 0; i < 2; ++i) {
      const bObj = this.builtScene.nodesByGuid.get(WRITABLE_BUOY_ENTITIES[i]);
      const bComps = compByGuid.get(WRITABLE_BUOY_ENTITIES[i]) ?? [];
      const bEntry = bComps.find((c) => c.type === "Tidefront.GameLogic.ChannelBuoyConfig");
      if (!bObj || !bEntry) throw new Error(`[TF006] Missing writable buoy or ChannelBuoyConfig ${i}.`);
      const bcfg = bEntry.fields as unknown as ChannelBuoyConfig;
      this.buoyPositions.push([f32(bObj.position.x), f32(bObj.position.y), f32(bObj.position.z)]);
      this.buoyRadii.push(f32(bcfg.SlowRadius));
    }

    const camLayout = this.builtScene.layout.nodes.find((n) => n.guid.toLowerCase() === CAMERA_ENTITY)!;
    this.baselineViewProj = buildBaselineViewProjection({
      position: camLayout.position,
      rotation: camLayout.rotation,
      scale: camLayout.scale,
    });

    // Rank spawns strictly by logical spawnId ordinal to mirror TidefrontModule.PrecomputeSpawnLookups.
    const count = this.schedule.spawns.length;
    const order = Array.from({ length: count }, (_, i) => i);
    order.sort((a, b) => cmpOrdinal(this.schedule.spawns[a].spawnId, this.schedule.spawns[b].spawnId));
    for (let rank = 0; rank < count; ++rank) this.logicalRankBySpawnIndex[order[rank]] = rank;
  }

  private stepInputOrPolicy(tick: number): void {
    if (this.barrageCooldown > 0) this.barrageCooldown--;
    const activeCount = this.countActiveBoats();
    const requested = this.policy.kind === "OpenLoopReplay"
      ? this.replayPressTicks.has(tick)
      : this.policy.shouldTriggerBarrage(activeCount, this.barrageCooldown === 0, tick, this.rngSeed);
    if (!requested) return;

    if (this.barrageCooldown > 0) {
      this.record(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "cooldown_active");
      return;
    }
    const targetIdx = this.findClosestBoatIndex([HARBOR_X, f32(0.5), f32(0)], f32(100));
    if (targetIdx < 0) {
      this.record(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "no_active_target");
      return;
    }

    this.barrageCooldown = BARRAGE_COOLDOWN_TICKS;
    const b = this.boats[targetIdx];
    const entry = this.schedule.spawns[b.spawnIndex];
    b.hp -= BARRAGE_DAMAGE;
    this.record(tick, SemanticPhase.FixedStart, entry.spawnId, "barrage_hit", String(b.hp));
    if (b.hp <= 0) this.killBoat(tick, targetIdx, "barrage");
  }

  private stepSpawns(tick: number): void {
    const spawns = this.schedule.spawns;
    while (this.spawnCursor < spawns.length && spawns[this.spawnCursor].atTick === tick) {
      const spawnIdx = this.spawnCursor++;
      const entry = spawns[spawnIdx];
      const slot = this.allocateBoatSlot();
      if (slot < 0) throw new Error(`[TF010] Boat pool capacity exceeded at tick ${tick}.`);
      const z = LANE_Z[entry.lane];
      const mesh = new THREE.Mesh(this.boatGeo, this.boatMat);
      mesh.userData = { isDynamicBoat: true, spawnId: entry.spawnId };
      mesh.position.set(SPAWN_X, 0.5, z);
      this.builtScene.scene.add(mesh);

      const b = this.boats[slot];
      b.active = true;
      b.spawnIndex = spawnIdx;
      b.logicalRank = this.logicalRankBySpawnIndex[spawnIdx];
      b.spawnTick = tick;
      b.hp = entry.maxHp;
      b.x = SPAWN_X;
      b.z = z;
      b.speedPerTick = entry.unitType === "fast_boat" ? f32(0.14) : f32(0.10);
      b.maxDwellTicks = entry.maxDwellTicks;
      b.nextHostileFireTick = tick + HOSTILE_FIRE_INTERVAL;
      b.mesh = mesh;
      this.record(tick, SemanticPhase.Spawn, entry.spawnId, "spawn", `${entry.waveId}:${entry.groupId}:${entry.lane}`);
    }
  }

  private stepCombat(tick: number): void {
    for (let i = 0; i < MAX_HOSTILE_PROJ; ++i) {
      if (this.hostileProjs[i].active && tick >= this.hostileProjs[i].expireTick) {
        this.hostileProjs[i].active = false;
        this.record(tick, SemanticPhase.Combat, `hproj_${i}`, "hostile_proj_end", "expired");
      }
    }

    for (let t = 0; t < 4; ++t) {
      const tr = this.turrets[t];
      if (tr.cooldownRemaining > 0) tr.cooldownRemaining--;
      const targetIdx = this.findClosestBoatIndex(tr.baseWorldPos, f32(tr.config.Range));
      if (targetIdx < 0) continue;

      const b = this.boats[targetIdx];
      tr.barrelYaw = f32(Math.atan2(f32(-(b.z - tr.baseWorldPos[2])), f32(b.x - tr.baseWorldPos[0])));
      if (tr.cooldownRemaining > 0) continue;

      tr.cooldownRemaining = tr.config.CooldownTicks;
      const entry = this.schedule.spawns[b.spawnIndex];
      b.hp -= tr.config.Damage;
      this.record(tick, SemanticPhase.Combat, entry.spawnId, "turret_hit", `${TURRET_TAGS[t]}:hp=${b.hp}`);
      if (b.hp <= 0) this.killBoat(tick, targetIdx, TURRET_TAGS[t]);
    }

    const active = this.collectActiveBoatsSorted();
    for (const slot of active) {
      const b = this.boats[slot];
      if (!b.active || tick < b.nextHostileFireTick) continue;
      b.nextHostileFireTick = tick + HOSTILE_FIRE_INTERVAL;
      const pSlot = this.allocateHostileProjSlot();
      if (pSlot >= 0) {
        this.hostileProjs[pSlot].active = true;
        this.hostileProjs[pSlot].expireTick = tick + HOSTILE_PROJ_LIFE;
        this.record(tick, SemanticPhase.Combat, this.schedule.spawns[b.spawnIndex].spawnId, "hostile_fire", `hproj_${pSlot}`);
      }
    }
  }

  private stepMovementAndSync(tick: number): void {
    for (let t = 0; t < 4; ++t) {
      const barrel = this.builtScene.nodesByGuid.get(TURRET_BARREL_ENTITIES[t]);
      if (barrel) barrel.rotation.set(0, this.turrets[t].barrelYaw, 0, "YXZ");
    }

    const active = this.collectActiveBoatsSorted();
    for (const slot of active) {
      const b = this.boats[slot];
      if (!b.active || tick === b.spawnTick) continue;

      let speed = b.speedPerTick;
      for (let k = 0; k < 2; ++k) {
        const dx = f32(b.x - this.buoyPositions[k][0]);
        const dz = f32(b.z - this.buoyPositions[k][2]);
        const r = this.buoyRadii[k];
        if (f32(f32(dx * dx) + f32(dz * dz)) <= f32(r * r)) {
          speed = f32(speed * f32(0.85));
          break;
        }
      }

      b.x = f32(b.x - speed);
      const age = tick - b.spawnTick;
      if (b.x <= HARBOR_X) {
        const entry = this.schedule.spawns[b.spawnIndex];
        this.deactivateBoat(b);
        this.record(tick, SemanticPhase.Movement, entry.spawnId, "harbor_breach", entry.waveId);
      } else if (age >= b.maxDwellTicks) {
        const entry = this.schedule.spawns[b.spawnIndex];
        this.deactivateBoat(b);
        this.record(tick, SemanticPhase.Movement, entry.spawnId, "dwell_exit", entry.waveId);
      } else if (b.mesh) {
        b.mesh.position.set(b.x, 0.5, b.z);
      }
    }
    this.builtScene.scene.updateMatrixWorld(true);
  }

  private stepTickEndObservation(tick: number): void {
    const active = this.collectActiveBoatsSorted();
    let viewportCount = 0;
    const ids: string[] = [];
    for (const slot of active) {
      const b = this.boats[slot];
      ids.push(this.schedule.spawns[b.spawnIndex].spawnId);
      if (isAabbInFrustum(this.baselineViewProj, [b.x, f32(0.5), b.z], [f32(0.55), f32(0.35), f32(0.35)])) {
        viewportCount++;
      }
    }

    let hostileProjCount = 0;
    for (let i = 0; i < MAX_HOSTILE_PROJ; ++i) if (this.hostileProjs[i].active) hostileProjCount++;

    let digestInput = `${this.wave1Score}|${this.wave2Score}|${this.initialProtectedBaseSignature}`;
    const ancObj = this.builtScene.nodesByGuid.get(TURRET_ANCHOR_ENTITY);
    if (!ancObj) {
      digestInput += "|VIOL:turret_anchor:deleted:0!=1";
    } else {
      const ancChk = matrixEqualWithin(ancObj.matrixWorld.elements, this.initialAnchorMatrix, PROTECTED_MATRIX_EPS);
      if (!ancChk.ok) digestInput += `|VIOL:turret_anchor:m${ancChk.idx}:${ancChk.act}!=${ancChk.exp}`;
      for (let i = 0; i < 4; ++i) {
        const tObj = this.builtScene.nodesByGuid.get(TURRET_ENTITIES[i]);
        if (!tObj) {
          digestInput += `|VIOL:${TURRET_TAGS[i]}:deleted:0!=1`;
          continue;
        }
        const tChk = matrixEqualWithin(tObj.matrixWorld.elements, this.initialTurretWorld[i], PROTECTED_MATRIX_EPS);
        if (!tChk.ok) digestInput += `|VIOL:${TURRET_TAGS[i]}:m${tChk.idx}:${tChk.act}!=${tChk.exp}`;
      }
    }

    this.tickObservations.push({
      t: tick,
      at: active.length,
      hp: hostileProjCount,
      vp: viewportCount,
      pd: sha256Hex(digestInput),
      sc: this.score,
      ids: ids.join(","),
    });
  }

  private killBoat(tick: number, slot: number, killer: string): void {
    const b = this.boats[slot];
    const entry = this.schedule.spawns[b.spawnIndex];
    this.deactivateBoat(b);
    const dropRoll = nextIsolatedRoll(this.rngSeed, "drop_reward", entry.spawnId, 0);
    const bonus = (dropRoll % 4n) === 0n ? 5 : 0;
    const totalReward = entry.reward + bonus;
    this.score += totalReward;
    if (entry.waveId === "wave_1") this.wave1Score += totalReward;
    else if (entry.waveId === "wave_2") this.wave2Score += totalReward;
    this.record(tick, SemanticPhase.Combat, entry.spawnId, "enemy_killed", `${killer}:reward=${totalReward}`);
  }

  private deactivateBoat(b: BoatSlot): void {
    b.active = false;
    if (b.mesh) {
      this.builtScene.scene.remove(b.mesh);
      b.mesh = null;
    }
  }

  private countActiveBoats(): number {
    let n = 0;
    for (let i = 0; i < MAX_BOATS; ++i) if (this.boats[i].active) n++;
    return n;
  }

  private collectActiveBoatsSorted(): number[] {
    const out: number[] = [];
    for (let i = 0; i < MAX_BOATS; ++i) if (this.boats[i].active) out.push(i);
    out.sort((a, b) => this.boats[a].logicalRank - this.boats[b].logicalRank);
    return out;
  }

  private findClosestBoatIndex(origin: Vec3, maxRange: number): number {
    let bestSlot = -1;
    let bestDistSq = f32(maxRange * maxRange);
    for (const slot of this.collectActiveBoatsSorted()) {
      const b = this.boats[slot];
      const dx = f32(b.x - origin[0]);
      const dz = f32(b.z - origin[2]);
      const d2 = f32(f32(dx * dx) + f32(dz * dz));
      if (d2 <= bestDistSq && (bestSlot < 0 || d2 < f32(bestDistSq - f32(1e-5)))) {
        bestDistSq = d2;
        bestSlot = slot;
      }
    }
    return bestSlot;
  }

  private allocateBoatSlot(): number {
    for (let i = 0; i < MAX_BOATS; ++i) if (!this.boats[i].active) return i;
    return -1;
  }

  private allocateHostileProjSlot(): number {
    for (let i = 0; i < MAX_HOSTILE_PROJ; ++i) if (!this.hostileProjs[i].active) return i;
    return -1;
  }

  private record(tick: number, phase: number, id: string, ev: string, pl: string): void {
    const seq = this.phaseSeq[phase]++;
    this.entries.push({ t: tick, p: phase, s: seq, id, ev, pl });
  }
}

function appendMatrixSignature(prev: string, label: string, m: Float32Array): string {
  const parts: string[] = [];
  for (let i = 0; i < 16; ++i) parts.push(formatFixed5(m[i]));
  return `${prev}|${label}:${parts.join(",")}`;
}
