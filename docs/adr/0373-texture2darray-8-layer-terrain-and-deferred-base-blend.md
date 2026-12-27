# ADR 0373: Native `Texture2DArray` 8-Layer Terrain and In-Place Deferred Base Blending

- **Status:** Accepted | **Date:** 2026-12-27 | **Deciders:** slmao | **Spec:** [Spec 0339](../specs/0339-terrain-array-splatting-and-base-blending.md)

## Context

4-layer `2×2` packed-atlas terrain ([Spec 0320](../specs/0320-terrain-multilayer-splatting-and-height-blend.md)) cannot cleanly represent 6–8 distinct battlefield surfaces (meadow, forest floor, farmland, dirt track, gravel shoulder, asphalt, concrete apron, riverbank silt/rock), requires software UV/mip clamping that sacrifices lower mips and anisotropic filtering, and leaves hard geometric seams where rocks, abutments, quay walls, and buildings meet terrain.

## Decision

1. **Native `Texture2DArray` + `.atex` v6 over `4×2` packed atlases:** Add `SampledTextureDimension::Texture2DArray` (`VK_IMAGE_VIEW_TYPE_2D_ARRAY`) and `.atex` v6 (`array_layers`) with per-slice BC7/ASTC 4×4 + full mip chains. Hardware `Repeat` + mipmapping eliminates atlas seam bleed and cuts VRAM (~2.7 MB for 8× 512² BC7 slices vs 21.4 MB for one 4K atlas).
2. **Additive `PbrTerrainSplatArray` with `float16`-packed `128 B` push constants:** Keep legacy 4-layer `PbrTerrainSplat` untouched; add `PbrTerrainSplatArray` fitting `8` layer tilings into `uint4` (`8× f16`) inside Vulkan's `128 B` push-constant floor and fitting all Deferred (6) and Forward IBL (9) bindings inside existing `kIsolatedSamplersPerSet = 9`.
3. **In-place pre-resolve `TerrainBaseBlend` pass on `records[0]`:** Tag terrain pixels in `records[2].a` bit 3 (`+8.0f`, masked `& 7u` in `records.slang` alongside foliage classes `5..7`) and run an opt-in fullscreen pass between `OpaqueProbe` and `DeferredResolve` using `AttachmentLoad::Load` + `AlphaBlend` (`0 B` extra RT, `0` passes when off) so blended mesh bases receive full shadows, GTAO, GI, contact shadows, and Spec 0335 shoreline wetness.
4. **Additive C ABI `v1.29` (`TerrainBlendHost`):** Upload world height (`RG16`-packed `Rgba8Unorm`) + ground albedo (`Rgba8Srgb`) once on registration (`0 B` per-frame allocation) with no new RHI formats.

## Consequences

- **Pros:** Reusable `Texture2DArray` engine primitive; seamless 8-layer PBR terrain with anti-tiling and steep-slope triplanar; universal zero-asset-edit mesh-to-terrain grounding across all opaque props/structures; zero descriptor-pool limit or legacy regressions.
- **Trade-offs:** Forward IBL terrain array sits at the 9-sampler cap; `TerrainBaseBlend` covers Deferred mode only and blends albedo/contact darkening (not G-Buffer normals, avoiding dual-attachment read-modify-write).

## Alternatives Considered

- **`4×2` packed 2D atlas:** Rejected — halves texel resolution, worsens mip clamping/bleed, and blocks hardware Repeat/anisotropy.
- **Sampling terrain maps inside `resolve.slang`:** Rejected — `resolve.slang` already reaches `128 B` push constants and 9 samplers; a dedicated opt-in pre-resolve pass keeps `resolve.slang` lean and zero-cost when disabled.
- **Per-mesh vertex-color terrain skirts:** Rejected — requires re-authoring hundreds of glTF assets and fails on dynamic/arbitrary placements.
