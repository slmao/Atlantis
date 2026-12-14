# ADR 0237: Renderer Scene Pipeline and View Orchestration Boundary

- **Status:** Accepted
- **Date:** 2026-12-14
- **Deciders:** slmao
- **Acceptance:** Accepted via joint design review ([PR #560](https://github.com/slmao/Atlantis/pull/560), merged as `09bec54f`)
- **Related Spec:** [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md) (`Approved`)
- **Related ADR(s):**
  - Extends [ADR-0022](0022-minimal-renderer-public-api-and-resource-ownership.md) (preserves stateless `Renderer`; adds explicit caller-owned `SceneRenderPipeline` and `SceneRenderView` beside it in `Atlantis Renderer`, plus public `FrameRenderParams` and `DeferredFrameInput`)
  - Refines [ADR-0046](0046-runtime-composition-ownership-and-frame-lifecycle.md) (moves GPU view-attachment, effect, and Deferred pipeline ownership from `RuntimeApplication` into `SceneRenderPipeline` / `SceneRenderView`)
  - Preserves [ADR-0001](0001-rhi-backend-independence.md)–[ADR-0003](0003-resource-rendertarget-ownership-model.md), [ADR-0043](0043-asset-system-module-boundary.md), [ADR-0051](0051-world-to-renderer-extraction-and-asset-resolution-boundary.md), [ADR-0068](0068-hdr-color-pipeline-output-transfer-architecture-and-tone-mapping-contract.md), [ADR-0092](0092-bloom-pass-insertion-blur-strategy-targets-and-parameter-source.md), and [ADR 0222](0222-windows-opaque-deferred-probe.md)–[ADR 0230](0230-deferred-planar-reflection-continuation.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- Under [ADR-0022](0022-minimal-renderer-public-api-and-resource-ownership.md), `atlantis::renderer::Renderer` was established as a stateless RenderGraph pass-recording orchestrator taking borrowed per-frame resources, while [ADR-0046](0046-runtime-composition-ownership-and-frame-lifecycle.md) placed the initial minimal GPU resources (depth texture, HDR target, camera buffer, output-transform pipeline) on `RuntimeApplication`.
- As Atlantis added Bloom, Directional & Local Point Shadows, Planar Reflections, SSAO, TAA, Forward SSGI, Depth of Field, Shadow Grading, 3D Look LUTs, and the Windows Deferred pipeline ([ADR 0222](0222-windows-opaque-deferred-probe.md)–[ADR 0230](0230-deferred-planar-reflection-continuation.md)), every stateful GPU effect target, history buffer, VRAM budget policy, material variant pipeline builder, and pure rendering math helper accumulated inside `RuntimeApplication` (`src/runtime/src/runtime_application.cpp`: 4,915 lines; `deferred_frame.cpp`: 393 lines; `planar_reflection.cpp`: 182 lines; `temporal_reprojection.h`: 62 lines) and was duplicated inside `src/runtime/src/frame_capture.cpp` (1,925 lines).
- Simultaneously, `Renderer::drawFrame()` expanded to 31 positional parameters with a Windows-only `#if defined(ATLANTIS_OPAQUE_PROBE) || defined(ATLANTIS_DEFERRED_FRAME)` parameter whose type (`OpaqueProbeInput`) lived in a private source header (`src/renderer/src/deferred_opaque_probe.h`), forcing `src/runtime/CMakeLists.txt` to add `../renderer/src` to `atlantis_runtime_host`'s include path.
- However, Atlantis's foundational module boundaries remain hard invariants: `Atlantis Renderer` must depend **only** on `Core`, `RHI`, and `RenderGraph` (never `Platform`, `VulkanBackend`, `World`, `AssetSystem`, `ShaderSystem`, `Connection`, or `Runtime`), must never call `Device::submit()` or `Presentation::present()`, and must never own swapchain or offscreen color `RenderTarget`s.

## Decision

1. **Preserve stateless `Renderer` and add explicitly-owned `SceneRenderPipeline` + `SceneRenderView` in `Atlantis Renderer` (extends ADR-0022; refines ADR-0046).**
   - `atlantis::renderer::Renderer` stays a stateless, copyable, default-constructible RenderGraph pass recorder with zero GPU ownership, preserving all unit tests on `FakeCommandList`, headless fixtures, and examples.
   - `atlantis::renderer::SceneRenderPipeline` (concrete, move-only, frame-thread-only, borrowing `rhi::Device&`) owns device-level shared rendering pipeline resources (fullscreen triangle geometry, output/point/linear samplers, format-keyed output-transform / shadow-grade / look-LUT pipelines, Bloom 12-pass pipelines, directional shadow resources, lazy effect pipelines, and the caller-supplied `RenderPipelineShaderSet`) and implements material variant pipeline creation (`buildMaterialVariantPipeline()`).
   - `atlantis::renderer::SceneRenderView` (concrete, move-only, caller-owned, frame-thread-only) owns all per-view mutable GPU attachments, effect targets, histories, per-view variant caches, and Deferred admission/VRAM budget state (`depthTexture`, `hdrColorTarget`, `BloomTargets`, `DeferredViewState`, `AmbientOcclusionState`, `TemporalState`, `DiffuseGiState`, `DepthOfFieldState`, `PlanarReflectionState`, `LocalShadowState`).
   - `SceneRenderPipeline` drives any `SceneRenderView` through an explicit, non-submitting 3-stage contract — `prepareView()` → `recordFrame()` → `commitFrame()` (plus explicit `retireView()` / `restoreForwardMaterials()`) — used identically by `RuntimeApplication::runFrame()` (via persistent `liveView_`) and `frame_capture.cpp` (via isolated capture `SceneRenderView` instances).
   - Neither `SceneRenderPipeline` nor `SceneRenderView` ever calls `Device::submit()`, `Device::waitIdle()`, or `Presentation::present()`, and neither owns swapchain or offscreen output `RenderTarget`s.

2. **Promote the Deferred frame contract to public headers unconditionally and add `FrameRenderParams` to `Renderer::drawFrame()`.**
   - Promote `RenderPath`, `DeferredFrameConstants`, `DeferredDiffuseGiInput`, and `DeferredFrameInput` to public `<atlantis/renderer/deferred_frame.h>`, compiled unconditionally on Windows and Android. Make `Material::replacePipeline()` and `Material::deferredPipeline()` unconditional in `<atlantis/renderer/material.h>`.
   - Add `FrameRenderParams` (carrying `const DeferredFrameInput* deferred = nullptr` and `bool opaqueOnly = false`) and `FrameEndStates Renderer::drawFrame(rhi::CommandList&, const FrameRenderParams&)` as the primary entry point, removing `#ifdef ATLANTIS_DEFERRED_FRAME` / `#ifdef ATLANTIS_OPAQUE_PROBE` signature skew from `renderer.h` and `renderer.cpp`.
   - Retain a thin positional `Renderer::drawFrame(...)` forwarding overload so existing tests, fixtures, and demos compile without mechanical churn, while migrating all `src/runtime/` callers to `FrameRenderParams`.
   - Delete `../renderer/src` from `src/runtime/CMakeLists.txt` and `../../src/renderer/src/deferred_opaque_probe.h` from `tests/runtime/runtime_smoke_gpu_tests.cpp`.

3. **Keep `Atlantis Renderer`'s link closure strictly `Core + RHI + RenderGraph` and enforce it via CTest.**
   - Asset-to-GPU translation (`scene_load.cpp`, `material_realization.cpp`, `environment_realization.cpp`), `World` extraction (`scene_extraction.cpp`), `BootstrapConfig` / `ShaderSystem` reflection loading, UBO byte-layout writing (`cameraBuffer_`, `shadowLightSpaceBuffer_`, planar camera UBOs), and PNG encoding (`Stb::Stb`) stay in `Atlantis Runtime`.
   - Pure rendering math (`temporal_reprojection.h`, `planar_reflection.h`, `inverseRelativeProjection`) moves into `Atlantis Renderer` using plain `std::array` / `std::span` value types.
   - `RuntimeApplication` feeds a plain `RenderPipelineShaderSet` at init and plain `SceneViewPrepareInput` structs per frame, patches jittered projection / local-shadow / planar UBO bytes from `PreparedSceneView`, and preserves deterministic destruction order (`liveView_` → `renderPipeline_` → scene GPU maps → `presentation_` → `device_` → `platformSession_`).
   - Add `tests/renderer/module_boundary_tests.cpp` to `atlantis_renderer_tests` to scan both `src/renderer/` (zero forbidden module/OS/Vulkan includes) and `src/runtime/` + `tests/runtime/` (zero includes of `src/renderer/src/`).

4. **Preserve every existing rendering, budget, disposition, and performance contract verbatim.**
   - All ADR 0223–0230 Deferred admission rules, VRAM ceilings (`72 / 144 / 152 MiB`), refusal precedence, isolated capture descriptor checks, disposition log lines, and pixel outputs remain unchanged.
   - Zero speculative virtual interfaces or extra per-frame heap allocations are introduced on the hot frame path.

## Consequences

### Positive

- Closes an existing cross-module private-header leak (`../renderer/src`) permanently and prevents future regressions with an automated include-scanning CTest.
- Eliminates platform-dependent `Renderer::drawFrame()` signature skew between Windows and Android and replaces 31-argument positional calls in Runtime with a self-documenting `FrameRenderParams` struct.
- Moves ~1,800+ lines of GPU rendering pipeline orchestration out of `RuntimeApplication` and unifies live viewport and offscreen capture preparation under one `SceneRenderPipeline` / `SceneRenderView` abstraction.
- Establishes a clean, reusable foundation inside `Atlantis Renderer` for future shader-variant consolidation, CPU frustum culling/batching, Android feature reuse, and multi-viewport rendering without coupling those features to `RuntimeApplication`.

### Negative / Trade-offs

- Introduces two new stateful classes (`SceneRenderPipeline`, `SceneRenderView`) and plain view-input DTOs (`ViewCameraState`, `ViewEffectsSettings`, `ViewLightingState`) in `Atlantis Renderer`, requiring a thin translation step in `RuntimeApplication` from `world::Camera` / `FrameLightingData` / `BootstrapConfig`.
- Retaining the legacy positional `Renderer::drawFrame(...)` forwarding overload temporarily leaves two overloads on `Renderer`; a later small cleanup PR can retire the positional overload once all 35+ test/fixture/example callers migrate to `FrameRenderParams`.
- Requires careful member-declaration ordering and explicit `retireView()` sequencing in `RuntimeApplication::shutdown()` and `performPendingSceneReload()` because `SceneRenderView` caches borrowed `const renderer::Material*` keys and swaps live opaque pipelines on Runtime-owned `Material` objects.

## Alternatives Considered

- **Make `Renderer` stateful (supersede ADR-0022 outright):** Rejected. Breaking `Renderer`'s stateless, default-constructible design would disrupt 35+ existing callers and degrade GPU-free `FakeCommandList` testing.
- **Allow `Atlantis Renderer` to depend on `AssetSystem`, `World`, or `ShaderSystem`:** Rejected. Directly violates [ADR-0043](0043-asset-system-module-boundary.md), [ADR-0051](0051-world-to-renderer-extraction-and-asset-resolution-boundary.md), and `docs/architecture/module_boundaries.md`, creating coupling between rendering passes and CPU asset/ECS formats.
- **Keep pipeline orchestration inside `src/runtime/src/` as helper classes:** Rejected. Fails to fix the `../renderer/src` encapsulation breach, leaves `Renderer::drawFrame()` at 31 `#ifdef`-skewed parameters, and traps rendering architecture inside the Windows/Android application host.
