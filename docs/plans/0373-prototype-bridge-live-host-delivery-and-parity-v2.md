# Plan 0373: Prototype Bridge Live Host Delivery, Shared Runtime Data Packaging & Parity v2

- **Spec:** [Spec 0373](../specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0373, Plan 0373, ADR 0403)

## Objective

Implement [Spec 0373](../specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md) and [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) in one cleanly verifiable PR: unified Win/Android `runtimeData` packaging and stamp-validated Android extraction, real relocated `GameHost` execution + visual/input feedback, Path A re-import preservation, multi-primitive glTF child-node splitting, `atlantis.parity_trace/2`, and end-to-end Windows + MuMu Emulator 12 smoke verification.

## Milestones / Task Breakdown

1. **M1 — Shared `runtimeData` Contract & Upgrade-Safe Android Extraction (`Spec 0373 R1`, `ADR 0403 D1`):**
   - Extend `ProjectManifest` (`src/tools/project_model/include/atlantis/tools/project_model/project_manifest.h`, `src/tools/project_model/src/project_manifest.cpp`) with optional `runtimeData: string[]` + safe relative path and on-disk existence validation.
   - Update `src/tools/project_cli/src/project_cli.cpp` to stage `runtimeData` identically into Windows publish roots and Android APK `assetsBundle`, check `findForbiddenPublishedAuthoringBinary`, and emit `runtimeDataFiles` + SHA-256 `contentSha256` into `package_manifest.json`.
   - Update `src/csharp/Atlantis.Android/AtlantisGameActivity.cs` (`ExtractPackagedAssets`) to invalidate and clean managed subdirectories on `package_manifest.json` content-stamp mismatch (fixing same-length binary upgrade staleness).
   - Add unit tests in `tests/tools/project_model/project_model_tests.cpp` and `tests/tools/project_cli/project_cli_tests.cpp`.

2. **M2 — `atlantis.parity_trace/2` & Independent Per-Tick Digests (`Spec 0373 R4`, `ADR 0403 D4`):**
   - Update `src/csharp/Atlantis.Rules.Core/BehaviorIrModels.cs` & `BehaviorIrEngine.cs` and mirror in `examples/threejs_prototypes/shared/behavior_ir_runtime.ts` to compute per-tick independent 16-hex SHA-256 `tickDigests` alongside checkpoint `rollingDigest` and emit `atlantis.parity_trace/2` (`executionSource`, optional `importRecordSha256`, `tickDigests`).
   - Update `src/csharp/Atlantis.PrototypeBridge/PrototypeManifestModels.cs`, `ParityGateVerifier.cs`, and `src/csharp/Atlantis.Experiment.Cli/Program.cs` to accept v1 & v2 traces, pinpoint exact independent divergent ticks from `tickDigests`, and support `--strict`, `--import-record <path>`, `--require-source <src>`, and `--reset-custom-code`.

3. **M3 — Multi-Primitive glTF Splitting, Path A Preservation & Live `GameHost` Scaffolding (`Spec 0373 R2/R3`, `ADR 0403 D2/D3`):**
   - Update `src/csharp/Atlantis.PrototypeBridge/PrototypeSceneIngestor.cs` to split multi-primitive glTF meshes into deterministic mesh assets + identity child nodes (failing closed with `PB_INVALID_GLTF_PRIMITIVE` on malformed primitives).
   - Update `src/csharp/Atlantis.PrototypeBridge/PrototypeProjectScaffolder.cs`: emit `runtimeData` in `atlantis.project.json` and `gameplay/parity/import_record.json`; isolate Path A generated code under `src/GameLogic/Generated/` and preserve user C# files across `--overwrite` by default; upgrade Path B generated `<Name>Module` (`CreateDefaultInputActions()`, interactive + deterministic policy modes, safe `World`/`Hud` feedback, PNG capture via `Diagnostics.CaptureFramePng`, `RequestExit`) and `Launcher/Program.cs` (`--headless`, `--headless-size`, `--exit-on-complete`, `--capture-frame`, standalone `AppContext.BaseDirectory` resolution).

4. **M4 — Prototype/Example Regeneration & Automated Suite (`PB-22`–`PB-30`):**
   - Update `examples/threejs_prototypes/PulseCorridor/src/export_golden_traces.ts` (emit `atlantis.parity_trace/2` with `executionSource="browser_node"`) and regenerate golden traces; regenerate `examples/csharp/PulseCorridor/` zero-edit via `import-prototype`; refresh `examples/csharp/BeaconRelay/` with `runtimeData`, `Generated/`, and `import_record.json` while preserving ported `BeaconRelaySimulation.cs`.
   - Add `PB-22`–`PB-30` in `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs` covering `R01–R15` positive/negative cases.

5. **M5 — SDK Rebuild (`win-x64` + `arm64-v8a`), Relocated Windows `GameHost` & MuMu Emulator 12 Smoke (`Spec 0373 R5`):**
   - Cross-compile `libatlantis_runtime_capi.so` (`arm64-v8a`, NDK 29) and rebuild `atlantis_sdk_dist`; verify `atlantis_doctor --android --json` reports `ok: true`.
   - Publish `PulseCorridor` (`--target windows`, Release & Debug), copy to an isolated external directory (unset `ATLANTIS_SDK_ROOT`), run `PulseCorridor.exe --headless --exit-on-complete --capture-frame ... --trace-out ...` for all 4 policies (`VVL = 0`, non-empty PNGs), and verify `verify-parity --prototype --strict --import-record ... --require-source gamehost_headless` PASS (`0` divergent ticks).
   - Publish `PulseCorridor` (`--target android`, Debug/Release), verify APK asset closure (`assets/atlantis/gameplay/behavior/behavior_ir.json` + `package_manifest.json`), install/launch/upgrade (`adb install -r`) on local **MuMu Emulator 12**, and record exact logcat/screenshot/status evidence.
   - Run full regression (`PB-01`–`PB-30`, C++ tool tests, C# suites, P0-C/P2-C self-tests, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies`, Markdown link checks) and open review-ready PR.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md`
  - `docs/plans/0373-prototype-bridge-live-host-delivery-and-parity-v2.md`
  - `docs/adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md`
  - `examples/csharp/BeaconRelay/src/GameLogic/Generated/BeaconRelayGenerated.cs`, `gameplay/parity/import_record.json`
  - `examples/csharp/PulseCorridor/gameplay/parity/import_record.json` (zero-edit output of `import-prototype`)
- **Modified:**
  - `docs/specs/README.md`
  - `src/tools/project_model/include/atlantis/tools/project_model/project_manifest.h`, `src/tools/project_model/src/project_manifest.cpp`
  - `src/tools/project_cli/src/project_cli.cpp`
  - `src/csharp/Atlantis.Android/AtlantisGameActivity.cs`
  - `src/csharp/Atlantis.Rules.Core/BehaviorIrModels.cs`, `BehaviorIrEngine.cs`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeManifestModels.cs`, `PrototypeSceneIngestor.cs`, `PrototypeProjectScaffolder.cs`, `ParityGateVerifier.cs`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `examples/threejs_prototypes/shared/behavior_ir_runtime.ts`
  - `examples/threejs_prototypes/PulseCorridor/src/export_golden_traces.ts`, `golden_traces/*.trace.json`
  - `examples/csharp/BeaconRelay/` (`atlantis.project.json`, `src/Launcher/*`, `src/GameLogic/BeaconRelayModule.cs`)
  - `examples/csharp/PulseCorridor/` (zero-edit regenerated output of `import-prototype`)
  - `tests/tools/project_model/project_model_tests.cpp`, `tests/tools/project_cli/project_cli_tests.cpp`
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`

## Sequencing & Dependencies

`M1` (`runtimeData` & Android stamp) and `M2` (`parity_trace/2`) are independent and land first → `M3` (scaffolder + multi-primitive ingestor) depends on `M1` & `M2` → `M4` (regenerated prototypes + `PB-22`–`PB-30`) depends on `M3` → `M5` (SDK rebuild, relocated Windows `GameHost`, and MuMu Emulator 12 smoke) validates the complete vertical slice.

## Verification Checklist

- [x] Unit tests: `atlantis_project_model_tests` (`235` assertions / `13` cases), `atlantis_project_cli_tests` (`403` assertions / `16` cases), `Atlantis.PrototypeBridge.Tests` (`PB-01`–`PB-30`, Release `2.10 s` / Debug `2.28 s`), `Atlantis.Rules.Tests` (`31`), `Atlantis.Experiment.Tests` (`EX-01`–`EX-07` + CLI), `Atlantis.Playtest.Tests` (`76`), `Atlantis.WebExport.Tests` (`133`).
- [x] Headless integration & relocated host: `PulseCorridor` relocated Windows `publish` package (isolated dir, unset `ATLANTIS_SDK_ROOT`) ran all 4 policies via real `GameHost --headless --headless-size 1280x720 --exit-on-complete --capture-frame`, producing visually verified HUD+3D PNG frames (`81 KB` each) and `verify-parity --strict --import-record ... --require-source gamehost_headless` PASS (`4/4`, `0` divergent ticks).
- [x] Vulkan Validation Layers clean: `VVL = 0` errors across all 4 relocated Windows `PulseCorridor` `GameHost` runs (`Debug` validation enabled).
- [ ] Android APK & MuMu Emulator 12 functional smoke: **Build & closure PASSED** (`arm64-v8a` `libatlantis_runtime_capi.so` cross-compiled with NDK 29; `atlantis_doctor --android --json` `ok: true` 8/8; `PulseCorridor-android-arm64.apk` Release `57.9 MB` / Debug+VVL `66.8 MB` built with `missing=[]`, `forbidden=[]`, `runtimeDataFiles=6`, `contentSha256` validated); **live MuMu 12 install/launch Environment-Blocked** (host `MuMu Player 12` `4.1.33.3741` refused VM boot due to mandatory vendor update to `5.30.1.3586` per `shell.log`).
- [x] Governance & regression: `self_test.py --fast-ci` (`17.64 s`), `ablation_self_test.py` (`23.84 s`), `check_csharp_rules.cmake` (`77`/`237`), `check_editor_app_packages.cmake` (`3`/`3`), `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and Markdown link checks clean.

## Rollback Plan

Revert the PR cleanly. All schema extensions (`runtimeData`, `runtimeDataFiles`/`contentSha256`, `atlantis.parity_trace/2`) are strictly additive and backward-compatible with v1 projects and traces.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero changes to `src/renderer/`, `src/rhi/`, `src/vulkan_backend/`, `src/runtime/`, `shaders/`, C ABI, or NuGet lockfiles; MuMu Emulator 12 evidence is strictly reported as functional/packaging smoke and never as physical A1 performance certification.
