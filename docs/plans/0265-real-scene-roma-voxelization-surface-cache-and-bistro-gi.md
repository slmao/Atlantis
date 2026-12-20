# Plan 0265 — Real-Scene Local ROMA Voxelization, Compact Surface Cache, and Bistro GI

- **Spec:** [Spec 0265](../specs/0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md)
- **ADR:** [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Joint Human Review:** Approved (slmao, 2026-12-21; joint approval of Spec 0265 + Plan 0265 + ADR 0302 authorizing implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Bring `ProbeWorld` and `ProbeHybrid` to real Atlantis scenes (`bistro`, `bistro-unity`, showcase demos) via CPU static-mesh voxelization (`96³` non-cubic local volume), a `popcount`-indexed `20 B/voxel` surface cache, compute CSM/point-light relighting (`light_surfaces.comp.slang`) with directional sky escape and optional multi-bounce `β`, and a GPU **ROMA-2Z vs. BOM-DDA** benchmark inside `kDeferredGiBudget = 26 MiB`.

## Milestones / Task Breakdown

1. **M1 — Non-Cubic ROMA, Surface-Cache Shaders & Manifest (R1, R2, R3):**
   - Extend `shaders/common/directional_shadow.slang` with derivative-free `computeShadowFactorNoDeriv()`.
   - Extend `shaders/diffuse_gi/roma_common.slang` with `SurfaceVoxelStaticGpu` (`16 B`), pure-32-bit `packRgb9e5`/`unpackRgb9e5`, shared `evaluateWorldProbeIrradiance()`, non-cubic `RomaRotatePush` (`32 B`), and `WorldProbeParams` surface-cache/beta/traceMode fields.
   - Update `roma_rotate.comp.slang` (`float3 halfExtents`) and `roma_trace.slang` (`traceBomDda()` + 2Z BOM source-voxel `popcount` lookup).
   - Add `shaders/diffuse_gi/light_surfaces.comp.slang` and `#if WORLD_PROBE_SURFACE_CACHE` branches in `world_probe_update.comp.slang` and `screen_probe_update.comp.slang`.
   - Register `diffuse_gi/light_surfaces`, `diffuse_gi/world_probe_update_scene`, and `diffuse_gi/screen_probe_update_scene` in `shaders/CMakeLists.txt`; update `tests/shader_system/shader_manifest_tests.cpp` (`uniqueCompute <= 7`).
2. **M2 — Renderer Surface-Cache Resources & RenderGraph Pass (R1, R3, R4):**
   - Extend `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/diffuse_gi.cpp` with `SurfaceVoxelStaticGpu` (`static_assert == 16`), non-cubic `WorldProbeGridConfig`, optional surface-cache buffers (`columnOffsets`, `surfaceStatic`, `surfaceLitRadiance`, `1×1` black fallback cubemap), `lightSurfacesPipeline`, `uploadSceneSurfaceCache(...)`, and `96³` 1080p budget check (`< 26 MiB`).
   - Wire `light_surfaces` compute pass + `SamplerCube` sky binding + `1/4` staggered cadence in `renderer.cpp`, `deferred_frame.cpp`, and `scene_render_pipeline.{h,cpp}`.
   - Extend `tests/renderer/diffuse_gi_tests.cpp`.
3. **M3 — Runtime CPU Static Voxelizer & Scene Integration (R1, R4):**
   - Add `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` (SAT triangle-AABB overlap, deterministic normal/reflectance/emissive merge, `Rgba8` + 1×1-BC7 linear albedo decode, `columnOffsets` prefix sum, air-relocated World Probes, overflow `64³` fallback / refusal) and register in `src/runtime/CMakeLists.txt`.
   - Wire `scene_load.{h,cpp}` and `runtime_application.{h,cpp}` to voxelize & upload on scene load/reload only when `diffuseGiMode_ != DiffuseGiMode::Legacy`.
   - Add unit tests in `tests/runtime/diffuse_gi_voxelizer_tests.cpp`.
4. **M4 — Fatal-VVL GPU Verification, Bistro Benchmark & Gates (R1–R4):**
   - Add `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` verifying `96³` non-cubic ROMA-2Z + `light_surfaces` CSM/point-light bounce, directional sky escape vs. black-sky, `β ∈ {0.0, 0.5, 1.0}`, ROMA-2Z vs. BOM-DDA parity, `1/4` staggered convergence, and overflow/budget enforcement under Fatal VVL.
   - Run real-scene `bistro` 1080p `build-prof` GPU pass timings (`Legacy` vs. `ProbeWorld` vs. `ProbeHybrid` ROMA-2Z vs. BOM-DDA) and `bistro-unity` smoke verification.
   - Run Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/common/directional_shadow.slang`, `shaders/diffuse_gi/{roma_common.slang,roma_rotate.comp.slang,roma_trace.slang,light_surfaces.comp.slang,world_probe_update.comp.slang,screen_probe_update.comp.slang}` | Non-cubic ROMA, `RGB9E5`, derivative-free CSM, `light_surfaces`, surface-cache + sky-cube variants, BOM-DDA ablation | R1–R3 |
| `shaders/CMakeLists.txt`, `tests/shader_system/shader_manifest_tests.cpp` | Register 3 Windows-only compute shaders; update ceiling `uniqueCompute <= 7` (`android == 56` unchanged) | R2, R3 |
| `src/renderer/include/atlantis/renderer/{diffuse_gi.h,scene_render_pipeline.h}`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,renderer.cpp,scene_render_pipeline.cpp}` | Surface-cache GPU buffers & `light_surfaces` RenderGraph pass inside `26 MiB`, sky cubemap binding, staggered cadence | R1, R3, R4 |
| `src/runtime/src/{diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,scene_load.cpp,runtime_application.cpp}`, `src/runtime/include/atlantis/runtime/{scene_load.h,runtime_application.h}`, `src/runtime/CMakeLists.txt` | CPU static scene voxelizer (`diffuseGiMode != Legacy` only) and upload to `SceneRenderPipeline` | R1, R4 |
| `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/{diffuse_gi_voxelizer_tests.cpp,CMakeLists.txt}`, `tests/vulkan_backend/{scene_surface_cache_gpu_tests.cpp,CMakeLists.txt}` | CPU layout/budget/voxelizer tests and Fatal-VVL GPU surface-cache, sky, multi-bounce, and ROMA-vs-DDA suite | R1–R4 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer & RenderGraph)` → `M3 (Runtime Voxelizer & Integration)` → `M4 (Fatal-VVL GPU Suite, Bistro Benchmark & Full Gates)`. Builds directly on merged [Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md) and [Spec 0263](../specs/0263-screen-probe-hybrid-diffuse-gi.md).

## Verification Checklist

- [ ] `R1`: Non-cubic `96³` voxelizer builds deterministic BOM + `columnOffsets` + `16 B` `SurfaceVoxelStaticGpu` (`Legacy` = `0 ms` / `0 B`); overflow falls back to `64³` or refuses cleanly (`probe-gi-surface-overflow`).
- [ ] `R2`: `light_surfaces.comp.slang` builds clean Vulkan 1.0 SPIR-V (`OpCapability Shader` only), relights occupied voxels with derivative-free CSM + point lights + optional `β ∈ {0, 0.5, 1.0}`, and encodes valid finite `RGB9E5`.
- [ ] `R3`: Surface-cache `ProbeWorld`/`ProbeHybrid` verifies 2Z hits via BOM `popcount`, samples `SamplerCube` directional sky on escape (zero on black sky), matches BOM-DDA ablation, and converges under `1/4` staggered cadence.
- [ ] `R4`: `96³` 1080p `ProbeHybrid` stays `< 26 MiB`; real `bistro` 1080p benchmark records Legacy / `ProbeWorld` / `ProbeHybrid` (ROMA-2Z vs. BOM-DDA) per-pass GPU timings; Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression` (`163/163`) all pass under Fatal VVL.

## Rollback Plan

Revert the PR commit(s): `DiffuseGiMode::Legacy` stays default with zero CPU/GPU allocation, Cornell Wave 2/3 paths remain untouched, all new shaders/buffers are strictly additive, and no asset/schema/golden is altered.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all applicable unit, Fatal-VVL GPU, Android cross-compile, image regression, and Bistro benchmark checks apply.
