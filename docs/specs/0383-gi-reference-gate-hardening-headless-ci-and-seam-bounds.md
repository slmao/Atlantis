# Spec: GI Reference Gate Hardening, Linux Headless Surfel CI, and Bounce-Origin Bounds

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0383](../plans/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md)
- **Approval:** Human joint sign-off (2027-01-02)
- **Related ADR(s):** None (enforces [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) baseline/provenance contracts; amends [Spec 0374](0374-gi-algorithm-reference-wave21d-audit-hardening.md), [Spec 0379](0379-gi-reference-bom-resolution-bias-annotation.md), and [Spec 0381](0381-gi-reference-seam-bounce-origin.md))

## Summary

Close the GI Reference comparator, Linux headless GPU test, and CPU reference bounce-origin defects identified by the independent Wave 22 audit (`579e0a9f`: P0-1, P0-2, P0-3, P0-5, P1-1, P2-1, P2-4, P2-5) as the prerequisite batch before production shader fixes (Spec B) and formal GI Reference quality baseline freeze.

## Motivation / Problem Statement

Independent adversarial review of commits `aae09844..579e0a9f` proved five harness/verification blockers and one CPU reference counterexample:

1. **Comparator false passes and crash paths (P0-1, P0-2, P2-5):** `tools/perf/gi_reference/compare.py` allows `driver_info == None == None` under `--require-baseline`, omits `probe_dims` from `baseline_match_key`, accepts missing baseline `t90_frames` even when current T90 timed out, drops confirmed same-row metric `breaches` when another field is in `missing_metrics`, and throws `TypeError` instead of returning exit `2` on non-hashable JSON types (e.g. list `driver_info`).
2. **T90 observation window boundary (P2-4):** `run.py` captures 32 post-step frames (`f0017..f0048`), but `compute_t90_metric` requires 3 consecutive frames within `10%`, so convergence starting at step `31` or `32` is misclassified as `not_converged (>32)`.
3. **Incomplete PBR `full` matrix and approximate BOM voxel size (P0-3, P2-1):** `full` runs only `W-ROMA`/`S-ADAPT` on `pbr_material_demo` (omitting `W-DDA`/`S-ROMA`), `bom_info()` estimates `dims[0] * spacing / n` (10% off on `pbr_material_demo`, -8.3% off on `cornell`) instead of true `2 * halfExtents / n`, and `compare.py` KL-1 annotations diverge from `docs/architecture/gi_reference_known_limitations.md` (which also overstates an unverified `+0.6%` CPU-model split and conflates `h·√3/2` center distance with voxel corner reach).
4. **Linux headless Surfel GPU test crash & CI gap (P0-5, P2-5):** `tests/vulkan_backend/surfel_gi_gpu_tests.cpp:933` omits `.finalColorState = ResourceState::TransferSource`, triggering Fatal VVL `VUID-VkImageMemoryBarrier-newLayout-parameter` (`VK_IMAGE_LAYOUT_PRESENT_SRC_KHR` without swapchain) on headless Linux before Wave 17B assertions run; `tools/ci/linux/run_tier2.sh` did not run `[diffuse_gi][surfel]` and reuses a fixed `gi-reference` output path.
5. **CPU bounce-origin pullback edge cases (P1-1):** `offsetPrimaryBounceOrigin` pulls back up to `min(1e-4, 0.25 * primaryT)` without subtracting `primaryTMin` or scaling by incidence cosine, so it can cross a `nearZ`-clipped thin occluder (`50 µm`) or shift `100 µm` tangentially across a micro-occluder at grazing incidence.

## Goals

- Eliminate every identified false-pass, swallowed-regression, and uncaught-exception path in `compare.py` / `run.py` before any baseline is frozen.
- Make Linux headless Surfel + Wave 17B GPU tests pass cleanly under Fatal VVL and run in Linux Tier 2 CI.
- Expose exact per-axis BOM voxel dimensions (`volume_half_extents`, `voxel_size_xyz`) and all 4 variants on `pbr_material_demo` in `full`, with accurate KL-1 documentation and report annotations.
- Bound `offsetPrimaryBounceOrigin` strictly to the unclipped primary segment `(primaryTMin, primaryT)` with grazing pullback scaling while preserving Spec 0381 seam continuity.

## Non-Goals

- Production GI shader fixes (Spec 0377 continuation seam, AO denominator, area-light `tLimit`, `surfel_spawn` jitter/buried-slot lifecycle, `roma_trace`/`screen_probe_update`, non-default Fibonacci seed parity, S-ADAPT multi-run variance) — scoped to follow-up Spec B.
- Freezing or committing a formal GI Reference quality baseline JSON.
- Multi-process cross-invocation file locking for concurrent `gi_reference` writers (single-writer staging remains documented as single-process).
- Bistro 1080p hardware `--gate` benchmarking.

## Requirements

### Functional

- **R1 (Strict baseline & schema validation — P0-1, P0-2, P2-5):**
  - `validate_variant_effective_config` in [compare.py](../../tools/perf/gi_reference/compare.py) requires non-empty string `driver_info`, `build_config`, `platform`, and a 3-element positive integer list `probe_dims` on every GPU frame; malformed types produce data errors (exit `2`), never uncaught exceptions.
  - `compare_against_baseline` validates types/hashability of all baseline row and T90 key fields (returning exit `2` on invalid types instead of `TypeError`), validates `run_manifest.json` partial `seeds` as strict int, and extends `baseline_match_key` with `tuple(probe_dims)` (and `tuple(volume_half_extents)` when present on both sides).
  - Same-row regression preservation: evaluate all applicable metric thresholds and append every violation to `reg_fails` *before* recording `missing_metrics` incompatibility, so confirmed regressions always return exit `1` (never downgraded to `0`/`3` by a missing sibling metric).
  - T90 baseline matching binds `(case, camera, variant, base_case, resolution, input_id, gpu_name, driver_info, build_config, platform, probe_dims, probe_spacing, roma_resolution)` and requires explicit baseline `status` (`converged`, `not_converged`, `right_censored`) and strict-int `t90_frames` when `status == "converged"`; missing/malformed baseline T90 fields fail loudly (`2` for invalid schema, `3` under `--require-baseline` for incompatible/missing provenance, `1` for timeout/step regression).
- **R2 (T90 observation window boundary — P2-4):**
  - Extend `cornell_light_step` capture in [run.py](../../tools/perf/gi_reference/run.py) from `48` to `50` frames (`16,17-50`, steps `1..34`) and update `T90_POST_STEP_FRAMES` in `compare.py` (`17..50`) so every step `1..32` has a full 3-frame confirmation window.
  - In `compute_t90_metric`, if no 3-frame window confirms by step `<= 32` and `max_step < 34` while step `31` or `32` entered the `10%` tolerance band, emit `status = "right_censored"` instead of `not_converged`.
- **R3 (PBR 4-variant `full` matrix, exact BOM voxel dimensions, and KL-1 alignment — P0-3, P2-1):**
  - Expand `pbr_material_demo/active` in `FULL_EXPECTED` (`compare.py`) and `run.py` to all four variants: `W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT`.
  - Add `volume_half_extents` (`float[3]`) and `voxel_size_xyz` (`float[3] = 2 * halfExtents / n`) to `CaptureGenerationMeta` in [gi_reference_io.h](../../tests/renderer/diffuse_gi_oracle/gi_reference_io.h), [gi_reference_io.cpp](../../tests/renderer/diffuse_gi_oracle/gi_reference_io.cpp), and [capture_scene.cpp](../../tests/runtime/gi_reference/capture_scene.cpp).
  - Update `bom_info()` / `bom_label()` in `compare.py` and `report.py` to retain `nominal_voxel_m` for compatibility while exporting `volume_half_extents`, `voxel_size_xyz`, and displaying true `max(voxel_size_xyz)` (with axis details when anisotropic) whenever present.
  - Update `known_limitations()` in `compare.py` (amending Spec 0379 R2) so KL-1 lists both `surfel_cosine_supplement == true` variants and `pbr_material_demo` `W-ROMA`/`W-DDA`/`S-ROMA` variants when present (informational only; zero effect on exit code or gating).
  - Update [gi_reference_known_limitations.md](../../docs/architecture/gi_reference_known_limitations.md) to replace the unverified `+0.6%` CPU-model split with the independent GPU 512-direction W-DDA delta (`-2.82%` / `17.01% NRMSE` vs legacy `-22.56%`), distinguish cell-center bound `h·√3/2` from full-voxel corner reach `< h·√3`, and document `voxel_size_xyz` vs `nominal_voxel_m`.
- **R4 (Linux headless Surfel GPU fix & Tier 2 CI coverage — P0-5, P2-5):**
  - Set `.finalColorState = ResourceState::TransferSource` in [surfel_gi_gpu_tests.cpp](../../tests/vulkan_backend/surfel_gi_gpu_tests.cpp) (`recordLiveView` binding at line ~933).
  - Add `[diffuse_gi][surfel]` to [run_tier2.sh](../../tools/ci/linux/run_tier2.sh) (step 1) and clean/isolate `${ARTIFACT_DIR}/gi-reference` per invocation so rerunning `run_tier2.sh` against an existing artifact directory succeeds cleanly.
- **R5 (Bounded CPU primary bounce-origin pullback — P1-1):**
  - Update `offsetPrimaryBounceOrigin(point, geomNormal, incomingRayDir, primaryT, primaryTMin = 0.0)` in [cornell_scene.h](../../tests/renderer/diffuse_gi_oracle/cornell_scene.h) to compute:
    - `openDist = max(primaryT - max(primaryTMin, 0.0), 0.0)`
    - `cosInc = clamp(-dot(incomingRayDir, geomNormal), 0.0, 1.0)`
    - `back = min(1e-4 * cosInc, 0.25 * openDist)`
  - Pass `tClipMin` at BVH call sites ([triangle_reference.cpp](../../tests/renderer/diffuse_gi_oracle/triangle_reference.cpp), [reference_scene.cpp](../../tests/runtime/gi_reference/reference_scene.cpp)) and `1e-6` at the analytic site ([cornell_lighting_reference.cpp](../../tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.cpp)).
  - Add unit tests in [gi_reference_tests.cpp](../../tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp) verifying both Wave 22 counterexamples (`nearZ`-clipped thin sheet at `50 µm` and grazing `100 µm` tangential sheet) alongside all existing Spec 0381 Cornell & `mesh_room` seam continuity tests.

### Non-functional

- **Performance:** Zero runtime engine or production shader cost; `full` GI Reference runtime adds 2 fast `80×60` GPU captures (`W-DDA`, `S-ROMA` on `pbr_material_demo`, ~2 s total) and 2 frames on `cornell_light_step`.
- **Compatibility:** Additive manifest fields (`volume_half_extents`, `voxel_size_xyz`) keep older manifests readable; `nominal_voxel_m` remains present in `summary.json`.
- **Portability:** Linux CI `run_tier2.sh` must keep LF line endings and pass `check_docs_hygiene.sh` + Fatal VVL on Mesa `lavapipe`.

## Proposed Design

- **Comparator & Runner (`tools/perf/gi_reference/`):** Add strict scalar/list validators before dictionary key construction; refactor `compare_against_baseline` to accumulate `breaches` before `missing_metrics` short-circuit; attach `effective_config`, `input_id`, `resolution`, and `base_case` to `t90_experiments` entries; extend `T90_POST_STEP_FRAMES` to `17..50` with `right_censored` handling for 32-step inputs; add `W-DDA`/`S-ROMA` to `pbr_material_demo/active` in `FULL_EXPECTED` and `run.py`; export `volume_half_extents` & `voxel_size_xyz` in `bom_info()` and update `known_limitations()` + `report.py`.
- **Capture Metadata (`tests/renderer/diffuse_gi_oracle/gi_reference_io.*`, `tests/runtime/gi_reference/capture_scene.cpp`):** Populate `volumeHalfExtents` from `surfaceUpload.config.effectiveHalfExtents()` and serialize `volume_half_extents` and `voxel_size_xyz` in GPU manifests.
- **Headless Surfel Test & CI (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`, `tools/ci/linux/run_tier2.sh`):** Set `TransferSource` final color state on the offscreen live view and include `[diffuse_gi][surfel]` in Linux Tier 2.
- **CPU Bounce Origin (`tests/renderer/diffuse_gi_oracle/cornell_scene.h` + 3 callers):** Add `primaryTMin` parameter and incidence-cosine scaling to `offsetPrimaryBounceOrigin`.

## Architectural Impact

None — no engine module boundary, public C++/RHI/C ABI signature, production shader, runtime memory layout, or third-party dependency changes. Enforces existing [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) contracts and extends Linux Tier 2 CI coverage.

## Alternatives Considered

- **Adjacent-triangle seam-only offset in CPU reference (P1-1 Option B):** Requires maintaining triangle adjacency metadata in `TriangleBvh` and adds complexity to a reference oracle; clamping `back` to `openDist = primaryT - primaryTMin` with `cosInc` scaling resolves both concrete counterexamples cleanly in 4 lines while preserving Spec 0381 seam fixes.
- **Leaving `W-ROMA`/`W-DDA`/`S-ROMA` out of `compare.py` KL-1 report panel:** Perpetuates mismatch between `gi_reference_known_limitations.md` and standalone PBR reports; annotating `pbr_material_demo` rows alongside `surfel_cosine_supplement` rows aligns report and doc without relaxing exit codes.

## Testing & Verification Plan

- Python unit tests: `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py` (covering all Wave 22 `baseline.py` P0-1/P0-2/P2-4/P2-5 repros, `voxel_size_xyz`, and KL-1 annotations).
- CPU reference unit tests: `atlantis_gi_reference_tests`, `atlantis_cornell_gi_oracle_tests`, `atlantis_gi_reference_scene_tests` (including new P1-1 `nearZ` thin-sheet and grazing counterexample tests + Spec 0381 seam tests).
- Headless GPU test (Fatal VVL + Sync): `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1 atlantis_vulkan_backend_gpu_tests "[diffuse_gi][surfel]"`.
- GI Reference `smoke` and `full` runs verifying 4 PBR variants, 50-frame T90 (`17..50`), exact `voxel_size_xyz`, and updated KL-1 report output.
- Linux CI (`Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL` with `[diffuse_gi][surfel]`, `Linux Release SDK`).

## Risks & Open Questions

- **Risk (Linux Tier 2 runtime):** Adding `[diffuse_gi][surfel]` to `run_tier2.sh` increases `lavapipe` Tier 2 runtime (~1–2 min on GitHub runner, well within the job timeout); verified directly on PR CI.
- **Open questions:** None.

## Out of Scope / Future Work

- Spec B (production shader fixes P1-2 through P1-6, P2-2, P2-6, and P0-4 S-ADAPT multi-run determinism).
- Hardware Bistro 1080p `--gate` and multi-area-light performance suite (P1-7).
- Formal GI Reference quality baseline commit after Spec A + Spec B land.
