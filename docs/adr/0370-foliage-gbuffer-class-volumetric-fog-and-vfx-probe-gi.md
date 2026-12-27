# ADR 0370: Foliage G-Buffer Class Encoding, Volumetric Fog GI & VFX Fragment-Only WorldProbe Variants

- **Status:** Accepted
- **Date:** 2026-12-27
- **Related Spec:** [Spec 0336](../specs/0336-foliage-vfx-and-fog-worldprobe-gi.md)
- **Related Plan:** [Plan 0336](../plans/0336-foliage-vfx-and-fog-worldprobe-gi.md)
- **Extends:** [ADR 0241](0241-masked-backface-normals.md), [ADR 0294](0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md), [ADR 0328](0328-vfx-catalog-cooking-depth-soft-particles-and-cpu-ribbon-trails.md), [ADR 0359](0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md)

## Context

[Spec 0336](../specs/0336-foliage-vfx-and-fog-worldprobe-gi.md) extends Atlantis's Deferred `WorldProbe` GI stack to double-sided thin foliage, exponential height fog, and all 6 VFX particle/ribbon/mesh renderers without widening the 3-MRT G-Buffer (`3×RGBA16F`), adding GPU memory, touching RHI/RenderGraph/Android, or breaking `168/168` Legacy goldens.

## Decisions

### D1. Zero-MRT Foliage Encoding via `payload.a` Integer `materialClass` (`5.0 / 6.0 / 7.0`)
- `payload` (`RGBA16F`) already stores integer `materialClass` (`0` sky, `1` DirectLit, `2` IBL+AO, `3` passthrough, `4` IBL-no-AO). Because `Material` enforces `mirrorBackfaceNormal => PbrDirectLit && Mask && normalMap`, `deferred_frame.cpp` maps `mirrorBackfaceNormal` onto `{5.0, 6.0, 7.0}` corresponding to base classes `{1.0, 2.0, 4.0}`.
- Shared helpers `isDeferredFoliageClass()` and `baseDeferredMaterialClass()` in `shaders/deferred_opaque_probe/records.slang` normalize all 7 shader consumers (`resolve`, `surfel_spawn`, `screen_probe_update`, `specular_gi_trace/compose`, `ssgi_*`), guaranteeing bit-identical Legacy/SSGI behavior.
- Under `#if PROBE_DIFFUSE_GI`, `resolve.slang` branches on `isDeferredFoliageClass(payload.a)` to run a zero-loop 1-probe back-hemisphere lookup (`evaluateWorldProbeBackfaceFast`, stepping `0.5` probe spacing behind the leaf with a 1-cell fallback if inactive and 1 octahedral irradiance texel read) and blends `lerp(blendedIrr, backIrr.rgb, 0.35 * backIrr.a)` (exact `L -> L` uniform-furnace invariance; zero VGPR spill on non-foliage pixels).

### D2. Zero-Overhead Fog GI Reuse & Shared Volumetric Helper for VFX
- `modulateFogColorWithWorldProbe()` normalizes local GI radiance against exact spherical-mean sky SH (`camera.irradianceSh[0] * 0.282095 / pi`) outdoors (`skyWeight = saturate(skyLum / 0.15)`) so open outdoor fog preserves `camera.fog.color` while dark rooms suppress sky-fog leaks, and scales `camera.fog.color * clamp(giRad, 0, 4)` in `blackSky` interiors.
- Opaque `resolve.slang`, `water_surface.slang`, and transparent `pbr_*` GI shaders feed their already-evaluated pixel GI irradiance (`blendedIrr` / `waterDiffuseIrr` / `worldDiff`) directly into `modulateFogColorWithWorldProbe()` inside `if (camera.fog.density > 0.0)` — zero extra probe loops, zero VGPR spill, and `0.000 ms` when fog is disabled.
- `evaluateWorldProbeVolumetricDualCascade()` provides zero-surface-bias Chebyshev-occluded dual-cascade antipodal wrap lookup (`backWeight = 0.35` for VFX sprites/ribbons, `0.5` midpoint for VFX fog); **3D VFX mesh particles** reuse surface `evaluateWorldProbeDualCascade(..., N, V)`.

### D3. Six Fragment-Only `windows_deferred` VFX GI Variants & Lazy Parallel Pipeline Pools
- Mirroring [ADR 0359](0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md) (`deferred/water_surface_gi`), add 6 fragment-only variants (`deferred/vfx_{particle,particle_soft,ribbon,ribbon_soft,mesh,gpu_particle}_gi`) with `DEFINES ATLANTIS_VFX_GI=1`, `FRAGMENT_STORAGE_BUFFER_COUNT 2` (`b10 probeParamsBuf`, `b11 probeSlots`), reusing existing vertex SPIR-Vs (`+0 VS`, `+6 FS`, `+0 CS`, `+0 Android`).
- `VfxRenderInput` and its batch structs carry optional `giPipeline` pointers; VFX record functions bind `giPipeline` + `b10/b11` only when `Renderer` supplies active `probeWorldGi` buffers. `Renderer` declares `FragmentStorageRead` on `*pwCurrProbeRes` for `DeferredBlend`, `vfx_soft_particles`, and `vfx_gpu_particles`.
- `VfxHost` allocates GI pipeline pools lazily only when `prepareForFrame(..., enableProbeGi=true)` is called (`0` GI pipelines in Legacy/Forward), preserving Vulkan's one-descriptor-write-per-pipeline invariant across multi-texture VFX batches.

## Consequences

- **Positive:** `+0 B` GPU buffer/texture VRAM; `0` new RenderGraph passes; `0` RHI/Vulkan/Android/C ABI/C#/Editor changes; unified fog GI across opaque, water, transparent PBR, and VFX; zero regression in Legacy/Forward.
- **Negative / Trade-offs:** Graphic SPIR-V ceiling rises by `+6` fragment-only desktop shaders (`258 -> 264`); `VfxHost` maintains parallel GI pipeline vectors when VFX and Probe GI are active simultaneously; midpoint height-fog sampling is single-point per pixel (smooth low-frequency GI rather than multi-step raymarched volumetric shadows).

## Alternatives Considered

1. **Adding a 4th G-Buffer RT or packing a bit into `shading` roughness/metallic:** Wastes VRAM/bandwidth or degrades quantization on every opaque pixel; `RGBA16F` `payload.a` already holds exact integers with zero cost.
2. **Raymarched 3D Froxel Fog Volume:** Requires dedicated 3D render targets (`2–6 MiB` VRAM), temporal reprojection compute passes, and new RHI 3D-texture primitives — out of scope for Wave 14B.
3. **Binding dummy WorldProbe buffers into base VFX shaders:** Would break Android (`65/0`, no fragment SSBOs on VFX) and pay fragment SSBO overhead in Legacy/Forward. Fragment-only `windows_deferred` variants keep Android and Legacy completely untouched.
