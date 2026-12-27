import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import type { Vec3 } from "./math_f32.ts";

export const TICK_RATE_HZ = 60;
export const HANDLER_REGISTRY_VERSION = 1;
export const DEFAULT_SCHEDULE_END_TICK = 3600;
export const DEFAULT_WINDOW_LENGTH_TICKS = 1200;
export const DEFAULT_TAIL_OBSERVATION_TICKS = 900;
export const DEFAULT_BREATHER_MIN_TICKS = 180;
export const DEFAULT_MAX_CONCURRENT = 6;
export const SPAWN_X = Math.fround(14.0);
export const HARBOR_X = Math.fround(-12.0);
export const LANE_Z: readonly number[] = [Math.fround(-5.0), Math.fround(0.0), Math.fround(5.0)];
export const DEFAULT_SEED = 20261227n;

export const LEVEL_SCENE_GUID = "32800000-0000-4000-8000-000000000001";
export const CAMERA_ENTITY = "32800000-0000-4000-8000-000000000102";
export const TURRET_ANCHOR_ENTITY = "32800000-0000-4000-8000-000000000105";
export const HARBOR_GOAL_ENTITY = "32800000-0000-4000-8000-000000000401";
export const TURRET_ENTITIES: readonly string[] = [
  "32800000-0000-4000-8000-000000000201",
  "32800000-0000-4000-8000-000000000202",
  "32800000-0000-4000-8000-000000000203",
  "32800000-0000-4000-8000-000000000204",
];
export const TURRET_BARREL_ENTITIES: readonly string[] = [
  "32800000-0000-4000-8000-000000000211",
  "32800000-0000-4000-8000-000000000212",
  "32800000-0000-4000-8000-000000000213",
  "32800000-0000-4000-8000-000000000214",
];
export const WRITABLE_BUOY_ENTITIES: readonly string[] = [
  "32800000-0000-4000-8000-000000000301",
  "32800000-0000-4000-8000-000000000302",
];

export interface SpawnEntry {
  spawnId: string;
  waveId: string;
  groupId: string;
  atTick: number;
  unitType: "fast_boat" | "gunboat";
  lane: number;
  maxHp: number;
  reward: number;
  maxDwellTicks: number;
}

export interface WaveSchedule {
  schema: string;
  handlerRegistryVersion: number;
  tickRateHz: number;
  scheduleEndTick: number;
  tailObservationTicks: number;
  maxSpawnsPerTick: number;
  spawns: SpawnEntry[];
}

export interface SceneLayoutNode {
  nodeId: number;
  guid: string;
  label?: string;
  parentNodeId: number | null;
  position: Vec3;
  rotation: Vec3;
  scale: Vec3;
  meshGuid: string | null;
  trailingAttributes: string;
}

export interface SceneLayoutDocument {
  schema: string;
  activeCameraNodeId: number | null;
  nodes: SceneLayoutNode[];
}

export interface DefenseTurretConfig {
  CooldownTicks: number;
  Damage: number;
  Range: number;
  TurretSlot: number;
}

export interface ChannelBuoyConfig {
  BuoyIndex: number;
  SlowRadius: number;
}

export interface ComponentsDocument {
  schema: string;
  scene: string;
  entities: Array<{
    entity: string;
    components: Array<{ type: string; fields: Record<string, unknown> }>;
  }>;
}

export interface ProtectionDocument {
  schema: string;
  policyVersion: number;
  sceneGuid: string;
  protectedEntities: Array<{ entityGuid: string; label: string; locks: string[]; expectedWorldPosition: Vec3 }>;
  writableEntities: Array<{ entityGuid: string; label: string; allowedFields: string[] }>;
  protectedWaveIds: string[];
  editableWindow: { waveId: string; startTick: number; endTick: number; allowedSpawnFields: string[] };
}

export function sha256Hex(text: string): string {
  return createHash("sha256").update(Buffer.from(text, "utf8")).digest("hex");
}

export function loadWavesStrict(path: string): WaveSchedule {
  const raw = JSON.parse(readFileSync(path, "utf8")) as WaveSchedule;
  if (raw.schema !== "tidefront.waves/1") throw new Error(`[TW004] Unsupported waves schema '${raw.schema}'.`);
  if (!Number.isInteger(raw.tickRateHz) || raw.tickRateHz !== TICK_RATE_HZ)
    throw new Error(`[TW005] Expected tickRateHz=${TICK_RATE_HZ}, got ${raw.tickRateHz}.`);
  const sorted = [...raw.spawns].sort((a, b) => (a.atTick !== b.atTick ? a.atTick - b.atTick : cmpOrdinal(a.spawnId, b.spawnId)));
  return { ...raw, spawns: sorted };
}

export function loadSceneLayout(path: string): SceneLayoutDocument {
  const raw = JSON.parse(readFileSync(path, "utf8")) as SceneLayoutDocument;
  if (raw.schema !== "tidefront.threejs_scene_layout/1")
    throw new Error(`[SC007] Unsupported Three.js scene layout schema '${raw.schema}'.`);
  return raw;
}

export function loadComponents(path: string): ComponentsDocument {
  const raw = JSON.parse(readFileSync(path, "utf8")) as ComponentsDocument;
  if (raw.schema !== "atlantis.scene_components/1")
    throw new Error(`[SC010] Unsupported components schema '${raw.schema}'.`);
  return raw;
}

export function loadProtection(path: string): ProtectionDocument {
  const raw = JSON.parse(readFileSync(path, "utf8")) as ProtectionDocument;
  if (raw.schema !== "tidefront.protection/1")
    throw new Error(`[TP001] Unsupported protection schema '${raw.schema}'.`);
  return raw;
}

// Parses atlantis.input_replay/1 JSONL extracting ticks where KeyCode.Space (bit 12 = 4096) was pressed.
export function loadReplayPressTicks(path: string): Set<number> {
  const lines = readFileSync(path, "utf8").split(/\r?\n/).filter((l) => l.trim().length > 0);
  if (lines.length === 0) throw new Error("[RP001] Empty replay file.");
  const header = JSON.parse(lines[0]) as { schema: string; sceneGuid: string; tickCount: number };
  if (header.schema !== "atlantis.input_replay/1")
    throw new Error(`[RP002] Unsupported replay schema '${header.schema}'.`);
  const pressedTicks = new Set<number>();
  for (let i = 1; i < lines.length; ++i) {
    const rec = JSON.parse(lines[i]) as { tick: number; keysPressed?: [number, number] };
    if (rec.keysPressed && (rec.keysPressed[0] & 4096) !== 0) pressedTicks.add(rec.tick);
  }
  return pressedTicks;
}

export function cmpOrdinal(a: string, b: string): number {
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; ++i) {
    const d = a.charCodeAt(i) - b.charCodeAt(i);
    if (d !== 0) return d;
  }
  return a.length - b.length;
}
