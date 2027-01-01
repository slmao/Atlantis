// Headless Node exporter emitting atlantis.parity_trace/1 golden traces for all BeaconRelay policies (Spec 0367 R2 & R4).
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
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

function sha256Hex(buf: Buffer | string): string {
  return crypto.createHash("sha256").update(buf).digest("hex");
}

function fmtFixed4(v: number): string {
  const r = Math.round(v * 10000) / 10000;
  return (Math.abs(r) < 0.00005 ? 0 : r).toFixed(4);
}

function computeStateDigest(cp: SimCheckpointData): string {
  const parts = [`t=${cp.tick}`];
  for (const k of Object.keys(cp.counters).sort()) {
    parts.push(`${k}=${cp.counters[k]}`);
  }
  const ents = [...cp.entities].sort((a, b) => a.entityGuid.localeCompare(b.entityGuid));
  for (const e of ents) {
    parts.push(`${e.entityGuid}:${e.active ? 1 : 0}:${fmtFixed4(e.position[0])},${fmtFixed4(e.position[1])},${fmtFixed4(e.position[2])}`);
  }
  return sha256Hex(parts.join("|"));
}

function resolveGltfWorldPositions(gltfPath: string): ScenePositions {
  const gltf = JSON.parse(fs.readFileSync(gltfPath, "utf8"));
  const nodes: Array<{ name?: string; translation?: [number, number, number]; children?: number[] }> = gltf.nodes ?? [];
  const parent = new Array<number | null>(nodes.length).fill(null);
  nodes.forEach((n, i) => (n.children ?? []).forEach((c) => { parent[c] = i; }));
  const worldOf = (idx: number): [number, number, number] => {
    const t = nodes[idx].translation ?? [0, 0, 0];
    const p = parent[idx];
    if (p === null) return [t[0], t[1], t[2]];
    const pw = worldOf(p);
    return [pw[0] + t[0], pw[1] + t[1], pw[2] + t[2]];
  };
  const byName = new Map<string, [number, number, number]>();
  nodes.forEach((n, i) => { if (n.name) byName.set(n.name, worldOf(i)); });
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
  const manifest = JSON.parse(fs.readFileSync(path.join(ROOT, "prototype.manifest.json"), "utf8"));
  const gltfPath = path.join(ROOT, manifest.scene.gltfPath);
  const schedPath = path.join(ROOT, manifest.rules.schedulePath);
  const protPath = path.join(ROOT, manifest.rules.protectionPath);

  const scheduleBytes = fs.readFileSync(schedPath);
  const protBytes = fs.readFileSync(protPath);
  const gltfBytes = fs.readFileSync(gltfPath);
  const schedule: ScheduleDoc = JSON.parse(scheduleBytes.toString("utf8"));
  const positions = resolveGltfWorldPositions(gltfPath);

  const schedSha = sha256Hex(scheduleBytes);
  const protSha = sha256Hex(protBytes);
  const sceneSha = sha256Hex(gltfBytes);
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
