# ADR 0398: Zero-VRAM Analytic Area Light Occlusion via Shared BOM-DDA and Stratified Screen-Space Penumbra

- **Status:** Accepted
- **Date:** 2027-01-01
- **Spec:** [Spec 0365](../specs/0365-analytic-area-light-occlusion-and-soft-shadows.md)
- **Plan:** [Plan 0365](../plans/0365-analytic-area-light-occlusion-and-soft-shadows.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Under [ADR 0302](0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md) D3, [ADR 0376](0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2, and [ADR 0383](0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md) D2, analytic rectangular Area Lights (`WorldProbeParams[2..7]`) are evaluated without geometric visibility in `light_surfaces.comp.slang`, `volumetric_fog_inject.comp.slang`, and `deferred_opaque_probe/resolve.slang`. Meanwhile Phase 1 freezes `max_cs_permutations = 21`, `max_vs_fs_permutations = 279`, `android_max_cs = 3`, `deferred_resolve_fragment_ssbos = 4`, and per-tier GI/Fog VRAM budgets (`tests/performance/gi_regression_baseline.json`).

## Decisions

### D1 — Bind Existing Read-Only `bomWords` to `light_surfaces` and `volumetric_fog_inject` (Extends ADR 0302 D3 & ADR 0383 D2)

- Extend `diffuse_gi_light_surfaces` (`7 -> 8` bindings, `binding 7 = bomWords`) for both Near and Far Surface Caches (shared by Desktop Deferred and Android Mobile Forward Low) and `volumetric_fog_inject` (`8 -> 9` bindings, `binding 8 = bomWords`, gated by `kVolFogFlagHasBom = 1U << 5`), declaring RenderGraph `ComputeShaderRead` dependencies whenever the BOM resource is uploaded/rotated in-frame.
- Evaluate bounded 48-step Amanatides-Woo BOM-DDA visibility (`2` deterministic voxel-hash stratified taps per visible Area Light in `light_surfaces`; `1` temporal IGN-jittered tap in `volumetric_fog_inject`, falling back to card center when `temporalBlend == 0`) with early range/side culling and zero reads when `activeAreaLightCount == 0`.

### D2 — Stratified Screen-Space Soft Penumbra for Direct Area Lights in `resolve.slang` (Extends ADR 0376 D2)

- Keep `resolve.slang` at `4` Fragment SSBOs, `+0` new shaders, `+0` RenderGraph passes, and `+0 B` VRAM by tracing `4` stratified quadrant points on each visible `AffectDirect` Area Light against already-bound full-resolution `depthImage` (`12` IGN-jittered steps, view-clipped finite segment up to `min(0.94 * dist, 8.0 m)`, adaptive thickness `clamp(0.16 + 0.32 * travelDist, 0.16, 2.2)`).
- Skip completely when `activeAreaLightCount == 0` or the light fails `evaluateAreaLightRangeAndSide()`.

## Consequences

- **Positive:** Eliminates Area Light wall/box light bleeding in Surface Cache GI, Specular GI reflections, and Volumetric Fog beams (full 3D world-space occlusion including off-screen geometry), adds pixel-accurate soft penumbra direct shadows in Deferred scenes, and preserves `+0 B` VRAM, `67/279/21` Desktop & `89/3` Android shaders, `4` Resolve SSBOs, and `~0.000 ms` overhead on zero-Area-Light scenes.
- **Trade-offs / Limits:** Direct Area Light shadowing in `resolve.slang` is screen-space bounded (off-screen walls blocking a direct light are not visible in `depthImage`, though GI bounces, Specular reflections, and Volumetric Fog beams remain blocked in 3D via `bomWords`); Forward opaque direct shading does not evaluate `resolve.slang`.

## Alternatives Considered

1. **Dedicated half-res Compute Area Light Shadow Mask (`area_light_shadow.comp.slang`):** Rejected — breaches the `21` compute shader and `279` graphics permutation ceilings, adds `2–4 MiB` VRAM, caps per-light visibility at 4 lights in `RGBA8` (or breaches Vulkan 1.0's `4` fragment SSBO limit for 16 lights), and degrades silhouette sharpness at half resolution.
2. **Unshadowed direct Area Lights (compute BOM-DDA in `light_surfaces` & `volumetric_fog_inject` only):** Rejected — leaves visible missing shadows behind foreground objects under `AffectDirect` Area Lights such as Cornell C2.
