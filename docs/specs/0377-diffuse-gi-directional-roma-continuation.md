# Spec 0377: Directional ROMA-2Z Far-Field Continuation for Bounded Cosine BOM-DDA

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0377](../plans/0377-diffuse-gi-directional-roma-continuation.md)
- **Approval:** Maintainer joint Spec 0377 + Plan 0377 + ADR 0407 sign-off (2027-01-01); R4 `320×240` criterion and the Wave 17B GPU pairing thresholds amended per maintainer decision during verification (2027-01-01).
- **Related ADR(s):** [ADR 0407](../adr/0407-directional-roma-far-field-continuation-for-bounded-cosine-dda.md) (amends [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) D1; preserves [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md) & [Spec 0362](0362-surfel-variance-reliability-and-adaptive-probing.md) layouts/invariants)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Replaces isotropic hemisphere-average `romaIrr / π` backfill on `kTraceMaxSteps` in bounded 64-step cosine BOM-DDA (`shaders/diffuse_gi/surfel_light.comp.slang` and `shaders/diffuse_gi/screen_probe_update.comp.slang`) with **directional ROMA-2Z continuation** from the DDA endpoint (`contOrigin = rayOrigin + dir * (hit.tWorld + 1e-4)` along the best-aligned of the 16 ROMA axes). Eliminates the proven energy double-counting bias (`+30.0%` at `80×60` and `+62.8%` at `320×240` on `pbr_material_demo`, `+19.1%` on open-front `cornell/offscreen_red` `sid=7`) at `+0 B` VRAM, `+0` shaders, and `+0` C++/RHI/ABI changes while keeping indoor occlusion and outdoor sky/far-cascade energy intact.

## Motivation / Problem Statement

Wave 21 GI Algorithm Reference captures independently reproduced `+30.0%` `S-ADAPT` over-brightening on `pbr_material_demo` (`W-ROMA -1.3%`, `S-ROMA -5.0%`, `S-ADAPT +30.0%`, `NRMSE 65.1%`) on both RX 7900 XT and Linux Mesa `lavapipe`. Diagnostic attribution (`80×60` + `320×240` 64-frame captures and exact DDA geometry simulation) isolated the root cause:

1. **Non-energy-conserving `kTraceMaxSteps` isotropic backfill ([ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) D1):**
   - `traceBomDdaBounded(..., 64u)` counts 3D Manhattan voxel crossings (`|Δx| + |Δy| + |Δz|`, up to `288` on `96³` and `384` on `128³`). Diagonal empty-space rays routinely exceed 64 steps (`50–56%` of cosine rays on opposing faces of `pbr_material_demo`).
   - Partitioning the cosine hemisphere into near-resolved directions $\Omega_{\text{near}}$ (mass $p$, irradiance $E_{\text{near}}$) and `kTraceMaxSteps` directions $\Omega_{\text{far}}$ (mass $1 - p$, irradiance $E_{\text{far}}$), substituting `sRad = romaIrr / π`, `sW = 1.0` yields:
     $$\mathbb{E}[E_{\text{DDA}}] = E_{\text{near}} + (1 - p)\,E_{\text{ROMA}}$$
   - Whenever near bounce dominates far radiance ($E_{\text{near}} \approx E_{\text{true}}, E_{\text{far}} \approx 0$ — open black sky, dark corridors, open-front rooms), every `kTraceMaxSteps` ray double-counts `E_ROMA`, inflating GI by up to `+(1 - p) × 100%` (`S-ADAPT/REF = 1.58×–1.64×` on `320×240` `pbr_material_demo`, matching `REF + f_max * ROMA` within `11%` across all facing bins, while away-facing bright-direct hemispheres remain `0.00000`, ruling out own-sphere voxel self-intersection).
   - Conversely, when near geometry is dark and distant sky/facades are bright ($E_{\text{near}} \approx 0, E_{\text{far}} = E_{\text{true}}$), it under-counts by `p * E_true`.
2. **Spurious sticky rearm & secondary clamp amplification:** The `+(1 - p) * E_ROMA` inflation exceeds `validMismatch` (`25%`), locking `stickyCooldown = 7` on smooth open-sky surfaces, and keeps `currLum > 1e-5` on 0-hit sparse-emitter frames so `minCurrLum` (`prevLum * 0.45`) adds another `~10%` upward bias.

## Goals

- Eliminate isotropic `romaIrr / π` double-counting on `kTraceMaxSteps` in both `ProbeSurfel` (`surfel_light.comp.slang`) and `ProbeScreen` (`screen_probe_update.comp.slang`).
- Preserve indoor sky-leak immunity (far room walls > 64 Manhattan steps away resolve via directional ROMA-2Z bit-scan, never sky fallback) and outdoor sky/Far-cascade continuity (`kTraceEscape` / `kTraceOutside` runs the existing sky / `evaluateNearToFarContinuationFast` path).
- Keep `+0 B` VRAM, `+0` shaders/permutations/descriptors, `+0` C++/RHI/C ABI changes, and neutral-or-better Bistro 1080p `surfel_light` / `gpu_busy` timing.

## Non-Goals

- Changing `maxSteps = 64u`, `traceBomDda` unbounded path, `minCurrLum` / `maxCurrLum` temporal clamp thresholds, `surfel_spatial_filter.comp.slang`, `resolve.slang`, `SurfelGpu` (`64 B`), or `Spec 0362` reliability formulas.
- Freezing an approved hardware GI quality baseline JSON in this PR.

## Requirements

### Functional

- **R1 — Endpoint Distance Reporting (`shaders/diffuse_gi/roma_trace.slang`):** `traceBomDdaBounded()` sets `res.tWorld = max(0.0, tCurr)` before returning `kTraceMaxSteps`, reporting the exact parametric distance to the entry face of the first unchecked voxel strictly inside the BOM AABB.
- **R2 — Directional ROMA-2Z Continuation in `surfel_light.comp.slang`:**
  - Cache `groupshared float3 gAxisW[16]` from Stage 1's already-loaded `axes[tid].wAndDw.xyz` (zero extra barrier, zero extra global buffer reads during axis selection).
  - On `hit.status == kTraceMaxSteps` in Stage 3: select `(bestAxis, bestSign)` maximizing `abs(dot(cDir, gAxisW[a]))`, trace `traceRomaAxis(romaWords, axes[bestAxis], bestAxis, wp.romaInfo.x, wp.romaInfo.y, rayOrigin + cDir * (hit.tWorld + 1e-4), bestSign)`:
    - `rHit.status == kTraceHit`: evaluate `evaluateSurfaceCacheHitEx(wp, rAxis, rHit, bestSign, cDir, bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance, stripCardEmissive)`; if finite and `s.a > 1e-6`, set `sRad = max(s.rgb, 0)`, `sW = saturate(s.a)`, `obsW = 0` (`cVis = 1.0`, since 64 empty Manhattan steps exceed `contactR <= 1.5 m`). Continued rays add energy/AO only and never count as independent observations, preserving Spec 0362 R1 (`kTraceMaxSteps` keeps `obsW = 0`, `aoW = 1`); they are also soft-knee compressed with the independent rays (`ddaKnee`).
    - `rHit.status == kTraceEscape || rHit.status == kTraceOutside`: execute the same sky / `evaluateNearToFarContinuationFast` escape path as `hit.status == kTraceEscape` (`sW = 1.0`, `obsW = 0`, `cVis = 1.0`).
    - Failed ROMA-2Z BOM verification (`s.a <= 1e-6` or non-finite): leave `sRad = 0, sW = 0, obsW = 0` (matching Stage 1 ROMA-2Z missing-ray semantics; all-unresolved still falls back to ROMA).
  - Keep `aoW = 1.0` for every past-bound ray (64 empty steps prove `contactR` openness even if the far lookup is unresolved), so `ddaVisSum <= ddaSumW` stays exact.
- **R3 — Directional ROMA-2Z Continuation in `screen_probe_update.comp.slang`:**
  - Apply the identical `gAxisW[16]` cache (`#if WORLD_PROBE_SURFACE_CACHE`, populated unconditionally across all 16 threads before the Stage 2 barrier) and `kTraceMaxSteps` directional `traceRomaAxis` + `evaluateSurfaceCacheHit` / shared escape continuation in Stage 3b.
- **R4 — Regression & Accuracy Acceptance:**
  - `pbr_material_demo/active` `S-ADAPT` bias at `80×60` drops from `+30.0%` to within `±15%` with lower `NRMSE` (measured `+4.1%`, `65.1% -> 44.1%`). At `320×240` the fix must be equivalent to unbounded BOM-DDA (`maxSteps = 512`; mean `Y` within `5%`) and cut bias from `+62.8%` to at most `+25%` (measured `≈ +22%–24%`, matching unbounded DDA); the residual ~`+22%` is a property of the surfel cosine-DDA estimator itself and is tracked as a separate follow-up.
  - No regression across `cornell/front`, `cornell/offscreen_red` (`sid=7` over-brightening eliminated without degrading overall `NRMSE`), `cornell_partition/front`, `mesh_room/front`, `T90`, and all control experiments (`zero_light`, `light_scale_2x`, `constant_field`).
  - Deterministic CPU estimator-model test in `tests/renderer/diffuse_gi_tests.cpp` covers near-lit/dark-far double-counting and indoor sky-leak immunity; existing Wave 17A/17B (`B-01..B-06`) CPU tests are unchanged.
  - `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` Wave 17B paired reliability thresholds are amended (`clean > 0.60`, `strictlyLowerCnt >= 2`, `unstable < clean - 0.005`; per-surfel `ru <= rc + 1e-3` and `unstable >= 0.22` unchanged): continued rays now carry true far-field radiance, so ROMA-era seeded "clean" surfels show a small genuine ROMA-vs-DDA `jump`, narrowing the paired margin without changing the direction or the `relGate` floor.

### Non-functional

- **Memory / Shaders / ABI:** `+0 B` VRAM, `+0` shaders (`67/279/21` Desktop, `89/3` Android), `+0` descriptors, `0` C++/RHI/ABI changes.
- **Performance:** Bistro 1080p `run_gi_regression.py` (`surfel_light` P95, `gpu_busy`) stays within existing budgets; Fatal VVL + Sync Validation `0` errors; existing GPU & image regression suites pass.

## Architectural Impact

**Amends [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) D1 via [ADR 0407](../adr/0407-directional-roma-far-field-continuation-for-bounded-cosine-dda.md).** No module boundary, C++/RHI/C ABI interface, buffer layout, shader count, descriptor set, or dependency changes. Reuses the same bounded-DDA → best-ROMA-axis continuation principle established in Spec 0366 (`specular_gi_trace.comp.slang`), starting from `contOrigin` rather than `rayOrigin` so already-cleared near geometry is never re-hit.

## Alternatives Considered

1. **Unbounded BOM-DDA (`maxSteps = n * 3u`, up to `384` on `128³`):** Exact, but one sky-escaping ray stalls the entire 16-thread workgroup for `150–300` iterations on Bistro `128³` (violating ADR 0317's bounded-trace cost contract).
2. **Omit `kTraceMaxSteps` from denominator (`sW = 0`):** Catastrophically worse — yields $\mathbb{E}[E_{\text{DDA}}] = E_{\text{near}} / p$, inflating `pbr_material_demo` to `~2.2×` (`+120%`).
3. **Treat `kTraceMaxSteps` as black (`0`) or direct sky escape:** Darkens outdoor sky (`0`) or leaks outdoor sky through enclosed rooms > 64 steps wide (`sky`).
4. **Start `traceRomaAxis` from `rayOrigin` instead of `contOrigin`:** Up to `~20°` ROMA axis quantization could re-hit nearby geometry already missed by `cDir`, re-introducing near-field double-counting. Starting from `contOrigin = rayOrigin + cDir * (hit.tWorld + 1e-4)` searches strictly forward past the 64-step empty segment.

## Risks & Open Questions

- **Risk — Coarse angular quantization beyond 64 Manhattan steps (`~20°` worst case across 32 signed ROMA directions):** Mitigated because `contOrigin` is already `> 64` Manhattan voxels (`2.5–8 m`) from the receiver, where ROMA's angular resolution matches `W-ROMA`/`S-ROMA` far-field accuracy.
- **Risk — Existing golden/visual drift on scenes where `kTraceMaxSteps` previously double-counted:** Verified explicitly across all GI GPU tests (`surfel_gi_gpu_tests`, `diffuse_gi_tests`), `run_gi_regression.py --mode headless`, and all 5 Wave 21 GI reference scenes; any minor expected improvement on open-sky scenes will be inspected quantitatively before merge.
