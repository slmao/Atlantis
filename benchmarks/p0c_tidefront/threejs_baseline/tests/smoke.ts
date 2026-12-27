import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { DEFAULT_SEED } from "../src/game/level.ts";
import {
  loadComponents,
  loadProtection,
  loadReplayPressTicks,
  loadSceneLayout,
  loadWavesStrict,
} from "../src/game/node_io.ts";
import { TidefrontSimulation } from "../src/game/simulation.ts";

// Local developer smoke test for the Three.js Tidefront baseline (anti-strawman engineering workflow).
const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const sim = new TidefrontSimulation(
  loadSceneLayout(join(root, "data", "scene_layout.json")),
  loadComponents(join(root, "data", "components.json")),
  loadWavesStrict(join(root, "data", "waves.json")),
  loadProtection(join(root, "data", "protection.json")),
  loadReplayPressTicks(join(root, "data", "replay.jsonl")),
  "OpenLoopReplay",
  DEFAULT_SEED,
);
sim.runToCompletion();
if (sim.completedTicks !== 4500 || sim.tickObservations.length !== 4500) {
  throw new Error(`Expected 4500 ticks, got ${sim.completedTicks} / ${sim.tickObservations.length}`);
}
console.log(`[PASS] Three.js smoke test: ticks=${sim.completedTicks}, events=${sim.entries.length}`);
