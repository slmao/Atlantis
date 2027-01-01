# Plan: Diffuse GI Safe-Origin Guard, Area-Light Shadow Cap, and Uniform Fibonacci ROMA Axes

- **Spec:** [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human joint sign-off (2027-01-02) authorizing Spec 0382 + Plan 0382 + ADR 0410 implementation through verification and PR

## Objective

Implement the static buried-origin guard, `s = 0` cosine-DDA self-hit rejection, raised area-light BOM shadow step cap, and band-azimuth-sorted Fibonacci 16-axis ROMA lattice, and verify across unit tests, VVL/sync-clean GPU tests, and the GI Reference full profile.

## Milestones / Task Breakdown

1. **Static buried-origin & `s = 0` guards (`R1`, `R2`):**
   - Update `computeSurfelSafeOrigin` + static candidate buried-origin check + `safeOrigin.w <= 0.01` seeding guard in `shaders/diffuse_gi/surfel_spawn.comp.slang`.
   - Update `computeMaintainSafeOrigin` static fallback `conf = 0.0` in `shaders/diffuse_gi/surfel_maintain.comp.slang`.
   - Update `computeSafeSurfaceOrigin` fallback `conf = 0.0`, supplement `gRayOriginAndConf.w > 0.01` gate, and `hit.tWorld <= 0.0` discard in `shaders/diffuse_gi/screen_probe_update.comp.slang`.
   - Add `hit.tWorld <= 0.0` non-continued discard in `shaders/diffuse_gi/surfel_light.comp.slang`.
2. **Area-light BOM shadow step cap (`R3`):** Raise `48u` to `max(n + (n >> 1u), 96u)` in `shaders/diffuse_gi/light_surfaces.comp.slang`.
3. **Fibonacci 16-axis ROMA lattice (`R4`):** Update `generateBoxProjectedRomaAxes` in `src/runtime/src/diffuse_gi_voxelizer.cpp` to emit the band-azimuth-sorted centered Fibonacci hemisphere lattice while preserving existing signature and `RomaAxisGpu` packing.
4. **Unit tests (`R4`, `R5`):** Add isotropy (full 16-axis + both 8-ray checkerboard parities) and seed-determinism tests in `tests/runtime/diffuse_gi_voxelizer_tests.cpp`.
5. **Update docs & indices:** Mark Spec 0382, Plan 0382, and ADR 0410 approved/accepted, add Spec 0382 to `docs/specs/README.md`, and update KL-1 notes in `docs/architecture/gi_reference_known_limitations.md`.
6. **Build & verify (`R5`):** Rebuild shaders + Release binaries; run unit tests, Fatal VVL + Sync Validation GPU `[diffuse_gi]` tests, `run_gi_regression.py --mode headless`, and `tools/perf/gi_reference/run.py --profile full` (after Spec 0381) verifying before/after metrics and zero dead-black surfels.

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/surfel_spawn.comp.slang`
- `shaders/diffuse_gi/surfel_maintain.comp.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `shaders/diffuse_gi/screen_probe_update.comp.slang`
- `shaders/diffuse_gi/light_surfaces.comp.slang`
- `src/runtime/src/diffuse_gi_voxelizer.cpp`
- `tests/runtime/diffuse_gi_voxelizer_tests.cpp`
- `docs/specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md`
- `docs/plans/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md`
- `docs/adr/0410-deterministic-fibonacci-roma-axes-and-buried-origin-deferral.md`
- `docs/specs/README.md`
- `docs/architecture/gi_reference_known_limitations.md`

## Sequencing & Dependencies

Depends on [Spec 0381](../specs/0381-gi-reference-seam-bounce-origin.md) landing first so GI Reference before/after comparisons use uncorrupted seam ground truth (and to avoid PR numbering or merge conflicts).

## Verification Checklist

- [x] Unit tests (`R4`): `atlantis_runtime_tests "[diffuse_gi][voxelizer]"` passes (including new Fibonacci 16-axis + 8-ray parity isotropy and determinism checks) and `atlantis_renderer_tests "[diffuse_gi]"` passes.
- [x] Headless GPU integration & VVL + Sync clean (`R1`–`R4`): `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"` passes with `ATLANTIS_VVL_FATAL=1` and `VK_LAYER_VALIDATE_SYNC=1`.
- [x] GI regression (`R1`–`R4`): `python tools/perf/run_gi_regression.py --mode headless` passes.
- [x] GI Reference full profile (`R5`): `python tools/perf/gi_reference/run.py --profile full` exits `0`; `0` dead-black surfels across `cornell`, `cornell_partition`, `mesh_room`; `cornell` `Dark Exc p95` reduced by `>= 30%`; `cornell` and `mesh_room` NRMSE and `mesh_room` back-wall bias improved; `pbr_material_demo` (`S-ADAPT`), `offscreen_red`, T90, and all 3 controls clean (`pbr_material_demo` `W-ROMA`/`W-DDA` KL-1 behavior documented).

## Rollback Plan

Revert the PR commit; no persistent asset formats, GPU buffer layouts, or public C++ signatures change.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md). Note: Bistro 1080p performance gate is unaffected for R3 (`areaCount == 0` in Bistro) and zero-cost for R1/R2/R4; if `--gate` remains unavailable on this driver, note provenance explicitly in the PR.
