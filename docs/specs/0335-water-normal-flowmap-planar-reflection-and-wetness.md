# Spec 0335: Realistic Water — Ripple Normals, Flowmap, Planar Reflection & Shore Wetness

- **Status:** Approved (slmao, 2026-12-27; renumbered from 0332/0366 on merge with `main`) | **Author:** slmao | **Created:** 2026-12-27
- **Plan:** [Plan 0335](../plans/0335-water-normal-flowmap-planar-reflection-and-wetness.md) | **ADR:** [ADR 0369](../adr/0369-water-planar-reflection-flowmap-normals-and-shore-wetness.md) (`Accepted`)

## Summary

Extends Atlantis water ([Spec 0281](0281-water-surface-shoreline-foam-and-animated-ripples.md), [0321](0321-water-surface-ssr-ibl-reflection-and-ripples.md), [0325](0325-water-and-transparent-surface-gi.md)) with: (1) mipmapped dual-layer ripple normal maps (built-in 256×256 tileable fallback) + Valve dual-phase flowmap advection & shallow caustics; (2) half-res oblique-clipped planar reflection reusing `planar_reflection`; (3) push-constant shoreline wetness band in `DeferredResolve`; and (4) additive C ABI `v1.27` + C# SDK bindings with zero legacy regression.

## Goals / Non-Goals

- **Goals:** Eliminate mid-altitude sin-wave banding; reflect overhead geometry where SSR misses (`<= 8 MB` bounded, `0 B` when off); darken/gloss wet shorelines tracking live `waterLevelY` (`0 B` VRAM, `0` extra passes); preserve `v1.15`/`v1.25` ABI and 169 goldens bit-identically when new weights are `0`.
- **Non-Goals:** Multi-plane simultaneous planar reflections; GPU fluid/wake sim; Forward-path wetness; new RHI abstractions or descriptor limits.

## Requirements

- **R1 — Shader ABI (`water_surface.slang`, `deferred/water_surface_gi`):**
  - `SAMPLER_COUNT`: `3 → 6` (`sceneColor@1`, `depth@2`, `envCube@3`, `normalMap@4` repeat/mips, `flowMap@5` clamp, `planarReflection@6` clamp).
  - `WaterSurfaceGpuRecord`: `192 B → 240 B` (`std430`), adding `normalMapParams` (`scale, strength, detailScale, flowSpeed`), `flowMapParams` (`strength, cycleSpeed, foamBoost, causticsStrength`), `planarAndCausticsParams` (`planarStrength, planarDistortion, causticsScale, pad`).
  - `WaterSurfacePushConstants`: `80 B → 96 B`, adding `planarScreenToUv` (`float4`) and `kWaterSurfaceFlagHasPlanarReflection = 1u << 4`.
- **R2 — `WaterHost` Textures & Batching:**
  - Generational RGBA8 linear texture handles (`registerTextureRgba8` w/ mip generation, `releaseTexture`, `kMaxTextures = 64`, `kMaxTextureDim = 2048`), matching `DecalHost`.
  - Built-in deterministic tileable `256×256` 9-mip ripple normal map (auto-bound when `normalMapStrength > 0 && handle == 0`) plus `1×1` neutral flow & planar fallbacks.
  - Coalesce `(normalMapHandle, flowMapHandle)` batches with per-batch pipeline pool (`waterPipelines_` / `waterGiPipelines_`).
- **R3 — Ripples, Flowmap & Caustics:**
  - `normalMapStrength > 0`: dual-layer UDN/RNM normal blending (Valve dual-phase advection when `flowMapStrength > 0`, adding `flow.b * flowFoamBoost` to `foamMask`; non-collinear dual scroll when `flowMapStrength == 0`).
  - `causticsStrength > 0`: analytical dual-layer caustics on `underwaterWorldPos.xz`, attenuated by depth & sun irradiance.
- **R4 — Water Planar Reflection:**
  - Allow `PlanarReflectionInput::receiverPipeline == nullptr` (water-only): `Renderer::drawFrame()` runs `planar_reflection` without `opaqueProbe->blendTarget` and feeds `water_surfaces` (`binding 6`).
  - `LiveViewPrepareInput::waterPlanar` picks primary visible horizontal water surface (`|eulerX|,|eulerZ| < 0.05`, `planarReflectionStrength > 0`) when no mesh `planarReceiver_` is active; `preparePlanarReflection` clamps extent to `kPlanarContextBudget` (`8 MB`) and culls transparent, submerged (`worldMaxY <= waterY - 0.05`), out-of-frustum, and inactive-LOD draws.
  - Shader blends `planarReflectionSampler` (`all(rgb >= 0)` sentinel) over SSR + WorldProbe + IBL.
- **R5 — Shoreline Wetness (`DeferredResolve`):**
  - Expand `DeferredFrameConstants` `96 B → 128 B`: `waterWetnessParams` (`waterLevelY, heightMeters, darkening, roughnessCap`) + `waterWetnessBounds` (`minX, minZ, maxX, maxZ`), sourced from `WaterHost::primaryWetnessState()`.
  - Before lighting in `resolve.slang` (`heightMeters > 0`): compute smooth XZ containment × vertical band `1 - smoothstep(0, h, max(y - waterY, 0))` × breakup noise × `(1 - metallic)` × upward-slope factor; darken `baseColor` and cap-lerp `roughness`.
- **R6 — Additive C ABI `v1.27` & C# SDK:**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 27u`; add `AtlantisWaterSurfaceV3`, `atlantis_rt_set_water_surfaces_v3`, `atlantis_rt_register_water_texture_rgba8`, `atlantis_rt_release_water_texture`.
  - Extend `Atlantis.Engine.WaterSurface` (optional trailing defaults `0.0` / `0`), add `CreateRealisticRiver` preset, and add texture registration on `IWaterView`.

## Architectural Impact

Extends water GPU structs/samplers, generalizes `PlanarReflectionInput` for water-only targets, fills `DeferredFrameConstants` to `128 B`, and adds C ABI `v1.27`. Rationale in [ADR 0369](../adr/0369-water-planar-reflection-flowmap-normals-and-shore-wetness.md).

## Verification & Risks

- **Tests:** Struct layout & `WaterHost` unit tests; fatal-VVL GPU tests (normal/flowmap, Deferred water planar reflection, shoreline wetness, legacy parity); all 169 image goldens unchanged; C# SDK tests; Tidefront V0.10 VVL + RenderDoc + visual check.
- **Risks:** Reflected draw count on dense maps (mitigated by `lodCamera` + above-water culling); 4K planar target size (proportional clamp to `8 MB`); `DeferredFrameConstants` hits `128 B` Vulkan minimum ceiling (future globals move to UBO).
