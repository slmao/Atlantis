// HarborRush: 3-channel naval defense prototype (HR-Play, HR-1K 1,000-unit sustained load, HR-3K diagnostic) built on templates/threejs_prototype SDK (Spec 0376 R1).
import * as THREE from "three";
import { definePrototype, type PrototypeBuilder } from "./sdk/define_prototype.js";
import type { BehaviorInputEvent, BehaviorScheduleDocument, BehaviorScheduleItem } from "./sdk/behavior_ir_v2.js";

export const SCENE_GUID = "37600000-0000-4000-8000-000000000001";
const SUN_GUID = "37600000-0000-4000-8000-000000000101";
const CAM_GUID = "37600000-0000-4000-8000-000000000102";
const PIER_ROOT_GUID = "37600000-0000-4000-8000-000000000105";
const CORE_GUID = "37600000-0000-4000-8000-000000000201";
const BEACON_GUID = "37600000-0000-4000-8000-000000000202";
const SENTRY_N_GUID = "37600000-0000-4000-8000-000000000203";
const SENTRY_S_GUID = "37600000-0000-4000-8000-000000000204";
const BARRAGE_N_GUID = "37600000-0000-4000-8000-000000000301";
const BARRAGE_S_GUID = "37600000-0000-4000-8000-000000000302";
const BREACH_ZONE_GUID = "37600000-0000-4000-8000-000000000401";
const BONUS_ZONE_GUID = "37600000-0000-4000-8000-000000000402";
export const SKIFF_TPL_GUID = "37600000-0000-4000-8000-000000000501";
export const BARGE_TPL_GUID = "37600000-0000-4000-8000-000000000502";

// 3 harbor channels split into 13 + 14 + 13 = 40 tracks (dZ=0.46) so 1,000 HR-1K hulls have zero same-lane or cross-lane overlap (Spec 0384 R3 / M2).
const LANE_Z = [
  -9.38, -8.92, -8.46, -8.00, -7.54, -7.08, -6.62, -6.16, -5.70, -5.24, -4.78, -4.32, -3.86,
  -2.99, -2.53, -2.07, -1.61, -1.15, -0.69, -0.23, 0.23, 0.69, 1.15, 1.61, 2.07, 2.53, 2.99,
  3.86, 4.32, 4.78, 5.24, 5.70, 6.16, 6.62, 7.08, 7.54, 8.00, 8.46, 8.92, 9.38,
];

function buildHrPlaySchedule(): BehaviorScheduleDocument {
  const items: BehaviorScheduleItem[] = [];
  const waves: Array<{ phaseId: string; subGroupId: string; startTick: number; count: number; step: number; dwell: number }> = [
    { phaseId: "phase_1", subGroupId: "p1_recon", startTick: 30, count: 6, step: 45, dwell: 480 },
    { phaseId: "phase_1", subGroupId: "p1_flank", startTick: 330, count: 6, step: 40, dwell: 450 },
    { phaseId: "phase_2", subGroupId: "p2_surge_a", startTick: 660, count: 6, step: 35, dwell: 430 },
    { phaseId: "phase_2", subGroupId: "p2_surge_b", startTick: 960, count: 6, step: 35, dwell: 410 },
  ];
  let idx = 0;
  for (const w of waves) {
    for (let i = 0; i < w.count; ++i) {
      idx++;
      const isBarge = (idx % 3) === 0;
      const lane = (idx * 3 + i) % LANE_Z.length;
      items.push({
        itemId: `hrp_${String(idx).padStart(2, "0")}`,
        phaseId: w.phaseId,
        subGroupId: w.subGroupId,
        atTick: w.startTick + i * w.step,
        kind: isBarge ? "barge" : "skiff",
        lane,
        maxHp: isBarge ? 72 : 38,
        reward: isBarge ? 25 : 14,
        maxDwellTicks: w.dwell,
      });
    }
  }
  return {
    schema: "atlantis.rules.schedule/1",
    handlerRegistryVersion: 1,
    tickRateHz: 60,
    scheduleEndTick: 1620,
    tailObservationTicks: 180,
    maxItemsPerTick: 4,
    items,
  };
}

// Non-overlapping armada schedule: spawns shipsPerLane per lane across ticks 1..300 so ticks 301..900 hold 100% alive non-overlapping units (M2).
function buildArmadaSchedule(shipsPerLane: number, intervalTicks: number, prefix: string): BehaviorScheduleDocument {
  const rawItems: BehaviorScheduleItem[] = [];
  let seq = 0;
  for (let wave = 0; wave < shipsPerLane; ++wave) {
    for (let lane = 0; lane < LANE_Z.length; ++lane) {
      seq++;
      const atTick = 1 + wave * intervalTicks + (lane % intervalTicks);
      const isBarge = (lane % 2) === 0;
      rawItems.push({
        itemId: `${prefix}_${String(seq).padStart(4, "0")}`,
        phaseId: atTick <= 150 ? "phase_1" : "phase_2",
        subGroupId: atTick <= 150 ? "p1_armada" : "p2_armada",
        atTick,
        kind: isBarge ? "barge" : "skiff",
        lane,
        maxHp: isBarge ? 70 : 40,
        reward: isBarge ? 20 : 12,
        // Matched effective speed (~0.0333 units/tick) keeps 12-tick spacing = 0.400 > barge hull 0.36 & skiff hull 0.34 with 0 overlaps!
        maxDwellTicks: isBarge ? 1046 : 1230,
      });
    }
  }
  rawItems.sort((a, b) => (a.atTick - b.atTick) || (a.lane - b.lane));
  const maxPerTick = Math.ceil(LANE_Z.length / intervalTicks);
  return {
    schema: "atlantis.rules.schedule/1",
    handlerRegistryVersion: 1,
    tickRateHz: 60,
    scheduleEndTick: 1620,
    tailObservationTicks: 180,
    maxItemsPerTick: maxPerTick,
    items: rawItems,
  };
}

// Identical canonical {tick, sequence, actionId, value} event sequence used by both keyboard/mouse and equivalent touch replay streams.
function buildCanonicalHumanEvents(): BehaviorInputEvent[] {
  return [
    { tick: 360, sequence: 0, actionId: "barrage_north", value: 1 },
    { tick: 470, sequence: 0, actionId: "barrage_south", value: 1 },
    { tick: 620, sequence: 0, actionId: "barrage_north", value: 1 },
    { tick: 740, sequence: 0, actionId: "barrage_south", value: 1 },
    { tick: 910, sequence: 0, actionId: "barrage_north", value: 1 },
    { tick: 1050, sequence: 0, actionId: "barrage_south", value: 1 },
    { tick: 1210, sequence: 0, actionId: "barrage_north", value: 1 },
    { tick: 1360, sequence: 0, actionId: "barrage_south", value: 1 },
  ];
}

export interface HarborRushBuild {
  prototype: PrototypeBuilder;
  scene: THREE.Scene;
  camera: THREE.PerspectiveCamera;
  skiffMesh: THREE.Mesh;
  bargeMesh: THREE.Mesh;
  workloads: Record<string, BehaviorScheduleDocument>;
}

export function buildHarborRushPrototype(): HarborRushBuild {
  const scene = new THREE.Scene();

  const sun = new THREE.DirectionalLight(0xf6f9ff, 3.1);
  sun.rotation.set(-0.62, 2.15, 0);
  scene.add(sun);

  // Fixed top-down harbor camera framing X in [-16.5, +24.5], Z in [-9.38, +9.38] cleanly inside 16:9 viewport (|ndc| <= 0.85).
  const camera = new THREE.PerspectiveCamera(52, 16 / 9, 0.5, 180);
  camera.position.set(3, 29, 21);
  camera.rotation.set(-0.96, 0, 0);
  scene.add(camera);

  const water = new THREE.Mesh(
    new THREE.BoxGeometry(48, 0.4, 23),
    new THREE.MeshStandardMaterial({ name: "harbor_water_mat", color: 0x0b2540, roughness: 0.72, metalness: 0.12 }),
  );
  water.name = "harbor_water";
  water.position.set(3.5, -0.2, 0);
  scene.add(water);

  const concreteMat = new THREE.MeshStandardMaterial({ name: "pier_concrete_mat", color: 0x475569, roughness: 0.85, metalness: 0.05 });
  const jettyMat = new THREE.MeshStandardMaterial({ name: "channel_jetty_mat", color: 0x1e3a5f, emissive: 0x0ea5e9, emissiveIntensity: 0.45, roughness: 0.5 });

  const addStaticBox = (name: string, sx: number, sy: number, sz: number, x: number, y: number, z: number, mat: THREE.Material): void => {
    const m = new THREE.Mesh(new THREE.BoxGeometry(sx, sy, sz), mat);
    m.name = name;
    m.position.set(x, y, z);
    scene.add(m);
  };
  addStaticBox("north_breakwater", 46, 1.2, 1.4, 3.5, 0.6, -10.5, concreteMat);
  addStaticBox("south_breakwater", 46, 1.2, 1.4, 3.5, 0.6, 10.5, concreteMat);
  addStaticBox("west_seawall", 2.0, 1.5, 22.4, -18.5, 0.75, 0, concreteMat);
  addStaticBox("channel_divider_north", 38, 0.5, 0.44, 5.0, 0.25, -3.42, jettyMat);
  addStaticBox("channel_divider_south", 38, 0.5, 0.44, 5.0, 0.25, 3.42, jettyMat);

  // Hierarchical defense pier root exercising parent-child 4x4 affine transforms.
  const pierRoot = new THREE.Object3D();
  pierRoot.position.set(-15.0, 0, 0);
  scene.add(pierRoot);

  const core = new THREE.Mesh(
    new THREE.BoxGeometry(1.8, 3.6, 1.8),
    new THREE.MeshStandardMaterial({ name: "harbor_core_mat", color: 0x38bdf8, emissive: 0x38bdf8, emissiveIntensity: 1.9, roughness: 0.3 }),
  );
  core.position.set(-1.0, 1.8, 0.0); // world (-16.0, 1.8, 0.0)
  pierRoot.add(core);

  const beacon = new THREE.Mesh(
    new THREE.BoxGeometry(1.3, 2.8, 1.3),
    new THREE.MeshStandardMaterial({ name: "pier_beacon_mat", color: 0x2dd4bf, emissive: 0x2dd4bf, emissiveIntensity: 1.5, roughness: 0.35 }),
  );
  beacon.position.set(-0.5, 1.4, 4.8); // world (-15.5, 1.4, 4.8)
  pierRoot.add(beacon);

  const sentryMat = new THREE.MeshStandardMaterial({ name: "sentry_mat", color: 0x34d399, emissive: 0x10b981, emissiveIntensity: 0.9, roughness: 0.4 });
  const sentryN = new THREE.Mesh(new THREE.BoxGeometry(1.3, 2.2, 1.3), sentryMat);
  sentryN.position.set(1.5, 1.1, -5.5); // world (-13.5, 1.1, -5.5)
  pierRoot.add(sentryN);

  const sentryS = new THREE.Mesh(new THREE.BoxGeometry(1.3, 2.2, 1.3), sentryMat);
  sentryS.position.set(1.5, 1.1, 5.5); // world (-13.5, 1.1, 5.5)
  pierRoot.add(sentryS);

  const barrageN = new THREE.Mesh(
    new THREE.BoxGeometry(1.2, 1.8, 1.2),
    new THREE.MeshStandardMaterial({ name: "barrage_n_mat", color: 0xfbbf24, emissive: 0xfbbf24, emissiveIntensity: 1.5, roughness: 0.38 }),
  );
  barrageN.position.set(-11.5, 0.9, -3.5);
  scene.add(barrageN);

  const barrageS = new THREE.Mesh(
    new THREE.BoxGeometry(1.2, 1.8, 1.2),
    new THREE.MeshStandardMaterial({ name: "barrage_s_mat", color: 0xf97316, emissive: 0xf97316, emissiveIntensity: 1.5, roughness: 0.38 }),
  );
  barrageS.position.set(-11.5, 0.9, 3.5);
  scene.add(barrageS);

  const breachZone = new THREE.Object3D();
  breachZone.position.set(-16.5, 0.7, 0);
  scene.add(breachZone);

  const bonusZone = new THREE.Object3D();
  bonusZone.position.set(2.0, 0.7, 0);
  scene.add(bonusZone);

  // Actor mesh templates sized for zero same-lane/cross-lane hull overlap across all 1,000 HR-1K ships (dX=0.400, dZ=0.460, Spec 0384 R3 / M2).
  const skiffMesh = new THREE.Mesh(
    new THREE.BoxGeometry(0.34, 0.44, 0.34),
    new THREE.MeshStandardMaterial({ name: "skiff_hull_mat", color: 0xf43f5e, emissive: 0xe11d48, emissiveIntensity: 1.1, roughness: 0.35 }),
  );
  skiffMesh.position.set(25.0, -5.0, -2.0);
  scene.add(skiffMesh);

  const bargeMesh = new THREE.Mesh(
    new THREE.BoxGeometry(0.36, 0.46, 0.38),
    new THREE.MeshStandardMaterial({ name: "barge_hull_mat", color: 0xfacc15, emissive: 0xd97706, emissiveIntensity: 1.0, roughness: 0.4 }),
  );
  bargeMesh.position.set(25.0, -5.0, 2.0);
  scene.add(bargeMesh);

  const hrPlay = buildHrPlaySchedule();
  const hr1k = buildArmadaSchedule(25, 12, "hr1k");
  const hr3k = buildArmadaSchedule(75, 4, "hr3k");
  const humanEvents = buildCanonicalHumanEvents();

  const prototype = definePrototype({
    name: "HarborRush",
    tickRateHz: 60,
    totalTicks: 1800,
    entrySceneGuid: SCENE_GUID,
    activeCameraNode: "main_camera",
  })
    .bind("sun_light", sun, { entityGuid: SUN_GUID, role: "light" })
    .bind("main_camera", camera, { entityGuid: CAM_GUID, role: "camera" })
    .bind("defense_pier_root", pierRoot, { entityGuid: PIER_ROOT_GUID, role: "marker" })
    .bind("harbor_core", core, { entityGuid: CORE_GUID, role: "protected" })
    .bind("pier_beacon", beacon, { entityGuid: BEACON_GUID, role: "protected" })
    .bind("sentry_north", sentryN, { entityGuid: SENTRY_N_GUID, role: "protected" })
    .bind("sentry_south", sentryS, { entityGuid: SENTRY_S_GUID, role: "protected" })
    .bind("barrage_node_north", barrageN, { entityGuid: BARRAGE_N_GUID, role: "writable" })
    .bind("barrage_node_south", barrageS, { entityGuid: BARRAGE_S_GUID, role: "writable" })
    .bind("breach_zone", breachZone, { entityGuid: BREACH_ZONE_GUID, role: "marker" })
    .bind("channel_bonus_buoy", bonusZone, { entityGuid: BONUS_ZONE_GUID, role: "marker" })
    .bind("skiff_template", skiffMesh, { entityGuid: SKIFF_TPL_GUID, role: "marker" })
    .bind("barge_template", bargeMesh, { entityGuid: BARGE_TPL_GUID, role: "marker" })
    .useRules({
      schedule: hrPlay,
      workloads: { hr_1k: hr1k, hr_3k: hr3k },
      inputStreams: { human_kbm: humanEvents, human_touch: humanEvents },
      protection: {
        schema: "atlantis.rules.protection/1",
        policyVersion: 1,
        sceneGuid: SCENE_GUID,
        protectedEntities: [
          { entityGuid: CORE_GUID, label: "harbor_core", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-16.0, 1.8, 0.0] },
          { entityGuid: BEACON_GUID, label: "pier_beacon", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-15.5, 1.4, 4.8] },
          { entityGuid: SENTRY_N_GUID, label: "sentry_north", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-13.5, 1.1, -5.5] },
          { entityGuid: SENTRY_S_GUID, label: "sentry_south", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-13.5, 1.1, 5.5] },
        ],
        writableEntities: [
          { entityGuid: BARRAGE_N_GUID, label: "barrage_node_north", allowedFields: ["position", "rotation", "scale"] },
          { entityGuid: BARRAGE_S_GUID, label: "barrage_node_south", allowedFields: ["position", "rotation", "scale"] },
        ],
        protectedGroupIds: ["phase_1"],
        editableScheduleWindow: { groupId: "phase_2", startTick: 600, endTick: 1500, allowedItemFields: ["atTick", "subGroupId"] },
      },
      behavior: {
        schema: "atlantis.behavior_ir/2",
        version: 2,
        tickRateHz: 60,
        totalTicks: 1800,
        checkpointIntervalTicks: 300,
        breachMode: "enterZone",
        rng: { algorithm: "xorshift64star", seed: 20270376 },
        variables: {
          spawned: { initial: 0, min: 0 },
          cleared: { initial: 0, min: 0 },
          breached: { initial: 0, min: 0 },
          score: { initial: 0, min: 0 },
          integrity: { initial: 100, min: 0, max: 100 },
          barragesFired: { initial: 0, min: 0 },
          buoysCleared: { initial: 0, min: 0 },
        },
        actorTypes: {
          skiff: { hpScale: 1.0, speedScale: 1.0, rewardScale: 1.0, presentationKey: "skiff_mesh" },
          barge: { hpScale: 1.2, speedScale: 0.85, rewardScale: 1.25, presentationKey: "barge_mesh" },
        },
        actorSpawn: {
          spawnX: 24.5,
          spawnY: 0.7,
          laneZ: LANE_Z,
          goalX: -16.5,
          actorHpField: "maxHp",
          actorRewardField: "reward",
          onSpawnIncrementVar: "spawned",
          onClearIncrementVar: "cleared",
          onClearAddRewardVar: "score",
          onBreachIncrementVar: "breached",
          onBreachDecrementVar: "integrity",
          onBreachPenalty: 10,
        },
        // Defenses cover x <= -6.0 so HR-1K/HR-3K units stay 100% alive across ticks 301..900 before entering live combat at tick 901+.
        emitters: [
          { entityGuid: SENTRY_N_GUID, intervalTicks: 24, damage: 16, preferredLanes: [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19], maxRange: 7.5 },
          { entityGuid: SENTRY_S_GUID, intervalTicks: 24, damage: 16, preferredLanes: [20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39], maxRange: 7.5 },
        ],
        actions: [
          { id: "barrage_north", entityGuid: BARRAGE_N_GUID, radius: 5.8, damage: 34, cooldownTicks: 105, initialDelayTicks: 60, keyHint: "1", incrementVar: "barragesFired" },
          { id: "barrage_south", entityGuid: BARRAGE_S_GUID, radius: 5.8, damage: 34, cooldownTicks: 105, initialDelayTicks: 60, keyHint: "2", incrementVar: "barragesFired" },
        ],
        policies: {
          NoOp: { mode: "none" },
          BarrageNorth: { mode: "repeat", action: "barrage_north" },
          BarrageSouth: { mode: "repeat", action: "barrage_south" },
          SweepAlt: { mode: "alternate", actions: ["barrage_north", "barrage_south"] },
        },
        triggerZones: [
          { zoneId: "harbor_breach", entityGuid: BREACH_ZONE_GUID, localCenter: [0, 0, 0], localHalfExtents: [1.2, 2.5, 10.0], layerMask: 1, tagId: 10, triggerKind: "breach", priority: 10, oneShot: false },
          { zoneId: "channel_bonus", entityGuid: BONUS_ZONE_GUID, localCenter: [0, 0, 0], localHalfExtents: [0.8, 2.5, 10.0], layerMask: 1, tagId: 20, triggerKind: "bonus", priority: 5, oneShot: true, onEnterIncrementVar: "buoysCleared", onEnterAddVar: "score", onEnterDelta: 25 },
        ],
        observedEntities: [
          { entityGuid: CORE_GUID, activeIfVarPositive: "integrity" },
          { entityGuid: BARRAGE_N_GUID },
          { entityGuid: BARRAGE_S_GUID },
        ],
      },
      presentation: {
        actorMeshes: { skiff_mesh: SKIFF_TPL_GUID, barge_mesh: BARGE_TPL_GUID },
        hudCounters: ["score", "cleared", "breached", "integrity", "buoysCleared"],
        hitVfxId: "barrage_splash",
        hitAudioId: "barrage_blast",
      },
      input: [
        { actionId: "barrage_north", keyHints: ["1", "Q"], touchZone: "top_half" },
        { actionId: "barrage_south", keyHints: ["2", "E"], touchZone: "bottom_half" },
      ],
    });

  return { prototype, scene, camera, skiffMesh, bargeMesh, workloads: { baseline: hrPlay, hr_1k: hr1k, hr_3k: hr3k } };
}
