// Self-contained pure-TS runtime mirroring Atlantis.Rules.Core.BehaviorIrEngine (atlantis.behavior_ir/1 & /2, Spec 0375 R2).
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
  mode: "none" | "repeat" | "alternate" | "inputStream";
  action?: string;
  actions?: string[];
  inputStream?: string;
}

export interface BehaviorTriggerZone {
  zoneId?: string;
  entityGuid: string;
  localCenter: [number, number, number];
  localHalfExtents: [number, number, number];
  layerMask: number;
  tagId: number;
  triggerKind?: "passive" | "breach" | "bonus";
  priority?: number;
  oneShot?: boolean;
  onEnterIncrementVar?: string | null;
  onEnterAddVar?: string | null;
  onEnterDelta?: number;
}

export interface BehaviorObservedEntity {
  entityGuid: string;
  activeIfVarPositive?: string | null;
}

export interface BehaviorRngConfig {
  algorithm: "xorshift64star";
  seed: number;
}

export interface BehaviorActorTypeDef {
  hpScale?: number;
  speedScale?: number;
  rewardScale?: number;
  presentationKey?: string | null;
}

export interface BehaviorPresentationDef {
  actorMeshes: Record<string, string>;
  hudCounters: string[];
  hitVfxId?: string | null;
  hitAudioId?: string | null;
}

export interface BehaviorInputBinding {
  actionId: string;
  keyHints: string[];
  touchZone?: string | null;
  pointerButton?: string | null;
  kind?: string | null;
}

export interface BehaviorInputEvent {
  tick: number;
  sequence: number;
  actionId: string;
  value?: number;
  phase?: "press" | "hold" | "release" | "pulse";
}

export interface BehaviorIrDocument {
  schema: "atlantis.behavior_ir/1" | "atlantis.behavior_ir/2";
  version: 1 | 2;
  tickRateHz: number;
  totalTicks: number;
  checkpointIntervalTicks: number;
  breachMode?: "goalX" | "enterZone";
  rng?: BehaviorRngConfig | null;
  variables: Record<string, BehaviorVariableDef>;
  actorTypes?: Record<string, BehaviorActorTypeDef> | null;
  actorSpawn: BehaviorActorSpawnRule;
  emitters: BehaviorEmitterRule[];
  actions: BehaviorActionRule[];
  policies: Record<string, BehaviorPolicyDriver>;
  triggerZones: BehaviorTriggerZone[];
  observedEntities: BehaviorObservedEntity[];
  presentation?: BehaviorPresentationDef | null;
  inputBindings?: BehaviorInputBinding[] | null;
}

export interface BehaviorScheduleItem {
  itemId: string;
  phaseId?: string;
  groupId?: string;
  subGroupId?: string;
  atTick: number;
  kind?: string;
  lane: number;
  maxHp: number;
  reward: number;
  maxDwellTicks: number;
}

export interface BehaviorScheduleDocument {
  schema?: string;
  handlerRegistryVersion?: number;
  tickRateHz?: number;
  scheduleEndTick?: number;
  tailObservationTicks?: number;
  maxItemsPerTick?: number;
  items: BehaviorScheduleItem[];
}

export interface BehaviorActorState {
  itemId: string;
  kind: string;
  lane: number;
  x: number;
  y: number;
  z: number;
  hp: number;
  reward: number;
  vxPerTick: number;
  active: boolean;
  triggeredZones?: Set<string>;
}

export interface BehaviorCheckpointRaw {
  tick: number;
  rollingDigest: string;
  counters: Record<string, number>;
  entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
}

export interface GltfNodeLike {
  name?: string;
  children?: number[];
  matrix?: number[];
  translation?: number[];
  rotation?: number[];
  scale?: number[];
}

const MAX_SAFE_BIG = BigInt(Number.MAX_SAFE_INTEGER);
const MIN_SAFE_BIG = BigInt(Number.MIN_SAFE_INTEGER);
const INT32_MAX = 2147483647;
const INT32_MIN = -2147483648;
const U64_MASK = 0xffffffffffffffffn;
const XORSHIFT_MULT = 0x2545f4914f6cdd1dn;

export interface FixedStepClockState {
  lastTs: number | null;
  accumMs: number;
}

// Pause-safe, remainder-preserving fixed-step clock avoiding slow-frame tick loss and post-pause bursts (Spec 0384 R3 / M7).
export function advanceFixedStepClock(
  state: FixedStepClockState,
  ts: number,
  fixedStepMs: number,
  paused: boolean,
  maxStepsPerFrame = 8,
): number {
  if (state.lastTs === null) {
    state.lastTs = ts;
    return 0;
  }
  const dt = Math.max(0, ts - state.lastTs);
  state.lastTs = ts;
  if (paused) {
    state.accumMs = 0;
    return 0;
  }
  state.accumMs += dt;
  const totalReady = Math.floor((state.accumMs + 1e-9) / fixedStepMs);
  if (totalReady <= 0) return 0;
  if (totalReady <= maxStepsPerFrame) {
    state.accumMs = Math.max(0, state.accumMs - totalReady * fixedStepMs);
    return totalReady;
  }
  // Cap per-frame spiral-of-death work while retaining sub-tick remainder phase.
  state.accumMs = Math.max(0, state.accumMs - totalReady * fixedStepMs);
  return maxStepsPerFrame;
}

// Shared TS/C# Int32 safe-range rounding preventing cross-runtime overflow divergence (Spec 0384 R3 / M8).
export function computeScaledInt32(baseValue: number, scale: number, minValue: number, fieldLabel: string): number {
  const raw = baseValue * scale;
  if (!Number.isFinite(raw)) {
    throw new Error(`[BIR_OVERFLOW] Scaled ${fieldLabel} (${baseValue} * ${scale}) is non-finite.`);
  }
  const rounded = Math.sign(raw) * Math.floor(Math.abs(raw) + 0.5);
  if (rounded > INT32_MAX || rounded < INT32_MIN) {
    throw new Error(`[BIR_OVERFLOW] Scaled ${fieldLabel} (${baseValue} * ${scale} = ${rounded}) exceeds shared Int32 bounds [${minValue}, ${INT32_MAX}].`);
  }
  return Math.max(minValue, rounded);
}

export function validateScheduleActorBounds(ir: BehaviorIrDocument, schedule: BehaviorScheduleDocument): void {
  for (const item of schedule.items) {
    const kind = item.kind ?? "default";
    const at = ir.actorTypes?.[kind];
    computeScaledInt32(item.maxHp, at?.hpScale ?? 1.0, 1, `actor '${item.itemId}' maxHp`);
    computeScaledInt32(item.reward, at?.rewardScale ?? 1.0, 0, `actor '${item.itemId}' reward`);
  }
}

export function normalizeUtf8LfNoBom(text: string): string {
  const noBom = text.charCodeAt(0) === 0xfeff ? text.slice(1) : text;
  return noBom.replace(/\r\n/g, "\n");
}

export function round4AwayFromZero(v: number): number {
  const scaled = Math.abs(v) * 10000;
  const rounded = Math.sign(v) * Math.floor(scaled + 0.5) / 10000;
  return Math.abs(rounded) < 0.00005 ? 0 : rounded;
}

export function fmtFixed4(v: number): string {
  return round4AwayFromZero(v).toFixed(4);
}

// Column-major 4x4 matrix math (matching glTF 2.0 & System.Numerics.Matrix4x4 transpose equivalence).
type Mat4 = Float32Array;

function mat4Identity(): Mat4 {
  const m = new Float32Array(16);
  m[0] = 1; m[5] = 1; m[10] = 1; m[15] = 1;
  return m;
}

function mat4FromTrs(t: number[], q: number[], s: number[]): Mat4 {
  const qx = Math.fround(q[0]), qy = Math.fround(q[1]), qz = Math.fround(q[2]), qw = Math.fround(q[3]);
  const sx = Math.fround(s[0]), sy = Math.fround(s[1]), sz = Math.fround(s[2]);
  const x2 = qx + qx, y2 = qy + qy, z2 = qz + qz;
  const xx = qx * x2, xy = qx * y2, xz = qx * z2;
  const yy = qy * y2, yz = qy * z2, zz = qz * z2;
  const wx = qw * x2, wy = qw * y2, wz = qw * z2;
  const m = new Float32Array(16);
  m[0] = Math.fround((1 - (yy + zz)) * sx);
  m[1] = Math.fround((xy + wz) * sx);
  m[2] = Math.fround((xz - wy) * sx);
  m[4] = Math.fround((xy - wz) * sy);
  m[5] = Math.fround((1 - (xx + zz)) * sy);
  m[6] = Math.fround((yz + wx) * sy);
  m[8] = Math.fround((xz + wy) * sz);
  m[9] = Math.fround((yz - wx) * sz);
  m[10] = Math.fround((1 - (xx + yy)) * sz);
  m[12] = Math.fround(t[0]);
  m[13] = Math.fround(t[1]);
  m[14] = Math.fround(t[2]);
  m[15] = 1;
  return m;
}

function mat4Multiply(parent: Mat4, local: Mat4): Mat4 {
  const out = new Float32Array(16);
  for (let col = 0; col < 4; ++col) {
    const b0 = local[col * 4], b1 = local[col * 4 + 1], b2 = local[col * 4 + 2], b3 = local[col * 4 + 3];
    for (let row = 0; row < 4; ++row) {
      out[col * 4 + row] = Math.fround(
        parent[row] * b0 + parent[4 + row] * b1 + parent[8 + row] * b2 + parent[12 + row] * b3,
      );
    }
  }
  return out;
}

// Inverts a column-major 4x4 matrix; returns null if singular (|det| < 1e-6).
export function mat4Invert(m: Mat4): Mat4 | null {
  const inv = new Float64Array(16);
  inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
  inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
  inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
  inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
  inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
  inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
  inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
  inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
  inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
  inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
  inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
  inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
  inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
  inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
  inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
  inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];

  const det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
  if (!Number.isFinite(det) || Math.abs(det) < 1e-6) return null;
  const out = new Float32Array(16);
  const invDet = 1.0 / det;
  for (let i = 0; i < 16; ++i) out[i] = Math.fround(inv[i] * invDet);
  return out;
}

function mat4TransformPoint(m: Mat4, x: number, y: number, z: number): [number, number, number] {
  const fx = Math.fround(x), fy = Math.fround(y), fz = Math.fround(z);
  return [
    Math.fround(m[0] * fx + m[4] * fy + m[8] * fz + m[12]),
    Math.fround(m[1] * fx + m[5] * fy + m[9] * fz + m[13]),
    Math.fround(m[2] * fx + m[6] * fy + m[10] * fz + m[14]),
  ];
}

export function resolveGltfWorldTransformsByGuid(
  gltf: { nodes?: GltfNodeLike[] },
  entityBindings: Array<{ nodeName: string; entityGuid: string }>,
): { positions: Record<string, [number, number, number]>; matrices: Record<string, Float32Array> } {
  const nodes = gltf.nodes ?? [];
  const parent = new Map<number, number>();
  nodes.forEach((n, idx) => {
    for (const c of n.children ?? []) parent.set(c, idx);
  });
  const cache = new Map<number, Mat4>();
  const worldOf = (idx: number, visiting: Set<number>): Mat4 => {
    const cached = cache.get(idx);
    if (cached) return cached;
    if (visiting.has(idx)) throw new Error(`glTF node cycle at index ${idx}.`);
    visiting.add(idx);
    const n = nodes[idx];
    const local: Mat4 = Array.isArray(n.matrix) && n.matrix.length === 16
      ? Float32Array.from(n.matrix, (v) => Math.fround(v))
      : mat4FromTrs(n.translation ?? [0, 0, 0], n.rotation ?? [0, 0, 0, 1], n.scale ?? [1, 1, 1]);
    const p = parent.get(idx);
    const world = p !== undefined ? mat4Multiply(worldOf(p, visiting), local) : local;
    visiting.delete(idx);
    cache.set(idx, world);
    return world;
  };
  const matByName = new Map<string, Mat4>();
  const visiting = new Set<number>();
  nodes.forEach((n, idx) => {
    if (n.name) matByName.set(n.name, worldOf(idx, visiting));
  });
  const positions: Record<string, [number, number, number]> = {};
  const matrices: Record<string, Float32Array> = {};
  for (const b of entityBindings) {
    const wm = matByName.get(b.nodeName);
    if (!wm) throw new Error(`Missing glTF node '${b.nodeName}' for entityGuid '${b.entityGuid}'.`);
    const g = b.entityGuid.toLowerCase();
    matrices[g] = wm;
    positions[g] = [round4AwayFromZero(wm[12]), round4AwayFromZero(wm[13]), round4AwayFromZero(wm[14])];
  }
  return { positions, matrices };
}

// Continuous inclusive segment-vs-OBB slab test matching C# BehaviorIrEngine.SegmentIntersectsZoneLocalObb.
export function segmentIntersectsZoneLocalObb(
  zone: BehaviorTriggerZone,
  invZoneWorld: Float32Array,
  x0: number, y0: number, z0: number,
  x1: number, y1: number, z1: number,
): boolean {
  const s0 = mat4TransformPoint(invZoneWorld, x0, y0, z0);
  const s1 = mat4TransformPoint(invZoneWorld, x1, y1, z1);
  const minB = [zone.localCenter[0] - zone.localHalfExtents[0], zone.localCenter[1] - zone.localHalfExtents[1], zone.localCenter[2] - zone.localHalfExtents[2]];
  const maxB = [zone.localCenter[0] + zone.localHalfExtents[0], zone.localCenter[1] + zone.localHalfExtents[1], zone.localCenter[2] + zone.localHalfExtents[2]];
  const eps = 1e-6;
  let tMin = 0.0, tMax = 1.0;
  for (let axis = 0; axis < 3; ++axis) {
    const d = s1[axis] - s0[axis];
    if (Math.abs(d) < 1e-12) {
      if (s0[axis] < minB[axis] - eps || s0[axis] > maxB[axis] + eps) return false;
    } else {
      const invD = 1.0 / d;
      let t1 = (minB[axis] - eps - s0[axis]) * invD;
      let t2 = (maxB[axis] + eps - s0[axis]) * invD;
      if (t1 > t2) { const tmp = t1; t1 = t2; t2 = tmp; }
      tMin = Math.max(tMin, t1);
      tMax = Math.min(tMax, t2);
      if (tMin > tMax) return false;
    }
  }
  return tMax >= 0.0 && tMin <= 1.0;
}

export function upgradeV1ToV2(v1: BehaviorIrDocument): BehaviorIrDocument {
  if (v1.version === 2 && v1.schema === "atlantis.behavior_ir/2") return v1;
  return {
    ...v1,
    schema: "atlantis.behavior_ir/2",
    version: 2,
    breachMode: "goalX",
    triggerZones: v1.triggerZones.map((z, i) => ({
      ...z,
      zoneId: z.zoneId ?? `zone_${i}`,
      triggerKind: z.triggerKind ?? "passive",
      priority: z.priority ?? 0,
      oneShot: z.oneShot ?? false,
    })),
  };
}

// Compact zero-dependency FIPS 180-4 SHA-256 identical across Browser, Node, and .NET.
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
  readonly tickDigests: string[] = [];
  readonly recordTickDigests: boolean;
  tick = 0;
  rollingDigest = "0".repeat(64);
  lastTickDigest = "0".repeat(16);
  paused = false;

  private readonly sortedActiveZones: Array<{ zone: BehaviorTriggerZone; invWorld: Float32Array }> = [];
  private readonly firedOneShotZones = new Set<string>();
  private readonly actionsById = new Map<string, BehaviorActionRule>();
  private readonly actionNextReady = new Map<string, number>();
  private readonly sortedVarNames: string[];
  private readonly sortedActionIds: string[];
  private readonly emitterPrefLanes: Set<number>[];
  private readonly policyDriver: BehaviorPolicyDriver;
  private readonly spawnDeltaX: number;
  private readonly hashFn: (text: string) => string;
  private readonly inputStream: BehaviorInputEvent[] = [];
  private inputCursor = 0;
  private policyCursor = 0;
  private rngState = 0n;

  constructor(
    ir: BehaviorIrDocument,
    schedule: BehaviorScheduleDocument,
    worldPos: Record<string, [number, number, number]>,
    policy: string,
    options?: {
      hashFn?: (text: string) => string;
      worldMatrices?: Record<string, Float32Array>;
      interactiveMode?: boolean;
      recordTickDigests?: boolean;
    },
  ) {
    this.ir = ir;
    this.schedule = schedule;
    this.worldPos = worldPos;
    this.policy = policy;
    this.hashFn = options?.hashFn ?? sha256HexUtf8;
    this.recordTickDigests = options?.recordTickDigests ?? true;
    validateScheduleActorBounds(ir, schedule);

    const driver = ir.policies[policy];
    if (driver) this.policyDriver = driver;
    else if (options?.interactiveMode) this.policyDriver = { mode: "none" };
    else throw new Error(`[BIR_REF] Policy '${policy}' is not declared in Behavior IR.`);

    this.rngState = ir.rng ? BigInt(ir.rng.seed) & U64_MASK : 0n;
    for (const [k, def] of Object.entries(ir.variables)) {
      if (!Number.isSafeInteger(def.initial)) throw new Error(`[BIR_RANGE] Variable '${k}' initial exceeds safe integer range.`);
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
    for (const obs of ir.observedEntities) this.requirePos(obs.entityGuid);

    if (ir.version >= 2) {
      const matrices = options?.worldMatrices ?? this.buildTranslationMatrices(worldPos);
      const activeZones = ir.triggerZones
        .filter((z) => (z.triggerKind ?? "passive") !== "passive")
        .sort((a, b) => ((b.priority ?? 0) - (a.priority ?? 0)) || (a.zoneId ?? a.entityGuid).localeCompare(b.zoneId ?? b.entityGuid));
      for (const z of activeZones) {
        const g = z.entityGuid.toLowerCase();
        this.requirePos(g);
        const wm = matrices[g];
        if (!wm) throw new Error(`[BIR_REF] Missing world matrix for triggerZone '${z.zoneId}'.`);
        const inv = mat4Invert(wm);
        if (!inv) throw new Error(`[BIR_SINGULAR_TRANSFORM] Trigger zone '${z.zoneId}' (${g}) has singular world transform.`);
        this.sortedActiveZones.push({ zone: z, invWorld: inv });
      }
    }

    this.spawnDeltaX = ir.actorSpawn.goalX - ir.actorSpawn.spawnX;
  }

  setInputStream(events: BehaviorInputEvent[]): void {
    this.inputStream.length = 0;
    this.inputCursor = 0;
    const seen = new Set<string>();
    const sorted = [...events].sort((a, b) => (a.tick - b.tick) || (a.sequence - b.sequence));
    for (const ev of sorted) {
      const key = `${ev.tick}:${ev.sequence}`;
      if (!seen.has(key)) {
        seen.add(key);
        this.inputStream.push(ev);
      }
    }
  }

  nextRngU64(): bigint {
    if (this.rngState === 0n) throw new Error("[BIR_RNG] Behavior IR does not configure an rng seed.");
    let x = this.rngState;
    x = (x ^ (x >> 12n)) & U64_MASK;
    x = (x ^ (x << 25n)) & U64_MASK;
    x = (x ^ (x >> 27n)) & U64_MASK;
    this.rngState = x;
    return (x * XORSHIFT_MULT) & U64_MASK;
  }

  nextRngInt(maxExclusive: number): number {
    if (maxExclusive <= 0) throw new RangeError("maxExclusive must be > 0.");
    return Number(this.nextRngU64() % BigInt(maxExclusive));
  }

  stepTick(manualActionId?: string): void {
    if (this.paused) return;
    this.tick += 1;

    // 1. Scheduled actor spawn in document order.
    const spawn = this.ir.actorSpawn;
    for (const item of this.schedule.items) {
      if (item.atTick !== this.tick) continue;
      const z = item.lane >= 0 && item.lane < spawn.laneZ.length ? spawn.laneZ[item.lane] : 0.0;
      const kind = item.kind ?? "default";
      const at = this.ir.actorTypes?.[kind];
      const hpScale = at?.hpScale ?? 1.0;
      const speedScale = at?.speedScale ?? 1.0;
      const rewardScale = at?.rewardScale ?? 1.0;
      const hp = computeScaledInt32(item.maxHp, hpScale, 1, `actor '${item.itemId}' maxHp`);
      const reward = computeScaledInt32(item.reward, rewardScale, 0, `actor '${item.itemId}' reward`);
      const vx = (this.spawnDeltaX / Math.max(1.0, item.maxDwellTicks)) * speedScale;
      this.actors.push({ itemId: item.itemId, kind, lane: item.lane, x: spawn.spawnX, y: spawn.spawnY, z, hp, reward, vxPerTick: vx, active: true });
      this.addVar(spawn.onSpawnIncrementVar, 1);
    }

    // 2. Canonical input stream or manual/policy action.
    let consumedStream = false;
    while (this.inputCursor < this.inputStream.length && this.inputStream[this.inputCursor].tick < this.tick) this.inputCursor++;
    while (this.inputCursor < this.inputStream.length && this.inputStream[this.inputCursor].tick === this.tick) {
      const ev = this.inputStream[this.inputCursor++];
      consumedStream = true;
      if ((ev.value ?? 1.0) > 0) this.tryExecuteAction(ev.actionId, false);
    }
    if (!consumedStream) {
      const actionId = manualActionId ?? this.pickPolicyAction();
      if (actionId !== undefined) this.tryExecuteAction(actionId, manualActionId === undefined);
    }

    // 3. Periodic entity-anchored emitters.
    for (let eIdx = 0; eIdx < this.ir.emitters.length; ++eIdx) {
      const emitter = this.ir.emitters[eIdx];
      if (this.tick % emitter.intervalTicks !== 0) continue;
      this.fireEmitter(emitter, this.worldPos[emitter.entityGuid.toLowerCase()], this.emitterPrefLanes[eIdx]);
    }

    // 4. Kill, movement, and goalX/enterZone settlement in canonical order.
    const useEnterZoneBreach = this.ir.version >= 2 && this.ir.breachMode === "enterZone";
    for (const a of this.actors) {
      if (!a.active) continue;
      if (a.hp <= 0) {
        a.active = false;
        this.addVar(spawn.onClearIncrementVar, 1);
        this.addVar(spawn.onClearAddRewardVar, a.reward);
        continue;
      }
      const prevX = a.x, prevY = a.y, prevZ = a.z;
      a.x += a.vxPerTick;

      let breached = false;
      if (this.sortedActiveZones.length > 0) {
        let breachZoneSettled = false;
        for (const { zone, invWorld } of this.sortedActiveZones) {
          const zid = zone.zoneId ?? zone.entityGuid;
          if (zone.oneShot && this.firedOneShotZones.has(zid)) continue;
          if (zone.triggerKind === "breach" && breachZoneSettled) continue;
          if (a.triggeredZones?.has(zid)) continue;
          if (!segmentIntersectsZoneLocalObb(zone, invWorld, prevX, prevY, prevZ, a.x, a.y, a.z)) continue;

          (a.triggeredZones ??= new Set<string>()).add(zid);
          if (zone.oneShot) this.firedOneShotZones.add(zid);
          if (zone.onEnterIncrementVar) this.addVar(zone.onEnterIncrementVar, 1);
          if (zone.onEnterAddVar && (zone.onEnterDelta ?? 0) !== 0) this.addVar(zone.onEnterAddVar, zone.onEnterDelta!);

          if (zone.triggerKind === "breach" && useEnterZoneBreach) {
            breachZoneSettled = true;
            breached = true;
            break;
          }
        }
      }
      if (!useEnterZoneBreach) {
        breached = (this.spawnDeltaX < 0 && a.x <= spawn.goalX) || (this.spawnDeltaX > 0 && a.x >= spawn.goalX);
      }
      if (breached) {
        a.active = false;
        this.addVar(spawn.onBreachIncrementVar, 1);
        this.addVar(spawn.onBreachDecrementVar, -spawn.onBreachPenalty);
      }
    }

    // 5. Dual per-tick independent & rolling SHA-256 digests (skipped when recordTickDigests=false in timing mode, m1).
    if (this.recordTickDigests) this.advanceDigests();
  }

  captureCheckpoint(): BehaviorCheckpointRaw {
    const counters: Record<string, number> = {};
    for (const k of this.sortedVarNames) counters[k] = this.variables[k];
    const entities = this.ir.observedEntities.map((obs) => {
      const guid = obs.entityGuid.toLowerCase();
      const p = this.worldPos[guid];
      const active = obs.activeIfVarPositive ? this.variables[obs.activeIfVarPositive] > 0 : true;
      return { entityGuid: guid, position: [round4AwayFromZero(p[0]), round4AwayFromZero(p[1]), round4AwayFromZero(p[2])] as [number, number, number], active };
    });
    return { tick: this.tick, rollingDigest: this.rollingDigest, counters, entities };
  }

  private tryExecuteAction(actionId: string, isPolicyDriven: boolean): void {
    const action = this.actionsById.get(actionId);
    const nextReady = this.actionNextReady.get(actionId) ?? 0;
    if (!action || this.tick < nextReady) return;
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
      if (isPolicyDriven && this.policyDriver.mode === "alternate" && this.policyDriver.actions) {
        this.policyCursor = (this.policyCursor + 1) % this.policyDriver.actions.length;
      }
    }
  }

  private advanceDigests(): void {
    const varsPart = this.sortedVarNames.map((k) => `${k}=${this.variables[k]}`).join(",");
    const cdPart = this.sortedActionIds.map((id) => `${id}=${this.actionNextReady.get(id) ?? 0}`).join(",");
    const actorParts: string[] = [];
    for (const a of this.actors) {
      if (!a.active) continue;
      actorParts.push(`${a.itemId}:${a.lane}:${a.hp}:${fmtFixed4(a.x)},${fmtFixed4(a.y)},${fmtFixed4(a.z)}`);
    }
    const rngSuffix = this.ir.rng ? `|r=${this.rngState.toString()}` : "";
    const statePart = `t=${this.tick}|c=${this.policyCursor}|v:${varsPart}|cd:${cdPart}|a:${actorParts.join(";")}${rngSuffix}`;
    this.lastTickDigest = this.hashFn(statePart).slice(0, 16);
    this.tickDigests.push(this.lastTickDigest);
    this.rollingDigest = this.hashFn(`${this.rollingDigest}|${statePart}`);
  }

  private pickPolicyAction(): string | undefined {
    if (this.policyDriver.mode === "none") return undefined;
    if (this.policyDriver.mode === "repeat") return this.policyDriver.action;
    if (this.policyDriver.mode === "alternate" && this.policyDriver.actions) return this.policyDriver.actions[this.policyCursor];
    return undefined;
  }

  private fireEmitter(emitter: BehaviorEmitterRule, pos: [number, number, number], prefLanes: Set<number>): void {
    const maxRangeSq = emitter.maxRange != null ? emitter.maxRange * emitter.maxRange : Number.POSITIVE_INFINITY;
    let best: BehaviorActorState | undefined;
    let bestDistSq = Number.POSITIVE_INFINITY;
    const scan = (filterLane: boolean): void => {
      for (const a of this.actors) {
        if (!a.active || a.hp <= 0) continue;
        if (filterLane && !prefLanes.has(a.lane)) continue;
        const dx = a.x - pos[0], dz = a.z - pos[2];
        const distSq = dx * dx + dz * dz;
        if (distSq <= maxRangeSq && distSq < bestDistSq) { bestDistSq = distSq; best = a; }
      }
    };
    if (prefLanes.size > 0) scan(true);
    if (!best) scan(false);
    if (best) best.hp -= emitter.damage;
  }

  private addVar(name: string, delta: number): void {
    const def = this.ir.variables[name];
    let v = BigInt(this.variables[name]) + BigInt(delta);
    if (def.min != null && v < BigInt(def.min)) v = BigInt(def.min);
    if (def.max != null && v > BigInt(def.max)) v = BigInt(def.max);
    if (v < MIN_SAFE_BIG || v > MAX_SAFE_BIG) throw new Error(`[BIR_OVERFLOW] Variable '${name}' exceeds safe integer bounds.`);
    this.variables[name] = Number(v);
  }

  private requirePos(guid: string): void {
    if (!(guid.toLowerCase() in this.worldPos)) throw new Error(`[BIR_REF] Missing scene world position for entityGuid '${guid}'.`);
  }

  private buildTranslationMatrices(pos: Record<string, [number, number, number]>): Record<string, Float32Array> {
    const out: Record<string, Float32Array> = {};
    for (const [k, p] of Object.entries(pos)) {
      const m = mat4Identity();
      m[12] = Math.fround(p[0]); m[13] = Math.fround(p[1]); m[14] = Math.fround(p[2]);
      out[k] = m;
    }
    return out;
  }
}

export function formatCheckpointDigestInput(cp: BehaviorCheckpointRaw): string {
  const parts = [`t=${cp.tick}`];
  for (const k of Object.keys(cp.counters).sort()) parts.push(`${k}=${cp.counters[k]}`);
  for (const e of [...cp.entities].sort((a, b) => a.entityGuid.localeCompare(b.entityGuid))) {
    parts.push(`${e.entityGuid}:${e.active ? 1 : 0}:${fmtFixed4(e.position[0])},${fmtFixed4(e.position[1])},${fmtFixed4(e.position[2])}`);
  }
  parts.push(`roll=${cp.rollingDigest}`);
  return parts.join("|");
}

export function formatFinalDigestInput(checkpoints: Array<{ tick: number; stateDigest: string }>): string {
  return checkpoints.map((c) => `${c.tick}:${c.stateDigest}\n`).join("");
}
