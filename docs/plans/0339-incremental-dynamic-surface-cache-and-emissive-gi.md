# Plan 0339: Local Dynamic Occlusion & Dynamic Emissive Incremental Surface Cache (Wave 15A)

- **Spec:** [Spec 0339](../specs/0339-incremental-dynamic-surface-cache-and-emissive-gi.md)
- **ADR:** [ADR 0373](../adr/0373-dirty-column-incremental-voxelization-inframe-upload-and-emissive-override.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-27; joint Spec 0339 + ADR 0373 + Plan 0339 sign-off authorizing implementation through verification and review-ready PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement dirty-column incremental Near voxelization, zero-`waitIdle()` in-frame RenderGraph Surface Cache uploads with dirty-AABB `roma_rotate` culling, and per-entity runtime dynamic emissive overrides across Renderer, Runtime, C ABI `v1.29`, and `Atlantis.Engine` (`+0` new shaders, `+0 B` static VRAM).

## Milestones / Task Breakdown

1. **M1 — Dirty-AABB `roma_rotate`, In-Frame RenderGraph Upload & `DrawItem` Emissive Override (Spec R2, R3; ADR D2, D3):**
   - Extend `RomaRotatePush` (`64 B`) in `shaders/diffuse_gi/roma_common.slang` and `src/renderer/include/atlantis/renderer/diffuse_gi.h`; add segment-vs-AABB slab culling (`flags bit 1`) in `shaders/diffuse_gi/roma_rotate.comp.slang`.
   - Extend `SceneSurfaceCacheUpload` with `SurfaceCacheUpdateKind`, `dirtyWorldMin/Max`, `dirtyRecordOffset`, `dirtyRecordCount`.
   - Add lazy `nearStagingBuffer`, `PendingNearUpload`, and `stageInFrameNearUpload()` in `ProbeWorldGiResources` (`src/renderer/src/diffuse_gi.cpp`), wired from `src/renderer/src/scene_render_pipeline.cpp` into `Renderer::drawFrame()` (`src/renderer/src/renderer.cpp`) as a RenderGraph transfer pass before `roma_rotate` and `light_surfaces`.
   - Add `emissiveOverride` / `hasEmissiveOverride` to `src/renderer/include/atlantis/renderer/draw_item.h` and consume it in PBR push-constant paths in `src/renderer/src/renderer.cpp`.
2. **M2 — CPU Dirty-Column Incremental Near Voxelizer & Scroller State (Spec R1; ADR D1):**
   - Extend `DynamicVoxelSyncResult` in `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}` with `nearGeometryDirty`, `nearMaterialDirty`, `farGeometryDirty`, `farMaterialDirty`, and `nearDirtyMin/Max`; ingest `emissiveTexture` representative linear color when present.
   - Implement `IncrementalNearVoxelState` and `updateIncrementalNearVoxelScene()` (`MaterialOnly` and `IncrementalGeometry` fast paths + `Full` fallback) in `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}`.
   - Retain `IncrementalNearVoxelState` in `AsyncDiffuseGiScroller` (`src/runtime/src/diffuse_gi_scroller.{h,cpp}`), coalescing dirty flags and unioned dirty AABBs across queued `CascadeRequest`s.
3. **M3 — Runtime Emissive Overrides, C ABI `v1.29` & `Atlantis.Engine` (Spec R3; ADR D3):**
   - Add `entityEmissiveOverrides_` + `setEntityEmissive()` / `entityEmissive()` in `src/runtime/include/atlantis/runtime/runtime_application.h` and `src/runtime/src/runtime_application.cpp`, forwarding overrides to `drawItems` and `syncDynamicDiffuseGi()` and clearing on entity destroy/scene reload.
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `29u` and implement `atlantis_rt_{set,get}_entity_emissive` in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` and `src/runtime/capi/src/runtime_capi.cpp`.
   - Add `SetEntityEmissive(EntityGuid, Vec3?)` to `IWorldHandle` / `NativeMethods.cs` / `NativeRuntimeBridge.cs` in `src/csharp/Atlantis.Engine/` with selective ABI `>= 1.29` gating.
4. **M4 — Tests, Verification Gates & Zero-Regression Benchmark (Spec R4):**
   - Add CPU voxelizer parity & incremental speedup tests, GPU dirty-AABB `roma_rotate` bit-parity + in-frame dynamic occluder & emissive-flip convergence tests (Release + Debug Fatal-VVL), C11 `v1.29` header & live C ABI emissive GI tests, `project_model` version update, and `Atlantis.Engine.Tests` C# tests.
   - Run all Release, Debug Fatal-VVL, SPIR-V 1.0 purity, Android `arm64-v8a` Clang `-Werror`, docs hygiene, and `build-prof` Bistro `1920×1080` zero-regression checks.

## Files / Modules Touched (expected)

- **Shaders (`+0` new manifest entries):**
  - `shaders/diffuse_gi/roma_common.slang`
  - `shaders/diffuse_gi/roma_rotate.comp.slang`
- **Renderer:**
  - `src/renderer/include/atlantis/renderer/draw_item.h`
  - `src/renderer/include/atlantis/renderer/diffuse_gi.h`
  - `src/renderer/src/diffuse_gi.cpp`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/renderer.cpp`
- **Runtime & C ABI:**
  - `src/runtime/src/diffuse_gi_voxelizer.h`, `src/runtime/src/diffuse_gi_voxelizer.cpp`
  - `src/runtime/src/diffuse_gi_scroller.h`, `src/runtime/src/diffuse_gi_scroller.cpp`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **C# SDK (`Atlantis.Engine`):**
  - `src/csharp/Atlantis.Engine/WorldHandle.cs` (or `IWorldHandle` definition file)
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Tests:**
  - `tests/runtime/diffuse_gi_voxelizer_tests.cpp` (or existing runtime voxelizer test file)
  - `tests/vulkan_backend/diffuse_gi_gpu_tests.cpp` (or `specular_gi_gpu_tests.cpp`)
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/tools/project_model/project_model_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`

## Sequencing & Dependencies

`M1` (Renderer + `roma_rotate` + in-frame upload + `DrawItem` override) → `M2` (CPU incremental voxelizer + scroller) → `M3` (Runtime + C ABI `v1.29` + `Atlantis.Engine`) → `M4` (full verification & Bistro benchmark).

## Verification Checklist

- [ ] Unit tests: incremental `MaterialOnly` & `IncrementalGeometry` bit-exact parity vs full `recenterVoxelScene()`, dirty AABB clamping, `> 50%` fallback, `capi_header_c11_test` (`v1.29`), `project_model_tests`, `Atlantis.Engine.Tests`, `check_csharp_rules.cmake`.
- [ ] Shader manifest & SPIR-V 1.0 purity: `shader_system` (`uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`), `spirv-val --target-env vulkan1.0` on `diffuse_gi_roma_rotate.comp.spv`.
- [ ] GPU & Debug Fatal-VVL tests: dirty-AABB `roma_rotate` bit-parity, zero-`waitIdle()` dynamic occluder & emissive-flip GI convergence (`<= 6` frames), `vulkan_backend -L gpu`, `runtime_capi` (`v1.29` live emissive GI + PNG capture), `0` VVL errors.
- [ ] Image regression tests: `image_regression -L gpu` (`169/169` pass).
- [ ] Cross-platform & Docs hygiene: Android `arm64-v8a` Clang `-Werror` clean on all touched TUs; `git diff --check`, LF-only, all relative Markdown links valid.
- [ ] Performance & VRAM gate: `build-prof` Bistro `1920×1080` confirms `+0 B` static VRAM delta and `<= +0.05 ms` `gpu_span p50` delta across GI tiers.

## Rollback Plan

Revert the PR commit(s) cleanly: no scene/asset schema, shader manifest budget, or `atlantis.remote/1` wire format changes exist, and pre-existing v1.28 C ABI callers revert transparently.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
