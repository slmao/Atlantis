# ADR 0407: Directional ROMA-2Z Far-Field Continuation for Bounded Cosine BOM-DDA

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Maintainer
- **Acceptance:** Maintainer joint Spec 0377 + Plan 0377 + ADR 0407 sign-off (2027-01-01)
- **Related Spec:** [Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md)
- **Amends:** [ADR 0317](0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) (D1 `kTraceMaxSteps` continuation rule)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

[ADR 0317](0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) D1 (inherited by `ProbeSurfel` in [Spec 0290](../specs/0290-persistent-surfel-gi.md) / [ADR 0326](0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md)) substituted the probe's hemisphere-averaged `currRomaIrr / π` whenever a 64-step bounded cosine BOM-DDA ray returned `kTraceMaxSteps`, intending to preserve outdoor energy without leaking sky indoors.

Wave 21 GI Algorithm Reference measurements proved that this substitution is **non-energy-conserving** whenever near-field bounce radiance differs from far-field radiance: for near-resolved hemisphere fraction $p$, $\mathbb{E}[E_{\text{DDA}}] = E_{\text{near}} + (1 - p)\,E_{\text{ROMA}}$. On open-sky or open-front scenes where diagonal `96³`/`128³` rays exhaust 64 Manhattan steps in empty space ($1 - p \approx 0.50\text{–}0.56$), `kTraceMaxSteps` rays double-count near bounce (`+30.0%` at `80×60` and `+62.8%` at `320×240` on `pbr_material_demo`, `+19.1%` on `cornell/offscreen_red` `sid=7`).

## Decision

1. **D1 — Endpoint Distance on `kTraceMaxSteps`:** `traceBomDdaBounded()` returns `res.tWorld = max(0.0, tCurr)` upon exhausting `maxSteps`, giving the exact parametric entry of the first unchecked voxel inside the BOM AABB.
2. **D2 — Directional ROMA-2Z Continuation from the DDA Endpoint:** Both `surfel_light.comp.slang` and `screen_probe_update.comp.slang` replace isotropic `romaIrr / π` backfill on `kTraceMaxSteps` with a single O(4-word) `traceRomaAxis()` bit-scan starting at `rayOrigin + dir * (hit.tWorld + 1e-4)` along the best-aligned of the 16 cached ROMA axes (`groupshared float3 gAxisW[16]`):
   - `kTraceHit` evaluates the far surface-cache voxel via `evaluateSurfaceCacheHit[Ex]` (preserving indoor occlusion and directional far-wall bounce).
   - `kTraceEscape` or `kTraceOutside` runs the existing sky / `evaluateNearToFarContinuationFast` escape path (eliminating phantom energy on black skies and preserving outdoor sky / far-cascade energy).
   - Unresolved lookup misses (`s.a <= 1e-6` or non-finite) remain excluded (`sW = 0`).
   - Continued rays keep `obsW = 0` and `aoW = 1` in `surfel_light.comp.slang`, preserving `Spec 0362`'s independent-observation, all-unresolved ROMA fallback and reliability invariants.

## Consequences

- **Positive:** Eliminates isotropic `kTraceMaxSteps` double-counting and under-counting across `ProbeSurfel` and `ProbeScreen`; stops spurious `validMismatch` sticky-rearm lock on smooth open-sky surfaces; requires `+0 B` VRAM, `+0` shaders, `+0` descriptors, and O(4-word) continuation cost.
- **Trade-offs:** The remaining `pbr_material_demo` `320×240` bias (`≈ +22%`) equals unbounded BOM-DDA and is a separate surfel cosine-estimator property. Wave 17B GPU paired reliability margins narrow slightly (thresholds amended in Spec 0377). Far-field hits beyond 64 Manhattan steps inherit 16-axis ROMA angular quantization (`<= ~20°`), matching `W-ROMA`/`S-ROMA` far-field accuracy while keeping bounded 64-step DDA latency intact.

## Alternatives Considered

- **Unbounded BOM-DDA (`maxSteps = n * 3u`):** Rejected — stalls 16-thread workgroups up to `384` steps on `128³` sky rays, breaking ADR 0317's Bistro latency budget.
- **Exclude `kTraceMaxSteps` from `ddaSumW` (`sW = 0`):** Rejected — divides near energy by $p$, amplifying bias to $E_{\text{near}} / p$ (`+120%` when $p = 0.45$).
- **Start `traceRomaAxis` from `rayOrigin`:** Rejected — `~20°` axis snap can re-hit nearby geometry already cleared by `cDir`.
