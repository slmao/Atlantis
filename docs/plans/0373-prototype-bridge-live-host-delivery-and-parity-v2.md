# Plan 0373: Prototype Bridge Live Host Delivery, Shared Runtime Data Packaging & Parity v2

- **Spec:** [Spec 0373](../specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0373, Plan 0373, ADR 0403)

## Milestones & Sequencing

`M1` + `M2` (parallel) → `M3` → `M4` → `M5`:
1. **M1 (`Spec R1`):** `ProjectManifest::runtimeData` (`project_model`), unified Win/Android staging + `contentSha256` (`project_cli`), `.atlantis_package_stamp` (`AtlantisGameActivity.cs`), C++ Catch2 tests.
2. **M2 (`Spec R4`):** Independent per-tick `tickDigests` & `atlantis.parity_trace/2` (`BehaviorIrEngine.cs`, `behavior_ir_runtime.ts`, `PrototypeManifestModels.cs`, `ParityGateVerifier.cs`, `Atlantis.Experiment.Cli`).
3. **M3 (`Spec R2/R3`):** Multi-primitive child-node splitting (`PrototypeSceneIngestor.cs`), Path A `Generated/` preservation, `import_record.json`, `runtimeData`, and live `GameHost` Path B `Module`/`Launcher` (`PrototypeProjectScaffolder.cs`).
4. **M4 (`Spec R5`):** Regenerate `PulseCorridor` (v2 traces + zero-edit native) and refresh `BeaconRelay` (preserving ported simulation); add `PB-17` (upgraded) and `PB-22`–`PB-30`.
5. **M5 (`Spec R5`):** Cross-compile `arm64-v8a` `libatlantis_runtime_capi.so`, verify relocated Windows `GameHost` (`VVL = 0`, PNGs, strict 4/4 parity), Android APK closure, and regression/governance checks.

## Files / Modules Touched

- **Docs:** `docs/specs/0373-*.md`, `docs/plans/0373-*.md`, `docs/adr/0403-*.md`, `docs/specs/README.md`.
- **C++ Tools & Tests:** `src/tools/project_model/{include/.../project_manifest.h,src/project_manifest.cpp}`, `src/tools/project_cli/{include/.../project_cli.h,src/project_cli.cpp}`, `tests/tools/{project_model/project_model_tests.cpp,project_cli/project_cli_tests.cpp}`.
- **C# & TS:** `src/csharp/Atlantis.Android/AtlantisGameActivity.cs`, `src/csharp/Atlantis.Rules.Core/BehaviorIrEngine.cs`, `src/csharp/Atlantis.PrototypeBridge/*.cs`, `src/csharp/Atlantis.Experiment.Cli/Program.cs`, `examples/threejs_prototypes/{shared/behavior_ir_runtime.ts,PulseCorridor/*}`, `examples/csharp/{BeaconRelay,PulseCorridor}/*`, `tests/csharp/{Atlantis.PrototypeBridge.Tests/Program.cs,CMakeLists.txt}`.

## Verification Checklist

- [x] Unit tests: `atlantis_project_model_tests` (`235`/`13`), `atlantis_project_cli_tests` (`403`/`16`), `PB-01..PB-30` (Release `2.10s` / Debug `2.56s`), `Rules` (`31`), `Experiment` (`EX-01..07` + CLI), `Playtest` (`76`), `WebExport` (`133`).
- [x] Relocated Windows `GameHost` + VVL: isolated `PulseCorridor.exe --headless --headless-size 1280x720` (unset `ATLANTIS_SDK_ROOT`) 4/4 policies, `VVL = 0`, visually inspected PNGs, `verify-parity --strict --import-record ... --require-source gamehost_headless` PASS (`0` divergent ticks).
- [ ] Android APK & MuMu 12 smoke: **Build & closure PASS** (NDK 29 `libatlantis_runtime_capi.so`, `atlantis_doctor --android` 8/8, Release `57.9 MB` & Debug+VVL `66.8 MB` APKs `missing=[]`, `forbidden=[]`); **MuMu 12 live launch Environment-Blocked** (host MuMu `4.1.33.3741` requires mandatory vendor update to `5.30.1.3586`).
- [x] Governance: `self_test.py --fast-ci`, `ablation_self_test.py`, `check_csharp_rules.cmake` (`77`/`237`), `check_editor_app_packages.cmake` (`3`/`3`), `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (all schema additions are backward-compatible). Follows [definition-of-done.md](../process/definition-of-done.md); delta: zero renderer/shader/runtime/C ABI/NuGet edits, and MuMu 12 live launch is transparently recorded as environment-blocked.
