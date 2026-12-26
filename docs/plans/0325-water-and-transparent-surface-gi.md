# Plan: Water & Transparent Surface GI Integration (Wave 12A)

- **Spec:** [Spec 0325](../specs/0325-water-and-transparent-surface-gi.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (2026-12-27), authorizing implementation through verification and review-ready PR (renumbered `0320/0354 -> 0325/0359` on rebase onto `0e5e600b` / PRs #737–#740)

## Objective

Implement Wave 12A ([Spec 0325](../specs/0325-water-and-transparent-surface-gi.md) / [ADR 0359](../adr/0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md)): connect `water_surfaces` (Water SSR + dual-cascade `WorldProbe` reflection & diffuse GI) and eligible `MaterialAlphaMode::Blend` PBR meshes in `DeferredBlend` (dual-cascade `WorldProbe` diffuse GI + directional sky-visibility / Chebyshev distance-moment local reflection) to the existing GI backbone at `+0 B` extra VRAM and `0` RHI changes.

## Milestones / Task Breakdown

1. **Shared WorldProbe Dual-Cascade Shaders & Manifest Wiring:**
   - Add `evaluateWorldProbeDualCascade()` and `evaluateWorldProbeDualCascadeReflection()` to `shaders/diffuse_gi/roma_common.slang`.
   - Add `#ifdef ATLANTIS_WATER_GI` path to `shaders/water_surface/water_surface.slang` (SSR + dual-cascade `WorldProbe` off-screen reflection & foam/shallow diffuse GI).
   - Add `#ifdef ATLANTIS_TRANSPARENT_GI` path to `pbr_ibl.slang`, `pbr_ibl_normal_map.slang`, `pbr_direct_lit.slang`, and `pbr_direct_lit_normal_map.slang`.
   - Declare `deferred/water_surface_gi` (+1) and `deferred/probe_gi/{,local_shadow/}<stem>` (+20) fragment-only variants in `shaders/CMakeLists.txt` (`GROUPS windows_deferred runtime`, `+0` vertex/compute/Android SPIR-Vs).
2. **Renderer & WaterHost Wiring:**
   - Extend `WaterSurfacesInput` / `recordWaterSurfaces()` (`water_surfaces.h/.cpp`) and `WaterHost` (`water_host.h/.cpp`, `runtime_application.cpp`) with optional `waterGiPipeline`.
   - Extend `DeferredFrameInput` (`deferred_frame.h`), `SceneRenderView` (`scene_render_pipeline.h/.cpp`, `deferred_frame.cpp`, `view_effects.cpp`) with `BlendGiPipelineCache` and `blendGiPipelines` span.
   - Wire RenderGraph `FragmentStorageRead` barriers and fragment SSBO bindings in `src/renderer/src/renderer.cpp` for `water_surfaces` (`b11/b12` + `flags`) and `DeferredBlend` (`b10/b11`).
3. **Verification & Regression Tests:**
   - Update `tests/shader_system/shader_manifest_tests.cpp` graphics SPIR-V budget (`233 → 254`) and new artifact assertions.
   - Add GPU + Fatal-VVL regression tests for Water GI/SSR and Transparent `Blend` PBR GI in `tests/vulkan_backend/water_surface_gpu_tests.cpp`.
   - Run all Release, Debug Fatal-VVL, Android `arm64-v8a`, and Bistro 1080p performance checks.

## Files / Modules Touched (expected)

- Docs: `docs/specs/0325-water-and-transparent-surface-gi.md`, `docs/plans/0325-water-and-transparent-surface-gi.md`, `docs/adr/0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md`, `docs/specs/README.md`
- Shaders: `shaders/diffuse_gi/roma_common.slang`, `shaders/water_surface/water_surface.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang`, `shaders/CMakeLists.txt`
- Renderer: `src/renderer/include/atlantis/renderer/water_surfaces.h`, `src/renderer/src/water_surfaces.cpp`, `src/renderer/include/atlantis/renderer/deferred_frame.h`, `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`, `src/renderer/src/scene_render_pipeline.cpp`, `src/renderer/src/deferred_frame.cpp`, `src/renderer/src/view_effects.cpp`, `src/renderer/src/renderer.cpp`
- Runtime: `src/runtime/include/atlantis/runtime/water_host.h`, `src/runtime/src/water_host.cpp`, `src/runtime/src/runtime_application.cpp`
- Tests: `tests/shader_system/shader_manifest_tests.cpp`, `tests/vulkan_backend/water_surface_gpu_tests.cpp`

## Sequencing & Dependencies

1. Milestone 1 compiles and validates all 21 new fragment SPIR-Vs (`spirv-val --target-env vulkan1.0`, `OpCapability Shader` only) before C++ pipeline creation.
2. Milestone 2 wires Renderer + WaterHost cleanly with zero changes to existing Legacy/Forward paths.
3. Milestone 3 proves correctness, energy conservation, VVL cleanliness, golden preservation, and performance non-regression.

## Verification Checklist

- [x] Shader audit & SPIR-V purity: `tests/shader_system` (`59/59`), `spirv-val --target-env vulkan1.0` + pure `OpCapability Shader` on all new/modified SPIR-Vs (`25/25`), Android group `65/0`.
- [x] Unit tests: `tests/renderer` (`80/80`) and `tests/runtime/capi` (`11/11`).
- [x] Headless GPU tests: `tests/vulkan_backend -L gpu` (`77/77`) passes all existing + new Water GI/SSR & Transparent PBR GI tests (indoor sky-leak blocking, off-screen green bounce, SSR reflection, uniform furnace `< 2%`, Legacy parity).
- [x] Image regression tests: `tests/image_regression -L gpu` (`165/165`, `0` golden regressions).
- [x] Vulkan Validation Layers clean: Windows Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`) on `[water_surface],[diffuse_gi]` (`11/11`, `367,190` assertions) and `runtime/capi` Debug (`11/11`, `0` VVL errors/hazards).
- [x] Android `arm64-v8a`: `atlantis_runtime_host` + `atlantis_runtime_capi` build clean (`0` errors).
- [x] Performance: Bistro 1080p (`build-prof`) confirms non-regression vs. `origin/main` (`e170a685`) (`DeferredBlend +0.083 / +0.101 ms <= +0.15 ms`, `world_probe_update +0.003–0.004 ms`).

## Rollback Plan

Revert the PR commit(s) cleanly. Because `waterGiPipeline` and `blendGiPipelines` are strictly additive and gated on active Deferred GI, reverting leaves Legacy, Forward, and all opaque GI passes untouched.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md) with no deltas.
