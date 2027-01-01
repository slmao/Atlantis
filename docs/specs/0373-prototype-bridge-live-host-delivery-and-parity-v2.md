# Spec 0373: Prototype Bridge Live Host Delivery, Shared Runtime Data Packaging & Parity v2

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0373](../plans/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Approval:** Approved by slmao (joint review of Spec 0373, Plan 0373, ADR 0403)
- **Related ADR(s):** [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) (Accepted; amends [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) D2/D3 & extends [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md))

## Summary

Close the remaining BR-P0 delivery and verification gaps after [Spec 0372](0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md): (1) add an optional `runtimeData` packaging contract to `atlantis.project.json`, `atlantis_project publish` (Windows + Android), and content-stamped asset extraction in `AtlantisGameActivity` so migrated gameplay data ships cleanly and upgrades safely across both platforms; (2) wire generated Path B `IGameModule` / `Launcher` to run live inside `GameHost` (windowed, headless Vulkan, relocated portable Windows package, and Android APK) with real input bindings, visible scene/HUD feedback, frame capture, and live-host parity trace output; (3) preserve Path A user-authored C# on `--overwrite` re-import and upgrade multi-primitive glTF ingestion from refusal to deterministic sub-node splitting; and (4) add backward-compatible `atlantis.parity_trace/2` (exact independent per-tick digests + execution source + import-record binding) verified by an automated `R01–R15` regression suite, relocated Windows `GameHost` run, and MuMu Emulator 12 (`arm64-v8a`) functional APK smoke.

## Motivation / Problem Statement

[Spec 0372](0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md) closed audit findings `B1–B4`, `M1–M9`, `m1–m4`, and `Nit`, but four real-delivery gaps block BR-P1 (`HarborRush`) and cross-platform packaging:
1. **No shared Win/Android runtime data packaging (`R15`):** `atlantis_project publish --target android` builds an ephemeral `net10.0-android` host referencing `GameLogic.csproj` (bypassing `Launcher.csproj` `<Content>` items), so `gameplay/behavior/behavior_ir.json`, schedules, protection, and scene text are omitted from Android APKs. Additionally, `AtlantisGameActivity.ExtractPackagedAssets` skips overwriting non-`.json`/`.txt` files whenever byte lengths match, causing stale binaries on `adb install -r` upgrades.
2. **Unverified relocated live `GameHost` execution (`R01`):** `PulseCorridor` was verified via `--headless-run` and `atlantis_runtime --headless`, not as a relocated portable Windows package executing through `GameHost.Run` from input/policy to visible Vulkan frames and live-host parity traces.
3. **Re-import & multi-primitive friction (`R06`, `R12`):** Path A `--overwrite` replaces user-ported `src/GameLogic/*.cs` files, and `PrototypeSceneIngestor` rejects multi-primitive glTF meshes (`PB_UNSUPPORTED_MULTI_PRIMITIVE`) that real Three.js assets commonly emit.
4. **Independent per-tick divergence count & import binding (`R02–R05`):** `atlantis.parity_trace/1` `rollingDigest` detects inter-checkpoint drift but propagates suffix mismatches across later checkpoints and does not bind traces to an import record or execution source (`browser_node` / `offline_module` / `gamehost_headless` / `gamehost_windowed` / `android_activity`).

## Goals

- Unify runtime data packaging across `atlantis.project.json`, `atlantis_project publish` (`windows` & `android`), and content-stamped Android extraction (`AtlantisGameActivity`) with zero C ABI or shader changes.
- Prove relocated portable Windows `GameHost` execution of freshly re-imported `PulseCorridor` (real Vulkan rendering, `VVL = 0`, input/policy execution, frame capture, and live-host parity trace matching Node golden traces 4/4).
- Preserve Path A custom C# files across `--overwrite` re-import and split multi-primitive glTF meshes losslessly into deterministic child nodes.
- Introduce additive `atlantis.parity_trace/2` (v1-compatible) and `R01–R15` negative/positive automated coverage, plus MuMu Emulator 12 (`arm64-v8a`) APK functional smoke (explicitly separated from physical A1 perf certification).

## Non-Goals

- Implementing `atlantis.behavior_ir/2`, the standalone Three.js prototype SDK, or `HarborRush` (deferred to M2/M3).
- Offline auto-optimization passes `O1–O5` (deferred to M4).
- Physical Android A1 performance/FPS benchmarking or 30-minute soak (deferred to M5 once a physical A1 device is attached; MuMu Emulator 12 validates functional APK packaging, installation, asset closure, upgrade extraction, and launch only).
- Any changes to C++ `src/renderer/`, `src/rhi/`, `src/vulkan_backend/`, `src/runtime/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.

## Requirements

### Functional

- **R1 — Shared `runtimeData` Contract & Upgrade-Safe Android Extraction (`R15`):**
  - Extend `ProjectManifest` (`schemaVersion: 1`, backward-compatible) in `src/tools/project_model/` with optional `runtimeData: string[]` of safe relative forward-slash file or directory paths (default `[]`). `validateProjectOnDisk` verifies every declared path exists inside `projectRoot` and rejects traversal, absolute paths, or missing targets.
  - `atlantis_project publish` for both `--target windows` and `--target android` copies every `runtimeData` entry to `<packageRoot>/<rel>` (Windows) / APK `assets/atlantis/<rel>` (Android), enforces `findForbiddenPublishedAuthoringBinary` across staged data, and records sorted `runtimeDataFiles` plus a deterministic SHA-256 `contentSha256` over staged `package_manifest` inputs (`cooked/asset_catalog.bin` + all `runtimeData` files) inside `package_manifest.json`.
  - `AtlantisGameActivity.ExtractPackagedAssets` reads `atlantis/package_manifest.json` from APK assets and compares its content digest against `<FilesDir>/.atlantis_package_stamp`: skip extraction when equal; on mismatch (fresh install or `adb install -r` upgrade including same-length binary edits), clean previously managed extracted subdirectories (`cooked`, `shaders`, `assets`, `gameplay`) while preserving user saves, re-extract all APK `atlantis/**` entries unconditionally, and write `.atlantis_package_stamp` atomically last.
  - `PrototypeProjectScaffolder` emits `runtimeData` in `atlantis.project.json` (`gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `gameplay/parity/entity_map.json`, entry scene `.scene.txt`, and `gameplay/behavior/behavior_ir.json` for Path B) plus `gameplay/parity/import_record.json` (deterministic SHA-256 provenance of the import).

- **R2 — Live `GameHost` Execution, Visible Feedback & Relocated Portable Package (`R01`):**
  - Path B generated `<Name>Module : IGameModule`:
    - Exposes `public static InputActionMap CreateDefaultInputActions()` mapping `BehaviorIrDocument.Actions[*].KeyHint` (`1`..`9`, `Space`, etc.) to action names so `GameHost` and `AtlantisGameActivity` bind real inputs automatically.
    - During live `GameHost` execution (`context != null`), supports interactive mode (`--policy Interactive` consuming `context.Actions.WasActionJustPressed(...)`) and deterministic policy mode (`--policy <name>`), updates visible observed/emitter entities in `context.World` safely when present, renders live tick/score/hp/active-actor HUD text via `context.Hud`, optionally captures PNG frames at requested ticks via `context.Diagnostics.CaptureFramePng(...)`, and calls `context.RequestExit()` upon completing `TotalTicks` when `--exit-on-complete` is active.
    - Writes live-host parity traces from `OnFixedTick` / `OnShutdown` with `executionSource` set accurately (`gamehost_headless`, `gamehost_windowed`, `android_activity`, or `offline_module`).
  - Generated `Launcher/Program.cs` adds `--headless`, `--headless-size <WxH>`, `--exit-on-complete`, and `--capture-frame <tick>:<path>`, and resolves `cooked/asset_catalog.bin` and `shaders/shader_manifest.json` relative to `AppContext.BaseDirectory` so relocated Windows `publish` folders run standalone with zero workspace or `ATLANTIS_SDK_ROOT` dependence.

- **R3 — Path A Re-Import Code Preservation & Multi-Primitive glTF Splitting (`R06`, `R12`):**
  - Path A (`PrototypeProjectScaffolder`): place generated constants/component definitions under `src/GameLogic/Generated/<Name>Generated.cs` and keep user-owned simulation (`src/GameLogic/<Name>Simulation.cs`, `<Name>Module.cs`, and extra user `.cs` files) outside `Generated/`. On `--overwrite`, preserve existing Path A user `.cs` files by default (`PreserveCustomCode = true`, CLI `--reset-custom-code` to opt out) across atomic backup-swap; Path B remains 100% zero-edit generated.
  - Multi-primitive glTF (`PrototypeSceneIngestor`, amends [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) D3): when `mesh[m]` has `k > 1` primitives, emit each primitive `p` (`0..k-1`) as `meshes/{slug}_m{m}_p{p}.mesh.txt` (GUID `DeriveAssetGuid(entrySceneGuid, $"mesh/{m}/{p}")`) with its own material; bind primitive `0` on the owning node (preserving its bound `EntityGuid`) and emit deterministic identity-transform child nodes (`parent=<ownerNodeId>`, GUID `DeriveAssetGuid(entrySceneGuid, $"node/{i}/{nodeName}/prim/{p}")`) for primitives `1..k-1`. Fail closed with `PB_INVALID_GLTF_PRIMITIVE` if any primitive lacks `POSITION`.

- **R4 — Parity Trace v2 (`atlantis.parity_trace/2`, v1-Compatible) & Strict Verification (`R02–R05`, `R10–R11`):**
  - Define `atlantis.parity_trace/2` extending v1 additively with:
    - `executionSource`: non-empty string (`browser_node`, `offline_module`, `gamehost_headless`, `gamehost_windowed`, `android_activity`).
    - `importRecordSha256`: optional SHA-256 of `gameplay/parity/import_record.json` (mandatory on native candidates under `--strict` / `--import-record`).
    - `tickDigests`: `string[]` of length `TotalTicks` where entry `t-1` is a compact independent per-tick state SHA-256 prefix (16 lowercase hex chars over tick `t`'s variables, cooldowns, cursor, and active actors, independent of prior ticks), complementing checkpoint `rollingDigest`.
  - Both `BehaviorIrEngine` (C#) and `BehaviorIrRuntime` / `PulseCorridor` exporter (TS) emit `atlantis.parity_trace/2` (while `ParityGateVerifier` remains backward-compatible with `atlantis.parity_trace/1` unless `--strict` is specified).
  - `ParityGateVerifier` compares `tickDigests` per tick when present to pinpoint the exact first divergent tick and report the exact count of **independent** divergent ticks (`DivergentTicks`), and validates `--strict` / `--import-record <path>` (rejecting v1 traces, missing/mismatched `importRecordSha256`, or non-matching `executionSource` if `--require-source <src>` is passed).

- **R5 — Automated `R01–R15` Regression Coverage & Dual-Platform Smoke:**
  - Add C++ Catch2 tests in `tests/tools/project_model/project_model_tests.cpp` and `tests/tools/project_cli/project_cli_tests.cpp` for `runtimeData` parsing, traversal rejection, Windows/Android staging, and `contentSha256` generation.
  - Add `PB-22`–`PB-30` in `Atlantis.PrototypeBridge.Tests` covering: `atlantis.parity_trace/2` independent tick divergence localization + `--strict`/`--import-record` rejection, multi-primitive glTF child-node splitting + material preservation, Path A `--overwrite` custom-code preservation + `--reset-custom-code`, `import_record.json` provenance, live `GameHost` headless execution, and `AtlantisGameActivity` stamp-invalidation unit contract.
  - Rebuild the Windows SDK dist with cross-compiled `android/arm64-v8a/libatlantis_runtime_capi.so`, verify relocated Windows `publish` package of freshly re-imported `PulseCorridor` via real `GameHost` (rendered PNG frames, `VVL = 0`, 4/4 `verify-parity --strict` PASS), and build/install/upgrade/launch the `PulseCorridor` `arm64-v8a` APK on local **MuMu Emulator 12** (recording device/emulator metadata explicitly as functional smoke, not physical A1 perf).

### Non-functional

- **Performance:** Per-tick 16-hex SHA-256 `tickDigests` overhead stays `< 250 ms` total for 4×1800 ticks in both C# and Node; trace JSON remains compact (`~36 KB` per 1800-tick trace).
- **Memory:** Zero unbounded allocations in `AtlantisGameActivity` extraction or `project_cli` staging; atomic swap on Windows publish and Android stamp write.
- **Portability (Vulkan-only Phase 1):** `project_model` and `project_cli` compile cleanly on Windows (MSVC) and Linux (GCC 13 headless CI); no X11/Wayland or new third-party dependencies.

## Proposed Design

- **C++ Tools (`project_model` + `project_cli`):** Add `std::vector<std::string> runtimeData` to `ProjectManifest` with `isSafeRelativePath` checks; add a single shared helper `stageRuntimeDataAndComputeContentDigest(...)` called by both Windows and Android publish paths in `project_cli.cpp` to copy declared files/dirs, run `findForbiddenPublishedAuthoringBinary`, and emit `runtimeDataFiles` + `contentSha256` into `package_manifest.json`.
- **Android Host (`AtlantisGameActivity.cs`):** Read `atlantis/package_manifest.json` bytes from `AssetManager`, extract `contentSha256` (falling back to SHA-256 of raw manifest text), compare against `.atlantis_package_stamp`, and on mismatch clean managed subdirectories before re-extracting and writing the stamp last.
- **Managed Runtime & Bridge (`Atlantis.Rules.Core`, `Atlantis.PrototypeBridge`, `Atlantis.Experiment.Cli`):**
  - `BehaviorIrEngine` computes both `tickDigest` (independent per-tick SHA-256 prefix) and `rollingDigest` (chained SHA-256) in `StepTick`; `WriteTraceFromCheckpoints` emits `atlantis.parity_trace/2` with `executionSource`, optional `importRecordSha256`, and `tickDigests`.
  - `PrototypeProjectScaffolder` emits `runtimeData` in `atlantis.project.json`, writes `gameplay/parity/import_record.json`, preserves Path A custom C# outside `Generated/` on `--overwrite`, and upgrades generated Path B `Module` + `Program` for real `GameHost` headless/windowed execution, HUD/World feedback, `CreateDefaultInputActions()`, and PNG capture.
  - `PrototypeSceneIngestor` splits multi-primitive meshes into deterministic sibling mesh assets + identity child nodes while keeping single-primitive scenes byte-identical to Spec 0372.
  - `ParityGateVerifier` supports v1 & v2 traces, reports exact independent `DivergentTicks` from `tickDigests`, and exposes `--strict`, `--import-record`, `--require-source`, and `--reset-custom-code` on `Atlantis.Experiment.Cli`.

## Architectural Impact

**Yes** — recorded in [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) (`Proposed`, amending ADR 0402 D2/D3 and extending ADR 0276):
- Extends `atlantis.project.json` (`schemaVersion: 1`, additive optional `runtimeData`) and `package_manifest.json` (`runtimeDataFiles`, `contentSha256`) shared by Windows and Android publishing.
- Replaces `AtlantisGameActivity` length-only asset skip with content-stamp invalidation.
- Upgrades multi-primitive glTF ingestion from refusal to deterministic child-node splitting and introduces backward-compatible `atlantis.parity_trace/2`.

## Alternatives Considered

- **Copy `gameplay/**` implicitly in `project_cli` without `runtimeData`:** Rejected — implicit directory scraping breaks explicit project contracts and would leak authoring-only files or miss custom runtime data layouts needed by BR-P1 (`HarborRush`).
- **Keep v1 `rollingDigest`-only traces:** Rejected — rolling hashes detect drift but cannot separate exact independent divergent tick counts from chain propagation or bind traces to `import_record.json` / `executionSource`.
- **Defer multi-primitive splitting until BR-P1:** Rejected — splitting is localized to `PrototypeSceneIngestor` (<60 LOC) and unblocks standard multi-material Three.js glTF exports cleanly now.

## Testing & Verification Plan

1. C++ unit tests: `project_model_tests` + `project_cli_tests` (Windows MSVC & Linux CI).
2. C# test suites: `Atlantis.PrototypeBridge.Tests` (`PB-01`–`PB-30`), `Atlantis.Rules.Tests`, `Atlantis.Experiment.Tests`, `Atlantis.Playtest.Tests`, `Atlantis.WebExport.Tests`, `self_test.py --fast-ci`, `ablation_self_test.py`.
3. Three.js `BeaconRelay` & `PulseCorridor` (`npm.cmd ci`, `tsc --noEmit`, `export-traces` emitting `parity_trace/2` for Path B).
4. Rebuilt Windows SDK dist with cross-compiled `arm64-v8a` `libatlantis_runtime_capi.so`: `atlantis_doctor --android --json` passes all checks; `atlantis_project publish --target windows` relocated to an isolated directory runs `PulseCorridor.exe --headless --exit-on-complete --capture-frame ... --trace-out ...` across all 4 policies with `VVL = 0`, non-empty rendered PNGs, and `verify-parity --prototype --strict --import-record ... --require-source gamehost_headless` PASS (`0` divergent ticks).
5. `atlantis_project publish --target android` produces `PulseCorridor-android-arm64.apk` containing `assets/atlantis/gameplay/behavior/behavior_ir.json`; APK installs, launches, renders/logs cleanly, and survives same-length-asset upgrade (`adb install -r`) on local **MuMu Emulator 12** (recorded as emulator functional smoke, distinct from physical A1 perf).
6. Governance & boundary gates: `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies`, `git diff --check`, Markdown link check, and Linux CI.

## Risks & Open Questions

- **MuMu Emulator 12 Vulkan / ARM64 translation quirks:** MuMu Player 12 on Windows runs Android via x86_64/Hyper-V with ARM64 translation (`libhoudini`/NDK translation) and virtualized Vulkan. If MuMu's virtualized Vulkan lacks an optional extension or fails to execute `arm64-v8a` native binaries, we record the exact `adb logcat` diagnostic transparently (never masking failures) and verify APK closure + extraction unit tests independently.
- **Linux CI scope:** `project_model` / `project_cli` C++ changes must stay strictly POSIX/std::filesystem clean with zero Win32-only symbols in shared code.

## Out of Scope / Future Work

- **M2 (BR-P1A):** Standalone Three.js Prototype SDK (`templates/threejs_prototype/`) and `atlantis.behavior_ir/2`.
- **M3 (BR-P1B):** 1,000-unit playable `HarborRush` showcase (`HR-Play`, `HR-1K`, `HR-3K`).
- **M4 (BR-P2):** Explainable/rollbackable offline auto-optimization pipeline (`O1–O5`).
- **M5 (BR-P3):** Windows W1 + physical Android A1 paired `T/N0/N1` benchmarks, 30-min soak, and closed-loop orchestrator.
