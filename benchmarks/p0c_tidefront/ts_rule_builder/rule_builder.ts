// Pure-data fluent TypeScript rule builder emitting canonical Tidefront patch JSON (Spec 0357 R1 / ADR 0391 D1).

export interface WaveMoveInput {
  spawnId: string;
  atTick: number;
  groupId: string;
}

export interface SceneEditInput {
  entityGuid: string;
  position?: [number, number, number];
  rotation?: [number, number, number];
  scale?: [number, number, number];
}

export interface PulseLayoutOptions {
  startTick?: number;
  endTick?: number;
  minBreatherTicks?: number;
  maxPerPulse?: number;
  dwellTicks?: number;
  groupPrefix?: string;
  preserveSpawns?: readonly string[];
}

export interface SpreadOptions {
  startTick: number;
  endTick: number;
  minBreatherTicks?: number;
  maxPerTick?: number;
  groupPrefix?: string;
}

export interface CompiledRulePatch {
  schema: "atlantis.ts_rule_patch/1";
  baseVersion: number;
  wavePatch?: {
    schema: "tidefront.wave_patch/1";
    baseVersion: number;
    waveId: string;
    moves: WaveMoveInput[];
  };
  scenePatch?: {
    schema: "tidefront.scene_patch/1";
    baseVersion: number;
    edits: SceneEditInput[];
  };
}

export const TIDEFRONT_WINDOW_SPAWNS: readonly string[] = Object.freeze([
  "w3_w01", "w3_w02", "w3_w03", "w3_w04", "w3_w05", "w3_w06",
  "w3_w07", "w3_w08", "w3_w09", "w3_w10", "w3_w11", "w3_w12",
]);

export const TIDEFRONT_BUOYS = Object.freeze({
  NORTH: "32800000-0000-4000-8000-000000000301",
  SOUTH: "32800000-0000-4000-8000-000000000302",
});

function assertFiniteVec3(vec: readonly number[], label: string): [number, number, number] {
  if (!Array.isArray(vec) || vec.length !== 3) throw new Error(`${label} must be a 3-number tuple.`);
  const out: [number, number, number] = [Number(vec[0]), Number(vec[1]), Number(vec[2])];
  for (const v of out) {
    if (!Number.isFinite(v)) throw new Error(`${label} contains non-finite number.`);
  }
  return out;
}

function assertTick(tick: number, label: string): number {
  if (!Number.isInteger(tick) || tick < 0) throw new Error(`${label} must be a non-negative integer, got ${tick}.`);
  return tick;
}

export class WaveScheduleBuilder {
  private readonly waveId: string;
  private readonly moves = new Map<string, WaveMoveInput>();

  constructor(waveId = "wave_3") {
    this.waveId = waveId;
  }

  move(spawnId: string, atTick: number, groupId: string): this {
    if (!spawnId || !groupId) throw new Error("spawnId and groupId are required.");
    this.moves.set(spawnId, { spawnId, atTick: assertTick(atTick, `atTick(${spawnId})`), groupId });
    return this;
  }

  moveGroup(spawnIds: readonly string[], atTick: number, groupId: string): this {
    const t = assertTick(atTick, `moveGroup(${groupId})`);
    for (const id of spawnIds) this.move(id, t, groupId);
    return this;
  }

  pulses(pulseCount: number, opts: PulseLayoutOptions = {}): this {
    if (!Number.isInteger(pulseCount) || pulseCount < 1 || pulseCount > 12) {
      throw new Error(`pulseCount must be an integer in [1, 12], got ${pulseCount}.`);
    }
    const preserve = new Set(opts.preserveSpawns ?? []);
    const editable = TIDEFRONT_WINDOW_SPAWNS.filter((id) => !preserve.has(id));
    if (editable.length === 0) return this;

    const startTick = assertTick(opts.startTick ?? 2430, "startTick");
    const endTick = assertTick(opts.endTick ?? 3590, "endTick");
    const minBreather = assertTick(opts.minBreatherTicks ?? 180, "minBreatherTicks");
    const dwell = assertTick(opts.dwellTicks ?? 180, "dwellTicks");
    const maxPerPulse = opts.maxPerPulse ?? 6;
    const prefix = opts.groupPrefix ?? "ts_p";

    const maxBucket = Math.ceil(editable.length / pulseCount);
    if (maxBucket > maxPerPulse) {
      throw new Error(`Cannot fit ${editable.length} spawns into ${pulseCount} pulses with maxPerPulse=${maxPerPulse}.`);
    }

    // Distribute editable spawns evenly into pulseCount buckets with balanced spacing.
    const step = pulseCount === 1
      ? 0
      : Math.max(dwell + minBreather, Math.floor((endTick - startTick - dwell) / (pulseCount - 1)));

    let cursor = 0;
    for (let p = 0; p < pulseCount; ++p) {
      const sz = Math.floor(editable.length / pulseCount) + (p < editable.length % pulseCount ? 1 : 0);
      const tick = startTick + p * step;
      if (tick >= endTick) {
        throw new Error(`Pulse ${p + 1} tick ${tick} exceeds endTick ${endTick}.`);
      }
      const groupId = `${prefix}${p + 1}`;
      for (let k = 0; k < sz; ++k) {
        this.move(editable[cursor++], tick, groupId);
      }
    }
    return this;
  }

  spreadEvenly(spawnIds: readonly string[], opts: SpreadOptions): this {
    if (spawnIds.length === 0) return this;
    const start = assertTick(opts.startTick, "startTick");
    const end = assertTick(opts.endTick, "endTick");
    const maxPerTick = Math.max(1, opts.maxPerTick ?? 4);
    const prefix = opts.groupPrefix ?? "ts_sp";
    const groupCount = Math.ceil(spawnIds.length / maxPerTick);
    const span = Math.max(0, end - start);
    const gap = groupCount <= 1 ? 0 : Math.floor(span / (groupCount - 1));
    for (let g = 0; g < groupCount; ++g) {
      const chunk = spawnIds.slice(g * maxPerTick, (g + 1) * maxPerTick);
      this.moveGroup(chunk, start + g * gap, `${prefix}${g + 1}`);
    }
    return this;
  }

  toWavePatch(baseVersion: number): CompiledRulePatch["wavePatch"] {
    if (this.moves.size === 0) return undefined;
    const sorted = Array.from(this.moves.values()).sort((a, b) => a.spawnId.localeCompare(b.spawnId));
    return { schema: "tidefront.wave_patch/1", baseVersion, waveId: this.waveId, moves: sorted };
  }
}

export class SceneEditBuilder {
  private readonly edits = new Map<string, SceneEditInput>();

  setBuoy(
    entityGuid: string,
    trs: { position?: [number, number, number]; rotation?: [number, number, number]; scale?: [number, number, number] },
  ): this {
    const key = entityGuid.trim().toLowerCase();
    if (!key) throw new Error("entityGuid is required.");
    const edit: SceneEditInput = { entityGuid: key };
    if (trs.position !== undefined) edit.position = assertFiniteVec3(trs.position, "position");
    if (trs.rotation !== undefined) edit.rotation = assertFiniteVec3(trs.rotation, "rotation");
    if (trs.scale !== undefined) edit.scale = assertFiniteVec3(trs.scale, "scale");
    if (edit.position === undefined && edit.rotation === undefined && edit.scale === undefined) {
      throw new Error(`setBuoy(${key}) must specify at least one of position, rotation, or scale.`);
    }
    this.edits.set(key, edit);
    return this;
  }

  toScenePatch(baseVersion: number): CompiledRulePatch["scenePatch"] {
    if (this.edits.size === 0) return undefined;
    const sorted = Array.from(this.edits.values()).sort((a, b) => a.entityGuid.localeCompare(b.entityGuid));
    return { schema: "tidefront.scene_patch/1", baseVersion, edits: sorted };
  }
}

export class RulePatchBuilder {
  readonly schedule: WaveScheduleBuilder;
  readonly scene: SceneEditBuilder;

  constructor(waveId = "wave_3") {
    this.schedule = new WaveScheduleBuilder(waveId);
    this.scene = new SceneEditBuilder();
  }

  buildPatch(baseVersion: number): CompiledRulePatch {
    if (!Number.isInteger(baseVersion) || baseVersion < 1) {
      throw new Error(`baseVersion must be a positive integer, got ${baseVersion}.`);
    }
    const wavePatch = this.schedule.toWavePatch(baseVersion);
    const scenePatch = this.scene.toScenePatch(baseVersion);
    if (!wavePatch && !scenePatch) {
      throw new Error("RulePatchBuilder emitted neither wave moves nor scene edits.");
    }
    const out: CompiledRulePatch = { schema: "atlantis.ts_rule_patch/1", baseVersion };
    if (wavePatch) out.wavePatch = wavePatch;
    if (scenePatch) out.scenePatch = scenePatch;
    return out;
  }
}

export function createRulePatch(waveId = "wave_3"): RulePatchBuilder {
  return new RulePatchBuilder(waveId);
}
