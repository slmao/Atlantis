# Plan 0362: Surfel Variance-Driven Reliability & Fixed-Cap Adaptive Probing (Wave 17B)

- **Spec:** [Spec 0362](../specs/0362-surfel-variance-reliability-and-adaptive-probing.md)
- **Status:** Approved
- **Author:** AI Agent (Wave 17B proposal)
- **Joint Human Review:** Maintainer joint sign-off on Spec 0362 + Plan 0362 (2026-12-31; renumbered `0361 -> 0362` on rebase onto `origin/main` after PR #801 claimed `0361`), authorizing implementation through verification and PR

## Objective

Implement Spec 0362 (R1–R3) inside the existing `ProbeSurfel` compute shaders, add CPU/GPU behavioral regression tests (B-01..B-06), and verify zero VRAM/shader/performance regression plus Cornell/Bistro visual quality on RX 7900 XT and Linux Headless CI.

## Milestones / Task Breakdown

1. **M1 — Shared Risk/Reliability Helpers & Shader Implementation (R1–R3):**
   - Add pure Slang helpers in `shaders/diffuse_gi/surfel_common.slang` (if helpful for readability) for directional concentration (`dominance`), pre-clamp temporal instability (`instability` with FP16 moment overflow guard and `Y_floor = 0.002`), and reliability calculation.
   - Update `shaders/diffuse_gi/surfel_light.comp.slang`:
     - Stage 2 (ROMA): compute pre-knee `sumC / sumC2 / maxC`, `romaSupport`, `riskRoma`, and R3 `extra = (riskRoma >= 0.35 && phase == 2) || (riskRoma >= 0.65 && phase == 1)` for mature static surfels (`prevAge >= 8`).
     - Stage 4 (Post-DDA & Commit): compute pre-knee `ddaSumC / ddaSumC2 / ddaMaxC`, `ddaSupport`, committed-estimator `risk` & `reliability`, support-gated mature static `rearm = runSupp && (ddaSupport >= 0.50) && (riskRoma >= 0.65 || validMismatch)`, and FP16 `meanLumSq <= 60000.0` clamping before `packHalf2`.
   - Audit `shaders/diffuse_gi/surfel_spatial_filter.comp.slang` to verify clean single-pass reliability weighting with zero double-penalty (touch only if needed).

2. **M2 — CPU & Fatal-VVL GPU Verification Tests:**
   - Extend `tests/renderer/diffuse_gi_tests.cpp` with Wave 17B unit tests covering B-01 through B-06 (concentration, partial/all-`MaxSteps` support, stable bright light vs blinking noise spike, FP16 overflow / `Y_floor`, fixed low/med/high risk 64-step probe counts `16 / 32 / 48`, low-support non-rearm).
   - Extend `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` (Section 11) with Fatal-VVL GPU readback tests verifying finite reliability & FP16 moments under bright emissive/area lights, no `relGate` holes on covered walls, confirmed-black validity, and dynamic light/object responsiveness.

3. **M3 — Build, Regression Gate, Hardware Benchmark & Visual Check:**
   - Compile Slang/SPIR-V and Release targets (`build` & `build-prof`).
   - Run `atlantis_renderer_tests`, `atlantis_shader_system_tests`, `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi]"`.
   - Run `tools/perf/run_gi_regression.py --mode full`, Bistro 1080p High & Medium GPU timestamps (`surfel_light` P95 vs Wave 17A), and `atlantis_runtime --gate --applies` / `--gate --json`.
   - Capture Cornell C2/C3 (`Direct+GI Area` / `Pure GI Card`) and Bistro Interior/Exterior renders via existing headless C ABI capture to confirm reduced wall blotches with preserved brightness, contact shadows, and zero artifacts.
   - Update Spec/Plan approval headers once authorized and open implementation PR for human merge.

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/surfel_common.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `shaders/diffuse_gi/surfel_spatial_filter.comp.slang` *(audit only; edit only if minor guard needed)*
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0362-surfel-variance-reliability-and-adaptive-probing.md` *(status update upon approval)*
- `docs/plans/0362-surfel-variance-reliability-and-adaptive-probing.md` *(status update upon approval)*
- `docs/specs/README.md` *(index update)*

## Sequencing & Dependencies

- Prerequisite: Wave 17A ([PR #800](https://github.com/slmao/Atlantis/pull/800), merged at `0276c12d`) — already on `main`.
- Order: Human joint approval of Spec 0362 + Plan 0362 → M1 → M2 → M3 → PR → Human merge.

## Verification Checklist

- [x] Unit tests: `atlantis_renderer_tests` (5,959 assertions incl. B-01..B-06) and `atlantis_shader_system_tests` (2,932 assertions; `67/279/21` Desktop, `89/3` Android) pass.
- [x] Headless GPU tests: `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi]"` pass (460,704 assertions, Fatal VVL clean `0` errors).
- [x] Hardware regression & timing: `tools/perf/run_gi_regression.py --mode full` passes (`6/6`, `gpu_span_ms p50 = 8.765 ms`); 1080p Bistro High `surfel_light p95 = 0.1062 ms` (`-7.4%`) & Medium `p95 = 0.1010 ms` (`-8.3%`); VRAM `+0 B`.
- [x] Visual check: Cornell C2 (`HP95 = 0.0000`, `mean = 0.415`), C3 (`HP95 = 0.0157`, `T95 = 0.0148`), and Bistro Interior (`HP95 = 0.0196`, `mean = 0.180`) verified with intact brightness and contact AO.
- [x] Performance gate: `atlantis_runtime --gate --applies` (`applies: true`) checked; `--gate --json` recorded honestly in PR (`exit=3` host-not-idle; no committed RX 7900 XT driver `2.0.424` baseline under `tests/performance/baselines/`).
- [ ] CI: Linux Headless CI green on PR.

## Rollback Plan

Revert the single Wave 17B commit/PR cleanly (`git revert <sha>`); Wave 17A (`0276c12d`) remains completely intact with zero schema, ABI, asset, or layout migration to unwind.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md); no deltas.
