# Plan: Dynamic Rigid-Body Surfel Attachment & Empty-Air Eviction (Wave 12B)

- **Spec:** [Spec 0326](../specs/0326-dynamic-rigid-body-surfel-attachment.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (2026-12-27), authorizing implementation through verification and review-ready PR

## Objective

Implement Wave 12B ([Spec 0326](../specs/0326-dynamic-rigid-body-surfel-attachment.md) / [ADR 0360](../adr/0360-dynamic-rigid-body-surfel-table-and-empty-air-eviction.md)): per-frame rigid-body Surfel attachment & transform reprojection (`SurfelDynamicBodyGpu` `32 KiB` table) plus empty-air floating-surfel eviction with `+0` new shaders and `0` G-buffer/RHI/C ABI/Android changes.

## Milestones / Task Breakdown

1. **CPU Dynamic-Body Tracker & GPU Buffer Plumbing:**
   - Add optional trailing `std::uint64_t dynamicBodyId = 0;` to `DrawItem` (`draw_item.h`) and populate it for opaque non-skinned `Renderable`s in `RuntimeApplication` (`runtime_application.cpp`).
   - Add `SurfelDynamicBodyGpu` (`128 B`), `kSurfelMaxDynamicBodies = 255`, `SurfelDynamicBodyTracker`, and `surfelDynamicBodiesBuffer` (`32 KiB`) in `diffuse_gi.h/.cpp` (allocated only when `surfelEnabled`).
   - Update `SceneRenderPipeline::prepareDeferredLive` (`deferred_frame.cpp`) to run `updateDynamicBodies()` and update `renderer.cpp` to bind `dynamicBodiesBuffer` at `b6` (`surfel_maintain`) and `b10` (`surfel_spawn`).
2. **Surfel Compute Shader Integration:**
   - Add `SurfelDynamicBodyGpu`, `transformPoint3x4()`, `transformNormal3x3()`, `pointInsideBodyObb()`, and shared `computeSurfelSafeOrigin()` to `shaders/diffuse_gi/surfel_common.slang`.
   - Update `surfel_spawn.comp.slang` (`b10 dynamicBodies`, `tid == 0u` OBB attachment), `surfel_maintain.comp.slang` (`b6 dynamicBodies`, first-frame adoption, rigid pos/normal/safeOrigin reprojection, despawn/teleport recycle, empty-air center-tile eviction), `surfel_light.comp.slang` (preserve `geomAndState.y` bits `24..31`), and `surfel_spatial_filter.comp.slang` (same-body neighbor gate).
3. **Verification & Regression Tests:**
   - Add unit tests for `SurfelDynamicBodyGpu` layout & `SurfelDynamicBodyTracker` lifecycle in `tests/renderer/diffuse_gi_tests.cpp`.
   - Add GPU + Fatal-VVL regression tests (moving/rotating box adoption & reprojection, zero floor theft, color bleed adaptation, despawn/teleport recycle, unattached empty-air eviction vs. occluded survival) in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`.
   - Run all Release, Debug Fatal-VVL, Android `arm64-v8a`, and Bistro 1080p performance checks.

## Files / Modules Touched (expected)

- Docs: `docs/specs/0326-dynamic-rigid-body-surfel-attachment.md`, `docs/plans/0326-dynamic-rigid-body-surfel-attachment.md`, `docs/adr/0360-dynamic-rigid-body-surfel-table-and-empty-air-eviction.md`, `docs/specs/README.md`
- Shaders: `shaders/diffuse_gi/surfel_common.slang`, `shaders/diffuse_gi/surfel_maintain.comp.slang`, `shaders/diffuse_gi/surfel_spawn.comp.slang`, `shaders/diffuse_gi/surfel_light.comp.slang`, `shaders/diffuse_gi/surfel_spatial_filter.comp.slang`, `shaders/CMakeLists.txt` (update `surfel_maintain` / `surfel_spawn` `STORAGE_BUFFER_COUNT` if validated)
- Renderer: `src/renderer/include/atlantis/renderer/draw_item.h`, `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/diffuse_gi.cpp`, `src/renderer/src/deferred_frame.cpp`, `src/renderer/src/renderer.cpp`
- Runtime: `src/runtime/src/runtime_application.cpp`
- Tests: `tests/renderer/diffuse_gi_tests.cpp`, `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`

## Sequencing & Dependencies

1. Milestone 1 builds `SurfelDynamicBodyTracker` and binds `surfelDynamicBodiesBuffer` alongside updated compute pipeline binding layouts.
2. Milestone 2 compiles & validates all 5 modified Surfel compute shaders (`spirv-val --target-env vulkan1.0`, `OpCapability Shader` only).
3. Milestone 3 proves CPU tracker math, GPU dynamic attachment/reprojection/eviction, VVL cleanliness, golden preservation, and zero static Bistro regression.

## Verification Checklist

- [x] Shader audit & SPIR-V purity: `tests/shader_system` (`59/59`), `spirv-val --target-env vulkan1.0` + pure `OpCapability Shader` on all `7/7` Surfel SPIR-Vs, `+0` new SPIR-Vs (`206` graphics `<= 254`, `62` unique VS `<= 62`, `18` compute `<= 18`, Android `65/0`).
- [x] Unit tests: `tests/renderer` (`81/81`, including `SurfelDynamicBodyTracker` lifecycle tests) and `tests/runtime/capi` (`11/11`).
- [x] Headless GPU tests: `tests/vulkan_backend -L gpu` (`80/80`, including `[surfel]` Section 8 dynamic rigid-body Surfel attachment & empty-air eviction tests, `32,387` assertions).
- [x] Image regression tests: `tests/image_regression -L gpu` (`168/168`, `0` golden regressions).
- [x] Vulkan Validation Layers clean: Windows Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`) on `[diffuse_gi]` (`8/8`, `367,499` assertions) and `tests/runtime/capi` Debug (`11/11`, `0` VVL errors/hazards).
- [x] Android `arm64-v8a`: `atlantis_runtime_host` + `atlantis_runtime_capi` (`libatlantis_runtime_capi.so`) built clean under Clang `-Werror`.
- [x] Performance: Bistro 1080p (`build-prof`) confirms non-regression vs. Wave 12A (`1b2c4363`): `surfel_maintain` `+0.0002/+0.0008 ms`, `surfel_spawn` `-0.0012/+0.0011 ms` (`<= +0.02 ms`).

## Rollback Plan

Revert the PR commit(s) cleanly. Because `dynamicBodyId` defaults to `0` and `dynamicBodiesBuffer` is internal to `ProbeSurfel`, reverting leaves all other paths untouched.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md) with no deltas.
