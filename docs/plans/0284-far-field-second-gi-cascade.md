# Plan 0284 — Far-Field Second ROMA-2Z Diffuse GI Cascade (`64×32×64 m`) (Wave 8)

- **Spec:** [Spec 0284](../specs/0284-far-field-second-gi-cascade.md)
- **ADR:** [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 8: add a `64×32×64 m` (`64³`, `4.0 m` spacing) far-field second GI cascade for large scrollable scenes packed inside the existing `b10`/`b11` Fragment RO SSBOs (`0` new shaders, `0` new descriptor bindings, `0` new threads, `+4.05 MiB` VRAM → `15.48 MiB < 26 MiB`), with independent zero-pop Near (`3 m`) and Far (`8 m`) async scrolling and smooth `ScreenProbe → Near → Far → Sky/IBL` blending.

## Milestones / Task Breakdown

1. **M1 — Two-Cascade Shaders (`0` New Shaders, `<= 4` Fragment RO SSBOs) (R1):**
   - Add `uint slotOffset` parameter to `evaluateWorldProbeIrradiance()` in `shaders/diffuse_gi/roma_common.slang` (reading `probeSlots[slotOffset + slotIdx]`).
   - Read `uint slotOffset = params.romaInfo.w;` in `shaders/diffuse_gi/light_surfaces.comp.slang` and `shaders/diffuse_gi/world_probe_update.comp.slang` so both passes seamlessly address Cascade 0 (`slotOffset = 0`) and Cascade 1 (`slotOffset = 2048`).
   - Update `shaders/deferred_opaque_probe/resolve.slang` to blend `probeParamsBuf[1]` (Cascade 1 at `slotOffset = wp.gridDimsAndTotal.w`) whenever `worldIrr.a < 0.999 && (wp.surfaceCacheInfo.w & 4u) != 0u`.
   - Validate pure `OpCapability Shader` SPIR-V across all `13/13` GI SPIR-Vs (`spirv-val --target-env vulkan1.0` + `spirv-dis`).
2. **M2 — Renderer Cascade 1 Resources, Offset Upload & RenderGraph Passes (R1, R2):**
   - Extend `src/renderer/include/atlantis/renderer/diffuse_gi.h`: add `WorldProbeGridConfig::bistroFar64()`, optional `farCascade` (`std::shared_ptr<SceneSurfaceCacheUpload>`) on `SceneSurfaceCacheUpload`, optional `FarCascadeInput` on `DeferredProbeWorldGiInput`, Far GPU buffers & carry-over state on `ProbeWorldGiResources`, and update `estimateProbeWorldBudgetBytes()`.
   - Update `src/renderer/src/diffuse_gi.cpp`: allocate Cascade 1 buffers when `hasFarCascade` (2× `WorldProbeParamsGpu` in `paramsBuffer`, `nearSlots + farSlots` in `probeBuffers[0..1]`), handle independent Near-only vs. Far-only uploads via `copyBuffer(..., dstOffset)` with per-cascade zero-pop carry-over, and write both `[0]`/`[1]` params + `farParamsBuffer`.
   - Update `src/renderer/src/renderer.cpp`, `src/renderer/src/deferred_frame.cpp`, and `src/renderer/src/scene_render_pipeline.cpp` to schedule `far_roma_rotate`, `far_light_surfaces`, and disjoint dual-cascade `world_probe_update` (zero WAW hazard).
3. **M3 — Runtime Initial Far Voxelization & Independent Async Scrolling (R3):**
   - Extend `StaticVoxelSceneCache` (`src/runtime/include/atlantis/runtime/scene_load.h`) with `baseFarConfig` and `hasFarCascade`.
   - Update `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` to build the initial `64³` `64×32×64 m` Far cascade on scrollable scenes (`buildSceneSurfaceCacheUpload`) and support per-cascade `recenterVoxelScene(..., explicitConfig)`.
   - Extend `AsyncDiffuseGiScroller` (`src/runtime/src/diffuse_gi_scroller.{h,cpp}`, `0` extra threads) and `RuntimeApplication` (`src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`) to scroll Near (`>= 3.0 m`) and Far (`>= 8.0 m`) independently, preserving the unchanged Far `shared_ptr` on Near-only scrolls and draining deterministically in `captureImage()`.
4. **M4 — Unit Tests, Fatal-VVL GPU Far-Field Checks, Bistro Benchmark & Full Gates (R4):**
   - Extend `tests/renderer/diffuse_gi_tests.cpp` and `tests/runtime/diffuse_gi_voxelizer_tests.cpp` for `< 16 MiB` two-cascade budget, Far `64³` voxelization, and independent Near/Far async scroll coalescing.
   - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` (Sub-check L) verifying far-field (`14–20 m`, outside Near `8 m`) real-time bounce, smooth Near→Far border blend, zero-pop Far scroll carry-over, `0` VVL errors, and `0` NaN/Inf.
   - Capture Bistro exterior street view (`15–30 m`) visual comparison + Bistro 1080p `build-prof` benchmark (`<= +0.25 ms` delta vs. Wave 7B, `~15.48 MiB < 26 MiB`) and run all Release/Debug/GPU/Golden (`163/163`)/Android `arm64-v8a` gates.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common.slang,light_surfaces.comp.slang,world_probe_update.comp.slang}`, `shaders/deferred_opaque_probe/resolve.slang` | `slotOffset` support (`romaInfo.w`), packed Near+Far `evaluateWorldProbeIrradiance`, `resolve.slang` Near→Far blend (`flags & 4u`) | R1 |
| `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,renderer.cpp,scene_render_pipeline.cpp}` | `bistroFar64()`, Far cascade GPU buffers/uploads/carry-over, `far_roma_rotate`/`far_light_surfaces`/disjoint dual `world_probe_update` | R1, R2 |
| `src/runtime/include/atlantis/runtime/{scene_load.h,runtime_application.h}`, `src/runtime/src/{diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,diffuse_gi_scroller.h,diffuse_gi_scroller.cpp,runtime_application.cpp}` | Initial Far `64³` voxelization, independent Near (`3 m`) / Far (`8 m`) async scrolling on shared worker | R3 |
| `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/diffuse_gi_voxelizer_tests.cpp`, `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` | Two-cascade VRAM budget, independent async scroll, Sub-check L Fatal-VVL far-field bounce & scroll carry-over | R4 |

## Sequencing & Dependencies

`M1 (Two-Cascade Shaders)` → `M2 (Renderer Cascade 1 & RenderGraph)` → `M3 (Runtime Far Voxelization & Async Scroll)` → `M4 (Tests, Bistro Benchmark & Full Gates)`. Builds on merged [Spec 0280](../specs/0280-screen-probe-selective-angular-enhancement.md).

## Verification Checklist

- [x] `R1`: Packed `b10` (`384 B`) / `b11` (`near + far` slots) + `slotOffset` (`romaInfo.w`) + single-call-site geometric Near/Far cascade selector + native Vulkan 1.0 `PackHalf2x16`/`UnpackHalf2x16` keeps `<= 4` Fragment RO SSBOs, `0` new shaders, pure `OpCapability Shader` across `13/13` GI SPIR-Vs (`spirv-val --target-env vulkan1.0`), and `0 B` extra VRAM on small scenes / `Legacy`.
- [x] `R2`: `far_roma_rotate`, `far_light_surfaces` (`1/4` staggered relight cadence in steady state, immediate on boot/scroll), and disjoint dual-cascade `world_probe_update` run cleanly under Fatal VVL (`0` VVL errors, `0` NaN/Inf) with independent Near/Far zero-pop scroll carry-over (`gi_bytes = 16,234,784 B = 15.48 MiB < 26 MiB` @ 1080p `ProbeHybrid`, `far_records = 40,492`).
- [x] `R3`: Scrollable scenes build initial `64³` `64×32×64 m` Far cascade and scroll Near (`>= 3 m`) / Far (`>= 8 m`) independently on the existing `AsyncDiffuseGiScroller` worker (`0` extra threads) with lossless request coalescing and deterministic `captureImage()` drain.
- [x] `R4`: Sub-check L (`278,762/278,762` assertions, Fatal VVL) proves real bounce at `z = -16 m` (outside Near `8 m`) + Far-only zero-pop carry-over scroll + Near-only scroll independence; Bistro 1080p `build-prof` `ProbeHybrid` `gpu_span Δ = +1.079 ms` (`7.419 ms`, p95 `7.685 ms`, **`-0.211 ms` faster than Wave 7B `+1.290 ms`**, `DeferredResolve = 0.951 ms`, `15.48 MiB < 26 MiB`) + Bistro street visual inspection clean; Windows Release (`tests/renderer` `78/78`, `tests/vulkan_backend -L gpu` `61/61`, `tests/runtime` `613/613`, `tests/image_regression -L gpu` `163/163`), Windows Debug (`diffuse_gi` renderer/runtime/GPU `5/5`), and Android `arm64-v8a` (`atlantis_runtime_host`) all pass.

## Rollback Plan

Revert the PR commit(s): `Legacy`, small scenes, RHI, Vulkan Backend, RenderGraph, C ABI, shader counts, and `163/163` goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
