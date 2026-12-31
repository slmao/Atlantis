# ADR 0396: Pure GI Emissive Card Explicit NEE & Surface-Voxel Flag Decoupling

- **Status:** Accepted
- **Date:** 2026-12-31
- **Spec:** [Spec 0363](../specs/0363-pure-gi-emissive-card-nee.md)
- **Plan:** [Plan 0363](../plans/0363-pure-gi-emissive-card-nee.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Under [ADR 0376](0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2–D3, `WorldProbeParams[2..7]` packs up to `16` analytical `AreaLightGpu` records, but `RuntimeApplication::populateAreaLightGpuScratch()` filters out Pure GI Emissive Cards (`AffectDirect = 0, AffectGi = 1`) and relies solely on voxelizing them into `StaticVoxelSceneCache`. Because `surfel_light.comp.slang` traces `16` hemisphere rays per update, small/high-intensity Pure GI Cards (`100:1` luminance contrast) suffer Poisson zero-hit dark dimples and `ddaKnee` energy clipping. Meanwhile `SurfelGpu` (`64 B`), `SurfaceVoxelStatic` (`16 B`), shader counts (`67/279/21` Desktop, `89/3` Android), and `resolve.slang` (`4` SSBOs) are frozen at Phase 1 ceilings.

## Decisions

### D1 — Pack Pure GI Emissive Cards in `WorldProbeParams[2..7]` (Extends ADR 0376 D2–D3)

- `RuntimeApplication::populateAreaLightGpuScratch()` packs every active area light with `(flags & (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) != 0 && intensity > 0` (up to `kMaxAreaLights = 16`).
- Existing consumers (`resolve.slang`, `volumetric_fog_inject.comp.slang`, `light_surfaces.comp.slang`) retain their `kAreaLightFlagAffectDirect` gates verbatim, ensuring zero direct-light or volumetric-fog bleed from Pure GI Cards while exposing card geometry to `surfel_light.comp.slang` at `+0 B` VRAM and `+0` descriptors.

### D2 — Reserve `SurfaceVoxelStatic::albedoAndFlags` Bit 2 (`kSurfaceVoxelFlagPureGiCard = 4u`) (Extends ADR 0302 D2)

- Reserve bit 2 (`4u`) of the high flag byte in `SurfaceVoxelStatic::albedoAndFlags` (`bit 0 = doubleSided`, `bit 1 = conflict`, `bit 2 = pureGiCard`), set identically during full and dirty-column incremental voxelization of synthetic Pure GI Card instances.
- Retain full emission in `surfaceLitRadiance` so `specular_gi_trace` reflections and `world_probe_update` / `light_surfaces` secondary bounces remain untouched; in `surfel_light.comp.slang` when Pure GI Cards are active, subtract `unpackRgb9e5(st.emissiveRgb9e5)` on bit-2-flagged hits to prevent double-counting without losing mixed wall-voxel indirect bounce.

### D3 — Bounded-Cost Workgroup-Parallel Stokes + BOM-DDA NEE in `surfel_light.comp.slang`

- Evaluate exact horizon-clipped Stokes projected solid-angle irradiance (`evaluateAreaLightProjectedSolidAngle`) on Thread 0 for active Pure GI Cards, culling back-facing/out-of-range cards before ray tracing.
- Trace stratified BOM-DDA shadow visibility across all `16` workgroup threads with an adaptive cap (`16 / 8 / 4` rays/card for `1..4 / 5..8 / 9..16` cards → strictly `<= 4` BOM-DDA calls per thread), guarding against card self-occlusion via `tLimit = dist - 1.5 * voxelH` and a bit-2 self-shell check within `2.2 * voxelH`.
- When zero Pure GI Cards are active, a single workgroup-uniform check skips NEE completely (`~0.000 ms` overhead).

## Consequences

- **Positive:** Eliminates sparse Pure GI Card Poisson dimples and `ddaKnee` clipping with soft BOM-DDA area shadows, zero double-counting, intact Specular GI card reflections, `+0 B` VRAM, `+0` shaders, `+0` descriptors, and `+0` public ABI changes.
- **Trade-offs / Limits:** NEE applies to `ProbeSurfel` (Deferred Medium/High) for `<= 16` Pure GI Emissive Cards (`AffectDirect = 0, AffectGi = 1`); arbitrary emissive scene meshes and `WorldProbe`-only Low paths remain on standard surface-cache sampling; card shadow resolution is bounded by BOM voxel resolution (`64³–128³`).

## Alternatives Considered

1. **Omit Pure GI Cards from `StaticVoxelSceneCache`:** Rejected — removes card reflections from glossy surfaces in `specular_gi_trace` and breaks `WorldProbe` / Forward Low fallback.
2. **Geometric ray-card box overlap test in `surfel_light` without bit-2 voxel flag:** Rejected — cannot separate card emission from wall albedo in shared voxels when a card is flush against a wall.
3. **Separate emissive-card SSBO binding on `surfel_light`:** Rejected — unnecessary descriptor growth when `worldParamsBuf[2..7]` is already bound and sized for `16` `AreaLightGpu` entries.
