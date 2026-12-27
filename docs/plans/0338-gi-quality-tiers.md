# Plan 0338: Real-Time GI Quality Tiers (`Off / Low / Medium / High`) (Wave 14C)

- **Spec:** [Spec 0338](../specs/0338-gi-quality-tiers.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-27; joint Spec 0338 + ADR 0372 + Plan 0338 sign-off authorizing implementation through verification and review-ready PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement `GiQualityTier` (`Off / Low / Medium / High`) and `GiQualityProfile` end-to-end across `Atlantis Renderer`, `shaders/diffuse_gi/specular_gi_*`, `Atlantis Runtime` & CLI, `atlantis_runtime_capi` `v1.28`, `Atlantis.Engine` C# SDK, and `Atlantis.Editor`, verified against all CPU, GPU, Fatal-VVL, Android, C#, Editor, and 1080p Bistro performance/VRAM scaling gates.

## Milestones / Task Breakdown

1. **M1 — Renderer `GiQualityTier` / `GiQualityProfile` & Scalable GI Resources (Spec R1, R2; ADR D1):**
   - Add `GiQualityTier`, `GiQualityProfile`, and `giQualityProfile()` to `diffuse_gi.h`.
   - Parameterize `ProbeWorldGiResources` (`maxSurfels`, `maxTileEntries`, `surfelMaxUpdates`, `surfelWarmupUpdates`, `farStaggeredStride`) and `estimateProbeWorldBudgetBytes()`.
   - Parameterize `SpecularGiResources` (`resolutionDivisor` `2|4`, `twoPassFilter`, `maxSsrSteps`, `maxRoughness`) and `estimateSpecularGiBudgetBytes()`, plus `DeferredSpecularGiInput::twoPassFilter`.
   - Update `shaders/diffuse_gi/{specular_gi_common.slang,specular_gi_trace.comp.slang,specular_gi_filter.comp.slang,specular_gi_compose.slang}` for `2×`/`4×` scale and bounds-safe single-pass Pass-0 filtering (`flags & 1u`).
   - Wire `ViewEffectsSettings::giQualityTier`, `DeferredKey`, `prepareDeferredLive()`, `SceneRenderPipeline::prepareLiveView()`, and `Renderer::drawFrame()`.
2. **M2 — Runtime, CLI & Live Tier Switching (Spec R3; ADR D2):**
   - Add `giQualityTier` to `BootstrapConfig` and `--gi-quality off|low|medium|high` to `cli.{h,cpp}` + `main.cpp` (scene & `--benchmark`).
   - Wire `RuntimeApplication` (`giQualityTier_`, Far Cascade scroll gating, `setGiQualityTier()` with cached/lazy catalog surface-cache build, `giQualityTier()`) and `frame_capture.cpp`.
3. **M3 — C ABI `v1.28` & `Atlantis.Engine` C# SDK (Spec R4, R5; ADR D2):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `28u`, add `AtlantisGiQualityTier`, extend `AtlantisRenderOptions` to `32 B` with `16/28/32 B` prefix checks, and implement `atlantis_rt_{set,get}_gi_quality_tier` in `runtime_capi.cpp`.
   - Add `GiQualityTier`, `GameHostOptions.GiQualityTier`, `IRenderDiagnostics.{ActiveGiQualityTier,SetGiQualityTier}`, `NativeRenderOptions` (`32 B`), P/Invoke bindings, and selective ABI `>= 1.28` gating in `Atlantis.Engine`.
4. **M4 — `Atlantis.Editor` CLI Propagation & Scene Rendering Selector (Spec R6; ADR D3):**
   - Add `--gi-quality` parsing and validation to `Program.cs`, propagate through `EditorOptions`, `RuntimeLaunch`, `RuntimeProcess`, `MainWindow.{Viewport,SavedScenes,SceneSwitch}.cs`, `SavedSceneWorkspace*.cs`.
   - Add **GI Quality** dropdown (`Scene GI Quality`) in `MainWindow.PostProcessing.cs` and `SwitchGiQualityTierAsync()` in `MainWindow.RenderDoc.cs`, staying mutually coherent with Diffuse GI and Specular GI selectors.
5. **M5 — Tests, Full Verification Gates & Bistro 1080p 4-Tier Scaling Report:**
   - Extend unit, C11 header, C ABI live-switching GPU/Fatal-VVL, renderer GPU (`Medium` quarter-res 1-pass specular & 16K surfel, `Low` Near-only), C# SDK, project_model, and Editor tests.
   - Run all Release, Debug Fatal-VVL, Android `arm64-v8a`, SPIR-V 1.0 purity, docs hygiene, and `build-prof` Bistro 1080p 4-tier (`Off / Low / Medium / High`) timing + VRAM verification checks.

## Files / Modules Touched (expected)

- **Shaders (`+0` new manifest entries):**
  - `shaders/diffuse_gi/specular_gi_common.slang`
  - `shaders/diffuse_gi/specular_gi_trace.comp.slang`
  - `shaders/diffuse_gi/specular_gi_filter.comp.slang`
  - `shaders/diffuse_gi/specular_gi_compose.slang`
- **Renderer:**
  - `src/renderer/include/atlantis/renderer/diffuse_gi.h`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/diffuse_gi.cpp`
  - `src/renderer/src/specular_gi.cpp`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/renderer.cpp`
- **Runtime & C ABI:**
  - `src/runtime/include/atlantis/runtime/bootstrap_config.h`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/cli.h`, `src/runtime/cli.cpp`, `src/runtime/main.cpp`
  - `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **C# SDK (`Atlantis.Engine`):**
  - `src/csharp/Atlantis.Engine/RenderDiagnostics.cs`
  - `src/csharp/Atlantis.Engine/GameTypes.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Editor (`Atlantis.Editor`):**
  - `src/editor_app/Atlantis.Editor/Program.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.cs`
  - `src/editor_app/Atlantis.Editor/RuntimeProcess.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.PostProcessing.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.RenderDoc.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.Viewport.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.SavedScenes.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.SceneSwitch.cs`
  - `src/editor_app/Atlantis.Editor/SavedSceneWorkspace.cs`
  - `src/editor_app/Atlantis.Editor/SavedSceneWorkspaceReuse.cs`
- **Tests:**
  - `tests/renderer/diffuse_gi_tests.cpp`
  - `tests/vulkan_backend/specular_gi_gpu_tests.cpp` (or dedicated tier GPU test)
  - `tests/runtime/cli_tests.cpp`
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/tools/project_model/project_model_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/DynamicCatalogTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/PostProcessingPanelTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/SavedSceneTests.cs`

## Sequencing & Dependencies

`M1` (Renderer + Specular GI shaders) → `M2` (Runtime + CLI + live setter) → `M3` (C ABI v1.28 + `Atlantis.Engine`) → `M4` (`Atlantis.Editor`) → `M5` (full verification & Bistro 1080p 4-tier scaling benchmark).

## Verification Checklist

- [ ] Unit tests: `diffuse_gi_tests` (`GiQualityProfile` & monotonic VRAM), `cli_tests` (`--gi-quality`), `capi_header_c11_test` (`v1.28`, `32 B`), `project_model_tests`, `Atlantis.Engine.Tests` (`render-options`), `Atlantis.Editor.Tests`, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`.
- [ ] Shader manifest & SPIR-V 1.0 purity: `shader_system` (`uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`), `spirv-val --target-env vulkan1.0`.
- [ ] GPU & Debug Fatal-VVL tests: `vulkan_backend -L gpu` (quarter-res 1-pass Specular GI, 16K Surfel `Medium`, Near-only `Low`) and `runtime_capi_tests` (v1.24/v1.26/v1.28 prefix compat + live `Off <-> Low <-> Medium <-> High` switching, `0` VVL errors).
- [ ] Image regression tests: `image_regression -L gpu` (`169/169` pass).
- [ ] Cross-platform & Docs hygiene: Android `arm64-v8a` Clang `-Werror` clean; relative Markdown links & LF line endings clean.
- [ ] Performance & VRAM gate: `build-prof` Bistro `1920×1080` across all 4 tiers confirms monotonic `Off < Low < Medium < High` GPU frame time and VRAM with zero `High` regression.

## Rollback Plan

Revert the PR commit(s) cleanly: no scene/asset schema, manifest budget, or `atlantis.remote/1` wire format changes exist, and pre-existing v1.27 C ABI callers revert transparently.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
