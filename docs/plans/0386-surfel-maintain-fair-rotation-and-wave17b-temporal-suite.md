# Plan: Fair Workgroup-Quota Surfel Rotation and 128-Frame Wave 17B Temporal Quality Suite

- **Spec:** [Spec 0386](../specs/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02)

## Objective

Implement Spec 0386 / ADR 0413 to eliminate the 96-CU `surfel_maintain` tight-budget anti-starvation workgroup race (`R1`) and close Wave 22 audit `P2-3` with bucketed Wave 17B diagnostics and a 128-frame temporal jitter / post-motion ghosting / step-response GPU suite (`R2`).

## Milestones / Task Breakdown

1. **Fair workgroup-quota rotation (`R1`):**
   - Update `shaders/diffuse_gi/surfel_maintain.comp.slang` with workgroup-uniform `gRotateTaken` init barrier, `activeEst`/`activeGroupsEst`/`groupQuota` calculation from `freeSnap`, tight-budget (`rotateBudget < 128u`) `ageSinceLit >= rotateAge` gate, and `localSlot < groupQuota` guard.
   - Add CPU unit test for `groupQuota` and tight-budget rotation eligibility in `tests/renderer/diffuse_gi_tests.cpp`.
2. **Bucketed Wave 17B diagnostics & 128-frame temporal GPU suite (`R2`, `P2-3`):**
   - Upgrade Step 11 in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` with bucketed paired diagnostics (count, drop fraction, median/P90 delta, high-vs-low radiance buckets) and cold (`age < 4`) vs warm (`age >= 8`) maturity progression.
   - Add dedicated `96×72` `[vulkan_backend][diffuse_gi][surfel][temporal][gpu]` test case in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` measuring 128-frame fixed-camera temporal std/W (mean, P95, P99, worst `16×16` tile), post-motion ghosting convergence (`+1/+4/+8` frames), and `Step` response (`T90 <= 6` + 16-frame post-step stability); calibrate thresholds from 5× repeated empirical measurements.
3. **Docs & index update:**
   - Mark Spec 0386 / Plan 0386 `Approved`, ADR 0413 `Accepted`, and register Spec 0386 in `docs/specs/README.md` (preserving CRLF).
4. **Build & full verification:**
   - Rebuild shaders + Release targets; run `atlantis_renderer_tests "[diffuse_gi]"`, Fatal VVL + Sync `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"`, **10× consecutive `[diffuse_gi][surfel]`** (confirming `10/10` Step 7 pass rate & measuring 128-frame temporal variance), `run_gi_regression.py --mode headless`, and `gi_reference/run.py --profile smoke` + `--profile full`.
   - Open PR and verify 5/5 Linux CI green (including `lavapipe` Tier 2 `[diffuse_gi][surfel]`).

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/surfel_maintain.comp.slang`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md`
- `docs/plans/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md`
- `docs/adr/0413-workgroup-quota-surfel-rotation-and-temporal-jitter-contract.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Depends on merged [Spec 0385](../specs/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md) (`PR #833`, `1ec12998`). Must land before the subsequent GI Reference formal quality baseline freeze so the frozen baseline captures the final `surfel_maintain` scheduling behavior.

## Verification Checklist

- [x] Unit tests (`R1`): `atlantis_renderer_tests "[diffuse_gi]"` (`1,430` assertions in 14 test cases) passes including `groupQuota`, tight-budget eligibility, and adversarial 96-CU simulation.
- [x] Anti-starvation stress (`R1`): 10× consecutive `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1 atlantis_vulkan_backend_gpu_tests "[diffuse_gi][surfel]"` pass `10/10` with zero VVL/Sync errors and `step7_relit = 1.0000`, `step7_high = 1.0000` on all 10 runs.
- [x] Wave 17B temporal suite (`R2`): Bucketed Step 11 diagnostics (`6/118` drops all in `highRad`, `coldMean = 0.4342` -> `warmMean > +0.05`) + 128-frame fixed-camera std/W (`mean ≈ 0.0215`, `p95 ≈ 0.050`, `p99 ≈ 0.068`, `worstTile ≈ 0.038`), post-motion ghosting (`err8 ≈ 0.019`), and light-step response (`T90 = 1`, `postStepMeanStd/W ≈ 0.064`) pass 10/10.
- [x] Regression & GI Reference: `run_gi_regression.py --mode headless`, full Fatal VVL `[diffuse_gi]` (`574,979` assertions in 11 test cases), and `gi_reference/run.py --profile smoke` + `--profile full` exit `0`.
- [ ] Linux CI: `Docs & Script Hygiene`, `Linux Debug (Tier 1 + Tier 2 Fatal VVL with [diffuse_gi][surfel])`, and `Linux Release SDK` all green.

## Rollback Plan

Revert the PR commit; `+0 B` VRAM, no buffer layout, descriptor, or C ABI changes.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
