# Plan 0372: Prototype Bridge Hardening — Live Host Execution, Rolling Per-Tick Parity & Contract Soundness

- **Spec:** [Spec 0372](../specs/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0372, Plan 0372, ADR 0402)

## Objective

Remediate all 18 audit findings (`B1–B4`, `M1–M9`, `m1–m4`, `Nit`) from `Atlantis_PrototypeBridge_Review_86bce1dc.md` in one clean PR per [Spec 0372](../specs/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md) and [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md).

## Milestones / Task Breakdown

1. **M1 — Behavior IR & Dual-Runtime Parity Core (`B3`, `B4`, `M4`, `m1`, `m2`):**
   - Update `BehaviorIrCodec.cs` & `BehaviorIrEngine.cs` (`src/csharp/Atlantis.Rules.Core/`): JS safe-integer range `[-(2^53-1), +(2^53-1)]` + `Int128` overflow-safe clamp, per-tick SHA-256 `rollingDigest` over dynamic actors/cooldowns/cursor, full 4×4 `Matrix4x4` affine hierarchy in `LoadWorldPositionsFromSceneTxt`, `float` pre-quantization, and UTF-8 BOM + CRLF->LF provenance hashing.
   - Mirror identically in `examples/threejs_prototypes/shared/behavior_ir_runtime.ts` (safe-int + `BigInt` clamp, per-tick rolling pre-image builder, full 4×4 `matrix`/TRS hierarchy with `Math.fround` quantization).

2. **M2 — PrototypeBridge Ingestor, Scaffolder & Parity Gate (`B1`, `B2`, `B3`, `M1`, `M2`, `M3`, `M7`, `M8`, `M9`):**
   - Update `PrototypeManifestModels.cs` & `ParityGateVerifier.cs`: additive `behaviorIrSha256` and checkpoint `rollingDigest`; manifest-exact policy denominator & live provenance checks in `VerifyAgainstPrototype`; `ComparisonScope` in report.
   - Update `PrototypeSceneIngestor.cs`: fail closed with `PB_UNSUPPORTED_MULTI_PRIMITIVE`; double-precision gimbal-lock-safe `QuaternionToEulerYxz`; stage external `.bin` URIs for `--gltf-importer` with single-deadline async stdout/stderr draining.
   - Update `PrototypeProjectScaffolder.cs`: backup-swap atomic overwrite; Path B `<Name>Module` truly driving `BehaviorIrEngine` on `OnStart`/`OnFixedTick`/`OnShutdown`; generate runnable zero-Authoring `src/Launcher/<Name>.Launcher.csproj` (`OutputType=Exe`) + `Program.cs` wired into `atlantis.project.json`.

3. **M3 — Path A & Path B Prototypes + Regenerated Native Projects (`B1`, `B4`, `M5`, `M6`, `M9`, `m2`, `m4`):**
   - Update `BeaconRelay` & `PulseCorridor` `src/export_golden_traces.ts` (BOM+LF normalization, 4×4 `matrix`/TRS world-pos, `behaviorIrSha256` + per-tick `rollingDigest`) and `src/browser/main.ts` (manifest-driven paths + `tickRateHz` fixed-timestep accumulator), then regenerate golden traces.
   - Update `BeaconRelaySimulation.cs` (BOM+LF hashing + 4×4 `Matrix4x4` hierarchy) and add generated `BeaconRelay.Launcher`; regenerate `examples/csharp/PulseCorridor/` via `import-prototype` with **zero manual C# edits** (including `PulseCorridor.Launcher`).
   - Clarify `TriggerBox` v1 scope in `docs/specs/0368-...md` and `check_csharp_rules.cmake` file-count wording in `docs/plans/0368-...md` (`m3`, `Nit`).

4. **M4 — Comprehensive Regression Tests (`PB-14`–`PB-21`) & Full Verification:**
   - Remove `EnsureLfRulesCopyIfNeeded` workaround from `Atlantis.PrototypeBridge.Tests/Program.cs`, add `PB-14`–`PB-21` covering every single audit reproducer, update `Atlantis.PrototypeBridge.Tests.csproj` and `tests/csharp/CMakeLists.txt`.
   - Run all C# suites, Three.js typecheck/export, `dotnet run` on both `Launcher`s, `atlantis_project build`, `atlantis_runtime --headless` (`VVL = 0`), P0-C/P2-C self-tests, governance checks, and open review-ready PR.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md`
  - `docs/plans/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md`
  - `docs/adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md`
  - `examples/csharp/BeaconRelay/src/Launcher/BeaconRelay.Launcher.csproj`, `Program.cs`
  - `examples/csharp/PulseCorridor/src/Launcher/PulseCorridor.Launcher.csproj`, `Program.cs` (zero-edit output of `import-prototype`)
- **Modified:**
  - `docs/specs/README.md`, `docs/specs/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md`, `docs/plans/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md`
  - `src/csharp/Atlantis.Rules.Core/BehaviorIrCodec.cs`, `BehaviorIrEngine.cs`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeManifestModels.cs`, `PrototypeSceneIngestor.cs`, `PrototypeProjectScaffolder.cs`, `ParityGateVerifier.cs`
  - `examples/threejs_prototypes/shared/behavior_ir_runtime.ts`
  - `examples/threejs_prototypes/BeaconRelay/src/export_golden_traces.ts`, `src/browser/main.ts`, `golden_traces/*.trace.json`
  - `examples/threejs_prototypes/PulseCorridor/src/export_golden_traces.ts`, `src/browser/main.ts`, `golden_traces/*.trace.json`
  - `examples/csharp/BeaconRelay/atlantis.project.json`, `src/GameLogic/BeaconRelaySimulation.cs`, `gameplay/parity/golden_traces/*.trace.json`
  - `examples/csharp/PulseCorridor/` (zero-edit regenerated output of `import-prototype`)
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj`, `Program.cs`
  - `tests/csharp/CMakeLists.txt`

## Verification Checklist

- [x] `Atlantis.PrototypeBridge.Tests` passes `PB-01`–`PB-21` (`1.58 s`; rolling-digest 4×1800 ticks in `15 ms`), plus `RC-01..RC-07` (`31`), `EX-01..EX-07`, `PT-01..PT-07` (`76`), `WE-01..WE-14` (`133`), `self_test.py --fast-ci` (`12.98 s`), and `ablation_self_test.py` (`14.09 s`).
- [x] Both `BeaconRelay.Launcher` (`BeaconRelay.exe`) and `PulseCorridor.Launcher` (`PulseCorridor.exe`) run cleanly via `dotnet run --headless-run` and build cleanly via `atlantis_project.exe build` (`10`/`12` cooked assets); `PulseCorridor` renders `1280×720` (`7` draw items) on `atlantis_runtime --headless` with `VVL = 0`.
- [x] `BeaconRelay` & `PulseCorridor` Three.js `npm.cmd ci`, `tsc --noEmit`, `export-traces`, TS pure-SHA-256 / 4×4 affine rotated-parent check (`[56,144,123,186]`), and `verify-parity --prototype` pass 4/4 policies with `0` divergent ticks (`scope=prototype_manifest`).
- [x] `check_csharp_rules.cmake` (`77` project/props files post-restore, `236` source files), `check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and Markdown relative link checks pass.

## Rollback Plan

Revert the PR cleanly; all contract hardening is strictly confined to `Atlantis.Rules.Core` (`BehaviorIr*`), `Atlantis.PrototypeBridge`, and the two prototype/example slices.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero C++/shader/renderer/C ABI/NuGet changes; `--gate --applies` confirms perf gate N/A; headless `atlantis_runtime` + `VVL = 0` verified on regenerated `PulseCorridor`.
