# Spec 0313 — Surfel GI Productization: C ABI v1.22, C# SDK, Editor Selector & Dynamic Light GI Linkage (Wave 10C)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Approval:** Approved (user, 2026-12-25; Q1/Q2 confirmed as recommended; merged via PR #718; renumbered `0304/0339 -> 0313/0347` post-merge to resolve concurrent PR #716/#717 numbering overlap; historical PR #718 code/test comments retain original `0304/0339` tags)
- **Related Plan(s):** [Plan 0313](../plans/0313-surfel-gi-capi-editor-and-dynamic-light-linkage.md)
- **Related ADR(s):** [ADR 0347](../adr/0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md) (extends [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md), [ADR 0334](../adr/0334-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md), [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 10C productizes persistent world-space Surfel GI (`DiffuseGiMode::ProbeSurfel`, Specs 0290/0301) end-to-end across managed games, the Editor, and dynamic runtime lighting:
1. **Additive C ABI v1.22 & `Atlantis.Engine`:** Appends `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3` to `AtlantisDiffuseGiMode` and `DiffuseGiMode.ProbeSurfel = 3u` to `Atlantis.Engine`, keeping `AtlantisRuntimeConfig` and `AtlantisRenderOptions` (`16 B`) 100% binary-frozen and preserving v1.11–v1.21 DLL compatibility for non-Surfel callers.
2. **`Atlantis.Editor` Launch & Interactive GI Switcher:** Adds `--diffuse-gi legacy|probe-world|probe-hybrid|probe-surfel` CLI/launch propagation (matching `--render-path` with zero `atlantis.remote/1` wire changes) plus a **Diffuse GI** selector in the `Scene Rendering` card that safely restarts an Editor-owned Runtime via the existing `AskToLeave` unsaved-edit guard and camera-preserving staged `ViewportWindow` flow.
3. **Live Dynamic-Light & Atmosphere GI Reactivity:** Wires CPU lighting-change detection (`None` / `Continuous` / `Step`) over `FrameLightingData`, `LocalLightSpotData` (PR #711 dynamic Spot/Point lights), `AtmosphereOverride`, and sky/environment changes into `ProbeWorldGiResources::lightingVersion` and a `dynamicLightingActive` shader flag. Discrete lighting jumps (`Step`) bump `lightingVersion` with bounded relight boost (`T90 <= 6` frames, `0` stale spatial-filter bleed), while smooth per-frame light motion (`Continuous`) accelerates EMA/rotation without resetting history or causing 1-sample flicker.

Adds **`0` new SPIR-Vs**, **`0 B` VRAM**, **`0` RHI/Vulkan/RenderGraph/protocol changes**, **`0` NuGet packages**, and **`0 ms` steady-state overhead** on static frames.

## Motivation / Problem Statement

Wave 10B (`Spec 0301`, PR #712) brought `ProbeSurfel` to production quality and speed (`1.138 ms` Resolve, `0.516 ms` 7-pass Surfel compute, `18.02 MiB` VRAM, smooth low-light interiors), and PR #711 (`Spec 0299`) landed dynamic Spot/Point lights (`DynamicLightHost`) and `AtmosphereOverride` (C ABI v1.20). Three productization gaps remain:
1. Pure-C11 and managed C# (`Atlantis.Engine`) games cannot select `ProbeSurfel` (`AtlantisDiffuseGiMode` stops at `ProbeHybrid = 2`).
2. `Atlantis.Editor` only forwards `--render-path` and exposes no `--diffuse-gi` CLI flag or viewport GI mode selector.
3. Although `light_surfaces.comp.slang` already evaluates `camera.spotCones[i]`, dynamic lights, and overridden sun lighting, `ProbeWorldGiResources::lightingVersion` remains fixed at `1`. Toggling/moving dynamic Spot/Point lights, changing `AtmosphereOverride`, or editing scene lights therefore lags behind stale temporal history (`8`-frame surfel rotation + `0.08` EMA → `15–30+` frames) instead of reacting promptly.

## Goals

- Enable C11 and managed `Atlantis.Engine` games to launch `RenderPath.Deferred + DiffuseGiMode.ProbeSurfel` via additive C ABI v1.22 without breaking v1.0–v1.21 binaries.
- Allow `Atlantis.Editor` users to launch with `--diffuse-gi` and switch GI modes interactively from the `Scene Rendering` panel while preserving camera pose, RenderDoc state, and unsaved-edit safety.
- Make `ProbeWorld`, `ProbeHybrid`, and `ProbeSurfel` respond cleanly to PR #711 dynamic Point/Spot lights, `AtmosphereOverride`, and authored scene light changes (`Step` convergence `T90 <= 6` frames; smooth `Continuous` tracking with zero 1-sample flicker; `0 ms` overhead when lighting is static).

## Non-Goals

- Live in-process Forward ↔ Deferred or Diffuse GI mode switching without Runtime recreation (`atlantis.remote/1` protocol and `BootstrapConfig` startup-only ownership remain unchanged).
- Adding new compute/graphics shaders, new GPU buffers, RHI/Vulkan/RenderGraph changes, Android Deferred/compute execution, or new NuGet dependencies.
- Specular GI, per-entity rigid-body surfel attachment, or changing the `165/165` image-regression goldens.

## Requirements

### Functional

- **R1 (Additive C ABI v1.22 `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL`).**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `21u` to `22u` (`1.22.0`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
  - Keep `AtlantisRuntimeConfig`, `AtlantisRenderOptions` (`sizeof == 16`), `atlantis_rt_create()`, and `atlantis_rt_create_ex()` binary-frozen; append `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3` to `AtlantisDiffuseGiMode`.
  - Map `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL` to `DiffuseGiMode::ProbeSurfel` in `src/runtime/capi/src/runtime_capi.cpp`; enforce fail-fast `ATLANTIS_RESULT_INVALID_ARGUMENT` if paired with `ATLANTIS_RENDER_PATH_DEFAULT`/`FORWARD` or if `diffuse_gi_mode > 3u`. Preserve Android C ABI header/symbol parity.

- **R2 (Managed `Atlantis.Engine` C# SDK Parity & Version Guard).**
  - Append `ProbeSurfel = 3u` to `DiffuseGiMode` in `src/csharp/Atlantis.Engine/RenderDiagnostics.cs`.
  - Update `GameHost.Run()` validation in `src/csharp/Atlantis.Engine/GameHost.cs` to accept `<= DiffuseGiMode.ProbeSurfel` and reject `ProbeSurfel` when `RenderPath != RenderPath.Deferred` (`ExitInitOrConfigError`).
  - Update `NativeRuntimeBridge.Create()` (`src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`): require native ABI `>= 1.22` when `DiffuseGiMode == DiffuseGiMode.ProbeSurfel`, while keeping `>= 1.18` for `RenderPath` / `ProbeWorld` / `ProbeHybrid` and `atlantis_rt_create` for defaults.

- **R3 (`Atlantis.Editor` CLI Propagation & Interactive Diffuse GI Selector).**
  - Add `--diffuse-gi legacy|probe-world|probe-hybrid|probe-surfel` to `src/editor_app/Atlantis.Editor/Program.cs`: requires an Editor-owned Runtime; rejects `probe-*` combined with `--render-path forward` or omitted `--render-path` (fail-fast symmetry with `GameHost`/C ABI).
  - Propagate `DiffuseGiMode` through `EditorOptions`, `RuntimeLaunch`, `RuntimeProcess.BuildArguments()` (`--diffuse-gi <mode>`), `MainWindow.Viewport.cs`, `MainWindow.SavedScenes.cs`, `MainWindow.SceneSwitch.cs`, `SavedSceneWorkspace.cs`, and `SavedSceneWorkspaceReuse.cs`.
  - Extend `BuildSceneRenderingCard()` (`MainWindow.PostProcessing.cs`) to display the active render path from `_runtime?.Launch.RenderPath ?? _options.RenderPath` and add a **Diffuse GI** mode selector (`Legacy (SSGI)`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`) enabled for Editor-owned Runtimes (disabled when attached to an external Runtime, or during Playtest/Leave/Recovery/Restart).
  - Changing the **Diffuse GI** selector runs the existing `AskToLeave(...)` unsaved-edit guard and camera-preserving staged `ViewportWindow` Runtime restart (generalizing `MainWindow.RenderDoc.cs`'s restart helper), automatically setting `RenderPath = "deferred"` when any `Probe*` mode is selected and preserving `_camera`, `_renderDocEnabled`, and scene/catalog launch parameters.

- **R4 (Dynamic Lighting & Atmosphere GI Reactivity Across `WorldProbe` / `ProbeHybrid` / `ProbeSurfel`).**
  - Add `enum class DiffuseGiLightingChange : std::uint8_t { None = 0, Continuous = 1, Step = 2 }` to `LiveViewPrepareInput` (`src/renderer/include/atlantis/renderer/scene_render_pipeline.h`).
  - Add a lightweight CPU lighting tracker (`DiffuseGiLightingTracker`, `0` GPU readback, `<= 64` lights) in `RuntimeApplication` (covering both `runFrame()` and `frame_capture.cpp`) comparing finalized `FrameLightingData`, active `LocalLightSpotData`, `hasSky`, and environment generation against the prior frame:
    - `None`: identical state (zero GPU change).
    - `Step`: light count changed, sky/environment changed, local-shadow slot changed, sun direction rotated `> 5°`, any light intensity×luminance changed `> 25%` (or toggled on/off), spot cone changed `> 5°`, or light position jumped `> 0.5 m`.
    - `Continuous`: lighting changed below all `Step` thresholds (smooth per-frame motion).
  - Add `ProbeWorldGiResources::applyLightingChange(DiffuseGiLightingChange)` called in `SceneRenderPipeline::prepareLiveView()` before writing probe/surfel params:
    - On `Step`: increment `lightingVersion` (never `0`), set `surfelRelightBoostFrames = 4` (temporarily using `kSurfelWarmupUpdates` budget so visible surfels drain through `surfel_maintain` → `surfel_light` → `surfel_spatial_filter` with matching-version isolation and converge in `<= 6` frames), and set `worldProbeFastFrames = 2` (temporarily forcing `staggeredStride = 1` on Near/Far `WorldProbe` so all slots reset stale `lightingVersion` history cleanly in 1–2 frames).
    - On `Continuous`: keep `lightingVersion` unchanged (no temporal history reset / no 1-sample flicker); set bit `3` (`8u`, `dynamicLightingActive`) in `SurfelParams.frameAndFlags.w`, tighten `surfel_maintain.comp.slang` rotation cadence (`ageSinceLit >= 3u`, `((id + frameIdx) & 3u) == 0u`), raise `surfel_light.comp.slang` EMA floor (`minAlpha = 0.25`) while relaxing the 3σ clamp during active light motion, and use responsive EMA (`0.55`) in `WorldProbe` / `ScreenProbe`.

- **R5 (Verification & Regression Gates).**
  - C11 header test (`tests/runtime/capi/capi_header_c11_test.c`): `minor >= 22u`, `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL == 3u`.
  - C API validation & live Vulkan Fatal-VVL GPU test (`tests/runtime/capi/runtime_capi_tests.cpp`): invalid-combination checks plus live `ATLANTIS_RENDER_PATH_DEFERRED + ATLANTIS_DIFFUSE_GI_PROBE_SURFEL` startup, dynamic Spot/Point light & `AtmosphereOverride` indirect bounce response (`T90 <= 6` frames), PNG capture, and `0` VVL errors.
  - Renderer & Fatal-VVL Surfel GPU tests (`tests/renderer/`, `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`): `DiffuseGiLightingTracker` classification unit tests, `applyLightingChange` unit tests, and GPU verification of `Step` Spot-light toggle (`T90 <= 6` frames, `0` NaN, `0` VVL) and smooth `Continuous` Spot-light sweep (no 1-sample spike regression).
  - Managed SDK, Project Model & Editor tests: `tests/csharp/Atlantis.Engine.Tests` (`render-options`), `tests/csharp/check_csharp_rules.cmake`, `tests/tools/project_model/project_model_tests.cpp` (`1.22.`), and `src/editor_app/tests/Atlantis.Editor.Tests` (`--diffuse-gi` parsing, `RuntimeLaunch` forwarding, `Scene Rendering` GI selector UI).
  - Full gates: `20/20` GI SPIR-Vs pure `OpCapability Shader` (`vulkan1.0`), Release/Debug suites, `image_regression -L gpu` (`165/165`), and Android `arm64-v8a` build (`atlantis_runtime_host` + `atlantis_runtime_capi`).

### Non-functional

- **Zero Steady-State Cost:** Static frames take the `DiffuseGiLightingChange::None` path (`+0 ms` GPU, `+0 B` VRAM, `0 B/frame` managed allocation).
- **Zero Regression:** v1.0–v1.21 C ABI callers, `Legacy`/`ProbeWorld`/`ProbeHybrid`, `atlantis.remote/1` wire conformance, `165/165` image goldens, and Android builds stay clean.

## Architectural Impact

Extends [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md) (additive C ABI v1.22 enumerator on frozen `AtlantisRenderOptions`), reuses `Atlantis.Editor`'s owned-Runtime restart architecture without modifying `atlantis.remote/1`, and connects [ADR 0334](../adr/0334-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md) dynamic lights to [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md)/[ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md) GI invalidation via CPU `DiffuseGiLightingChange` classification; recorded in [ADR 0347](../adr/0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md). Introduces no new module dependencies, shaders, GPU buffers, or NuGet packages.

## Risks & Open Questions

- **Q1 (Two-Tier Dynamic Lighting Reactivity — `Step` vs. `Continuous`):** Classify lighting changes on CPU into `Step` (bump `lightingVersion` + temporary `4`-frame relight boost) vs. `Continuous` (keep `lightingVersion`, set `dynamicLightingActive` flag for faster EMA/rotation without 1-sample flicker) rather than bumping `lightingVersion` on every light move? **(Recommended: yes)**
- **Q2 (Editor GI Switch via Owned-Runtime Restart vs. `atlantis.remote/1` Verb):** Switch Diffuse GI in `Atlantis.Editor` by reusing `AskToLeave` + staged `ViewportWindow` owned-Runtime restart (matching RenderDoc, zero protocol/Renderer mid-session rebuild risk), and require `--render-path deferred` explicitly when passing `--diffuse-gi probe-*` on CLI (while the UI auto-selects `deferred` on restart)? **(Recommended: yes)**

## Out of Scope / Future Work

- Live mid-session Forward ↔ Deferred / GI switching over `atlantis.remote/1`.
- Specular GI (probe/SSR glossy reflections) or per-entity rigid-body surfel tracking.
