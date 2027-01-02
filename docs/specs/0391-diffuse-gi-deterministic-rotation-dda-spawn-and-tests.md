# Spec: Diffuse GI Deterministic Rotation, Exact BOM-DDA, Dynamic Spawn & Temporal Test Hardening (Wave 23 PR B)

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0391](../plans/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md)
- **Related ADR(s):** [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md) (`Accepted`; extends [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md), amends [ADR 0412](../adr/0412-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md), supersedes [ADR 0413](../adr/0413-workgroup-quota-surfel-rotation-and-temporal-jitter-contract.md) D1)

## Summary

Closes all production shader, renderer, CPU reference, and GPU-test findings from the Wave 23 audit (`P1-1`, `P1-2`, `P1-3`, `P1-4`, `P1-6`, `P2-1`, `P2-2`, `P2-3`, `P2-4`) with zero new persistent VRAM (`+0 B`), zero new GPU dispatches, and full negative-test coverage proving every known failure mode is rejected.

## Motivation / Problem Statement

Wave 23 auditing at `ea2c33ed` uncovered concrete defects across Diffuse GI shaders, frozen diagnostics, CPU reference offsets, and headless GPU tests:
1. **Headless `[diffuse_gi]` layout error (`P1-6`):** `specular_gi_gpu_tests.cpp` omits `.finalColorState = ResourceState::TransferSource`, triggering `VUID-VkImageMemoryBarrier-newLayout-parameter` under headless Linux `lavapipe`.
2. **Workgroup-quota rotation underfill & starvation (`P1-1`):** `surfel_maintain`'s `activeGroupsEst` + `groupQuota` heuristic underfills sparse/tail groups (`64+64+1` at `B=129` emits only `87`) and still suffers atomic-order starvation under tight budgets (`B=16` across many full groups).
3. **Bounded BOM-DDA edge bugs (`P1-2`):** `roma_trace.slang` maps tiny negative directions (`-9e-8`) to `+1e20`, shifts external entries by `+1e-4` (skipping entry cells or overshooting `tMaxLimit`), steps one axis on exact ties (zero-length corner false hits), and omits positive-length clipped-interval checks.
4. **Dynamic `surfel_spawn` coverage starvation (`P1-3`) & `surfelStableKey` XOR symmetry (`P2-3`):** When `hasDynamicBodies == true`, odd-row tiles exit before `inQuadPhase` can occur (`0/256` regular spawn coverage) and even-row tiles lock `jitter.x` to `tileY & 1` (`128/256`); `surfelStableKey`'s XOR combination collides on symmetric coordinates (`(1,0,1)` vs `(-1,0,-1)`).
5. **Wave 17B temporal test blind spots (`P1-4`):** Fixed-camera tests inspect only the inner `64×48` ROI and self-normalize against noisy frames; motion ghosting ignores `+4` and per-frame `meta[12]`; light-step uses one-sided `>= 0.90` (blind to 10× overshoot/collapse) and accepts post-step blackout (`std=0`).
6. **Frozen-readback Hybrid leak (`P2-1`), zero-support history inflation (`P2-4`), and interior CPU bounce pullback (`P2-2`):** `readOnlyDebugFreeze` lacked RAII cleanup and still bound `screenProbeBuffers[curr]` on Hybrid; `screen_probe_update` boosted `finalConf` to `0.5` and advanced age even when both ROMA and DDA had zero support; `offsetPrimaryBounceOrigin` pulled back `1e-4` on flat interior triangles and excluded `epsN` from the `0.25 * openDist` cap.

## Goals

- Restore clean headless `[diffuse_gi]` and `[diffuse_gi][surfel]` execution under Fatal VVL + Sync (`P1-6`).
- Replace `surfel_maintain` workgroup-quota rotation with a deterministic `1024`-uint candidate bitmap + persistent cursor (`surfelMeta[13]`) scanned inside existing `surfel_tile_prefix` stage 1 (`+0 B` VRAM, `+0` dispatches, exact `min(B, E)` service, `P1-1`).
- Fix all 6 BOM-DDA geometric edge cases (`B21`–`B26`) verified against an independent FP64 ray-AABB oracle via production `roma_trace.slang` (`P1-2`).
- Fix dynamic `surfel_spawn` regular/fast decoupling (`256/256` coverage across all 4 tile parities) and upgrade `surfelStableKey` to sequential avalanche mixing (`P1-3`, `P2-3`).
- Refactor Wave 17B temporal evaluation into testable pure evaluators rejecting injected faults `B41`–`B45` (`P1-4`).
- Enforce RAII-scoped, Deferred-ProbeWorld/ProbeSurfel-only `readOnlyDebugFreeze` with zero-byte buffer mutation tests (`P2-1`), separate zero-support from valid-black observations (`P2-4`), and bound CPU `offsetPrimaryBounceOrigin` total displacement + edge-only seam pullback (`P2-2`).

## Non-Goals

- Refreshing or modifying committed quality/performance baselines (`tests/performance/gi_reference_baselines/*.json` or `tests/performance/baselines/*`).
- Adding new persistent VRAM allocations, extra RenderGraph passes, descriptor bindings, shader permutations, or C ABI changes.
- Multi-area-light hardware qualification & KL-1 doc rewrite (handled in Wave 23 PR C).

## Requirements

### Functional

- **R0 (`P1-6` — Headless `[diffuse_gi]` Restoration, `B00`):**
  - Set `.finalColorState = ResourceState::TransferSource` on headless offscreen readback bindings in `tests/vulkan_backend/specular_gi_gpu_tests.cpp` without altering `LiveViewRecordBindings` presentation defaults.
  - Both `[diffuse_gi][surfel]` and `[diffuse_gi]` pass with zero skips and zero Fatal VVL / Sync errors.

- **R1 (`P1-1` — Deterministic Candidate Bitmap & Persistent Cursor Rotation, `B11`–`B14`):**
  - Reserve `surfelMeta[13]` (`kMetaRotateCursor`) as the persistent cyclic cursor (excluded from `surfel_tile_depth`'s per-frame clear `[4..12]`; zeroed only on initial allocation, `surfelResetPending`, or scene-generation reset).
  - Reuse the physical tail `[7168, 8192)` (`1024` uints = `32768` bits) of `updateQueue` when `rotateBudget > 0` (proven disjoint from `[0, priorityBudget)` because `priorityBudget <= 6144 <= 7168` whenever `B > 0`; skip all bitmap reads/writes completely when `B == 0`, including warmup).
  - In `surfel_tile_depth`, stride-clear all `1024` bitmap uints across all dispatched threads whenever `B > 0` (safe down to `1×1` tile).
  - In `surfel_maintain`, eligible non-queued rotation candidates atomically set their bit via `InterlockedOr` into the bitmap instead of competing on `gRotateTaken` / `kMetaUpdateRotateCount`.
  - In `surfel_tile_prefix` stage 1 (256 threads), load all `1024` bitmap uints and `cursor` into registers (masking bits `>= maxSurfels`), execute `AllMemoryBarrierWithGroupSync()` before any write to `updateQueue`, compute exclusive popcount scan for total `E` and below-cursor count `c`, emit exact `min(B, E)` distinct IDs at `queue[priorityBudget + k]` where `k = (r + E - c) % E`, advance `surfelMeta[kMetaRotateCursor] = (lastId + 1u) % maxSurfels` by the single thread emitting `k == min(B, E) - 1u`, and publish `surfelMeta[kMetaUpdateRotateCount] = min(B, E)`.
  - Verify `B11`–`B14` (CPU ring-order equivalence across boundary `N`/`E`/`B`, `2048` slots in `128` frames / `32768` in `2048` frames at `B=16`, warmup `B=0` / boost / full-budget tail aliasing / single-tile / churn, and GPU full-pool + queue + cursor readback + Step 7).

- **R2 (`P1-2` — Exact Slab-Clipped Bounded BOM-DDA, `B21`–`B26`):**
  - Harden `traceBomDdaBounded` in `shaders/diffuse_gi/roma_trace.slang`: normalize input `dir` (clean `kTraceOutside` on zero/non-finite direction or invalid grid), handle strictly parallel axes (`abs(dir[a]) <= 1e-12`) via explicit slab bounds rather than `+1e20`, locate entry cell from exact `origin + dir * tEnter` (removing external `+1e-4` shift) with directional boundary tie-breaking, advance all tied axes simultaneously on exact face/edge/corner ties, and test voxel occupancy only when the positive-length clipped interval satisfies `max(tCurr, tEnter) < min(tNext, tExit, tMaxLimit)`.
  - Define `originOccupied` strictly for interior occupied origins (boundary hits leaving toward empty space never hit behind; boundary hits entering occupied space report `tWorld = 0`, `originOccupied = false`). Apply the same interval & limit check to the 64-step seam cell. Preserve `3n` shadow cap and ROMA continuation without double-settling.
  - Verify via a production-include `roma_trace.slang` GPU test against an independent FP64 ray-AABB oracle on fixed counterexamples `B21`–`B26` and seeded random differential sweeps across `64/96/128` and all 8 octants.

- **R3 (`P1-3` & `P2-3` — Dynamic Spawn Regular/Fast Decoupling & Non-Symmetric Spatial Key, `B31`–`B32`):**
  - In `shaders/diffuse_gi/surfel_spawn.comp.slang`, separate `regular = inQuadPhase` (`jStep = frameIdx >> 2u`, `cov < spawnThreshold`) from `fast = hasDynamicBodies && (((tileX + tileY) & 1u) == (frameIdx & 1u)) && !regular` (`jStep = ((tileY & 1u) == 0u) ? (frameIdx >> 2u) : (frameIdx >> 1u)`, `cov < 0.05`); early-exit only when `!regular && !fast`. Preserve buried-static pre-allocation culling, dynamic-body proximity exemptions, edge guard, and tile cap.
  - In `shaders/diffuse_gi/surfel_common.slang`, replace `surfelStableKey` XOR linear combination with sequential multiply-xorshift avalanche mixing (uint32 wrap semantics, zero slot-ID dependence).
  - Verify `B31` (`256/256` regular coverage in 16 frames across all 4 tile parities on static and dynamic scenes, `fast` strictly `cov < 0.05`, `17×19` edge safety) and `B32` (CPU/Slang parity, `(1,0,1)` vs `(-1,0,-1)` separation, bucket uniformity).

- **R4 (`P1-4` — Wave 17B Temporal Evaluation & Negative Fault Detection, `B41`–`B45`):**
  - Split Wave 17B temporal measurement, pure evaluation logic, and Catch2 assertions in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`.
  - Add: Step 3 f8 cold-state metrics + frozen same-state f16 GI/weight check; Step 11 explicit proxy/dominance naming & maturity diagnostics; fixed-camera full-frame finite check, border-ring + local-peak flicker checks, and stable brightness anchor normalization + per-frame `meta[12]` capture; post-motion readback of all frames `1..8` checking `+1`, `+4`, `+8`, worst-frame, and energy loss; light-step evaluation against an independent pre-warmed steady `Y1` with two-sided `±10%` 3-consecutive band, overshoot/collapse, and post-step blackout checks.
  - Add negative tests `B41`–`B45` feeding corrupted signals into the exact same evaluator and asserting rejection with expected failure reasons while normal runs pass.

- **R5 (`P2-1` & `P2-4` — Scoped Frozen Diagnostics & Zero-Support vs Valid-Black Separation, `B51`–`B52`):**
  - Restrict `readOnlyDebugFreeze` (`diffuse_gi.cpp`, `renderer.cpp`, `scene_render_pipeline.cpp`, `capture_scene.cpp`) to prepared, converged Deferred `ProbeWorld` / `ProbeSurfel` with RAII restoration on all exit paths; reject `ProbeHybrid` / uninitialized views before any GI state write; never run compute update passes, camera history commit, or `advanceFrame()` when frozen. Verify zero-byte mutation across all GI buffers (`B51`).
  - Separate zero-support (`coverage <= 1e-6` on `screen_probe_update` or `!hasValidCandidate` / `unsafeOrigin` on `surfel_light`) from valid-black observations (`coverage > 0`, `currIrr == 0`): zero-support never boosts `finalConf` to `0.5`, never increments valid-sample age, and withdraws current weight to fall back to WorldProbe while preserving stored history for recovery; valid-black observations decay prior irradiance normally (`B52`).

- **R6 (`P2-2` — Bounded Total Displacement & Edge-Only Seam Pullback on CPU Reference, `B61`–`B62`):**
  - Update `offsetPrimaryBounceOrigin` (`tests/renderer/diffuse_gi_oracle/cornell_scene.h`) and its call sites (`cornell_lighting_reference.cpp`, `triangle_reference.cpp`, `reference_scene.cpp`) so:
    1. Flat interior hits far from geometric boundaries use minimal FP64 normal offset only (`back = 0`), while hits near a geometric seam/boundary (non-coplanar triangle/quad edge proximity) apply cosine-weighted pullback.
    2. The combined offset `delta = geomNormal * epsN - incomingRayDir * back` is bounded by `length(delta) <= 0.25 * openDist` (with `openDist = max(primaryT - max(primaryTMin, 0.0), 0.0)`).
  - Verify `B61` (flat interior thin occluder at `z=0.01 m, x=-50 µm` not falsely occluded; `openDist=1.2 µm` total offset strictly inside remaining segment) and `B62` (all existing Cornell/mesh_room seam assertions + double-sided/thin-triangle tests). Record exact `ref_digest` diff vs committed AMD baseline and cross-check if unchanged or document 3-way comparison if changed.

### Non-functional

- `+0 B` persistent GPU VRAM, `+0` extra RenderGraph passes/dispatches, `+0` descriptor bindings, `+0` C ABI changes.
- Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1` clean on all Vulkan GPU tests and GI Reference captures.

## Proposed Design

See [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md) for the normative buffer-reuse, memory-barrier, DDA slab/tie, spawn phase, and frozen-diagnostics design decisions.

## Architectural Impact

Yes — recorded in [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md) (`Accepted`), covering:
- Reusing `updateQueue` physical tail `[7168, 8192)` + `surfelMeta[13]` persistent cursor for deterministic single-workgroup rotation selection inside `surfel_tile_prefix` stage 1 (superseding ADR 0413 D1).
- Exact slab/tie/interval-bounded BOM-DDA contract and `originOccupied` boundary semantics (amending ADR 0412).
- Scoped Deferred-ProbeWorld/ProbeSurfel-only `readOnlyDebugFreeze` contract (amending ADR 0412).

## Alternatives Considered

- **Allocate a separate 4 KiB rotation bitmap SSBO:** Adds a new GPU buffer, descriptor binding, and VRAM budget update across `surfel_tile_depth`, `surfel_maintain`, and `surfel_tile_prefix`; reusing `[7168, 8192)` inside existing `surfelMeta` `updateQueue` achieves identical determinism with `+0 B` VRAM and `+0` descriptor changes (proven disjoint for all `B > 0`).
- **Keep workgroup-quota rotation and tune heuristics:** Cannot eliminate tail-group underfill or cross-CU atomic ordering races mathematically; bitmap + persistent cursor guarantees exact `min(B, E)` and `ceil(E / B)` worst-case latency.

## Testing & Verification Plan

- Unit & CPU reference tests: `atlantis_gi_reference_tests`, `atlantis_gi_reference_scene_tests`, `atlantis_cornell_gi_oracle_tests`, `atlantis_renderer_tests "[diffuse_gi]"`, `atlantis_runtime_tests "[diffuse_gi][voxelizer]"`.
- Vulkan GPU suites (Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1`): `atlantis_vulkan_backend_gpu_tests "[diffuse_gi][surfel]"` and `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"` (covering `B00`, `B11`–`B14`, `B21`–`B26`, `B31`–`B32`, `B41`–`B45`, `B51`–`B52`).
- GI Reference comparator (using PR A's hardened `compare.py`): Windows Release `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` + `run_gi_regression.py` + Linux CI (`5/5` green).

## Risks & Open Questions

- **Risk (`ref_digest` change from `R6` / `P2-2`):** Removing interior pullback on flat faces could alter FP64 ray origins by `~1e-4 m`, potentially shifting `ref_digest` on the 5 `full` cases against the committed Spec 0387 AMD baseline. Mitigation: inspect `ref_digest` immediately after implementing `R6`; if any `full` scene digest changes, retain the committed AMD baseline untouched and report the exact 3-way comparison (`old GPU + old Ref`, `new GPU + old Ref`, `new GPU + new Ref`) for human disposition in PR B/C.
- **Risk (`surfel_tile_prefix` stage 1 aliasing):** Writing `[priorityBudget + k]` while `[7168, 8192)` overlaps when `maxUpdates > 7168` requires all 256 threads to load all 4 bitmap words into registers and execute `AllMemoryBarrierWithGroupSync()` before any write. Verified explicitly by `B13` full-budget aliasing tests and SPIR-V inspection.
