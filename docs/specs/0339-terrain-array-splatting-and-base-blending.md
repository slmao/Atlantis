# Spec 0339: Terrain System Upgrade — 8-Layer `Texture2DArray` Splatting, Anti-Tiling, Slope Triplanar & Mesh-to-Terrain Base Blending

- **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao | **Created:** 2026-12-27
- **Plan:** [Plan 0339](../plans/0339-terrain-array-splatting-and-base-blending.md) | **ADR:** [ADR 0373](../adr/0373-texture2darray-8-layer-terrain-and-deferred-base-blend.md) (`Accepted`)

## Summary

Upgrades Atlantis terrain ([Spec 0320](0320-terrain-multilayer-splatting-and-height-blend.md)) with: (1) native `Texture2DArray` support across RHI, Vulkan Backend, `.atex` v6, and `atlantis_asset_cooker` (BC7/ASTC 4×4 + full mip chains, zero atlas seam bleed); (2) additive 8-layer `MaterialKind::PbrTerrainSplatArray` with height-based blending, dual-scale anti-tiling, and steep-slope triplanar projection; and (3) opt-in Deferred G-Buffer mesh-to-terrain base blending (`TerrainBaseBlend`) + C ABI `v1.29` / C# SDK bindings and spline-blending helpers.

## Goals / Non-Goals

- **Goals:** Support up to 8 seamless mipmapped PBR terrain layers in `Texture2DArray` (enabling biome + spline road/shoulder/apron/riverbank blending with zero atlas bleed and lower VRAM than 4K atlases); eliminate flat-plain repetition (anti-tiling) and riverbank stretching (steep-slope triplanar); ground rocks, abutments, walls, and tree bases smoothly into terrain via a zero-extra-RT pre-resolve G-Buffer blend; keep 4-layer `PbrTerrainSplat` (v15/v16), C ABI `v1.15`–`v1.28`, and all 169 goldens bit-identical.
- **Non-Goals:** Runtime GPU terrain tessellation/clipmaps; virtual texturing; Forward-path mesh-to-terrain base blending; runtime heightmap sculpting.

## Requirements

- **R1 — Native `Texture2DArray` (RHI & Vulkan Backend):**
  - Add `SampledTextureDimension::Texture2DArray` and `std::uint32_t arrayLayerCount = 1` (`1..64`) on `SampledTextureCreateParams` and `SampledTexture::arrayLayerCount()`.
  - `VulkanDevice::createSampledTexture()` creates `VK_IMAGE_TYPE_2D` with `arrayLayers`, `VK_IMAGE_VIEW_TYPE_2D_ARRAY`, `subresourceRange.layerCount = arrayLayers`, and checks `maxArrayLayers`; `VulkanCommandList::transitionResource()` uses `arrayLayerCount()`. `copyBufferToTexture()` already routes `region.arrayLayer`.
- **R2 — `.atex` v6 Array Artifacts & Cooker (`AssetSystem`, `asset_cooker`):**
  - Add `kArrayTextureArtifactSchemaVersion = 6` (`44 B` header appending `uint32_t array_layers`, slices stored contiguously `[slice 0 full mip chain][slice 1 full mip chain]...`) and metadata v5 (`array_layers` field), supporting `Rgba8`, `Bc7`, and `Astc4x4`. v3/v4/v5 decoders stay untouched.
  - Add `atlantis_asset_cooker cook-texture-array --inputs <p0,p1,...>` reusing [Spec 0329](0329-platform-texture-compression-bc7-astc-and-mipmaps.md) sRGB/normal mipmap generation and BC7/ASTC 4×4 compression per slice. Reject mismatched slice dimensions.
- **R3 — 8-Layer `PbrTerrainSplatArray` Material & Shaders:**
  - Add `MaterialKind::PbrTerrainSplatArray` (source schema v17, artifact v16, `MaterialPushConstantLayout::PbrTerrainSplatArray`), keeping 4-layer `PbrTerrainSplat` untouched.
  - Bindings (within existing `kIsolatedSamplersPerSet = 9`): Deferred G-Buffer (`deferred/terrain_splat_array`, 6 samplers: `weight0@1`, `weight1@2`, `macroTint@3`, `albedoHeightArray@4`, `normalArray@5`, `armArray@6`); Forward/Planar IBL (`pbr_terrain_splat_array_ibl`, 9 samplers); Forward DirectLit (`pbr_terrain_splat_array_direct_lit`, 7 samplers).
  - `128 B` `TerrainSplatArrayPushConstants`: `objectToWorld` (`64 B`), `uint4 layerTilingHalfPacked` (`16 B`, 8× `float16` tilings), `splatParams` (`16 B`), `terrainFeatures` (`16 B`: `antiTileStrength`, `slopeTriplanarStrength`, `slopeTriplanarThreshold`, `slopeLayerIndex`), `pbrFactors` (`16 B`: `metallic`, `roughness`, `tilingMode`, `layerCount`).
  - Shader (`shaders/common/terrain_splat_array.slang`): evaluates derivatives once in uniform control flow, weight-culls `<= 1e-4`, performs boundary-safe 8-layer height blending, optional dual-scale rotated anti-tiling (`antiTileStrength > 0`), and automatic steep-slope triplanar projection of `slopeLayerIndex` (`nGeo.y < slopeTriplanarThreshold`).
  - Tag terrain G-Buffer pixels with bit 3 (`materialClass + 8.0f`) in `records[2].a`; mask `uint(materialClass + 0.5) & 7u` in `records.slang` (`baseDeferredMaterialClass` / `isDeferredFoliageClass`) so existing lighting/AO/GI/foliage classes (`0..7`) remain orthogonal and unchanged.
- **R4 — Deferred Mesh-to-Terrain Base Blending (`TerrainBaseBlend`):**
  - Add optional pre-resolve fullscreen pass (`shaders/deferred_opaque_probe/terrain_base_blend.slang`) writing in-place to `records[0]` via `AttachmentLoad::Load` + `ColorBlendMode::AlphaBlend` (`0 B` extra RT, `0` passes when disabled).
  - Reads `depthImage@1`, `payloadImage@2`, `shadingImage@3`, `terrainHeightMap@4` (`Rgba8Unorm`: RG=16-bit normalized height in `[minY, maxY]`, A=blend mask), `terrainAlbedoMap@5` (`Rgba8Srgb`).
  - Discards sky, terrain pixels (`(cls & 8u) != 0`), undersides (`N.y`), and fragments outside `[terrainY - 0.25, terrainY + blendHeightMeters]`; blends mesh `baseColor` toward underlying terrain color with organic world-space dirt/moss breakup noise and subtle contact darkening before lighting, shadows, GTAO, GI, and Spec 0335 shoreline wetness.
- **R5 — Runtime `TerrainBlendHost`, C ABI `v1.29` & C# SDK:**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 29u`; add `AtlantisTerrainBaseBlendV1`, `atlantis_rt_set_terrain_base_blend`, and `atlantis_rt_clear_terrain_base_blend` (`v1.15`–`v1.28` untouched). `TerrainBlendHost` uploads height/albedo maps once on registration (`0 B` steady-state per-frame alloc) and feeds `Renderer::drawFrame()`.
  - Add `ITerrainBlendView` on `IGameContext.TerrainBlend` plus pure-managed `TerrainSplineUtility` (smooth Catmull-Rom spline distance/width/feathering helper for painting roads, shoulders, and riverbanks into 8-layer weight maps and base-blend maps).

## Architectural Impact

Adds `SampledTextureDimension::Texture2DArray` in RHI/Vulkan, `.atex` v6 array format in AssetSystem/Cooker, additive `MaterialKind::PbrTerrainSplatArray`, optional in-place `TerrainBaseBlend` G-Buffer pass in Renderer, and C ABI `v1.29` / C# SDK surface. Rationale in [ADR 0373](../adr/0373-texture2darray-8-layer-terrain-and-deferred-base-blend.md).

## Verification & Risks

- **Tests:** `.atex` v6 + material v17/v16 unit tests; Vulkan `Texture2DArray` + `PbrTerrainSplatArray` (8-layer height/anti-tile/triplanar) + `TerrainBaseBlend` fatal-VVL GPU tests; all 169 goldens unchanged; CAPI C11 `v1.29` + C# SDK tests; live Tidefront V0.10 upgrade (VVL + RenderDoc + visual screenshots).
- **Risks:** `pbr_terrain_splat_array_ibl` hits the exact `kIsolatedSamplersPerSet = 9` ceiling (mitigated: no extra bindings needed; verified in GPU test); steep triplanar adds 2 extra texture fetches only on steep slope fragments (`nGeo.y < threshold`).
