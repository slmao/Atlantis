// Zero-dependency pure-TS executor for atlantis.behavior_ir/1 matching C# BehaviorIrEngine bit-for-bit (Spec 0368 R2).

export interface BehaviorVariableDef {
  initial: number;
  min?: number | null;
  max?: number | null;
}

export interface BehaviorActorSpawnRule {
  spawnX: number;
  spawnY: number;
  laneZ: number[];
  goalX: number;
  actorHpField: "maxHp";
  actorRewardField: "reward";
  onSpawnIncrementVar: string;
  onClearIncrementVar: string;
  onClearAddRewardVar: string;
  onBreachIncrementVar: string;
  onBreachDecrementVar: string;
  onBreachPenalty: number;
}

export interface BehaviorEmitterRule {
  entityGuid: string;
  intervalTicks: number;
  damage: number;
  preferredLanes: number[];
  maxRange?: number | null;
}

export interface BehaviorActionRule {
  id: string;
  entityGuid: string;
  radius: number;
  damage: number;
  cooldownTicks: number;
  initialDelayTicks: number;
  keyHint: string;
  incrementVar?: string | null;
}

export interface BehaviorPolicyDriver {
  mode: "none" | "repeat" | "alternate";
  action?: string;
  actions?: string[];
}

export interface BehaviorTriggerZone {
  entityGuid: string;
  localCenter: [number, number, number];
  localHalfExtents: [number, number, number];
  layerMask: number;
  tagId: number;
}

export interface BehaviorObservedEntity {
  entityGuid: string;
  activeIfVarPositive?: string | null;
}

export interface BehaviorIrDocument {
  schema: "atlantis.behavior_ir/1";
  version: 1;
  tickRateHz: number;
  totalTicks: number;
  checkpointIntervalTicks: number;
  variables: Record<string, BehaviorVariableDef>;
  actorSpawn: BehaviorActorSpawnRule;
  emitters: BehaviorEmitterRule[];
  actions: BehaviorActionRule[];
  policies: Record<string, BehaviorPolicyDriver>;
  triggerZones?: BehaviorTriggerZone[];
  observedEntities: BehaviorObservedEntity[];
}

export interface BehaviorScheduleItem {
  itemId: string;
  phaseId: string;
  subGroupId: string;
  atTick: number;
  kind: string;
  lane: number;
  maxHp: number;
  reward: number;
  maxDwellTicks: number;
}

export interface BehaviorScheduleDocument {
  tickRateHz: number;
  scheduleEndTick: number;
  tailObservationTicks: number;
  items: BehaviorScheduleItem[];
}

export interface BehaviorActorState {
  itemId: string;
  lane: number;
  x: number;
  y: number;
  z: number;
  hp: number;
  reward: number;
  vxPerTick: number;
  active: boolean;
}

export interface BehaviorCheckpointRaw {
  tick: number;
  counters: Record<string, number>;
  entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
}

export function round4AwayFromZero(v: number): number {
  const r = Math.sign(v) * Math.round(Math.abs(v) * 10000) / 10000;
  return Math.abs(r) < 0.00005 ? 0 : r;
}

export function fmtFixed4(v: number): string {
  return round4AwayFromZero(v).toFixed(4);
}

// Canonical checkpoint digest pre-image identical to C# BehaviorIrEngine.ComputeStateDigest.
export function formatCheckpointDigestInput(cp: BehaviorCheckpointRaw): string {
  const parts = [`t=${cp.tick}`];
  for (const k of Object.keys(cp.counters).sort()) {
    parts.push(`${k}=${cp.counters[k]}`);
  }
  const ents = [...cp.entities].sort((a, b) => (a.entityGuid < b.entityGuid ? -1 : a.entityGuid > b.entityGuid ? 1 : 0));
  for (const e of ents) {
    parts.push(`${e.entityGuid}:${e.active ? 1 : 0}:${fmtFixed4(e.position[0])},${fmtFixed4(e.position[1])},${fmtFixed4(e.position[2])}`);
  }
  return parts.join("|");
}

export function formatFinalDigestInput(checkpoints: Array<{ tick: number; stateDigest: string }>): string {
  return checkpoints.map((c) => `${c.tick}:${c.stateDigest}\n`).join("");
}

// Resolves glTF node world positions by entityGuid using manifest entityBindings (mirrors C# LoadWorldPositionsFromSceneTxt).
export function resolveGltfWorldPositionsByGuid(
  gltf: { nodes?: Array<{ name?: string; translation?: [number, number, number]; children?: number[] }> },
  entityBindings: Array<{ nodeName: string; entityGuid: string }>,
): Record<string, [number, number, number]> {
  const nodes = gltf.nodes ?? [];
  const parent = new Array<number | null>(nodes.length).fill(null);
  nodes.forEach((n, i) => (n.children ?? []).forEach((c) => { parent[c] = i; }));

  const worldOf = (idx: number): [number, number, number] => {
    const t = nodes[idx].translation ?? [0, 0, 0];
    const p = parent[idx];
    if (p === null) return [round4AwayFromZero(t[0]), round4AwayFromZero(t[1]), round4AwayFromZero(t[2])];
    const pw = worldOf(p);
    return [round4AwayFromZero(pw[0] + t[0]), round4AwayFromZero(pw[1] + t[1]), round4AwayFromZero(pw[2] + t[2])];
  };

  const byName = new Map<string, [number, number, number]>();
  nodes.forEach((n, i) => { if (n.name) byName.set(n.name, worldOf(i)); });

  const out: Record<string, [number, number, number]> = {};
  for (const b of entityBindings) {
    const pos = byName.get(b.nodeName);
    if (!pos) throw new Error(`Missing glTF node '${b.nodeName}' for entityGuid '${b.entityGuid}'.`);
    out[b.entityGuid.toLowerCase()] = pos;
  }
  return out;
}

export class BehaviorIrRuntime {
  readonly ir: BehaviorIrDocument;
  readonly schedule: BehaviorScheduleDocument;
  readonly worldPos: Record<string, [number, number, number]>;
  readonly policy: string;
  readonly variables: Record<string, number> = {};
  readonly actors: BehaviorActorState[] = [];
  tick = 0;

  private readonly actionsById = new Map<string, BehaviorActionRule>();
  private readonly actionNextReady = new Map<string, number>();
  private readonly emitterPrefLanes: Set<number>[];
  private readonly policyDriver: BehaviorPolicyDriver;
  private readonly spawnDeltaX: number;
  private policyCursor = 0;

  constructor(
    ir: BehaviorIrDocument,
    schedule: BehaviorScheduleDocument,
    worldPos: Record<string, [number, number, number]>,
    policy: string,
  ) {
    this.ir = ir;
    this.schedule = schedule;
    this.worldPos = worldPos;
    this.policy = policy;

    const driver = ir.policies[policy];
    if (!driver) throw new Error(`Policy '${policy}' is not declared in Behavior IR.`);
    this.policyDriver = driver;

    for (const [k, def] of Object.entries(ir.variables)) {
      this.variables[k] = def.initial;
    }
    for (const a of ir.actions) {
      this.requirePos(a.entityGuid);
      this.actionsById.set(a.id, a);
      this.actionNextReady.set(a.id, a.initialDelayTicks);
    }
    this.emitterPrefLanes = ir.emitters.map((e) => {
      this.requirePos(e.entityGuid);
      return new Set<number>(e.preferredLanes);
    });
    for (const obs of ir.observedEntities) {
      this.requirePos(obs.entityGuid);
    }
    this.spawnDeltaX = ir.actorSpawn.goalX - ir.actorSpawn.spawnX;
  }

  stepTick(manualActionId?: string): void {
    this.tick += 1;

    // 1. Scheduled actor spawn in document order.
    const spawn = this.ir.actorSpawn;
    for (const item of this.schedule.items) {
      if (item.atTick !== this.tick) continue;
      const z = item.lane >= 0 && item.lane < spawn.laneZ.length ? spawn.laneZ[item.lane] : 0.0;
      const vx = this.spawnDeltaX / Math.max(1.0, item.maxDwellTicks);
      this.actors.push({
        itemId: item.itemId,
        lane: item.lane,
        x: spawn.spawnX,
        y: spawn.spawnY,
        z,
        hp: item.maxHp,
        reward: item.reward,
        vxPerTick: vx,
        active: true,
      });
      this.addVar(spawn.onSpawnIncrementVar, 1);
    }

    // 2. Policy or manual cooldown-gated action.
    const actionId = manualActionId ?? this.pickPolicyAction();
    if (actionId !== undefined) {
      const action = this.actionsById.get(actionId);
      const nextReady = this.actionNextReady.get(actionId) ?? 0;
      if (action && this.tick >= nextReady) {
        const pos = this.worldPos[action.entityGuid.toLowerCase()];
        const radiusSq = action.radius * action.radius;
        let hitAny = false;
        for (const a of this.actors) {
          if (!a.active) continue;
          const dx = a.x - pos[0];
          const dz = a.z - pos[2];
          if (dx * dx + dz * dz <= radiusSq) {
            a.hp -= action.damage;
            hitAny = true;
          }
        }
        if (hitAny) {
          this.actionNextReady.set(actionId, this.tick + action.cooldownTicks);
          if (action.incrementVar) this.addVar(action.incrementVar, 1);
          if (manualActionId === undefined && this.policyDriver.mode === "alternate" && this.policyDriver.actions) {
            this.policyCursor = (this.policyCursor + 1) % this.policyDriver.actions.length;
          }
        }
      }
    }

    // 3. Periodic entity-anchored emitters.
    for (let eIdx = 0; eIdx < this.ir.emitters.length; ++eIdx) {
      const emitter = this.ir.emitters[eIdx];
      if (this.tick % emitter.intervalTicks !== 0) continue;
      this.fireEmitter(emitter, this.worldPos[emitter.entityGuid.toLowerCase()], this.emitterPrefLanes[eIdx]);
    }

    // 4. Kill, movement, and goal breach resolution.
    for (const a of this.actors) {
      if (!a.active) continue;
      if (a.hp <= 0) {
        a.active = false;
        this.addVar(spawn.onClearIncrementVar, 1);
        this.addVar(spawn.onClearAddRewardVar, a.reward);
        continue;
      }
      a.x += a.vxPerTick;
      const breached = (this.spawnDeltaX < 0 && a.x <= spawn.goalX) || (this.spawnDeltaX > 0 && a.x >= spawn.goalX);
      if (breached) {
        a.active = false;
        this.addVar(spawn.onBreachIncrementVar, 1);
        this.addVar(spawn.onBreachDecrementVar, -spawn.onBreachPenalty);
      }
    }
  }

  captureCheckpoint(): BehaviorCheckpointRaw {
    const counters: Record<string, number> = {};
    for (const k of Object.keys(this.variables).sort()) {
      counters[k] = this.variables[k];
    }
    const entities = this.ir.observedEntities.map((obs) => {
      const guid = obs.entityGuid.toLowerCase();
      const p = this.worldPos[guid];
      const active = obs.activeIfVarPositive ? this.variables[obs.activeIfVarPositive] > 0 : true;
      return {
        entityGuid: guid,
        position: [round4AwayFromZero(p[0]), round4AwayFromZero(p[1]), round4AwayFromZero(p[2])] as [number, number, number],
        active,
      };
    });
    return { tick: this.tick, counters, entities };
  }

  private pickPolicyAction(): string | undefined {
    if (this.policyDriver.mode === "none") return undefined;
    if (this.policyDriver.mode === "repeat") return this.policyDriver.action;
    if (this.policyDriver.mode === "alternate" && this.policyDriver.actions) {
      return this.policyDriver.actions[this.policyCursor];
    }
    return undefined;
  }

  private fireEmitter(emitter: BehaviorEmitterRule, pos: [number, number, number], prefLanes: Set<number>): void {
    const maxRangeSq = emitter.maxRange != null ? emitter.maxRange * emitter.maxRange : Number.POSITIVE_INFINITY;
    let best: BehaviorActorState | undefined;
    let bestDistSq = Number.POSITIVE_INFINITY;

    if (prefLanes.size > 0) {
      for (const a of this.actors) {
        if (!a.active || a.hp <= 0 || !prefLanes.has(a.lane)) continue;
        const dx = a.x - pos[0];
        const dz = a.z - pos[2];
        const distSq = dx * dx + dz * dz;
        if (distSq <= maxRangeSq && distSq < bestDistSq) {
          bestDistSq = distSq;
          best = a;
        }
      }
    }
    if (!best) {
      for (const a of this.actors) {
        if (!a.active || a.hp <= 0) continue;
        const dx = a.x - pos[0];
        const dz = a.z - pos[2];
        const distSq = dx * dx + dz * dz;
        if (distSq <= maxRangeSq && distSq < bestDistSq) {
          bestDistSq = distSq;
          best = a;
        }
      }
    }
    if (best) best.hp -= emitter.damage;
  }

  private addVar(name: string, delta: number): void {
    const def = this.ir.variables[name];
    let v = this.variables[name] + delta;
    if (def.min != null && v < def.min) v = def.min;
    if (def.max != null && v > def.max) v = def.max;
    this.variables[name] = v;
  }

  private requirePos(guid: string): void {
    if (!this.worldPos[guid.toLowerCase()]) {
      throw new Error(`Missing scene world position for entityGuid '${guid}'.`);
    }
  }
}
