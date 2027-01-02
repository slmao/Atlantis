// Typed designer/AI Three.js Prototype SDK: definePrototype() -> bind/useRules/validate/play/exportBundle (Spec 0375 R1).
import type * as THREE from "three";
import {
  BehaviorIrRuntime,
  advanceFixedStepClock,
  formatCheckpointDigestInput,
  formatFinalDigestInput,
  mat4Invert,
  resolveGltfWorldTransformsByGuid,
  sha256HexUtf8,
  validateScheduleActorBounds,
  type BehaviorInputBinding,
  type BehaviorIrDocument,
  type BehaviorPresentationDef,
  type BehaviorScheduleDocument,
  type FixedStepClockState,
} from "./behavior_ir_v2.js";
import { serializeThreeSceneToGltf, type GltfExportDiagnostic } from "./gltf_serialize.js";
import {
  GridActionRuntime,
  validateGridActionDocument,
  type GridActionDocument,
} from "./grid_action_v3.js";

export type PrototypeEntityRole = "protected" | "writable" | "marker" | "camera" | "light";

export interface PrototypeConfig {
  name: string;
  tickRateHz: number;
  totalTicks: number;
  entrySceneGuid: string;
  activeCameraNode: string;
  seed?: number;
}

export interface PrototypeBindingMeta {
  entityGuid: string;
  role: PrototypeEntityRole;
}

export interface PrototypeProtectionDocument {
  schema: "atlantis.rules.protection/1";
  policyVersion: number;
  sceneGuid: string;
  protectedEntities: Array<{ entityGuid: string; label: string; locks: string[]; expectedWorldPosition: [number, number, number] }>;
  writableEntities: Array<{ entityGuid: string; label: string; allowedFields: string[] }>;
  protectedGroupIds?: string[];
  editableScheduleWindow?: { groupId: string; startTick: number; endTick: number; allowedItemFields: string[] };
}

export interface PrototypeRulesBundle {
  schedule: BehaviorScheduleDocument;
  protection: PrototypeProtectionDocument;
  behavior: BehaviorIrDocument | GridActionDocument;
  presentation?: BehaviorPresentationDef | null;
  input?: BehaviorInputBinding[] | null;
  workloads?: Record<string, BehaviorScheduleDocument> | null;
  inputStreams?: Record<string, Array<{ tick: number; sequence: number; actionId: string; value?: number; phase?: "press" | "hold" | "release" | "pulse" }>> | null;
}

export interface PrototypeValidationReport {
  schema: "atlantis.prototype_validation_report/1";
  ok: boolean;
  prototypeName: string;
  errors: GltfExportDiagnostic[];
  warnings: GltfExportDiagnostic[];
  unsupportedFeatures: string[];
}

export interface PrototypeExportReport {
  schema: "atlantis.prototype_export_report/1";
  ok: boolean;
  prototypeName: string;
  behaviorIrSchema: string;
  policies: string[];
  unsupportedFeatures: string[];
  files: Array<{ path: string; sha256: string; bytes: number }>;
}

export interface PrototypePlayOptions {
  renderer: THREE.WebGLRenderer;
  scene: THREE.Scene;
  camera: THREE.Camera;
  policy?: string;
  recordTickDigests?: boolean;
  onTick?: (rt: BehaviorIrRuntime) => void;
}

const IDENT_RE = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;
const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

function containsForbiddenFunction(value: unknown, pathLabel: string): string | null {
  if (typeof value === "function") return pathLabel;
  if (Array.isArray(value)) {
    for (let i = 0; i < value.length; ++i) {
      const hit = containsForbiddenFunction(value[i], `${pathLabel}[${i}]`);
      if (hit) return hit;
    }
  } else if (value && typeof value === "object") {
    for (const [k, v] of Object.entries(value)) {
      const hit = containsForbiddenFunction(v, `${pathLabel}.${k}`);
      if (hit) return hit;
    }
  }
  return null;
}

export class PrototypeBuilder {
  readonly config: PrototypeConfig;
  private readonly bindings = new Map<string, { object: THREE.Object3D; entityGuid: string; role: PrototypeEntityRole }>();
  private rules: PrototypeRulesBundle | null = null;

  constructor(config: PrototypeConfig) {
    this.config = config;
  }

  bind(nodeName: string, object: THREE.Object3D, meta: PrototypeBindingMeta): this {
    object.name = nodeName;
    this.bindings.set(nodeName, { object, entityGuid: meta.entityGuid.toLowerCase(), role: meta.role });
    return this;
  }

  useRules(rules: PrototypeRulesBundle): this {
    this.rules = rules;
    return this;
  }

  getRules(): PrototypeRulesBundle | null {
    return this.rules;
  }

  validate(scene: THREE.Scene): PrototypeValidationReport {
    const errors: GltfExportDiagnostic[] = [];
    const warnings: GltfExportDiagnostic[] = [];
    const unsupported = new Set<string>();

    if (!IDENT_RE.test(this.config.name)) {
      errors.push({ code: "SDK_INVALID_NAME", severity: "error", nodeName: "config.name", message: `Invalid prototype name '${this.config.name}'.` });
    }
    if (!GUID_RE.test(this.config.entrySceneGuid.toLowerCase())) {
      errors.push({ code: "SDK_INVALID_GUID", severity: "error", nodeName: "config.entrySceneGuid", message: `Invalid entrySceneGuid '${this.config.entrySceneGuid}'.` });
    }
    if (!this.rules) {
      errors.push({ code: "SDK_MISSING_RULES", severity: "error", nodeName: "rules", message: "useRules() must be called before validate/exportBundle." });
    } else {
      const fnPath = containsForbiddenFunction(this.rules, "rules");
      if (fnPath) {
        errors.push({ code: "SDK_FORBIDDEN_SCRIPT", severity: "error", nodeName: fnPath, message: `Arbitrary JS function at '${fnPath}' is forbidden in declarative IR.` });
      }
    }

    const ser = serializeThreeSceneToGltf(scene);
    for (const d of ser.diagnostics) (d.severity === "error" ? errors : warnings).push(d);
    for (const u of ser.unsupportedFeatures) unsupported.add(u);

    const bindingList = [...this.bindings.entries()].map(([nodeName, b]) => ({ nodeName, entityGuid: b.entityGuid, role: b.role }));
    const boundGuids = new Set(bindingList.map((b) => b.entityGuid));
    const nodeNames = new Set(((ser.gltf.nodes as Array<{ name?: string }>) ?? []).map((n) => n.name ?? ""));
    if (!nodeNames.has(this.config.activeCameraNode)) {
      errors.push({ code: "SDK_MISSING_CAMERA", severity: "error", nodeName: this.config.activeCameraNode, message: `Active camera node '${this.config.activeCameraNode}' not found in scene.` });
    }
    for (const b of bindingList) {
      if (!nodeNames.has(b.nodeName)) {
        errors.push({ code: "SDK_UNBOUND_NODE", severity: "error", nodeName: b.nodeName, message: `Bound node '${b.nodeName}' is not attached to scene.` });
      }
    }

    if (this.rules && errors.length === 0) {
      const { behavior, protection, schedule, presentation, input } = this.rules;
      if (schedule.schema && schedule.schema !== "atlantis.rules.schedule/1") {
        errors.push({ code: "SDK_INVALID_SCHEDULE_SCHEMA", severity: "error", nodeName: "schedule.schema", message: `Expected 'atlantis.rules.schedule/1', got '${schedule.schema}'.` });
      }
      if (protection.schema !== "atlantis.rules.protection/1") {
        errors.push({ code: "SDK_INVALID_PROTECTION_SCHEMA", severity: "error", nodeName: "protection.schema", message: `Expected 'atlantis.rules.protection/1', got '${protection.schema}'.` });
      }
      if (this.config.tickRateHz <= 0 || this.config.totalTicks <= 0) {
        errors.push({ code: "SDK_INVALID_TIMING", severity: "error", nodeName: "config", message: "tickRateHz and totalTicks must be > 0." });
      }
      if (behavior.version === 3) {
        try {
          validateGridActionDocument(behavior as GridActionDocument);
        } catch (err) {
          const msg = String(err);
          const codeMatch = msg.match(/\[(BIR_[A-Z0-9_]+)\]/);
          errors.push({ code: codeMatch ? codeMatch[1] : "BIR_GRID_INVALID_CONFIG", severity: "error", nodeName: "behavior.grid", message: msg });
        }
      } else if (behavior.version >= 2) {
        const bm = behavior.breachMode ?? "goalX";
        if (bm !== "goalX" && bm !== "enterZone") {
          errors.push({ code: "BIR_INVALID_BREACH_MODE", severity: "error", nodeName: "behavior.breachMode", message: `Unsupported breachMode '${bm}'.` });
        }
        if (behavior.rng && (behavior.rng.algorithm !== "xorshift64star" || !Number.isSafeInteger(behavior.rng.seed) || behavior.rng.seed === 0)) {
          errors.push({ code: "BIR_INVALID_RNG", severity: "error", nodeName: "behavior.rng", message: "rng requires algorithm 'xorshift64star' and non-zero safe-integer seed." });
        }
        const seenZones = new Set<string>();
        let hasBreachZone = false;
        for (const tz of behavior.triggerZones) {
          const zid = tz.zoneId ?? "";
          if (!zid || seenZones.has(zid)) {
            errors.push({ code: "BIR_INVALID_ZONE_ID", severity: "error", nodeName: zid || tz.entityGuid, message: `Missing or duplicate zoneId '${zid}'.` });
          } else seenZones.add(zid);
          if ((tz.triggerKind ?? "passive") === "breach") hasBreachZone = true;
          if (tz.localHalfExtents.some((v) => !Number.isFinite(v) || v <= 0)) {
            errors.push({ code: "BIR_INVALID_ZONE_EXTENTS", severity: "error", nodeName: zid, message: `Trigger zone '${zid}' halfExtents must be finite and > 0.` });
          }
        }
        if (bm === "enterZone" && !hasBreachZone) {
          errors.push({ code: "BIR_MISSING_BREACH_ZONE", severity: "error", nodeName: "behavior.triggerZones", message: "breachMode='enterZone' requires at least one triggerZone with triggerKind='breach'." });
        }
        if (behavior.actorTypes) {
          for (const [k, def] of Object.entries(behavior.actorTypes)) {
            if ((def.hpScale ?? 1) <= 0 || (def.speedScale ?? 1) <= 0 || (def.rewardScale ?? 1) < 0) {
              errors.push({ code: "BIR_INVALID_ACTOR_TYPE", severity: "error", nodeName: `actorTypes.${k}`, message: `Actor type '${k}' requires hpScale>0, speedScale>0, rewardScale>=0.` });
            }
          }
        }
        const effPres = behavior.presentation ?? presentation;
        if (effPres?.hudCounters) {
          for (const c of effPres.hudCounters) {
            if (!(c in behavior.variables)) {
              errors.push({ code: "BIR_UNKNOWN_HUD_VAR", severity: "error", nodeName: `presentation.hudCounters`, message: `HUD counter '${c}' is not declared in behavior.variables.` });
            }
          }
        }
        const effInput = behavior.inputBindings ?? input;
        if (effInput) {
          const actionIds = new Set(behavior.actions.map((a) => a.id));
          for (const ib of effInput) {
            if (!actionIds.has(ib.actionId)) {
              errors.push({ code: "BIR_UNKNOWN_INPUT_ACTION", severity: "error", nodeName: `input.${ib.actionId}`, message: `Input binding references unknown action '${ib.actionId}'.` });
            }
          }
        }
      }
      for (const pe of protection.protectedEntities) {
        if (!boundGuids.has(pe.entityGuid.toLowerCase())) {
          errors.push({ code: "SDK_UNBOUND_PROTECTED", severity: "error", nodeName: pe.label, message: `Protected entity '${pe.entityGuid}' missing from bind().` });
        }
      }
      for (const we of protection.writableEntities) {
        if (!boundGuids.has(we.entityGuid.toLowerCase())) {
          errors.push({ code: "SDK_UNBOUND_WRITABLE", severity: "error", nodeName: we.label, message: `Writable entity '${we.entityGuid}' missing from bind().` });
        }
      }
      if (behavior.version !== 3) {
        try {
          validateScheduleActorBounds(behavior, schedule);
          if (this.rules.workloads) {
            for (const wkSched of Object.values(this.rules.workloads)) validateScheduleActorBounds(behavior, wkSched);
          }
        } catch (err) {
          errors.push({ code: "BIR_OVERFLOW", severity: "error", nodeName: "behavior.actorTypes", message: String(err) });
        }
      }
      try {
        const { matrices } = resolveGltfWorldTransformsByGuid(ser.gltf as { nodes?: Array<Record<string, unknown>> }, bindingList);
        if (behavior.version === 2) {
          for (const tz of behavior.triggerZones) {
            if ((tz.triggerKind ?? "passive") === "passive") continue;
            const wm = matrices[tz.entityGuid.toLowerCase()];
            if (!wm || !mat4Invert(wm)) {
              errors.push({ code: "BIR_SINGULAR_TRANSFORM", severity: "error", nodeName: tz.zoneId ?? tz.entityGuid, message: `Trigger zone '${tz.zoneId}' has singular transform.` });
            }
          }
        }
      } catch (err) {
        errors.push({ code: "SDK_TRANSFORM_ERROR", severity: "error", nodeName: "scene", message: String(err) });
      }
    }

    return {
      schema: "atlantis.prototype_validation_report/1",
      ok: errors.length === 0,
      prototypeName: this.config.name,
      errors,
      warnings,
      unsupportedFeatures: [...unsupported].sort(),
    };
  }

  // Browser fixed-timestep preview loop completely decoupled from offline exportBundle().
  play(opts: PrototypePlayOptions): { stop: () => void; runtime: BehaviorIrRuntime } {
    if (!this.rules) throw new Error("useRules() must be called before play().");
    if (this.rules.behavior.version === 3) throw new Error("Use GridActionRuntime directly for v3 gridAction browser preview.");
    const ser = serializeThreeSceneToGltf(opts.scene);
    const bindingList = [...this.bindings.entries()].map(([nodeName, b]) => ({ nodeName, entityGuid: b.entityGuid }));
    const { positions, matrices } = resolveGltfWorldTransformsByGuid(ser.gltf as { nodes?: Array<Record<string, unknown>> }, bindingList);
    const v2Ir = this.rules.behavior as BehaviorIrDocument;
    const policy = opts.policy ?? Object.keys(v2Ir.policies)[0];
    const rt = new BehaviorIrRuntime(v2Ir, this.rules.schedule, positions, policy, {
      worldMatrices: matrices,
      interactiveMode: policy === "Interactive",
      recordTickDigests: opts.recordTickDigests ?? false,
    });

    const fixedStepMs = 1000 / this.config.tickRateHz;
    const clock: FixedStepClockState = { lastTs: null, accumMs: 0 };
    let rafId = 0;
    let stopped = false;

    const frame = (ts: number): void => {
      if (stopped) return;
      const steps = advanceFixedStepClock(clock, ts, fixedStepMs, rt.paused, 8);
      for (let i = 0; i < steps && rt.tick < rt.ir.totalTicks && !rt.paused; ++i) {
        rt.stepTick();
        opts.onTick?.(rt);
      }
      opts.renderer.render(opts.scene, opts.camera);
      rafId = requestAnimationFrame(frame);
    };
    rafId = requestAnimationFrame(frame);
    return { stop: () => { stopped = true; cancelAnimationFrame(rafId); }, runtime: rt };
  }

  // Offline Node bundle exporter: deterministic normalized outputs invariant to absolute outDir (Spec 0375 R1).
  async exportBundle(outDir: string, scene: THREE.Scene): Promise<PrototypeExportReport> {
    const fs = await import("node:fs");
    const path = await import("node:path");

    const val = this.validate(scene);
    if (!val.ok) {
      throw new Error(`Prototype validation failed: ${val.errors.map((e) => `[${e.code}] ${e.message}`).join("; ")}`);
    }
    const rules = this.rules!;
    const slug = this.config.name.toLowerCase();
    const ser = serializeThreeSceneToGltf(scene);
    const bindingList = [...this.bindings.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([nodeName, b]) => ({ nodeName, entityGuid: b.entityGuid, role: b.role }));

    const files = new Map<string, string>();
    const putJson = (rel: string, obj: unknown): string => {
      const txt = JSON.stringify(obj, null, 2) + "\n";
      files.set(rel, txt);
      return sha256HexUtf8(txt);
    };

    const gltfRel = `assets/${slug}.gltf`;
    const schedRel = "gameplay/schedules/baseline.schedule.json";
    const protRel = "gameplay/protection/baseline.protection.json";
    const irRel = "gameplay/behavior/behavior_ir.json";
    const presRel = rules.presentation ? "gameplay/presentation/presentation.json" : null;
    const inputRel = rules.input ? "gameplay/input/input_map.json" : null;

    const gltfSha = putJson(gltfRel, ser.gltf);
    const schedSha = putJson(schedRel, rules.schedule);
    const protSha = putJson(protRel, rules.protection);
    const effectiveIr: BehaviorIrDocument | GridActionDocument = rules.behavior.version === 3
      ? {
          ...(rules.behavior as GridActionDocument),
          inputBindings: rules.behavior.inputBindings ?? rules.input ?? undefined,
        }
      : {
          ...(rules.behavior as BehaviorIrDocument),
          presentation: (rules.behavior as BehaviorIrDocument).presentation ?? rules.presentation ?? undefined,
          inputBindings: rules.behavior.inputBindings ?? rules.input ?? undefined,
        };
    const irSha = putJson(irRel, effectiveIr);
    if (presRel && rules.presentation) putJson(presRel, rules.presentation);
    if (inputRel && rules.input) putJson(inputRel, { schema: "atlantis.prototype_input_map/1", bindings: rules.input });

    const workloadMap: Record<string, string> = {};
    if (rules.workloads) {
      for (const wk of Object.keys(rules.workloads).sort()) {
        const rel = `gameplay/schedules/${wk}.schedule.json`;
        putJson(rel, rules.workloads[wk]);
        workloadMap[wk] = rel;
      }
    }
    const inputStreamMap: Record<string, string> = {};
    if (rules.inputStreams) {
      for (const ik of Object.keys(rules.inputStreams).sort()) {
        const rel = `gameplay/inputs/${ik}.input.json`;
        putJson(rel, { schema: "atlantis.input_stream/1", events: rules.inputStreams[ik] });
        inputStreamMap[ik] = rel;
      }
    }

    const policies = Object.keys(effectiveIr.policies).sort();
    const manifest: Record<string, unknown> = {
      schema: "atlantis.threejs_prototype/1",
      name: this.config.name,
      tickRateHz: this.config.tickRateHz,
      totalTicks: this.config.totalTicks,
      scene: { gltfPath: gltfRel, entrySceneGuid: this.config.entrySceneGuid.toLowerCase(), activeCameraNode: this.config.activeCameraNode },
      entityBindings: bindingList,
      rules: { schedulePath: schedRel, protectionPath: protRel },
      policies,
      goldenTraceDir: "golden_traces",
      simulationEntry: null,
      behaviorIr: irRel,
    };
    if (presRel) manifest.presentation = presRel;
    if (inputRel) manifest.inputMap = inputRel;
    if (Object.keys(workloadMap).length > 0) manifest.workloads = workloadMap;
    if (Object.keys(inputStreamMap).length > 0) manifest.inputStreams = inputStreamMap;
    putJson("prototype.manifest.json", manifest);

    const { positions, matrices } = resolveGltfWorldTransformsByGuid(ser.gltf as { nodes?: Array<Record<string, unknown>> }, bindingList);
    const seed = this.config.seed ?? 20270101;
    if (effectiveIr.version === 3) {
      const gaDoc = effectiveIr as GridActionDocument;
      for (const policy of policies) {
        const polDef = gaDoc.policies[policy];
        const rt = new GridActionRuntime(gaDoc, true);
        let inputSha: string | null = null;
        if (polDef.mode === "inputStream" && polDef.inputStream && rules.inputStreams?.[polDef.inputStream]) {
          rt.setInputStream(rules.inputStreams[polDef.inputStream]);
          const streamRel = inputStreamMap[polDef.inputStream];
          if (streamRel && files.has(streamRel)) inputSha = sha256HexUtf8(files.get(streamRel)!);
        }
        const checkpoints: Array<{
          tick: number;
          stateDigest: string;
          rollingDigest: string;
          counters: Record<string, number>;
          entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
        }> = [];
        for (let t = 1; t <= gaDoc.maxTicks; ++t) {
          rt.stepTick();
          if (t % gaDoc.checkpointIntervalTicks === 0 || rt.isTerminal || t === gaDoc.maxTicks) {
            const counters = rt.captureCounters();
            const cpRaw = { tick: rt.tick, rollingDigest: rt.rollingDigest, counters, entities: [] as Array<{ entityGuid: string; position: [number, number, number]; active: boolean }> };
            checkpoints.push({ tick: rt.tick, stateDigest: sha256HexUtf8(formatCheckpointDigestInput(cpRaw)), rollingDigest: rt.rollingDigest, counters, entities: [] });
          }
          if (rt.isTerminal) break;
        }
        const finalDigest = sha256HexUtf8(formatFinalDigestInput(checkpoints));
        const traceObj: Record<string, unknown> = {
          schema: "atlantis.parity_trace/2",
          prototypeName: this.config.name,
          policy,
          tickRateHz: gaDoc.tickRateHz,
          totalTicks: gaDoc.maxTicks,
          terminalTick: rt.tick,
          outcome: rt.lifecycle,
          defeatReason: rt.defeatReason,
          seed,
          executionSource: "browser_node",
          scheduleSha256: schedSha,
          protectionSha256: protSha,
          sceneSha256: gltfSha,
          behaviorIrSha256: irSha,
          tickDigests: rt.tickDigests,
          checkpoints,
          finalDigest,
          assertions: rt.assertionResults,
        };
        if (inputSha) traceObj.inputStreamSha256 = inputSha;
        putJson(`golden_traces/${policy}.trace.json`, traceObj);
      }
    } else {
      const v2Ir = effectiveIr as BehaviorIrDocument;
      for (const policy of policies) {
        const rt = new BehaviorIrRuntime(v2Ir, rules.schedule, positions, policy, { worldMatrices: matrices });
        const checkpoints: Array<{
          tick: number;
          stateDigest: string;
          rollingDigest: string;
          counters: Record<string, number>;
          entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
        }> = [];
        for (let t = 1; t <= v2Ir.totalTicks; ++t) {
          rt.stepTick();
          if (t % v2Ir.checkpointIntervalTicks === 0 || t === v2Ir.totalTicks) {
            const cp = rt.captureCheckpoint();
            checkpoints.push({ tick: cp.tick, stateDigest: sha256HexUtf8(formatCheckpointDigestInput(cp)), rollingDigest: cp.rollingDigest, counters: cp.counters, entities: cp.entities });
          }
        }
        const finalDigest = sha256HexUtf8(formatFinalDigestInput(checkpoints));
        putJson(`golden_traces/${policy}.trace.json`, {
          schema: "atlantis.parity_trace/2",
          prototypeName: this.config.name,
          policy,
          tickRateHz: v2Ir.tickRateHz,
          totalTicks: v2Ir.totalTicks,
          seed,
          executionSource: "browser_node",
          scheduleSha256: schedSha,
          protectionSha256: protSha,
          sceneSha256: gltfSha,
          behaviorIrSha256: irSha,
          tickDigests: rt.tickDigests,
          checkpoints,
          finalDigest,
        });
      }
    }

    const fileRecords = [...files.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([rel, txt]) => ({ path: rel, sha256: sha256HexUtf8(txt), bytes: new TextEncoder().encode(txt).byteLength }));
    const report: PrototypeExportReport = {
      schema: "atlantis.prototype_export_report/1",
      ok: true,
      prototypeName: this.config.name,
      behaviorIrSchema: effectiveIr.schema,
      policies,
      unsupportedFeatures: val.unsupportedFeatures,
      files: fileRecords,
    };
    putJson("export_report.json", report);

    const outFull = path.resolve(outDir);
    fs.mkdirSync(outFull, { recursive: true });
    for (const [rel, txt] of files.entries()) {
      const dst = path.join(outFull, rel);
      fs.mkdirSync(path.dirname(dst), { recursive: true });
      fs.writeFileSync(dst, txt, "utf8");
    }
    return report;
  }
}

export function definePrototype(config: PrototypeConfig): PrototypeBuilder {
  return new PrototypeBuilder(config);
}
