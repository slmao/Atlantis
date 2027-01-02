// Browser-safe pure-TS mirror of Atlantis.Rules.Core.GridActionEngine (atlantis.behavior_ir/3 mode="gridAction", Spec 0394 / ADR 0417).
import type * as THREE from "three";
import { sha256HexUtf8, type BehaviorInputBinding, type BehaviorInputEvent, type BehaviorIrDocument } from "./behavior_ir_v2.js";

export type GridDirStr = "N" | "E" | "S" | "W";
export type GridDirNum = 0 | 1 | 2 | 3;

export const GRID_TILE_NONE = 0;
export const GRID_TILE_BLOCKS_MOVE = 1;
export const GRID_TILE_BLOCKS_SHOT = 2;
export const GRID_TILE_SOLID = 3;

export type GridActionLifecycleState = "Playing" | "Paused" | "Victory" | "Defeat" | "Timeout";
export type GridActionDefeatReason = "None" | "CoreDestroyed" | "PlayerOutOfLives";

export interface GridRectDef { x: number; y: number; w: number; h: number; meshKey?: string | null; }
export interface GridDestructibleWallDef { id?: string | null; x: number; y: number; hp: number; entityGuid?: string | null; meshKey?: string | null; }
export interface GridCellDef { x: number; y: number; meshKey?: string | null; }
export interface GridCoreDef { x: number; y: number; hp: number; halfExtentUnits: number; entityGuid?: string | null; beaconEntityGuid?: string | null; }
export interface GridSpawnPointDef { x: number; y: number; facing: GridDirStr; }
export interface GridEntryDef { id: string; x: number; y: number; facing: GridDirStr; warningEntityGuid?: string | null; }

export interface GridLayoutDef {
  cols: number;
  rows: number;
  unitsPerCell: number;
  cellSize: number;
  originWorld: [number, number, number];
  hardRects: GridRectDef[];
  destructibleWalls: GridDestructibleWallDef[];
  lowBarriers: GridCellDef[];
  core: GridCoreDef;
  playerSpawn: GridSpawnPointDef;
  entries: GridEntryDef[];
}

export interface GridPlayerMotorDef {
  speedUnitsPerTick: number;
  halfExtentUnits: number;
  fireCooldownTicks: number;
  turnBufferTicks: number;
  centerSnapUnits: number;
  dirTieOrder: GridDirStr[];
  reserveLives: number;
  respawnDelayTicks: number;
  respawnInvulnTicks: number;
  maxActiveProjectiles: number;
  recoilTicks?: number;
  presentationKey?: string;
}

export interface GridProjectileFactionDef {
  speedUnitsPerTick: number;
  maxRangeUnits: number;
  damage: number;
  canBreakWalls: boolean;
  presentationKey: string;
}

export interface GridProjectilesDef {
  maxPool: number;
  player: GridProjectileFactionDef;
  enemy: GridProjectileFactionDef;
}

export interface GridEnemyTypeDef {
  hp: number;
  speedUnitsPerTick: number;
  halfExtentUnits: number;
  aimTicks: number;
  shootCooldownTicks: number;
  maxRangeCells: number;
  damage: number;
  reward: number;
  rerouteWaitTicks: number;
  presentationKey: string;
}

export interface GridWaveSpawnGroupDef { entryId: string; enemyType: string; count: number; }
export interface GridWaveDef {
  id: string;
  warningTicks: number;
  gapTicks: number;
  interWaveTicks: number;
  firstEnemyHoldTicks?: number;
  spawns: GridWaveSpawnGroupDef[];
}

export interface GridWaveDirectorDef { waves: GridWaveDef[]; }
export interface GridLifecycleDef { restartPolicy?: "postTerminalOnly" | "always"; allowDebugRestart?: boolean; }
export interface GridTouchStickDef { centerX: number; centerY: number; radius: number; deadZone?: number; }
export interface GridHudDef { showWave?: boolean; showEnemies?: boolean; showCoreHp?: boolean; showLives?: boolean; showScore?: boolean; }
export interface GridEventFeedbackDef { vfxAsset?: string | null; audioAsset?: string | null; }

export interface BehaviorRuleAssertionDef {
  name: string;
  when: "onTerminal" | "onTick" | "onEvent";
  metric: string;
  op: "==" | "!=" | "<" | "<=" | ">" | ">=";
  expected: number;
  atTick?: number | null;
  eventKind?: string | null;
}

export interface BehaviorRuleAssertionResult {
  name: string;
  tick: number;
  passed: boolean;
  metric: string;
  actual: number;
  op: string;
  expected: number;
  detail: string;
}

export interface GridActionDocument {
  schema: "atlantis.behavior_ir/3";
  version: 3;
  mode: "gridAction";
  tickRateHz: number;
  maxTicks: number;
  checkpointIntervalTicks: number;
  rng?: { algorithm: "xorshift64star"; seed: number } | null;
  grid: GridLayoutDef;
  player: GridPlayerMotorDef;
  projectiles: GridProjectilesDef;
  enemyTypes: Record<string, GridEnemyTypeDef>;
  waveDirector: GridWaveDirectorDef;
  lifecycle?: GridLifecycleDef | null;
  touchStick?: GridTouchStickDef | null;
  policies: Record<string, { mode: "none" | "inputStream"; inputStream?: string }>;
  presentation?: {
    actorMeshes?: Record<string, string>;
    hud?: GridHudDef | null;
    events?: Record<string, GridEventFeedbackDef> | null;
  } | null;
  inputBindings?: BehaviorInputBinding[] | null;
  ruleAssertions?: BehaviorRuleAssertionDef[] | null;
}

export interface GridPresentationEvent {
  tick: number;
  kind: string;
  xUnits: number;
  yUnits: number;
  dir: GridDirNum;
  primaryId: number;
  secondaryValue: number;
}

export interface GridEnemyState {
  stableId: number;
  typeIndex: number;
  x: number;
  y: number;
  dir: GridDirNum;
  hp: number;
  aiState: 0 | 1 | 2 | 3; // Hold=0, Advance=1, Aim=2, Cooldown=3
  stateTimer: number;
  blockedWaitTicks: number;
  aimFlashTicks: number;
  hitFlashTicks: number;
  active: boolean;
}

export interface GridProjectileState {
  stableId: number;
  isPlayer: boolean;
  x: number;
  y: number;
  dir: GridDirNum;
  speedUnitsPerTick: number;
  maxRangeUnits: number;
  traveledUnits: number;
  damage: number;
  canBreakWalls: boolean;
  active: boolean;
}

const UNREACHABLE = 0x7fffffff;

export function parseGridDir(raw: string): GridDirNum {
  if (raw === "N" || raw === "North") return 0;
  if (raw === "E" || raw === "East") return 1;
  if (raw === "S" || raw === "South") return 2;
  if (raw === "W" || raw === "West") return 3;
  throw new Error(`[BIR_RANGE] Invalid GridDir '${raw}'.`);
}

function dirDx(d: number): number { return d === 1 ? 1 : d === 3 ? -1 : 0; }
function dirDy(d: number): number { return d === 2 ? 1 : d === 0 ? -1 : 0; }
function oppositeDir(d: number): GridDirNum { return (d ^ 2) as GridDirNum; }
function clampInt(v: number, lo: number, hi: number): number { return v < lo ? lo : v > hi ? hi : v; }
function truncDiv(a: number, b: number): number { return Math.trunc(a / b); }

export class GridActionDistanceField {
  readonly cols: number;
  readonly rows: number;
  readonly dist: Int32Array;
  private readonly queue: Int32Array;
  rebuildCount = 0;

  constructor(cols: number, rows: number) {
    this.cols = cols;
    this.rows = rows;
    this.dist = new Int32Array(cols * rows);
    this.queue = new Int32Array(cols * rows);
  }

  getDistance(cx: number, cy: number): number {
    if (cx < 0 || cx >= this.cols || cy < 0 || cy >= this.rows) return UNREACHABLE;
    return this.dist[cy * this.cols + cx];
  }

  rebuild(tileFlags: Uint8Array, coreX: number, coreY: number, maxRangeCells: number, countRebuild = true): void {
    this.dist.fill(UNREACHABLE);
    let head = 0, tail = 0;
    for (let d = 0; d < 4; ++d) {
      const dx = dirDx(d), dy = dirDy(d);
      for (let step = 1; step <= maxRangeCells; ++step) {
        const tx = coreX + dx * step, ty = coreY + dy * step;
        if (tx < 0 || tx >= this.cols || ty < 0 || ty >= this.rows) break;
        const idx = ty * this.cols + tx;
        const flags = tileFlags[idx];
        if ((flags & GRID_TILE_BLOCKS_SHOT) !== 0) break;
        if ((flags & GRID_TILE_BLOCKS_MOVE) === 0 && this.dist[idx] === UNREACHABLE) {
          this.dist[idx] = 0;
          this.queue[tail++] = idx;
        }
      }
    }
    while (head < tail) {
      const u = this.queue[head++];
      const ux = u % this.cols;
      const uy = truncDiv(u, this.cols);
      const nextDist = this.dist[u] + 1;
      for (let d = 0; d < 4; ++d) {
        const vx = ux + dirDx(d), vy = uy + dirDy(d);
        if (vx < 0 || vx >= this.cols || vy < 0 || vy >= this.rows) continue;
        const v = vy * this.cols + vx;
        if ((tileFlags[v] & GRID_TILE_BLOCKS_MOVE) !== 0) continue;
        if (this.dist[v] !== UNREACHABLE) continue;
        this.dist[v] = nextDist;
        this.queue[tail++] = v;
      }
    }
    if (countRebuild) this.rebuildCount++;
  }
}

export function validateGridActionDocument(doc: GridActionDocument): void {
  const g = doc.grid;
  if (!Number.isInteger(g.cols) || g.cols < 3 || g.cols > 256 || !Number.isInteger(g.rows) || g.rows < 3 || g.rows > 256)
    throw new Error(`[BIR_GRID_BOUNDS] Grid dimensions (${g.cols}x${g.rows}) must be within [3, 256].`);
  if (!Number.isInteger(g.unitsPerCell) || g.unitsPerCell < 2 || g.unitsPerCell > 10000 || (g.unitsPerCell & 1) !== 0)
    throw new Error(`[BIR_GRID_UNEVEN_UNIT] grid.unitsPerCell (${g.unitsPerCell}) must be an even integer in [2, 10000].`);
  if (!Number.isFinite(g.cellSize) || g.cellSize <= 0)
    throw new Error("[BIR_GRID_INVALID_CONFIG] grid.cellSize must be finite and > 0.");

  const halfCell = g.unitsPerCell / 2;
  const p = doc.player;
  if (p.speedUnitsPerTick <= 0 || p.halfExtentUnits < 1 || p.halfExtentUnits >= halfCell)
    throw new Error("[BIR_GRID_INVALID_CONFIG] player speed/halfExtentUnits out of range.");
  if (!Array.isArray(p.dirTieOrder) || p.dirTieOrder.length !== 4 || new Set(p.dirTieOrder.map(parseGridDir)).size !== 4)
    throw new Error("[BIR_GRID_INVALID_CONFIG] player.dirTieOrder must contain 4 unique directions.");

  const occupied = new Array<string | null>(g.cols * g.rows).fill(null);
  const tileFlags = new Uint8Array(g.cols * g.rows);
  const claim = (cx: number, cy: number, owner: string, flags: number): void => {
    if (!Number.isInteger(cx) || !Number.isInteger(cy) || cx < 0 || cx >= g.cols || cy < 0 || cy >= g.rows)
      throw new Error(`[BIR_GRID_BOUNDS] ${owner} cell (${cx},${cy}) outside ${g.cols}x${g.rows}.`);
    const idx = cy * g.cols + cx;
    if (occupied[idx] !== null)
      throw new Error(`[BIR_GRID_OVERLAP] ${owner} overlaps ${occupied[idx]} at (${cx},${cy}).`);
    occupied[idx] = owner;
    tileFlags[idx] = flags;
  };

  for (let i = 0; i < g.hardRects.length; ++i) {
    const r = g.hardRects[i];
    if (r.w <= 0 || r.h <= 0 || r.x < 0 || r.y < 0 || r.x + r.w > g.cols || r.y + r.h > g.rows)
      throw new Error(`[BIR_GRID_BOUNDS] hardRects[${i}] out of bounds.`);
    for (let dy = 0; dy < r.h; ++dy) for (let dx = 0; dx < r.w; ++dx) claim(r.x + dx, r.y + dy, `hardRects[${i}]`, GRID_TILE_SOLID);
  }
  const wallIds = new Set<string>();
  for (let i = 0; i < g.destructibleWalls.length; ++i) {
    const w = g.destructibleWalls[i];
    if (w.hp < 1) throw new Error(`[BIR_GRID_INVALID_CONFIG] destructibleWalls[${i}] hp must be >= 1.`);
    if (w.id) {
      if (wallIds.has(w.id)) throw new Error(`[BIR_GRID_INVALID_CONFIG] Duplicate wall id '${w.id}'.`);
      wallIds.add(w.id);
    }
    claim(w.x, w.y, `destructibleWalls[${i}]`, GRID_TILE_SOLID);
  }
  for (let i = 0; i < g.lowBarriers.length; ++i) claim(g.lowBarriers[i].x, g.lowBarriers[i].y, `lowBarriers[${i}]`, GRID_TILE_BLOCKS_MOVE);
  if (g.core.hp < 1 || g.core.halfExtentUnits < 1 || g.core.halfExtentUnits > halfCell)
    throw new Error("[BIR_GRID_INVALID_CONFIG] grid.core hp/halfExtentUnits out of range.");
  claim(g.core.x, g.core.y, "core", GRID_TILE_SOLID);
  claim(g.playerSpawn.x, g.playerSpawn.y, "playerSpawn", GRID_TILE_NONE);

  if (!g.entries.length) throw new Error("[BIR_GRID_INVALID_CONFIG] grid.entries must be non-empty.");
  const entriesById = new Map<string, GridEntryDef>();
  for (const e of g.entries) {
    if (!e.id || entriesById.has(e.id)) throw new Error(`[BIR_GRID_INVALID_CONFIG] Missing or duplicate entry id '${e.id}'.`);
    entriesById.set(e.id, e);
    claim(e.x, e.y, `entries[${e.id}]`, GRID_TILE_NONE);
  }

  if (!doc.waveDirector.waves.length) throw new Error("[BIR_GRID_INVALID_CONFIG] waveDirector.waves must be non-empty.");
  const entryMinRange = new Map<string, number>();
  const waveIds = new Set<string>();
  for (const wave of doc.waveDirector.waves) {
    if (!wave.id || waveIds.has(wave.id)) throw new Error(`[BIR_GRID_INVALID_CONFIG] Missing or duplicate wave id '${wave.id}'.`);
    waveIds.add(wave.id);
    if (!wave.spawns.length) throw new Error(`[BIR_GRID_INVALID_CONFIG] wave '${wave.id}' must declare spawns.`);
    for (const sp of wave.spawns) {
      if (!entriesById.has(sp.entryId)) throw new Error(`[BIR_GRID_BAD_ENTRY_REF] Unknown entryId '${sp.entryId}' in wave '${wave.id}'.`);
      const et = doc.enemyTypes[sp.enemyType];
      if (!et) throw new Error(`[BIR_GRID_INVALID_CONFIG] Unknown enemyType '${sp.enemyType}' in wave '${wave.id}'.`);
      if (sp.count < 1) throw new Error(`[BIR_GRID_INVALID_CONFIG] Spawn count must be >= 1.`);
      const cur = entryMinRange.get(sp.entryId);
      if (cur === undefined || et.maxRangeCells < cur) entryMinRange.set(sp.entryId, et.maxRangeCells);
    }
  }

  const bfs = new GridActionDistanceField(g.cols, g.rows);
  const snapshots = new Map<number, Int32Array>();
  for (const [entryId, range] of entryMinRange.entries()) {
    let dist = snapshots.get(range);
    if (!dist) {
      bfs.rebuild(tileFlags, g.core.x, g.core.y, range, false);
      dist = new Int32Array(bfs.dist);
      snapshots.set(range, dist);
    }
    const e = entriesById.get(entryId)!;
    if (dist[e.y * g.cols + e.x] === UNREACHABLE)
      throw new Error(`[BIR_GRID_UNREACHABLE_CORE] Entry '${e.id}' (${e.x},${e.y}) cannot reach core firing set.`);
  }
}

interface PreparedWave {
  warningTicks: number;
  gapTicks: number;
  interWaveTicks: number;
  firstEnemyHoldTicks: number;
  spawnStart: number;
  spawnCount: number;
  entryMask: number;
}

interface SweepHit {
  projIndex: number;
  hitDist: number;
  kind: number; // Wall=0, Vehicle=1, Core=2, Bounds=3, None=255
  targetStableId: number;
  cellX: number;
  cellY: number;
  wallIndex: number;
}

export class GridActionRuntime {
  readonly doc: GridActionDocument;
  private readonly cols: number;
  private readonly rows: number;
  private readonly unit: number;
  private readonly halfUnit: number;
  private readonly arenaW: number;
  private readonly arenaH: number;
  private readonly coreCenterX: number;
  private readonly coreCenterY: number;
  private readonly dirTieOrder: GridDirNum[];
  private readonly initialTileFlags: Uint8Array;
  readonly tileFlags: Uint8Array;
  private readonly cellToWallIndex: Int32Array;
  private readonly wallInitialHp: Int32Array;
  readonly wallHp: Int32Array;
  private readonly wallDamageAccum: Int32Array;
  private readonly enemyTypeNames: string[];
  private readonly enemyTypes: GridEnemyTypeDef[];
  private readonly enemyTypeBfsIndex: number[];
  private readonly bfsRanges: number[];
  private readonly bfsFields: GridActionDistanceField[];
  private readonly waves: PreparedWave[];
  private readonly waveSpawns: Array<{ entryIndex: number; typeIndex: number }>;
  private readonly respawnQueue: Int32Array;
  private readonly respawnVisited: Uint8Array;
  private readonly actionKindById = new Map<string, number>();
  private readonly recordTickDigests: boolean;

  readonly enemies: GridEnemyState[] = [];
  readonly projectiles: GridProjectileState[] = [];
  readonly pendingEvents: GridPresentationEvent[] = [];
  readonly assertionResults: BehaviorRuleAssertionResult[] = [];
  readonly tickDigests: string[] = [];
  private inputStream: BehaviorInputEvent[] = [];
  private inputCursor = 0;

  private readonly moveHeld = [false, false, false, false];
  private readonly movePulse = [false, false, false, false];
  private readonly movePressedSeq = [0, 0, 0, 0];
  private pressSeqCounter = 0;
  private fireHeld = false;
  private firePulse = false;
  private bufferedDir = -1;
  private bufferedDirExpireTick = 0;

  tick = 0;
  lifecycle: GridActionLifecycleState = "Playing";
  defeatReason: GridActionDefeatReason = "None";
  coreHp = 0;
  kills = 0;
  score = 0;
  wallsBroken = 0;
  firstBreachTick = -1;
  playerDeaths = 0;
  private nextStableId = 1;

  playerAlive = true;
  playerX = 0;
  playerY = 0;
  playerDir: GridDirNum = 0;
  playerReserveLives = 0;
  playerRespawnTimer = 0;
  playerInvulnTicks = 0;
  playerFireCooldown = 0;
  playerRecoilTicks = 0;

  waveIndex = 0;
  wavesCompleted = 0;
  private wavePhase = 0; // 0=Warning, 1=Spawning, 2=WaitingClear, 3=InterWaveDelay, 4=Exhausted
  private wavePhaseTimer = 0;
  private waveSpawnTimer = 0;
  private waveQueueCursor = 0;
  private allWavesSpawned = false;
  activeEnemyCount = 0;
  activeEnemyProjCount = 0;
  activePlayerProjCount = 0;
  private bfsDirty = false;
  exitRequested = false;
  rollingDigest = "0".repeat(64);
  lastTickDigest = "0".repeat(16);

  constructor(doc: GridActionDocument, recordTickDigests = true) {
    validateGridActionDocument(doc);
    this.doc = doc;
    this.recordTickDigests = recordTickDigests;
    const g = doc.grid;
    this.cols = g.cols;
    this.rows = g.rows;
    this.unit = g.unitsPerCell;
    this.halfUnit = g.unitsPerCell / 2;
    this.arenaW = this.cols * this.unit;
    this.arenaH = this.rows * this.unit;
    this.coreCenterX = g.core.x * this.unit + this.halfUnit;
    this.coreCenterY = g.core.y * this.unit + this.halfUnit;
    this.dirTieOrder = doc.player.dirTieOrder.map(parseGridDir);

    const n = this.cols * this.rows;
    this.initialTileFlags = new Uint8Array(n);
    this.tileFlags = new Uint8Array(n);
    this.cellToWallIndex = new Int32Array(n).fill(-1);
    for (const r of g.hardRects)
      for (let dy = 0; dy < r.h; ++dy) for (let dx = 0; dx < r.w; ++dx) this.initialTileFlags[(r.y + dy) * this.cols + (r.x + dx)] = GRID_TILE_SOLID;
    this.wallInitialHp = new Int32Array(g.destructibleWalls.length);
    this.wallHp = new Int32Array(g.destructibleWalls.length);
    this.wallDamageAccum = new Int32Array(g.destructibleWalls.length);
    for (let i = 0; i < g.destructibleWalls.length; ++i) {
      const w = g.destructibleWalls[i];
      const idx = w.y * this.cols + w.x;
      this.initialTileFlags[idx] = GRID_TILE_SOLID;
      this.cellToWallIndex[idx] = i;
      this.wallInitialHp[i] = w.hp;
    }
    for (const lb of g.lowBarriers) this.initialTileFlags[lb.y * this.cols + lb.x] = GRID_TILE_BLOCKS_MOVE;
    this.initialTileFlags[g.core.y * this.cols + g.core.x] = GRID_TILE_SOLID;

    this.enemyTypeNames = Object.keys(doc.enemyTypes).sort();
    this.enemyTypes = this.enemyTypeNames.map((k) => doc.enemyTypes[k]);
    const typeIdxByName = new Map<string, number>();
    this.bfsRanges = [];
    this.enemyTypeBfsIndex = [];
    for (let i = 0; i < this.enemyTypeNames.length; ++i) {
      typeIdxByName.set(this.enemyTypeNames[i], i);
      const r = this.enemyTypes[i].maxRangeCells;
      let rIdx = this.bfsRanges.indexOf(r);
      if (rIdx < 0) { rIdx = this.bfsRanges.length; this.bfsRanges.push(r); }
      this.enemyTypeBfsIndex.push(rIdx);
    }
    this.bfsFields = this.bfsRanges.map(() => new GridActionDistanceField(this.cols, this.rows));

    const entryIdxById = new Map<string, number>();
    g.entries.forEach((e, i) => entryIdxById.set(e.id, i));
    this.waveSpawns = [];
    this.waves = [];
    let maxEnemies = 0;
    for (const w of doc.waveDirector.waves) {
      const start = this.waveSpawns.length;
      let mask = 0;
      for (const sg of w.spawns) {
        const eIdx = entryIdxById.get(sg.entryId)!;
        const tIdx = typeIdxByName.get(sg.enemyType)!;
        if (eIdx < 31) mask |= 1 << eIdx;
        for (let c = 0; c < sg.count; ++c) this.waveSpawns.push({ entryIndex: eIdx, typeIndex: tIdx });
      }
      const count = this.waveSpawns.length - start;
      if (count > maxEnemies) maxEnemies = count;
      this.waves.push({
        warningTicks: w.warningTicks, gapTicks: w.gapTicks, interWaveTicks: w.interWaveTicks,
        firstEnemyHoldTicks: w.firstEnemyHoldTicks ?? 0, spawnStart: start, spawnCount: count, entryMask: mask,
      });
    }

    const eCap = Math.max(16, maxEnemies + 4);
    for (let i = 0; i < eCap; ++i)
      this.enemies.push({ stableId: 0, typeIndex: 0, x: 0, y: 0, dir: 0, hp: 0, aiState: 1, stateTimer: 0, blockedWaitTicks: 0, aimFlashTicks: 0, hitFlashTicks: 0, active: false });
    for (let i = 0; i < doc.projectiles.maxPool; ++i)
      this.projectiles.push({ stableId: 0, isPlayer: false, x: 0, y: 0, dir: 0, speedUnitsPerTick: 0, maxRangeUnits: 0, traveledUnits: 0, damage: 0, canBreakWalls: false, active: false });
    this.respawnQueue = new Int32Array(n);
    this.respawnVisited = new Uint8Array(n);

    this.registerActions();
    this.reset();
  }

  get isTerminal(): boolean { return this.lifecycle === "Victory" || this.lifecycle === "Defeat" || this.lifecycle === "Timeout"; }
  get bfsRebuildCount(): number { return this.bfsFields[0].rebuildCount; }
  getDistanceToCoreFiringCell(cx: number, cy: number, bfsIndex = 0): number { return this.bfsFields[bfsIndex].getDistance(cx, cy); }

  setInputStream(events: BehaviorInputEvent[]): void {
    this.inputStream = [...events].sort((a, b) => (a.tick !== b.tick ? a.tick - b.tick : a.sequence - b.sequence));
    this.inputCursor = 0;
  }

  reset(): void {
    this.tick = 0;
    this.lifecycle = "Playing";
    this.defeatReason = "None";
    this.coreHp = this.doc.grid.core.hp;
    this.kills = 0;
    this.score = 0;
    this.wallsBroken = 0;
    this.firstBreachTick = -1;
    this.playerDeaths = 0;
    this.nextStableId = 1;
    this.exitRequested = false;

    this.tileFlags.set(this.initialTileFlags);
    this.wallHp.set(this.wallInitialHp);
    this.wallDamageAccum.fill(0);
    for (const e of this.enemies) e.active = false;
    for (const p of this.projectiles) p.active = false;
    this.activeEnemyCount = 0;
    this.activeEnemyProjCount = 0;
    this.activePlayerProjCount = 0;
    this.pendingEvents.length = 0;
    this.assertionResults.length = 0;
    this.tickDigests.length = 0;

    this.moveHeld.fill(false);
    this.movePulse.fill(false);
    this.movePressedSeq.fill(0);
    this.pressSeqCounter = 0;
    this.fireHeld = false;
    this.firePulse = false;
    this.bufferedDir = -1;
    this.bufferedDirExpireTick = 0;
    this.inputCursor = 0;

    this.playerAlive = true;
    this.playerX = this.cellCenter(this.doc.grid.playerSpawn.x);
    this.playerY = this.cellCenter(this.doc.grid.playerSpawn.y);
    this.playerDir = parseGridDir(this.doc.grid.playerSpawn.facing);
    this.playerReserveLives = this.doc.player.reserveLives;
    this.playerRespawnTimer = 0;
    this.playerInvulnTicks = 0;
    this.playerFireCooldown = 0;
    this.playerRecoilTicks = 0;

    this.waveIndex = 0;
    this.wavesCompleted = 0;
    this.allWavesSpawned = false;
    this.enterWave(0, false);

    for (let i = 0; i < this.bfsFields.length; ++i) {
      this.bfsFields[i].rebuildCount = 0;
      this.bfsFields[i].rebuild(this.tileFlags, this.doc.grid.core.x, this.doc.grid.core.y, this.bfsRanges[i], true);
    }
    this.bfsDirty = false;
    this.rollingDigest = "0".repeat(64);
    this.lastTickDigest = "0".repeat(16);
  }

  tryTogglePause(): boolean {
    if (this.lifecycle === "Playing") { this.lifecycle = "Paused"; return true; }
    if (this.lifecycle === "Paused") { this.lifecycle = "Playing"; return true; }
    return false;
  }

  tryRequestRestart(isDebug = false): boolean {
    const policy = this.doc.lifecycle?.restartPolicy ?? "postTerminalOnly";
    const allowDebug = this.doc.lifecycle?.allowDebugRestart ?? true;
    if (!(this.isTerminal || policy === "always" || (isDebug && allowDebug))) return false;
    this.reset();
    return true;
  }

  stepTick(liveEvents?: BehaviorInputEvent[]): void {
    if (liveEvents) for (const ev of liveEvents) this.applyEvent(ev, true);
    const nextTick = this.tick + 1;
    const streamStart = this.inputCursor;
    while (this.inputCursor < this.inputStream.length && this.inputStream[this.inputCursor].tick <= nextTick) this.inputCursor++;
    const streamEnd = this.inputCursor;
    for (let i = streamStart; i < streamEnd; ++i)
      if (this.inputStream[i].tick === nextTick) this.applyEvent(this.inputStream[i], true);

    if (this.lifecycle !== "Playing") return;

    this.tick = nextTick;
    this.movePulse.fill(false);
    this.firePulse = false;

    for (let i = streamStart; i < streamEnd; ++i)
      if (this.inputStream[i].tick === this.tick) this.applyEvent(this.inputStream[i], false);
    if (liveEvents) for (const ev of liveEvents) this.applyEvent(ev, false);

    this.stepPlayerTimersAndRespawn();
    this.stepPlayerMotorAndFire();
    this.stepWaveDirector();
    this.stepEnemies();
    this.stepProjectilesTwoPhase();

    if (this.bfsDirty) {
      for (let i = 0; i < this.bfsFields.length; ++i)
        this.bfsFields[i].rebuild(this.tileFlags, this.doc.grid.core.x, this.doc.grid.core.y, this.bfsRanges[i], true);
      this.bfsDirty = false;
    }

    this.evaluateOutcome();
    this.evaluateRuleAssertions();
    if (this.recordTickDigests) this.updateTickDigest();
  }

  getMetric(metric: string): number {
    switch (metric) {
      case "tick": return this.tick;
      case "coreHp": return this.coreHp;
      case "kills": return this.kills;
      case "score": return this.score;
      case "reserveLives": return this.playerReserveLives;
      case "playerAlive": return this.playerAlive ? 1 : 0;
      case "playerDeaths": return this.playerDeaths;
      case "wallsBroken": return this.wallsBroken;
      case "firstBreachTick": return this.firstBreachTick;
      case "waveIndex": return Math.min(this.waves.length, this.waveIndex + 1);
      case "wavesCompleted": return this.wavesCompleted;
      case "activeEnemies": return this.activeEnemyCount;
      case "activeEnemyProjectiles": return this.activeEnemyProjCount;
      case "activePlayerProjectiles": return this.activePlayerProjCount;
      case "bfsRebuildCount": return this.bfsRebuildCount;
      case "outcomeCode": return this.lifecycle === "Victory" ? 1 : this.lifecycle === "Defeat" ? 2 : this.lifecycle === "Timeout" ? 3 : 0;
      case "defeatReasonCode": return this.defeatReason === "CoreDestroyed" ? 1 : this.defeatReason === "PlayerOutOfLives" ? 2 : 0;
      case "playerCellX": return truncDiv(this.playerX, this.unit);
      case "playerCellY": return truncDiv(this.playerY, this.unit);
      case "playerDir": return this.playerDir;
      default: return 0;
    }
  }

  captureCounters(): Record<string, number> {
    return {
      coreHp: this.coreHp,
      kills: this.kills,
      score: this.score,
      reserveLives: this.playerReserveLives,
      wallsBroken: this.wallsBroken,
      firstBreachTick: this.firstBreachTick,
      wavesCompleted: this.wavesCompleted,
      activeEnemies: this.activeEnemyCount,
      outcomeCode: this.getMetric("outcomeCode"),
      defeatReasonCode: this.getMetric("defeatReasonCode"),
    };
  }

  private registerActions(): void {
    const defaults: Array<[string, number]> = [["moveN", 0], ["moveE", 1], ["moveS", 2], ["moveW", 3], ["fire", 4], ["pause", 5], ["restart", 6], ["exit", 7]];
    for (const [k, v] of defaults) this.actionKindById.set(k, v);
    if (!this.doc.inputBindings) return;
    const mapKind = (s: string): number => (s === "moveN" ? 0 : s === "moveE" ? 1 : s === "moveS" ? 2 : s === "moveW" ? 3 : s === "fire" ? 4 : s === "pause" ? 5 : s === "restart" ? 6 : s === "exit" ? 7 : -1);
    for (const ib of this.doc.inputBindings) {
      const k = mapKind(ib.kind ?? ib.actionId);
      if (k >= 0) this.actionKindById.set(ib.actionId, k);
    }
  }

  private applyEvent(ev: BehaviorInputEvent, metaOnly: boolean): void {
    const kind = this.actionKindById.get(ev.actionId);
    if (kind === undefined) return;
    const isMeta = kind >= 5;
    if (metaOnly !== isMeta) return;
    const phase = ev.phase ?? "pulse";
    if (kind <= 3) {
      if (phase === "press") {
        this.moveHeld[kind] = true;
        this.movePressedSeq[kind] = ++this.pressSeqCounter;
        this.bufferedDir = kind;
        this.bufferedDirExpireTick = this.tick + this.doc.player.turnBufferTicks;
      } else if (phase === "hold") {
        if (!this.moveHeld[kind]) {
          this.moveHeld[kind] = true;
          this.movePressedSeq[kind] = ++this.pressSeqCounter;
          this.bufferedDir = kind;
          this.bufferedDirExpireTick = this.tick + this.doc.player.turnBufferTicks;
        }
      } else if (phase === "release") {
        this.moveHeld[kind] = false;
      } else if (phase === "pulse") {
        this.movePulse[kind] = true;
        this.movePressedSeq[kind] = ++this.pressSeqCounter;
        this.bufferedDir = kind;
        this.bufferedDirExpireTick = this.tick + this.doc.player.turnBufferTicks;
      }
    } else if (kind === 4) {
      if (phase === "press" || phase === "hold") this.fireHeld = true;
      else if (phase === "release") this.fireHeld = false;
      else if (phase === "pulse") this.firePulse = true;
    } else if (kind === 5 && (phase === "press" || phase === "pulse")) {
      this.tryTogglePause();
    } else if (kind === 6 && (phase === "press" || phase === "pulse")) {
      this.tryRequestRestart(false);
    } else if (kind === 7 && (phase === "press" || phase === "pulse")) {
      this.exitRequested = true;
    }
  }

  private stepPlayerTimersAndRespawn(): void {
    if (this.playerInvulnTicks > 0) this.playerInvulnTicks--;
    if (this.playerFireCooldown > 0) this.playerFireCooldown--;
    if (this.playerRecoilTicks > 0) this.playerRecoilTicks--;
    if (!this.playerAlive && this.playerReserveLives > 0) {
      if (this.playerRespawnTimer > 0) this.playerRespawnTimer--;
      if (this.playerRespawnTimer === 0) this.respawnPlayer();
    }
  }

  private respawnPlayer(): void {
    const hw = this.doc.player.halfExtentUnits;
    const sx = this.doc.grid.playerSpawn.x, sy = this.doc.grid.playerSpawn.y;
    let cx = sx, cy = sy;
    if (!this.isCellSafeForRespawn(sx, sy, hw)) {
      this.respawnVisited.fill(0);
      let head = 0, tail = 0;
      const start = sy * this.cols + sx;
      this.respawnVisited[start] = 1;
      this.respawnQueue[tail++] = start;
      let found = false;
      while (head < tail && !found) {
        const u = this.respawnQueue[head++];
        const ux = u % this.cols, uy = truncDiv(u, this.cols);
        for (let i = 0; i < 4; ++i) {
          const d = this.dirTieOrder[i];
          const vx = ux + dirDx(d), vy = uy + dirDy(d);
          if (vx < 0 || vx >= this.cols || vy < 0 || vy >= this.rows) continue;
          const v = vy * this.cols + vx;
          if (this.respawnVisited[v] !== 0) continue;
          this.respawnVisited[v] = 1;
          if ((this.tileFlags[v] & GRID_TILE_BLOCKS_MOVE) !== 0) continue;
          if (this.isCellSafeForRespawn(vx, vy, hw)) { cx = vx; cy = vy; found = true; break; }
          this.respawnQueue[tail++] = v;
        }
      }
    }
    this.playerReserveLives--;
    this.playerAlive = true;
    this.playerX = this.cellCenter(cx);
    this.playerY = this.cellCenter(cy);
    this.playerDir = parseGridDir(this.doc.grid.playerSpawn.facing);
    this.playerInvulnTicks = this.doc.player.respawnInvulnTicks;
    this.playerFireCooldown = 0;
    this.playerRecoilTicks = 0;
    this.emitEvent("PlayerRespawned", this.playerX, this.playerY, this.playerDir, 0, this.playerReserveLives);
  }

  private isCellSafeForRespawn(cx: number, cy: number, hw: number): boolean {
    if ((this.tileFlags[cy * this.cols + cx] & GRID_TILE_BLOCKS_MOVE) !== 0) return false;
    const px = this.cellCenter(cx), py = this.cellCenter(cy);
    for (const e of this.enemies) {
      if (!e.active) continue;
      if (aabbOverlaps(px, py, hw, e.x, e.y, this.enemyTypes[e.typeIndex].halfExtentUnits)) return false;
    }
    return true;
  }

  private stepPlayerMotorAndFire(): void {
    if (!this.playerAlive) return;
    let curDir: number = this.playerDir;
    const hw = this.doc.player.halfExtentUnits;
    const speed = this.doc.player.speedUnitsPerTick;
    const snapTol = this.doc.player.centerSnapUnits;

    if (this.bufferedDir >= 0 && this.tick > this.bufferedDirExpireTick) this.bufferedDir = -1;

    let heldDir = -1, bestSeq = 0;
    for (let i = 0; i < 4; ++i) {
      const d = this.dirTieOrder[i];
      if (!this.moveHeld[d] && !this.movePulse[d]) continue;
      const seq = this.movePressedSeq[d];
      if (heldDir < 0 || seq > bestSeq) { heldDir = d; bestSeq = seq; }
    }

    let turnedThisTick = false;
    let snappedCrossAxis = false;
    if (this.bufferedDir >= 0 && this.bufferedDir !== curDir && this.bufferedDir !== oppositeDir(curDir)) {
      const turnRes = this.tryPerpendicularTurn(this.bufferedDir, hw, snapTol, true);
      if (turnRes.ok) {
        curDir = this.bufferedDir;
        this.playerDir = curDir as GridDirNum;
        this.bufferedDir = -1;
        turnedThisTick = true;
        snappedCrossAxis = turnRes.snapped;
      }
    }

    let moveDir = -1;
    if (turnedThisTick) {
      moveDir = snappedCrossAxis ? -1 : curDir;
    } else if (heldDir >= 0) {
      if (heldDir === curDir) {
        moveDir = curDir;
      } else if (heldDir === oppositeDir(curDir)) {
        this.playerDir = heldDir as GridDirNum;
        curDir = heldDir;
        this.bufferedDir = -1;
        moveDir = curDir;
      } else {
        const turnRes = this.tryPerpendicularTurn(heldDir, hw, snapTol, true);
        if (turnRes.ok) {
          this.playerDir = heldDir as GridDirNum;
          curDir = heldDir;
          this.bufferedDir = -1;
          moveDir = turnRes.snapped ? -1 : curDir;
        } else {
          const stillHoldingOld = this.moveHeld[curDir] || this.movePulse[curDir];
          const oldSpace = this.computeAllowedStep(this.playerX, this.playerY, curDir, 1, hw, -1);
          if (stillHoldingOld && oldSpace > 0) {
            this.bufferedDir = heldDir;
            this.bufferedDirExpireTick = this.tick + this.doc.player.turnBufferTicks;
            moveDir = curDir;
          } else {
            const wallTurn = this.tryPerpendicularTurn(heldDir, hw, snapTol, false);
            this.playerDir = heldDir as GridDirNum;
            curDir = heldDir;
            moveDir = wallTurn.snapped ? -1 : curDir;
          }
        }
      }
    }

    if (moveDir >= 0) {
      const allowed = this.computeAllowedStep(this.playerX, this.playerY, moveDir, speed, hw, -1);
      this.playerX += dirDx(moveDir) * allowed;
      this.playerY += dirDy(moveDir) * allowed;
    }

    if ((this.fireHeld || this.firePulse) && this.playerFireCooldown === 0 && this.activePlayerProjCount < this.doc.player.maxActiveProjectiles) {
      const muzzle = Math.max(0, hw - 1);
      const mx = this.playerX + dirDx(this.playerDir) * muzzle;
      const my = this.playerY + dirDy(this.playerDir) * muzzle;
      if (this.trySpawnProjectile(true, mx, my, this.playerDir)) {
        this.playerFireCooldown = this.doc.player.fireCooldownTicks;
        this.playerRecoilTicks = this.doc.player.recoilTicks ?? 6;
        this.emitEvent("PlayerFired", mx, my, this.playerDir, 0, 0);
      }
    }
  }

  private tryPerpendicularTurn(targetDir: number, hw: number, snapTol: number, requireOpenForward: boolean): { ok: boolean; snapped: boolean } {
    const targetVert = targetDir === 0 || targetDir === 2;
    const curCross = targetVert ? this.playerX : this.playerY;
    const cellIdx = clampInt(truncDiv(curCross, this.unit), 0, (targetVert ? this.cols : this.rows) - 1);
    const center = this.cellCenter(cellIdx);
    if (Math.abs(curCross - center) > snapTol) return { ok: false, snapped: false };
    const candX = targetVert ? center : this.playerX;
    const candY = targetVert ? this.playerY : center;
    if (!this.isPositionClear(candX, candY, hw, -1, false)) return { ok: false, snapped: false };
    if (requireOpenForward && this.computeAllowedStep(candX, candY, targetDir, 1, hw, -1) < 1) return { ok: false, snapped: false };
    const snapped = candX !== this.playerX || candY !== this.playerY;
    this.playerX = candX;
    this.playerY = candY;
    return { ok: true, snapped };
  }

  private enterWave(index: number, emitStart: boolean): void {
    this.waveIndex = index;
    const w = this.waves[index];
    this.waveQueueCursor = w.spawnStart;
    this.waveSpawnTimer = 0;
    if (emitStart) this.emitEvent("WaveStarted", this.coreCenterX, this.coreCenterY, 0, index + 1, w.spawnCount);
    if (w.warningTicks > 0) {
      this.wavePhase = 0;
      this.wavePhaseTimer = w.warningTicks;
      for (let i = 0; i < this.doc.grid.entries.length && i < 31; ++i) {
        if ((w.entryMask & (1 << i)) === 0) continue;
        const e = this.doc.grid.entries[i];
        this.emitEvent("EntryWarning", this.cellCenter(e.x), this.cellCenter(e.y), parseGridDir(e.facing), i, w.warningTicks);
      }
    } else {
      this.wavePhase = 1;
      this.wavePhaseTimer = 0;
    }
  }

  private stepWaveDirector(): void {
    if (this.allWavesSpawned) return;
    const w = this.waves[this.waveIndex];
    if (this.wavePhase === 0) {
      this.wavePhaseTimer--;
      if (this.wavePhaseTimer <= 0) { this.wavePhase = 1; this.waveSpawnTimer = 0; }
      return;
    }
    if (this.wavePhase === 1) {
      if (this.waveSpawnTimer > 0) {
        this.waveSpawnTimer--;
        if (this.waveSpawnTimer > 0) return;
      }
      const waveEnd = w.spawnStart + w.spawnCount;
      if (this.waveQueueCursor < waveEnd) {
        const sp = this.waveSpawns[this.waveQueueCursor];
        const entry = this.doc.grid.entries[sp.entryIndex];
        const et = this.enemyTypes[sp.typeIndex];
        const ex = this.cellCenter(entry.x), ey = this.cellCenter(entry.y);
        if (this.isPositionClear(ex, ey, et.halfExtentUnits, -1, true)) {
          const isFirst = this.waveIndex === 0 && this.waveQueueCursor === w.spawnStart;
          if (this.trySpawnEnemy(sp.typeIndex, ex, ey, parseGridDir(entry.facing), isFirst ? w.firstEnemyHoldTicks : 0)) {
            this.waveQueueCursor++;
            this.waveSpawnTimer = w.gapTicks;
          }
        }
      }
      if (this.waveQueueCursor >= waveEnd) this.wavePhase = 2;
      return;
    }
    if (this.wavePhase === 2) {
      if (this.activeEnemyCount === 0) {
        this.wavesCompleted++;
        if (this.waveIndex + 1 < this.waves.length) {
          if (w.interWaveTicks > 0) { this.wavePhase = 3; this.wavePhaseTimer = w.interWaveTicks; }
          else this.enterWave(this.waveIndex + 1, true);
        } else {
          this.wavePhase = 4;
          this.allWavesSpawned = true;
        }
      }
      return;
    }
    if (this.wavePhase === 3) {
      this.wavePhaseTimer--;
      if (this.wavePhaseTimer <= 0) this.enterWave(this.waveIndex + 1, true);
    }
  }

  private trySpawnEnemy(typeIndex: number, x: number, y: number, facing: GridDirNum, holdTicks: number): boolean {
    for (const e of this.enemies) {
      if (e.active) continue;
      const et = this.enemyTypes[typeIndex];
      e.stableId = this.nextStableId++;
      e.typeIndex = typeIndex;
      e.x = x; e.y = y; e.dir = facing; e.hp = et.hp;
      e.aiState = holdTicks > 0 ? 0 : 1;
      e.stateTimer = holdTicks;
      e.blockedWaitTicks = 0; e.aimFlashTicks = 0; e.hitFlashTicks = 0; e.active = true;
      this.activeEnemyCount++;
      this.emitEvent("EnemySpawned", x, y, facing, e.stableId, typeIndex);
      return true;
    }
    return false;
  }

  private stepEnemies(): void {
    let lastId = 0;
    for (let p = 0; p < this.activeEnemyCount; ++p) {
      let bestIdx = -1, bestId = UNREACHABLE;
      for (let i = 0; i < this.enemies.length; ++i) {
        if (this.enemies[i].active && this.enemies[i].stableId > lastId && this.enemies[i].stableId < bestId) {
          bestId = this.enemies[i].stableId; bestIdx = i;
        }
      }
      if (bestIdx < 0) break;
      lastId = bestId;
      this.stepSingleEnemy(bestIdx);
    }
  }

  private stepSingleEnemy(idx: number): void {
    const e = this.enemies[idx];
    const et = this.enemyTypes[e.typeIndex];
    if (e.aimFlashTicks > 0) e.aimFlashTicks--;
    if (e.hitFlashTicks > 0) e.hitFlashTicks--;
    const losDir = this.checkUnblockedCoreLos(e.x, e.y, et.maxRangeCells);

    if (e.aiState === 0) {
      if (e.stateTimer > 0) e.stateTimer--;
      if (e.stateTimer <= 0) e.aiState = 1;
      return;
    }
    if (e.aiState === 2) {
      if (losDir < 0) { e.aiState = 1; e.stateTimer = 0; return; }
      e.dir = losDir as GridDirNum;
      e.aimFlashTicks = 2;
      if (e.stateTimer > 0) e.stateTimer--;
      if (e.stateTimer <= 0) {
        const muzzle = Math.max(0, et.halfExtentUnits - 1);
        const mx = e.x + dirDx(losDir) * muzzle, my = e.y + dirDy(losDir) * muzzle;
        if (this.trySpawnProjectile(false, mx, my, losDir as GridDirNum, et.damage))
          this.emitEvent("EnemyFired", mx, my, losDir as GridDirNum, e.stableId, et.damage);
        e.aiState = 3;
        e.stateTimer = et.shootCooldownTicks;
      }
      return;
    }
    if (e.aiState === 3) {
      if (e.stateTimer > 0) e.stateTimer--;
      if (e.stateTimer <= 0) {
        if (losDir >= 0) {
          e.dir = losDir as GridDirNum; e.aiState = 2; e.stateTimer = et.aimTicks; e.aimFlashTicks = 2;
          this.emitEvent("EnemyAimStart", e.x, e.y, e.dir, e.stableId, et.aimTicks);
        } else e.aiState = 1;
      }
      return;
    }
    if (losDir >= 0) {
      e.dir = losDir as GridDirNum; e.aiState = 2; e.stateTimer = et.aimTicks; e.blockedWaitTicks = 0; e.aimFlashTicks = 2;
      this.emitEvent("EnemyAimStart", e.x, e.y, e.dir, e.stableId, et.aimTicks);
      return;
    }

    const cx = truncDiv(e.x, this.unit), cy = truncDiv(e.y, this.unit);
    const atCenter = e.x === this.cellCenter(cx) && e.y === this.cellCenter(cy);
    if (atCenter) {
      const bfs = this.bfsFields[this.enemyTypeBfsIndex[e.typeIndex]];
      let bestDir = -1, bestDist = UNREACHABLE;
      for (let i = 0; i < 4; ++i) {
        const d = this.dirTieOrder[i];
        const nx = cx + dirDx(d), ny = cy + dirDy(d);
        if (nx < 0 || nx >= this.cols || ny < 0 || ny >= this.rows) continue;
        if ((this.tileFlags[ny * this.cols + nx] & GRID_TILE_BLOCKS_MOVE) !== 0) continue;
        const dist = bfs.getDistance(nx, ny);
        if (dist < bestDist) { bestDist = dist; bestDir = d; }
      }
      if (bestDir < 0) return;
      const pnx = cx + dirDx(bestDir), pny = cy + dirDy(bestDir);
      if (this.isCellOccupiedByOther(pnx, pny, idx, et.halfExtentUnits)) {
        e.blockedWaitTicks++;
        if (e.blockedWaitTicks < et.rerouteWaitTicks) { e.dir = bestDir as GridDirNum; return; }
        let altDir = -1, altDist = UNREACHABLE;
        for (let i = 0; i < 4; ++i) {
          const d = this.dirTieOrder[i];
          const nx = cx + dirDx(d), ny = cy + dirDy(d);
          if (nx < 0 || nx >= this.cols || ny < 0 || ny >= this.rows) continue;
          if ((this.tileFlags[ny * this.cols + nx] & GRID_TILE_BLOCKS_MOVE) !== 0) continue;
          if (this.isCellOccupiedByOther(nx, ny, idx, et.halfExtentUnits)) continue;
          const dist = bfs.getDistance(nx, ny);
          if (dist < altDist) { altDist = dist; altDir = d; }
        }
        if (altDir < 0) return;
        e.dir = altDir as GridDirNum;
      } else {
        e.blockedWaitTicks = 0;
        e.dir = bestDir as GridDirNum;
      }
    }

    const dir = e.dir;
    const step = Math.min(et.speedUnitsPerTick, this.distToNextCenter(e.x, e.y, dir));
    const allowed = this.computeAllowedStep(e.x, e.y, dir, step, et.halfExtentUnits, idx);
    if (allowed === 0) {
      e.blockedWaitTicks++;
      if (!atCenter && e.blockedWaitTicks >= et.rerouteWaitTicks) {
        e.dir = oppositeDir(dir);
        e.blockedWaitTicks = 0;
      }
      return;
    }
    e.blockedWaitTicks = 0;
    e.x += dirDx(dir) * allowed;
    e.y += dirDy(dir) * allowed;
  }

  private distToNextCenter(x: number, y: number, dir: number): number {
    const coord = (dir === 1 || dir === 3) ? x : y;
    const rem = coord % this.unit;
    if (dir === 1 || dir === 2) return rem < this.halfUnit ? this.halfUnit - rem : this.unit - rem + this.halfUnit;
    return rem > this.halfUnit ? rem - this.halfUnit : rem + this.halfUnit;
  }

  private checkUnblockedCoreLos(x: number, y: number, maxRangeCells: number): number {
    const cx = truncDiv(x, this.unit), cy = truncDiv(y, this.unit);
    const core = this.doc.grid.core;
    if (x === this.coreCenterX && cy !== core.y) {
      if (Math.abs(core.y - cy) > maxRangeCells) return -1;
      const sy = core.y > cy ? 1 : -1;
      for (let ty = cy + sy; ty !== core.y; ty += sy)
        if ((this.tileFlags[ty * this.cols + cx] & GRID_TILE_BLOCKS_SHOT) !== 0) return -1;
      return sy > 0 ? 2 : 0;
    }
    if (y === this.coreCenterY && cx !== core.x) {
      if (Math.abs(core.x - cx) > maxRangeCells) return -1;
      const sx = core.x > cx ? 1 : -1;
      for (let tx = cx + sx; tx !== core.x; tx += sx)
        if ((this.tileFlags[cy * this.cols + tx] & GRID_TILE_BLOCKS_SHOT) !== 0) return -1;
      return sx > 0 ? 1 : 3;
    }
    return -1;
  }

  private isCellOccupiedByOther(cx: number, cy: number, selfIdx: number, hw: number): boolean {
    const px = this.cellCenter(cx), py = this.cellCenter(cy);
    if (this.playerAlive && aabbOverlaps(px, py, hw, this.playerX, this.playerY, this.doc.player.halfExtentUnits)) return true;
    for (let i = 0; i < this.enemies.length; ++i) {
      if (i === selfIdx || !this.enemies[i].active) continue;
      if (aabbOverlaps(px, py, hw, this.enemies[i].x, this.enemies[i].y, this.enemyTypes[this.enemies[i].typeIndex].halfExtentUnits)) return true;
    }
    return false;
  }

  private trySpawnProjectile(isPlayer: boolean, x: number, y: number, dir: GridDirNum, dmgOverride?: number): boolean {
    const def = isPlayer ? this.doc.projectiles.player : this.doc.projectiles.enemy;
    for (const p of this.projectiles) {
      if (p.active) continue;
      p.stableId = this.nextStableId++;
      p.isPlayer = isPlayer;
      p.x = x; p.y = y; p.dir = dir;
      p.speedUnitsPerTick = def.speedUnitsPerTick;
      p.maxRangeUnits = def.maxRangeUnits;
      p.traveledUnits = 0;
      p.damage = dmgOverride ?? def.damage;
      p.canBreakWalls = def.canBreakWalls;
      p.active = true;
      if (isPlayer) this.activePlayerProjCount++;
      else this.activeEnemyProjCount++;
      return true;
    }
    return false;
  }

  private stepProjectilesTwoPhase(): void {
    const hits: SweepHit[] = [];
    const totalActive = this.activePlayerProjCount + this.activeEnemyProjCount;
    let lastId = 0;
    for (let k = 0; k < totalActive; ++k) {
      let bestIdx = -1, bestId = UNREACHABLE;
      for (let i = 0; i < this.projectiles.length; ++i) {
        if (this.projectiles[i].active && this.projectiles[i].stableId > lastId && this.projectiles[i].stableId < bestId) {
          bestId = this.projectiles[i].stableId; bestIdx = i;
        }
      }
      if (bestIdx < 0) break;
      lastId = bestId;
      const h = this.sweepSingleProjectile(bestIdx);
      if (h.kind !== 255) hits.push(h);
    }

    this.wallDamageAccum.fill(0);
    let playerHitFatal = false;
    let coreDmgAccum = 0;
    for (const h of hits) {
      const p = this.projectiles[h.projIndex];
      p.x += dirDx(p.dir) * h.hitDist;
      p.y += dirDy(p.dir) * h.hitDist;
      p.traveledUnits += h.hitDist;
      this.deactivateProj(h.projIndex);
      if (h.kind === 0) {
        if (h.wallIndex >= 0 && p.canBreakWalls) this.wallDamageAccum[h.wallIndex] += p.damage;
        else this.emitEvent("ShotBlockedHardWall", p.x, p.y, p.dir, p.stableId, h.wallIndex);
      } else if (h.kind === 1) {
        if (p.isPlayer) {
          for (const e of this.enemies) {
            if (e.active && e.stableId === h.targetStableId) { e.hp -= p.damage; e.hitFlashTicks = 4; break; }
          }
        } else if (this.playerInvulnTicks > 0) {
          this.emitEvent("ShotBlockedInvuln", p.x, p.y, p.dir, p.stableId, 0);
        } else {
          playerHitFatal = true;
        }
      } else if (h.kind === 2) {
        if (!p.isPlayer) coreDmgAccum += p.damage;
        else this.emitEvent("ShotBlockedHardWall", p.x, p.y, p.dir, p.stableId, -1);
      }
    }

    for (let i = 0; i < this.projectiles.length; ++i) {
      const p = this.projectiles[i];
      if (!p.active) continue;
      const step = Math.min(p.speedUnitsPerTick, p.maxRangeUnits - p.traveledUnits);
      p.x += dirDx(p.dir) * step;
      p.y += dirDy(p.dir) * step;
      p.traveledUnits += step;
      if (p.traveledUnits >= p.maxRangeUnits || p.x < 0 || p.x >= this.arenaW || p.y < 0 || p.y >= this.arenaH)
        this.deactivateProj(i);
    }

    for (let wi = 0; wi < this.wallDamageAccum.length; ++wi) {
      const dmg = this.wallDamageAccum[wi];
      if (dmg <= 0 || this.wallHp[wi] <= 0) continue;
      const w = this.doc.grid.destructibleWalls[wi];
      this.wallHp[wi] = Math.max(0, this.wallHp[wi] - dmg);
      const wx = this.cellCenter(w.x), wy = this.cellCenter(w.y);
      if (this.wallHp[wi] === 0) {
        this.tileFlags[w.y * this.cols + w.x] = GRID_TILE_NONE;
        this.bfsDirty = true;
        this.wallsBroken++;
        if (this.firstBreachTick < 0) this.firstBreachTick = this.tick;
        this.emitEvent("WallDestroyed", wx, wy, 0, wi, 0);
      } else {
        this.emitEvent("WallDamaged", wx, wy, 0, wi, this.wallHp[wi]);
      }
    }

    let lastDead = 0;
    while (true) {
      let deadIdx = -1, deadId = UNREACHABLE;
      for (let i = 0; i < this.enemies.length; ++i) {
        if (this.enemies[i].active && this.enemies[i].hp <= 0 && this.enemies[i].stableId > lastDead && this.enemies[i].stableId < deadId) {
          deadId = this.enemies[i].stableId; deadIdx = i;
        }
      }
      if (deadIdx < 0) break;
      lastDead = deadId;
      const dead = this.enemies[deadIdx];
      dead.active = false;
      this.activeEnemyCount--;
      this.kills++;
      this.score += this.enemyTypes[dead.typeIndex].reward;
      this.emitEvent("EnemyDestroyed", dead.x, dead.y, dead.dir, dead.stableId, dead.typeIndex);
    }

    if (playerHitFatal && this.playerAlive) {
      this.playerAlive = false;
      this.playerDeaths++;
      if (this.playerReserveLives > 0) this.playerRespawnTimer = this.doc.player.respawnDelayTicks;
      this.emitEvent("PlayerDestroyed", this.playerX, this.playerY, this.playerDir, 0, this.playerReserveLives);
    }

    if (coreDmgAccum > 0 && this.coreHp > 0) {
      this.coreHp = Math.max(0, this.coreHp - coreDmgAccum);
      this.emitEvent("CoreDamaged", this.coreCenterX, this.coreCenterY, 0, 0, this.coreHp);
    }
  }

  private sweepSingleProjectile(projIndex: number): SweepHit {
    const p = this.projectiles[projIndex];
    const dir = p.dir;
    const step = Math.min(p.speedUnitsPerTick, p.maxRangeUnits - p.traveledUnits);
    let best: SweepHit = { projIndex, hitDist: UNREACHABLE, kind: 255, targetStableId: UNREACHABLE, cellX: -1, cellY: -1, wallIndex: -1 };
    const consider = (dist: number, kind: number, targetId: number, cx: number, cy: number, wallIndex: number): void => {
      if (dist < 0 || dist > step) return;
      if (dist < best.hitDist || (dist === best.hitDist && kind < best.kind) || (dist === best.hitDist && kind === best.kind && targetId < best.targetStableId)) {
        best = { projIndex, hitDist: dist, kind, targetStableId: targetId, cellX: cx, cellY: cy, wallIndex };
      }
    };

    if (p.x < 0 || p.x >= this.arenaW || p.y < 0 || p.y >= this.arenaH) {
      consider(0, 3, 0, -1, -1, -1);
      return best;
    }
    let cx = truncDiv(p.x, this.unit), cy = truncDiv(p.y, this.unit);
    let dist = 0;
    const core = this.doc.grid.core;
    while (dist <= step) {
      const cIdx = cy * this.cols + cx;
      if ((this.tileFlags[cIdx] & GRID_TILE_BLOCKS_SHOT) !== 0 && !(cx === core.x && cy === core.y)) {
        consider(dist, 0, cIdx, cx, cy, this.cellToWallIndex[cIdx]);
        break;
      }
      let nextDist: number;
      if (dir === 1) { nextDist = (cx + 1) * this.unit - p.x; cx++; }
      else if (dir === 3) { nextDist = p.x - cx * this.unit; cx--; }
      else if (dir === 2) { nextDist = (cy + 1) * this.unit - p.y; cy++; }
      else { nextDist = p.y - cy * this.unit; cy--; }
      if (nextDist > step) break;
      if (cx < 0 || cx >= this.cols || cy < 0 || cy >= this.rows) { consider(nextDist, 3, 0, cx, cy, -1); break; }
      dist = nextDist;
    }

    if (p.isPlayer) {
      for (const e of this.enemies) {
        if (!e.active) continue;
        const dHit = sweepCardinalAabb(p.x, p.y, dir, step, e.x, e.y, this.enemyTypes[e.typeIndex].halfExtentUnits);
        if (dHit >= 0) consider(dHit, 1, e.stableId, -1, -1, -1);
      }
    } else if (this.playerAlive) {
      const dHit = sweepCardinalAabb(p.x, p.y, dir, step, this.playerX, this.playerY, this.doc.player.halfExtentUnits);
      if (dHit >= 0) consider(dHit, 1, 0, -1, -1, -1);
    }

    const coreHit = sweepCardinalAabb(p.x, p.y, dir, step, this.coreCenterX, this.coreCenterY, core.halfExtentUnits);
    if (coreHit >= 0) consider(coreHit, 2, 0, core.x, core.y, -1);
    return best;
  }

  private deactivateProj(idx: number): void {
    const p = this.projectiles[idx];
    if (!p.active) return;
    p.active = false;
    if (p.isPlayer) this.activePlayerProjCount--;
    else this.activeEnemyProjCount--;
  }

  private evaluateOutcome(): void {
    if (this.coreHp <= 0) {
      this.lifecycle = "Defeat"; this.defeatReason = "CoreDestroyed";
      this.emitEvent("OutcomeChanged", this.coreCenterX, this.coreCenterY, 0, 3, 1);
      return;
    }
    if (!this.playerAlive && this.playerReserveLives === 0) {
      this.lifecycle = "Defeat"; this.defeatReason = "PlayerOutOfLives";
      this.emitEvent("OutcomeChanged", this.playerX, this.playerY, this.playerDir, 3, 2);
      return;
    }
    if (this.allWavesSpawned && this.activeEnemyCount === 0 && this.activeEnemyProjCount === 0) {
      this.lifecycle = "Victory"; this.defeatReason = "None";
      this.emitEvent("OutcomeChanged", this.coreCenterX, this.coreCenterY, 0, 2, 0);
      return;
    }
    if (this.tick >= this.doc.maxTicks) {
      this.lifecycle = "Timeout";
      this.emitEvent("OutcomeChanged", this.coreCenterX, this.coreCenterY, 0, 4, 0);
    }
  }

  private evaluateRuleAssertions(): void {
    const defs = this.doc.ruleAssertions;
    if (!defs || defs.length === 0) return;
    for (const a of defs) {
      const trigger = a.when === "onTerminal" ? this.isTerminal
        : a.when === "onTick" ? (a.atTick != null && this.tick === a.atTick)
        : a.when === "onEvent" ? this.pendingEvents.some((e) => e.tick === this.tick && e.kind.toLowerCase() === (a.eventKind ?? "").toLowerCase())
        : false;
      if (!trigger) continue;
      const actual = this.getMetric(a.metric);
      const passed = a.op === "==" ? actual === a.expected : a.op === "!=" ? actual !== a.expected
        : a.op === "<" ? actual < a.expected : a.op === "<=" ? actual <= a.expected
        : a.op === ">" ? actual > a.expected : actual >= a.expected;
      this.assertionResults.push({
        name: a.name, tick: this.tick, passed, metric: a.metric, actual, op: a.op, expected: a.expected,
        detail: `${a.metric}=${actual} (expected ${a.op} ${a.expected})`,
      });
    }
  }

  private computeAllowedStep(x: number, y: number, dir: number, maxStep: number, hw: number, selfEnemyIdx: number): number {
    if (maxStep <= 0) return 0;
    let allowed = maxStep;
    if (dir === 1) allowed = Math.min(allowed, this.arenaW - (x + hw));
    else if (dir === 3) allowed = Math.min(allowed, x - hw);
    else if (dir === 2) allowed = Math.min(allowed, this.arenaH - (y + hw));
    else allowed = Math.min(allowed, y - hw);
    if (allowed <= 0) return 0;

    if (dir === 1 || dir === 3) {
      const minRow = clampInt(truncDiv(y - hw, this.unit), 0, this.rows - 1);
      const maxRow = clampInt(truncDiv(y + hw - 1, this.unit), 0, this.rows - 1);
      if (dir === 1) {
        const lead = x + hw;
        const sc = truncDiv(lead, this.unit), ec = Math.min(this.cols - 1, truncDiv(lead + allowed - 1, this.unit));
        for (let c = sc; c <= ec; ++c) {
          let blocked = false;
          for (let r = minRow; r <= maxRow; ++r) if ((this.tileFlags[r * this.cols + c] & GRID_TILE_BLOCKS_MOVE) !== 0) { blocked = true; break; }
          if (blocked) { allowed = Math.min(allowed, c * this.unit - lead); break; }
        }
      } else {
        const lead = x - hw;
        const sc = truncDiv(lead - 1, this.unit), ec = Math.max(0, truncDiv(lead - allowed, this.unit));
        for (let c = sc; c >= ec; --c) {
          let blocked = false;
          for (let r = minRow; r <= maxRow; ++r) if ((this.tileFlags[r * this.cols + c] & GRID_TILE_BLOCKS_MOVE) !== 0) { blocked = true; break; }
          if (blocked) { allowed = Math.min(allowed, lead - (c + 1) * this.unit); break; }
        }
      }
    } else {
      const minCol = clampInt(truncDiv(x - hw, this.unit), 0, this.cols - 1);
      const maxCol = clampInt(truncDiv(x + hw - 1, this.unit), 0, this.cols - 1);
      if (dir === 2) {
        const lead = y + hw;
        const sr = truncDiv(lead, this.unit), er = Math.min(this.rows - 1, truncDiv(lead + allowed - 1, this.unit));
        for (let r = sr; r <= er; ++r) {
          let blocked = false;
          for (let c = minCol; c <= maxCol; ++c) if ((this.tileFlags[r * this.cols + c] & GRID_TILE_BLOCKS_MOVE) !== 0) { blocked = true; break; }
          if (blocked) { allowed = Math.min(allowed, r * this.unit - lead); break; }
        }
      } else {
        const lead = y - hw;
        const sr = truncDiv(lead - 1, this.unit), er = Math.max(0, truncDiv(lead - allowed, this.unit));
        for (let r = sr; r >= er; --r) {
          let blocked = false;
          for (let c = minCol; c <= maxCol; ++c) if ((this.tileFlags[r * this.cols + c] & GRID_TILE_BLOCKS_MOVE) !== 0) { blocked = true; break; }
          if (blocked) { allowed = Math.min(allowed, lead - (r + 1) * this.unit); break; }
        }
      }
    }
    if (allowed <= 0) return 0;

    if (selfEnemyIdx >= 0 && this.playerAlive)
      allowed = Math.min(allowed, vehicleGap(x, y, hw, this.playerX, this.playerY, this.doc.player.halfExtentUnits, dir, allowed));
    for (let i = 0; i < this.enemies.length; ++i) {
      if (i === selfEnemyIdx || !this.enemies[i].active) continue;
      allowed = Math.min(allowed, vehicleGap(x, y, hw, this.enemies[i].x, this.enemies[i].y, this.enemyTypes[this.enemies[i].typeIndex].halfExtentUnits, dir, allowed));
      if (allowed <= 0) return 0;
    }
    return Math.max(0, allowed);
  }

  private isPositionClear(x: number, y: number, hw: number, selfEnemyIdx: number, checkPlayer: boolean): boolean {
    if (x - hw < 0 || x + hw > this.arenaW || y - hw < 0 || y + hw > this.arenaH) return false;
    const minC = truncDiv(x - hw, this.unit), maxC = truncDiv(x + hw - 1, this.unit);
    const minR = truncDiv(y - hw, this.unit), maxR = truncDiv(y + hw - 1, this.unit);
    for (let r = minR; r <= maxR; ++r)
      for (let c = minC; c <= maxC; ++c)
        if ((this.tileFlags[r * this.cols + c] & GRID_TILE_BLOCKS_MOVE) !== 0) return false;
    if (checkPlayer && this.playerAlive && aabbOverlaps(x, y, hw, this.playerX, this.playerY, this.doc.player.halfExtentUnits)) return false;
    for (let i = 0; i < this.enemies.length; ++i) {
      if (i === selfEnemyIdx || !this.enemies[i].active) continue;
      if (aabbOverlaps(x, y, hw, this.enemies[i].x, this.enemies[i].y, this.enemyTypes[this.enemies[i].typeIndex].halfExtentUnits)) return false;
    }
    return true;
  }

  private emitEvent(kind: string, xUnits: number, yUnits: number, dir: GridDirNum, primaryId: number, secondaryValue: number): void {
    if (this.pendingEvents.length < 256)
      this.pendingEvents.push({ tick: this.tick, kind, xUnits, yUnits, dir, primaryId, secondaryValue });
  }

  private updateTickDigest(): void {
    const lc = this.lifecycle === "Playing" ? 0 : this.lifecycle === "Paused" ? 1 : this.lifecycle === "Victory" ? 2 : this.lifecycle === "Defeat" ? 3 : 4;
    const dr = this.defeatReason === "None" ? 0 : this.defeatReason === "CoreDestroyed" ? 1 : 2;
    const wPart = Array.from(this.wallHp).join(",");
    const activeE = this.enemies.filter((e) => e.active).sort((a, b) => a.stableId - b.stableId)
      .map((e) => `${e.stableId}:${e.typeIndex}:${e.x}:${e.y}:${e.dir}:${e.hp}:${e.aiState}:${e.stateTimer}`).join(";");
    const activeP = this.projectiles.filter((p) => p.active).sort((a, b) => a.stableId - b.stableId)
      .map((p) => `${p.stableId}:${p.isPlayer ? 1 : 0}:${p.x}:${p.y}:${p.dir}:${p.traveledUnits}`).join(";");
    const raw = `t=${this.tick}|s=${lc}|dr=${dr}|ch=${this.coreHp}|k=${this.kills}|sc=${this.score}|wb=${this.wallsBroken}|fbt=${this.firstBreachTick}|wi=${this.waveIndex}|wc=${this.wavesCompleted}|p=${this.playerAlive ? 1 : 0},${this.playerX},${this.playerY},${this.playerDir},${this.playerReserveLives},${this.playerRespawnTimer},${this.playerInvulnTicks},${this.playerFireCooldown}|w=${wPart}|e=${activeE}|pr=${activeP}`;
    this.lastTickDigest = sha256HexUtf8(raw).slice(0, 16);
    this.tickDigests.push(this.lastTickDigest);
    this.rollingDigest = sha256HexUtf8(`${this.rollingDigest}|${this.lastTickDigest}`);
  }

  private cellCenter(cell: number): number { return cell * this.unit + this.halfUnit; }
}

function aabbOverlaps(ax: number, ay: number, ahw: number, bx: number, by: number, bhw: number): boolean {
  return ax - ahw < bx + bhw && bx - bhw < ax + ahw && ay - ahw < by + bhw && by - bhw < ay + ahw;
}

function vehicleGap(ax: number, ay: number, ahw: number, bx: number, by: number, bhw: number, dir: number, cur: number): number {
  if (dir === 1 || dir === 3) {
    if (ay - ahw >= by + bhw || by - bhw >= ay + ahw) return cur;
    const gap = dir === 1 ? (bx - bhw) - (ax + ahw) : (ax - ahw) - (bx + bhw);
    return gap >= 0 && gap < cur ? gap : cur;
  }
  if (ax - ahw >= bx + bhw || bx - bhw >= ax + ahw) return cur;
  const gap = dir === 2 ? (by - bhw) - (ay + ahw) : (ay - ahw) - (by + bhw);
  return gap >= 0 && gap < cur ? gap : cur;
}

function sweepCardinalAabb(px: number, py: number, dir: number, step: number, vx: number, vy: number, hw: number): number {
  const horiz = dir === 1 || dir === 3;
  if (Math.abs((horiz ? py : px) - (horiz ? vy : vx)) > hw) return -1;
  const ap = horiz ? px : py, av = horiz ? vx : vy;
  const minA = (dir === 1 || dir === 2) ? (av - hw) - ap : ap - (av + hw);
  const maxA = (dir === 1 || dir === 2) ? (av + hw) - ap : ap - (av - hw);
  if (maxA < 0 || minA > step) return -1;
  return minA > 0 ? minA : 0;
}

// Single-source Three.js terrain synthesis directly from GridLayoutDef (eliminates duplicate wall coordinates, Spec 0394 R6).
export interface GridSceneMaterials {
  hardWall: THREE.MeshStandardMaterial;
  destructibleWall: THREE.MeshStandardMaterial;
  lowBarrier: THREE.MeshStandardMaterial;
  core: THREE.MeshStandardMaterial;
  beacon: THREE.MeshStandardMaterial;
  entryWarning: THREE.MeshStandardMaterial;
}

export function buildGridSceneNodes(
  three: typeof THREE,
  scene: THREE.Scene,
  grid: GridLayoutDef,
  mats: GridSceneMaterials,
  bindFn: (nodeName: string, obj: THREE.Object3D, entityGuid: string, role: "protected" | "writable" | "marker") => void
): void {
  const cs = grid.cellSize;
  const ox = grid.originWorld[0], oy = grid.originWorld[1], oz = grid.originWorld[2];
  const cellX = (cx: number): number => ox + (cx + 0.5) * cs;
  const cellZ = (cy: number): number => oz + (cy + 0.5) * cs;

  grid.hardRects.forEach((r, i) => {
    const mesh = new three.Mesh(new three.BoxGeometry(r.w * cs, cs, r.h * cs), mats.hardWall);
    mesh.name = `grid_hard_${i}`;
    mesh.position.set(ox + (r.x + r.w * 0.5) * cs, oy + cs * 0.5, oz + (r.y + r.h * 0.5) * cs);
    scene.add(mesh);
  });

  grid.destructibleWalls.forEach((w, i) => {
    const mesh = new three.Mesh(new three.BoxGeometry(cs * 0.96, cs * 0.85, cs * 0.96), mats.destructibleWall);
    const name = w.id ? `grid_wall_${w.id}` : `grid_wall_${i}`;
    mesh.name = name;
    mesh.position.set(cellX(w.x), oy + cs * 0.425, cellZ(w.y));
    scene.add(mesh);
    if (w.entityGuid) bindFn(name, mesh, w.entityGuid, "writable");
  });

  grid.lowBarriers.forEach((lb, i) => {
    const mesh = new three.Mesh(new three.BoxGeometry(cs * 0.96, cs * 0.25, cs * 0.96), mats.lowBarrier);
    mesh.name = `grid_low_${i}`;
    mesh.position.set(cellX(lb.x), oy + cs * 0.125, cellZ(lb.y));
    scene.add(mesh);
  });

  const coreMesh = new three.Mesh(new three.BoxGeometry(cs * 0.9, cs * 0.9, cs * 0.9), mats.core);
  coreMesh.name = "grid_core";
  coreMesh.position.set(cellX(grid.core.x), oy + cs * 0.45, cellZ(grid.core.y));
  scene.add(coreMesh);
  if (grid.core.entityGuid) bindFn("grid_core", coreMesh, grid.core.entityGuid, "protected");

  if (grid.core.beaconEntityGuid) {
    const beacon = new three.Mesh(new three.BoxGeometry(cs * 0.35, cs * 0.35, cs * 0.35), mats.beacon);
    beacon.name = "grid_core_beacon";
    beacon.position.set(cellX(grid.core.x), oy + cs * 1.15, cellZ(grid.core.y));
    scene.add(beacon);
    bindFn("grid_core_beacon", beacon, grid.core.beaconEntityGuid, "marker");
  }

  grid.entries.forEach((e) => {
    if (!e.warningEntityGuid) return;
    const marker = new three.Mesh(new three.BoxGeometry(cs * 0.45, cs * 0.15, cs * 0.45), mats.entryWarning);
    const name = `grid_entry_${e.id}`;
    marker.name = name;
    marker.position.set(cellX(e.x), oy + cs * 0.08, cellZ(e.y));
    scene.add(marker);
    bindFn(name, marker, e.warningEntityGuid, "marker");
  });
}
