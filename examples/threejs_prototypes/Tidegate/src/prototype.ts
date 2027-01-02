// Tidegate (21x13) reference prototype demonstrating atlantis.behavior_ir/3 mode="gridAction"
// (single-source buildGridSceneNodes, 3 multi-entry waves, heavy/scout enemies, single/double breach,
// shallow canals, concurrent multi-key held input, preset VFX/Audio & ruleAssertions; Spec 0394 M3).
import * as THREE from "three";
import { definePrototype, type PrototypeBuilder } from "./sdk/define_prototype.js";
import type { BehaviorInputEvent, BehaviorInputBinding } from "./sdk/behavior_ir_v2.js";
import { buildGridSceneNodes, type GridActionDocument } from "./sdk/grid_action_v3.js";

export const TIDEGATE_GUIDS = {
  scene: "39410000-0000-4000-8000-000000000001",
  camera: "39410000-0000-4000-8000-000000000002",
  sunLight: "39410000-0000-4000-8000-000000000003",
  wallCenterOuter: "39410000-0000-4000-8000-000000000101",
  wallCenterInner: "39410000-0000-4000-8000-000000000102",
  wallWestSluice: "39410000-0000-4000-8000-000000000103",
  wallEastSluice: "39410000-0000-4000-8000-000000000104",
  core: "39410000-0000-4000-8000-000000000201",
  coreBeacon: "39410000-0000-4000-8000-000000000202",
  entryWarnW: "39410000-0000-4000-8000-000000000211",
  entryWarnC: "39410000-0000-4000-8000-000000000212",
  entryWarnE: "39410000-0000-4000-8000-000000000213",
  tplPlayer: "39410000-0000-4000-8000-000000000301",
  tplScout: "39410000-0000-4000-8000-000000000302",
  tplHeavy: "39410000-0000-4000-8000-000000000303",
  tplPlayerShell: "39410000-0000-4000-8000-000000000304",
  tplEnemyShell: "39410000-0000-4000-8000-000000000305",
} as const;

export interface TidegateBuilt {
  prototype: PrototypeBuilder;
  scene: THREE.Scene;
  camera: THREE.PerspectiveCamera;
  behavior: GridActionDocument;
  inputStreams: Record<string, BehaviorInputEvent[]>;
  templates: {
    player: THREE.Mesh;
    scout: THREE.Mesh;
    heavy: THREE.Mesh;
    playerShell: THREE.Mesh;
    enemyShell: THREE.Mesh;
  };
}

export function buildTidegatePrototype(): TidegateBuilt {
  const scene = new THREE.Scene();
  scene.name = "tidegate_root";

  const camera = new THREE.PerspectiveCamera(46, 16 / 9, 0.2, 120);
  camera.name = "main_camera";
  camera.position.set(0, 17.5, 9.2);
  camera.lookAt(0, 0, 0.2);
  scene.add(camera);

  const sun = new THREE.DirectionalLight(0xfff4e0, 2.2);
  sun.name = "sun_light";
  sun.position.set(8, 18, 10);
  scene.add(sun);

  // Arena floor deck (21 x 13 m).
  const floorMat = new THREE.MeshStandardMaterial({ color: 0x182536, roughness: 0.88, metalness: 0.12 });
  const floor = new THREE.Mesh(new THREE.BoxGeometry(21.4, 0.2, 13.4), floorMat);
  floor.name = "arena_floor";
  floor.position.set(0, -0.1, 0);
  scene.add(floor);

  const inputBindings: BehaviorInputBinding[] = [
    { actionId: "moveN", keyHints: ["W", "UpArrow"], kind: "moveN" },
    { actionId: "moveE", keyHints: ["D", "RightArrow"], kind: "moveE" },
    { actionId: "moveS", keyHints: ["S", "DownArrow"], kind: "moveS" },
    { actionId: "moveW", keyHints: ["A", "LeftArrow"], kind: "moveW" },
    { actionId: "fire", keyHints: ["Space"], touchZone: "right_fire", kind: "fire" },
    { actionId: "pause", keyHints: ["P"], touchZone: "top_right_pause", kind: "pause" },
    { actionId: "restart", keyHints: ["R"], touchZone: "top_right_restart", kind: "restart" },
    { actionId: "exit", keyHints: ["Escape"], kind: "exit" },
  ];

  const behavior: GridActionDocument = {
    schema: "atlantis.behavior_ir/3",
    version: 3,
    mode: "gridAction",
    tickRateHz: 60,
    maxTicks: 900,
    checkpointIntervalTicks: 90,
    rng: { algorithm: "xorshift64star", seed: 20270394 },
    grid: {
      cols: 21,
      rows: 13,
      unitsPerCell: 240,
      cellSize: 1.0,
      originWorld: [-10.5, 0.0, -6.5],
      hardRects: [
        { x: 4, y: 3, w: 2, h: 4 },
        { x: 15, y: 3, w: 2, h: 4 },
        { x: 8, y: 5, w: 2, h: 1 },
        { x: 11, y: 5, w: 2, h: 1 },
        { x: 3, y: 9, w: 2, h: 1 },
        { x: 16, y: 9, w: 2, h: 1 },
      ],
      destructibleWalls: [
        { id: "center_outer", x: 10, y: 5, hp: 2, entityGuid: TIDEGATE_GUIDS.wallCenterOuter },
        { id: "center_inner", x: 10, y: 6, hp: 2, entityGuid: TIDEGATE_GUIDS.wallCenterInner },
        { id: "west_sluice", x: 6, y: 5, hp: 1, entityGuid: TIDEGATE_GUIDS.wallWestSluice },
        { id: "east_sluice", x: 14, y: 5, hp: 1, entityGuid: TIDEGATE_GUIDS.wallEastSluice },
      ],
      lowBarriers: [
        { x: 8, y: 10 },
        { x: 9, y: 10 },
        { x: 11, y: 10 },
        { x: 12, y: 10 },
      ],
      core: {
        x: 10,
        y: 11,
        hp: 4,
        halfExtentUnits: 100,
        entityGuid: TIDEGATE_GUIDS.core,
        beaconEntityGuid: TIDEGATE_GUIDS.coreBeacon,
      },
      playerSpawn: { x: 10, y: 8, facing: "N" },
      entries: [
        { id: "north_w", x: 2, y: 0, facing: "S", warningEntityGuid: TIDEGATE_GUIDS.entryWarnW },
        { id: "north_c", x: 10, y: 0, facing: "S", warningEntityGuid: TIDEGATE_GUIDS.entryWarnC },
        { id: "north_e", x: 18, y: 0, facing: "S", warningEntityGuid: TIDEGATE_GUIDS.entryWarnE },
      ],
    },
    player: {
      speedUnitsPerTick: 12,
      halfExtentUnits: 88,
      fireCooldownTicks: 10,
      turnBufferTicks: 6,
      centerSnapUnits: 28,
      dirTieOrder: ["N", "E", "S", "W"],
      reserveLives: 2,
      respawnDelayTicks: 60,
      respawnInvulnTicks: 90,
      maxActiveProjectiles: 4,
      recoilTicks: 6,
      presentationKey: "player_tank",
    },
    projectiles: {
      maxPool: 64,
      player: { speedUnitsPerTick: 48, maxRangeUnits: 4800, damage: 1, canBreakWalls: true, presentationKey: "player_shell" },
      enemy: { speedUnitsPerTick: 36, maxRangeUnits: 4800, damage: 1, canBreakWalls: false, presentationKey: "enemy_shell" },
    },
    enemyTypes: {
      scout: {
        hp: 1,
        speedUnitsPerTick: 10,
        halfExtentUnits: 88,
        aimTicks: 45,
        shootCooldownTicks: 120,
        maxRangeCells: 7,
        damage: 1,
        reward: 100,
        rerouteWaitTicks: 30,
        presentationKey: "enemy_scout",
      },
      heavy: {
        hp: 3,
        speedUnitsPerTick: 6,
        halfExtentUnits: 96,
        aimTicks: 50,
        shootCooldownTicks: 135,
        maxRangeCells: 7,
        damage: 1,
        reward: 250,
        rerouteWaitTicks: 30,
        presentationKey: "enemy_heavy",
      },
    },
    waveDirector: {
      waves: [
        {
          id: "wave_1",
          warningTicks: 30,
          gapTicks: 40,
          interWaveTicks: 45,
          firstEnemyHoldTicks: 15,
          spawns: [
            { entryId: "north_c", enemyType: "scout", count: 2 },
            { entryId: "north_w", enemyType: "scout", count: 1 },
          ],
        },
        {
          id: "wave_2",
          warningTicks: 30,
          gapTicks: 36,
          interWaveTicks: 50,
          firstEnemyHoldTicks: 0,
          spawns: [
            { entryId: "north_e", enemyType: "scout", count: 2 },
            { entryId: "north_c", enemyType: "heavy", count: 1 },
          ],
        },
        {
          id: "wave_3",
          warningTicks: 36,
          gapTicks: 32,
          interWaveTicks: 0,
          firstEnemyHoldTicks: 0,
          spawns: [
            { entryId: "north_w", enemyType: "heavy", count: 1 },
            { entryId: "north_c", enemyType: "scout", count: 2 },
            { entryId: "north_e", enemyType: "heavy", count: 1 },
          ],
        },
      ],
    },
    lifecycle: { restartPolicy: "postTerminalOnly", allowDebugRestart: true },
    touchStick: { centerX: 0.16, centerY: 0.78, radius: 0.12, deadZone: 0.2 },
    ruleAssertions: [
      { name: "core_not_negative", when: "onTerminal", metric: "coreHp", op: ">=", expected: 0 },
      { name: "wave_progressed", when: "onTerminal", metric: "waveIndex", op: ">=", expected: 1 },
      { name: "first_breach_logged", when: "onEvent", eventKind: "WallDestroyed", metric: "firstBreachTick", op: ">=", expected: 1 },
    ],
    presentation: {
      actorMeshes: {
        player_tank: TIDEGATE_GUIDS.tplPlayer,
        enemy_scout: TIDEGATE_GUIDS.tplScout,
        enemy_heavy: TIDEGATE_GUIDS.tplHeavy,
        player_shell: TIDEGATE_GUIDS.tplPlayerShell,
        enemy_shell: TIDEGATE_GUIDS.tplEnemyShell,
      },
      hud: { showWave: true, showEnemies: true, showCoreHp: true, showLives: true, showScore: true },
      events: {
        PlayerFired: { vfxAsset: "preset:muzzle", audioAsset: "preset:shot" },
        EnemyFired: { vfxAsset: "preset:muzzle_enemy", audioAsset: "preset:enemy_shot" },
        ShotBlockedHardWall: { vfxAsset: "preset:spark", audioAsset: "preset:ricochet" },
        ShotBlockedInvuln: { vfxAsset: "preset:spark_cyan", audioAsset: "preset:ricochet" },
        WallDamaged: { vfxAsset: "preset:spark", audioAsset: "preset:wall_hit" },
        WallDestroyed: { vfxAsset: "preset:debris", audioAsset: "preset:wall_break" },
        EnemyDestroyed: { vfxAsset: "preset:explosion", audioAsset: "preset:explode" },
        PlayerDestroyed: { vfxAsset: "preset:explosion", audioAsset: "preset:player_hit" },
        PlayerRespawned: { vfxAsset: "preset:respawn", audioAsset: "preset:respawn" },
        CoreDamaged: { vfxAsset: "preset:core_hit", audioAsset: "preset:core_hit" },
        EntryWarning: { vfxAsset: "preset:warning", audioAsset: "preset:warning" },
        OutcomeChanged: { audioAsset: "preset:outcome" },
      },
    },
    inputBindings,
    policies: {
      flank_no_breach: { mode: "inputStream", inputStream: "flank_no_breach" },
      center_breach: { mode: "inputStream", inputStream: "center_breach" },
    },
  };

  // Two contrasting tactical multi-key held replays (flanking without breach vs immediate double center-gate breach).
  const inputStreams: Record<string, BehaviorInputEvent[]> = {
    flank_no_breach: [
      { tick: 1, sequence: 0, actionId: "moveW", value: 1, phase: "press" },
      { tick: 61, sequence: 0, actionId: "moveW", value: 0, phase: "release" },
      { tick: 61, sequence: 1, actionId: "moveN", value: 1, phase: "press" },
      { tick: 161, sequence: 0, actionId: "moveN", value: 0, phase: "release" },
      { tick: 161, sequence: 1, actionId: "moveE", value: 1, phase: "press" },
      { tick: 161, sequence: 2, actionId: "fire", value: 1, phase: "press" },
      { tick: 210, sequence: 0, actionId: "moveE", value: 0, phase: "release" },
      { tick: 360, sequence: 0, actionId: "moveW", value: 1, phase: "press" },
      { tick: 440, sequence: 0, actionId: "moveW", value: 0, phase: "release" },
      { tick: 440, sequence: 1, actionId: "moveE", value: 1, phase: "press" },
      { tick: 520, sequence: 0, actionId: "moveE", value: 0, phase: "release" },
    ],
    center_breach: [
      { tick: 1, sequence: 0, actionId: "fire", value: 1, phase: "press" },
      { tick: 65, sequence: 0, actionId: "moveN", value: 1, phase: "press" },
      { tick: 155, sequence: 0, actionId: "moveN", value: 0, phase: "release" },
      { tick: 260, sequence: 0, actionId: "moveW", value: 1, phase: "press" },
      { tick: 295, sequence: 0, actionId: "moveW", value: 0, phase: "release" },
      { tick: 295, sequence: 1, actionId: "moveE", value: 1, phase: "press" },
      { tick: 365, sequence: 0, actionId: "moveE", value: 0, phase: "release" },
      { tick: 365, sequence: 1, actionId: "moveW", value: 1, phase: "press" },
      { tick: 400, sequence: 0, actionId: "moveW", value: 0, phase: "release" },
      { tick: 400, sequence: 1, actionId: "moveN", value: 1, phase: "press" },
      { tick: 420, sequence: 0, actionId: "moveN", value: 0, phase: "release" },
    ],
  };

  const proto = definePrototype({
    name: "Tidegate",
    tickRateHz: 60,
    totalTicks: 900,
    activeCameraNode: "main_camera",
    entrySceneGuid: TIDEGATE_GUIDS.scene,
  });

  proto
    .bind("main_camera", camera, { entityGuid: TIDEGATE_GUIDS.camera, role: "camera" })
    .bind("sun_light", sun, { entityGuid: TIDEGATE_GUIDS.sunLight, role: "light" });

  // Synthesize all grid walls, sluices, canals, core, beacon & entry lamps from a single coordinate source.
  buildGridSceneNodes(
    THREE,
    scene,
    behavior.grid,
    {
      hardWall: new THREE.MeshStandardMaterial({ color: 0x475569, roughness: 0.72, metalness: 0.25 }),
      destructibleWall: new THREE.MeshStandardMaterial({ color: 0xb45309, roughness: 0.80, metalness: 0.12 }),
      lowBarrier: new THREE.MeshStandardMaterial({ color: 0x0e7490, roughness: 0.35, metalness: 0.20 }),
      core: new THREE.MeshStandardMaterial({ color: 0x0284c7, roughness: 0.32, metalness: 0.45 }),
      beacon: new THREE.MeshStandardMaterial({ color: 0xfacc15, emissive: 0xf59e0b, emissiveIntensity: 1.4, roughness: 0.25, metalness: 0.6 }),
      entryWarning: new THREE.MeshStandardMaterial({ color: 0x991b1b, roughness: 0.4, metalness: 0.3 }),
    },
    (nodeName, obj, entityGuid, role) => {
      proto.bind(nodeName, obj, { entityGuid, role });
    }
  );

  // Pooled actor templates (hidden below arena in static scene; cloned/pooled dynamically by host).
  const makeTemplate = (name: string, w: number, h: number, d: number, color: number, guid: string, x: number): THREE.Mesh => {
    const mesh = new THREE.Mesh(
      new THREE.BoxGeometry(w, h, d),
      new THREE.MeshStandardMaterial({ color, roughness: 0.42, metalness: 0.38 })
    );
    mesh.name = name;
    mesh.position.set(x, -12, 0);
    scene.add(mesh);
    proto.bind(name, mesh, { entityGuid: guid, role: "marker" });
    return mesh;
  };

  const tplPlayer = makeTemplate("tpl_player_tank", 0.72, 0.46, 0.82, 0x22d3ee, TIDEGATE_GUIDS.tplPlayer, -4);
  const tplScout = makeTemplate("tpl_enemy_scout", 0.68, 0.42, 0.76, 0xf59e0b, TIDEGATE_GUIDS.tplScout, -2);
  const tplHeavy = makeTemplate("tpl_enemy_heavy", 0.82, 0.56, 0.90, 0xef4444, TIDEGATE_GUIDS.tplHeavy, 0);
  const tplPlayerShell = makeTemplate("tpl_player_shell", 0.20, 0.20, 0.38, 0xfef08a, TIDEGATE_GUIDS.tplPlayerShell, 2);
  const tplEnemyShell = makeTemplate("tpl_enemy_shell", 0.20, 0.20, 0.36, 0xfb7185, TIDEGATE_GUIDS.tplEnemyShell, 4);

  const schedule = {
    schema: "atlantis.rules.schedule/1" as const,
    handlerRegistryVersion: 1,
    tickRateHz: 60,
    scheduleEndTick: 900,
    tailObservationTicks: 0,
    maxItemsPerTick: 4,
    items: [],
  };
  const protection = {
    schema: "atlantis.rules.protection/1" as const,
    policyVersion: 1,
    sceneGuid: TIDEGATE_GUIDS.scene,
    protectedEntities: [
      {
        entityGuid: TIDEGATE_GUIDS.core,
        label: "grid_core",
        locks: ["transform", "components", "delete", "ancestors"],
        expectedWorldPosition: [0.0, 0.45, 5.0] as [number, number, number],
      },
    ],
    writableEntities: [
      {
        entityGuid: TIDEGATE_GUIDS.wallCenterOuter,
        label: "grid_wall_center_outer",
        allowedFields: ["position", "rotation", "scale"],
      },
      {
        entityGuid: TIDEGATE_GUIDS.wallCenterInner,
        label: "grid_wall_center_inner",
        allowedFields: ["position", "rotation", "scale"],
      },
    ],
    protectedGroupIds: ["wave_1"],
    editableScheduleWindow: { groupId: "wave_1", startTick: 0, endTick: 900, allowedItemFields: ["atTick", "subGroupId"] },
  };

  proto.useRules({
    schedule,
    protection,
    behavior,
    input: inputBindings,
    inputStreams,
  });

  return {
    prototype: proto,
    scene,
    camera,
    behavior,
    inputStreams,
    templates: {
      player: tplPlayer,
      scout: tplScout,
      heavy: tplHeavy,
      playerShell: tplPlayerShell,
      enemyShell: tplEnemyShell,
    },
  };
}
