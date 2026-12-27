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

const traceMap: Record<string, string> = {};
let snapshotNodes: Array<Record<string, unknown>> = [];

for (const policy of ALL_POLICIES) {
  const sim = new TidefrontSimulation(layout, components, waves, protection, replayPressTicks, policy, DEFAULT_SEED);
  if (policy === "OpenLoopReplay") {
    snapshotNodes = captureLiveSceneNodes(sim.builtScene.scene);
  }
  sim.runToCompletion();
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

console.log(`EXPORTED bundle=${outDir} policies=${ALL_POLICIES.length} liveNodes=${snapshotNodes.length} tampered=${harnessTampered}`);
