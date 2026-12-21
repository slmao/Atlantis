# Spec 0269 — DeferredResolve GI Merge (Option B), Screen Probe Edge-Stopping Filter, and Scrolling 128³ Local Volume

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0269](../plans/0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)
- **Related ADR(s):** [ADR 0306](../adr/0306-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 5 of Atlantis's ROMA-2Z real-time diffuse GI pipeline on Windows Deferred: merges GI composition directly into `DeferredResolve` (Option B, recovering **`15.82 MiB`** VRAM and eliminating the `1.014 ms` standalone fullscreen compose pass), adds a two-stage Screen Probe firefly clamp + edge-stopping 5×5 spatial anchor filter (`screen_probe_filter.comp.slang`) to eliminate indoor emissive blotches, upgrades large scenes to a **`128³` (`16×8×16 m`, `<= 196,608` records)** grid-snapped camera-following local volume inside `~11.6 MiB < 26 MiB`, and fixes `RuntimeApplication::captureImage()` to honor `diffuseGiMode_`.

## Motivation / Problem Statement

Wave 4 ([Spec 0265](0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md)) achieved `1.433 ms` / `23.36 MiB` 1080p Bistro `ProbeHybrid` GI with **3.27×** faster ray tracing than BOM-DDA, and revealed three clear production gaps:
1. `world_probe_compose` alone accounts for **71%** of GI GPU time (`1.014 ms`) and **67.7%** of GI VRAM (`15.82 MiB`).
2. On `bistro-unity/unity_interior`, raw 8-ray `16×16` Screen Probe tiles exhibit blocky orange fireflies near bright emissive lamps (while `ProbeWorld` is smooth).
3. The static `12×6×12 m @ 96³` volume does not follow camera movement across large scenes, and `control.step --capture` falls back to `Legacy`.

## Goals

- Merge `ProbeWorld` & `ProbeHybrid` composition directly into `DeferredResolve` (`deferred/resolve_gi_{0,1,2,3,5,7}`), eliminating `ProbeWorldGiResources::composition` (`-15.82 MiB`) and the standalone `world_probe_compose` pass.
- Eliminate `ProbeHybrid` emissive tile blotches via robust per-tile ray firefly soft-compression + temporal variance clamping + a dedicated edge-stopping 5×5 spatial anchor filter (`screen_probe_filter.comp.slang`, `0.375 MiB`, zero thin-partition bleed, zero constant-field drift).
- Upgrade large scenes to `128³` (`16×8×16 m`, `<= 196,608` records, `~11.6 MiB` total @ 1080p) with grid-snapped camera-following scrolling re-voxelization (`3 m` hysteresis, AABB-culled, `128³ → 96³ → 64³` overflow chain).
- Forward `diffuseGiMode_` and surface cache in `RuntimeApplication::captureImage()` so offline `control.step --capture` screenshots match live `ProbeWorld`/`ProbeHybrid` output.

## Non-Goals

- GPU rasterized dynamic mesh re-voxelization, multi-cascade far-field GI, or async background voxelizer threads (future work if scroll CPU cost warrants it).
- Raising `kDeferredGiBudget` above `26 MiB`, Forward/Android GI, or altering any `Legacy` golden/baseline.

## Requirements

### Functional

- **R1 (Option B — `DeferredResolve` GI Merge).**
  - Extend `shaders/deferred_opaque_probe/resolve.slang` under `#if PROBE_DIFFUSE_GI` using fragment RO SSBO bindings `b10..b13` (`probeParamsBuf`, `probeSlots`, `screenParamsBuf`, `screenAnchors`), uniform Screen Probe enable bit `(surfaceCacheInfo.w & 1u)`, and `ResolvePush::padding` repurposed as `giDebugMode` (`0..4`).
  - Register `deferred/resolve_gi_{0,1,2,3,5,7}` and remove the 4 superseded `deferred/{world,hybrid}_probe_compose{,_ao}` variants & `world_probe_compose.frag.slang`; update manifest test ceilings (`uniqueVertex+Fragment <= 213`, `uniqueVertex <= 54`, `android == 56`).
  - Remove `ProbeWorldGiResources::composition`; execute GI compute passes before `DeferredResolve` in `renderer.cpp` so `DeferredResolve` writes direct + IBL + GI straight into `hdrResource`. `ProbeWorld` still allocates `0 B` of Screen Probe buffers.

- **R2 (Screen Probe Firefly Suppression & Edge-Stopping Spatial Filter).**
  - Add robust per-ray firefly soft-compression (median-relative knee, active when `WORLD_PROBE_SURFACE_CACHE=1 && constOverride < 0`) and temporal variance clamping (`histLum ± 3σ` when `prevAge >= 3`) in `screen_probe_update.comp.slang`.
  - Add `shaders/diffuse_gi/screen_probe_filter.comp.slang` (`diffuse_gi/screen_probe_filter`, `uniqueCompute <= 8`, pure `OpCapability Shader`) running a 5×5 same-plane/normal/depth/material-class joint-bilateral filter + 3×3 neighbor firefly clamp from `currScreenProbeBuffer` into `filteredScreenProbeBuffer` (`0.375 MiB` @ 1080p); `DeferredResolve` binds `filteredScreenProbeBuffer` on `b13`.
  - Preserves constant-field `L0 = 1.75` exactness, Cornell thin-partition separation (`MAE` at least as strong as Wave 3), and measurably reduces high-emissive tile variance (`> 60%` outlier reduction in GPU test & visual Bistro-Unity interior verification).

- **R3 (`128³` Non-Cubic Local Volume & Camera-Following Scrolling).**
  - Add `WorldProbeGridConfig::bistroLocal128()` (`128³`, `16×8×16 m`, `16×8×16 = 2,048` World Probes @ `1.0 m` spacing, `maxSurfaceRecords = 196,608`); fallback `128³ → 96³ → 64³ → probe-gi-surface-overflow`.
  - Cache static scene voxel instances with world AABBs in `RuntimeApplication` (`0 B` on `Legacy`); when camera focus moves `>= 3.0 * spacing` (`3 m`) on large scenes, snap center to exact `WorldProbe` spacing, AABB-cull & re-voxelize overlapping instances, upload, and run atomic 16-axis `roma_rotate` + 2-frame full-grid warmup.

- **R4 (`captureImage()` GI Parity).**
  - Forward `diffuseGiMode_` and `diffuseGiSurfaceCache_` into `captureNormalFrames()` for `sceneScreenshot` on Deferred (`diffuseGiMode_ != Legacy`), warming up probes so `control.step --capture` produces live-equivalent `ProbeWorld`/`ProbeHybrid` PNGs without altering `Legacy` capture.

### Non-functional

- **Performance & VRAM:** 1080p `128³` `ProbeHybrid` fits well under `kDeferredGiBudget = 26 MiB` (`~11.6 MiB`); 1080p Bistro `ProbeHybrid` total GI GPU delta decreases substantially vs. Wave 4's `1.433 ms` (measured via `build-prof`).
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`0` `Int16`/`Float16`); `0` NaN/Inf; Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression` (`163/163`) all pass under Fatal VVL.

## Proposed Design

- **Shaders:** Factor `evaluateScreenProbeIrradiance()` into `roma_common.slang`; add `#if PROBE_DIFFUSE_GI` to `resolve.slang`; add `screen_probe_filter.comp.slang`; add firefly suppression in `screen_probe_update.comp.slang`; update `shaders/CMakeLists.txt` (remove `world_probe_compose.frag.slang`, add `resolve_gi_{0,1,2,3,5,7}` + `screen_probe_filter`).
- **Renderer:** Update `diffuse_gi.{h,cpp}` (`resolvePipeline`, `screenProbeFilterPipeline`, `filteredScreenProbeBuffer`, `bistroLocal128()`, drop `composition`), `deferred_frame.cpp`, `scene_render_pipeline.{h,cpp}`, and `renderer.cpp` (compute passes before `DeferredResolve`, single HDR write).
- **Runtime:** Add `StaticVoxelSceneCache` + AABB-culled `recenterVoxelScene()` in `diffuse_gi_voxelizer.{h,cpp}`; trigger hysteresis scrolling in `runtime_application.{h,cpp}`; forward `diffuseGiMode_` in `frame_capture.cpp`.

## Architectural Impact

Merges GI composition into `DeferredResolve` (Option B), adds `screen_probe_filter` compute pass (`uniqueCompute <= 8`), updates graphics manifest ceiling (`uniqueVertex+Fragment <= 213`), upgrades large-scene volume to scrolling `128³`, and wires `captureImage()` GI parity. Recorded in [ADR 0306](../adr/0306-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md). Zero RHI/Vulkan/RenderGraph API changes.

## Alternatives Considered

See [ADR 0306](../adr/0306-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md).

## Testing & Verification Plan

- **CPU tests:** `atlantis_shader_system_tests` (`uniqueCompute <= 8`, `uniqueVertex+Fragment <= 213`, `android == 56`), `atlantis_renderer_tests` (`128³` 1080p `ProbeHybrid ~11.6 MiB < 26 MiB`, `module_boundary_tests`), `atlantis_runtime_tests` (AABB-culled scrolling re-voxelization, grid snapping, `128³ → 96³ → 64³` fallback).
- **Fatal-VVL GPU tests (`tests/vulkan_backend/`):**
  - Update Wave 2/3/4 GPU tests to read back directly from `hdrColorTarget` via merged `DeferredResolve` (proving zero regressions in Cornell thin-partition MAE, off-screen bleed, sky escape, multi-bounce `β`, and ROMA vs. DDA).
  - Add Wave 5 GPU checks in `scene_surface_cache_gpu_tests.cpp`: `128³` 1080p budget (`< 14 MiB`), isolated bright emissive voxel firefly suppression (`ProbeHybrid` outlier variance drops sharply while keeping thin-wall sharpness & `L0 = 1.75` exact), and mid-run scrolling volume re-center (`0` VVL errors, `0` NaN/Inf).
- **Bistro 1080p benchmark & visual verification:** Re-run `build-prof` Bistro 1080p (`Legacy` vs. `ProbeWorld` vs. `ProbeHybrid` ROMA-2Z vs. BOM-DDA) proving VRAM drop & frame-time speedup vs. Wave 4; verify `bistro-unity/unity_interior` `ProbeHybrid` visually via `control.step --capture`!
- **Regression gates:** Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, `tests/image_regression -L gpu` (`163/163`).

## Risks & Open Questions

- **Q1 (Option B `DeferredResolve` merge & removing standalone `world_probe_compose`):** Merge `ProbeWorld` and `ProbeHybrid` directly into `DeferredResolve` (`deferred/resolve_gi_{0,1,2,3,5,7}`, reusing `ResolvePush::padding` as `giDebugMode`, removing the 4 standalone `world_probe_compose` variants, freeing `15.82 MiB` and eliminating the `1.014 ms` pass; graphics ceiling `211 → 213`)? **(Recommended: yes)**
- **Q2 (`128³` `16×8×16 m` large-scene upgrade + grid-snapped camera-following scrolling):** Upgrade large scenes from static `96³` (`12×6×12 m`) to scrolling `128³` (`16×8×16 m`, `<= 196,608` records, `~11.6 MiB` total) with `3 m` hysteresis & AABB-culled re-voxelization? **(Recommended: yes)**

## Out of Scope / Future Work

- Async background voxelization worker thread, GPU-rasterized dynamic mesh voxelization, and multi-cascade far-field GI.
