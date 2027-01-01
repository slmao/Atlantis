# Plan: GI Reference Corner-Seam Bounce Origin Fix

- **Spec:** [Spec 0381](../specs/0381-gi-reference-seam-bounce-origin.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human joint sign-off (2027-01-02) authorizing Spec 0381 + Plan 0381 implementation through verification and PR

## Objective

Implement the unified primary-ray pullback bounce origin in all three CPU GI Reference path tracers and verify seam continuity, analytic/BVH parity, and end-to-end `gi_reference` full-profile metrics.

## Milestones / Task Breakdown

1. **Add shared helper (`R1`):** Add inline `offsetPrimaryBounceOrigin` in `tests/renderer/diffuse_gi_oracle/cornell_scene.h`.
2. **Adopt in all three reference tracers (`R2`, `R3`):** Switch bounce-ray origin construction in `cornell_lighting_reference.cpp`, `triangle_reference.cpp`, and `reference_scene.cpp` to `offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t)`.
3. **Add seam-continuity regression tests (`R4`):** Extend `gi_reference_tests.cpp` (`40×30` Cornell corner `(33,28)` continuity alongside existing analytic/BVH parity) and `reference_scene_tests.cpp` (`80×60` `mesh_room` seam pixels `(64,54)`, `(66,56)`, `(69,59)` continuity).
4. **Update documentation indices:** Add Spec 0381 and Plan 0381 rows to `docs/specs/README.md` and `docs/plans/README.md`.
5. **Verify:** Build Release test/reference targets, run unit tests (`[gi_reference]`, `test_compare.py`), and run `tools/perf/gi_reference/run.py --profile full` to verify clean exit `0` and seam-leak elimination.

## Files / Modules Touched (expected)

- `tests/renderer/diffuse_gi_oracle/cornell_scene.h`
- `tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.cpp`
- `tests/renderer/diffuse_gi_oracle/triangle_reference.cpp`
- `tests/runtime/gi_reference/reference_scene.cpp`
- `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
- `tests/runtime/gi_reference/reference_scene_tests.cpp`
- `docs/specs/0381-gi-reference-seam-bounce-origin.md`
- `docs/plans/0381-gi-reference-seam-bounce-origin.md`
- `docs/specs/README.md`
- `docs/plans/README.md`

## Sequencing & Dependencies

No external dependencies. Lands before the follow-up production GI fixes so subsequent GPU GI verification uses uncorrupted reference ground truth.

## Verification Checklist

- [x] Unit tests (`R1`–`R4`): `atlantis_gi_reference_tests` (`359,898` assertions in `8` test cases) and `atlantis_cornell_gi_oracle_tests` (`114,886` assertions in `5` test cases) pass, including `40×30` and `80×60` analytic-vs-BVH parity and corner-seam continuity.
- [x] Unit tests (`R2`, `R4`): `atlantis_gi_reference_scene_tests` (`84` assertions in `7` test cases) passes, including `mesh_room` `80×60` diagonal-seam continuity at `(64,54)`, `(66,56)`, `(69,59)`.
- [x] Python unit tests: `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py` passes (`9/9`).
- [x] Headless integration / GI Reference full profile: `python tools/perf/gi_reference/run.py --profile full` exits `0`, all 3 control experiments pass, and `mesh_room/front` no longer exhibits the 3 fake diagonal-seam dark pixels (`Dark Exc`: `17.3%–19.6%` → `N/A`, `0` dark pixels).
- [x] Vulkan Validation Layers clean: N/A for CPU-only reference code (`run.py` GPU capture uses unchanged shaders; no shader edits).

## Rollback Plan

Revert the PR commit; `offsetRayOrigin` is untouched so no other callers are affected.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md). No GPU/shader files are modified; VVL delta is N/A.
