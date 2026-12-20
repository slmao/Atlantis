# Spec 0265 — Real-Scene Local ROMA Voxelization, Compact Surface Cache, and Bistro GI

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Approval:** Approved (slmao, 2026-12-21; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0265](../plans/0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md)
- **Related ADR(s):** [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Implement Wave 4 of Atlantis's real-time diffuse GI pipeline on Windows Deferred: static scene triangle voxelization (`96³` non-cubic local volume) into a compact `popcount`-indexed surface cache (`<= 131,072` occupied voxels), GPU compute direct/shadowed surface relighting (`light_surfaces.comp.slang` with derivative-free CSM + point lights + optional multi-bounce `β`), real `SamplerCube` directional sky escape, and end-to-end `RuntimeApplication` integration for `bistro` / `bistro-unity` and general scenes — staying strictly inside `kDeferredGiBudget = 26 MiB` and delivering an empirical **GPU ROMA-2Z vs. BOM-DDA** timing & quality evaluation.

## Motivation / Problem Statement

Waves 2–3 ([Spec 0260](0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md), [Spec 0263](0263-screen-probe-hybrid-diffuse-gi.md)) validated `ProbeWorld` and `ProbeHybrid` on an analytical Cornell Box. Running `--diffuse-gi probe-world|probe-hybrid` on real scenes (`bistro`, `bistro-unity`, `integrated_showcase_demo`) currently leaves probes inactive because no scene geometry or direct surface radiance is uploaded. Wave 4 supplies the real-scene voxelization, compact surface cache, and compute relighting path required to run and benchmark real-scene diffuse GI inside the `26 MiB` budget.

## Goals

- Support non-cubic local volumes (`float3 volumeHalfExtents`, default `12×6×12 m` @ `96³` with `16×8×16 = 2,048` World Probes on large scenes) while keeping Cornell `128³` cube behavior unchanged.
- Build a deterministic CPU static-mesh voxelizer in `src/runtime/` (invoked **only** when `diffuseGiMode != Legacy`, independent of `retainPickGeometry`) producing `bomWords`, `columnOffsets`, `SurfaceVoxelStaticGpu` (`16 B`), and air-relocated `WorldProbeSlotGpu[]` with clean overflow handling (`probe-gi-surface-overflow` / `64³` fallback).
- Implement `shaders/diffuse_gi/light_surfaces.comp.slang` (derivative-free directional CSM + point lights + optional `WorldPrev` multi-bounce `β ∈ [0, 1]`, default `0.0`) writing `RGB9E5` linear exitant radiance.
- Extend `world_probe_update` and `screen_probe_update` with `WORLD_PROBE_SURFACE_CACHE=1` variants performing 2Z source-voxel verification, `popcount` surface lookup, `SamplerCube` directional sky escape, `1/4` staggered World Probe rotation, and a 1-bit **BOM-DDA vs. ROMA-2Z** ablation switch.
- Wire automatic upload + per-frame relighting in `RuntimeApplication` / `SceneRenderPipeline` / `Renderer`, and benchmark `bistro` (1080p GPU pass breakdown: Legacy vs. SSGI vs. `ProbeWorld` vs. `ProbeHybrid` ROMA-2Z vs. BOM-DDA) under Fatal VVL.

## Non-Goals

- Scrolling local volumes, coarse/fine two-cascade GI, dynamic mesh re-voxelization, or far-field directional radiance cache (Wave 5).
- Option B `DeferredResolve` merge or raising `kDeferredGiBudget` above `26 MiB`.
- Forward/Android GI, blended (`AlphaMode::Blend`) geometry voxelization, or modifying any committed golden/baseline.

## Requirements

### Functional

- **R1 (Non-Cubic Volume & CPU Static Scene Voxelizer).**
  - Extend `WorldProbeGridConfig` & `RomaRotatePush` (`32 B`) with `volumeHalfExtents[3]`.
  - Add `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` converting opaque/alpha-masked static scene triangles + material reflectance/emissive (`baseColorFactor` × lowest-mip `Rgba8`/1×1-BC7 linear albedo, pure metals `metallic > 0.95` zeroed) into `bomWords`, `columnOffsets`, `SurfaceVoxelStaticGpu` (`16 B`, `static_assert`), air-relocated `WorldProbeSlotGpu[]`, and box-projected 16-axis `RomaAxisGpu[]`.
  - Executes only when `diffuseGiMode != DiffuseGiMode::Legacy` (`0 ms`, `0 B` on `Legacy`); rejects cleanly (`probe-gi-surface-overflow`) or retries at `64³` if occupied voxels exceed `maxSurfaceRecords` (`131,072`) without truncating holes.

- **R2 (`light_surfaces.comp.slang` & Pure 32-bit `RGB9E5`).**
  - Add pure 32-bit `uint` `packRgb9e5`/`unpackRgb9e5` helpers in `roma_common.slang` (zero `Int16`/`Float16` SPIR-V capabilities).
  - Add derivative-free `computeShadowFactorNoDeriv()` in `shaders/common/directional_shadow.slang` reusing `CameraUniform` 4-cascade CSM + `shadowMapSampler`.
  - Add `shaders/diffuse_gi/light_surfaces.comp.slang` evaluating directional CSM + unculled `camera.pointLights[]` (+ `pointShadowVisibility`) + optional `β·(albedo/π)·EworldPrev` (`β = 0.0` default) into `RWStructuredBuffer<uint>` `surfaceLitRadiance[]` (`4 B/voxel`).

- **R3 (Surface-Cache Probe Tracing, Directional Sky Escape & BOM-DDA Ablation).**
  - Register `WORLD_PROBE_SURFACE_CACHE=1` compute variants (`diffuse_gi/world_probe_update_scene`, `diffuse_gi/screen_probe_update_scene`) reading `bomWords`, `columnOffsets`, `surfaceStatic`, `surfaceLitRadiance`, and `SamplerCube skyEnvCube` (`prefilteredEnvironment` mip 0 or `1×1` black fallback).
  - Verify ROMA-2Z hits front-to-back against BOM voxels, sample directional sky on `kTraceEscape` (zero when `blackSkyBackground` or no environment), reject back-facing hits cleanly, and support `traceMode` (`0 = ROMA-2Z`, `1 = BOM-DDA`) + `updateStride` (`1` warmup / `4` steady-state) in `WorldProbeParams`.

- **R4 (Renderer & Runtime End-to-End Integration + Budget).**
  - Extend `ProbeWorldGiResources` with optional scene surface-cache buffers (`columnOffsets`, `surfaceStatic`, `surfaceLitRadiance`, `1×1` fallback black cubemap) and `lightSurfacesPipeline`, allocated only for surface-cache scenes inside `kDeferredGiBudget = 26 MiB` (`~23.15 MiB` @ 1080p `96³` `ProbeHybrid`).
  - Wire `light_surfaces` RenderGraph pass before `world_probe_update` / `screen_probe_update` in `renderer.cpp`, and connect `RuntimeApplication` scene load/reload so `--render-path deferred --diffuse-gi probe-world|probe-hybrid` produces live real-scene GI on `bistro`, `bistro-unity`, and showcase scenes.

### Non-functional

- **Correctness & Stability:** Pure `OpCapability Shader` SPIR-V (`0` `Int16`/`Float16`); `0` NaN/Inf across single-bounce (`β = 0`), multi-bounce (`β = 0.5, 1.0`), light-off, and sky-on/off scenes; GPU BOM-DDA and ROMA-2Z agree on synthetic/real geometry; `Legacy` & Cornell Wave 2/3 paths unchanged.
- **Budgets & Compatibility:** 1080p `96³` `ProbeHybrid` fits inside `kDeferredGiBudget = 26 MiB`; manifest stays within `uniqueCompute <= 7`, `uniqueVertex <= 54`, `uniqueVertex+Fragment <= 211`, `android == 56`; Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression` (`163/163`) all pass.

## Proposed Design

- **Shaders (`shaders/common/directional_shadow.slang`, `shaders/diffuse_gi/`):**
  - `roma_common.slang`: `SurfaceVoxelStaticGpu` (`16 B`), `packRgb9e5`/`unpackRgb9e5`, `evaluateWorldProbeIrradiance()` shared helper, `RomaRotatePush` (`32 B` with `volumeHalfExtents`), `WorldProbeParams` surface-cache/traceMode/beta fields.
  - `roma_rotate.comp.slang` & `roma_trace.slang`: non-cubic `float3 halfExtents` support + `traceBomDda()` + `evaluateSurfaceCacheHit()`.
  - `light_surfaces.comp.slang` + `#if WORLD_PROBE_SURFACE_CACHE` branches in `world_probe_update.comp.slang` and `screen_probe_update.comp.slang`.
- **Renderer (`src/renderer/`):**
  - `diffuse_gi.{h,cpp}`, `deferred_frame.cpp`, `scene_render_pipeline.{h,cpp}`, `renderer.cpp`: surface-cache buffer allocation/upload, `light_surfaces` compute pass, `SamplerCube` sky binding, and `1/4` staggered cadence.
- **Runtime (`src/runtime/`):**
  - `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` + `scene_load.{h,cpp}` / `runtime_application.{h,cpp}`: build static local volume & upload to `SceneRenderPipeline` when `diffuseGiMode_ != Legacy` (rebuilt cleanly on scene reload).

## Architectural Impact

Adds Runtime-side CPU static voxelization, `20 B/voxel` `popcount`-indexed GPU surface cache, `light_surfaces.comp.slang`, directional sky cubemap escape, BOM-DDA ablation, and `uniqueCompute <= 7`. Recorded in [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md). Zero RHI/Vulkan/RenderGraph API changes.

## Alternatives Considered

See [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md).

## Testing & Verification Plan

- **CPU tests:** `atlantis_shader_system_tests` (`uniqueCompute <= 7`, `android == 56`), `atlantis_renderer_tests` (`SurfaceVoxelStaticGpu` `16 B`, `96³` 1080p `ProbeHybrid < 26 MiB`, `module_boundary_tests`), `atlantis_runtime_tests` (voxelizer SAT overlap, `popcount` index parity, pure-metal exclusion, double-sided conflict flags, overflow refusal, 1×1 BC7/RGBA8 decode).
- **Fatal-VVL GPU tests (`tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`):**
  1. Box-projected `96³` non-cubic ROMA-2Z + `popcount` surface lookup + `light_surfaces.comp.slang` directional CSM & point-light relighting (including off-screen red wall color bleed without analytical rects!).
  2. Real `SamplerCube` directional sky escape vs. black-sky zero baseline; multi-bounce `β ∈ {0.0, 0.5, 1.0}` monotonicity, stability, and light-off decay (`0` NaN/Inf).
  3. GPU **ROMA-2Z vs. BOM-DDA** parity & `1/4` staggered rotation convergence + `probe-gi-surface-overflow` & `26 MiB` budget enforcement under Fatal VVL.
- **Real-scene Bistro verification & ROMA vs. DDA benchmark:**
  - Run `atlantis_runtime` (`build-prof`, 1080p) on `bistro` (`Legacy` vs. `ProbeWorld` vs. `ProbeHybrid` ROMA-2Z vs. BOM-DDA) and `bistro-unity` (`unity_interior` V04/V05 & `unity_exterior` V01–V03), recording per-pass GPU timings (`roma_rotate`, `light_surfaces`, `world_probe_update`, `screen_probe_update`, `world_probe_compose`), VRAM committed bytes, and coverage metrics.
- **Regression gates:** Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, `tests/image_regression -L gpu` (`163/163`, `0` pixel diffs).

## Risks & Open Questions

- **Q1 (Local volume sizing & placement on large scenes):** Default to `12×6×12 m` @ `96³` (`16×8×16 = 2,048` World Probes, `<= 131,072` occupied surface records, `~23.15 MiB` @ 1080p `< 26 MiB`) centered on the initial active camera's forward look region (and tightly clamped to scene AABB on small scenes), falling back to `64³` before returning `probe-gi-surface-overflow`? (Recommended: yes.)
- **Q2 (Optional multi-bounce `β` default):** Keep `β = 0.0` (single-bounce) as default in `ProbeWorld` / `ProbeHybrid` and test `β ∈ {0.5, 1.0}` in GPU verification so energy/albedo response matches single-bounce baseline without unreviewed brightening? (Recommended: yes.)

## Out of Scope / Future Work

- Wave 5 (contingent on Wave 4 Bistro benchmark verdict): Option B `DeferredResolve` merge (`-15.82 MiB` for `128³` Bistro), scrolling local volume + dirty ROMA columns, dynamic mesh voxelization, and far-field directional radiance cache.
