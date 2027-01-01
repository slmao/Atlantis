// Zero-dependency pure-TS executor for atlantis.behavior_ir/1 matching C# BehaviorIrEngine bit-for-bit (Spec 0368 / Spec 0372).

export const MAX_SAFE_INT = Number.MAX_SAFE_INTEGER;
export const MIN_SAFE_INT = -Number.MAX_SAFE_INTEGER;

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
  rollingDigest: string;
  counters: Record<string, number>;
  entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
}

export interface GltfNodeLike {
  name?: string;
  matrix?: number[];
  translation?: [number, number, number];
  rotation?: [number, number, number, number];
  scale?: [number, number, number];
  children?: number[];
}

export function normalizeUtf8LfNoBom(text: string): string {
  const noBom = text.charCodeAt(0) === 0xfeff ? text.slice(1) : text;
  return noBom.replace(/\r\n/g, "\n");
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
  parts.push(`roll=${cp.rollingDigest}`);
  return parts.join("|");
}

export function formatFinalDigestInput(checkpoints: Array<{ tick: number; stateDigest: string }>): string {
  return checkpoints.map((c) => `${c.tick}:${c.stateDigest}\n`).join("");
}

// Column-major 4x4 matrix multiply (parent * local) matching glTF 2.0 and Three.js Matrix4.
function mulMat4ColMajor(a: number[], b: number[]): number[] {
  const out = new Array<number>(16).fill(0);
  for (let col = 0; col < 4; ++col) {
    const c4 = col * 4;
    for (let row = 0; row < 4; ++row) {
      out[c4 + row] =
        a[row] * b[c4] +
        a[4 + row] * b[c4 + 1] +
        a[8 + row] * b[c4 + 2] +
        a[12 + row] * b[c4 + 3];
    }
  }
  return out;
}

function localGltfMatrix(n: GltfNodeLike): number[] {
  if (n.matrix && n.matrix.length === 16) {
    return n.matrix.map((v) => Math.fround(v));
  }
  const t = n.translation ?? [0, 0, 0];
  const r = n.rotation ?? [0, 0, 0, 1];
  const s = n.scale ?? [1, 1, 1];
  const qLen = Math.hypot(r[0], r[1], r[2], r[3]) || 1;
  const x = r[0] / qLen, y = r[1] / qLen, z = r[2] / qLen, w = r[3] / qLen;
  const xx = x * x, yy = y * y, zz = z * z;
  const xy = x * y, xz = x * z, yz = y * z;
  const wx = w * x, wy = w * y, wz = w * z;
  const sx = Math.fround(s[0]), sy = Math.fround(s[1]), sz = Math.fround(s[2]);
  return [
    (1 - 2 * (yy + zz)) * sx, 2 * (xy + wz) * sx, 2 * (xz - wy) * sx, 0,
    2 * (xy - wz) * sy, (1 - 2 * (xx + zz)) * sy, 2 * (yz + wx) * sy, 0,
    2 * (xz + wy) * sz, 2 * (yz - wx) * sz, (1 - 2 * (xx + yy)) * sz, 0,
    Math.fround(t[0]), Math.fround(t[1]), Math.fround(t[2]), 1,
  ];
}

// Resolves full 4x4 affine glTF node world positions (matrix/TRS + rotated/scaled parents) quantized via float32 (Spec 0372 R3 / B4 & m1).
export function resolveGltfWorldPositionsByName(gltf: { nodes?: GltfNodeLike[] }): Map<string, [number, number, number]> {
  const nodes = gltf.nodes ?? [];
  const parent = new Array<number | null>(nodes.length).fill(null);
  nodes.forEach((n, i) => (n.children ?? []).forEach((c) => { parent[c] = i; }));

  const cache = new Map<number, number[]>();
  const visiting = new Set<number>();
  const worldMatOf = (idx: number): number[] => {
    const cached = cache.get(idx);
    if (cached) return cached;
    if (visiting.has(idx)) throw new Error(`Cycle detected in glTF node hierarchy at index ${idx}.`);
    visiting.add(idx);
    const local = localGltfMatrix(nodes[idx]);
    const p = parent[idx];
    const world = p === null ? local : mulMat4ColMajor(worldMatOf(p), local);
    visiting.delete(idx);
    cache.set(idx, world);
    return world;
  };

  const byName = new Map<string, [number, number, number]>();
  nodes.forEach((n, i) => {
    if (!n.name) return;
    const wm = worldMatOf(i);
    byName.set(n.name, [
      round4AwayFromZero(Math.fround(wm[12])),
      round4AwayFromZero(Math.fround(wm[13])),
      round4AwayFromZero(Math.fround(wm[14])),
    ]);
  });
  return byName;
}

export function resolveGltfWorldPositionsByGuid(
  gltf: { nodes?: GltfNodeLike[] },
  entityBindings: Array<{ nodeName: string; entityGuid: string }>,
): Record<string, [number, number, number]> {
  const byName = resolveGltfWorldPositionsByName(gltf);
  const out: Record<string, [number, number, number]> = {};
  for (const b of entityBindings) {
    const pos = byName.get(b.nodeName);
    if (!pos) throw new Error(`Missing glTF node '${b.nodeName}' for entityGuid '${b.entityGuid}'.`);
    out[b.entityGuid.toLowerCase()] = pos;
  }
  return out;
}

// Compact zero-dependency synchronous SHA-256 (FIPS 180-4) so rollingDigest works identically in Browser and Node.
const SHA256_K = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

const UTF8_ENC = new TextEncoder();

export function sha256HexUtf8(text: string): string {
  const bytes = UTF8_ENC.encode(text);
  const bitLen = bytes.length * 8;
  const paddedLen = Math.ceil((bytes.length + 9) / 64) * 64;
  const buf = new Uint8Array(paddedLen);
  buf.set(bytes);
  buf[bytes.length] = 0x80;
  const dv = new DataView(buf.buffer);
  dv.setUint32(paddedLen - 8, Math.floor(bitLen / 0x100000000), false);
  dv.setUint32(paddedLen - 4, bitLen >>> 0, false);

  let h0 = 0x6a09e667, h1 = 0xbb67ae85, h2 = 0x3c6ef372, h3 = 0xa54ff53a;
  let h4 = 0x510e527f, h5 = 0x9b05688c, h6 = 0x1f83d9ab, h7 = 0x5be0cd19;
  const w = new Uint32Array(64);

  for (let off = 0; off < paddedLen; off += 64) {
    for (let i = 0; i < 16; ++i) w[i] = dv.getUint32(off + i * 4, false);
    for (let i = 16; i < 64; ++i) {
      const s0 = ((w[i - 15] >>> 7) | (w[i - 15] << 25)) ^ ((w[i - 15] >>> 18) | (w[i - 15] << 14)) ^ (w[i - 15] >>> 3);
      const s1 = ((w[i - 2] >>> 17) | (w[i - 2] << 15)) ^ ((w[i - 2] >>> 19) | (w[i - 2] << 13)) ^ (w[i - 2] >>> 10);
      w[i] = (w[i - 16] + s0 + w[i - 7] + s1) >>> 0;
    }
    let a = h0, b = h1, c = h2, d = h3, e = h4, f = h5, g = h6, h = h7;
    for (let i = 0; i < 64; ++i) {
      const S1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7));
      const ch = (e & f) ^ (~e & g);
      const t1 = (h + S1 + ch + SHA256_K[i] + w[i]) >>> 0;
      const S0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10));
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const t2 = (S0 + maj) >>> 0;
      h = g; g = f; f = e; e = (d + t1) >>> 0;
      d = c; c = b; b = a; a = (t1 + t2) >>> 0;
    }
    h0 = (h0 + a) >>> 0; h1 = (h1 + b) >>> 0; h2 = (h2 + c) >>> 0; h3 = (h3 + d) >>> 0;
    h4 = (h4 + e) >>> 0; h5 = (h5 + f) >>> 0; h6 = (h6 + g) >>> 0; h7 = (h7 + h) >>> 0;
  }
  return [h0, h1, h2, h3, h4, h5, h6, h7].map((x) => x.toString(16).padStart(8, "0")).join("");
}

export class BehaviorIrRuntime {
  readonly ir: BehaviorIrDocument;
  readonly schedule: BehaviorScheduleDocument;
  readonly worldPos: Record<string, [number, number, number]>;
  readonly policy: string;
  readonly variables: Record<string, number> = {};
  readonly actors: BehaviorActorState[] = [];
  tick = 0;
  rollingDigest = "0".repeat(64);
  lastTickDigest = "0".repeat(16);
  readonly tickDigests: string[] = [];

  private readonly actionsById = new Map<string, BehaviorActionRule>();
  private readonly actionNextReady = new Map<string, number>();
  private readonly sortedVarNames: string[];
  private readonly sortedActionIds: string[];
  private readonly emitterPrefLanes: Set<number>[];
  private readonly policyDriver: BehaviorPolicyDriver;
  private readonly spawnDeltaX: number;
  private readonly hashFn: (text: string) => string;
  private policyCursor = 0;

  constructor(
    ir: BehaviorIrDocument,
    schedule: BehaviorScheduleDocument,
    worldPos: Record<string, [number, number, number]>,
    policy: string,
    hashFn: (text: string) => string = sha256HexUtf8,
  ) {
    this.ir = ir;
    this.schedule = schedule;
    this.worldPos = worldPos;
    this.policy = policy;
    this.hashFn = hashFn;

    const driver = ir.policies[policy];
    if (!driver) throw new Error(`Policy '${policy}' is not declared in Behavior IR.`);
    this.policyDriver = driver;

    if (!Number.isSafeInteger(ir.actorSpawn.onBreachPenalty) || ir.actorSpawn.onBreachPenalty < 0) {
      throw new Error(`[BIR_RANGE] actorSpawn.onBreachPenalty (${ir.actorSpawn.onBreachPenalty}) must be a non-negative safe integer.`);
    }
    for (const [k, def] of Object.entries(ir.variables)) {
      if (!Number.isSafeInteger(def.initial)) throw new Error(`[BIR_RANGE] Variable '${k}' initial (${def.initial}) exceeds safe integer range.`);
      if (def.min != null && !Number.isSafeInteger(def.min)) throw new Error(`[BIR_RANGE] Variable '${k}' min exceeds safe integer range.`);
      if (def.max != null && !Number.isSafeInteger(def.max)) throw new Error(`[BIR_RANGE] Variable '${k}' max exceeds safe integer range.`);
      this.variables[k] = def.initial;
    }
    this.sortedVarNames = Object.keys(ir.variables).sort();

    for (const a of ir.actions) {
      this.requirePos(a.entityGuid);
      this.actionsById.set(a.id, a);
      this.actionNextReady.set(a.id, a.initialDelayTicks);
    }
    this.sortedActionIds = [...this.actionsById.keys()].sort();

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

    // 5. Fold full per-tick dynamic state into rolling SHA-256 (Spec 0372 R2 / B3).
    this.advanceRollingDigest();
  }

  captureCheckpoint(): BehaviorCheckpointRaw {
    const counters: Record<string, number> = {};
    for (const k of this.sortedVarNames) counters[k] = this.variables[k];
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
    return { tick: this.tick, rollingDigest: this.rollingDigest, counters, entities };
  }

  private advanceRollingDigest(): void {
    const varsPart = this.sortedVarNames.map((k) => `${k}=${this.variables[k]}`).join(",");
    const cdPart = this.sortedActionIds.map((id) => `${id}=${this.actionNextReady.get(id) ?? 0}`).join(",");
    const actorParts: string[] = [];
    for (const a of this.actors) {
      if (!a.active) continue;
      actorParts.push(`${a.itemId}:${a.lane}:${a.hp}:${fmtFixed4(a.x)},${fmtFixed4(a.y)},${fmtFixed4(a.z)}`);
    }
    const statePart = `t=${this.tick}|c=${this.policyCursor}|v:${varsPart}|cd:${cdPart}|a:${actorParts.join(";")}`;
    // Independent per-tick 16-hex SHA-256 mirrors BehaviorIrEngine.LastTickDigest (Spec 0373 R4).
    this.lastTickDigest = this.hashFn(statePart).slice(0, 16);
    this.tickDigests.push(this.lastTickDigest);
    this.rollingDigest = this.hashFn(`${this.rollingDigest}|${statePart}`);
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

  // Computes in BigInt and clamps [min, max] before checking safe-integer bounds (Spec 0372 R4 / M4).
  private addVar(name: string, delta: number): void {
    const def = this.ir.variables[name];
    let v = BigInt(this.variables[name]) + BigInt(delta);
    if (def.min != null && v < BigInt(def.min)) v = BigInt(def.min);
    if (def.max != null && v > BigInt(def.max)) v = BigInt(def.max);
    if (v < BigInt(MIN_SAFE_INT) || v > BigInt(MAX_SAFE_INT)) {
      throw new Error(`[BIR_OVERFLOW] Variable '${name}' value ${v.toString()} exceeds safe integer bounds.`);
    }
    this.variables[name] = Number(v);
  }

  private requirePos(guid: string): void {
    if (!this.worldPos[guid.toLowerCase()]) {
      throw new Error(`Missing scene world position for entityGuid '${guid}'.`);
    }
  }
}
