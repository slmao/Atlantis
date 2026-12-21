# Plan 0270 — Async Background Scrolling, Zero-Pop Probe Carry-Over, Multi-Bounce β, and Dynamic Transform GI Sync

- **Spec:** [Spec 0270](../specs/0270-async-scrolling-multibounce-and-dynamic-roma-gi.md)
- **ADR:** [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Joint Human Review:** Approved (user, 2026-12-21; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute Wave 6 of Atlantis's ROMA-2Z real-time diffuse GI pipeline: eliminate main-thread scrolling hitches via a pure-CPU background worker (`AsyncDiffuseGiScroller`), preserve overlapping converged `WorldProbe` slots across scrolls with zero extra shaders/VRAM, enable energy-conserving multi-bounce (`β = 0.5`) + 16-ray `ScreenProbe` tracing, and synchronize moving opaque renderables into the local GI surface cache.

## Milestones / Task Breakdown

1. **M1 — Zero-Pop Scroll Carry-Over & Multi-Bounce Clamp Shaders (R2, R3):**
   - Add `decodeProbeScrollShift(uint flags)` helper and widen `domainFade` (`0.5 → 1.5` cells) in `shaders/diffuse_gi/roma_common.slang`.
   - Update `shaders/diffuse_gi/world_probe_update.comp.slang` to carry over matched converged `prevSlots[g + dCell]` history when `scrollShift != 0` (reading fresh `posAndFlags` from `currSlots[slotIndex]`).
   - Update `shaders/diffuse_gi/light_surfaces.comp.slang` to offset `prevSlots` lookup origin by `-dCell * spacing` during a scroll frame and clamp multi-bounce diffuse albedo via `min(albedo, float3(0.85))`.
   - Validate pure `OpCapability Shader` SPIR-V via `spirv-val --target-env vulkan1.0` & `spirv-dis` (zero manifest changes).
2. **M2 — Renderer Carry-Over Upload, `β = 0.5` Default & 16-Ray Screen Probes (R2, R3):**
   - Extend `src/renderer/include/atlantis/renderer/diffuse_gi.h` & `src/renderer/src/diffuse_gi.cpp`: pack `pendingScrollShift` into `surfaceCacheInfo[3]` bits `[8..31]`, add preserve-history branch in `uploadSceneSurfaceCache()` for same-scene scrolls / dynamic refreshes (keeping `prevProbeBuffer()` & `ScreenProbe` history intact), default `multiBounceBeta = 0.5f` for surface-cache scenes (preserving explicit setter/override), and clear `pendingScrollShift` in `advanceFrame()`.
   - Update `src/renderer/src/{deferred_frame.cpp,scene_render_pipeline.cpp}` to pass real-scene `rayCount = 16` for `ProbeHybrid` and `multiBounceBeta` from `ProbeWorldGiResources`.
   - Extend `tests/renderer/diffuse_gi_tests.cpp` for scroll-shift packing and unchanged `< 14 MiB` `128³` budget.
3. **M3 — Runtime `AsyncDiffuseGiScroller` & Dynamic Opaque-Transform Sync (R1, R4):**
   - Update `StaticVoxelInstance` (`EntityId entity`) & `StaticVoxelSceneCache` (`std::shared_ptr<const MeshMap>`) in `src/runtime/include/atlantis/runtime/scene_load.h`, `src/runtime/src/scene_load.cpp`, and `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` (retaining cache for all non-`Legacy` scenes).
   - Add `src/runtime/src/diffuse_gi_scroller.{h,cpp}` (registered in `src/runtime/CMakeLists.txt`): lazy single-worker pure-CPU background scroller with latest-request coalescing, `sceneGeneration` cancellation, non-blocking `pollCompleted()`, and deterministic `waitIfPending()`.
   - Wire `AsyncDiffuseGiScroller` and dynamic opaque-transform dirty detection (`>= 0.25 m` / `>= 0.05` in-volume) into `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, and `src/runtime/src/frame_capture.cpp`.
   - Extend `tests/runtime/diffuse_gi_voxelizer_tests.cpp` for async coalescing, stale-generation discard, clean shutdown, and dynamic transform dirty detection.
4. **M4 — Fatal-VVL GPU Verification, Bistro 1080p Benchmark, Visual Check & Full Gates (R1–R4):**
   - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` to verify zero-pop scroll carry-over on frame 1, `β = 0.5` multi-bounce stability + 16-ray Screen Probe quality, and dynamic blocker move GI update under Fatal VVL.
   - Re-benchmark Bistro 1080p (`build-prof`: Legacy, `ProbeWorld`, `ProbeHybrid` ROMA-2Z vs. BOM-DDA) and capture `bistro-unity/unity_interior` (multi-bounce, post-scroll smoothness, and dynamic object move) via `control.step --capture`.
   - Run Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, and `tests/image_regression -L gpu` (`163/163`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common.slang,world_probe_update.comp.slang,light_surfaces.comp.slang}` | `decodeProbeScrollShift`, zero-pop probe carry-over, `-dCell * spacing` prev-origin offset, `0.85` bounce albedo clamp, `1.5`-cell `domainFade` | R2, R3 |
| `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp}` | `pendingScrollShift`, preserve-history `uploadSceneSurfaceCache()`, `multiBounceBeta = 0.5f` default, 16-ray real-scene `ScreenProbe` | R2, R3 |
| `src/runtime/src/{diffuse_gi_scroller.h,diffuse_gi_scroller.cpp,diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,scene_load.cpp,runtime_application.cpp,frame_capture.cpp}`, `src/runtime/include/atlantis/runtime/{scene_load.h,runtime_application.h}`, `src/runtime/CMakeLists.txt` | `AsyncDiffuseGiScroller`, shared mesh map, `EntityId` dynamic transform tracking, non-blocking scroll & deterministic capture drain | R1, R4 |
| `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/diffuse_gi_voxelizer_tests.cpp`, `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` | Scroll-shift packing, async worker coalescing/cancel, dynamic transform dirty detection, Fatal-VVL carry-over + dynamic blocker GPU checks | R1–R4 |

## Sequencing & Dependencies

`M1 (Shaders)` → `M2 (Renderer Carry-Over, β=0.5 & 16-Ray)` → `M3 (Runtime Async Worker & Dynamic Sync)` → `M4 (Fatal-VVL GPU, Bistro Benchmark & Full Gates)`. Builds directly on merged [Spec 0269](../specs/0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md).

## Verification Checklist

- [x] `R1`: `AsyncDiffuseGiScroller` runs off main thread (`< 0.05 ms` dispatch, `0` threads / `0 B` on `Legacy`), coalesces rapid camera moves, discards stale `sceneGeneration`, joins cleanly, and drains deterministically in `captureImage()` (`atlantis_runtime_tests "[voxelizer],[cli]"`: `12,087` assertions in 63 cases).
- [x] `R2`: Packed `scrollShift` preserves overlapping `WorldProbe` radiance & moments on frame 1 after scroll (`0` new shaders, `0 B` extra VRAM, `0` VVL errors, `0` NaN/Inf; Sub-check H retains `> 35%` red bounce on lights-off transition frame) with smooth `1.5`-cell `domainFade`.
- [x] `R3`: Real-scene GI runs with `β = 0.5` (`albedo <= 0.85` bounce clamp, monotonic & finite) and 16-ray `ScreenProbe` tracing (+ high-res coplanar filter tune in `screen_probe_filter.comp.slang`); pure `OpCapability Shader` SPIR-V verified across all 13 GI SPIR-Vs; `bistro-unity/unity_interior` shows richer multi-bounce & smoother post-scroll visuals.
- [x] `R4`: Moving an opaque renderable (`>= 0.25 m`) inside the active volume triggers non-blocking async re-voxelization and updates GI bounce/occlusion (Sub-check I blocker test); Bistro 1080p `build-prof` (`ProbeWorld`: `+0.984 ms` / `10.31 MiB`, `ProbeHybrid` `β=0.5` + 16-ray: `+1.324 ms` / `11.43 MiB`, ROMA-2Z `3.98×` faster than BOM-DDA on `screen_probe_update`); Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/vulkan_backend -L gpu` (`56/56`), `tests/runtime -L gpu` (`113/113`), and `tests/image_regression -L gpu` (`163/163`) all pass under Fatal VVL.

## Rollback Plan

Revert the PR commit(s): `Legacy` stays default (`0 B / 0 ms / 0 threads`), zero RHI/Vulkan/RenderGraph API changes, zero new shaders, and no asset/schema/golden changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all applicable unit, Fatal-VVL GPU, Android cross-compile, image regression, and Bistro benchmark checks apply.
