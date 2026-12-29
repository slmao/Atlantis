# ADR 0386: Packed Dual-Layer Far-Field Sky Visibility & Macro-Bounce Field in WorldProbe SSBOs

- **Status:** Accepted
- **Date:** 2026-12-29
- **Spec:** [Spec 0352](../specs/0352-large-world-far-field-sky-visibility-and-gi.md)
- **Plan:** [Plan 0352](../plans/0352-large-world-far-field-sky-visibility-and-gi.md)

## Context

Extending Atlantis's `WorldProbe` GI beyond its `+/-32 m` Far cascade (Desktop) and `+/-6 m` Near-only volume (Mobile/Forward Low) to eliminate `>24 m` open-world sky leaks on distant terrain, cliffs, caves/overhangs, and foliage raises three architectural questions:

1. How to store and bind a `256..512 m` world-space sky-visibility and macro-bounce field without exceeding Vulkan 1.0's core `maxPerStageDescriptorStorageBuffers = 4` guarantee on `resolve.slang` or adding new RHI/RenderGraph abstractions.
2. How to represent both open-world topography (valleys, hills, cliffs) and 3D overhangs (caves, arches, buildings, porous forest canopies) within `< 0.6 MiB` VRAM and `0 ms/frame` GPU build cost.
3. How to share the field across Deferred resolve, Forward `ProbeWorld`, Far-cascade probe updates, Froxel volumetric fog, and Specular GI with `+0` new shader permutations.

## Decision

### D1 — Pack Far-Field Header in `paramsBuffer[8]` & Cells in `probeBuffers[0/1]` Tail

- Increase `kProbeParamsBufferSlots` from `8U` to `9U` (`1,728 B`, `+192 B`), dedicating slot `[8]` to `FarFieldSkyGiHeaderGpu` (bounds, grid dims, slot offset, live sun direction/color/intensity, sky SH ambient).
- Append `farFieldSlotCount = ceil(dimX * dimZ / 32)` packed `WorldProbeSlotGpu` slots (`576 B` each) to the tail of `probeBuffers[0/1]`, storing `32` `16 B` `FarFieldCellGpu` entries per slot (cells `0..15` in `irradiance[0..31]`, cells `16..31` in `distanceMoments[0..63]`).
- Gate all reads behind `kWorldProbeFlagHasFarField = 1u << 4` in `paramsBuffer[0].surfaceCacheInfo.w` so legacy, dummy, and small-scene buffers never read slot `[8]` or the tail.
- Upload Far-Field slots identically into both `probeBuffers[0]` and `probeBuffers[1]` on scene load or large-world recenter (`> 64 m` camera travel in worlds `> 512 m`). Because `world_probe_update.comp.slang` dispatches only `[0 .. nearSlots + farSlots)`, the tail remains invariant across ping-pong swaps at `0.00 ms` per-frame GPU compute cost.

- **Why:** Keeps `resolve.slang` at exactly `4` fragment SSBOs (strict Vulkan 1.0 minimum), Forward `pbr_ibl` (`ATLANTIS_TRANSPARENT_GI`) at `2` fragment SSBOs, `+0` shader variants (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`), zero RHI/Backend/RenderGraph changes, and automatically reaches all 5 GI consumers (Deferred resolve, Forward `ProbeWorld`, Far-cascade ray escape, Froxel fog, Specular GI).

### D2 — Dual-Layer Elevation + 8-Azimuth Horizon Field (`128 x 128` Desktop / `64 x 64` Mobile)

Store `16 B` (`uint4`) per 2D XZ cell:
- `x`: `packHalf2(groundY, roofTopY)` — distinguishes open hilltop/rooftop (`y >= roofTopY`) from under-overhang/cave/canopy (`groundY <= y < roofTopY`).
- `y`: `skyVisOpen8 | (skyVisUnder8 << 8) | (roofCoverage8 << 16) | (flagsAndCanopy7 << 24)` — analytical cosine-weighted open-ground sky visibility `(1/8) * sum(1 - sin^2(theta_k))`, overhang/canopy sky visibility accounting for lateral roof openings, roof opacity, and double-sided foliage canopy density.
- `z`: area-weighted linear macro `albedoRgb8` for sun-lit ground/wall/canopy bounce.
- `w`: `8 x 4-bit` quantized azimuth horizon elevations `sin(theta_k)` every `45 deg` for directional normal occlusion on vertical cliffs/facades and Far-cascade / specular ray-escape horizon tests.

- **Why:** A single-layer 2.5D heightmap cannot distinguish above-roof/canopy from under-cave/overhang; storing `(groundY, roofTopY, roofCoverage, canopyDensity)` solves both terrain horizon shadowing and cave/forest overhead sky-leak elimination in `0.5625 MiB` double-buffered on Desktop (`128 x 128`) and `0.141 MiB` on Mobile (`64 x 64`), staying `< 3.0 MiB` total on `mobileLocal64()` and `~19.5 MiB < 26 MiB` on Desktop High.

### D3 — Cold-Branch Evaluation (`totalGiWeight < 0.999`) & Dynamic Sun Bounce Coupling

- In `resolve.slang`, evaluate `evaluateFarFieldSkyGi()` strictly inside `totalGiWeight < 0.999`, preserving Wave 7B VGPR occupancy and zero ALU/bandwidth overhead on near/midground pixels (`< 24..28 m`).
- Keep per-cell static geometry/albedo/horizon in `probeBuffers` while updating dynamic sun direction, sun color/intensity, and sky SH irradiance per frame in `paramsBuffer[8]` (`192 B` `memcpy`, `0 B` alloc), so time-of-day sun rotation dynamically updates distant terrain and foliage bounce without rebuilding the 2D field.

## Consequences

- **Positive:** Eliminates `>24 m` open-world sky leaks across terrain valleys, caves, overhangs, buildings, foliage canopies, volumetric fog, and reflections; extends Mobile/Forward `Low` tier GI reach from `6 m` to `256..512 m` for `0.141 MiB`; zero RHI/RenderGraph/shader-count/ABI churn.
- **Trade-offs:** Dual-layer `(groundY, roofTopY)` models single-story overhangs/caves/canopies rather than arbitrary multi-story stacked interiors beyond `32 m` (appropriate since interiors within `32 m` use full 3D Near+Far `WorldProbe` cascades). Dynamic moving props beyond `32 m` do not re-bake the macro 2D field until a scene reload or `> 64 m` world recenter.

## Alternatives Considered

1. **Third 3D ROMA-2Z Cascade (`256 x 64 x 256 m`):** Rejected — adds `~4.1 MiB` VRAM, 3 extra GPU compute dispatches/frame (`roma_rotate`, `light_surfaces`, `world_probe_update`), `4 m` coarse voxels that smear thin caves/canopies, and still excludes Mobile/Low tier.
2. **Dedicated 5th Fragment Storage Buffer / 2D Texture Sampler on `resolve.slang`:** Rejected — breaches Vulkan 1.0's `maxPerStageDescriptorStorageBuffers = 4` minimum or requires descriptor-layout changes across all `deferred/resolve_*`, Forward `pbr_ibl_*`, Water, VFX, Specular, and Volumetric Fog pipelines.
3. **Pure Single-Heightmap Terrain Horizon Field:** Rejected — fails to block overhead sky leaks inside caves, arches, building overhangs, and beneath dense forest canopies.
