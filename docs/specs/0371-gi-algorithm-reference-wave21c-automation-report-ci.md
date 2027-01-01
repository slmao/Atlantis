# Spec 0371: GI Algorithm Reference Wave 21C — Automated Runner, Offline Visual Report, Negative Suite & Linux CI Smoke

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0371](../plans/0371-gi-algorithm-reference-wave21c-automation-report-ci.md)
- **Approval:** Maintainer joint Spec 0371 + Plan 0371 sign-off (2027-01-01)
- **Related ADR(s):** None — see Architectural Impact (operates strictly inside [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) test-layer boundary and [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md) Linux CI pipeline with zero new workflows, runners, or dependencies)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Completes **Wave 21C** of Atlantis's GI Algorithm Reference program: upgrades `tools/perf/gi_reference/compare.py` with full `atlantis.gi_compare/1` temporal/control metrics (`static_jitter`, `T90`, `light-scale 0/2`, `constant-field`), strict anti-false-pass invariants, relative regression baseline comparison (`--baseline` / `--require-baseline`), and `2 → 1 → 3 → 0` exit codes; adds the stdlib Python batch orchestrator (`run.py`, `--profile smoke|full`), decoupled offline PNG/HTML report generator (`report.py`), synthetic unit & negative-case test suite (`test_compare.py`, `C-01`–`C-07`), and hooks `test_compare.py` into Linux Tier 1 CI (`run_tier1.sh`) and `--profile smoke` into Linux Tier 2 Fatal-VVL CI (`run_tier2.sh`) with **+0 production engine/shader changes**.

## Motivation / Problem Statement

[Spec 0369](0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md) (Wave 21A) and [Spec 0370](0370-gi-algorithm-reference-wave21b-triangle-bvh-and-catalog-scenes.md) (Wave 21B) delivered the linear HDR capture contract, analytic & triangle-BVH CPU references, and real Surface-Cache/Surfel GPU captures, but running full multi-scene/multi-seed/multi-variant suites, computing temporal jitter & `T90` step convergence, inspecting side-by-side linear error maps offline, verifying negative/anti-false-pass invariants, and guarding regressions automatically in Linux CI still require manual orchestration.

## Goals

- Complete `tools/perf/gi_reference/compare.py` (`atlantis.gi_compare/1`) with temporal static jitter (`f0025..f0032`), `T90` lighting-step response, zero/2×/constant-field control checks, strict variant/effective-config/coverage invariants, relative regression baseline matching (`--baseline`, `--require-baseline`), and deterministic exit codes `2 → 1 → 3 → 0`.
- Add pure-stdlib `tools/perf/gi_reference/report.py` generating offline-viewable `index.html` + shared-white-point `W` PNG previews (`Ref`, `GPU`, absolute/signed/stabilized-relative error, dark excess, contact band `C`, `ws`/`ww`, SVG temporal curve) fully decoupled from metric computation.
- Add pure-stdlib `tools/perf/gi_reference/run.py` orchestrating `--profile smoke` (fast CI sanity + Fatal VVL) and `--profile full` (dual-seed adaptive convergence `1024 → 2048 → 4096 → 8192` spp across `cornell/front`, `cornell/offscreen_red`, `cornell_partition/front`, `mesh_room/front`, `pbr_material_demo/active`, controls, and `T90`) with complete `repro.json` provenance.
- Add pure-stdlib `tools/perf/gi_reference/test_compare.py` (`unittest`) verifying `C-01`–`C-05` and `C-07`.
- Wire `test_compare.py` into `tools/ci/linux/run_tier1.sh` and `--profile smoke` into `tools/ci/linux/run_tier2.sh` (`C-06`) while keeping `run_gi_regression.py --mode headless` independent and `+0` edits in `src/`, `shaders/`, root `CMakeLists.txt`, Android scripts, baselines, or goldens.

## Non-Goals

- Committing any "approved" GPU quality baseline JSON into the repository (Wave 21C leaves `quality_status = "unbaselined"` until a maintainer explicitly approves a hardware-matched baseline outside this PR; never modifies `tests/performance/gi_regression_baseline.json`).
- Running `--profile full` or high-spp multi-scene sweeps inside PR CI on Mesa `lavapipe`, or using software-Vulkan runtimes as hardware performance gates.
- Adding third-party Python packages (NumPy, Pillow, OpenCV, Playwright) or new GitHub Actions workflows/runners.
- Multi-bounce GI ($\beta > 0$), Specular GI, Sky/IBL, Bistro camera suites, or Vulkan `VK_KHR_ray_query` — deferred to Wave 22+.

## Requirements

### Functional

- **R1 — `atlantis.gi_compare/1` Metrics, Invariants & Exit Codes (`tools/perf/gi_reference/compare.py`):**
  - **Profiles & Status Separation:** Accepts `--profile partial|smoke|full`, `--run-id`, `--revision`, `--repro`, `--baseline <approved-summary.json>`, and `--require-baseline`. Top-level `summary.json` records `schema = "atlantis.gi_compare/1"`, `run_id`, `revision`, `profile`, `tool_status` (`pass`/`fail`), `reference_status` (`ok`/`smoke_only`/`inconclusive_reference`), `quality_status` (`unbaselined`/`pass`/`fail`/`baseline_missing_or_incompatible`), `exit_code`, `cases`, `t90_experiments`, `controls`, and `failures`. Each case row uses report-relative artifact paths (zero host absolute paths) and includes `mask_counts`, `metrics`, `uncertainty`, `temporal`, `delta_from_prev`, `baseline_delta`, `status`, and `reason`.
  - **Temporal Static Jitter & Trailing Mean:** When multiple trailing frames (`f0025..f0032`) exist under `<case>/<camera>/gpu/<variant>/`, computes population std-dev of linear luminance `Y` per pixel across the trailing window on mask `M`, averages over `M`, divides by shared white point `W`, and reports trailing-mean image `NRMSE` and `Bias`.
  - **Standalone `T90` Step Response:** Evaluates dedicated `light-step` captures (16 dark warmup frames -> `Y0` at `f0016`, step on frame 17 via `DiffuseGiLightingChange::Step`, frames `17..32`) against steady-state 1× `S-ADAPT` last-8 mean `Y1` over the stable back-wall ROI (`back_wall` surface ID). Reports first step-relative frame (`1` = frame 17) starting 3 consecutive frames with $|Y_t - Y_1| \le 0.1 |Y_1 - Y_0|$ (`>32` if unmet; flags `no_effective_response` if $|Y_1 - Y_0| < 0.01 W$), plus `Y1` steady-state bias against CPU reference.
  - **Control Experiments:** Recognizes zero-light (`light_scale == 0`, asserting GPU `max_abs_err <= 1e-5` without falsely flagging `NRMSE = null`), `2×` scaling (comparing against paired `1×` capture for linear proportionality), and constant-field override (`constant_field_override = L0`, asserting `|L - albedo * L0|`).
  - **Anti-False-Pass Invariants (`C-03`, `C-07`):** Enforces exact variant ↔ `effective_config` parity (`W-DDA`/`W-ROMA`/`S-ROMA`/`S-ADAPT`/`S-DDA`: `diffuse_gi_mode`, `trace_mode`, `surfel_enabled`, `surfel_cosine_supplement`, `use_surface_cache == true`, `fallback_or_downgrade == false`, `multi_bounce_beta == 0`, `staggered_stride == 1`); rejects black GPU output (`gpu_mean_Y <= 1e-6`) on lit scenes (`ref_mean_Y > 1e-4`), `active_surfels == 0` or `surfel_overflow > 0` or `ws > 0.05 == 0` on Surfel variants, empty required ROIs (`contact_pixels == 0` or missing `red_wall`/`floor`/`back_wall` on `cornell/front`), semantic swaps (`surfel_weighted_contribution` fed as primary `gi.f32.bin`), and double-weighted `ws` anomalies when `surfel_gi.f32.bin` is present.
  - **Relative Regression Policy (`--baseline`, `--require-baseline`, `C-05`):** Matches baseline rows on `(case, camera, resolution, input_id, integrator_model, material_policy, normal_policy, ref_digest, variant, frame, gpu_name)` while allowing differing code `revision` SHAs. Regression fails (`exit 1`) strictly when:
    - `rgb_nrmse > b + max(0.01, 0.05 * b)`
    - `|luminance_bias| > |b| + 0.02`
    - `contact_mae_over_W > b + max(0.005, 0.10 * b)` or `dark_excess_mean > b + max(0.005, 0.10 * b)`
    - `static_jitter_over_W > b + max(0.002, 0.10 * b)` or `T90 > b + 2` (or finite baseline became non-convergent).
  - **Exit-Code Priority (`2 → 1 → 3 → 0`):** `2` = data/arg/file/digest/semantic/corrupt-baseline/subprocess error; `1` = invariant/alignment/VVL/quality-baseline failure; `3` = `full` `inconclusive_reference` or `--require-baseline` missing/incompatible; `0` = all required checks pass (`smoke` = `smoke_only`, `full` without baseline = `unbaselined`).
- **R2 — Offline Visual Report (`tools/perf/gi_reference/report.py`):**
  - Pure Python 3 stdlib (`struct`, `zlib`, `base64`, `json`, `html`, `array`) — zero external image/JS/CDN dependencies.
  - Generates lossless relative-path PNGs using shared per-camera reference white point `W` (`sRGB(clamp(rgb / W, 0, 1))`, never per-image auto-stretching): `Ref`, `GPU`, `|G-R|/W`, signed `(Y_G - Y_R)/W` (red over-bright, blue under-bright), stabilized relative error `|Y_G - Y_R|/max(Y_R, 0.01W)`, dark-excess map, contact band `C`, and `ws`/`ww` diagnostics, with distinct background mask color, color scale legend, bounds, units, and saturation percentage.
  - Writes self-contained offline `index.html` with status dashboard, Git SHA, worst-case highlight, reproducible commands, ablation delta table (`W-DDA → W-ROMA → S-ROMA → S-ADAPT`), interactive case/camera/variant/frame selector, side-by-side & draggable split-slider compare, display-only exposure control (never mutating `summary.json`), and inline SVG temporal / `T90` curves.
- **R3 — Batch Orchestrator (`tools/perf/gi_reference/run.py`):**
  - Accepts `--build-dir`, `--config` (`""` single-config Linux, `Release`/`Debug` multi-config Windows), `--profile smoke|full`, `--width`, `--height`, `--out`, `--threads`, `--baseline`, `--require-baseline`, and optional `--cases` (automatically downgrades `profile` to `partial` so subsets never report `full`).
  - Fails loudly (exit `2`) if `atlantis_gi_reference` or `atlantis_gi_capture` is missing; never skips silently.
  - **`smoke` profile:** Runs `cornell/front` (`80×60`, 1 seed `32 spp` analytic ref + alignment + `W-ROMA` & `S-ADAPT` 8 frames `--diagnostics`), a compact BVH cross-check (`40×30`, `16 spp`), a zero-light black control (`40×30`, `8 spp` + 4-frame `W-ROMA`), and an in-memory/temp corrupt-capture check proving `compare.py` exits `2`, then writes `repro.json`, `summary.json`, `summary.md`, and `index.html`.
  - **`full` profile:** Runs dual-seed adaptive convergence (`1024 → 2048 → 4096 → 8192` spp until `U <= 5%`, `full_lum_rel_diff <= 1%`, and required region diffs `<= 3%`, else records `inconclusive_reference`) across `cornell/front`, `cornell/offscreen_red`, `cornell_partition/front`, `mesh_room/front` (BVH `area-mc`), and `pbr_material_demo/active` (`780ac134-4b99-423c-a89c-3b4f19b73b85`, BVH), captures all 4 variants on controlled scenes & `W-ROMA`/`S-ADAPT` on `pbr_material_demo` (32 frames, `--capture-frames 1,4,8,16,25-32`, `--diagnostics`, `--alignment`), runs `light-scale 0/2`, `constant-field 1.75`, and `T90` `light-step` controls, continues independent cases on individual failure, records full subprocess argv/exit-code/elapsed/stderr in `repro.json`, and generates `summary.json`, `summary.md`, and `index.html`.
- **R4 — Synthetic Verification Suite (`test_compare.py`) & Linux CI Hooks (`run_tier1.sh`, `run_tier2.sh`) (`C-01`–`C-07`):**
  - `test_compare.py` covers `C-01` (exact math `G=R`, `G=1.1R`, `G=0`, tol `1e-6`), `C-02` (dark excess, contact blur, jitter spike, T90 3-consecutive / `>32` / `<0.01W`), `C-03` (truncation, NaN/Inf, Y-flip, camera tamper, missing frame, swapped `SurfelGiOnly` semantic, double-weighted `ws`), `C-04` (offline recompute invariance across preview exposure changes + zero external links in `index.html`), `C-05` (baseline at/above threshold, incompatible config, corrupt JSON), and `C-07` (black GPU on lit scene, inactive surfel, wrong DDA flag, empty ROI).
  - `tools/ci/linux/run_tier1.sh` executes `python3 -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v` (zero Vulkan, zero `DISPLAY`).
  - `tools/ci/linux/run_tier2.sh` executes `python3 tools/perf/gi_reference/run.py --build-dir "${BUILD_DIR}" --config "" --profile smoke --out "${ARTIFACT_DIR}/gi-reference"` under existing `ATLANTIS_VVL_FATAL=1` and `DISPLAY` unset, preserving failure artifacts under `${ARTIFACT_DIR}/gi-reference`.

### Non-functional

- **Performance:** Zero impact on production binaries (`+0` `src/`/`shaders/` changes). Linux CI Tier 1 adds `< 1 s`; Tier 2 `smoke` on Mesa `lavapipe` targets `< 45 s`.
- **Portability:** Pure Python 3.10+ standard library across Windows PowerShell and Linux bash (`LF` line endings enforced on `tools/ci/linux/*.sh`).

## Proposed Design

1. **`tools/perf/gi_reference/compare.py`:** Modularize `atlantis.gi_compare/1` evaluation with reusable helpers for binary validation, dual-seed uncertainty, spatial/temporal metrics, `T90` analysis, control checks, anti-false-pass invariants, and `--baseline` relative regression evaluation, maintaining backward compatibility with Wave 21A CLI flags (`--input`, `--out`).
2. **`tools/perf/gi_reference/report.py`:** Pure-stdlib PNG writer (`write_png_rgb`) + color-map generator (shared white point `W`, signed diverging red/blue, error heatmaps, mask overlays) + self-contained offline HTML/CSS/JS viewer with inline SVG temporal plots and draggable split-view comparison.
3. **`tools/perf/gi_reference/run.py`:** Cross-platform subprocess orchestrator driving `atlantis_gi_reference`, `atlantis_gi_capture`, `compare.py`, and `report.py` for `smoke` and `full` profiles, writing `repro.json` even on partial failures.
4. **`tools/perf/gi_reference/test_compare.py`:** Deterministic synthetic fixture generator + `unittest` suite covering `C-01`–`C-05` and `C-07`.
5. **Linux CI scripts (`tools/ci/linux/run_tier1.sh`, `tools/ci/linux/run_tier2.sh`):** Minimal additive test invocations with zero changes to `.github/workflows/linux-ci.yml`, CMake, or runner packages.

## Architectural Impact

**None.** Strictly extends the test/tooling scripts in `tools/perf/gi_reference/` and adds test invocations inside existing Linux CI shell scripts (`run_tier1.sh`, `run_tier2.sh`) already governed by [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) and [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md). Zero changes to production C++/C# modules, shaders, C ABI, root `CMakeLists.txt`, CI workflow topology, or third-party dependencies.

## Alternatives Considered

1. **Use Pillow / NumPy / Matplotlib for PNG and charts:** Rejected — violates zero-new-dependency discipline ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md), [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)); `80×60`/`160×120` PNG encoding via `zlib` + inline SVG takes milliseconds in pure stdlib Python.
2. **Run `--profile full` in PR Linux CI:** Rejected — high-spp multi-scene sweeps on CPU Mesa `lavapipe` would inflate PR latency by minutes; keeping `smoke` in Tier 2 CI and `full` for local hardware acceptance preserves fast PR feedback.

## Testing & Verification Plan

- **Python Synthetic & Negative Suite (`C-01`–`C-05`, `C-07`):** `python3 -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v`.
- **Local Windows Release `smoke` & `full` End-to-End:** Run `run.py --profile smoke`, `run.py --profile full` (producing `summary.json`, `summary.md`, `repro.json`, offline `index.html`), and standalone offline recomputation via `compare.py --input ... --out ...` verifying bit-identical metrics (`C-04`).
- **Local Windows Debug Fatal-VVL `smoke`:** Run `run.py --config Debug --profile smoke` with `ATLANTIS_VVL_FATAL=1` (`0` VVL errors/warnings).
- **Existing Regression & CI (`C-06`):** `run_gi_regression.py --mode headless`, `bash -n` + LF check on `tools/ci/linux/*.sh`, and GitHub Actions Linux CI (all 5 checks including the new Tier 1 `unittest` and Tier 2 Fatal-VVL `smoke` steps).

## Risks & Open Questions

- **Mesa `lavapipe` Debug Fatal-VVL `smoke` runtime:** `80×60` 8-frame `W-ROMA` + `S-ADAPT` + `32 spp` CPU ref + `40×30` BVH & black-control checks are bounded to small frame/sample counts to stay well under `45 s` on Ubuntu `ubuntu-24.04` runners; actual duration will be measured on PR CI and reported in PR evidence.
- **No committed hardware GPU quality baseline yet:** Wave 21C intentionally reports `quality_status = "unbaselined"` on `--profile full` without `--baseline`; establishing an approved GPU baseline remains a separate human-reviewed step after inspecting the full report.

## Out of Scope / Future Work

- **Wave 22+:** Vulkan hardware ray-query (`VK_KHR_ray_query`) GPU reference backend plugging into `atlantis.gi_capture/1` for multi-bounce GI, Specular GI, Sky/IBL, and Bistro high-resolution visual ground truth.
