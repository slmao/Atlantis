# Plan 0287 — Near→Far Ray Continuation & Dynamic GI Entity/Material Hot-Sync (Wave 9A)

- **Spec:** [Spec 0287](../specs/0287-near-to-far-ray-continuation-and-dynamic-gi-sync.md)
- **ADR:** [ADR 0324](../adr/0324-near-to-far-ray-continuation-and-dynamic-voxel-sync.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Joint Human Review:** Approved (user, 2026-12-23; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 9A: add acyclic Near→Far ray continuation (`0 B` VRAM, `0` new shaders, `0` extra GPU barriers) in `world_probe_update` and `screen_probe_update`, and upgrade `StaticVoxelSceneCache` dynamic sync to handle runtime entity spawn/despawn, active toggles, and material/emissive hot-updates across Near+Far in a single zero-allocation steady-state pass.

## Milestones / Task Breakdown

1. **M1 — Near→Far Ray Continuation Shaders (`0` New Shaders) (R1):**
   - Add `evaluateNearToFarContinuation()` to `shaders/diffuse_gi/roma_common.slang` (analytical Near AABB exit `max(tExit - 0.1, 0.0)`, nearest `8×8` Chebyshev + gentle back-side weight, bilinear `6×6` irradiance at `octEncode(+dir)`, `lerp(skyRad, farIrr / π, farConf)`).
   - Wire into `shaders/diffuse_gi/world_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE`, `kTraceEscape`, gated on `slotOffset == 0u && (params.surfaceCacheInfo.w & 4u) != 0u`, `0` new bindings).
   - Add `[[vk::binding(14, 0)]] StructuredBuffer<WorldProbeSlot> prevWorldSlots;` to `shaders/diffuse_gi/screen_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE`) and wire `evaluateNearToFarContinuation()` on `kTraceEscape` for both primary ROMA rays and the Wave 7B cosine BOM-DDA supplement.
   - Compile and verify pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0` + `spirv-dis`) across all `13/13` GI SPIR-Vs.
2. **M2 — Renderer `b14` Binding & Zero-Barrier RenderGraph Read (R1):**
   - Update `src/renderer/src/diffuse_gi.cpp`: add `binding 14` (`StorageBuffer`) to `screenProbeUpdatePipeline` (`useSurfaceCache` only) and bump `minSsbos` `10U → 11U` for `enableScreenProbe && useSurfaceCache`.
   - Update `src/renderer/src/renderer.cpp`: declare `if (pw.useSurfaceCache) builder.reads(scrPass, prevProbeRes, ComputeShaderRead);` and bind `cmd.bindComputeStorageBuffer(14, input.prevProbeBuffer);` inside `screen_probe_update`.
3. **M3 — Runtime Dynamic Entity Spawn/Despawn & Material/Emissive Hot-Sync (R2):**
   - Add `DynamicVoxelInstanceInput` / `DynamicVoxelSyncResult` and single-pass `syncDynamicVoxelScene()` in `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` (retaining `updateDynamicVoxelInstances()` as a thin compatibility wrapper).
   - Update `src/runtime/src/scene_load.cpp` & `src/runtime/src/runtime_application.{h,cpp}`:
     - Populate `diffuseGiExtraMeshes_` in `ensureCatalogMeshLoaded()` when `diffuseGiMode_ != Legacy && !pickGeometryRetained_` (preserving `pickGeometry_` / `NoGeometry` semantics), and keep `diffuseGiVoxelCache_` alive on empty scenes.
     - Add reusable `diffuseGiTexColorCache_`, `diffuseGiSyncScratch_`, and `diffuseGiSeenScratch_` on `RuntimeApplication` (cleared on scene load/reload/shutdown) so `syncDynamicDiffuseGi()` allocates `0 B` in steady state and updates Near & Far independently on spawn, despawn/`setEntityActive`, transform, mesh swap, alpha-mode flip, or albedo/emissive/metallic edits.
4. **M4 — Unit Tests, Fatal-VVL GPU Sub-check M, Bistro Benchmark & Full Gates (R3):**
   - Extend `tests/runtime/diffuse_gi_voxelizer_tests.cpp` for spawn (including `extraMeshes`), despawn/deactivation, material/emissive hot-update, alpha-mode flip, Near+Far independence, and zero-change steady state.
   - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` (Sub-check M) proving Near `WorldProbe` and `ScreenProbe` escaping rays see a `10–14 m` Far enclosure instead of leaking bright blue `skyEnvCube` (`0` VVL errors, `0` NaN/Inf).
   - Run Bistro 1080p `build-prof` benchmark (`<= +0.10 ms` delta vs. Wave 8 `+1.079 ms`, `15.48 MiB` unchanged) + visual check, Windows Release (`tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, `tests/image_regression -L gpu` `163/163`), Windows Debug (`diffuse_gi`), and Android `arm64-v8a` (`atlantis_runtime_host`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common.slang,world_probe_update.comp.slang,screen_probe_update.comp.slang}`, `shaders/CMakeLists.txt` | `evaluateNearToFarContinuation()` / `evaluateNearToFarContinuationFast()`, Cascade 0 & `ScreenProbe` `kTraceEscape` Far continuation (`b14:ro_ssbo` `prevWorldSlots`) | R1 |
| `src/renderer/src/{diffuse_gi.cpp,renderer.cpp}` | `b14` `prevProbeBuffer` binding (`minSsbos=11U`) & `ComputeShaderRead` on `screen_probe_update` | R1 |
| `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/{diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,scene_load.cpp,runtime_application.cpp}` | Single-pass `syncDynamicVoxelScene()`, `diffuseGiExtraMeshes_`, `diffuseGiTexColorCache_` & zero-alloc scratch buffers | R2 |
| `tests/runtime/diffuse_gi_voxelizer_tests.cpp`, `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` | Dynamic spawn/despawn/material unit tests & Sub-check M Fatal-VVL Near→Far continuation GPU test | R3 |

## Sequencing & Dependencies

`M1 (Shaders)` → `M2 (Renderer b14)` → `M3 (Runtime Dynamic Sync)` → `M4 (Tests, Bistro Benchmark & Full Gates)`. Builds on merged [Spec 0284](../specs/0284-far-field-second-gi-cascade.md).

## Verification Checklist

- [x] `R1`: `evaluateNearToFarContinuation()` (Cascade 0 `world_probe_update_scene`, `0` new bindings, `[loop]` + nearest `6×6` + `v*v` Chebyshev) and `evaluateNearToFarContinuationFast()` (`screen_probe_update_scene` `b14` `prevWorldSlots`, `15 <= kMaxComputeBindings`, `0` extra GPU barriers) wired across primary ROMA and cosine BOM-DDA supplement; `13/13` GI SPIR-Vs (both `build` and `build-prof`) pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`.
- [x] `R2`: Single-pass `syncDynamicVoxelScene()` handles spawn (incl. `diffuseGiExtraMeshes_` isolated from `pickGeometry_` when `!retainPickGeometry`), despawn/`setEntityActive`, transform, mesh/material swap, transparent alpha-mode omission, and albedo/emissive/metallic edits across Near & Far independently with `0` steady-state heap allocations and deterministic `captureImage()` drain.
- [x] `R3`: Runtime `diffuse_gi` unit tests (`10,938` assertions in 5 cases) + Fatal-VVL Sub-check M (`278,862` assertions, `0` VVL errors, `0` NaN/Inf, `WorldProbe` blue sky leak `0.457 → 0.000031` / Far red bounce `5.481`, `ScreenProbe` Far red bounce `3.257`) pass; Bistro 1080p `build-prof` `ProbeHybrid` `gpu_span p50 = 7.733 ms` (`Δ = +1.175 ms`, `+0.096 ms <= +0.10 ms` vs. Wave 8 `+1.079 ms`, `ProbeWorld Δ = +0.678 ms`, `gi_bytes = 15.48 MiB`, `+0 B` VRAM) + Bistro street visual diff clean; Windows Release (`tests/renderer` `80/80`, `tests/vulkan_backend -L gpu` `66/66`, `tests/runtime` `620/620`, `tests/image_regression -L gpu` `163/163`), Windows Debug (`diffuse_gi` renderer/runtime/GPU), and Android `arm64-v8a` (`atlantis_runtime_host`) all pass.

## Rollback Plan

Revert the PR commit(s): `Legacy`, small scenes, RHI, Vulkan Backend, RenderGraph, C ABI, shader counts, and `163/163` goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
