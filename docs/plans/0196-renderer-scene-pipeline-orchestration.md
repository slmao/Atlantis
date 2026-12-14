# Plan 0196 — Renderer Scene Pipeline & View Orchestration

- **Spec:** [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-14)
- **Joint Human Review:** Approved via [PR #560](https://github.com/slmao/Atlantis/pull/560) (`09bec54f`), paired with [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md) and [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md) R1–R5 and [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) D1–D4 in five reviewable, independently verifiable milestones: promote the public Deferred contract and `FrameRenderParams` on `Renderer` while closing the `../renderer/src` include leak, sink pure rendering math into `Atlantis Renderer`, build `SceneRenderPipeline` + `SceneRenderView` across focused translation units, migrate `RuntimeApplication` (`runFrame()`) and `frame_capture.cpp` (`captureImage()` / `captureNormalFrames()`) onto them, and verify zero visual, boundary, Fatal-VVL, Android, or performance regression.

## Joint Review Decisions (J1–J5)

- **J1 — Preserve stateless `Renderer` + add explicit stateful `SceneRenderPipeline` & `SceneRenderView` in `Atlantis Renderer`:** Adopt [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) D1 (amending ADR-0022/ADR-0046) while keeping `Atlantis Renderer`'s link closure strictly `Core + RHI + RenderGraph`.
- **J2 — Public `DeferredFrameInput` (unconditional on all platforms) + `FrameRenderParams` overload on `Renderer::drawFrame()`:** Adopt ADR 0237 D2, removing `../renderer/src` from `src/runtime/CMakeLists.txt` and `tests/runtime/runtime_smoke_gpu_tests.cpp`, and keeping a thin positional forwarding overload so 35+ existing test/fixture/example callers stay green without mechanical churn.
- **J3 — Keep Asset-to-GPU realization, World extraction, ShaderSystem reflection, and UBO byte layout in `Atlantis Runtime`:** Adopt ADR 0237 D3 (`RuntimeApplication` passes `RenderPipelineShaderSet` + `SceneViewPrepareInput` and writes planar camera UBO bytes via Runtime's layout using the buffers prepared by `SceneRenderView`).
- **J4 — Unify `runFrame()` and `frame_capture.cpp` onto `SceneRenderPipeline` + `SceneRenderView`:** Use one persistent `liveView_` on `RuntimeApplication` and isolated `SceneRenderView` scratch instances for `captureImage()` / `captureNormalFrames()`, preserving every ADR 0223–0230 VRAM budget, isolated descriptor check, and log disposition format verbatim.
- **J5 — Zero golden re-capture + automated boundary CTest + paired Bistro performance check:** All existing image-regression goldens must pass unmodified; `tests/renderer/module_boundary_tests.cpp` guards module boundaries; Release `atlantis_runtime --gate --json` compares paired pre/post `cpu_active_ms` and `gpu_frame_ms` relative to the implementation base commit (noting any pre-existing `origin/main` baseline drift explicitly).

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0196, ADR 0237, and Plan 0196 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer accepts ADR 0237 and merges the design PR.

2. **M1 — Public Deferred Contract, `FrameRenderParams`, Pure Rendering Math, and Boundary Guard (R1, R2, R5; ADR 0237 D2/D3).**
   - Add public headers in `src/renderer/include/atlantis/renderer/`:
     - `deferred_frame.h` (`RenderPath`, `DeferredFrameConstants`, `DeferredDiffuseGiInput`, `DeferredFrameInput`, unconditional on all platforms).
     - `temporal_reprojection.h` (moved from `src/runtime/src/temporal_reprojection.h`).
     - `planar_reflection.h` (`PlanarSurface`, `PlanarView`, `findPlanarSurface`, `makePlanarView`, `cameraViewProjection`, `overlapsPlanarFrustum`, `inverseRelativeProjection`).
   - Add `src/renderer/src/planar_reflection.cpp` and promote `src/renderer/src/deferred_opaque_probe.cpp` → `src/renderer/src/deferred_frame.cpp` (compiled unconditionally in `atlantis_renderer`; delete `src/renderer/src/deferred_opaque_probe.h`).
   - Make `Material::replacePipeline()` / `Material::deferredPipeline()` unconditional in `src/renderer/include/atlantis/renderer/material.h`.
   - Add `FrameRenderParams` (with `deferred` and `opaqueOnly`) and `Renderer::drawFrame(rhi::CommandList&, const FrameRenderParams&)` in `renderer.h` / `renderer.cpp`, remove `#ifdef ATLANTIS_OPAQUE_PROBE` / `#ifdef ATLANTIS_DEFERRED_FRAME` from `renderer.h` and `renderer.cpp`, and keep a thin positional forwarding overload.
   - Update `src/renderer/CMakeLists.txt` (unconditional `deferred_frame.cpp` & `planar_reflection.cpp`; simplify `atlantis_renderer_opaque_probe` to link/alias cleanly without private-header leaks) and remove `../renderer/src` from `src/runtime/CMakeLists.txt`.
   - Update `src/runtime/include/atlantis/runtime/bootstrap_config.h` (`using RenderPath = renderer::RenderPath;`), `src/runtime/include/atlantis/runtime/planar_reflection.h` / `src/runtime/src/planar_reflection.cpp` (delegate math to `atlantis::renderer`), `src/runtime/src/deferred_opaque_probe.cpp`, `src/runtime/src/mesh_preview.cpp`, `tests/runtime/runtime_smoke_gpu_tests.cpp`, and `tests/image_regression/sky_background_gpu_tests.cpp`. Delete `src/runtime/src/temporal_reprojection.h` and `src/runtime/src/deferred_probe_math.h`.
   - Add `tests/renderer/module_boundary_tests.cpp` and initial `tests/renderer/scene_render_pipeline_tests.cpp` (math parity + `FrameRenderParams` FakeCommandList tests) to `tests/renderer/CMakeLists.txt`.

3. **M2 — `SceneRenderPipeline` Shared Resources, Material Variant Builder & Per-View Effects (`src/renderer/`) (R3; ADR 0237 D1/D3/D4).**
   - Add `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` defining `RenderPipelineShaderSet`, `ViewCameraState`, `ViewEffectsSettings`, `ViewLightingState`, `ViewPlanarSurfaceRequest`, `ViewFrameBindings`, `PreparedSceneView`, `SceneRenderView`, and `SceneRenderPipeline`.
   - Implement focused units in `src/renderer/src/`:
     - `scene_render_pipeline.cpp`: pipeline initialization (fullscreen triangle VBO/IBO, output/point/linear samplers, shadow map/sampler/caster/uniform, bloom 12-pass pipelines, format-keyed output-transform / shadow-grade / look-LUT pipelines), `buildMaterialVariantPipeline()` (Forward / Deferred / Planar / AO / SSGI / LocalShadow), top-level `prepareView()` / `recordFrame()` / `commitFrame()` / `retireView()`.
     - `view_effects.cpp`: SSAO (`prepareAmbientOcclusion`, `prepareAmbientOcclusionTargets`), TAA (`prepareTemporalResources`, `temporalInput`, history commit/cut/jitter), Forward SSGI (`prepareDiffuseGi`, `diffuseGiConstants`), DoF (`prepareDepthOfField`), Local Point Shadow (`createLocalShadowAtlas`, `prepareLocalShadowPipelines`, `localShadowInput`), and Planar Reflection target/pipeline preparation (`preparePlanarReflection`).
     - Extend `src/renderer/src/deferred_frame.cpp`: Deferred refusal checks, `72 / 144 / 152 MiB` budget accounting, `buildDeferredTargets`, `prepareDeferredGi`, `classifyDeferredAo`, `prepareDeferredLive`, `restoreForwardMaterials`, and disposition logging.
   - Extend `tests/renderer/scene_render_pipeline_tests.cpp` with CPU unit tests for Deferred refusal precedence, `DeferredKey` transitions, and `SceneRenderView` move/lifecycle invariants.

4. **M3 — Migrate `RuntimeApplication` (`initializeSteps()`, `runFrame()`, `performPendingSceneReload()`, `shutdown()`) onto `SceneRenderPipeline` + `liveView_` (R4; ADR 0237 D1/D3).**
   - Replace the ~40 rendering-pipeline member fields and ~20 private rendering methods on `RuntimeApplication` (`runtime_application.h` / `runtime_application.cpp`) with `std::optional<renderer::SceneRenderPipeline> renderPipeline_` and `renderer::SceneRenderView liveView_` declared after `device_`, `presentation_`, and `materialResourceMap_`.
   - Populate `RenderPipelineShaderSet` in `initializeSteps()` from `BootstrapConfig` + `ShaderSystem` reflection and construct `renderPipeline_`.
   - Update `runFrame()` to build `SceneViewPrepareInput` from extracted World/camera/lighting/drawItems, call `renderPipeline_->prepareView(liveView_, ...)`, write jittered projection / local-shadow / planar UBO bytes into Runtime's buffers, call `renderPipeline_->recordFrame(liveView_, prepared, *commandList, sceneTarget, bindings)`, draw overlays if active, submit, and call `renderPipeline_->commitFrame(liveView_, prepared, submitOk)`.
   - Update `performPendingSceneReload()` and `shutdown()` (explicit `retireView(liveView_)` after `waitIdle()` before destroying scene maps / `device_`), plus narrow `RuntimeSmokeTestAccess` helpers in `tests/runtime/runtime_smoke_gpu_tests.cpp`.
   - Delete `src/runtime/src/deferred_frame.cpp` and remove it from `src/runtime/CMakeLists.txt`.

5. **M4 — Unify `frame_capture.cpp` (`captureImage()` & `captureNormalFrames()`) onto `SceneRenderPipeline` + Isolated `SceneRenderView` (R4; ADR 0237 D1/D4).**
   - Refactor `captureImage()` and `captureNormalFrames()` in `src/runtime/src/frame_capture.cpp` to delegate Deferred target/GI/AO/TAA/DoF/Planar/LocalShadow/ShadowGrade/LookLUT preparation and scene recording to `renderPipeline_` operating on capture-owned `SceneRenderView` / isolated effect state, preserving exact isolated descriptor-binding preflight (`checkIsolatedBindings`), capture VRAM peak accounting, live-view immutability on failure, and `drawViewportOverlay` continuation.

6. **M5 — Documentation Sync & Final End-to-End Verification (R5; J5).**
   - Update `docs/architecture/module_boundaries.md` (`Atlantis Renderer` and `Atlantis Runtime` sections) and `docs/specs/README.md` to record as-built `SceneRenderPipeline` and `SceneRenderView`.
   - Run the complete verification checklist below (unit tests, boundary tests, Fatal-VVL GPU tests, image regression goldens, `atlantis_deferred_opaque_probe` build, `editor_app` CTest, Android build check, and paired Release `--gate` performance check).

## Files / Modules Touched (expected)

### `src/renderer/` (new & modified — strictly `Core + RHI + RenderGraph` only)
- `src/renderer/CMakeLists.txt` (modified)
- `src/renderer/include/atlantis/renderer/deferred_frame.h` (new)
- `src/renderer/include/atlantis/renderer/temporal_reprojection.h` (new)
- `src/renderer/include/atlantis/renderer/planar_reflection.h` (new)
- `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` (new)
- `src/renderer/include/atlantis/renderer/renderer.h` (modified)
- `src/renderer/include/atlantis/renderer/material.h` (modified)
- `src/renderer/src/renderer.cpp` (modified)
- `src/renderer/src/deferred_frame.cpp` (new — replaces `deferred_opaque_probe.cpp` + `src/runtime/src/deferred_frame.cpp`)
- `src/renderer/src/planar_reflection.cpp` (new)
- `src/renderer/src/scene_render_pipeline.cpp` (new)
- `src/renderer/src/view_effects.cpp` (new)
- `src/renderer/src/deferred_opaque_probe.h` (deleted)
- `src/renderer/src/deferred_opaque_probe.cpp` (deleted)

### `src/runtime/` (slimmed composition root)
- `src/runtime/CMakeLists.txt` (modified — remove `../renderer/src` include dir and `src/deferred_frame.cpp`)
- `src/runtime/include/atlantis/runtime/bootstrap_config.h` (modified — alias `RenderPath`)
- `src/runtime/include/atlantis/runtime/planar_reflection.h` (modified — delegate pure types/math to `atlantis::renderer`)
- `src/runtime/include/atlantis/runtime/runtime_application.h` (modified — slimmed to host + `renderPipeline_` + `liveView_`)
- `src/runtime/src/runtime_application.cpp` (modified — delegate pipeline orchestration to `SceneRenderPipeline`)
- `src/runtime/src/frame_capture.cpp` (modified — reuse `SceneRenderPipeline` + isolated `SceneRenderView`)
- `src/runtime/src/planar_reflection.cpp` (modified — thin `PickMeshGeometry` adapter only)
- `src/runtime/src/deferred_opaque_probe.cpp` (modified — use public `<atlantis/renderer/deferred_frame.h>`)
- `src/runtime/src/mesh_preview.cpp` (modified — use `FrameRenderParams`)
- `src/runtime/src/deferred_frame.cpp` (deleted)
- `src/runtime/src/temporal_reprojection.h` (deleted)
- `src/runtime/src/deferred_probe_math.h` (deleted)

### `tests/` & `docs/`
- `tests/renderer/CMakeLists.txt` (modified)
- `tests/renderer/module_boundary_tests.cpp` (new)
- `tests/renderer/scene_render_pipeline_tests.cpp` (new)
- `tests/runtime/runtime_smoke_gpu_tests.cpp` (modified — remove `../../src/renderer/src/deferred_opaque_probe.h`, adapt `RuntimeSmokeTestAccess`)
- `tests/image_regression/sky_background_gpu_tests.cpp` (modified — drop `#if defined(...)` around positional `deferred` arg)
- `docs/architecture/module_boundaries.md` (modified at M5)
- `docs/specs/README.md` (modified at M5)

## Sequencing & Dependencies

- **M1 must land before M2:** `SceneRenderPipeline` and `SceneRenderView` depend on the public `DeferredFrameInput`, `FrameRenderParams`, `temporal_reprojection.h`, and `planar_reflection.h` contracts established in M1, and `module_boundary_tests.cpp` immediately guards every subsequent milestone against accidental cross-module includes.
- **M2 must land before M3 and M4:** Both `RuntimeApplication::runFrame()` (M3) and `frame_capture.cpp` (M4) consume `SceneRenderPipeline` and `SceneRenderView`.
- **M3 precedes M4:** Migrating `RuntimeApplication`'s live path first proves resize, format rebuild, Deferred swap/rollback, scene reload, and shutdown destruction order on live/headless GPU suites before unifying `frame_capture.cpp`'s isolated scratch path.
- **Independent of Spec 0195:** Spec 0195 only modifies two Deferred SSGI `.slang` shaders and changes no C++ interface or build rule; this Plan touches zero `.slang` files.

## Verification Checklist

- [ ] **Boundary tests (R1, R5):** `atlantis_renderer_tests "[boundary]"` passes, confirming zero forbidden includes in `src/renderer/` and zero `../renderer/src` or `deferred_opaque_probe.h` references in `src/runtime/` and `tests/runtime/`.
- [ ] **Renderer & Runtime CPU unit tests (R1, R2, R3):** `atlantis_renderer_tests` (100%, including new `scene_render_pipeline_tests.cpp` and all existing ownership/draw-order/bloom/overlay tests) and `atlantis_runtime_tests` (100%) pass.
- [ ] **Headless & windowed GPU tests under Fatal VVL (R3, R4, R5):** `atlantis_runtime_gpu_tests` passes 100% under Fatal VVL (Forward, Deferred headless fixtures, AO, TAA, SSGI, DoF, Planar Reflection, Local Shadow, Bloom, Scene Reload, Capture, Dynamic Catalog).
- [ ] **Image regression tests (R5):** `atlantis_image_regression_tests` passes 100% with **zero golden re-capture**.
- [ ] **Opt-in opaque probe build (R1, R4):** `atlantis_deferred_opaque_probe` compiles and links cleanly without `../renderer/src`.
- [ ] **Editor integration tests (R4, R5):** `ctest -L editor_app` passes 100% under Fatal VVL.
- [ ] **Android portability build (Non-functional — Portability):** Android build of `atlantis_renderer` and `atlantis_runtime_host` compiles cleanly without `WIN32`.
- [ ] **Performance gate (Non-functional — Performance, J5):** Paired Release `atlantis_runtime --gate --json` on Bistro (`build-prof`, RX 7900 XT, 60 Hz) shows zero CPU or GPU regression relative to the implementation base commit, with full JSON numbers recorded in the implementation PR.

## Rollback Plan

Because Spec 0196 changes no on-disk asset/scene format, no shader ABI, no Remote wire protocol, and no Editor/CLI/SDK public surface, reverting the implementation PR restores `origin/main` cleanly in one revert commit with zero data or baseline migration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan:
- Zero golden images may be re-captured; any pixel discrepancy vs `origin/main` is treated as a regression to fix, not re-baseline.
- The implementation PR must report before/after line counts of `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`, and `src/renderer/`, plus paired Release `--gate` measurements on the implementation base and final candidate.
