# Plan 0358: GI Visual Debug Views & Automated Mobile/Desktop GI Performance & Quality Regression Baseline

- **Spec:** [Spec 0358](../specs/0358-gi-visual-debug-views-and-regression-baseline.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Maintainer, 2026-12-30 (joint Spec 0358 + ADR 0392 + Plan 0358 sign-off authorizing implementation through verification and review-ready PR)

## Objective

Implement unified GI visual debug views (`Off` + 10 views), live `AtlantisGiStatsV1` telemetry across Renderer, Runtime, C ABI `v1.41`, C# SDK, `atlantis.remote/1`, and `Atlantis.Editor`, and a committed automated Mobile/Desktop GI VRAM, quality, and performance regression baseline enforced in CI and hardware profiling.

## Milestones / Task Breakdown

1. **Task 1 — Renderer & Shader Unified `GiDebugView` + `LiveViewGiStats` (Spec R1, R2; ADR D1):**
   - Extend `WorldProbeDebugMode` (`5=CascadeCoverage`, `6=FarFieldSkyVis`, `7=SurfelBentAo`), add `GiDebugView` (`0..10`), mapping helpers, `kWorldProbeDebugShift = 5U`, `ViewEffectsSettings::giDebugView`, and `LiveViewGiStats` snapshot in `diffuse_gi.h/.cpp`, `scene_render_pipeline.h/.cpp`, and `deferred_frame.cpp`.
   - Bypass Specular GI compose when Diffuse debug (`1..7`) is active; feed `SpecularGiDebugMode` (`1..3`) when Specular debug (`8..10`) is active; stamp Forward 3-bit debug selector in `surfaceCacheInfo[3]` bits `5..7`.
   - Add cold debug branches `5, 6, 7` in `shaders/deferred_opaque_probe/resolve.slang` and uniform Forward debug tail branch in `shaders/pbr_ibl/pbr_ibl.slang` & `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`.
2. **Task 2 — Runtime, CLI & Additive C ABI `v1.41` + C# Engine SDK (Spec R3, R4; ADR D2):**
   - Add `giDebugView_`, `setGiDebugView()`, `giDebugView()`, and `giStats()` to `RuntimeApplication` (`runtime_application.h/.cpp`, `frame_capture.cpp`), plus `--gi-debug-view` CLI flag (`cli.h/.cpp`, `main.cpp`, `bootstrap_config.h`).
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `39u` in `atlantis_runtime_capi.h` and implement `atlantis_rt_set_gi_debug_view`, `atlantis_rt_get_gi_debug_view`, `atlantis_rt_get_gi_stats` in `runtime_capi.cpp`.
   - Add C# `Atlantis.Engine` wrappers (`NativeMethods.cs`, `NativeTypes.cs`, `NativeRuntimeBridge.cs`, `GameHost.cs`, `Interfaces.cs`).
3. **Task 3 — `RuntimeControl`, `atlantis.remote/1` Codec/Conformance & `Atlantis.Editor` Viewport UI (Spec R4; ADR D3):**
   - Add `GiDebugView`, `GiQualityTier`, `GiRuntimeStats`, `GiState`, `SetGiViewRequest`, `RuntimeStatus::supportsGiDebugView`, `giState()`, and `setGiView()` to `atlantis::connection::RuntimeControl` and `RuntimeControlHost`.
   - Implement `control.giState` and `control.setGiView` in `src/remote/` (`codec.h`, `codec_control.cpp`, `remote_server.cpp`, `remote_client_control.cpp`) and `src/csharp/Atlantis.Gameplay/` (`Control.cs`, `Remote/Codec.cs`, `Remote/RemoteSession.cs`); update `docs/architecture/remote_protocol.md` and `tests/csharp/conformance/` (`conformance_tests.cpp`, `codec_vectors.jsonl`).
   - Add GI Debug View & GI Quality Tier selector + live VRAM/status summary to `Atlantis.Editor`'s Viewport `View` menu (`MainWindow.Viewport.cs`, `MainWindow.GiDebug.cs`, `Session/EditorWorker.GiDebug.cs`) with unit tests in `src/editor_app/tests/Atlantis.Editor.Tests/`.
4. **Task 4 — Committed GI Regression Baseline, Headless GPU Suite & Hardware Perf Runner (Spec R5; ADR D4):**
   - Commit `tests/performance/gi_regression_baseline.json` (`atlantis.gi_regression_baseline/1`).
   - Implement `tests/vulkan_backend/gi_regression_baseline_gpu_tests.cpp` (`[vulkan][gpu][gi_baseline]`), register in `tests/vulkan_backend/CMakeLists.txt`, and wire `[gi_baseline]` into `tools/ci/linux/run_tier2.sh`.
   - Add `tools/perf/run_gi_regression.py` supporting `--mode headless` (CI/local VRAM + quality) and `--mode full` (headless + hardware Bistro benchmarks with JSON/Markdown verdict report).
   - Add unit/integration coverage in `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/cli_tests.cpp` (or `diffuse_gi_voxelizer_tests.cpp`), `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`, `tests/remote/remote_control_tests.cpp`, and `tests/csharp/Atlantis.Engine.Tests/`.

## Files / Modules Touched (expected)

- **Governance & Docs:**
  - `docs/specs/0358-gi-visual-debug-views-and-regression-baseline.md`
  - `docs/adr/0392-gi-debug-view-contract-and-headless-gi-regression-baseline.md`
  - `docs/plans/0358-gi-visual-debug-views-and-regression-baseline.md`
  - `docs/specs/README.md`
  - `docs/architecture/remote_protocol.md`
- **Shaders:**
  - `shaders/deferred_opaque_probe/resolve.slang`
  - `shaders/pbr_ibl/pbr_ibl.slang`
  - `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`
- **Renderer:**
  - `src/renderer/include/atlantis/renderer/diffuse_gi.h`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/diffuse_gi.cpp`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/src/scene_render_pipeline.cpp`
- **Runtime & C ABI:**
  - `src/runtime/include/atlantis/runtime/bootstrap_config.h`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/include/atlantis/runtime/runtime_control_host.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
  - `src/runtime/src/runtime_control_host.cpp`
  - `src/runtime/cli.h`, `src/runtime/cli.cpp`, `src/runtime/main.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Connection & Remote:**
  - `src/connection/include/atlantis/connection/runtime_control.h`
  - `src/remote/src/codec.h`, `src/remote/src/codec_control.cpp`, `src/remote/src/remote_server.cpp`, `src/remote/src/remote_client_control.cpp`
- **C# SDK & Editor App:**
  - `src/csharp/Atlantis.Gameplay/Control.cs`, `src/csharp/Atlantis.Gameplay/Remote/Codec.cs`, `src/csharp/Atlantis.Gameplay/Remote/RemoteSession.cs`
  - `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`, `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.Viewport.cs`, `src/editor_app/Atlantis.Editor/MainWindow.GiDebug.cs` (new), `src/editor_app/Atlantis.Editor/Session/EditorWorker.GiDebug.cs` (new)
- **Baseline, Scripts & Tests:**
  - `tests/performance/gi_regression_baseline.json` (new)
  - `tools/perf/run_gi_regression.py` (new)
  - `tools/ci/linux/run_tier2.sh`
  - `tests/vulkan_backend/CMakeLists.txt`, `tests/vulkan_backend/gi_regression_baseline_gpu_tests.cpp` (new)
  - `tests/renderer/diffuse_gi_tests.cpp`
  - `tests/runtime/cli_tests.cpp` (or existing CLI test file)
  - `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/remote/remote_control_tests.cpp`, `tests/remote/remote_codec_tests.cpp`
  - `tests/csharp/conformance/conformance_tests.cpp`, `tests/csharp/conformance/codec_vectors.jsonl`, `tests/csharp/Atlantis.Gameplay.Tests/` (if needed), `tests/csharp/Atlantis.Engine.Tests/`
  - `src/editor_app/tests/Atlantis.Editor.Tests/GiDebugViewTests.cs` (new), `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs`

## Sequencing & Dependencies

Task 1 (Renderer + Shaders) → Task 2 (Runtime + C ABI + C# Engine) → Task 3 (`RuntimeControl` + `atlantis.remote/1` + `Atlantis.Editor`) → Task 4 (Baseline JSON + GPU test + `run_gi_regression.py` + CI wiring). Tasks 1–3 build bottom-up with zero circular dependencies; Task 4 validates all prior layers end-to-end.

## Verification Checklist

- [ ] **Shader & Descriptor Budgets:** `atlantis_shader_system_tests` (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`, `+0` permutations, `resolve.slang` = 4 SSBOs).
- [ ] **Unit & Conformance Tests:** `atlantis_renderer_tests "[diffuse_gi]"`, `atlantis_runtime_tests`, `atlantis_remote_tests`, `conformance_tests` (`codec_vectors.jsonl` exact match), C# `Atlantis.Gameplay.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`.
- [ ] **C11 & Headless C ABI `v1.41`:** `atlantis_runtime_capi_tests` (all existing + Spec 0358 Deferred High & Forward Low debug views + `AtlantisGiStatsV1` VRAM/flags checks).
- [ ] **Headless GPU Regression Baseline:** `atlantis_vulkan_backend_gpu_tests "[gi_baseline]"` + full `vulkan_backend -L gpu` suite passing against `tests/performance/gi_regression_baseline.json`.
- [ ] **Image Regression:** `atlantis_image_regression_tests` (`0` golden regressions with `GiDebugView::Off`).
- [ ] **Vulkan Validation Layers:** Debug `ATLANTIS_VVL_FATAL=1` clean (`0` errors) on `[gi_baseline]`, `Spec 0358` CAPI, and `[specular_gi]`.
- [ ] **Android Cross-Compile:** `build-android` `atlantis_runtime_android` + `atlantis_runtime_capi` (`0` Clang `-Werror` warnings/errors).
- [ ] **Hardware Perf & Regression Runner:** `python tools/perf/run_gi_regression.py --mode full` passes on idle GPU (`gpu_span_ms p50` delta `<= +0.10 ms` vs `8.394 ms`, Diffuse GI VRAM `<= 20.0 MiB`, `upload_bytes == 0`).
- [ ] **Linux Headless CI:** 5/5 green including `[gi_baseline]` in `run_tier2.sh`.

## Rollback Plan

Single self-contained PR on `spec/0358-gi-visual-debug-views-and-regression-baseline`. Reverting the merge commit cleanly restores `ATLANTIS_CAPI_VERSION_MINOR = 38u`, removes the additive `control.giState` / `control.setGiView` RPCs and Editor menu items, and restores shaders/tests with zero impact on saved scenes or assets.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md) with zero deltas.
