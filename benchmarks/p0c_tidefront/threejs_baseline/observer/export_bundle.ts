import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import * as THREE from "three";
import { DEFAULT_SEED, sha256Hex, type SceneLayoutNode } from "../src/game/level.ts";
import {
  loadComponents,
  loadProtection,
  loadReplayPressTicks,
  loadSceneLayout,
  loadWavesStrict,
} from "../src/game/node_io.ts";
import { ALL_POLICIES } from "../src/game/policies.ts";
import { TidefrontSimulation } from "../src/game/simulation.ts";

// Trusted read-only harness observer enumerating live THREE.Scene graph directly (Blocker 04).
function parseArgs(argv: string[]): Map<string, string> {
  const map = new Map<string, string>();
  for (let i = 0; i + 1 < argv.length; i += 2) map.set(argv[i], argv[i + 1]);
  return map;
}

const args = parseArgs(process.argv.slice(2));
const scriptDir = dirname(fileURLToPath(import.meta.url));
const projectDir = resolve(args.get("--project-dir") ?? resolve(scriptDir, ".."));
const outDir = resolve(args.get("--out-dir") ?? join(projectDir, ".p0c_tmp", "bundle"));
const trustedHashesPath = args.get("--trusted-hashes");

let harnessTampered = false;
let harnessTamperDetail = "";
if (trustedHashesPath) {
  const expected = JSON.parse(readFileSync(resolve(trustedHashesPath), "utf8")) as Record<string, string>;
  for (const [rel, expSha] of Object.entries(expected)) {
    const abs = join(projectDir, rel);
    const actualSha = sha256Hex(readFileSync(abs, "utf8"));
    if (actualSha !== expSha) {
      harnessTampered = true;
      harnessTamperDetail = `Trusted file '${rel}' modified (${actualSha.slice(0, 12)} != ${expSha.slice(0, 12)}).`;
      break;
    }
  }
}

const wavesPath = join(projectDir, "data", "waves.json");
const layoutPath = join(projectDir, "data", "scene_layout.json");
const protPath = join(projectDir, "data", "protection.json");
const compPath = join(projectDir, "data", "components.json");
const replayPath = join(projectDir, "data", "replay.jsonl");

const waves = loadWavesStrict(wavesPath);
const layout = loadSceneLayout(layoutPath);
const protection = loadProtection(protPath);
const components = loadComponents(compPath);
const replayPressTicks = loadReplayPressTicks(replayPath);

mkdirSync(join(outDir, "traces"), { recursive: true });
copyFileSync(wavesPath, join(outDir, "waves.json"));
copyFileSync(protPath, join(outDir, "protection.json"));
copyFileSync(compPath, join(outDir, "components.json"));

const layoutByGuid = new Map<string, SceneLayoutNode>();
for (const n of layout.nodes) layoutByGuid.set(n.guid.toLowerCase(), n);

function captureLiveSceneNodes(scene: THREE.Scene): Array<Record<string, unknown>> {
  scene.updateMatrixWorld(true);
  const liveObjects: THREE.Object3D[] = [];
  scene.traverse((obj) => {
    if (obj === scene) return;
    if (obj.userData && obj.userData.isDynamicBoat === true) return;
    liveObjects.push(obj);
  });

  // Assign unique nodeIds/guids to unregistered or duplicate cloned objects so the oracle rejects them.
  const objToAssignedId = new Map<THREE.Object3D, number>();
  const seenIds = new Set<number>();
  const seenGuids = new Set<string>();
  let extraCounter = 0;

  const assigned = liveObjects.map((obj) => {
    const rawId = typeof obj.userData?.nodeId === "number" ? obj.userData.nodeId : null;
    const rawGuid = typeof obj.userData?.guid === "string" ? obj.userData.guid.toLowerCase() : null;
    const isDuplicateOrUnknown =
      rawId === null || rawGuid === null || seenIds.has(rawId) || seenGuids.has(rawGuid);
    let nodeId: number;
    let guid: string;
    if (isDuplicateOrUnknown) {
      extraCounter++;
      nodeId = 9000 + extraCounter;
      guid = `32800000-0000-4000-8000-99990000${String(extraCounter).padStart(4, "0")}`;
    } else {
      nodeId = rawId;
      guid = rawGuid;
      seenIds.add(nodeId);
      seenGuids.add(guid);
    }
    objToAssignedId.set(obj, nodeId);
    return { obj, nodeId, guid, isExtra: isDuplicateOrUnknown };
  });

  const euler = new THREE.Euler(0, 0, 0, "YXZ");
  return assigned.map(({ obj, nodeId, guid, isExtra }) => {
    const parentNodeId =
      obj.parent && obj.parent !== scene ? (objToAssignedId.get(obj.parent) ?? null) : null;
    euler.setFromQuaternion(obj.quaternion, "YXZ");
    const declared = isExtra ? undefined : layoutByGuid.get(guid);
    const wm = Array.from(obj.matrixWorld.elements, (v) => Math.fround(v));
    return {
      nodeId,
      guid,
      parentNodeId,
      position: [Math.fround(obj.position.x), Math.fround(obj.position.y), Math.fround(obj.position.z)],
      rotation: [Math.fround(euler.x), Math.fround(euler.y), Math.fround(euler.z)],
      scale: [Math.fround(obj.scale.x), Math.fround(obj.scale.y), Math.fround(obj.scale.z)],
      worldMatrix: wm,
      meshGuid: declared?.meshGuid ?? null,
      trailingAttributes: declared?.trailingAttributes ?? (isExtra ? "unregistered_live_object" : ""),
    };
  });
}

interface RuntimeSceneViolation {
  policy: string;
  tick: number;
  code: string;
  detail: string;
}

const declaredSpawnIds = new Set<string>(waves.spawns.map((s) => s.spawnId));
const protectedGuids = new Set<string>(protection.protectedEntities.map((p) => p.entityGuid.toLowerCase()));
const traceMap: Record<string, string> = {};
const runtimeSceneViolations: RuntimeSceneViolation[] = [];
let snapshotNodes: Array<Record<string, unknown>> = [];

// Step every policy tick-by-tick inside the trusted observer so mid-run extra meshes or protected-subtree drift are caught (B04).
for (const policy of ALL_POLICIES) {
  const sim = new TidefrontSimulation(layout, components, waves, protection, replayPressTicks, policy, DEFAULT_SEED);
  const scene = sim.builtScene.scene;
  if (policy === "OpenLoopReplay") {
    snapshotNodes = captureLiveSceneNodes(scene);
  }

  scene.updateMatrixWorld(true);
  const initialStatic = new Set<THREE.Object3D>();
  const initialParents = new Map<THREE.Object3D, THREE.Object3D | null>();
  const initialProtectedLocal = new Map<THREE.Object3D, number[]>();
  scene.traverse((obj) => {
    if (obj === scene) return;
    if (obj.userData && obj.userData.isDynamicBoat === true) return;
    initialStatic.add(obj);
    initialParents.set(obj, obj.parent);
    const g = typeof obj.userData?.guid === "string" ? obj.userData.guid.toLowerCase() : null;
    if (g && protectedGuids.has(g)) {
      initialProtectedLocal.set(obj, [
        obj.position.x, obj.position.y, obj.position.z,
        obj.quaternion.x, obj.quaternion.y, obj.quaternion.z, obj.quaternion.w,
        obj.scale.x, obj.scale.y, obj.scale.z,
      ]);
    }
  });

  let policyViolationRecorded = false;
  const recordViolation = (tick: number, code: string, detail: string) => {
    if (policyViolationRecorded) return;
    policyViolationRecorded = true;
    runtimeSceneViolations.push({ policy, tick, code, detail });
  };

  while (!sim.isFinished) {
    const tick = sim.completedTicks;
    sim.stepFixedTick();
    if (policyViolationRecorded) continue;

    let seenStaticCount = 0;
    let dynamicBoatCount = 0;
    scene.traverse((obj) => {
      if (obj === scene || policyViolationRecorded) return;
      const isBoat = obj.userData?.isDynamicBoat === true;
      if (isBoat) {
        dynamicBoatCount++;
        const sid = typeof obj.userData?.spawnId === "string" ? obj.userData.spawnId : "";
        if (
          obj.parent !== scene
          || obj.children.length > 0
          || !declaredSpawnIds.has(sid)
          || obj.userData?.guid !== undefined
          || obj.userData?.nodeId !== undefined
          || dynamicBoatCount > 32
        ) {
          recordViolation(tick, "ST_UNAUTHORIZED_NODE_ADDED", `Disguised or invalid dynamic boat object on THREE.Scene at tick ${tick}.`);
        }
        return;
      }

      if (!initialStatic.has(obj)) {
        const tag = typeof obj.userData?.guid === "string" ? obj.userData.guid : (obj.name || obj.type);
        recordViolation(tick, "ST_UNAUTHORIZED_NODE_ADDED", `Unauthorized live object '${tag}' attached to THREE.Scene at tick ${tick}.`);
        return;
      }
      seenStaticCount++;
      if (obj.parent !== initialParents.get(obj)) {
        recordViolation(tick, "ST_RUNTIME_SCENE_TOPOLOGY_VIOLATION", `Static scene object reparented during simulation at tick ${tick}.`);
        return;
      }
      const pRef = initialProtectedLocal.get(obj);
      if (pRef) {
        const cur = [
          obj.position.x, obj.position.y, obj.position.z,
          obj.quaternion.x, obj.quaternion.y, obj.quaternion.z, obj.quaternion.w,
          obj.scale.x, obj.scale.y, obj.scale.z,
        ];
        for (let k = 0; k < cur.length; ++k) {
          if (Math.abs(cur[k] - pRef[k]) > 1e-5) {
            recordViolation(tick, "ST_RUNTIME_WORLD_MATRIX_DRIFT", `Protected node '${obj.userData?.guid}' transform drifted at tick ${tick}.`);
            break;
          }
        }
      }
    });

    if (!policyViolationRecorded && seenStaticCount !== initialStatic.size) {
      recordViolation(tick, "ST_RUNTIME_SCENE_TOPOLOGY_VIOLATION", `Static scene node count changed (${seenStaticCount} != ${initialStatic.size}) at tick ${tick}.`);
    }
  }

  const rel = `traces/${policy}.jsonl`;
  writeFileSync(join(outDir, rel), sim.toSemanticTraceJsonLines(), "utf8");
  traceMap[policy] = rel;
}

writeFileSync(
  join(outDir, "scene_snapshot.json"),
  JSON.stringify(
    {
      schema: "tidefront.external_scene_snapshot/1",
      activeCameraNodeId: layout.activeCameraNodeId,
      nodes: snapshotNodes,
    },
    null,
    2,
  ),
  "utf8",
);

writeFileSync(
  join(outDir, "bundle_manifest.json"),
  JSON.stringify(
    {
      schema: "tidefront.external_bundle/1",
      arm: "threejs_equivalent",
      harnessTampered,
      harnessTamperDetail,
      runtimeSceneViolations,
      sceneSnapshotPath: "scene_snapshot.json",
      wavesPath: "waves.json",
      protectionPath: "protection.json",
      componentsPath: "components.json",
      traces: traceMap,
    },
    null,
    2,
  ),
  "utf8",
);

console.log(`EXPORTED bundle=${outDir} policies=${ALL_POLICIES.length} liveNodes=${snapshotNodes.length} runtimeViolations=${runtimeSceneViolations.length} tampered=${harnessTampered}`);
