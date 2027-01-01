# Spec: GI Reference Corner-Seam Bounce Origin Fix

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0381](../plans/0381-gi-reference-seam-bounce-origin.md)
- **Approval:** Human joint sign-off (2027-01-02, reviewing PR pending)
- **Related ADR(s):** None — see Architectural Impact

## Summary

Fix secondary bounce ray origin construction in the CPU GI Reference path tracers (`cornell_lighting_reference`, `triangle_reference`, and `reference_scene`) so primary rays landing on an exact 1D/0D concave corner seam pull back slightly along `-rayDir` in addition to the face-normal offset, preventing secondary rays from leaking through adjacent perpendicular planes into black void.

## Motivation / Problem Statement

In canonical `4:3` even-dimension captures (including `80×60` and `40×30`), pixels on the four room-corner diagonals (`x - y == w/8` or `x + y == w - 1 - w/8`) have `|rayDir.x| == |rayDir.y|` to IEEE-754 double precision and hit the exact mathematical seam `x = ±2.775, y = ±2.775` (`20` pixels in `mesh_room/front`, `23` in `cornell/front`). All three CPU reference entry points currently offset `bounceOrigin` strictly along the hit face normal (`pos + n * eps`), leaving the orthogonal coordinate sitting on the adjacent floor/ceiling/wall plane. Secondary bounce rays heading into that adjacent surface intersect at `t <= tMin` (`1e-6`), pass through into empty void, and drop `refY` by `75%–95%` relative to adjacent same-surface pixels.

On `mesh_room/front`, all `3/3` scored `dark_pixels` (`(64,54)`, `(66,56)`, `(69,59)`) are caused by this reference leak, producing a spurious `Dark Exc` of `17.3%–19.6%` across every GPU variant. On `cornell/front`, `12/134` dark pixels sit on these seams (`mean_de = 12.26%` vs `5.93%` off-seam).

## Goals

- Eliminate corner-seam secondary-ray leakage in both analytic and BVH CPU GI Reference tracers.
- Unify primary bounce-origin offsetting across `cornell_lighting_reference.cpp`, `triangle_reference.cpp`, and `reference_scene.cpp` via one shared helper so analytic/BVH parity (`matchedNrmse <= 0.001`) is preserved.
- Add targeted unit tests asserting both seam-continuity (no abrupt `> 50%` luminance drop against same-surface neighbors) and analytic/BVH parity.

## Non-Goals

- Modifying GPU shaders, voxelizer, or production renderer behavior (scoped in a dedicated follow-up Spec).
- Changing `offsetRayOrigin(point, geomNormal, sideSign)` used by shadow rays and existing unit tests.
- Altering `compare.py` metric definitions or `80×60` surfel coverage behavior.

## Requirements

### Functional

- **R1 (Shared primary bounce-origin helper):** Add `offsetPrimaryBounceOrigin(Vec3 point, Vec3 geomNormal, Vec3 incomingRayDir, double primaryT)` in [cornell_scene.h](../../tests/renderer/diffuse_gi_oracle/cornell_scene.h) returning `point + geomNormal * epsN - incomingRayDir * back`, where `epsN = 1e-6 + 64 * DBL_EPSILON * max(1, |x|, |y|, |z|)` and `back = min(1e-4, 0.25 * max(primaryT, 0.0))`.
- **R2 (Unified reference adoption):** All three CPU single-bounce integrators — [cornell_lighting_reference.cpp](../../tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.cpp), [triangle_reference.cpp](../../tests/renderer/diffuse_gi_oracle/triangle_reference.cpp), and [reference_scene.cpp](../../tests/runtime/gi_reference/reference_scene.cpp) — must use `offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t)` for secondary bounce rays.
- **R3 (No thin-geometry or camera-crossing regression):** Because `(eye, pos)` is guaranteed empty up to `primary.t`, `back <= 0.25 * primary.t` must never cross behind the camera or through an intervening occluder.
- **R4 (Seam continuity & parity):** On `mesh_room/front` (`80×60`) and `cornell/front` (`40×30` and `80×60`), exact diagonal-seam red/green wall pixels must retain `>= 0.70×` the luminance of their immediate same-surface neighbor (eliminating the `75%–95%` drop), while `40×30` and `80×60` analytic-vs-BVH parity checks (`matchedNrmse <= 0.001`, corner pixel `<= 1e-4`) continue to pass.

### Non-functional

- **Performance:** Negligible (three scalar FMA operations per primary pixel, outside the SPP loop).
- **Memory:** Zero additional allocations.
- **Portability:** Pure standard C++20 FP64 math; identical on Windows and Linux.

## Proposed Design

1. Define `offsetPrimaryBounceOrigin` inline in `tests/renderer/diffuse_gi_oracle/cornell_scene.h` (already included by all three reference translation units; zero build-graph changes).
2. Replace `pos + n * 1e-4` in `cornell_lighting_reference.cpp` and `offsetRayOrigin(pos, n, 1.0)` in `triangle_reference.cpp` and `reference_scene.cpp` with `offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t)`.
3. Keep `offsetRayOrigin(point, geomNormal, sideSign)` in `triangle_bvh.cpp` unchanged for direct-light shadow rays.
4. Extend `gi_reference_tests.cpp` and `reference_scene_tests.cpp` to assert seam continuity on `40×30` Cornell (`(33,28)`) and `80×60` `mesh_room` (`(64,54)`, `(66,56)`, `(69,59)`), and verify `run.py --profile full` end-to-end.

## Architectural Impact

None. Changes are confined strictly to test/reference harness files under `tests/renderer/diffuse_gi_oracle/` and `tests/runtime/gi_reference/`. No engine module boundary, public API, shader, dependency, or data format changes.

## Alternatives Considered

- **Supersampling / jittering primary camera rays:** Breaks 1:1 pixel-center alignment with GPU G-buffer `surface_id` alignment checks (`interiorMatchRate >= 0.999`).
- **Slightly shifting camera or room half-extent:** Hides the bug only for one resolution/aspect ratio instead of fixing arbitrary concave corners in triangle meshes.
- **Setting secondary `tMin = 0`:** Causes self-intersection with the primary triangle itself under floating-point rounding.

## Testing & Verification Plan

- Unit tests: `atlantis_renderer_tests "[gi_reference]"` and `atlantis_runtime_tests "[gi_reference]"` (including new seam continuity checks and existing analytic/BVH parity, thin-slab, zero-light, and albedo-linearity checks).
- End-to-end GI Reference harness: `python tools/perf/gi_reference/run.py --profile full` verifying exit `0`, zero invariant failures, and elimination of the `mesh_room/front` diagonal-seam luminance drop and spurious `17%–20%` `Dark Exc`.
- Python unit tests: `python -m unittest tools/perf/gi_reference/test_compare.py`.

## Risks & Open Questions

- **Risk:** Updating reference bounce origins changes reference pixel values at the ~20–23 previously broken seam pixels (and by `< 0.01%` elsewhere due to unifying `1e-4` vs `1e-6` normal offset). No committed GI quality baseline exists yet (`Quality: unbaselined`), so no baseline invalidation occurs.
- **Open questions:** None.

## Out of Scope / Future Work

- Production GI shader fixes (buried static surfel safe origin, 48-step area-light shadow truncation, uniform 16-axis ROMA directions) are scoped in a dedicated follow-up Spec.
- Locking an approved GI Reference baseline after Specs 0381–0382 land.
