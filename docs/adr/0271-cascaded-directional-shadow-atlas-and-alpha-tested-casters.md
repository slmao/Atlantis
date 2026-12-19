# ADR 0271: Cascaded Directional Shadow Atlas and Alpha-Tested (`Mask`) Shadow Casters

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** Accepted in PR #632 (`72443e14`)
- **Related Spec:** [Spec 0230](../specs/0230-cascaded-directional-shadows-and-mask-casters.md)
- **Supersedes (partially):** [ADR 0231](0231-authored-directional-shadow-coverage.md) (only when opt-in `shadowCascadeDistance > 0`; default single-map behavior in ADR 0231 and [ADR 0245](0245-directional-shadow-pcf.md) remains unchanged)

## Context

[ADR 0231](0231-authored-directional-shadow-coverage.md) kept directional shadows in a single origin-centered `1024×1024` orthographic map (`<= 32 m` wide, `29.9 m` deep) with position-only `shadow_cast.slang` (solid `Mask` casters) and fixed NDC bias (`0.0015` = `44.85 mm`), explicitly noting that cascades should be revisited once measured requirements outgrew a single fixed map.

Bistro P5.28 measurements (`9fbce5d0`, 5-view MAE `10.7852`, Exterior `12.9804`) confirm that the single 32 m map is now the dominant remaining visual error: `14.5%` of `V02` and `19.0%` of `V03` fall outside the fixed box and receive unshadowed sun, while `Mask` foliage casts solid quad shadows and `3.125 cm/texel` resolution degrades close-range edges. Meanwhile, `cutout_demo`'s committed golden (`cutout_demo_512x512_rgba8unorm.png`) depends on legacy solid `Mask` casting at `shadowCascadeDistance == 0`, and Atlantis's Vulkan backend binds one `VkDescriptorSet` per `Pipeline` (forbidding mid-command-buffer texture re-binding on a shared pipeline).

## Decision

1. **Opt-in Light-owned cascade distance (`Light::shadowCascadeDistance`):** Add one trailing reflected float (`[0.0, 500.0]` m, default `0.0`, point lights constrained to `0.0`), serialized in source **v26** (`shadow_cascade_distance=`) and cooked artifact **v23** (extension bit `65536`), advancing semantic version `14 → 15`. Default `0.0` retains the legacy single `1024×1024` map and solid caster path bit-identically.
2. **Lazily allocated 2×2 `rhi::ShadowMap` atlas inside the existing `"shadow"` pass:** When `shadowCascadeDistance > 0`, lazily allocate a 2×2 `D32Sfloat` `rhi::ShadowMap` (`4096×4096` desktop / `2048×2048` fallback & Android), reusing `rhi::ShadowMap`, `setViewport`/`setScissor`, and `local_shadow/cast` (64 B `objectToClip` push constant) with **zero RHI or Vulkan Backend changes**. Fit 4 texel-snapped, rotation-invariant minimal spheres to the unjittered camera's HDRP split intervals (`0.05 / 0.15 / 0.30 / 1.00`) with `pullback = max(100, 2R)` and `backExtent = R + 16` (requiring no Vulkan `depthClamp`).
3. **Alpha-tested `Mask` shadow casting via per-`(texture, sampler)` cached pipelines:** Add one shader `shadow_cast/mask` (`shaders/shadow_cast/shadow_cast_mask.slang`, manifest `149 → 150`, `UNIFORM_STAGES none`, `SAMPLER_COUNT 1`, 80 B push constants, `CullMode::None`). Cache one `rhi::Pipeline` per distinct `(SampledTexture*, Sampler*)` pair on `SceneRenderView` (and capture scratch) so every `VkDescriptorSet` is written at most once per command buffer, staying Fatal-VVL clean and `prepareIsolatedBindings`-compatible.
4. **16 KB-safe UBO tail and projection-space cascade selection:** Repurpose `FrameLightingData::_pad1` (offset 12) as `directionalShadowCascadeCount` and append 320 B `DirectionalShadowCascadeData` at offset `13328` (`kCameraUniformBufferSizeBytes = 13648`, planar receiver `13664 <= 16384`). Select the tightest enclosing cascade in clip space (preserving correctness in planar reflections), apply cascade-scaled normal/slope bias, clamp ADR 0245 4-tap bilinear PCF inside each tile, blend across the outer 10% border, and fade smoothly over `[0.90 * zMax, zMax]`.

## Consequences

### Positive

- Eliminates out-of-bounds sun leaks up to `500 m`, boosts near-field shadow resolution (`~0.48 cm/texel` in C0 vs `3.125 cm/texel`), restores alpha-tested foliage shadows, and preserves `161/161` existing goldens with zero refresh.
- Zero RHI, Vulkan Backend, RenderGraph, or Remote protocol changes; zero extra VRAM on non-CSM scenes; guaranteed Android 16 KB UBO and Vulkan 1.0 portability.

### Negative / Trade-offs

- Opt-in CSM scenes allocate `64 MB` VRAM on desktop (`16 MB` on Android) for the 2×2 D32 atlas and submit up to 4 frustum-culled shadow sub-passes per frame.
- Each unique `Mask` `(texture, sampler)` pair creates one lightweight depth-only `rhi::Pipeline` (typically `5–20` in foliage-heavy scenes; bounded well below `kIsolatedBindingSets = 320`).
- Legacy scenes (`shadowCascadeDistance == 0`) continue using solid `Mask` shadow casting to preserve existing golden baselines.

## Alternatives Considered

- **Unconditional `Mask` shadow discard:** Rejected — breaks committed `cutout_demo` golden (`cutout_demo_512x512_rgba8unorm.png`).
- **Single `Mask` shadow pipeline re-binding textures:** Rejected — mutating one `VkDescriptorSet` mid-command-buffer violates Vulkan valid usage under Fatal VVL.
- **`Texture2DArray` shadow map:** Rejected — requires new RHI/Vulkan Backend array depth-target APIs without visual advantage over a tile-clamped 2×2 2D atlas.
