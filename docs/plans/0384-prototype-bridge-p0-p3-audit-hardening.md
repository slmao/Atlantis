# Plan 0384: Prototype Bridge P0–P3 Audit Hardening (R1 → R2 → R3)

- **Spec:** [Spec 0384](../specs/0384-prototype-bridge-p0-p3-audit-hardening.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved

## Milestones & Sequencing

`R1` → `R2` → `R3` → `R4`:
1. **R1 (`Spec R1`: `B1, B2, B3, M1, M5, M6, m1`):** Harden `OptimizationPipeline`/`OptimizationAnalyzer`/`OptimizationTransforms`, `BehaviorIrEngine`/`BehaviorIrCodec`, `PrototypeProjectScaffolder`, `BeaconRelay`, and TS `behavior_ir_v2.ts` (`digestRecorded`, `o1OptimizedKernel` runtime binding, asset-only cache, `runtimeData` O3 roots, no `--execution-source` spoofing, `--policy all` parity); add `PB-57`–`PB-61`.
2. **R2 (`Spec R2`: `B4, B5, M3, M4, m2`):** Add in-process `--soak-cycles`/`--soak-seconds` + `BindTouchAction(...)` in v2 scaffolded modules/launchers; harden `compare_frames.py`, `run_p3_campaign.py` (strict raw-artifact recompute, infra vs metric separation, joint P95/P99 & 4/5 threshold math, unseen holdout, resident soak, explicit A1 `BLOCKED`), and `p3_config.json`; expand `test_p3_harness.py` and add `PB-62`–`PB-63`.
3. **R3 (`Spec R3`: `M2, M7, M8`):** Emit `null` offline GPU telemetry + per-tick `301..900` window assertions + non-overlapping `HR-1K` spacing in `HarborRush`; fix pause/slow-frame clocks in `templates/threejs_prototype/src/main.ts` & `HarborRush/src/main.ts`; enforce shared TS/C# `Int32` bounds (`[BIR_OVERFLOW]`); regenerate `HarborRush` zero-edit; add `PB-64`–`PB-65` & cross-runtime Node+C# verification.
4. **R4 (Verification & PR):** Run Release & Debug `PB-01..PB-65`, `Rules`/`Experiment`/`Playtest`/`WebExport`, `test_p3_harness.py`, Node/TS typecheck+export+clock checks, live W1 `run_p3_campaign.py` + `--recompute-dir`, governance checks, and open review-ready PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0384-*.md`, `docs/plans/0384-*.md`, `docs/adr/0411-*.md`, `docs/specs/README.md`.
- **Managed Runtime & Bridge:** `src/csharp/Atlantis.Rules.Core/{BehaviorIrCodec,BehaviorIrEngine}.cs`, `src/csharp/Atlantis.PrototypeBridge/{PrototypeProjectScaffolder,ParityGateVerifier}.cs`, `src/csharp/Atlantis.PrototypeBridge/Optimization/{OptimizationModels,OptimizationAnalyzer,OptimizationTransforms,OptimizationPipeline}.cs`, `src/csharp/Atlantis.Experiment.Cli/Program.cs`.
- **Prototypes & Examples:** `templates/threejs_prototype/src/{main,sdk/behavior_ir_v2,sdk/define_prototype}.ts`, `examples/threejs_prototypes/HarborRush/` (TS + regenerated golden traces), `examples/csharp/HarborRush/` (zero-edit regenerated), `examples/csharp/BeaconRelay/src/{Launcher/Program,GameLogic/BeaconRelayModule}.cs`.
- **Benchmarks & Tests:** `benchmarks/prototype_bridge/p3_config.json`, `tools/perf/prototype_bridge/{compare_frames,run_p3_campaign,test_p3_harness}.py`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [ ] All 15 audit repros (`B1–B5`, `M1–M8`, `m1–m2`) covered by automated negative/positive tests (`PB-01..PB-65` Release & Debug + `test_p3_harness.py` + Node/TS checks) passing 100%.
- [ ] Zero-edit `HarborRush` re-import deterministic; `HR-1K` tick `301..900` verified `1000/1000` with `0` same-lane overlaps; live W1 `run_p3_campaign.py` (resident soak + visual + closed-loop + raw-file `--recompute-dir`) clean with `VVL = 0`.
- [ ] Governance clean: `Rules`/`Experiment`/`Playtest`/`WebExport`, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet edits). Follows [definition-of-done.md](../process/definition-of-done.md).
