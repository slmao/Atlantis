# ADR 0410: Deterministic Fibonacci ROMA Axes and Static Buried-Origin Deferral

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** Atlantis Owner
- **Acceptance:** Human joint sign-off (2027-01-02, reviewing PR pending)
- **Related Spec:** [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md)

## Context

GI Reference error decomposition revealed two structural behavior defects in the Surface Cache / Surfel / WorldProbe pipeline:

1. `generateBoxProjectedRomaAxes` generated its 16 hemisphere axes from a single `xorshift32(20261220)` 4×4 stratified draw, leaving a `36.0°` spherical void (`min_sep = 14.0°`, `sumW_err = 22.1%`). All 1,331 World Probes and all Spec 0377 far-field continuation rays shared this biased angular grid, causing `+97%..+130%` bright spikes, `-67%` directional dropouts, and `-15%..-30%` back-wall darkening. At the same time, `screen_probe_update.comp.slang` relies on the 4×4 index layout (`((tid >> 2) + (tid & 3)) & 1`) when running 8-ray staggered checkerboard mode.
2. `computeSurfelSafeOrigin`, `computeMaintainSafeOrigin`, and `computeSafeSurfaceOrigin` returned `conf = 0.5` with a buried origin when all four normal-offset candidates `offs[0..3]` were occupied on static concave corners, causing `traceBomDdaBounded` to self-hit at `s = 0` (`tWorld = 0`) and commit `0.65`-weight backface-black radiance (`ws = 1.0`).

## Decision

1. **Band-azimuth-sorted centered Fibonacci hemisphere for the 16 ROMA axes:** `generateBoxProjectedRomaAxes` emits `cosTheta_k = (k + 0.5) / 16.0`, `phi_k = (k + 0.5) * goldenAngle + seedTwist` (`seedTwist = 0.0` for default seed `20261220U`), then sorts each 4-axis elevation band (`[4b, 4b+3]`) by azimuth `atan2(wz, wx)`. This preserves the 16-axis GPU budget and `RomaAxisGpu` layout, reduces maximum spherical hole from `36.0°` to `26.7°` (`min_sep` `14.0° → 20.7°`, `sumW_err` `22.1% → 6.5%`), and strictly improves both 8-ray `ScreenProbe` checkerboard parities (`min_sep` `14.6°/17.5° → 33.7°/33.9°`, `max_hole` `46.3° → 43.6°/43.7°`).
2. **Unify static buried-origin deferral with dynamic bodies (`conf = 0.0`) + `s = 0` self-hit rejection:** All three BOM safe-origin helpers return `conf = 0.0` whenever all `offs[0..3]` are occupied. `surfel_spawn` skips buried static candidate pixels (letting the tile select an unobstructed neighbor) and never marks `conf <= 0.01` surfels valid via seeding. `surfel_light` and `screen_probe_update` additionally discard non-continued `traceBomDdaBounded` hits with `tWorld <= 0.0` so a buried origin can never commit backface-black radiance.
3. **Scale area-light surface-cache shadow step cap with volume resolution:** `light_surfaces.comp.slang` uses `max(n + (n >> 1u), 96u)` (`144u` at `96³`, `192u` at `128³`) instead of hardcoded `48u`, eliminating mid-air shadow truncation in `64³–128³` volumes at zero cost when `areaCount == 0`.

## Consequences

### Positive

- Eliminates static concave-corner dead-black surfels (`ws = 1.0`, `gpuY = 0.0`) across all resolutions.
- Eliminates `28%–82%` area-light surface-cache shadow leakage behind occluders in `96³`/`128³` volumes.
- Cuts WorldProbe 16-axis angular quadrature error and Spec 0377 continuation directional bias with zero runtime/VRAM overhead while improving 8-ray ScreenProbe parity balance.

### Negative / Trade-offs

- Deterministic ROMA axis vectors change globally; any golden test tightly coupled to the legacy `xorshift32(20261220)` ray directions may show minor numerical shifts and must be verified.
- `light_surfaces.comp.slang` traces up to `144` (at `96³`) instead of `48` Manhattan steps on unoccluded/far-occluded area-light shadow rays (zero cost when `areaCount == 0`, e.g. Bistro).

## Alternatives Considered

- **Canonical 32-vertex icosahedron+dodecahedron axes:** Inferior minimum separation (`10.8°` vs `20.7°`), larger covering hole (`32.4°` vs `26.7°`), and worse Cornell/MeshRoom benchmark NRMSE.
- **Unsorted Fibonacci hemisphere:** Breaks 8-ray `ScreenProbe` checkerboard balance (`max_hole = 59.7°`, `sumW_err = 46.6%` per parity); per-band azimuth sorting fixes both parities at zero cost.
- **Tangential safe-origin offset for buried static corners:** Risks leaking across thin walls/partitions; rejecting buried static spawn pixels and deferring via `conf = 0.0` is simpler and leak-free.
