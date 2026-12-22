# ADR 0317 — Selective Bounded Stratified Cosine BOM-DDA Supplement in `ScreenProbe`

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0280](../specs/0280-screen-probe-selective-angular-enhancement.md)
- **Approval:** Accepted (user, 2026-12-22; joint Spec 0280 + Plan 0280 + ADR 0317 sign-off)
- **Amends:** [ADR 0300](0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) (D3 `ScreenProbe` tracing in `screen_probe_update.comp.slang`)

## Context

Wave 7A ([Spec 0278](../specs/0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md)) proved that `99.7%` of localized-emitter P95/P99 GI error (`5.38` vs. `0.015` voxel error) comes from fixed 16-axis angular undersampling. Running full-screen unbounded BOM-DDA (`384` steps) across all `16×16` tiles costs `0.516 ms` (`+0.380 ms` vs. ROMA-2Z's `0.136 ms`), whereas `75–85%` of screen tiles observe smooth hemispheres where 16-axis ROMA-2Z is already accurate within `2.6%`.

## Decision

1. **D1 — Workgroup-uniform selective 16-ray bounded stratified cosine BOM-DDA (`maxSteps = 64`) with ROMA far-field continuation.**
   - Every valid tile first executes ultra-fast 16-axis ROMA-2Z (`0.136 ms`). Only tiles triggering a workgroup-uniform predicate (`highVariance || prevCooldown > 0 || 1/4-rate discovery`) execute a coherent 16-thread (`100%` SIMD occupancy) bounded `4×4` R2-jittered cosine-weighted BOM-DDA pass (`maxSteps = 64`).
   - Rays that exhaust `maxSteps` without hitting or escaping substitute `currRomaIrr / kRomaPi` as energy-conserving far-field continuation radiance (zero sky leaks indoors, bounded worst-case trace cost).

2. **D2 — Zero-VRAM sticky angular tile tracking in `ScreenProbeAnchor::normalAndSurface.y[17..19]`.**
   - A 3-bit cooldown counter (`0..7`) is packed into unused bits `[17..19]` of the existing `48 B` `ScreenProbeAnchor::normalAndSurface.y`, refreshed to `7` whenever a tile exhibits high ROMA variance or significant ROMA-vs-DDA discrepancy (`|Δlum| > max(0.30·lum, 0.15)`), locking localized-emitter tiles onto continuous temporally-jittered cosine sampling and preventing `15 Hz` switching flicker from the `1/4`-rate discovery sweep.

## Consequences

- **Positive:** Cuts localized-emitter P95 angular error by `>= 65%`, discovers small sconces sitting between fixed ROMA axes, keeps `0 B` extra VRAM, `0` new shaders, `0` C++/RHI changes, and bounds Bistro 1080p cost to `<= +0.12 ms`.
- **Trade-offs:** Newly appearing off-axis small emitters with zero ROMA variance take up to 4 frames (`66 ms` @ 60 Hz) to be discovered by the `1/4` sweep before locking sticky.
- **Zero regression:** `Legacy`, `ProbeWorld`, analytical Cornell path, Android build, and `163/163` goldens remain unchanged.

## Alternatives Considered

- **Full-screen 16-ray BOM-DDA on every tile:** Rejected — costs `+0.380 ms` @ 1080p even on smooth ambient walls/sky where ROMA-2Z is already `3.79×` faster and within `2.6%` accuracy.
- **Rotating the 16 ROMA axes per frame:** Rejected — re-rotating all 16 `128³` bit-maps (`roma_rotate`) every frame adds compute bandwidth across the entire volume and still breaks World Probe multi-bounce coherence.
- **5-pass persistent Surfel cache (Wave 7B Surfel):** Rejected by Spec 0278 Go/No-Go gate — a 16-axis Surfel cache inherits the exact same `5.38` P95 fixed-axis angular error while adding `4–6.5 MiB` VRAM and `~0.4–0.8 ms`.
