# Plan 0269 — DeferredResolve GI Merge (Option B), Screen Probe Edge-Stopping Filter, and Scrolling 128³ Local Volume

- **Spec:** [Spec 0269](../specs/0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)
- **ADR:** [ADR 0306](../adr/0306-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Joint Human Review:** Approved (2026-12-21, Q1/Q2 confirmed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute Wave 5 of Atlantis's ROMA-2Z real-time diffuse GI pipeline: merge GI composition into `DeferredResolve` (`-15.82 MiB` VRAM, eliminating the `1.014 ms` standalone compose pass), eliminate indoor `ProbeHybrid` emissive tile blotches via firefly clamping + edge-stopping 5×5 anchor filtering, upgrade large scenes to a scrolling `128³` (`16×8×16 m`) local volume (`~11.6 MiB < 26 MiB`), and fix offline `captureImage()` GI parity.

## Milestones / Task Breakdown

1. **M1 — Merged `DeferredResolve` GI, Screen Probe Filter Shaders & Manifest (R1, R2):**
   - Factor `evaluateScreenProbeIrradiance()` into `shaders/diffuse_gi/roma_common.slang`.
   - Extend `shaders/deferred_opaque_probe/resolve.slang` with `#if PROBE_DIFFUSE_GI` (`b10..b13` fragment RO SSBOs, uniform Screen Probe bit, `ResolvePush::padding` as `giDebugMode`).
   - Add per-ray firefly soft-compression & temporal variance clamping to `shaders/diffuse_gi/screen_probe_update.comp.slang`.
   - Add `shaders/diffuse_gi/screen_probe_filter.comp.slang` (5×5 edge-stopping joint-bilateral + 3×3 neighbor firefly clamp).
   - Update `shaders/CMakeLists.txt` (register `deferred/resolve_gi_{0,1,2,3,5,7}` and `diffuse_gi/screen_probe_filter`; remove `world_probe_compose.frag.slang` and its 4 variants) and `tests/shader_system/shader_manifest_tests.cpp` (`uniqueVertex+Fragment <= 213`, `uniqueCompute <= 8`, `android == 56`).
2. **M2 — Renderer Option B RenderGraph Integration & `128³` Config (R1, R2, R3):**
   - Update `src/renderer/include/atlantis/renderer/diffuse_gi.h` & `src/renderer/src/diffuse_gi.cpp`: drop `composition` (`-15.82 MiB`) and `compositionPipeline`; add `resolvePipeline`, `screenProbeFilterPipeline`, `filteredScreenProbeBuffer`, and `WorldProbeGridConfig::bistroLocal128()`.
   - Update `src/renderer/src/renderer.cpp`, `deferred_frame.cpp`, and `scene_render_pipeline.{h,cpp}` to schedule GI compute passes + `screen_probe_filter` before `DeferredResolve` and bind `resolvePipeline` + `b10..b13` inside `DeferredResolve`.
   - Extend `tests/renderer/diffuse_gi_tests.cpp` (`128³` 1080p `ProbeHybrid < 14 MiB`).
3. **M3 — Runtime Scrolling `128³` Local Volume & `captureImage()` GI Parity (R3, R4):**
   - Extend `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` with `StaticVoxelSceneCache`, AABB-culled `recenterVoxelScene()`, and `128³ → 96³ → 64³` overflow chain.
   - Wire hysteresis scrolling (`>= 3.0 * spacing`) in `src/runtime/include/atlantis/runtime/runtime_application.h`, `runtime_application.cpp`, and `scene_load.{h,cpp}` (`0 B` / `0 ms` on `Legacy`).
   - Forward `diffuseGiMode_` and `diffuseGiSurfaceCache_` in `src/runtime/src/frame_capture.cpp` (`captureImage()` / `captureNormalFrames()`).
   - Extend `tests/runtime/diffuse_gi_voxelizer_tests.cpp` for AABB culling, grid snapping, and `128³ → 96³ → 64³` fallback.
4. **M4 — Fatal-VVL GPU Verification, Bistro 1080p Re-Benchmark, Visual Check & Gates (R1–R4):**
   - Update `tests/vulkan_backend/{roma_world_probe_gpu_tests.cpp,screen_probe_hybrid_gpu_tests.cpp,scene_surface_cache_gpu_tests.cpp,CMakeLists.txt}` to verify merged `DeferredResolve` readback on `hdrColorTarget`, `128³` budget, emissive firefly variance suppression, thin-partition MAE preservation, and mid-run scrolling recenter under Fatal VVL.
   - Re-benchmark Bistro 1080p (`build-prof`, Legacy vs. `ProbeWorld` vs. `ProbeHybrid` ROMA-2Z vs. BOM-DDA) and capture `bistro-unity/unity_interior` via `control.step --capture` proving clean indoor `ProbeHybrid` GI & offline capture parity.
   - Run Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common.slang,screen_probe_update.comp.slang,screen_probe_filter.comp.slang}` (delete `world_probe_compose.frag.slang`), `shaders/deferred_opaque_probe/resolve.slang`, `shaders/CMakeLists.txt` | Merged `DeferredResolve` GI variants (`resolve_gi_*`), firefly clamp, 5×5 edge-stopping filter, manifest update | R1, R2 |
| `src/renderer/include/atlantis/renderer/{diffuse_gi.h,scene_render_pipeline.h}`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,renderer.cpp,scene_render_pipeline.cpp}` | Drop `composition` (`-15.82 MiB`), run GI compute + filter before `DeferredResolve`, `bistroLocal128()` | R1–R3 |
| `src/runtime/src/{diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,scene_load.cpp,runtime_application.cpp,frame_capture.cpp}`, `src/runtime/include/atlantis/runtime/{scene_load.h,runtime_application.h}` | `StaticVoxelSceneCache`, AABB-culled scrolling `128³` recentering, `captureImage()` GI parity | R3, R4 |
| `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/diffuse_gi_voxelizer_tests.cpp`, `tests/vulkan_backend/{roma_world_probe_gpu_tests.cpp,screen_probe_hybrid_gpu_tests.cpp,scene_surface_cache_gpu_tests.cpp,CMakeLists.txt}` | Manifest ceilings, `128³` budget, scrolling unit tests, Fatal-VVL merged-resolve + firefly + scroll GPU tests | R1–R4 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer Option B & 128³)` → `M3 (Runtime Scrolling & Capture Parity)` → `M4 (Fatal-VVL GPU, Bistro Benchmark & Full Gates)`. Builds directly on merged [Spec 0265](../specs/0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md).

## Verification Checklist

- [x] `R1`: `DeferredResolve` GI merge (`resolve_gi_{0,1,2,3,5,7}`) drops `composition` (`-15.82 MiB` @ 1080p), eliminates standalone `world_probe_compose`, preserves `0 B` Screen Probes in `ProbeWorld` (`10.31 MiB` total @ 1080p Bistro), and leaves `Legacy` untouched (`163/163` goldens).
- [x] `R2`: `screen_probe_filter.comp.slang` emits pure `OpCapability Shader` (validated via `spirv-val --target-env vulkan1.0` + `spirv-dis`), suppresses high-emissive tile fireflies (`> 60%` outlier reduction in GPU test & clean `bistro-unity/unity_interior` capture), keeps `L0 = 1.75` exact and thin-partition Cornell MAE at `-20.8%` (vs. Wave 3 `-17.2%`).
- [x] `R3`: Large scenes run `128³` (`16×8×16 m`, `101,914` Bistro / `116,484` interior records `<= 196,608`) in `11.43 MiB < 26 MiB` (`-51.1%` vs. Wave 4 `23.36 MiB`) with grid-snapped camera-following scrolling (`3 m` hysteresis, AABB-culled, verified live `(0,3,0) -> (-3,3,-2)` on `bistro-unity/unity_interior`) and `128³ → 96³ → 64³` overflow fallback (`Legacy` = `0 B` / `0 ms`).
- [x] `R4`: `control.step --capture` outputs real `ProbeWorld`/`ProbeHybrid` GI (reusing `liveView_` in `captureImage()` for `0 B` duplicate G-buffer); Bistro 1080p `build-prof` (RX 7900 XT, driver `2.0.424`) proves GPU & VRAM win vs. Wave 4 (`ProbeWorld`: `+0.903 ms` / `10.31 MiB` vs. `1.065 ms` / `22.61 MiB`; `ProbeHybrid` ROMA-2Z: `+1.228 ms` / `11.43 MiB` vs. `1.433 ms` / `23.36 MiB`, `2.92×` faster probe trace than BOM-DDA); Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/vulkan_backend -L gpu` (`56/56`), `tests/runtime` (`593/593`, `113/113` GPU), and `tests/image_regression -L gpu` (`163/163`) all pass under Fatal VVL.

## Rollback Plan

Revert the PR commit(s): `Legacy` stays default (`0 B` / `0 ms`), no RHI/Vulkan/RenderGraph API changes, no asset/schema/golden changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all applicable unit, Fatal-VVL GPU, Android cross-compile, image regression, and Bistro benchmark checks apply.
