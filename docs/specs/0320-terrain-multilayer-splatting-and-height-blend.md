# Spec 0320: Multi-Layer Terrain Splatting & Height-Blend Material (`pbr_terrain_splat`)

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0320](../plans/0320-terrain-multilayer-splatting-and-height-blend.md)
- **Approval:** Human maintainer joint sign-off (2026-12-27); implemented on `feat/0313-0315-terrain-water-contact-shadows`
- **Related ADR(s):** [ADR 0354](../adr/0354-terrain-splat-packed-atlas-material-kind-and-height-blend.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Add a first-class 4-layer PBR terrain splatting material kind (`MaterialKind::PbrTerrainSplat`, `kind: pbr_terrain_splat`) to Atlantis Asset System, Shader System, Renderer, and Runtime. The material combines a terrain-wide RGBA splat-weight map and macro tint/AO map with three 2×2 packed tile atlases (Albedo+Height, Tangent-Space Normal, ARM), evaluating per-layer tiling with mip-safe quadrant sampling and height-based blending in both the Deferred G-Buffer (`deferred/terrain_splat`) and Forward IBL/DirectLit paths (`pbr_terrain_splat_ibl`, `pbr_terrain_splat_direct_lit`) without widening the Vulkan descriptor-set binding cap or altering existing material schemas `v10..v15`.

## Motivation / Problem Statement

Large outdoor scenes (for example, `500 × 370 m` valley battlefields viewed from `15–150 m`) currently stretch a single `pbr_direct_lit` base-color and normal map across the entire terrain mesh (`12–24 cm/texel`). As a result:

1. Ground details (grass blades, plowed furrows, cobble/gravel paths, rocky riverbanks, tire ruts) look soft and flat at both tactical and close-up distances.
2. Material boundaries between grass, farmland, gravel roads, and wet river mud exhibit linear airbrushed transitions instead of natural height-interlocked edges where pebbles, ridges, and grass tufts break up boundaries.
3. Atlantis's Vulkan backend caps graphics pipelines at `kIsolatedSamplersPerSet = 9` combined-image-samplers on set 0 (`b1..b9`), with Forward IBL already consuming `b2..b4` for environment/DFG/shadow. Binding 12–14 individual textures for 4 terrain layers would exceed set 0's cap and force intrusive RHI/Vulkan descriptor or `Texture2DArray` churn.

## Goals

- Support 4 independent tileable PBR terrain layers (Albedo, Height, Normal, AO/Roughness/Metallic) driven by a terrain-wide RGBA splat-weight map and modulated by a terrain-wide Macro Tint + Macro AO map.
- Provide crisp height-based layer blending (`heightContrast`) that avoids popping at zero-weight boundaries and preserves normal/roughness/AO fidelity across transitions.
- Support both world-space XZ isotropic tiling (`world_xz`, meters-per-repeat independent of terrain aspect ratio) and mesh-UV tiling (`mesh_uv`) with independent tiling frequencies per layer (`layer_tiling`).
- Integrate as a first-class opaque Deferred G-Buffer writer (receiving 4-cascade CSM shadows, GTAO, Diffuse/Specular GI, dynamic Point/Spot lights, fog, decals, water refraction, and future screen-space contact shadows) and as a Forward IBL/DirectLit material on both Windows and Android.
- Keep `v10..v15` material sources, `v9..v14` `.amat` artifacts, `v10..v14` `.meta` sidecars, RHI/Vulkan backend, C ABI, and all existing image-regression goldens 100% unchanged.

## Non-Goals

- Runtime terrain heightmap sculpting, clipmap/CDLOD mesh tessellation, or virtual texturing / SVT streaming.
- More than 4 layers per terrain draw call, or `Texture2DArray` RHI extensions (deferred to a future spec if needed).
- Alpha-blended or masked (`Blend`/`Mask`/`Additive`) terrain splat materials (`PbrTerrainSplat` is strictly `Opaque`).
- New C ABI functions or C# runtime terrain editing APIs (terrain materials flow through existing cooked `.amat` / `.ascene` pipelines).
- Editor App terrain brush painting UI (deferred to a future authoring spec).

## Requirements

### Functional

- **R1 — Material Kind & Asset System Schema (Additive `v16` source / `v15` artifact / `v15` metadata):**
  - Add `MaterialKind::PbrTerrainSplat` (`kind: pbr_terrain_splat`) to `atlantis::asset_system::MaterialKind`.
  - Add additive material source version `atlantis_material_source_version: 16` accepting `kind: pbr_terrain_splat` with:
    - `texture: <AssetGuid>` (required RGBA8 UNORM splat weight map; `R/G/B/A` = weights for layers `0..3`)
    - `macro_tint_map: <AssetGuid>` (required RGBA8 SRGB macro tint + AO map; `RGB` linear multiplier centered at `0.5 = 1.0x`, `A` = macro AO in `[0, 1]`)
    - `layer_albedo_height_atlas: <AssetGuid>` (required RGBA8 SRGB 2×2 atlas; `RGB` = albedo, `A` = linear height in `[0, 1]`)
    - `layer_normal_atlas: <AssetGuid>` (required RGBA8 UNORM 2×2 atlas; tangent-space normal)
    - `layer_arm_atlas: <AssetGuid>` (required RGBA8 UNORM 2×2 atlas; `R` = AO, `G` = roughness, `B` = metallic)
    - `layer_tiling: <t0> <t1> <t2> <t3>` (optional, 4 finite positive floats `> 0`, default `0.2 0.2 0.2 0.2`)
    - `height_contrast: <float>` (optional, finite float in `[0.01, 1.0]`, default `0.2`)
    - `macro_strength: <float>` (optional, finite float in `[0.0, 1.0]`, default `1.0`)
    - `normal_strength: <float>` (optional, finite float in `[0.0, 2.0]`, default `1.0`)
    - `tiling_space: world_xz | mesh_uv` (optional, default `world_xz`)
    - Standard `filter`, `address_mode`, `base_color_factor`, `metallic_factor`, `roughness_factor`; `alpha_mode` other than `opaque`, `normal_map`, `emissive_texture`, `metallic_roughness_map`, `occlusion_map`, `backface_normal: mirror` are rejected at parse time for `pbr_terrain_splat`.
  - Add additive binary artifact schema `kTerrainSplatMaterialArtifactSchemaVersion = 15` (fixed `188 B`, little-endian byte-by-byte shift/mask: `124 B` v9 base header + `4 × uint64` texture `AssetId`s + `4 × float` `layerTiling` + `3 × float` `heightContrast`/`macroStrength`/`normalStrength` + `uint32` `tilingSpace`) and corresponding additive metadata version `15` cross-validated in `loadMaterialAsset()`.
  - Existing source versions `10..15`, artifact versions `9..14`, and metadata versions `10..14` must parse, cook, encode, decode, and load identically without regression.

- **R2 — 2×2 Packed Atlas Mip-Safe Sampling & Height-Based Blending:**
  - Quadrants map deterministically: Layer 0 `(0.0, 0.0)`, Layer 1 `(0.5, 0.0)`, Layer 2 `(0.0, 0.5)`, Layer 3 `(0.5, 0.5)`.
  - Shaders compute screen-space derivatives `ddx`/`ddy` on the unwrapped tiled UV *before* `frac()`, derive mip LOD clamped to `maxTileLod = max(0.0, floor(log2(quadSize)) - 1.0)` via `GetDimensions`, and inset `frac(uv)` by half a texel at `ceil(lod)` inside the quadrant (`[halfTexel, 1.0 - halfTexel] * 0.5 + quadOrigin`) so bilinear/trilinear taps never bleed across quadrant borders at any distance and never sample the merged `1×1` top mip.
  - Splat weights are normalized (`w / max(dot(w, 1), 1e-4)`). Layers with `w[i] <= 1e-4` are skipped dynamically.
  - Height-blend computes per-layer scores `score[i] = w[i] + h[i] * saturate(w[i] * 2.0)`, `threshold = max(score) - heightContrast`, `bw[i] = max(score[i] - threshold, 0.0) * step(1e-4, w[i])`, normalized by `max(dot(bw, 1), 1e-5)`.
  - Macro modulation multiplies blended linear albedo by `lerp(float3(1.0), macroSample.rgb * 2.0, macroStrength) * baseColorFactor.rgb`, and multiplies blended micro AO by `lerp(1.0, macroSample.a, macroStrength)`.
  - Blended roughness and metallic are multiplied by `roughnessFactor` and `metallicFactor` (clamped to `[0.04, 1.0]` and `[0.0, 1.0]`).
  - Tangent-space normals are scaled in XY by `normalStrength`, blended by `bw`, normalized, and transformed to world space using either the world-XZ basis (when `tilingSpace == WorldXz`, safely guarded for near-vertical faces) or the mesh tangent frame (when `tilingSpace == MeshUv`).

- **R3 — Renderer, Deferred G-Buffer & Forward Path Integration:**
  - Add `MaterialPushConstantLayout::PbrTerrainSplat` with a normative `128 B` `PbrTerrainSplatPushConstants` struct (strictly within Vulkan 1.0's `maxPushConstantsSize = 128 B`).
  - Store optional `TerrainSplatBinding` (4 extra borrowed `SampledTexture*` pointers + scalar parameters) on `renderer::Material`, validated at construction so all 5 terrain textures and sampler are present iff `layout == PbrTerrainSplat`.
  - Add 3 core Vulkan 1.0 Slang shaders:
    - `deferred/terrain_splat` (Windows Deferred G-Buffer writer; writes standard 3-target RGBA16F G-Buffer with `materialClass` = IBL/DirectLit/AO-eligible so terrain automatically participates in CSM shadows, GTAO, GI, dynamic lights, fog, decals, water, and contact shadows).
    - `pbr_terrain_splat_ibl` (Forward IBL + Android group; 8 sampled textures total: `b1` splatWeight, `b2` env, `b3` dfg, `b4` shadow, `b5` macroTint, `b6` albedoHeightAtlas, `b7` normalAtlas, `b8` armAtlas — within `kIsolatedSamplersPerSet = 9`).
    - `pbr_terrain_splat_direct_lit` (Forward DirectLit fallback + Android group; 6 sampled textures total: `b1` splatWeight, `b2` shadow, `b3` macroTint, `b4` albedoHeightAtlas, `b5` normalAtlas, `b6` armAtlas).
  - Reuse existing `shadow_cast` vertex shader for terrain shadow casting (zero new shadow shaders).
  - `SceneRenderPipeline` and `Renderer` record `PbrTerrainSplat` draw items cleanly in both Deferred and Forward passes (including live frames, `frame_capture`, and `DeferredAoDraws` receiver classification).

- **R4 — Runtime Material Realization, Async Loader & Asset Cooker:**
  - `cookMaterial()`, `atlantis_cook`, `project_cli`, and `project_diagnostics` recognize and cook `v16` `pbr_terrain_splat` sources and track all 5 texture dependencies.
  - `scene_load.cpp`, `async_asset_loader.cpp`, and `material_realization.cpp` load, upload, and bind all 5 textures for `PbrTerrainSplat` with a `ClampToEdge` linear mipmapped sampler so quadrant sampling and terrain borders never wrap across opposite map edges.

### Non-functional

- **Performance:** Dynamic weight culling skips inactive layers (`w[i] <= 1e-4`), keeping typical terrain pixels at 1–2 active layers (4–7 texture taps vs 14 worst-case) and `< 0.5 ms` GPU time at `1280×720` on desktop GPUs.
- **Memory:** Zero new RenderGraph targets or transient VRAM (`0 B` when no terrain splat material is loaded). Atlas textures reuse standard `.atex` (BC7 or RGBA8) resident texture management.
- **Portability (within the Vulkan-only Phase 1 constraint):** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader`); `pbr_terrain_splat_ibl` and `pbr_terrain_splat_direct_lit` join the `"android"` shader group (`63 → 65` entries); `deferred/terrain_splat` remains Windows-only matching all other `deferred/*` shaders. Zero Linux code/CI.
- **Manifest Budget:** Updates `shader_manifest_tests.cpp` caps cleanly (`uniqueVertexSpirv`: `61 → 62`, total graphics SPIR-V: `229 → 233`, Android entries: `63 → 65`, compute unchanged at `18`).

## Proposed Design

1. **Asset System (`src/asset_system/`):** Extend `MaterialKind`, `MaterialAssetData`, `ParsedMaterialSource`, `DecodedMaterialArtifact`, and `MaterialMetadata` with additive `PbrTerrainSplat` fields and `v16`/`v15`/`v15` codecs; add `MaterialTerrainTilingSpace { WorldXz = 0, MeshUv = 1 }`.
2. **Shader Core (`shaders/common/terrain_splat.slang`):** Single shared Slang module implementing `sampleAtlasQuadrant()`, `evaluateTerrainSplat()`, and world-XZ/mesh-UV normal basis construction, included by `deferred_opaque_probe/terrain_splat.slang` and `pbr_terrain_splat/pbr_terrain_splat.slang` (compiled for IBL and DirectLit).
3. **Renderer (`src/renderer/`):** Add `MaterialPushConstantLayout::PbrTerrainSplat`, `TerrainSplatMaterialData`, `PbrTerrainSplatPushConstants` (`128 B`), explicit texture binding in `deferred_frame.cpp` and `renderer.cpp`, and pipeline selection in `scene_render_pipeline.cpp` (`deferred/terrain_splat`).
4. **Runtime & Tools (`src/runtime/`, `src/tools/`):** Wire texture dependency enumeration, upload, realization, and shader loading in `material_realization.cpp`, `scene_load.cpp`, `async_asset_loader.cpp`, `runtime_application.cpp`, `frame_capture.cpp`, and `cook_command.cpp`.

## Architectural Impact

- **Yes — introduces a new `MaterialKind`, additive material schema `v16`/`v15`/`v15`, `MaterialPushConstantLayout::PbrTerrainSplat`, and the 2×2 packed atlas terrain sampling contract.**
- Recorded in [ADR 0354](../adr/0354-terrain-splat-packed-atlas-material-kind-and-height-blend.md).
- Does **not** alter RHI interfaces, Vulkan Backend descriptor set limits (`kIsolatedSamplersPerSet = 9`), RenderGraph pass topology, World ECS types, or C ABI.

## Alternatives Considered

1. **Adding `Texture2DArray` to RHI + Vulkan Backend + `.atex`:** Clean on GPU, but requires touching RHI `SampledTextureDimension`, Vulkan image view/upload layers, `.atex` binary format, asset cooker, and texture loaders across 4 modules. Packed 2×2 atlases work on today's `Texture2D` + BC7/RGBA8 pipeline with zero RHI churn and fit all 5 terrain textures + Forward IBL (`8 <= 9`) in set 0.
2. **Extending set 0 beyond 9 bindings to bind 12–14 individual 2D textures:** Forces changing `kIsolatedSamplersPerSet`, relocating `kVertexStorageBufferBinding = 9` and `kFragmentStorageBufferBaseBinding = 10..13` across all instanced/skinned/water/GI shaders, and risks hitting Android's `maxPerStageDescriptorSamplers = 16` minimum guarantee. Rejected.
3. **Baking splat layers offline into a single 8K–16K mega-texture:** Consumes 85–340 MB VRAM per terrain and still degrades to `6–12 cm/texel` on 500 m maps. Rejected.

## Testing & Verification Plan

- **Unit tests (Asset System):** Round-trip parse/serialize/cook/encode/decode/load tests for `v16`/`v15`/`v15` `pbr_terrain_splat`, invalid field/alpha-mode rejection tests, and regression proof that `v10..v15` materials remain unchanged.
- **Unit tests (Shader System & Renderer):** `shader_manifest_tests` verifying SPIR-V existence, updated caps, and Android closure; `Material` construction invariant tests and `PbrTerrainSplatPushConstants` `sizeof == 128` static assertions.
- **Headless Vulkan GPU tests (Fatal VVL):** Render a synthetic 4-layer height-blended terrain quad in both Deferred and Forward IBL paths (`VVL_HITS=0`), asserting:
  - Distinct layer colors appear in their splat quadrants with zero cross-quadrant mip bleed at steep grazing angles.
  - Height-blend sharpens transitions vs linear blend when layer height maps differ.
  - Macro tint modulates output linearly (`macroStrength = 0` vs `1`).
- **Regression & Android checks:** Existing `165/165` image regression goldens unchanged; Android CMake/shader group build check clean.

## Risks & Open Questions

- **Mip-bleed on BC7-compressed 2×2 atlases:** BC7 operates on `4×4` pixel blocks; because quadrant dimensions are powers of two (`>= 1024`), every mip down to `quadSize = 4` (`maxTileLod = floor(log2(quadSize)) - 2` when BC7? Or `quadSize >= 4` -> `floor(log2(quadSize)) - 2`) keeps `4×4` BC7 blocks strictly aligned inside each quadrant! **Design refinement included in ADR 0354:** clamp `maxTileLod = max(0.0, floor(log2(quadSize)) - 2.0)` so even at the coarsest sampled mip each quadrant is at least `4×4` texels (exact BC7 block alignment — zero cross-quadrant BC7 compression bleed!).
- **Open Question for Human Review:** Should `pbr_terrain_splat` also support Forward `LocalShadow` / `PlanarReflection` variants, or is Deferred G-Buffer + Forward IBL/DirectLit (skipping Forward LocalShadow/PlanarReceiver combinatorial explosion) sufficient for Phase 1? (Recommended: Deferred G-Buffer + Forward IBL/DirectLit only, matching `PbrClearcoat`/`PbrSheen`/`PbrAnisotropic` scope and keeping shader count minimal.)

## Out of Scope / Future Work

- 8-layer terrain splatting or `Texture2DArray` RHI support.
- Triplanar projection for vertical cliffs and cave walls.
- Stochastic hex-tiling / anti-tiling multi-tap sampling as an optional quality tier.
- Editor App live terrain splat painting brush.
