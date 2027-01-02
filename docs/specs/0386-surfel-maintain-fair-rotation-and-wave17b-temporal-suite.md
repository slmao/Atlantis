# Spec: Fair Workgroup-Quota Surfel Rotation and 128-Frame Wave 17B Temporal Quality Suite

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Approved:** 2027-01-02 (joint human sign-off on Spec 0386 + Plan 0386 + ADR 0413)
- **Related Plan(s):** [Plan 0386](../plans/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md)
- **Related ADR(s):** [ADR 0413](../adr/0413-workgroup-quota-surfel-rotation-and-temporal-jitter-contract.md) (extends [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md) and [ADR 0412](../adr/0412-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md))

## Summary

Resolve two open Diffuse GI follow-ups prior to freezing the formal GI Reference quality baseline:
1. **Fair tight-budget `surfel_maintain` rotation (`R1`):** Eliminate the 96-CU GPU workgroup-execution-order race where a fast-exiting partial 64-thread workgroup (`g3`) plus `stickyCd > 0` (`ageSinceLit >= 2`) monopolizes `rotateBudget` slots and starves full 64-surfel groups (`g0..g2`) in `surfel_gi_gpu_tests.cpp` Step 7.
2. **Wave 17B temporal quality & 128-frame jitter suite (`R2`, Wave 22 `P2-3`):** Upgrade Wave 17B GPU verification beyond synthetic moment perturbation by adding bucketed paired-reliability diagnostics and an end-to-end 128-frame fixed-camera temporal jitter, worst-tile, post-motion ghosting, and light-step response GPU test suite.

## Motivation / Problem Statement

1. **96-CU anti-starvation workgroup race (observed on `origin/main` and PR #833):** In [surfel_maintain.comp.slang](../../shaders/diffuse_gi/surfel_maintain.comp.slang), all active 64-thread workgroups race on a single atomic `surfelMeta[kMetaUpdateRotateCount]`. When `rotateBudget` is tight (e.g. `16/frame` across `203–211` visible surfels), the partially populated tail workgroup (`g3`, `11–19/64` active lanes) exits early on inactive lanes, reaches `InterlockedAdd` first, and consumes up to all `16` rotation slots. Simultaneously, `stickyCd > 0` re-queues surfels every `2` frames even when `rotateBudget < 128u`, starving `g0..g2` (`origin/main` measured `148/203 = 0.729 < 0.75`, `g0 = 9/64`; PR #833 measured `149/211 = 0.706 < 0.75`, `g0 = 16/64`, failing `3/10` runs on AMD RX 7900 XT).
2. **Wave 22 `P2-3` temporal coverage gap:** Step 11 of [surfel_gi_gpu_tests.cpp](../../tests/vulkan_backend/surfel_gi_gpu_tests.cpp) tests paired monotonicity under synthetic FP16-overflow moments (`0x7B53`) without bucketed dominance/maturity reporting or direct multi-frame temporal luminance jitter, worst-tile variance, post-motion ghosting, and post-step convergence verification.

## Goals

- Guarantee fair cross-workgroup rotation under tight `rotateBudget` (`+0 B` VRAM, `+0` passes, `+0` descriptors, zero impact on abundant steady-state budgets `rotateBudget >= activeEst`), eliminating RX 7900 XT Step 7 anti-starvation flakes (`10/10` pass with high margin).
- Close Wave 22 `P2-3` with bucketed Wave 17B diagnostics and a fast, repeatable 128-frame fixed-camera temporal jitter + post-motion ghosting + light-step GPU test that runs cleanly under Fatal VVL + Sync on Windows RX 7900 XT and Linux Mesa `lavapipe`.

## Non-Goals

- Freezing or committing GI Reference quality baselines (handled in the subsequent Spec/PR once `R1` lands).
- Changing `surfel_spawn` placement, `surfel_light` ray counts, descriptor layouts, GPU buffer sizes, or C ABI.
- Hardware Bistro 1080p `--gate` benchmarking (`P1-7`).

## Requirements

### Functional

- **R1 (Workgroup-quota fair rotation & tight-budget sticky deferral in `surfel_maintain.comp.slang`):**
  - Declare `groupshared uint gRotateTaken;` initialized by `localId.x == 0u` followed by a workgroup-uniform `GroupMemoryBarrierWithGroupSync()` at the top of `computeMain` before any early `return`.
  - Compute active-group estimate from already-read `freeSnap = surfelMeta[kMetaFreeSnapshot]`:
    `uint activeEst = (maxSurfels > freeSnap) ? (maxSurfels - freeSnap) : 0u;`
    `uint activeGroupsEst = max((activeEst + 63u) >> 6u, 1u);`
    `uint groupQuota = max((rotateBudget + activeGroupsEst - 1u) / activeGroupsEst, 1u);`
  - Under tight rotation budgets (`rotateBudget < 128u`), gate both `stickyCd > 0u` and `((stableKey + frameIdx) & rotateMask) == 0u` rotation eligibility behind `ageSinceLit >= rotateAge` (matching the existing `rotateBudget >= 128u` guard on `samples < 20u`), leaving abundant budgets (`rotateBudget >= 128u`) bit-identical.
  - Before claiming a global rotation slot (`surfelMeta[kMetaUpdateRotateCount]`), claim a local workgroup slot via `InterlockedAdd(gRotateTaken, 1u, localSlot)` and proceed only if `localSlot < groupQuota`. Do **not** divert rotated surfels into `maintPrioBudget` (Step 7 must remain an authentic `rotateBudget` test).
  - Add CPU unit tests in [diffuse_gi_tests.cpp](../../tests/renderer/diffuse_gi_tests.cpp) verifying `groupQuota` bounds across `activeEst ∈ {1, 30, 203, 211, 2000, 32000}` and `rotateBudget ∈ {16, 64, 1536}` (pass-through `>= 64` when abundant; strictly `< rotateBudget` when `activeGroupsEst >= 2` and `rotateBudget < 64`).
- **R2 (Bucketed Wave 17B diagnostics & 128-frame temporal quality GPU suite — Wave 22 `P2-3`):**
  - In [surfel_gi_gpu_tests.cpp](../../tests/vulkan_backend/surfel_gi_gpu_tests.cpp) Step 11: preserve strict per-pair monotonicity (`ru <= rc + 1e-3f`), report paired count, drop fraction (`strictlyLowerCnt / pairedCnt`), median & P90 reliability delta (`rc - ru`), and bucketed contrast across high-irradiance/directional vs low-irradiance surfels plus cold (`age < 4`) vs warm (`age >= 8`) maturity progression.
  - Add a dedicated GPU test case (`[vulkan_backend][diffuse_gi][surfel][temporal][gpu]`) in [surfel_gi_gpu_tests.cpp](../../tests/vulkan_backend/surfel_gi_gpu_tests.cpp) at compact headless resolution (`96×72`, `bistroLocal96`, Fatal VVL + Sync clean) covering:
    1. **128-frame fixed-camera temporal stability:** After 32-frame warmup on a closed room with red emissive slab + green point light, capture `128` consecutive frames (`f = 33..160`) and measure per-pixel luminance std-dev normalized by interior mean `W`: mean std/W, P95 std/W, P99 std/W, and worst `16×16`-tile mean std/W. Assert finite output, zero surfel overflow, and empirically calibrated upper bounds derived from 5× repeated baseline runs (with explicit variance margin recorded in Plan/PR).
    2. **Post-motion ghosting check:** Pan camera laterally `0.35 m` for 8 frames, stop, and verify relative luminance convergence at frames `+1`, `+4`, `+8` toward the steady post-pan reference (`<= 10%` error by frame `+8`, zero overflow).
    3. **Light-step response & post-step stability:** Trigger `DiffuseGiLightingChange::Step` flipping spot illumination red -> green, verify `T90 <= 6` frames and bounded 16-frame post-step temporal std/W.

### Non-functional

- **Memory:** `+0 B` GPU VRAM (`+4 B` groupshared `gRotateTaken` in `surfel_maintain`).
- **Performance:** Zero extra passes or global atomics; `gRotateTaken` actually reduces global atomic contention on `surfelMeta[kMetaUpdateRotateCount]` under tight budgets. The new 128-frame test runs at `96×72` (`< 3s` on RX 7900 XT, `< 20s` on Linux `lavapipe`) so Tier 2 CI stays fast.
- **Portability:** Pure Vulkan 1.0 compute + C++20; Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1` clean on Windows and Linux `lavapipe`.

## Proposed Design

- **`shaders/diffuse_gi/surfel_maintain.comp.slang`:** Add `groupshared uint gRotateTaken;` + workgroup-uniform init barrier at top of `computeMain(uint3 tid, uint3 localId)`; compute `activeEst`/`activeGroupsEst`/`groupQuota` from `freeSnap`; apply `rotateBudget < 128u` `ageSinceLit >= rotateAge` guard to sticky/modulo rotation; gate global `InterlockedAdd(surfelMeta[kMetaUpdateRotateCount])` by `localSlot < groupQuota`.
- **`tests/renderer/diffuse_gi_tests.cpp`:** Add unit test for `groupQuota` and tight-budget rotation eligibility rules.
- **`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`:** Enhance Step 11 with bucketed diagnostics + cold/warm maturity check, and add the `96×72` 128-frame temporal jitter / post-motion ghosting / step-response test case.

## Architectural Impact

Yes — establishes the workgroup-quota fair rotation contract in `surfel_maintain` and formalizes the 128-frame Wave 17B temporal quality verification contract (`P2-3`). Recorded in [ADR 0413](../adr/0413-workgroup-quota-surfel-rotation-and-temporal-jitter-contract.md). No module boundary, buffer layout, descriptor set, or C ABI changes.

## Alternatives Considered

- **Escalate starved surfels into `maintPrioBudget`:** Would hide `rotateBudget` unfairness behind unused priority budget in Step 7 instead of fixing rotation fairness itself.
- **Deterministic two-pass prefix-sum rotation queue:** Adds a second compute pass and scratch buffer every frame; single-barrier `gRotateTaken` quota solves the 96-CU race at `+0 B` VRAM and `+0` passes.

## Testing & Verification Plan

- Unit tests: `atlantis_renderer_tests "[diffuse_gi]"` (new `groupQuota` + eligibility test).
- GPU tests (Fatal VVL + Sync): `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"` plus **10× consecutive `[diffuse_gi][surfel]`** runs (verifying `10/10` Step 7 pass rate with `relit/activeVis >= 0.75` and `relitHigh/activeVisHigh >= 0.65`, plus 5× repeatability of the 128-frame temporal metrics).
- GI regression & GI Reference: `run_gi_regression.py --mode headless` and `gi_reference/run.py --profile smoke` + `--profile full` (verifying zero regression on steady-state metrics).
- Linux CI (`Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL` with `[diffuse_gi][surfel]`, `Linux Release SDK`).

## Risks & Open Questions

- **Risk (`gRotateTaken` barrier uniformity):** `GroupMemoryBarrierWithGroupSync()` must execute before `if (rawIdx >= maxSurfels) return;`; verified under Fatal VVL + Sync on AMD RX 7900 XT and Mesa `lavapipe`.
- **Risk (128-frame test threshold calibration):** Thresholds must be calibrated from measured 5× repeated runs (not guessed) and validated on both RX 7900 XT and `lavapipe` so they catch real temporal regressions without cross-vendor flake.
- **Open questions:** None.
