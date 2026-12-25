# Plan 0313 — Surfel GI Productization: C ABI v1.22, C# SDK, Editor Selector & Dynamic Light GI Linkage (Wave 10C)

- **Spec:** [Spec 0313](../specs/0313-surfel-gi-capi-editor-and-dynamic-light-linkage.md)
- **ADR:** [ADR 0347](../adr/0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Joint Human Review:** Approved (user, 2026-12-25; Q1/Q2 confirmed as recommended; merged via PR #718; renumbered `0304/0339 -> 0313/0347` post-merge to deduplicate concurrent PR #716/#717 numbering)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 10C: expose `ProbeSurfel` in C ABI v1.22 and `Atlantis.Engine`, add `--diffuse-gi` CLI propagation and an interactive `Scene Rendering` Diffuse GI mode selector in `Atlantis.Editor` (via owned-Runtime restart), and wire CPU `Step`/`Continuous` dynamic-lighting reactivity (`DynamicLightHost` Spot/Point + `AtmosphereOverride` + scene lights) into `ProbeWorld`/`ProbeHybrid`/`ProbeSurfel` with `+0` SPIR-Vs, `+0 B` VRAM, and `0 ms` static-frame overhead.

## Milestones / Task Breakdown

1. **M1 — C ABI v1.22 & Managed `Atlantis.Engine` Surface (R1, R2):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `22u` and append `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3` in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
   - Map `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL` in `src/runtime/capi/src/runtime_capi.cpp` with strict `Deferred`-only and range validation.
   - Add `DiffuseGiMode.ProbeSurfel = 3u` in `src/csharp/Atlantis.Engine/RenderDiagnostics.cs`, update `GameHost.cs` validation, and enforce ABI `>= 1.22` for `ProbeSurfel` (preserving `>= 1.18` for prior modes) in `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`.
2. **M2 — Dynamic Light & Atmosphere GI Reactivity (R4):**
   - Add `DiffuseGiLightingChange` (`None`/`Continuous`/`Step`) to `LiveViewPrepareInput` (`src/renderer/include/atlantis/renderer/scene_render_pipeline.h`) and `ProbeWorldGiResources::applyLightingChange()` + boost counters (`surfelRelightBoostFrames`, `worldProbeFastFrames`, `dynamicLightingActive`) in `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/{diffuse_gi.cpp,scene_render_pipeline.cpp}`.
   - Update `shaders/diffuse_gi/{surfel_maintain,surfel_light}.comp.slang` for bit-3 `dynamicLightingActive` responsive rotation/EMA; verify `20/20` GI SPIR-Vs pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`.
   - Add `DiffuseGiLightingTracker` in `src/runtime/include/atlantis/runtime/runtime_application.h` and wire into `src/runtime/src/{runtime_application.cpp,frame_capture.cpp}` over finalized `FrameLightingData`, `LocalLightSpotData`, sky flag, and environment generation.
3. **M3 — `Atlantis.Editor` CLI Propagation & Interactive GI Switcher (R3):**
   - Add `--diffuse-gi` parsing/validation in `src/editor_app/Atlantis.Editor/Program.cs` and propagate `DiffuseGiMode` through `EditorOptions`, `RuntimeLaunch`, `RuntimeProcess.BuildArguments()`, `MainWindow.Viewport.cs`, `MainWindow.SavedScenes.cs`, `MainWindow.SceneSwitch.cs`, `SavedSceneWorkspace.cs`, and `SavedSceneWorkspaceReuse.cs`.
   - Generalize the camera-preserving staged-viewport Runtime restart helper (`MainWindow.RenderDoc.cs`) for render-option restarts with `AskToLeave` protection, and add the **Diffuse GI** selector row to `BuildSceneRenderingCard()` (`MainWindow.PostProcessing.cs`).
4. **M4 — Automated Unit, Managed, Editor & Fatal-VVL GPU Tests (R5):**
   - Update `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp` (validation + live `Deferred + ProbeSurfel` dynamic Spot/Point & `AtmosphereOverride` bounce + PNG capture under Fatal VVL), and `tests/tools/project_model/project_model_tests.cpp` (`1.22.`).
   - Add `DiffuseGiLightingTracker` / `applyLightingChange` unit tests in `tests/renderer/` and Fatal-VVL `Step`/`Continuous` dynamic Spot-light GI tests in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`.
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`render-options`) and `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}`; run `tests/csharp/check_csharp_rules.cmake`.
5. **M5 — Full Gates & Cross-Platform Verification (R5):**
   - Run Release (`shader_system`, `renderer`, `vulkan_backend -L gpu`, `runtime_capi`, `project_model`, `image_regression -L gpu`, `csharp`, `editor_app`), Windows Debug (`[diffuse_gi]` + `[runtime_capi]` Fatal VVL), and Android `arm64-v8a` (`atlantis_runtime_host` + `atlantis_runtime_capi`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` | C ABI v1.22 `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3` & validation | R1 |
| `src/csharp/Atlantis.Engine/{RenderDiagnostics.cs,GameHost.cs,Native/NativeRuntimeBridge.cs}` | `DiffuseGiMode.ProbeSurfel`, range guard, ABI `>= 1.22` check | R2 |
| `src/editor_app/Atlantis.Editor/{Program.cs,RuntimeProcess.cs,MainWindow.cs,MainWindow.Viewport.cs,MainWindow.PostProcessing.cs,MainWindow.RenderDoc.cs,MainWindow.DocumentLifecycle.cs,MainWindow.SavedScenes.cs,MainWindow.SceneSwitch.cs,SavedSceneWorkspace.cs,SavedSceneWorkspaceReuse.cs}` | `--diffuse-gi` CLI/launch propagation & `Scene Rendering` GI selector with safe owned-Runtime restart | R3 |
| `src/renderer/include/atlantis/renderer/{scene_render_pipeline.h,diffuse_gi.h}`, `src/renderer/src/{diffuse_gi.cpp,scene_render_pipeline.cpp}`, `shaders/diffuse_gi/{surfel_maintain.comp.slang,surfel_light.comp.slang}`, `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/{runtime_application.cpp,frame_capture.cpp}` | `DiffuseGiLightingTracker`, `DiffuseGiLightingChange`, `applyLightingChange()`, `lightingVersion` + relight boost + `dynamicLightingActive` | R4 |
| `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/renderer/`, `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}` | C11, Fatal-VVL GPU, unit, managed C#, project-model, and Editor tests | R5 |

## Sequencing & Dependencies

`M1 (C ABI + C# SDK)` → `M2 (Dynamic Light GI Reactivity)` → `M3 (Editor CLI & UI Selector)` → `M4 (Tests)` → `M5 (Full Gates)`. Builds directly on `origin/main` (`c1ee4765`, containing merged PR #711 dynamic lights, PR #712 Wave 10B, PR #714 VFX V1-R2, and PR #715 Animation V1.1 Batch 2).

## Verification Checklist

- [x] `R1`: C11 header test enforces `1.22.0`, `sizeof(AtlantisRenderOptions) == 16`, `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL == 3`; invalid combinations (`Default`/`Forward`, `> 3`) return `ATLANTIS_RESULT_INVALID_ARGUMENT`.
- [x] `R2`: `Atlantis.Engine` `render-options` tests verify `DiffuseGiMode.ProbeSurfel = 3u`, `Forward/Default` early rejection (`ExitInitOrConfigError`), ABI `>= 1.22` guard, and `check_csharp_rules.cmake` clean (`31` projects / `160` pure-managed files).
- [x] `R3`: `Atlantis.Editor.Tests` (`1868/1868` camera/CLI/unit + `headless smoke` + live `--rendering-panel-0190-ui` 24/24 PASS) verify `--diffuse-gi` CLI validation, `RuntimeLaunch` forwarding, saved-scene `ChildStart` propagation, and `Scene Rendering` Diffuse GI selector UI (`4` modes); `check_editor_app_packages.cmake` clean and `atlantis.remote/1` untouched.
- [x] `R4`: `20/20` GI SPIR-Vs pure `OpCapability Shader` (`spirv-val --target-env vulkan1.0`); `renderer` `80/80` verifies `None`/`Continuous`/`Step` classification and `applyLightingChange()` boost partitions; Release & Debug Fatal-VVL `[diffuse_gi]` (`309,903` assertions, `6/6`) and `runtime_capi` (`9/9`) verify dynamic Spot/Point toggle & `AtmosphereOverride` converge `T90 <= 6` frames (`0` NaN, `0` VVL) and smooth `Continuous` sweep tracks with zero 1-sample flicker; static frames `0 ms / 0 B`.
- [x] `R5`: Release (`shader_system 59/59`, `renderer 80/80`, `vulkan_backend -L gpu 73/73`, `runtime_capi 9/9`, `project_model 9/9` checking `1.22.`, `image_regression -L gpu 165/165`, `csharp`, `editor_app`), Debug Fatal-VVL (`[diffuse_gi] 6/6`, `runtime_capi 9/9`), and Android `arm64-v8a` (`libatlantis_runtime_host.a` + `libatlantis_runtime_capi.so`) green.

## Rollback Plan

Revert the PR commit(s): C ABI returns to v1.21 (`ProbeHybrid` ceiling), `Atlantis.Editor` returns to `--render-path`-only launch, and `ProbeSurfel` retains Wave 10B static `lightingVersion = 1` behavior with zero asset/protocol migration needed.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
