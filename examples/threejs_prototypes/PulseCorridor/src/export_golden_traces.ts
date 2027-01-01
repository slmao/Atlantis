// Headless Node exporter emitting atlantis.parity_trace/1 golden traces via shared BehaviorIrRuntime (Spec 0368 / Spec 0372).
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  BehaviorIrRuntime,
  formatCheckpointDigestInput,
  formatFinalDigestInput,
  normalizeUtf8LfNoBom,
  resolveGltfWorldPositionsByGuid,
  type BehaviorIrDocument,
  type BehaviorScheduleDocument,
} from "../../shared/behavior_ir_runtime.ts";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const SEED = 20270101;

function sha256Hex(text: string): string {
  return crypto.createHash("sha256").update(text, "utf8").digest("hex");
}

function readUtf8LfNoBom(filePath: string): string {
  return normalizeUtf8LfNoBom(fs.readFileSync(filePath, "utf8"));
}

function main(): void {
  const manifest = JSON.parse(readUtf8LfNoBom(path.join(ROOT, "prototype.manifest.json")));
  const gltfPath = path.join(ROOT, manifest.scene.gltfPath);
  const schedPath = path.join(ROOT, manifest.rules.schedulePath);
  const protPath = path.join(ROOT, manifest.rules.protectionPath);
  const irPath = path.join(ROOT, manifest.behaviorIr);

  const schedText = readUtf8LfNoBom(schedPath);
  const protText = readUtf8LfNoBom(protPath);
  const gltfText = readUtf8LfNoBom(gltfPath);
  const irText = readUtf8LfNoBom(irPath);

  const schedule: BehaviorScheduleDocument = JSON.parse(schedText);
  const ir: BehaviorIrDocument = JSON.parse(irText);
  const gltf = JSON.parse(gltfText);
  const worldPos = resolveGltfWorldPositionsByGuid(gltf, manifest.entityBindings);

  const schedSha = sha256Hex(schedText);
  const protSha = sha256Hex(protText);
  const sceneSha = sha256Hex(gltfText);
  const irSha = sha256Hex(irText);
  const outDir = path.join(ROOT, manifest.goldenTraceDir);
  fs.mkdirSync(outDir, { recursive: true });

  for (const policy of manifest.policies as string[]) {
    const rt = new BehaviorIrRuntime(ir, schedule, worldPos, policy, sha256Hex);
    const checkpoints: Array<{
      tick: number;
      stateDigest: string;
      rollingDigest: string;
      counters: Record<string, number>;
      entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
    }> = [];

    for (let t = 1; t <= ir.totalTicks; ++t) {
      rt.stepTick();
      if (t % ir.checkpointIntervalTicks === 0 || t === ir.totalTicks) {
        const cp = rt.captureCheckpoint();
        checkpoints.push({
          tick: cp.tick,
          stateDigest: sha256Hex(formatCheckpointDigestInput(cp)),
          rollingDigest: cp.rollingDigest,
          counters: cp.counters,
          entities: cp.entities,
        });
      }
    }

    const finalDigest = sha256Hex(formatFinalDigestInput(checkpoints));
    const traceDoc = {
      schema: "atlantis.parity_trace/2",
      prototypeName: manifest.name,
      policy,
      tickRateHz: ir.tickRateHz,
      totalTicks: ir.totalTicks,
      seed: SEED,
      executionSource: "browser_node",
      scheduleSha256: schedSha,
      protectionSha256: protSha,
      sceneSha256: sceneSha,
      behaviorIrSha256: irSha,
      tickDigests: rt.tickDigests,
      checkpoints,
      finalDigest,
    };
    fs.writeFileSync(path.join(outDir, `${policy}.trace.json`), JSON.stringify(traceDoc, null, 2) + "\n", "utf8");
    const v = rt.variables;
    console.log(`[TRACE] ${policy}: cleared=${v.cleared} breached=${v.breached} score=${v.score} pulses=${v.pulsesFired} integrity=${v.integrity} digest=${finalDigest.slice(0, 12)}`);
  }
}

main();
