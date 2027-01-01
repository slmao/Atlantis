# Spec 0373: Prototype Bridge Live Host Delivery, Shared Runtime Data Packaging & Parity v2

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0373](../plans/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Approval:** Approved by slmao (joint review of Spec 0373, Plan 0373, ADR 0403)
- **Related ADR(s):** [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) (Accepted; amends [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) D2/D3, extends [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md))

## Summary

Close remaining BR-P0 gaps after [Spec 0372](0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md): add shared Windows/Android `runtimeData` packaging and content-stamped Android extraction, verify relocated live `GameHost` execution of `PulseCorridor`, preserve Path A user C# on re-import, split multi-primitive glTF meshes losslessly, and introduce backward-compatible `atlantis.parity_trace/2`.

## Non-Goals

- `atlantis.behavior_ir/2`, standalone prototype SDK, `HarborRush` (M2/M3), auto-optimization `O1–O5` (M4), and physical A1 perf/soak benchmarks (M5; MuMu 12 validates functional packaging/launch only).
- Any edits to `src/renderer/`, `src/rhi/`, `src/vulkan_backend/`, `src/runtime/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.

## Requirements

- **R1 — Shared `runtimeData` & Upgrade-Safe Android Extraction (`ADR 0403 D1`):**
  - Add optional `runtimeData: string[]` (safe forward-slash relative paths, validated on disk) to `ProjectManifest` (`schemaVersion: 1`).
  - Stage `runtimeData` in both `--target windows` and `--target android` (`project_cli`), block authoring/bridge binaries (`findForbiddenPublishedAuthoringBinary`), and emit `runtimeDataFiles` + SHA-256 `contentSha256` in `package_manifest.json`.
  - Replace `AtlantisGameActivity` length-only skip with `.atlantis_package_stamp` (`contentSha256`) invalidation, cleaning managed directories while preserving `saves/`.
  - `PrototypeProjectScaffolder` emits `runtimeData` in `atlantis.project.json` and deterministic `gameplay/parity/import_record.json`.
- **R2 — Relocated Live `GameHost` Delivery (`ADR 0403 D2`):**
  - Generated Path B `<Name>Module` exposes `CreateDefaultInputActions()`, supports `--policy Interactive` and deterministic modes, updates safe `World`/`Hud` feedback, captures PNGs (`Diagnostics.CaptureFramePng`), and exits on completion (`--exit-on-complete`).
  - Generated `Launcher` adds `--headless`, `--headless-size <WxH>`, `--exit-on-complete`, `--capture-frame <tick>:<path>`, `--replay`, and resolves `cooked/` + `shaders/` from `AppContext.BaseDirectory` with zero workspace/`ATLANTIS_SDK_ROOT` dependence.
- **R3 — Path A Re-Import Preservation & Multi-Primitive glTF (`ADR 0403 D3`):**
  - Path A isolates generated code under `src/GameLogic/Generated/` and preserves custom `src/GameLogic/*.cs` across `--overwrite` by default (opt-out via `--reset-custom-code`); Path B stays 100% zero-edit.
  - `PrototypeSceneIngestor` splits multi-primitive glTF meshes (`k > 1`) into deterministic mesh assets (`mesh/{m}/{p}`) and identity child nodes (`node/{i}/{name}/prim/{p}`), keeping primitive `0` on the owning node's `EntityGuid`; missing `POSITION` fails closed (`PB_INVALID_GLTF_PRIMITIVE`).
- **R4 — Parity Trace v2 (`ADR 0403 D4`):**
  - `atlantis.parity_trace/2` extends v1 with `executionSource`, optional `importRecordSha256`, and independent per-tick 16-hex SHA-256 `tickDigests` (`len == totalTicks`) alongside checkpoint `rollingDigest`.
  - `ParityGateVerifier` remains v1-compatible by default, computes exact independent divergent ticks from `tickDigests`, and adds CLI `--strict`, `--import-record`, and `--require-source`.
- **R5 — Non-Functional & Verification:**
  - Dual-digest 4×1800 ticks `< 250 ms`; POSIX-clean C++ on Windows MSVC + Linux GCC 13.
  - Verify via C++ Catch2 (`project_model`, `project_cli`), `PB-01..PB-30`, relocated Windows `GameHost` (`VVL = 0`, 4/4 strict parity, PNG inspection), and NDK 29 `arm64-v8a` APK build/closure (+ MuMu 12 smoke when available).

## Architectural Impact

**Yes** — see [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) (Accepted).
