# ADR 0315 — Continuous Screen Probe Reconstruction, Depth-Derived Geometric Ray Origin & Wave 7A→7B Surfel Gate

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0278](../specs/0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md)
- **Approval:** Accepted (user, 2026-12-22; joint Spec 0278 + Plan 0278 + ADR 0315 sign-off)
- **Amends:** [ADR 0300](0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) (D3 ray origin & D4 spatial reconstruction kernel)

## Context

Wave 6 ([ADR 0307](0307-async-scrolling-multibounce-and-dynamic-roma-gi.md)) brought `128³` `ProbeHybrid` to `11.43 MiB` / `+1.324 ms` at 1080p, and `Atlantis_Wave7_Surfel_GI_Prototype.md` proposed an experimental persistent Surfel GI cache (`Wave 7B`) to address `16 px` tile seams, camera-translation swimming, and thin-wall/multi-surface errors. Code inspection showed two low-cost defects inside ADR 0300's existing `ScreenProbe` path—a truncated `2×2` Gaussian kernel (`~0.223` non-zero jump at `16 px` boundaries) with a hard `sumW < 1e-4` switch to `3×3`, and a blind `1.5·voxelH` (`18.75 cm`) shading-normal ray origin—that must be fixed and measured before deciding whether a 5-pass Surfel cache is justified.

## Decision

1. **D1 — Continuous zero-boundary `2×2` Screen Probe kernel with smooth `Cs → WorldProbe` fallback (amends ADR 0300 D4; user-approved Bistro 1080p refinement).**
   - `evaluateScreenProbeIrradiance()` replaces `exp(-1.5 * dot(dPx, dPx))` with continuous bilinear tent weights over the `2×2` `baseTile` footprint (strictly `0.0` at tile-group switch boundaries) + smooth `planeW * normW * depthW * conf` gates, and removes the redundant `3×3` fallback branch completely so low-support pixels smoothly decay `Cs = saturate(sumSupport)` to `0.0` and hand off continuously to `WorldProbe` (zero threshold pops; `-0.123 ms` faster `DeferredResolve` on 1080p Bistro vs. `+0.105 ms` wavefront divergence with `3×3`).
   - Keeps `ScreenProbeAnchorGpu` (`48 B`), `ScreenProbeParamsGpu` (`224 B`), and Fragment RO SSBO bindings `b10..13` (strictly `<= 4` per Vulkan 1.0 core minimum) unchanged.

2. **D2 — Depth-derived geometric normal & BOM-checked adaptive safe origin (amends ADR 0300 D3).**
   - `screen_probe_update.comp.slang` reconstructs the local geometric normal `geoN` from cardinal `sceneDepth` neighbor taps (`0` extra GBuffer RT) and, on real surface-cache scenes, selects the ray origin along `geoN` as the first unoccupied BOM voxel in `{0.35h, 0.70h, 1.05h, 1.45h}` (capped by `sp.camWorldPosAndBias.w`), attenuating confidence instead of blindly piercing thin geometry when all candidates are occupied.

3. **D3 — Quantitative attribution gate before Wave 7B Surfel GI.**
   - Wave 7B (`DiffuseGiMode::ProbeSurfel`) is not started until Wave 7A quantifies (a) post-fix wall-sconce `16 px` seam ratio and camera-translation temporal residual, and (b) fixed-point error split between 16-axis ROMA-2Z, 16-dir BOM-DDA, and 128-ray cosine BOM-DDA + lighting-component ablations inside existing test/oracle binaries (`0` new production shaders or CLI/RHI APIs).

## Consequences

- **Positive:** Fixes `16 px` tile seams, fallback pops, and thin-wall origin piercing at `0 B` extra VRAM and `0` new shaders; prevents misattributing kernel/origin/angular defects to Screen Probe caching.
- **Trade-offs:** Keeps single-anchor-per-tile (`16×16`) representation in Wave 7A; if Wave 7A diagnostics prove camera-translation swimming or multi-surface-per-tile mixing remains dominant, Wave 7B starts on a clean, fair Hybrid baseline.
- **Zero regression:** `Legacy`, `ProbeWorld`, RHI, RenderGraph, Android, shader ceilings, and `163/163` goldens stay unchanged.

## Alternatives Considered

- **Start persistent Surfel GI immediately without Wave 7A:** Rejected — risks spending 5 new compute passes and `4–6.5 MiB` VRAM without knowing how much error was caused by the truncated Gaussian, fixed `18.75 cm` origin, or 16 fixed ROMA directions.
- **Add a geometric-normal GBuffer attachment:** Rejected — costs `~4–8 MiB` at 1080p and touches all deferred material writers; 4-tap depth reconstruction inside `16×16` tile compute costs `< 0.01 ms` and `0 B`.
- **Keep a smooth `3×3` low-support fallback (`kFallback = 0.15`):** Rejected after Bistro 1080p `build-prof` profiling — normal-mapped/grazing pixels with `0 < sumSupport < 0.15` caused SIMD wave divergence into 9 extra SSBO loads (`DeferredResolve` `1.394` vs. `1.183 ms`, breaching the `+0.05 ms` budget), while removing `3×3` matched all `278,618` GPU assertions and interior seam/motion metrics and delivered a net `-0.084 ms` speedup over Wave 6.
