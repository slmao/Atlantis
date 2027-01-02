# ADR 0413: Workgroup-Quota Fair Surfel Rotation and 128-Frame Wave 17B Temporal Verification Contract

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** Atlantis Owner
- **Related Spec:** [Spec 0386](../specs/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md)

## Context

1. **96-CU tight-budget rotation starvation:** In `surfel_maintain.comp.slang`, all active 64-thread workgroups race on one global atomic (`surfelMeta[kMetaUpdateRotateCount]`). Under tight budgets (`rotateBudget = 16`, `203–211` visible surfels), the partially active tail group (`g3`, `11–19/64` threads) exits early on inactive lanes, reaches `InterlockedAdd` first, and consumes up to all `16` rotation slots, while `stickyCd > 0` (`ageSinceLit >= 2`) keeps re-queuing recently-lit surfels ahead of starved full groups (`g0..g2`). Both `origin/main` (`148/203 = 0.729`) and PR #833 (`149/211 = 0.706`) intermittently failed Step 7 (`>= 0.75`) on AMD RX 7900 XT.
2. **Wave 22 `P2-3` temporal verification gap:** Existing Wave 17B GPU checks validate synthetic FP16-overflow moment monotonicity without bucketed dominance/maturity reporting or direct 128-frame fixed-camera temporal jitter, worst-tile variance, post-motion ghosting, and light-step convergence checks.

## Decision

1. **Per-workgroup `gRotateTaken` quota + tight-budget sticky deferral:**
   - Initialize `groupshared uint gRotateTaken = 0u` via a workgroup-uniform barrier at the top of `surfel_maintain.comp.slang` before any early return.
   - Derive `activeGroupsEst = max(((maxSurfels - freeSnap) + 63u) >> 6u, 1u)` from the already-read `kMetaFreeSnapshot` and cap per-workgroup rotation claims at `groupQuota = max((rotateBudget + activeGroupsEst - 1u) / activeGroupsEst, 1u)` (`>= 64` and thus transparent when `rotateBudget >= activeEst`).
   - When `rotateBudget < 128u`, require `ageSinceLit >= rotateAge` for sticky and modulo rotation eligibility (matching the existing `rotateBudget >= 128u` guard on `samples < 20u`) without diverting rotation work into `maintPrioBudget`.
2. **128-frame temporal quality GPU contract (`P2-3`):**
   - Extend `surfel_gi_gpu_tests.cpp` Step 11 with bucketed dominance/maturity diagnostics and add a dedicated `96×72` headless GPU test measuring 128-frame fixed-camera luminance std/W (mean, P95, P99, worst `16×16` tile), post-motion ghosting (`+1/+4/+8` frames), and `Step` convergence (`T90 <= 6` + 16-frame stability), calibrated from repeated empirical runs and executed under Fatal VVL + Sync in Linux Tier 2 CI.

## Consequences

### Positive

- Eliminates single-workgroup starvation on wide GPUs at `+0 B` VRAM, `+0` passes, `+0` descriptors, and reduces global atomic contention while keeping abundant steady-state budgets (`rotateBudget >= 128u`) bit-identical.
- Directly gates multi-frame temporal jitter, worst-tile flickering, post-motion ghosting, and step-response stability (`P2-3`) on both hardware Vulkan and Linux `lavapipe`.

### Negative / Trade-offs

- Adds `+4 B` groupshared memory and one workgroup-uniform barrier at entry of `surfel_maintain.comp.slang`.
- Adds ~2–3 s on hardware GPU (~15–20 s on Linux `lavapipe`) to Tier 2 `[diffuse_gi][surfel]` runtime.

## Alternatives Considered

- **Escalate starved surfels to `maintPrioBudget`:** Masks `rotateBudget` unfairness behind unused priority slots rather than guaranteeing fair rotation.
- **Two-pass prefix-sum rotation scheduler:** Adds a compute pass and scratch buffer every frame for unnecessary complexity.
