# ADR 0380: Deferred PBR G-Buffer Decals via 3-MRT DBuffer, Transient Pool Aliasing & C ABI v1.35

- **Status:** Accepted (slmao, 2026-12-28) | **Date:** 2026-12-28 | **Author:** slmao | **Spec:** [Spec 0346](../specs/0346-deferred-pbr-gbuffer-decals.md)

## Context

Atlantis's `projected_decals` (Spec 0274 / ADR 0311) renders post-resolve unlit HDR overlays onto `postColor`. That suits emissive tactical UI markers, but cannot produce realistic grounded world decals (tank tracks, tire ruts, wet oil slicks, matte scorch craters, concrete grime): post-resolve decals ignore shadows, direct/area lights, ProbeHybrid GI, specular roughness, and normal maps. Modifying Atlantis's `records[1]` (`shading`: `octNormal.xy`, `roughness`, `metallic`) in-place via single-pass hardware alpha blending is mathematically impossible: `.a` carries `metallic` (conflicting with `SRC_ALPHA`), octahedral 2D coordinates are non-linear across the `z = 0` fold, and tangent-space normal perturbation requires reading the underlying G-Buffer normal without a Vulkan read-write hazard.

## Decision

1. **3-MRT `RGBA16F` DBuffer (`DeferredDecalsAccum`) with Uniform `PremultipliedAlpha`:** Rasterize hardware-instanced decal OBBs once (`CullMode::Front`, depthless `ThreeHdr`, `Clear(0,0,0,0)`, uniform `ColorBlendMode::PremultipliedAlpha` across all 3 MRTs) into `dbufAlbedo` `(rgb*aC, aC)`, `dbufNormal` `(worldN*aN, aN)`, and `dbufRma` `(rough*aP, metal*aP, ao*aP, aP)`. Blending 3D world normals in `RGBA16F` preserves 10-bit half-float precision down to soft alpha edges with zero octahedral seam artifacts, allows independent per-channel weights (`aC`, `aN`, `aP`) with zero `independentBlend` / `dualSrcBlend` hardware features, and stays 100% core Vulkan 1.0.
2. **2-Pass Split Apply with `HdrTransientPool` Aliasing (`<= +2` Lazy Targets, `0 B` When Unused):**
   - `DeferredDecalsApplySurface` composites `dbufAlbedo` in-place onto `records[0]` (`AttachmentLoad::Load`) using additive `ColorBlendMode::PremultipliedAlphaRgbOnly` (`srcAlpha=ZERO, dstAlpha=ONE`), preserving baked geometry AO in `records[0].a` while letting `dbufAlbedo` die immediately.
   - `DeferredDecalsApplyShading` reads `records[1]`, `dbufNormal`, and `dbufRma`, writing octahedral-encoded normal + roughness + metallic into `shading_decaled`, which `HdrTransientPool` aliases directly onto `dbufAlbedo`'s freed physical slot (disjoint lifetimes enforced by an untagged ordering read). Peak live `RGBA16F` targets remain `6` (`<= +2` lazy targets on ProbeHybrid GI, `0` extra on SSGI+SpecularGI, `0 B` when zero PBR decals are active).
3. **Pre-Resolve Placement & Zero-Bit `payload.a` Receiver Masks:** Run strictly after `TerrainBaseBlend` and strictly before `DeferredResolve`, `AmbientOcclusion`, and `GI`, forwarding `resolvedSurfaceRecordIdx` and `resolvedShadingRecordIdx` to all downstream consumers so AO, GI, specular reflections, wetness, fog, and filmic grading automatically observe decal PBR edits. Reuse existing `records[2].a` (`payload.a`) tags (`Terrain` bit 3, `Foliage` `5..7`, `Geometry` rest) for per-decal `receiverMask` without widening G-Buffer storage.
4. **Unified `DecalHost` & Additive C ABI `v1.35`:** Keep unlit `ProjectedDecal` (`v1.13`) intact for tactical overlays; add linear `Rgba8Unorm` texture upload (`atlantis_rt_decal_upload_texture_rgba8_ex`) and `atlantis_rt_set_pbr_decals` (`AtlantisPbrDecalV1`) to `DecalHost` and `IDecalView` (`_abiMinor >= 35u`).

## Consequences

- **Positive:** True lit/shadowed/GI-receiving PBR decals with tangent-space normal maps, glossy/matte roughness contrast, exact overlapping back-to-front compositing, terrain-vs-geometry receiver isolation, `0` passes/`0 B` VRAM when unused, `169/169` goldens bit-identical, and full Windows/Linux `lavapipe` Vulkan 1.0 parity.
- **Negative / Trade-offs:** Adds `2` lazy `RGBA16F` transient targets (~30 MB at 1080p) only on frames with active PBR decals when ProbeHybrid GI uses 4 base pool slots; Deferred-only (Forward cleanly no-ops `PbrDecal` while keeping `ProjectedDecal`).

## Alternatives Considered

- **Direct in-place G-Buffer write without DBuffer:** Rejected — cannot blend `metallic` in `.a` alongside `SRC_ALPHA`, corrupts octahedral normals across `z = 0`, and causes Vulkan feedback hazards when reading `records[1]` for tangent-space normal perturbation.
- **Sampling DBuffer directly inside `DeferredResolve`:** Rejected — exceeds the 8-sampler descriptor budget (`ADR-0159`), duplicates `resolve.slang` variants, and prevents `AmbientOcclusion` and `GI` from seeing decal normal/roughness edits.
- **`RGBA8Unorm` DBuffer targets:** Rejected — 8-bit quantization introduces severe banding on premultiplied soft-edge normals (`alpha < 0.1`) and cannot alias with existing `HdrTransientPool` `RGBA16F` targets.
