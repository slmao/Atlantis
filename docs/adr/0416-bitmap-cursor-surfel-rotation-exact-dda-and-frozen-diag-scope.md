# ADR 0416: Deterministic Bitmap-Cursor Surfel Rotation, Exact BOM-DDA Bounds, and Scoped Frozen Diagnostics

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** slmao
- **Related Spec:** [Spec 0391](../specs/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md) (`Approved`)
- **Related ADR(s):** Extends [ADR 0326](0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md); amends [ADR 0412](0412-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md); supersedes [ADR 0413](0413-workgroup-quota-surfel-rotation-and-temporal-jitter-contract.md) D1.

## Context

Wave 23 auditing at `ea2c33ed` identified three architectural contract gaps in Diffuse GI:
1. **Surfel rotation scheduling (ADR 0413 D1):** Estimating active workgroups via `ceil(activeEst / 64)` and capping per-group writes with `gRotateTaken < ceil(rotateBudget / activeGroupsEst)` underfills sparse/tail groups (`64+64+1` at `B=129` emits only `87`) and still permits atomic-order starvation when `B < activeGroups`.
2. **BOM-DDA boundary & tie semantics (ADR 0412):** `traceBomDdaBounded` shifted external entries by `+1e-4`, replaced `|dir[a]| <= 1e-7` with `+1e20`, advanced only one axis on exact ties, and checked `tStop` after stepping rather than clipping each voxel's positive-length interval.
3. **Frozen diagnostics & dynamic spawn contracts (ADR 0412):** `readOnlyDebugFreeze` lacked an explicit mode-scope guard (leaving `ProbeHybrid`'s `currScreenProbeBuffer` bound to the unwritten slot) and `surfel_spawn` coupled dynamic checkerboard early-out with `inQuadPhase`, starving odd tile rows (`0/256` regular spawn coverage).

## Decision

1. **Zero-VRAM Candidate Bitmap & Persistent Cursor Rotation (supersedes ADR 0413 D1):**
   - `surfelMeta[13]` (`kMetaRotateCursor`) holds a persistent cyclic rotation cursor across frames (excluded from `surfel_tile_depth`'s per-frame clear of `surfelMeta[4..12]`, reset only on pool reset, rebuild, or scene-generation change).
   - When `rotateBudget = maxUpdates - priorityBudget > 0`, the existing `8192`-uint `updateQueue` physical tail `[7168, 8192)` (`1024` uints = `32768` bits) serves as a transient candidate bitmap. Disjointness invariant: `kSurfelMaxUpdates == 8192`; warmup sets `priorityBudget == maxUpdates` (`B == 0`, bitmap bypassed completely), relight boost sets `priorityBudget == 512 <= 7168`, and steady-state sets `priorityBudget == (maxUpdates * 3) / 4 <= 6144 <= 7168`.
   - `surfel_tile_depth` stride-clears all `1024` bitmap uints across all dispatched threads when `B > 0`. `surfel_maintain` marks eligible non-queued candidates via `InterlockedOr`.
   - Existing single-workgroup `surfel_tile_prefix` stage 1 (`256` threads) loads all `1024` bitmap uints and `cursor` into registers (masking bits `>= maxSurfels`), executes `AllMemoryBarrierWithGroupSync()` (device + groupshared fence preventing read/write aliasing when `priorityBudget + B > 7168`), computes popcount exclusive scan over `gScan[256]`, writes exact `min(B, E)` distinct slot IDs in cyclic order `k = (r + E - c) % E` into `updateQueue[priorityBudget + k]`, updates `surfelMeta[kMetaRotateCursor] = (lastId + 1u) % maxSurfels` on the single thread emitting `k == min(B, E) - 1u`, and publishes `surfelMeta[kMetaUpdateRotateCount] = min(B, E)`.
   - Service guarantee: `+0 B` persistent VRAM, `+0` dispatches, `+0` descriptors; every persistently eligible rotation candidate is serviced within `ceil(E / B)` rotation frames (upper-bounded by `ceil(N / B_min)` for continuous cursor and `B_min > 0`).

2. **Exact Slab-Clipped BOM-DDA & Boundary Contract (amends ADR 0412):**
   - `traceBomDdaBounded` normalizes `dir` (returning `kTraceOutside` on invalid/zero direction or grid), tests strictly parallel axes (`|dir[a]| <= 1e-12`) against slab bounds without `+1e20` sign corruption, locates the entry voxel directly from `origin + dir * tEnter` with directional boundary tie-breaking (removing the external `+1e-4` offset), advances all tied axes simultaneously on exact face/edge/corner crossings, and tests occupancy only when the positive-length clipped interval satisfies `max(tCurr, tEnter) < min(tNext, tExit, tMaxLimit)`.
   - `originOccupied` is true strictly when `origin` lies inside an occupied voxel (`tEnter == 0` and not leaving a boundary face into empty space); the 64-step seam check shares the exact same interval and `tMaxLimit` contract.

3. **Decoupled Dynamic Spawn Phases & Non-Symmetric Spatial Key:**
   - `surfel_spawn` separates `regular = inQuadPhase` (`jStep = frameIdx >> 2u`, `cov < spawnThreshold`) from `fast = hasDynamicBodies && checkerboard && !regular` (`jStep = ((tileY & 1u) == 0u) ? (frameIdx >> 2u) : (frameIdx >> 1u)`, `cov < 0.05`), guaranteeing `256/256` regular pixel coverage in 16 frames across all 4 tile parities on both static and dynamic scenes.
   - `surfelStableKey` uses sequential multiply-xorshift mixing over 1 cm quantized world coordinates and `packedNormal` (eliminating symmetric XOR collisions while preserving slot-ID independence).

4. **Scoped Frozen Diagnostics & Zero-Support Separation (amends ADR 0412):**
   - `readOnlyDebugFreeze` is restricted to prepared, converged Deferred `ProbeWorld` and `ProbeSurfel` views, wrapped in an RAII scope guard, and explicitly rejects `ProbeHybrid` (`screenProbeEnabled`) or uninitialized buffers before mutating any GI state; frozen replays execute zero compute update passes and never call `commitCameraHistory` or `advanceFrame`.
   - Zero-support frames (`coverage <= 1e-6` on `screen_probe_update`; `!hasValidCandidate` or `unsafeOrigin` on `surfel_light`) preserve stored history moments without advancing valid-sample age and withdraw current weight (`finalConf = 0`) to fall back to WorldProbe; valid-black observations (`coverage > 0`, `currIrr == 0`) remain valid observations that decay old radiance.

## Consequences

### Positive
- Eliminates GPU CU-scheduling races and sparse-group underfill in `surfel_maintain` with `+0 B` VRAM and `+0` extra dispatches.
- Guarantees exact agreement between production `roma_trace.slang` and FP64 ray-AABB intersections across entry faces, corners, parallel slabs, non-cubic grids, and `tMaxLimit`.
- Eliminates `0/256` odd-row regular spawn starvation on dynamic scenes and symmetric spatial key collisions.
- Guarantees bit-exact zero-mutation frozen diagnostics readback and sound zero-support vs valid-black separation.

### Negative / Trade-offs
- Adds 1,024-uint bitmap stride-clear (`surfel_tile_depth`), per-candidate `InterlockedOr` (`surfel_maintain`), and a 256-thread popcount scan (`surfel_tile_prefix` stage 1); hardware cost is measured explicitly on 1080p Bistro in PR C.
- Any future configuration raising `priorityBudget > 7168` while `rotateBudget > 0` must either clamp `priorityBudget <= 7168` or allocate a dedicated 4 KiB scratch tail in `surfelMeta` (enforced by static/runtime assertion).

## Alternatives Considered

- **Dedicated 4 KiB rotation bitmap buffer:** Rejected because `[7168, 8192)` in `updateQueue` is already allocated and provably disjoint from `[0, priorityBudget)` whenever `rotateBudget > 0`, avoiding extra VRAM, descriptor bindings, and RenderGraph resource plumbing.
- **Extend `readOnlyDebugFreeze` to `ProbeHybrid` now:** Rejected because `ProbeHybrid` is not part of the GI Reference 4-variant capture contract (`W-DDA/W-ROMA/S-ROMA/S-ADAPT`) and would require extra screen-probe ping-pong slot/filter contract plumbing; fail-closed rejection prevents silent misbinding without speculative scope.
