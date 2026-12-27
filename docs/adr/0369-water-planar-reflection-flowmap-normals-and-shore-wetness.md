# ADR 0369: Water Planar Reuse, Texture-Batched Ripples, and Push-Constant Shore Wetness

- **Status:** Accepted | **Date:** 2026-12-27 | **Deciders:** slmao | **Spec:** [Spec 0335](../specs/0335-water-normal-flowmap-planar-reflection-and-wetness.md) (renumbered from 0332/0366 on merge with `main`)

## Context

Realistic RTS water needs mip-filtered ripple normals + flowmaps, unbroken overhead reflections where SSR misses, and tide-tracking wet shorelines — without breaking C ABI `v1.15`/`v1.25`, exceeding Vulkan's `128 B` push-constant floor, or adding redundant passes/VRAM.

## Decision

1. **Reuse `planar_reflection` for water:** Make `PlanarReflectionInput::receiverPipeline` nullable (`waterOnly`). `SceneRenderPipeline` prepares a half-res oblique-clipped `PlanarView` (clamped to `kPlanarContextBudget = 8 MB`, LOD- and above-water-culled) feeding `water_surfaces@6` with no Deferred Blend dependency.
2. **Mipmapped `WaterHost` textures + pipeline pool:** Add generational RGBA8 texture handles + deterministic built-in `256×256` 9-mip tileable ripple map; pool `waterPipelines_` / `waterGiPipelines_` per unique `(normal, flow)` batch to honor one-descriptor-set-per-`VulkanPipeline`. Widen `water_surface` to 6 samplers, `240 B` record, `96 B` push constants.
3. **Push-constant shoreline wetness in `DeferredResolve`:** Use the final `32 B` of `DeferredFrameConstants` (`96 B → 128 B`) to pass `waterWetnessParams` + `waterWetnessBounds`, modulating `baseColor` and `roughness` pre-lighting (`0 B` VRAM, `0` extra passes).
4. **Additive C ABI `v1.27`:** Add `AtlantisWaterSurfaceV3` + texture hooks while keeping `v1.15`/`v1.25` unchanged; default `0.0` weights keep legacy output bit-identical.

## Consequences

- **Pros:** Bounded (`<= 8 MB`) unbroken reflections; crisp distance-filtered ripples out of the box; true PBR wet specular tracking live tides across all opaque meshes at `0 B` VRAM; zero new RHI types.
- **Trade-offs:** Single primary planar/wetness water plane per frame; `DeferredFrameConstants` reaches `128 B` ceiling (future resolve globals use a UBO).

## Alternatives Considered

- **Post-lighting wetness pass:** Rejected — cannot physically boost direct/IBL specular on wet surfaces without re-lighting.
- **Separate water planar subsystem:** Rejected — duplicates `makePlanarView`, oblique clipping, and budget accounting in `PlanarResources`.
- **Single pipeline rebinding textures per batch:** Rejected — violates Atlantis's one-descriptor-set-per-pipeline invariant.
