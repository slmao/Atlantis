# ADR 0375: GPU Compute-Culled Procedural Multi-Blade Foliage Scatter

- **Status:** Accepted | **Date:** 2026-12-27 | **Deciders:** slmao | **Spec:** [Spec 0341](../specs/0341-gpu-instanced-foliage-scatter.md)

## Context

Dense grass tufts, riverbank reeds, and roadside weeds cannot be represented cleanly as tens of thousands of CPU ECS entities without saturating scene extraction, shadow passes, and draw calls. Atlantis already ships compute pipelines, `IndirectStorage` + `drawIndexedIndirect`, global `WindHost` uniforms in `CameraUniform`, and Deferred G-Buffer thin-foliage class `6.0` (Wave 14B WorldProbe back-face transmission GI).

## Decision

1. **Camera-snapped GPU compute scatter + single `drawIndexedIndirect` over CPU chunked instancing:** Run one compute shader (`foliage_scatter_cull.comp.slang`) over a world-snapped grid (`floor(camXZ / step) * step`), sampling 16-bit terrain height, 4-channel species density, and terrain root albedo to emit compact `32 B` `FoliageInstanceGpu` records into a fixed `2.0 MB` SSBO (`<= 65,536` visible tufts) drawn in **1 indirect draw** inside `OpaqueRecords`.
2. **Procedural multi-blade tuft geometry over arbitrary glTF meshes (Phase 1):** Use one shared static 3-blade segmented procedural tuft VB+IB (`15` triangles) shaped in the vertex shader by `bladeStyle` (`0..3`: meadow tuft, tall reed, broad weed, wheat cluster) to keep VRAM negligible (`~1.3 KB`), guarantee `1` single indirect draw call for all 4 species, and avoid per-species alpha-test overdraw.
3. **Reuse Deferred G-Buffer foliage class `6.0` + skip shadow pass by default:** Writing `materialClass = 6.0` directly inside `OpaqueRecords` gives grass/reeds Wave 14B back-face GI, GTAO, shadows, contact shadows, shoreline wetness, TAA, and fog at `0 B` extra RT and `0` extra shadow draws (grounded visually via root AO + screen-space contact shadows).
4. **Additive C ABI `v1.31` (`FoliageFieldHost`):** Upload height, 4-species density, and ground albedo maps once on registration (`0 B` steady-state per-frame CPU alloc), matching `TerrainBlendHost` (Spec 0339) with zero RHI changes.

## Consequences

- **Pros:** Zero RHI/Vulkan changes; `0` CPU per-instance overhead; deterministic non-swimming world placement; automatic wind & Wave 14B foliage GI integration; zero cost when disabled.
- **Trade-offs:** Limited to 4 procedural blade styles per field (textured/alpha-card custom mesh scatter remains an additive future extension); desktop/Vulkan-compute-only in this phase (`0` Android shader budget impact).

## Alternatives Considered

- **CPU-side chunked `World` entity scattering:** Rejected — explodes ECS/extraction/draw counts and breaks zero-alloc budgets at 20k–50k tufts.
- **Geometry/Mesh shaders for grass blades:** Rejected — requires Vulkan extensions outside Atlantis's Vulkan 1.1/1.3 baseline and hurts portability on Mesa `lavapipe`.
- **Separate post-resolve alpha-blended grass pass:** Rejected — loses GTAO, Deferred shadows, contact shadows, and Wave 14B foliage GI, and causes alpha-sorting artifacts.
