// Headless Node exporter emitting atlantis.parity_trace/1 golden traces for all BeaconRelay policies (Spec 0367 / Spec 0372).
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  normalizeUtf8LfNoBom,
  resolveGltfWorldPositionsByName,
  round4AwayFromZero,
} from "../../shared/behavior_ir_runtime.ts";
import {
  BeaconRelaySimulation,
  type PolicyName,
  type ScenePositions,
  type ScheduleDoc,
  type SimCheckpointData,
} from "./sim/simulation.ts";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const SEED = 20270101;
const CHECKPOINT_INTERVAL = 300;

function sha256Hex(text: string): string {
  return crypto.createHash("sha256").update(text, "utf8").digest("hex");
}

function readUtf8LfNoBom(filePath: string): string {
  return normalizeUtf8LfNoBom(fs.readFileSync(filePath, "utf8"));
}

function fmtFixed4(v: number): string {
  return round4AwayFromZero(v).toFixed(4);
}

function computeStateDigest(cp: SimCheckpointData): string {
  const parts = [`t=${cp.tick}`];
  for (const k of Object.keys(cp.counters).sort()) {
    parts.push(`${k}=${cp.counters[k]}`);
  }
  const ents = [...cp.entities].sort((a, b) => (a.entityGuid < b.entityGuid ? -1 : a.entityGuid > b.entityGuid ? 1 : 0));
  for (const e of ents) {
    parts.push(`${e.entityGuid}:${e.active ? 1 : 0}:${fmtFixed4(e.position[0])},${fmtFixed4(e.position[1])},${fmtFixed4(e.position[2])}`);
  }
  return sha256Hex(parts.join("|"));
}

function resolveBeaconPositions(gltfText: string): ScenePositions {
  const byName = resolveGltfWorldPositionsByName(JSON.parse(gltfText));
  const req = (name: string): [number, number, number] => {
    const p = byName.get(name);
    if (!p) throw new Error(`Missing glTF node '${name}'`);
    return p;
  };
  return {
    beaconCore: req("beacon_core"),
    shieldNorth: req("shield_tower_north"),
    shieldSouth: req("shield_tower_south"),
    pylonNorth: req("booster_pylon_north"),
    pylonSouth: req("booster_pylon_south"),
  };
}

function main(): void {
  const manifest = JSON.parse(readUtf8LfNoBom(path.join(ROOT, "prototype.manifest.json")));
  const gltfPath = path.join(ROOT, manifest.scene.gltfPath);
  const schedPath = path.join(ROOT, manifest.rules.schedulePath);
  const protPath = path.join(ROOT, manifest.rules.protectionPath);

  const schedText = readUtf8LfNoBom(schedPath);
  const protText = readUtf8LfNoBom(protPath);
  const gltfText = readUtf8LfNoBom(gltfPath);
  const schedule: ScheduleDoc = JSON.parse(schedText);
  const positions = resolveBeaconPositions(gltfText);

  const schedSha = sha256Hex(schedText);
  const protSha = sha256Hex(protText);
  const sceneSha = sha256Hex(gltfText);
  const outDir = path.join(ROOT, manifest.goldenTraceDir);
  fs.mkdirSync(outDir, { recursive: true });

  for (const policy of manifest.policies as PolicyName[]) {
    const sim = new BeaconRelaySimulation(schedule, positions, policy);
    const checkpoints: Array<{
      tick: number;
      stateDigest: string;
      counters: Record<string, number>;
      entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
    }> = [];

    for (let t = 1; t <= manifest.totalTicks; ++t) {
      sim.stepTick();
      if (t % CHECKPOINT_INTERVAL === 0 || t === manifest.totalTicks) {
        const cp = sim.captureCheckpoint();
        checkpoints.push({
          tick: cp.tick,
          stateDigest: computeStateDigest(cp),
          counters: cp.counters,
          entities: cp.entities,
        });
      }
    }

    const finalDigest = sha256Hex(checkpoints.map((c) => `${c.tick}:${c.stateDigest}\n`).join(""));
    const traceDoc = {
      schema: "atlantis.parity_trace/1",
      prototypeName: manifest.name,
      policy,
      tickRateHz: manifest.tickRateHz,
      totalTicks: manifest.totalTicks,
      seed: SEED,
      scheduleSha256: schedSha,
      protectionSha256: protSha,
      sceneSha256: sceneSha,
      checkpoints,
      finalDigest,
    };
    const outFile = path.join(outDir, `${policy}.trace.json`);
    fs.writeFileSync(outFile, JSON.stringify(traceDoc, null, 2) + "\n", "utf8");
    console.log(`[TRACE] ${policy}: cleared=${sim.cleared} breached=${sim.breached} score=${sim.score} overdrives=${sim.overdrivesFired} digest=${finalDigest.slice(0, 12)}`);
  }
}

main();
