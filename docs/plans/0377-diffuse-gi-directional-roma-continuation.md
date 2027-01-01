# Plan 0377: Directional ROMA-2Z Far-Field Continuation for Bounded Cosine BOM-DDA

- **Status:** Approved
- **Spec:** [Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md)
- **ADR:** [ADR 0407](../adr/0407-directional-roma-far-field-continuation-for-bounded-cosine-dda.md)
- **Created:** 2027-01-01

## Ordered Implementation Steps

1. **Report `tWorld` on `kTraceMaxSteps` (`shaders/diffuse_gi/roma_trace.slang`):**
   - Set `res.tWorld = max(0.0, tCurr);` before returning `kTraceMaxSteps` in `traceBomDdaBounded()`.
2. **Directional ROMA-2Z continuation in `ProbeSurfel` (`shaders/diffuse_gi/surfel_light.comp.slang`):**
   - Add `groupshared float3 gAxisW[16];` and populate `gAxisW[tid] = axis.wAndDw.xyz;` in Stage 1 (before the existing barrier).
   - Replace Stage 3's `kTraceMaxSteps` isotropic `gRomaIrrAndSuppFlag.rgb / kRomaPi` backfill with best-axis `traceRomaAxis` from `rayOrigin + cDir * (hit.tWorld + 1e-4)` → `evaluateSurfaceCacheHitEx` on `kTraceHit`, or shared sky/`evaluateNearToFarContinuationFast` escape branch on `kTraceEscape`/`kTraceOutside`; continued rays keep `obsW = 0`, `aoW = 1`, and join `ddaKnee` compression.
3. **Directional ROMA-2Z continuation in `ProbeScreen` (`shaders/diffuse_gi/screen_probe_update.comp.slang`):**
   - Under `#if WORLD_PROBE_SURFACE_CACHE`, add `groupshared float3 gAxisW[16];`, populate `gAxisW[tid] = axes[tid].wAndDw.xyz;` before Stage 2's barrier, and replace Stage 3b's `kTraceMaxSteps` isotropic backfill with the matching directional `traceRomaAxis` → `evaluateSurfaceCacheHit` / shared escape path.
4. **CPU unit regression coverage (`tests/renderer/diffuse_gi_tests.cpp`):**
   - Add deterministic unit test covering: (a) `traceBomDdaBounded` `kTraceMaxSteps` endpoint continuation eliminating near-lit/dark-far double-counting (`E_est == E_true` vs old `E_true + (1-p)*E_roma`), (b) indoor far-wall > 64 steps blocking sky leak, and (c) existing Wave 17A/17B `B-01..B-06` tests untouched.
5. **Wave 17B GPU pairing thresholds (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`, approved amendment):** `clean > 0.60`, `strictlyLowerCnt >= 2`, `unstable < clean - 0.005`.
6. **Registry sync:** add the Spec 0377 row to `docs/specs/README.md`.

## Files Touched (Hard Scope Ceiling)

- `shaders/diffuse_gi/roma_trace.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `shaders/diffuse_gi/screen_probe_update.comp.slang`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0377-diffuse-gi-directional-roma-continuation.md`
- `docs/plans/0377-diffuse-gi-directional-roma-continuation.md`
- `docs/adr/0407-directional-roma-far-field-continuation-for-bounded-cosine-dda.md`
- `docs/specs/README.md`

## Verification Checklist

| Spec Req | Check | Pass Criterion |
|---|---|---|
| R1–R3 | Shader compile (`atlantis_runtime_shaders`) + Release build | `0` warnings/errors; shader count unchanged (`67/279/21`) |
| R4 | `atlantis_renderer_tests` (`diffuse_gi_tests.cpp`) | All existing `B-01..B-06` + new continuation test pass |
| R2, R4 | `atlantis_vulkan_backend_gpu_tests` (`[diffuse_gi]`, incl. Wave 17B pairing with amended thresholds) with `ATLANTIS_VVL_FATAL=1` + `VK_LAYER_VALIDATE_SYNC=1` | `0` test failures, `0` VVL / sync errors |
| R4 | `python tools/perf/gi_reference/run.py --profile full` (all 5 cases + `T90` + controls) | Exit `0`; `pbr_material_demo/active` `S-ADAPT` bias within `±15%` (was `+30.0%`; measured `+4.1%`), `NRMSE` lower (was `65.1%`; measured `44.1%`); no regression on `cornell/front`, `cornell/offscreen_red`, `cornell_partition/front`, `mesh_room/front`, `T90`, controls |
| R4 | `pbr_material_demo/active` `320×240` `S-ADAPT` vs same build with `maxSteps = 512` (disposable) and vs `Ref` | Mean `Y` within `5%` of unbounded DDA; bias `<= +25%` (was `+62.8%`); residual tracked as follow-up |
| NF | `python tools/perf/run_gi_regression.py --mode headless` & Bistro `atlantis_runtime --gate --json` | Headless regression passes; Bistro `surfel_light` P95 / `gpu_busy` neutral or better (`0` VVL errors) |
| CI | GitHub Actions `linux-ci.yml` (Mesa `lavapipe` + Fatal VVL + relocated SDK Tier 3) | All 5/5 jobs green |
