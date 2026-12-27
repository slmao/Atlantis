# Plan 0339: Terrain System Upgrade — 8-Layer `Texture2DArray` Splatting, Anti-Tiling, Slope Triplanar & Mesh-to-Terrain Base Blending

- **Spec:** [Spec 0339](../specs/0339-terrain-array-splatting-and-base-blending.md) | **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao

## Objective

Ship Spec 0339 (`Texture2DArray` + `.atex` v6 + cooker, 8-layer `PbrTerrainSplatArray` with anti-tiling & steep-slope triplanar, opt-in Deferred `TerrainBaseBlend`, C ABI `v1.29` + C# SDK) with clean fatal-VVL tests and live Tidefront V0.10 terrain/road/base-blend upgrade.

## Milestones

1. **RHI & Vulkan `Texture2DArray` (R1):** Add `SampledTextureDimension::Texture2DArray` + `arrayLayerCount` in `rhi/{types.h,sampled_texture.h}`, `vulkan_backend/{vulkan_device.cpp,vulkan_sampled_texture.{h,cpp},vulkan_command_list.cpp}` + unit/GPU tests.
2. **Asset System & Cooker `.atex` v6 + Material v17/v16 (R2, R3):** Add `.atex` v6 array encode/decode, metadata v5, `cook-texture-array` in `asset_cooker`, and `MaterialKind::PbrTerrainSplatArray` in `material_{types,source,artifact,metadata,cook}` + unit tests.
3. **Shaders & Renderer (R3, R4):** Add `common/terrain_splat_array.slang`, `pbr_terrain_splat_array/pbr_terrain_splat_array.slang`, `deferred_opaque_probe/{terrain_splat_array,terrain_base_blend}.slang`, bit-3 terrain tag in `terrain_splat`/`resolve.slang`; wire `MaterialPushConstantLayout::PbrTerrainSplatArray` and optional `TerrainBaseBlendInput` pass (`AttachmentLoad::Load` + `AlphaBlend`) in `renderer/` + `scene_render_pipeline`.
4. **Runtime, C ABI `v1.29` & C# SDK (R3, R5):** Realize `.atex` v6 arrays & `PbrTerrainSplatArray` in `material_realization.cpp` + `scene_load.cpp`; add `TerrainBlendHost`, C ABI `v1.29` (`AtlantisTerrainBaseBlendV1`), and C# SDK `ITerrainBlendView` + `TerrainSplineUtility`.
5. **Verification & Tidefront V0.10 Integration:** Run all unit, fatal-VVL GPU, 169 golden, C11/C#, and docs-hygiene checks; upgrade Tidefront terrain/roads (`bind_estuary.py` + `EstuaryModule.cs`) to 8-layer `Texture2DArray` + `TerrainBaseBlend` and verify live VVL, RenderDoc, and screenshots.

## Files Touched (expected)

- `src/rhi/include/atlantis/rhi/{types.h,sampled_texture.h}`
- `src/vulkan_backend/src/{vulkan_device.cpp,vulkan_sampled_texture.{h,cpp},vulkan_command_list.cpp}`
- `src/asset_system/{include/atlantis/asset_system,src}/{texture_artifact,texture_metadata,texture_cook,material_types,material_source,material_artifact,material_metadata,material_cook}.*`
- `src/tools/asset_cooker/src/{cook_command,main}.*`
- `shaders/{CMakeLists.txt,common/terrain_splat_array.slang,pbr_terrain_splat_array/pbr_terrain_splat_array.slang,deferred_opaque_probe/{terrain_splat_array,terrain_base_blend,resolve}.slang}`
- `src/renderer/{include/atlantis/renderer,src}/{material,deferred_frame,renderer,scene_render_pipeline,view_effects}.*`
- `src/runtime/{include/atlantis/runtime,src}/{material_realization,scene_load,terrain_blend_host,runtime_application}.*`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{TerrainBlendTypes.cs,TerrainSplineUtility.cs,GameHost.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{asset_system,vulkan_backend,renderer,runtime,tools,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 → M5 (RHI array primitive → cooked assets & material schema → shaders & Deferred passes → Runtime/CAPI/C# → verification & Tidefront).

## Verification Checklist

- [x] `spirv-val` clean for all new/modified terrain array, base-blend, and resolve shaders.
- [x] Unit tests: `.atex` v6 array (RGBA8/BC7/ASTC), `cook-texture-array`, `PbrTerrainSplatArray` source/artifact/cook, `TerrainBlendHost`, C11 `v1.29`, C# `TerrainSplineUtility` + `0 B` steady-state alloc.
- [x] Fatal-VVL GPU tests: `Texture2DArray` upload & sampling, 8-layer `PbrTerrainSplatArray` (height blend, anti-tiling, steep-slope triplanar, Deferred + Planar IBL), `TerrainBaseBlend` mesh grounding (skipping terrain & undersides).
- [x] All 169 `atlantis_image_regression_gpu_tests` unchanged; Linux CI docs-hygiene link check clean.
- [x] Live Tidefront V0.10 8-layer terrain + spline roads + base blending verified with Fatal VVL (`0` errors), RenderDoc, and screenshots.

## Rollback & DoD

Revert cleanly (all new kinds/formats/passes are strictly additive; legacy v15/v16 terrain and `v1.15`–`v1.28` ABI unchanged). Follows [definition-of-done.md](../process/definition-of-done.md).
