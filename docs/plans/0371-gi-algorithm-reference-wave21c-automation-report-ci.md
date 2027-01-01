# Plan 0371: GI Algorithm Reference Wave 21C — Automated Runner, Offline Visual Report, Negative Suite & Linux CI Smoke

- **Spec:** [Spec 0371](../specs/0371-gi-algorithm-reference-wave21c-automation-report-ci.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Maintainer joint Spec 0371 + Plan 0371 sign-off & implementation authorization (2027-01-01)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 21C ([Spec 0371](../specs/0371-gi-algorithm-reference-wave21c-automation-report-ci.md) under [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)): upgrade `compare.py` with full `atlantis.gi_compare/1` temporal/control/baseline/invariant checks, add stdlib `report.py` (offline PNG + HTML viewer), `run.py` (`smoke` & `full` orchestrator), `test_compare.py` (`C-01`–`C-05`, `C-07`), and wire Tier 1/Tier 2 Linux CI hooks (`C-06`) with zero production code changes.

## Milestones / Task Breakdown

1. **M1 — Upgrade `compare.py` (`atlantis.gi_compare/1`, Temporal, Controls, Invariants & `--baseline`) (R1):**
   - Extend `tools/perf/gi_reference/compare.py` with `--profile partial|smoke|full`, `--run-id`, `--revision`, `--repro`, `--baseline`, `--require-baseline`.
   - Implement trailing-window static jitter (`f0025..f0032` std-dev / `W` + trailing-mean `NRMSE`/`Bias`), standalone `T90` step-response calculation (`Y0`, `Y1`, 3-consecutive frames, `>32`, `<0.01W`), and zero/2×/constant-field control evaluation.
   - Add strict variant ↔ `effective_config` parity, lit-scene black-GPU rejection, active-surfel/`ws` coverage checks, required ROI non-empty checks, double-weighted `ws` detection, relative regression baseline matching/thresholds, and `2 → 1 → 3 → 0` exit-code priority.
   - Emit report-relative paths only (no absolute host paths).
2. **M2 — Offline Stdlib Visual Report (`report.py`) (R2):**
   - Implement pure-Python `zlib` PNG encoder and shared-white-point `W` colormaps (`Ref`, `GPU`, `|G-R|/W`, signed `(Y_G - Y_R)/W`, stabilized relative error, dark excess, contact band `C`, `ws`, `ww`, distinct mask background) in `tools/perf/gi_reference/report.py`.
   - Generate offline `index.html` (zero external network/CDN refs) featuring run status header, Git SHA, worst-case highlight, repro commands, ablation delta table, interactive case/camera/variant/frame picker, side-by-side & split-slider comparison, display-only exposure slider, and inline SVG temporal / `T90` plots.
3. **M3 — Batch Orchestrator (`run.py`) (R3):**
   - Implement `tools/perf/gi_reference/run.py` supporting `--profile smoke|full`, `--build-dir`, `--config`, `--width`, `--height`, `--out`, `--threads`, `--baseline`, `--require-baseline`, and optional `--cases` (forces `profile = "partial"`).
   - Wire `smoke` (fast CI sanity: `cornell/front`, mini BVH check, black control, negative corrupt-capture check) and `full` (adaptive dual-seed `1024 → 8192` spp across `cornell/front`, `cornell/offscreen_red`, `cornell_partition/front`, `mesh_room/front`, `pbr_material_demo/active`, controls, and `T90` `light-step`), writing `repro.json` and invoking `compare.py` + `report.py`.
4. **M4 — Synthetic Unit & Negative Test Suite (`test_compare.py`) & Linux CI Hooks (`run_tier1.sh`, `run_tier2.sh`) (R4):**
   - Implement `tools/perf/gi_reference/test_compare.py` covering `C-01`, `C-02`, `C-03`, `C-04`, `C-05`, and `C-07`.
   - Add `python3 -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v` to `tools/ci/linux/run_tier1.sh` and `run.py --profile smoke` to `tools/ci/linux/run_tier2.sh` (strictly LF endings).
5. **M5 — End-to-End Verification (`C-01`–`C-07`), Full Local Report & PR:**
   - Run `unittest` (`C-01`–`C-05`, `C-07`), Release `smoke` & `full` on Windows RX 7900 XT, offline `compare.py` recomputation parity (`C-04`), Debug `ATLANTIS_VVL_FATAL=1` `smoke`, `run_gi_regression.py --mode headless`, `git diff --check`, and GitHub Actions Linux CI (`C-06`, all 5 checks green).

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0371-gi-algorithm-reference-wave21c-automation-report-ci.md`
  - `docs/plans/0371-gi-algorithm-reference-wave21c-automation-report-ci.md`
  - `tools/perf/gi_reference/report.py`
  - `tools/perf/gi_reference/run.py`
  - `tools/perf/gi_reference/test_compare.py`
- **Modified:**
  - `tools/perf/gi_reference/compare.py`
  - `tools/ci/linux/run_tier1.sh`
  - `tools/ci/linux/run_tier2.sh`
  - `docs/specs/README.md`
- **Explicitly untouched:** All `src/`, `shaders/`, `tests/`, root `CMakeLists.txt`, `.github/workflows/`, Android build scripts, `tests/performance/gi_regression_baseline.json`, and `tests/image_regression/goldens/`.

## Sequencing & Dependencies

`M1` (`compare.py`) → `M2` (`report.py`) → `M3` (`run.py`) → `M4` (`test_compare.py` + `run_tier1.sh`/`run_tier2.sh`) → `M5` (Release `smoke`/`full` + Debug Fatal-VVL `smoke` + offline recompute + Linux CI).

## Verification Checklist

- [ ] **C-01 (Exact Synthetic Math):** `G=R` (0), `G=1.1R` (`NRMSE=0.1, Bias=+0.1`), `G=0` (`NRMSE=1, Bias=-1`) within `1e-6`.
- [ ] **C-02 (Targeted Perturbations & T90):** Dark-only excess, contact blur, jitter spike, and `T90` (first frame of 3 consecutive, `>32` timeout, `<0.01W` no-effective-response) verified.
- [ ] **C-03 (Negative Data & Semantic Corruption):** Truncated binary, NaN/Inf, Y-flip, tampered camera `input_id`, missing frame, swapped `surfel_weighted_contribution`, and double-weighted `ws` all rejected with expected exit codes.
- [ ] **C-04 (Offline Recompute & Report Independence):** Recomputing existing captures via `compare.py` produces identical metrics across preview exposure changes; `index.html` opens offline with zero external URLs.
- [ ] **C-05 (Baseline Policy):** Synthetic baseline at threshold exits `0`, above threshold exits `1`, incompatible config with `--require-baseline` exits `3`, corrupt JSON exits `2`.
- [ ] **C-06 (Linux CI & Existing Regressions):** `run_tier1.sh` (`unittest`, zero Vulkan) and `run_tier2.sh` (`smoke`, `DISPLAY` unset, `ATLANTIS_VVL_FATAL=1`) pass in GitHub Actions Linux CI; `run_gi_regression.py --mode headless` remains green.
- [ ] **C-07 (Anti-False-Pass):** Black GPU on lit scene, inactive surfel / zero `ws`, wrong DDA flag, and empty required ROI fail cleanly with locatable diagnostics.
- [ ] **Full Local Run:** Windows RX 7900 XT Release `run.py --profile full` completes across all 5 scenes + controls + `T90`, reporting full ablation deltas (`W-DDA → W-ROMA → S-ROMA → S-ADAPT`) and offline `index.html`.

## Rollback Plan

Revert the Wave 21C PR commit(s) removing `report.py`, `run.py`, `test_compare.py`, and reverting `compare.py` and the two Linux CI script additions. Wave 21A/21B binaries and all production code/baselines remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas:
- Image regression golden diff review: N/A (zero production rendering changes).
- Performance gate (`atlantis_runtime --gate`): N/A (`docs/**` and `tools/**` only, excluded by `tests/performance/applicability.txt`).
- Linux CI green verified via GitHub Actions PR workflow (`Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL`, `Linux Release SDK Tier 3`, `Linux CI Gate`).
