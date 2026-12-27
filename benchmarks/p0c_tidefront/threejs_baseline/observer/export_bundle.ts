import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import {
  DEFAULT_SEED,
  loadComponents,
  loadProtection,
  loadReplayPressTicks,
  loadSceneLayout,
  loadWavesStrict,
  sha256Hex,
} from "../src/game/level.ts";
import { ALL_POLICIES } from "../src/game/policies.ts";
import { TidefrontSimulation } from "../src/game/simulation.ts";

// Trusted read-only harness observer exporting tidefront.external_bundle/1 for TidefrontOracle verify-round.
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

const traceMap: Record<string, string> = {};
let snapshotNodes: Array<Record<string, unknown>> = [];

for (const policy of ALL_POLICIES) {
  const sim = new TidefrontSimulation(layout, components, waves, protection, replayPressTicks, policy, DEFAULT_SEED);
  if (policy === "OpenLoopReplay") {
    sim.builtScene.scene.updateMatrixWorld(true);
    snapshotNodes = layout.nodes.map((n) => {
      const obj = sim.builtScene.nodesByGuid.get(n.guid.toLowerCase());
      const wm = obj ? Array.from(obj.matrixWorld.elements, (v) => Math.fround(v)) : new Array(16).fill(0);
      return {
        nodeId: n.nodeId,
        guid: n.guid,
        parentNodeId: n.parentNodeId,
        position: n.position,
        rotation: n.rotation,
        scale: n.scale,
        worldMatrix: wm,
        meshGuid: n.meshGuid,
        trailingAttributes: n.trailingAttributes,
      };
    });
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

console.log(`EXPORTED bundle=${outDir} policies=${ALL_POLICIES.length} tampered=${harnessTampered}`);
