# ADR 0354: Packed 2×2 Layer Atlases & `MaterialKind::PbrTerrainSplat` for Multi-Layer Terrain Splatting

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human Maintainer
- **Acceptance:** Human maintainer joint sign-off (2026-12-27); `feat/0313-0315-terrain-water-contact-shadows`
- **Related Spec:** [Spec 0320](../specs/0320-terrain-multilayer-splatting-and-height-blend.md)

## Context

Large outdoor scenes in Atlantis need multi-layer high-frequency terrain rendering (4 PBR layers with Albedo, Height, Normal, and ARM maps plus a terrain-wide splat weight map and macro tint/AO map) with height-based blending. However:

1. Atlantis's Vulkan Backend caps graphics pipelines at `kIsolatedSamplersPerSet = 9` combined-image-samplers on set 0 (`b1..b9`), with `b9` reserved for optional vertex storage buffers and `b10..b13` for fragment storage buffers.
2. Forward IBL materials already bind `environmentSampler`, `dfgLutSampler`, and `shadowMapSampler` (3 slots), leaving at most 6 slots for material textures.
3. Atlantis RHI `SampledTextureDimension` currently supports `Texture2D` and `TextureCube` only (no `Texture2DArray`), and `maxPushConstantsSize` is bounded at Vulkan 1.0 Core's guaranteed `128 B`.
4. Existing `v10..v15` material sources, `v9..v14` `.amat` artifacts, and `v10..v14` `.meta` sidecars must remain completely unchanged.

## Decision

1. **Introduce `MaterialKind::PbrTerrainSplat` (`kind: pbr_terrain_splat`)** using additive schemas (`atlantis_material_source_version: 16`, binary `.amat` schema `15` at fixed `188 B`, metadata version `15`) and a dedicated `MaterialPushConstantLayout::PbrTerrainSplat` (`128 B` push constants).
2. **Pack the 4 terrain layers into three 2×2 `Texture2D` atlases** (`layerAlbedoHeightAtlas` RGBA8 sRGB where `A` = linear height, `layerNormalAtlas` RGBA8 UNORM, `layerArmAtlas` RGBA8 UNORM) paired with `splatWeightMap` (RGBA8 UNORM) and `macroTintMap` (RGBA8 sRGB where `RGB * 2.0` = linear tint and `A` = macro AO). Total material textures = **5** (`b1..b5` in Deferred; `8 <= 9` total in Forward IBL including env/DFG/shadow), requiring **zero RHI or Vulkan Backend changes**.
3. **Prevent cross-quadrant mip and BC7 block bleed analytically in shader code:** compute unwrapped `ddx`/`ddy` derivatives before `frac()`, clamp mip LOD to `maxTileLod = max(0.0, floor(log2(quadSize)) - 2.0)` (keeping every sampled quadrant at least `4×4` texels for exact BC7 block alignment), and inset wrapped quadrant UVs by `0.5 / max(4.0, quadSize * exp2(-ceil(lod)))`.
4. **Use boundary-safe height blending** (`score = w + h * saturate(w * 2.0)`, `bw = max(score - (maxScore - heightContrast), 0.0) * step(1e-4, w)`) and write directly into the standard Deferred 3-target RGBA16F G-Buffer (`deferred/terrain_splat`) alongside Forward IBL/DirectLit (`pbr_terrain_splat_ibl`, `pbr_terrain_splat_direct_lit`, Android-compatible).

## Consequences

### Positive

- Zero changes to RHI, Vulkan Backend descriptor layouts, `.atex` texture format, RenderGraph pass count, or C ABI.
- Works identically with existing BC7 and RGBA8 `.atex` cooking pipelines on both Windows (Deferred & Forward) and Android (Forward).
- Deferred terrain automatically receives 4-cascade CSM shadows, GTAO, Diffuse/Specular GI, dynamic Point/Spot lights, fog, projected decals, water refraction, and screen-space contact shadows without modifying `resolve.slang`.
- Strictly additive: zero risk to existing `v10..v15` materials or `165/165` image-regression goldens.

### Negative / Trade-offs

- Authoring pipelines must pack 4 layer textures into 2×2 atlases (each quadrant power-of-two, e.g. `1024×1024` inside a `2048×2048` atlas).
- Hardware anisotropic filtering across quadrant seams is bounded by the half-texel inset at coarse mips (imperceptible at mip 0–5, slightly clamped at extreme mip levels to guarantee zero bleed).
- Adds 3 shader manifest entries (`+1` unique vertex SPIR-V, `+3` unique fragment SPIR-Vs, `+2` Android entries).

## Alternatives Considered

- **`Texture2DArray` in RHI/Vulkan/AssetSystem:** Avoids 2×2 UV math, but adds multi-module RHI, Vulkan image-view/barrier, `.atex` format, and cooker complexity disproportionate to a 4-layer Phase 1 terrain requirement.
- **Widening set 0 to 16+ texture bindings:** Breaks `kVertexStorageBufferBinding = 9` / `kFragmentStorageBufferBaseBinding = 10..13` invariants and risks mobile sampler-per-stage limits.
- **Overloading `PbrDirectLit` texture slots for terrain splatting:** Ambiguous pointer semantics across Renderer classifiers and push-constant layouts (`PbrPushConstants` is already full at `128 B`).
