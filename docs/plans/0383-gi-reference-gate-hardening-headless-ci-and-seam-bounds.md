# Plan: GI Reference Gate Hardening, Linux Headless Surfel CI, and Bounce-Origin Bounds

- **Spec:** [Spec 0383](../specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human joint sign-off (2027-01-02) authorizing Spec 0383 + Plan 0383 implementation through verification and PR

## Objective

Implement Spec 0383 to close the Wave 22 audit harness, comparator, Linux headless Surfel CI, KL-1 reporting, and CPU bounce-origin findings (`P0-1`, `P0-2`, `P0-3`, `P0-5`, `P1-1`, `P2-1`, `P2-4`, `P2-5`).

## Milestones / Task Breakdown

1. **CPU bounce-origin bounds (`R5`):**
   - Update `offsetPrimaryBounceOrigin` in `tests/renderer/diffuse_gi_oracle/cornell_scene.h` with `primaryTMin` clamping and `cosInc` scaling.
   - Pass `primaryTMin` from `triangle_reference.cpp`, `reference_scene.cpp`, and `cornell_lighting_reference.cpp`.
   - Add Wave 22 `nearZ` thin-sheet and grazing-incidence regression tests in `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`.
2. **Exact BOM voxel dimensions in capture manifest (`R3`):**
   - Add `volumeHalfExtents` / `voxelSizeXyz` to `CaptureGenerationMeta` in `tests/renderer/diffuse_gi_oracle/gi_reference_io.{h,cpp}` and populate from `surfaceUpload.config.effectiveHalfExtents()` in `tests/runtime/gi_reference/capture_scene.cpp`.
3. **Comparator, runner, and report hardening (`R1`, `R2`, `R3`):**
   - Tighten `validate_variant_effective_config`, `_parse_expected_spec`, `baseline_match_key`, and `compare_against_baseline` in `tools/perf/gi_reference/compare.py` (strict types/hashability, `probe_dims`, non-empty `driver_info`, same-row breach preservation, strict T90 provenance/status matching).
   - Extend `T90_POST_STEP_FRAMES` (`17..50`) and `run.py` `cornell_light_step` capture (`--frames 50 --capture-frames 16,17-50`), plus `right_censored` handling in `compute_t90_metric`.
   - Expand `pbr_material_demo/active` to 4 variants (`W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT`) in `compare.py` and `run.py`; update `bom_info()`, `bom_label()`, `known_limitations()`, and `report.py`.
   - Add comprehensive unit tests in `tools/perf/gi_reference/test_compare.py`.
4. **Linux headless Surfel GPU fix & Tier 2 CI (`R4`):**
   - Add `.finalColorState = ResourceState::TransferSource,` at `tests/vulkan_backend/surfel_gi_gpu_tests.cpp:933`.
   - Add `[diffuse_gi][surfel]` and clean `gi-reference` output dir handling in `tools/ci/linux/run_tier2.sh` (preserve LF endings).
5. **Docs alignment (`R3`):**
   - Update `docs/architecture/gi_reference_known_limitations.md` and register Spec 0383 in `docs/specs/README.md`.
6. **Build & verify:**
   - Rebuild affected Release targets and run all CPU reference tests, Python `test_compare.py`, Fatal VVL + Sync GPU Surfel tests, `gi_reference/run.py --profile smoke`, and `gi_reference/run.py --profile full` (verifying 4 PBR variants, 50-frame T90, exact voxel sizes, and KL-1 output).

## Files / Modules Touched (expected)

- `tests/renderer/diffuse_gi_oracle/cornell_scene.h`
- `tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.cpp`
- `tests/renderer/diffuse_gi_oracle/triangle_reference.cpp`
- `tests/renderer/diffuse_gi_oracle/gi_reference_io.h`
- `tests/renderer/diffuse_gi_oracle/gi_reference_io.cpp`
- `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
- `tests/runtime/gi_reference/reference_scene.cpp`
- `tests/runtime/gi_reference/capture_scene.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `tools/perf/gi_reference/compare.py`
- `tools/perf/gi_reference/run.py`
- `tools/perf/gi_reference/report.py`
- `tools/perf/gi_reference/test_compare.py`
- `tools/ci/linux/run_tier2.sh`
- `docs/architecture/gi_reference_known_limitations.md`
- `docs/specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md`
- `docs/plans/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Independent prerequisite before Spec B (production GI shader & determinism fixes) and before freezing any GI Reference quality baseline.

## Verification Checklist

- [x] Python unit tests (`R1`–`R3`): `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py` passes (covering all P0-1/P0-2/P2-4/P2-5 repros, `voxel_size_xyz`, and KL-1 annotations).
- [x] CPU reference unit tests (`R5`): `atlantis_gi_reference_tests`, `atlantis_cornell_gi_oracle_tests`, and `atlantis_gi_reference_scene_tests` pass (including `nearZ` thin-sheet, grazing-occluder, and Spec 0381 seam continuity tests).
- [x] Headless Surfel GPU + Fatal VVL + Sync (`R4`): `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1 atlantis_vulkan_backend_gpu_tests "[diffuse_gi][surfel]"` passes.
- [x] GI Reference end-to-end (`R2`, `R3`): `gi_reference/run.py --profile smoke` and `--profile full` exit `0` with 4 PBR variants, 50-frame T90 (`17..50`), exact `voxel_size_xyz`, and aligned KL-1 annotations.
- [ ] Linux CI (`R4`): `Docs & Script Hygiene` (LF + Markdown links), `Linux Debug (Tier 1 + Tier 2 Fatal VVL with [diffuse_gi][surfel])`, and `Linux Release SDK` all green.

## Rollback Plan

Revert the PR commit; no engine runtime code, shaders, asset formats, or C ABI contracts change.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md). No production shaders or rendering runtime paths change; Bistro 1080p performance gate is N/A.
