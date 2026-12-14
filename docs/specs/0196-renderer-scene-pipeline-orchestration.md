# Spec 0196 — Renderer Scene Pipeline & View Orchestration

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-14)
- **Created:** 2026-12-14
- **Related Plan(s):** [Plan 0196](../plans/0196-renderer-scene-pipeline-orchestration.md)
- **Approval:** Approved via joint design review ([PR #560](https://github.com/slmao/Atlantis/pull/560), merged as `09bec54f`)
- **Related ADR(s):** [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Reclaim rendering pipeline orchestration from `Atlantis Runtime` into `Atlantis Renderer` without widening `Atlantis Renderer`'s dependency closure (`Atlantis::Core`, `Atlantis::RHI`, `Atlantis::RenderGraph` only):

1. **Seal the public `Renderer` contract:** Promote Deferred record/resolve inputs out of private `src/renderer/src/deferred_opaque_probe.h` into public `<atlantis/renderer/deferred_frame.h>` unconditionally on all platforms, eliminate `src/runtime/CMakeLists.txt`'s `../renderer/src` include reach-in, and add a typed `FrameRenderParams` overload to `Renderer::drawFrame()` replacing its 31-positional-argument, `#ifdef`-skewed signature (retaining a thin positional forwarding overload so existing tests/fixtures/examples compile unmodified).
2. **Introduce explicitly-owned `SceneRenderPipeline` and `SceneRenderView` in `Atlantis Renderer`:** Keep `Renderer` as the stateless RenderGraph pass-recording core ([ADR-0022](../adr/0022-minimal-renderer-public-api-and-resource-ownership.md)), and move device-level shared rendering pipelines, material variant pipeline construction, pure rendering math (`temporal_reprojection.h`, `planar_reflection.h`), and per-view stateful GPU attachment/effect/Deferred budget orchestration (Deferred G-buffer & live opaque pipeline swap/rollback, SSAO, TAA, Forward/Deferred SSGI, DoF, Planar Reflection, Local Point Shadow, Bloom, Output Transform / Shadow Grade / Look LUT) out of `RuntimeApplication` into `Atlantis Renderer`.
3. **Unify live and offscreen capture orchestration and enforce module boundaries automatically:** Drive both `RuntimeApplication::runFrame()` (persistent `liveView_`) and `frame_capture.cpp`'s `captureImage()` / `captureNormalFrames()` (isolated `SceneRenderView` instances) through the same `SceneRenderPipeline` API, and add an include-scanning boundary CTest (`tests/renderer/module_boundary_tests.cpp`) guaranteeing `src/renderer/` never depends on `Platform`/`VulkanBackend`/`World`/`AssetSystem`/`ShaderSystem`/`Connection`/`Runtime` and `src/runtime/` never includes `src/renderer/src/`.

## Motivation / Problem Statement

Measured on `origin/main` (`4f44becf`), rendering pipeline logic has steadily accumulated inside `src/runtime/` while `src/renderer/` stayed thin:

1. **Active encapsulation leak across modules.** `src/runtime/CMakeLists.txt` explicitly adds `PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../renderer/src"` to `atlantis_runtime_host` (and `tests/runtime/runtime_smoke_gpu_tests.cpp` includes `../../src/renderer/src/deferred_opaque_probe.h`) because `OpaqueProbeInput`, `OpaqueProbeConstants`, and `DeferredDiffuseGiInput` live in a private Renderer source header.
2. **Platform-skewed 31-parameter `Renderer::drawFrame()` signature.** `Renderer::drawFrame()` currently takes 31 positional parameters, with parameter #30 conditionally compiled under `#if defined(ATLANTIS_OPAQUE_PROBE) || defined(ATLANTIS_DEFERRED_FRAME)` (`ATLANTIS_DEFERRED_FRAME` defined only on `WIN32`), creating platform-dependent arity between Windows and Android.
3. **Runtime host bloat and duplicated rendering pipelines.** `src/runtime/include/atlantis/runtime/runtime_application.h` (1,185 lines), `src/runtime/src/runtime_application.cpp` (4,915 lines), `src/runtime/src/deferred_frame.cpp` (393 lines), `src/runtime/src/planar_reflection.cpp` (182 lines), `src/runtime/src/temporal_reprojection.h` (62 lines), `src/runtime/src/deferred_probe_math.h` (17 lines), and `src/runtime/src/frame_capture.cpp` (1,925 lines) hold over **1,800+ lines** of pure GPU rendering orchestration (Deferred admission/budgets, SSAO, TAA, SSGI, DoF, Planar Reflection, Local Point Shadow, material variant pipeline construction, and output grading) directly on `RuntimeApplication` — and `frame_capture.cpp` duplicates that effect/Deferred orchestration across `captureImage()` and `captureNormalFrames()`. Meanwhile `src/renderer/` totals ~2,500 lines (`renderer.cpp` = 1,281 lines).
4. **Scaling friction for future views and platforms.** Adding multi-viewport rendering, Android feature parity, shader-variant consolidation, or culling/batching currently requires editing sprawling `RuntimeApplication` internals and keeping live/capture copies synchronized by hand.

## Goals

- Seal the `Atlantis Renderer` ↔ `Atlantis Runtime` module boundary so `src/runtime/` and `tests/runtime/` never include any private header under `src/renderer/src/`, verified by an automated boundary CTest.
- Make `Renderer::drawFrame()` platform-uniform across Windows and Android via a public `DeferredFrameInput` contract and a typed `FrameRenderParams` entry point.
- Move pure rendering math, shared rendering pipeline resources, material variant pipeline synthesis, and per-view stateful attachment/effect/Deferred budget orchestration from `RuntimeApplication` and `frame_capture.cpp` into focused, modular `SceneRenderPipeline` and `SceneRenderView` types in `Atlantis Renderer`.
- Preserve `Atlantis Renderer`'s strict dependency boundary (`Core`, `RHI`, `RenderGraph` only — zero `Platform`, `VulkanBackend`, `World`, `AssetSystem`, `ShaderSystem`, `Connection`, or `Runtime` dependencies) and `Renderer`'s "records only, never submits or presents" contract.
- Achieve **zero visual, behavioral, golden-image, shader, wire-protocol, or performance regression** across all Forward, Deferred, effect, capture, Editor, and Android paths.

## Non-Goals

- Changing any shader source (`.slang`), SPIR-V binary, material lighting/BRDF math, Deferred record format, or golden image.
- Changing RHI, Vulkan Backend, or RenderGraph interfaces or adding a second graphics backend.
- Moving Asset-to-GPU translation (`scene_load.cpp`, `material_realization.cpp`, `environment_realization.cpp`), `World` extraction (`scene_extraction.cpp`), `BootstrapConfig` / `ShaderSystem` reflection loading, or PNG encoding (`Stb::Stb`) into `Atlantis Renderer` — those cross `AssetSystem`/`World`/`ShaderSystem` boundaries and belong to `Atlantis Runtime` ([ADR-0043](../adr/0043-asset-system-module-boundary.md), [ADR-0051](../adr/0051-world-to-renderer-extraction-and-asset-resolution-boundary.md)).
- Changing Deferred admission criteria, VRAM ceilings (`72 / 144 / 152 MiB`), or disposition log formats ([ADR 0223](../adr/0223-windows-deferred-view-admission.md)–[ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md)).
- Introducing multi-viewport rendering, frustum culling/draw batching, shader-permutation consolidation, or GPU-driven rendering (separate future Specs).
- Modifying `Atlantis Remote`, `Atlantis CLI`, `Atlantis C# SDK`, `Atlantis MCP`, or `Atlantis.Editor`.

## Requirements

### Functional

- **R1 — Public Deferred Contract & `FrameRenderParams` on `Renderer`.**
  - Promote `RenderPath`, `DeferredFrameConstants` (80-byte ABI identical to `OpaqueProbeConstants`), `DeferredDiffuseGiInput`, and `DeferredFrameInput` into public `<atlantis/renderer/deferred_frame.h>`, compiled unconditionally on all platforms (Windows and Android).
  - Make `Material::replacePipeline()` and `Material::deferredPipeline()` unconditional on all platforms (removing `#ifdef ATLANTIS_DEFERRED_FRAME` from `material.h`).
  - Add `FrameRenderParams` and `FrameEndStates Renderer::drawFrame(rhi::CommandList&, const FrameRenderParams&)` as the canonical recording entry point, including `bool opaqueOnly = false` so `src/renderer/src/renderer.cpp` compiles without `#ifdef ATLANTIS_OPAQUE_PROBE` or `#ifdef ATLANTIS_DEFERRED_FRAME` signature skew.
  - Retain a thin positional `Renderer::drawFrame(...)` forwarding overload (taking `const DeferredFrameInput* deferred = nullptr` unconditionally before `bool blackSkyBackground = false`) so existing test/fixture/example call sites continue compiling without mechanical churn, while migrating all `src/runtime/` call sites (`SceneRenderPipeline`, `mesh_preview.cpp`, `deferred_opaque_probe.cpp`) to `FrameRenderParams`.
  - Remove `target_include_directories(... PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../renderer/src")` from `src/runtime/CMakeLists.txt` (both `atlantis_runtime_host` and `atlantis_runtime_host_opaque_probe`) and remove `../../src/renderer/src/deferred_opaque_probe.h` from `tests/runtime/runtime_smoke_gpu_tests.cpp`.

- **R2 — Pure Rendering Math Sunk to `Atlantis Renderer`.**
  - Move temporal reprojection utilities (`kTemporalJitterAmplitude`, `temporalFrustumClip`, `offsetRelativeProjection`, `temporalHalton`, `previousClipFromView`, `temporalCut`) from `src/runtime/src/temporal_reprojection.h` into public `<atlantis/renderer/temporal_reprojection.h>` under `atlantis::renderer`.
  - Move `inverseRelativeProjection` (replacing `src/runtime/src/deferred_probe_math.h`) and pure planar geometry/view/frustum math (`PlanarSurface`, `PlanarView`, `findPlanarSurface`, `makePlanarView`, `cameraViewProjection`, `overlapsPlanarFrustum` taking plain vertex/index spans and `std::array<float, 16>` / `std::array<float, 3>` math types) from `src/runtime/src/planar_reflection.cpp` into public `<atlantis/renderer/planar_reflection.h>` and `src/renderer/src/planar_reflection.cpp`.
  - Keep `PlanarReceiver` (which binds `world::ecs::EntityId` and `asset_system::AssetId`) and `PickMeshGeometry` adaptation in `src/runtime/include/atlantis/runtime/planar_reflection.h`, delegating all math to `atlantis::renderer`.

- **R3 — `SceneRenderPipeline` and `SceneRenderView` in `Atlantis Renderer`.**
  - Introduce concrete, move-only, frame-thread-only `atlantis::renderer::SceneRenderPipeline` and `atlantis::renderer::SceneRenderView` in `<atlantis/renderer/scene_render_pipeline.h>`, split across focused implementation translation units in `src/renderer/src/` (`scene_render_pipeline.cpp`, `deferred_frame.cpp`, `view_effects.cpp`, `planar_reflection.cpp`).
  - `SceneRenderPipeline` borrows `rhi::Device&`, owns device-level shared rendering resources (fullscreen triangle VBO/IBO, output/point/linear samplers, format-keyed output-transform / shadow-grade / look-LUT pipelines, Bloom 12-pass pipelines, directional shadow map/sampler/pipeline/uniform buffer, lazy AO/TAA/SSGI/DoF/LocalShadow fullscreen & caster pipelines, and the `RenderPipelineShaderSet` bytecode/layout table supplied by the caller at initialization), and owns material variant pipeline construction (`buildMaterialVariantPipeline()`).
  - `SceneRenderView` is caller-owned and owns all per-view mutable GPU attachments, histories, effect caches, and Deferred state: primary `depthTexture` and `hdrColorTarget`, `BloomTargets`, `DeferredViewState` (3-record G-buffer, blend target, resolve/copy pipelines, Deferred AO/GI resources, live opaque material swap list & rollback, `DeferredKey`, VRAM budget counters), `AmbientOcclusionState`, `TemporalState` (ping-pong history, cut tracking, Halton sample counter), `DiffuseGiState`, `DepthOfFieldState`, `PlanarReflectionState`, `LocalShadowState`, and disposition tracking.
  - `SceneRenderPipeline` exposes explicit lifecycle methods:
    - `prepareView(SceneRenderView&, const SceneViewPrepareInput&)` (handles resize, format pipeline rebuild candidate, Deferred vs Forward admission & budget accounting, live opaque pipeline exchange/rollback, and all effect preparations; returns `PreparedSceneView` with `effectiveProjection`, `jitterOffset`, `localShadowActive`, optional `PlanarView` + borrowed mirror/receiver uniform buffers, effective render path, disposition telemetry, and isolated-binding pipeline inventory).
    - `recordFrame(SceneRenderView&, const PreparedSceneView&, rhi::CommandList&, rhi::RenderTarget&, const ViewFrameBindings&)` (records through `Renderer::drawFrame(cmd, FrameRenderParams)` and returns `FrameEndStates`).
    - `commitFrame(SceneRenderView&, const PreparedSceneView&, bool submitSucceeded)` (commits pending format-rebuilt output pipeline and advances or invalidates TAA history after the caller's `Device::submit()`).
    - `retireView(SceneRenderView&)` / `restoreForwardMaterials(SceneRenderView&)` (explicit deterministic teardown / scene-reload settlement after caller's `waitIdle()`).
  - `SceneRenderPipeline` and `SceneRenderView` **never** call `Device::submit()`, `Device::waitIdle()`, or `Presentation::present()`, never own a swapchain/offscreen color `RenderTarget`, and never construct or inspect `Platform`, `World`, `AssetSystem`, `ShaderSystem`, or `Connection` types.

- **R4 — Thin `RuntimeApplication` and Unified Live / Capture Execution.**
  - `RuntimeApplication` constructs one `SceneRenderPipeline` (populating `RenderPipelineShaderSet` from `BootstrapConfig` / `ShaderSystem` reflection in `initializeSteps()`) and holds one persistent `SceneRenderView liveView_` declared after `device_`, `presentation_`, and `materialResourceMap_` (and explicitly retired after `waitIdle()` in `shutdown()`).
  - `RuntimeApplication::runFrame()` retains Platform event handling, lifecycle transitions, command/reload application, World-to-Renderer extraction, UBO writing (including applying `PreparedSceneView::effectiveProjection` and writing Runtime's planar camera UBO layout via the prepared planar buffers), lazy material/environment/LUT upload, optional `ViewportOverlay` / `UiOverlay` recording, and `acquire` / `submit` / `present` — delegating all view resize, Deferred admission, effect preparation, and scene recording to `SceneRenderPipeline`.
  - `src/runtime/src/frame_capture.cpp` (`captureImage()` and `captureNormalFrames()`) reuses `SceneRenderPipeline` with isolated `SceneRenderView` / scratch instances (preserving exact isolated descriptor-binding preflight, capture-vs-live VRAM budget isolation, and ADR 0223 D4 live-state preservation).
  - Delete `src/runtime/src/deferred_frame.cpp`, `src/runtime/src/temporal_reprojection.h`, and `src/runtime/src/deferred_probe_math.h` once their responsibilities have moved to `src/renderer/`.
  - Keep `atlantis_deferred_opaque_probe` ([ADR 0222](../adr/0222-windows-opaque-deferred-probe.md)) building cleanly via public `<atlantis/renderer/deferred_frame.h>` without `../renderer/src`.

- **R5 — Strict Automated Module Boundary Enforcement & Behavioral Parity.**
  - Add `tests/renderer/module_boundary_tests.cpp` to `atlantis_renderer_tests`, asserting:
    1. Zero headers/sources under `src/renderer/` include `atlantis/platform/`, `atlantis/vulkan_backend/`, `atlantis/world/`, `atlantis/asset_system/`, `atlantis/shader_system/`, `atlantis/connection/`, `atlantis/runtime/`, `vulkan/`, `windows.h`, or `android/`.
    2. Zero headers/sources under `src/runtime/` or `tests/runtime/` include `src/renderer/src/` or `deferred_opaque_probe.h`.
  - Preserve every existing disposition log record format (`Render path view=...`, `AO path view=...`, `TAA path view=...`, `DoF path view=...`, `SSGI path view=...`, `Planar path view=...`), VRAM budget constant (`72 / 144 / 152 MiB`), refusal precedence, and rendered pixel output identically (zero golden re-capture).

### Non-functional

- **Performance:** Zero extra per-frame heap allocations on steady-state frames (`SceneRenderView` reuses persistent scratch vectors; `FrameRenderParams` is passed by const stack reference; no virtual dispatch added to `SceneRenderPipeline` or `Renderer`). Paired Release `atlantis_runtime --gate --json` on Bistro (`RX 7900 XT`, 60 Hz) must show no CPU or GPU regression relative to the implementation base commit.
- **Memory:** Identical peak and settled VRAM footprint for Forward and Deferred views; zero additional images, buffers, or persistent descriptor sets; deterministic reverse destruction order (`liveView_` → `renderPipeline_` → `materialResourceMap_` → `meshResourceMap_` → `presentation_` → `device_` → `platformSession_`).
- **Portability (Vulkan-only Phase 1):** `atlantis_renderer` and `atlantis_runtime_host` compile cleanly on both Windows and Android with identical public signatures on `Renderer`, `Material`, `SceneRenderPipeline`, and `SceneRenderView`. Android declines Deferred cleanly at admission (`reason = "platform"` / empty `deferredShaderDirectory`) and remains on Forward.
- **Validation:** Fatal Vulkan Validation Layers (VVL) clean across every GPU test and Editor integration scenario.

## Proposed Design

```mermaid
flowchart LR
  subgraph Runtime["Atlantis Runtime (Composition Root)"]
    App["RuntimeApplication\n(Platform, Lifecycle, World, Control,\nExtraction, UBO Write, Submit/Present)"]
    Assets["Asset-to-GPU Realization\n(scene_load, material_realization,\nenvironment_realization)"]
    Capture["frame_capture.cpp\n(Offscreen Target, Readback, PNG)"]
  end

  subgraph Renderer["Atlantis Renderer (Core + RHI + RenderGraph ONLY)"]
    Pipeline["SceneRenderPipeline\n(Shared Pipelines, Shader Table,\nMaterial Variant Builder, Effect Orchestration)"]
    LiveView["SceneRenderView (liveView_)\n(Depth, HDR, Bloom, Deferred, AO,\nTAA, SSGI, DoF, Planar, LocalShadow)"]
    CapView["SceneRenderView (capture)\n(Isolated Scratch & Budgets)"]
    Core["Renderer (Stateless)\ndrawFrame(cmd, FrameRenderParams)"]
    Math["Pure Math & Public Contracts\ndeferred_frame.h, temporal_reprojection.h,\nplanar_reflection.h"]
  end

  RG["Atlantis RenderGraph"]
  RHI["Atlantis RHI"]

  App --> Assets
  App -->|"prepareView / recordFrame / commitFrame"| Pipeline
  Capture -->|"prepareView (isolated) / recordFrame"| Pipeline
  Pipeline --> LiveView
  Pipeline --> CapView
  Pipeline --> Core
  Pipeline --> Math
  Core --> RG
  Core --> RHI
  Pipeline --> RHI
```

### Key Seam Contracts

1. **Shader Injection (`RenderPipelineShaderSet`):** `RuntimeApplication::initializeSteps()` continues to read `BootstrapConfig` and resolve `rhi::VertexInputLayout` through `Atlantis::ShaderSystem`, then populates a plain `renderer::RenderPipelineShaderSet` (SPIR-V word vectors + `rhi::VertexInputLayout` for base material kinds, sky, shadow cast, output transform, bloom, plus directories for lazy local-shadow / planar / AO / TAA / SSGI / DoF / Deferred shaders). `Atlantis Renderer` never includes `ShaderSystem` or `BootstrapConfig`.
2. **Camera & Planar UBO Seam:** `RuntimeApplication` extracts `World` into `ViewCameraState` / `ViewEffectsSettings` / `ViewLightingState` (plain `atlantis::renderer` structs — zero `world::Camera` or `FrameLightingData` dependency in `Renderer`), writes the unjittered camera/lighting/cluster/fog UBO, and calls `SceneRenderPipeline::prepareView()`. `PreparedSceneView` returns `effectiveProjection`, `localShadowActive`, and (when planar reflection is active) `PlanarView` plus borrowed `reflectedCamera` / `receiverCamera` `rhi::Buffer*` handles sized to `config.cameraUniformBufferBytes`; Runtime patches the jittered projection/local-shadow slot and fills the planar UBOs using its existing `scene_extraction.h` layout before calling `recordFrame()`.
3. **Destruction Order:** `RuntimeApplication` declares `renderPipeline_` and `liveView_` **after** `device_`, `presentation_`, `environmentLightingResources_`, `meshResourceMap_`, `cameraBuffer_`, `sampledTextureResourceMap_`, `samplerResourceMap_`, `defaultEmissiveTexture_`, `materialResourceMap_`, and `fallbackMaterial_`. `shutdown()` waits for GPU idle first, then explicitly calls `renderPipeline_->retireView(liveView_)` and resets `renderPipeline_` before tearing down scene resources and `device_`.

## Architectural Impact

**Yes — this Spec changes the `Atlantis Renderer` / `Atlantis Runtime` subsystem boundary, public API, and resource-ownership boundary (while keeping `Atlantis Renderer`'s CMake dependency graph strictly unchanged at `Core`, `RHI`, `RenderGraph`).**

- Recorded in **[ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md)** (`Proposed`; must reach `Accepted` before implementation approval):
  - **Extends [ADR-0022](../adr/0022-minimal-renderer-public-api-and-resource-ownership.md):** preserves stateless `Renderer` and adds caller-owned stateful `SceneRenderPipeline` + `SceneRenderView` beside it in `Atlantis Renderer` with a public `FrameRenderParams` + `DeferredFrameInput` contract.
  - **Refines [ADR-0046](../adr/0046-runtime-composition-ownership-and-frame-lifecycle.md):** moves GPU view-attachment, effect, and Deferred pipeline ownership from `RuntimeApplication` to `SceneRenderPipeline` / `SceneRenderView`, while keeping Platform, Device, Presentation, scene asset GPU resources, acquire/submit/present, and deterministic shutdown sequencing in `RuntimeApplication`.
  - **Preserves** [ADR-0001](../adr/0001-rhi-backend-independence.md)–[ADR-0003](../adr/0003-resource-rendertarget-ownership-model.md), [ADR-0043](../adr/0043-asset-system-module-boundary.md), [ADR-0051](../adr/0051-world-to-renderer-extraction-and-asset-resolution-boundary.md), [ADR-0068](../adr/0068-hdr-color-pipeline-output-transfer-architecture-and-tone-mapping-contract.md), [ADR-0092](../adr/0092-bloom-pass-insertion-blur-strategy-targets-and-parameter-source.md), and [ADR 0222](../adr/0222-windows-opaque-deferred-probe.md)–[ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md).
- Upon implementation merge, `docs/architecture/module_boundaries.md` will be updated to reflect `SceneRenderPipeline` and `SceneRenderView` under `Atlantis Renderer` and the slimmed `Atlantis Runtime` boundary.

## Alternatives Considered

1. **Make `Renderer` itself stateful and replace `ADR-0022`:** Rejected. Over 35 existing tests, headless fixtures, and demos instantiate stateless `Renderer{}` directly (including `FakeCommandList` unit tests with no `rhi::Device`). Keeping stateless `Renderer` alongside explicit `SceneRenderPipeline` + `SceneRenderView` preserves full unit-testability and zero test churn.
2. **Move `material_realization.cpp` and `environment_realization.cpp` into `Atlantis Renderer` as well:** Rejected. Those files consume `atlantis::asset_system::MaterialAssetData`, `TextureAssetData`, `EnvironmentAssetData`, and `AssetId`. Moving them into `src/renderer/` would violate [ADR-0043](../adr/0043-asset-system-module-boundary.md) and `docs/architecture/module_boundaries.md` ("Asset System is never depended on by Renderer").
3. **Only split `runtime_application.cpp` into more files inside `src/runtime/src/`:** Rejected. That leaves rendering pipeline orchestration trapped inside `RuntimeHost`, preserves the `../renderer/src` header leak, keeps `Renderer::drawFrame()` at 31 `#ifdef`-skewed parameters, and prevents non-Runtime hosts or future multi-viewport pipelines from reusing the renderer cleanly.

## Testing & Verification Plan

Mapped in [Plan 0196](../plans/0196-renderer-scene-pipeline-orchestration.md) per [docs/process/testing-strategy.md](../process/testing-strategy.md):

1. **Boundary tests (`tests/renderer/module_boundary_tests.cpp`):** Include-scan verifying zero forbidden includes in `src/renderer/` and zero `../renderer/src` or `deferred_opaque_probe.h` includes in `src/runtime/` and `tests/runtime/`.
2. **CPU unit tests (`tests/renderer/scene_render_pipeline_tests.cpp` + existing `atlantis_renderer_tests` + `atlantis_runtime_tests`):** Pure math parity (`temporal_reprojection.h`, `planar_reflection.h`), `FrameRenderParams` vs positional `drawFrame()` recording equivalence on `FakeCommandList` (including Deferred + `opaqueOnly` + `blackSkyBackground`), Deferred refusal precedence, and `SceneRenderView` ownership/move semantics.
3. **Headless & windowed GPU tests under Fatal VVL (`atlantis_runtime_gpu_tests`, `atlantis_image_regression_tests`, `ctest -L editor_app`):** All existing Forward, Deferred, AO, TAA, SSGI, DoF, Planar Reflection, Local Shadow, Bloom, Scene Reload, Capture, Dynamic Catalog, and 67+ golden image regression tests pass with **zero golden re-capture**.
4. **Opt-in probe & Android build checks:** `atlantis_deferred_opaque_probe` compiles cleanly without `../renderer/src`; Android `assembleDebug` (or NDK build of `atlantis_renderer` + `atlantis_runtime_host`) compiles cleanly without `WIN32`.
5. **Performance verification:** Paired Release `atlantis_runtime --gate --json` on Bistro (`build-prof`, RX 7900 XT, 60 Hz) comparing pre-0196 base vs post-0196 candidate to confirm zero CPU or GPU regression.

## Risks & Open Questions

- **Risk — Subtle ordering regressions in live vs capture Deferred budgets or TAA invalidation.** Mitigated by moving the exact existing budget arithmetic and refusal ordering verbatim first, preserving every disposition log string, and verifying all Deferred GPU/capture fixtures and Bistro Editor integration tests under Fatal VVL.
- **Risk — `RuntimeSmokeTestAccess` / `SceneReloadTestAccess` test friends accessing moved private `RuntimeApplication` members.** Mitigated by routing those test-only accessors through narrow read-only helpers on `RuntimeApplication` → `SceneRenderView` / `SceneRenderPipeline` without widening production public APIs.
- **Joint Review Decisions (J1–J5)** are consolidated in [Plan 0196](../plans/0196-renderer-scene-pipeline-orchestration.md) for single-pass human approval alongside this Spec and [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md).

## Out of Scope / Future Work

- **Shader permutation consolidation (Recommendation #3):** Once material variant pipeline construction lives inside `SceneRenderPipeline::buildMaterialVariantPipeline()`, replacing the ~410 static `.spv` permutations with specialization constants / declarative manifests becomes strictly local to `Atlantis Renderer` + `Atlantis Shader System`.
- **CPU frustum culling, draw sorting/batching, and Bindless / GPU-Driven evolution (Recommendation #4):** Sinking view orchestration into `SceneRenderPipeline` gives future culling and batching a single, reusable home across live and capture views.
- **Multi-viewport rendering:** Multiple `SceneRenderView` instances sharing one `SceneRenderPipeline` become straightforward to add in a dedicated future Spec.
