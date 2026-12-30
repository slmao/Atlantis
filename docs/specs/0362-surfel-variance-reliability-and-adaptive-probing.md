# Spec 0362: Surfel Variance-Driven Reliability & Fixed-Cap Adaptive Probing (Wave 17B)

- **Status:** Approved
- **Author:** AI Agent (Wave 17B proposal)
- **Created:** 2026-12-31
- **Related Plan(s):** [Plan 0362](../plans/0362-surfel-variance-reliability-and-adaptive-probing.md)
- **Approval:** Maintainer joint Spec+Plan sign-off (2026-12-31; renumbered `0361 -> 0362` on rebase onto `origin/main` after PR #801 claimed `0361`)
- **Related ADR(s):** None — see Architectural Impact (extends [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md) and [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md) without changing boundaries, ABI, or layouts)

## Summary

Upgrade persistent Surfel GI (`ProbeSurfel`, Deferred Medium/High) on top of Wave 17A ([PR #800](https://github.com/slmao/Atlantis/pull/800)) so directional energy concentration (`share`, `N_eff`), pre-clamp temporal instability (`cv`, `jump`), and independent observation support (`support`) drive per-surfel `reliability` and fixed-cap adaptive cosine BOM-DDA probing (`phase 1/2` within the existing `16 ROMA + <= 16 DDA` ceiling). Reduces localized fireflies and blotches under sparse emissive cards and sweeping area/local lights while preserving brightness, contact occlusion, dynamic responsiveness, and zero VRAM/shader/ABI overhead.

## Motivation / Problem Statement

Wave 17A fixed mature `64..67` phase cycling and separated the committed estimator from persistent probing intent, but two variance/scheduling gaps remain in `shaders/diffuse_gi/surfel_light.comp.slang`:

1. **Blind reliability weighting:** `reliability` currently multiplies only `coverage * safeOriginConf * sampleRamp` (while `maxRayShare` is computed and discarded). Noisy single-ray firefly spikes and partially unresolved `kTraceMaxSteps` estimates carry the same `1.0` neighbor weight as stable coplanar surfels inside `surfel_spatial_filter.comp.slang`.
2. **Coarse probing & sticky rearm:** Mature static surfels either wait 4 updates (`phase == 0`) or spin in continuous `sticky = 7` whenever ROMA sees `highVar`—even for a **stable** bright small light source—while low-support (`ddaSupport < 0.50`) DDA runs can still trigger spurious sticky rearm.

## Goals

- Replace the heuristic reliability score with an FP32 observation-quality metric separating **directional concentration** (`share`, `N_eff`), **pre-clamp temporal instability** (`cv`, `jump`), and **independent observation support** (`support`).
- Preserve stable bright small light sources (`dominance` high, `instability` near zero → `risk ≈ 0`) and confirmed-black surfaces (`support = 1.0`, `risk = 0`).
- Let `surfel_spatial_filter.comp.slang` down-weight noisy surfels relative to clean coplanar neighbors while keeping `relGate` saturated on covered valid geometry (no holes or IBL leaks) and keeping `resolve.slang`'s `ws < 1.0` early-out untouched.
- Reallocate cosine BOM-DDA probing within the existing `16 ROMA + <= 16 DDA` per-update cap (`16 / 32 / 48` probes per 64 mature static updates for low / medium / high `riskRoma`) and gate mature static sticky rearm on `ddaSupport >= 0.50`.

## Non-Goals

- No changes to `shaders/deferred_opaque_probe/resolve.slang` (`ws < 1.0` early-out / `B1-W` WorldProbe weight transfer deferred unless post-17B captures demonstrate unmitigated `ws == 1` outliers).
- No third ray group, global surfel sorting, new G-Buffer channels, full-screen denoising passes, or CPU per-frame readbacks.
- No offline 1,024 spp path-tracer reference renderer or heavy per-dispatch telemetry dump framework.
- No changes to `SurfelGpu` (`64 B`), `SurfelParamsGpu`, C ABI, C# SDK, `GiDebugView` (`0..10`), Forward Low, or Medium/High capacities (`16,384` / `32,768`).

## Requirements

### Functional

- **R1 — Pre-clamp Independent Observation Statistics:** Compute FP32 statistics in `surfel_light.comp.slang` strictly over independent valid observations (confirmed `kTraceHit` with finite `s.a > 1e-6` or `kTraceEscape`; excluding `kTraceMaxSteps` backfill and invalid/non-finite misses) **before** directional soft-knee clamping:
  - Per-ray weight `w_i` counted once (ROMA cosine weight already in `rW`; cosine-distributed DDA uses `obsW` without a second cosine factor), `c_i = w_i * max(0, lum(L_i))`, `S = sum(c_i)`, `share = max(c_i) / S`, `N_eff = S^2 / sum(c_i^2)` (when `S <= 1e-5`, set `dominance = 0` without division by zero).
  - Separate energy coverage from independent support:
    - `indepSupport = saturate(sumIndepW / sumIdealW)` (`sumW / sumTotalW` for ROMA; `ddaIndepW / 16.0` for DDA; confirmed-black hits have full support).
    - `energyCoverage` (`sumW / sumTotalW` for ROMA; `saturate(ddaSumW / 16.0)` including valid ROMA backfill for DDA) keeps `relGate` (`0.22`) hole-free on `kTraceMaxSteps`-heavy regions, while `indepFrac` (`1.0` for ROMA where zero backfill occurs, avoiding double-counting missing rays; `saturate(ddaIndepW / ddaSumW)` for DDA) and `risk` drive spatial neighbor contrast.
    - `kTraceMaxSteps` keeps `obsW = 0.0` (excluded from independent radiance statistics, `ddaSupport`, and sticky rearm) while contributing `aoW = 1.0, cVis = 1.0` to `contactR <= 1.5 m` Bent/AO when DDA is adopted (64 empty voxel steps prove local openness; all-`MaxSteps` still falls back to ROMA).
  - Pre-clamp temporal instability (evaluated only for mature static surfels `prevAge >= 8`, `!resetHistory`, `!dynamicLight`, `!dirty`, `!isDynamicBody`, `!nearDynamic`):
    - Guard FP16 moment overflow (`!isfinite(prevMeanSq)` or `prevMeanSq >= 60000.0` → treat as high instability `instability = 1.0`, never zero variance).
    - With fixed linear floor `Y_floor = 0.002`: `sigma = sqrt(max(prevMeanSq - prevMean^2, 0))`, `cv = sigma / max(prevMean, Y_floor)`, `jump = abs(Y_raw - prevMean) / max(max(prevMean, Y_raw), Y_floor)` using pre-clamp candidate luminance `Y_raw`.
  - Composite risk & reliability:
    - `dominance = (S > 1e-5) ? max(smoothstep(0.35, 0.70, share), 1.0 - smoothstep(1.5, 4.0, N_eff)) : 0.0`
    - `instability = max(smoothstep(0.20, 0.60, cv), smoothstep(0.15, 0.45, jump))`
    - `risk = matureStatic ? (dominance * instability) : 0.0`
    - `q = saturate((1.0 - 0.60 * risk) * (0.50 + 0.50 * indepFrac))`
    - `maturity = lerp(0.50, 1.00, saturate(float(newAge - 1u) / 7.0))`
    - `reliability = (constOverride >= 0.0) ? 1.0 : saturate(energyCoverage * safeOriginConf * maturity * q)`
  - Clamp `meanLumSq <= 60000.0` and guard `isfinite` before `packHalf2` writeback so extreme HDR peaks cannot emit FP16 `Inf/NaN`.

- **R2 — Spatial Reliability Weighting:** Reuse existing normalized coplanar bilateral weighting in `surfel_spatial_filter.comp.slang` (`nRel` and `selfRel`) with zero double-multiplication of reliability, preserving independent raw temporal history in `surfelRawIrr` and writing filtered irradiance to `surfelPool`. Verify `reliability` stays above `relGate` saturation (`0.22`) for fully supported noisy surfels (`risk = 1.0 → reliability = 0.40`) so covered patches do not leak sky/IBL while clean coplanar neighbors (`1.0`) gain `2.5×` weight contrast.

- **R3 — Fixed-Cap Risk-Adaptive Probing & Support-Gated Sticky Rearm:** Evaluate `riskRoma` **after ROMA reduction and before DDA dispatch** using ROMA's independent observations and prior valid history:
  - Immature (`prevAge < 8`), resets, dynamic lighting, dirty, or dynamic/near-dynamic surfels retain Wave 17A scheduling and cooldown verbatim.
  - Mature static surfels (`prevAge >= 8`, calm static):
    - `extra = (riskRoma >= 0.35 && phase == 2u) || (riskRoma >= 0.65 && phase == 1u)`
    - `romaStaticJump = (romaInstab >= 0.80) && (abs(romaRawIrrLum - prevMean) > max(0.35 * max(romaRawIrrLum, prevMean), 0.04))`
    - `runSupp = canRunSupp && (periodicProbe || prevKeep || (prevSticky > 0u) || highVar || extra || romaStaticJump)` (preserving `highVar` and `romaStaticJump` prevents 16-axis fixed-ROMA spatial Voronoi aliasing on surfaces lit by thin area lights or emissive cards)
    - `rearm = canRunSupp && runSupp && (ddaSupport >= 0.50) && (riskRoma >= 0.65 || validMismatch)`
  - Under fixed low / medium / high risk with calm ROMA (`highVar = false`, `romaStaticJump = false`, no rearm, `prevSticky == 0`), 64 consecutive mature static commits execute exactly `16 / 32 / 48` DDA groups respectively (`phase == 3` stays unforced after sticky expires).
  - Low-support DDA (`ddaSupport < 0.50`, including all-`MaxSteps`) never rearms sticky.

### Non-functional

- **Performance:** `tools/perf/run_gi_regression.py --mode full` passes on RX 7900 XT 1080p; steady-state `surfel_light` P95 <= 105% of Wave 17A (`0.115 ms` High / `0.110 ms` Medium) and `gpu_span_ms` p50 within baseline budget.
- **Memory:** `+0 B` resident GI VRAM across all tiers (`19,519,232 B` Desktop High Diffuse, `17,815,296 B` Medium Diffuse, `3,029,696 B` Mobile Forward Low); `SurfelGpu` stays `64 B`.
- **Portability:** Pure Vulkan 1.0 Slang compute (`+0` shaders: `67/279/21` Desktop, `89/3` Android; `+0` descriptors; `resolve.slang` stays `4` SSBOs).
- **Determinism & Stability:** Zero NaN/Inf pixels or moments across black, extreme HDR, and `MaxSteps`-heavy scenes; Fatal VVL `0` errors.

## Proposed Design

All runtime changes stay local to `shaders/diffuse_gi/surfel_light.comp.slang` (and optional small math helpers in `shaders/diffuse_gi/surfel_common.slang`):

1. **Stage 2 (ROMA Reduction):** Accumulate `sumC`, `sumC2`, `maxC` over valid ROMA rays prior to `rayKnee` compression, compute `romaSupport`, `romaDominance`, `romaInstability`, and `riskRoma` using prior `surfelPool` moments (`prevLum = unpackHalf2(gSurfel.irradianceAndStats.z)`), then evaluate the R3 `extra` & `runSupp` gate for workgroup-uniform Stage 3 dispatch.
2. **Stage 4 (Post-DDA Reduction & Writeback):** Accumulate `ddaSumC`, `ddaSumC2`, `ddaMaxC` over independent DDA rays (`obsW > 1e-6`) prior to `ddaKnee` compression; compute `ddaSupport = saturate(ddaIndepW / 16.0)`, pre-clamp `Y_raw`, `risk`, and `reliability` for the actually committed estimator (`usedDda` vs ROMA/ROMA_FALLBACK); apply R3 support-gated `rearm` for mature static surfels while preserving Wave 17A `rearm` for warmup/dynamic/dirty; clamp `meanLumSq <= 60000.0` before `packHalf2`.
3. **Spatial Filter:** Verify `surfel_spatial_filter.comp.slang` consumes the new `reliability` cleanly with zero duplicate weighting (no `resolve.slang` edit).

## Architectural Impact

**None.** No subsystem boundary, public C++/C/C# API, dependency, threading model, memory-ownership model, `SurfelGpu` (`64 B`) layout, shader count, descriptor count, or backend contract changes. All logic resides inside existing `diffuse_gi` Slang compute shaders and test suites.

## Alternatives Considered

- **`B1-W` conditional WorldProbe blend inside `resolve.slang`:** Rejected for initial Wave 17B because bypassing `if (ws < 1.0)` on `ws == 1` pixels risks regressing `DeferredResolve` VGPR occupancy and bandwidth; reconsider only if post-17B hardware renders show residual isolated `ws == 1` blotches.
- **Standalone 1,024 spp offline reference path-tracer & per-dispatch diagnostic readback buffers:** Rejected as disproportionate infrastructure overhead per `AGENTS.md` convergence rules; existing Fatal-VVL GPU readback tests, `GiDebugView`, and Cornell/Bistro captures provide sufficient falsifiable evidence.

## Testing & Verification Plan

1. **CPU Unit Tests (`tests/renderer/diffuse_gi_tests.cpp` — B-01..B-06):**
   - B-01: Uniform 16-ray (`share=1/16, N_eff=16`), single-ray spike (`share=1, N_eff=1`), confirmed black (`support=1, dominance=0`, zero div-by-zero).
   - B-02: Partial `MaxSteps` (`8/16 -> support=0.5`), all-`MaxSteps` (`support=0`, ROMA fallback, no sticky rearm).
   - B-03: Stable bright directional light (`dominance~1, instability=0 -> risk=0, reliability=1`, 16/64 probes) vs blinking noise spike (`risk~1 -> reliability=0.40`, higher probe cadence).
   - B-04: Extreme HDR FP16 moment saturation (`>= 60000`), near-zero variance, and near-black `Y_floor` finiteness.
   - B-05/B-06: Fixed low/med/high risk 64-step mature static probe counts (`16 / 32 / 48`), dynamic/dirty/warmup fast-path preservation, and `ddaSupport < 0.50` sticky-rearm suppression.
2. **Fatal-VVL GPU Tests (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp` & `[gi_baseline]`):**
   - Real SPIR-V GPU readback verifying finite FP16 moments/reliability under emissive/area lights, reliability stays `>= 0.22` on valid surfaces (zero IBL-leak regression), confirmed-black surfaces stay valid, and dynamic light/crate responsiveness holds with `0` VVL errors.
3. **Hardware Benchmark & Visual Verification (RX 7900 XT 1080p):**
   - `python tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`), Bistro High/Medium `surfel_light` P50/P95 GPU timestamps vs Wave 17A, and Cornell C2/C3 + Bistro Interior/Exterior visual/high-frequency stability check via existing headless C ABI capture.

## Risks & Open Questions

- **Risk — Over-triggering medium/high risk on noisy emissive scenes:** Mitigated by keeping `phase == 3` unforced after sticky expires, hard-capping at `<= 16 DDA` rays, and verifying Bistro High/Medium `surfel_light` P95 <= 105% of Wave 17A. Fallback tuning order if P95 regresses: disable `phase == 2` medium-risk extra probe first, then tighten mismatch rearm.
- **Risk — Dark-scene `Y_floor` sensitivity:** `Y_floor = 0.002` keeps black/dim interiors from amplifying quantization noise into `cv/jump`; validated explicitly on Bistro Interior (`ev=1.785`) and dark Cornell boxes.

## Out of Scope / Future Work

- Conditional `B1-W` WorldProbe fallback inside `resolve.slang` (only if post-17B captures still exhibit isolated `ws == 1` artifacts).
- Auto-bypassing scene EV/Bloom/LUT on false-color `GiDebugView` modes (separate small UX bugfix).
