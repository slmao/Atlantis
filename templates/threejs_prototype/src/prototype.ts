// Self-contained starter prototype demonstrating definePrototype() + atlantis.behavior_ir/2 (enterZone, xorshift64star, actorTypes).
import * as THREE from "three";
import { definePrototype, type PrototypeBuilder } from "./sdk/define_prototype.js";

export const SCENE_GUID = "37500000-0000-4000-8000-000000000001";
const SUN_GUID = "37500000-0000-4000-8000-000000000101";
const CAM_GUID = "37500000-0000-4000-8000-000000000102";
const CORE_GUID = "37500000-0000-4000-8000-000000000201";
const SENTRY_GUID = "37500000-0000-4000-8000-000000000202";
const NODE_A_GUID = "37500000-0000-4000-8000-000000000301";
const NODE_B_GUID = "37500000-0000-4000-8000-000000000302";
const BREACH_ZONE_GUID = "37500000-0000-4000-8000-000000000401";
const BONUS_ZONE_GUID = "37500000-0000-4000-8000-000000000402";

export function buildStarterPrototype(): { prototype: PrototypeBuilder; scene: THREE.Scene; camera: THREE.PerspectiveCamera } {
  const scene = new THREE.Scene();

  const sun = new THREE.DirectionalLight(0xf5f8ff, 3.0);
  sun.rotation.set(-0.6, 2.1, 0);
  scene.add(sun);

  const camera = new THREE.PerspectiveCamera(55, 16 / 9, 0.5, 120);
  camera.position.set(0, 14, 16);
  camera.rotation.set(-0.65, 0, 0);
  scene.add(camera);

  const floor = new THREE.Mesh(
    new THREE.BoxGeometry(24, 0.5, 12),
    new THREE.MeshStandardMaterial({ name: "floor_mat", color: 0x334155, roughness: 0.85, metalness: 0.05 }),
  );
  floor.name = "arena_floor";
  floor.position.set(0, -0.25, 0);
  scene.add(floor);

  const core = new THREE.Mesh(
    new THREE.BoxGeometry(1.4, 2.4, 1.4),
    new THREE.MeshStandardMaterial({ name: "core_mat", color: 0x38bdf8, emissive: 0x38bdf8, emissiveIntensity: 1.8, roughness: 0.35 }),
  );
  core.position.set(-7.5, 1.2, 0);
  scene.add(core);

  const sentry = new THREE.Mesh(
    new THREE.BoxGeometry(1.0, 1.8, 1.0),
    new THREE.MeshStandardMaterial({ name: "sentry_mat", color: 0x34d399, roughness: 0.45 }),
  );
  sentry.position.set(-2.5, 0.9, -2.5);
  scene.add(sentry);

  const nodeA = new THREE.Mesh(
    new THREE.BoxGeometry(1.0, 1.4, 1.0),
    new THREE.MeshStandardMaterial({ name: "node_mat", color: 0xfbbf24, emissive: 0xfbbf24, emissiveIntensity: 1.4, roughness: 0.4 }),
  );
  nodeA.position.set(1.5, 0.7, -2.5);
  scene.add(nodeA);

  const nodeB = new THREE.Mesh(
    new THREE.BoxGeometry(1.0, 1.4, 1.0),
    new THREE.MeshStandardMaterial({ name: "node_mat_b", color: 0xf59e0b, emissive: 0xf59e0b, emissiveIntensity: 1.4, roughness: 0.4 }),
  );
  nodeB.position.set(1.5, 0.7, 2.5);
  scene.add(nodeB);

  const breachZone = new THREE.Object3D();
  breachZone.position.set(-7.5, 0.8, 0);
  scene.add(breachZone);

  const bonusZone = new THREE.Object3D();
  bonusZone.position.set(0.0, 0.8, 0);
  scene.add(bonusZone);

  const prototype = definePrototype({
    name: "StarterRelay",
    tickRateHz: 60,
    totalTicks: 600,
    entrySceneGuid: SCENE_GUID,
    activeCameraNode: "main_camera",
  })
    .bind("sun_light", sun, { entityGuid: SUN_GUID, role: "light" })
    .bind("main_camera", camera, { entityGuid: CAM_GUID, role: "camera" })
    .bind("relay_core", core, { entityGuid: CORE_GUID, role: "protected" })
    .bind("sentry_north", sentry, { entityGuid: SENTRY_GUID, role: "protected" })
    .bind("pulse_node_north", nodeA, { entityGuid: NODE_A_GUID, role: "writable" })
    .bind("pulse_node_south", nodeB, { entityGuid: NODE_B_GUID, role: "writable" })
    .bind("breach_zone", breachZone, { entityGuid: BREACH_ZONE_GUID, role: "marker" })
    .bind("mid_bonus_zone", bonusZone, { entityGuid: BONUS_ZONE_GUID, role: "marker" })
    .useRules({
      schedule: {
        schema: "atlantis.rules.schedule/1",
        handlerRegistryVersion: 1,
        tickRateHz: 60,
        scheduleEndTick: 480,
        tailObservationTicks: 120,
        maxItemsPerTick: 2,
        items: [
          { itemId: "s01", phaseId: "phase_1", subGroupId: "p1_a", atTick: 20, kind: "scout", lane: 0, maxHp: 20, reward: 15, maxDwellTicks: 180 },
          { itemId: "s02", phaseId: "phase_1", subGroupId: "p1_a", atTick: 80, kind: "heavy", lane: 1, maxHp: 30, reward: 25, maxDwellTicks: 200 },
          { itemId: "s03", phaseId: "phase_1", subGroupId: "p1_b", atTick: 160, kind: "scout", lane: 0, maxHp: 20, reward: 15, maxDwellTicks: 170 },
          { itemId: "s04", phaseId: "phase_2", subGroupId: "p2_a", atTick: 260, kind: "heavy", lane: 1, maxHp: 30, reward: 25, maxDwellTicks: 190 },
          { itemId: "s05", phaseId: "phase_2", subGroupId: "p2_b", atTick: 340, kind: "scout", lane: 0, maxHp: 20, reward: 15, maxDwellTicks: 160 },
        ],
      },
      protection: {
        schema: "atlantis.rules.protection/1",
        policyVersion: 1,
        sceneGuid: SCENE_GUID,
        protectedEntities: [
          { entityGuid: CORE_GUID, label: "relay_core", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-7.5, 1.2, 0] },
          { entityGuid: SENTRY_GUID, label: "sentry_north", locks: ["transform", "components", "delete", "ancestors"], expectedWorldPosition: [-2.5, 0.9, -2.5] },
        ],
        writableEntities: [
          { entityGuid: NODE_A_GUID, label: "pulse_node_north", allowedFields: ["position", "rotation", "scale"] },
          { entityGuid: NODE_B_GUID, label: "pulse_node_south", allowedFields: ["position", "rotation", "scale"] },
        ],
        protectedGroupIds: ["phase_1"],
        editableScheduleWindow: { groupId: "phase_2", startTick: 220, endTick: 450, allowedItemFields: ["atTick", "subGroupId"] },
      },
      behavior: {
        schema: "atlantis.behavior_ir/2",
        version: 2,
        tickRateHz: 60,
        totalTicks: 600,
        checkpointIntervalTicks: 200,
        breachMode: "enterZone",
        rng: { algorithm: "xorshift64star", seed: 20270375 },
        variables: {
          spawned: { initial: 0, min: 0 },
          cleared: { initial: 0, min: 0 },
          breached: { initial: 0, min: 0 },
          score: { initial: 0, min: 0 },
          integrity: { initial: 100, min: 0, max: 100 },
          pulsesFired: { initial: 0, min: 0 },
          bonusCrossed: { initial: 0, min: 0 },
        },
        actorTypes: {
          scout: { hpScale: 0.9, speedScale: 1.2, rewardScale: 1.0, presentationKey: "scout_mesh" },
          heavy: { hpScale: 1.25, speedScale: 0.85, rewardScale: 1.2, presentationKey: "heavy_mesh" },
        },
        actorSpawn: {
          spawnX: 9.0,
          spawnY: 0.8,
          laneZ: [-2.5, 2.5],
          goalX: -7.5,
          actorHpField: "maxHp",
          actorRewardField: "reward",
          onSpawnIncrementVar: "spawned",
          onClearIncrementVar: "cleared",
          onClearAddRewardVar: "score",
          onBreachIncrementVar: "breached",
          onBreachDecrementVar: "integrity",
          onBreachPenalty: 20,
        },
        emitters: [
          { entityGuid: SENTRY_GUID, intervalTicks: 30, damage: 7, preferredLanes: [0], maxRange: 10.0 },
        ],
        actions: [
          { id: "pulse_north", entityGuid: NODE_A_GUID, radius: 5.0, damage: 14, cooldownTicks: 90, initialDelayTicks: 40, keyHint: "1", incrementVar: "pulsesFired" },
          { id: "pulse_south", entityGuid: NODE_B_GUID, radius: 5.0, damage: 14, cooldownTicks: 90, initialDelayTicks: 40, keyHint: "2", incrementVar: "pulsesFired" },
        ],
        policies: {
          NoOp: { mode: "none" },
          PulseNorth: { mode: "repeat", action: "pulse_north" },
          PulseSouth: { mode: "repeat", action: "pulse_south" },
          SweepAlt: { mode: "alternate", actions: ["pulse_north", "pulse_south"] },
        },
        triggerZones: [
          { zoneId: "core_breach", entityGuid: BREACH_ZONE_GUID, localCenter: [0, 0, 0], localHalfExtents: [0.8, 2.0, 5.0], layerMask: 1, tagId: 10, triggerKind: "breach", priority: 10, oneShot: false },
          { zoneId: "mid_bonus", entityGuid: BONUS_ZONE_GUID, localCenter: [0, 0, 0], localHalfExtents: [0.6, 2.0, 5.0], layerMask: 1, tagId: 20, triggerKind: "bonus", priority: 5, oneShot: true, onEnterIncrementVar: "bonusCrossed", onEnterAddVar: "score", onEnterDelta: 5 },
        ],
        observedEntities: [
          { entityGuid: CORE_GUID, activeIfVarPositive: "integrity" },
          { entityGuid: NODE_A_GUID },
          { entityGuid: NODE_B_GUID },
        ],
      },
      presentation: {
        actorMeshes: { scout_mesh: "core_mat", heavy_mesh: "node_mat" },
        hudCounters: ["score", "cleared", "breached", "integrity", "bonusCrossed"],
        hitVfxId: "pulse_spark",
        hitAudioId: "pulse_hit",
      },
      input: [
        { actionId: "pulse_north", keyHints: ["1", "Q"], touchZone: "left_half" },
        { actionId: "pulse_south", keyHints: ["2", "E"], touchZone: "right_half" },
      ],
    });

  return { prototype, scene, camera };
}
