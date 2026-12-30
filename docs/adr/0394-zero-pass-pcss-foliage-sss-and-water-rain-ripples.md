# ADR 0394: Zero-Pass PCSS Soft Shadows, Foliage SSS & Water Rain Ripples via Reserved Uniform Slots (C ABI v1.43)

- **Status:** Accepted | **Date:** 2026-12-30 | **Author:** slmao | **Spec:** [Spec 0360](../specs/0360-pcss-soft-shadows-foliage-sss-and-water-rain-ripples.md)

## Context

With 8-layer terrain, GPU foliage scatter, filmic color grading, PBR decals, volumetric fog, and procedural sky + drifting cloud shadows in place, three remaining micro-realism gaps stand out in outdoor scenes: (1) CSM shadows use a fixed-radius 5×5 Tent PCF whose softness does not tighten at ground contact or widen with occluder height; (2) double-sided tree crowns and grass blades lack backlit subsurface transmission, leaving silhouettes flat/dark against low sun; (3) stormy rain renders falling VFX streaks without corresponding expanding raindrop rings on water surfaces. Meanwhile, `DirectionalShadowCascadeData::params.zw`, `SkyAtmosphereData::cloudParams1.w`, and `WaterSurfaceGpuRecord::planarAndCausticsParams.w` already hold four explicit zero-initialized reserved `float` slots across the exact three owning passes.

## Decision

1. **Repurpose Existing Reserved Slots (`+0 B` UBO / `+0 B` Water Record):** Pack `pcssLightRadiusTan` / `pcssMaxPenumbraTexels` into `shadowCascadeParams.zw`, `foliageTranslucency` into `skyAtmosphere.cloudParams1.w`, and `waterRainIntensity` into `WaterSurfaceGpuRecord::planarAndCausticsParams.w` (following the Spec 0342 / `FogData::sunInscatter` zero-growth precedent). `CameraUniform` remains `14,816 B`, `WaterSurfaceGpuRecord` remains `240 B`, and zero new descriptor bindings, passes, or shader variants are added.
2. **Metric Ortho-Linear PCSS in `directional_shadow.slang`:** Because directional CSM depth is orthographic-linear across `depthSpan`, convert `(receiverDepth - avgBlocker) * depthSpan * lightTan / texelWorldSize` directly into cascade-consistent texel penumbra radius, with an 8-tap rotated Vogel blocker search (early-out `1.0` when `blockerCount == 0`) followed by a 16-tap IGN-rotated Vogel PCF with per-tap geometric RPB. Exact legacy 5×5 Tent PCF runs untouched when `shadowSoftnessTan <= 0`.
3. **Reuse Existing G-Buffer Foliage Class (`isDeferredFoliageClass`) for Backlit SSS:** Evaluate thin-leaf backlit transmission + wrapped translucency in `resolve.slang` (and Forward `foliage_scatter.slang`) whenever `isDeferredFoliageClass(payload.a)` is true and `foliageTranslucency > 0`, deriving chlorophyll-warmed transmission tint directly from `surface.baseColor` so green leaves, olive bushes, and golden wheat all react naturally without extra G-Buffer channels.
4. **Analytical 2-Layer Distance-Faded Voronoi Water Rain Ripples & Unified C ABI `v1.43`:** Evaluate expanding concentric raindrop rings analytically in `water_surface.slang` (distance-faded cleanly by 95 m to prevent aerial aliasing), driven globally alongside PCSS and Foliage SSS through one `24 B` C11 struct `AtlantisSurfaceRealismV1` (`atlantis_rt_{set,clear}_surface_realism`) on `DynamicLightHost` and `ILightView`.

## Consequences

- **Positive:** Immediate contact-hardening soft shadows, luminous backlit canopies/grass, and animated storm water ripples across Windows, Linux `lavapipe`, and Android with `+0` passes, `+0` shaders, `0 B` VRAM, `0 B` UBO growth, and bit-identical `169/169` goldens when off.
- **Negative / Trade-offs:** PCSS uses IGN rotation relying on TAA (or modest penumbra caps `<= 6 texels`) to suppress micro-dither; foliage SSS shares one global intensity (material-specific thickness maps remain a clean future extension if needed).

## Alternatives Considered

- **Appending another 32 B tail struct to `CameraUniform`:** Rejected — would widen UBO to `14,848 B` and churn 18 GPU test files + 10 PBR forward shaders despite 4 domain-exact reserved floats already sitting unused at `0.0`.
- **Dedicated screen-space shadow denoiser pass:** Rejected — adds a full-res transient target and extra RenderGraph pass; 16-tap IGN-rotated Vogel PCF paired with existing TAA delivers clean penumbras at `< 0.4 ms` with zero extra VRAM.
- **Adding `WaterSurfaceV4` solely for rain intensity:** Rejected — rain is a scene-wide weather property that should drive every water surface automatically from `DynamicLightHost` without forcing games to rewrite water submission structs.
