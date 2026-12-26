# Plan 0317 — Specular GI Productization: C ABI v1.24, C# SDK & Editor Selector (Wave 11B)

- **Spec:** [Spec 0317](../specs/0317-specular-gi-capi-sdk-and-editor.md)
- **ADR:** [ADR 0351](../adr/0351-capi-v1-24-specular-gi-options-and-editor-selector.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-26
- **Joint Human Review:** Approved (user, 2026-12-26; Q1/Q2 confirmed as recommended; renumbered `0316/0350 -> 0317/0351` on rebase onto `872fbec9` / PR #732)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 11B: expose `SpecularGiMode::Hybrid` across C ABI v1.24 (reusing `AtlantisRenderOptions` bytes `12..15`), managed `Atlantis.Engine`, and `Atlantis.Editor` (`--specular-gi off|hybrid` CLI/launch propagation + `Scene Rendering` selector via camera-preserving owned-Runtime restart) with zero new shaders, GPU buffers, protocol verbs, or NuGet packages.

## Milestones / Task Breakdown

1. **M1 — C ABI v1.24 & Managed `Atlantis.Engine` Surface (R1, R2):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `24u`, add `AtlantisSpecularGiMode`, and rename `AtlantisRenderOptions::reserved` → `specular_gi_mode` (`offset 12`, `sizeof == 16`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
   - Validate `specular_gi_mode` (`<= 1u`, `Hybrid` requires `ATLANTIS_RENDER_PATH_DEFERRED`, compatible with `Legacy` and all `Probe*`) and plumb into `boot.specularGiMode` in `src/runtime/capi/src/runtime_capi.cpp`.
   - Add `SpecularGiMode` (`RenderDiagnostics.cs`), `GameHostOptions.SpecularGiMode` (`GameTypes.cs`), fail-fast validation (`GameHost.cs`), `NativeRenderOptions.SpecularGiMode` (`NativeTypes.cs`), and ABI `>= 1.24` guard (`NativeRuntimeBridge.cs`).
2. **M2 — `Atlantis.Editor` CLI Propagation & Interactive Specular GI Switcher (R3):**
   - Add `--specular-gi off|hybrid` CLI parsing & `deferred`/owned-Runtime validation in `src/editor_app/Atlantis.Editor/Program.cs`.
   - Propagate `SpecularGiMode` across `MainWindow.cs`, `RuntimeProcess.cs` (`RuntimeLaunch` + `BuildArguments()`), `MainWindow.Viewport.cs`, `MainWindow.SavedScenes.cs`, `MainWindow.SceneSwitch.cs`, `SavedSceneWorkspace.cs`, and `SavedSceneWorkspaceReuse.cs`.
   - Add `FormatSpecularGiLabel`, `RestartRuntimeWithSpecularGiAsync`, and `SwitchSpecularGiModeAsync` in `MainWindow.RenderDoc.cs` (auto-enabling `deferred` on `hybrid`, preserving `DiffuseGiMode`, `_camera`, `_renderDocEnabled`), add the **Specular GI** selector row to `BuildSceneRenderingCard()` (`MainWindow.PostProcessing.cs`), and update the stale `Scene Render Path` tooltip.
3. **M3 — Automated C11, Fatal-VVL GPU, Managed SDK, Project Model & Editor Tests (R4):**
   - Update `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp` (invalid-combo tests + live Vulkan Fatal-VVL `Deferred + Legacy + Hybrid` and `Deferred + ProbeSurfel + Hybrid` PNG capture), and `tests/tools/project_model/project_model_tests.cpp` (`1.24.`).
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`render-options`) and `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}`; verify `tests/csharp/check_csharp_rules.cmake` and `check_editor_app_packages.cmake`.
4. **M4 — Full Gates & Cross-Platform Verification (R4):**
   - Run Windows Release (`runtime_capi`, `project_model`, `image_regression -L gpu` `165/165`, `csharp`, `editor_app` including live `--rendering-panel-0190-ui`), Windows Debug Fatal-VVL (`runtime_capi`), and Android `arm64-v8a` (`atlantis_runtime_host` + `atlantis_runtime_capi`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` | C ABI v1.24 `AtlantisSpecularGiMode`, `specular_gi_mode` field, `boot.specularGiMode` plumbing & validation | R1 |
| `src/csharp/Atlantis.Engine/{RenderDiagnostics.cs,GameTypes.cs,GameHost.cs,Native/NativeTypes.cs,Native/NativeRuntimeBridge.cs}` | `SpecularGiMode`, `GameHostOptions.SpecularGiMode`, validation, ABI `>= 1.24` guard | R2 |
| `src/editor_app/Atlantis.Editor/{Program.cs,RuntimeProcess.cs,MainWindow.cs,MainWindow.Viewport.cs,MainWindow.PostProcessing.cs,MainWindow.RenderDoc.cs,MainWindow.SavedScenes.cs,MainWindow.SceneSwitch.cs,SavedSceneWorkspace.cs,SavedSceneWorkspaceReuse.cs}` | `--specular-gi` CLI/launch propagation & `Scene Rendering` Specular GI selector with safe owned-Runtime restart | R3 |
| `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}` | C11, Fatal-VVL GPU, project-model, C# SDK, and Editor tests | R4 |

## Sequencing & Dependencies

`M1 (C ABI v1.24 + C# SDK)` → `M2 (Editor CLI & UI Selector)` → `M3 (Tests)` → `M4 (Full Gates)`. Builds on `origin/main` (`bae950f1`, including Wave 10C PR #718, Wave 11A PR #722, and mirror BOM-DDA fix PR #731).

## Verification Checklist

- [x] `R1`: C11 header test enforces `1.24.0`, `sizeof(AtlantisRenderOptions) == 16`, `offsetof(..., specular_gi_mode) == 12`, `ATLANTIS_SPECULAR_GI_OFF == 0`, `ATLANTIS_SPECULAR_GI_HYBRID == 1`; invalid combinations (`Default`/`Forward` + `Hybrid`, `> 1`) return `ATLANTIS_RESULT_INVALID_ARGUMENT`; live Release (`11/11`) & Debug Fatal-VVL (`11/11`, `0` VVL errors) GPU tests verify `Deferred + Legacy + Hybrid` and `Deferred + ProbeSurfel + Hybrid`.
- [x] `R2`: `Atlantis.Engine.Tests` (`render-options`) verifies `SpecularGiMode` defaults/ordinals, out-of-range & non-Deferred early rejection (`ExitInitOrConfigError`), ABI `>= 1.24` guard, and `csharp: rules` / `codec` / `session` / `live.connection` (`5/5`) clean.
- [x] `R3`: `Atlantis.Editor.Tests` (`1,957/1,957` unit + headless `--smoke` + live `--rendering-panel-0190-ui` `24/24`) verifies `--specular-gi` CLI parsing/validation, `RuntimeLaunch` forwarding, saved-scene `ChildStart` propagation, and `Scene Rendering` Specular GI selector UI; `check_editor_app_packages.cmake` clean and `atlantis.remote/1` untouched.
- [x] `R4`: Windows Release (`runtime_capi 11/11`, `project_model 11/11` checking `1.24.`, `image_regression -L gpu 165/165`, `csharp`, `editor_app`), Debug Fatal-VVL (`runtime_capi 11/11`), and Android `arm64-v8a` (`libatlantis_runtime_host.a` + `libatlantis_runtime_capi.so`) green.

## Rollback Plan

Revert the PR commit(s): C ABI returns to v1.23 (`reserved = 0`), `Atlantis.Engine` and `Atlantis.Editor` revert to Diffuse-GI-only launch options with zero asset, shader, or protocol migration needed.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
