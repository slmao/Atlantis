# Spec: GI Algorithm Reference Gate Integrity & Artifact Isolation (Wave 23 PR A)

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0389](../plans/0389-gi-reference-gate-integrity.md)
- **Related ADR(s):** None (enforces [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) and [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) strictly inside test tooling & CI scripts; builds on [Spec 0371](0371-gi-algorithm-reference-wave21c-automation-report-ci.md), [Spec 0374](0374-gi-algorithm-reference-wave21d-audit-hardening.md), [Spec 0383](0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md), and [Spec 0387](0387-gi-reference-formal-quality-baseline.md))

## Summary

Harden the GI Algorithm Reference comparator, runner, offline report, Tier 1 negative suite, and Linux Tier 2 smoke invocation so corrupted intermediate frames, forged/incomplete baselines, malformed types, zero-match `--require-baseline` runs, and concurrent/interrupted output writes can never produce false passes or silent crashes.

## Motivation / Problem Statement

The Wave 23 audit at `ea2c33ed` identified four concrete harness/gate gaps (`P0-1`, `P0-2`, `P1-5`, `P2-6`):
1. **Per-frame & cross-experiment blind spots (`P0-1`):** `compare.py` checked key provenance/grid invariants only on the final frame (`f32`), allowed missing/mismatched `probe_dims`, `voxel_size_xyz`, `total_frames`, `driver_info`, or `gpu_name` on intermediate frames (`f1..f31`) and controls, did not cross-verify anchor compatibility for `2x` / `light-step`, and allowed zero matched rows under `--require-baseline` (e.g., partial controls-only runs) to avoid exit `3`.
2. **Self-comparison baseline loophole (`P0-2`):** `test_g01` and `compare_against_baseline` lacked standalone structural validation (`validate_full_baseline`) for full 20-row uniqueness, per-row metric self-consistency, 3-control completeness/math, T90 `1..34` step-curve recomputation, recursive host/escaping path rejection, and canonical-byte SHA-256 verification of committed hardware baselines.
3. **Type/exception & status leaks (`P1-5`):** Huge integers (e.g., 401-digit floats causing `OverflowError`), `bool`-as-`int`, or nested non-scalar types in manifests/baselines could raise uncaught exceptions or render misleading "pass" banners on non-zero exits.
4. **Output contention & CI cleanup (`P2-6`):** `run.py --out` had a check-then-use race across concurrent processes, `compare.py`/`report.py` wrote non-atomically, and `tools/ci/linux/run_tier2.sh` deleted a shared directory (`rm -rf`) instead of isolating per-job directories.

## Goals

- Enforce 4-layer consistency (`per-run`, `per-sequence`, `per-case/camera`, `cross-experiment anchors`) across all captured frames, controls, and T90 sequences before row aggregation (`P0-1`).
- Provide a shared pure `validate_full_baseline(doc, ...)` validator and canonical-LF SHA-256 integrity registry for committed baselines used by `compare.py` and `test_g01` (`P0-2`).
- Guarantee strict type checking, `2 → 1 → 3 → 0` exit-code priority, non-zero exit sign-off gating in HTML/summary/stdout, cross-process `--out` locking, atomic artifact publishing, and isolated Linux Tier 2 smoke output directories (`P1-5`, `P2-6`).
- Cover every audit counterexample with independent single-mutation unit tests (`A01`–`A09`) in `test_compare.py`.

## Non-Goals

- Modifying any committed baseline JSON (`tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`), Bistro baselines, goldens, native C++ code, shaders, or the six relative regression thresholds (`compare.py`).
- Fixing shader/renderer/GPU-test findings (`P1-1`–`P1-4`, `P1-6`, `P2-1`–`P2-4`, deferred to PR B) or hardware qualification/KL-1 doc updates (`P1-7`, `P2-5`, deferred to PR C).

## Requirements

### Functional

- **R1 (`P0-1` — Four-Layer Consistency, Fixed `full` Matrix & Zero-Match Guard):**
  - **Per-run:** Every GPU frame, control, and light-step manifest in one capture root must share identical non-empty, non-placeholder `gpu_name`, `driver_info`, `platform`, `build_config`, `compiler`, `backend`, and `git_sha` (revision consistency within the same capture).
  - **Per-sequence:** Every frame must match its directory number (`fNNNN`), have a fixed `total_frames >= frame`, and match sequence-invariant fields (`input_id`, resolution, `variant`, `reset`/mode, `trace_mode`, `surfel_enabled`, `surfel_cosine_supplement`, `surfel_capacity` if present, `staggered_stride`, `multi_bounce_beta`, `light_sequence`, shadow policy, grid parameters). Require `diagnostics_replay == "same_state_frozen"` on every frame carrying diagnostics (`ws`/`ww`/`surfel_gi`); plain intermediate frames without diagnostics remain valid.
  - **Per-case/camera:** Every frame must carry 3 strict positive ints for `probe_dims`, finite positive `probe_spacing`, and finite positive 3-vectors for `volume_half_extents` and `voxel_size_xyz` when present, satisfying `voxel_size_xyz[i] ≈ 2 * volume_half_extents[i] / roma_resolution` (`rtol=1e-6`, `atol=1e-8 m` on raw floats — never rounded report fields).
  - **Cross-experiment anchors:** `cornell_light2` pairs with `cornell/front W-ROMA f32`; `cornell_light_step` pairs with `cornell/front S-ADAPT f25..32`. Verify shared device, resolution, geometry/mask/ROI pixel indices, grid, and material/integrator policies without conflating distinct experiment `input_id` / `spp` / `light_scale` / `light_sequence`.
  - **Fixed `full` matrix & zero-match guard:** `full` always enforces the canonical 5 views × 4 variants (20 rows, dual-seed, alignment, 12 frames, frozen final diagnostics) + 3 controls + 1 T90 (`f16`, `f17..50`); `run_manifest.json` cannot shrink `full`. Under `--require-baseline`, zero validated matched normal rows (including controls-only partial runs or missing/incompatible matches) must return exit `3` (`baseline_missing_or_incompatible`), never exit `0` or `unbaselined`. Preserve `smoke` and explicit `--cases` (`partial`, including auto-adding the 1× anchor for `--cases controls`).

- **R2 (`P0-2` — Decoupled Structural Baseline Validator & Approved-Snapshot Integrity):**
  - Expose pure `validate_full_baseline(doc, ...)` in `compare.py`, invoked by `compare_against_baseline` (for full sign-off), `test_g01`, and pre-publish validation. Keep structural errors (exit `2`), compatibility failures (exit `3`), and confirmed regressions (exit `1`) cleanly separated so one row's missing metric never masks another row's confirmed breach.
  - **Top-level & uniqueness:** Strict JSON, `schema == "atlantis.gi_compare/1"`, `profile == "full"`, `tool_status == "pass"`, `reference_status == "ok"`, strict int `exit_code == 0`, empty failure lists, non-empty `revision` matching row `git_sha` when present, initial-freeze `quality_status == "unbaselined"` permitted only with verified provenance, exact 20 unique `(case, camera, variant)` logical identities (no duplicate rows hidden behind differing provenance), and recursive path check rejecting any drive-letter path (`[A-Za-z]:[/\\]`), UNC (`\\`), POSIX absolute (`/home/`, `/Users/`, `/tmp/`, `/var/`, `/etc/`, `/root/`, `/opt/`, leading `/`), or parent-escaping relative path (`..`).
  - **Per-row checks:** Enforce `VARIANT_CONTRACTS`, reject `fallback_or_downgrade` / `multi_bounce_beta != 0` / wrong `trace_mode` / wrong `roma_resolution`, validate metric types/nullability (`null` only where undefined), monotone quantiles, `RGB → Y`, `mean → luminance_bias`, `MAE/W`, coverage ratio, `frame_series` vs trailing 8-frame mean, and physical identity keys (`ref_digest`, `input_id`, policies, grid).
  - **Controls checks:** Exactly 3 unique passing controls (`zero_light`, `constant_field`, `light_scale_2x`): `zero_light` max abs `<= 1e-5`; `constant_field` (`L0 = 1.75`, target `0.73 * L0`, per-channel tol `max(0.01, 0.02 * target)`); `light_scale_2x` GPU and reference ratios within `0.15` of `2.0` (verified against `cornell/front W-ROMA` anchor when available).
  - **T90 checks:** Unique `cornell_light_step/front/S-ADAPT`, exact contiguous steps `1..34` with finite values, recomputed `response_amplitude`, `status`, `t90_frames`, and `steady_bias_vs_ref`; formal full baseline requires `status == "converged"` (`1 <= t90_frames <= 32`). Existing tolerance `+2` frames (`1 -> 3` pass, `4` or non-converged -> regression exit `1`) preserved verbatim.
  - **Approved-snapshot byte integrity:** Register the approved committed baseline's canonical LF SHA-256 (`8873777e7e019f326b5c64da6a3911c498ae342890c7c63a888a7829a3b242fe`, 208,227 B, rev `6a339126`, RX 7900 XT `win-x64` `Release` `2.0.424 (0x008001a8)`) in an explicit manifest/constant checked by `test_g01` and formal baseline sign-off (normalizing `\r\n -> \n` to avoid Windows CRLF false positives; never auto-rewriting expected digests). Ad-hoc baselines outside the approved registry remain usable for diagnostic diffs while explicitly flagging `baseline_approved: false` in summary/report without skipping regression calculations.

- **R3 (`P1-5` & `P2-6` — Boundary Type Safety, Sign-Off Clarity & Atomic Output Isolation):**
  - Validate scalar/container types before every lookup, sort, key construction, and `float()` conversion (rejecting `bool` as `int`, huge/overflowing ints like 401-digit numbers, `NaN`/`Inf`, duplicate keys, and bad nesting with exact path/frame/field diagnostics; exit `2`, zero uncaught tracebacks).
  - Preserve strict exit priority **`2 → 1 → 3 → 0`**. Add an explicit `signoff_status` (`pass` only when `exit_code == 0` and `quality_status == "pass"` and `profile == "full"` and approved baseline verified; otherwise `diagnostic_only` / `fail` / `error`). On any non-zero exit, `index.html`, `summary.md`, and stdout must never display an unconditional pass banner.
  - Acquire a cross-process exclusive lock file (`<out_root>.atlantis_gi_ref.lock` via `os.O_CREAT | os.O_EXCL` carrying `run_id` and PID) before checking/populating `run.py --out`, re-check directory emptiness under the lock, release only our own lock in `finally`, and exit `2` on lock contention without touching another run's files. Keep `compare.py` callable in-process from `run.py` without re-locking while still supporting standalone `--input == --out`.
  - Publish `repro.json`, `summary.md`, `index.html`, and `summary.json` (last) via same-filesystem temp files + `os.replace`, writing a structured failure summary when parsing/evaluation fails after acquiring write ownership.
  - Update `tools/ci/linux/run_tier2.sh` to isolate GI Reference smoke output into a unique per-run directory (`mktemp -d "${ARTIFACT_DIR}/gi-reference.XXXXXX"`) instead of unconditionally deleting a shared path.

- **R4 (Comprehensive Single-Mutation Regression Matrix `A01`–`A09`):**
  - Add independent unit tests in `tools/perf/gi_reference/test_compare.py` covering `A01`–`A09`:
    - `A01`: `f31` missing/null/mismatched `probe_dims` or swapped `driver_info` -> exit `2` naming `f0031`.
    - `A02`: `f32` `voxel_size_xyz=[2,3,4]`, light-step `f50` `volume_half_extents=[20,20,20]` or `total_frames=49`, control on different GPU -> exit `2`; whole clean run on different GPU vs AMD baseline -> exit `3`.
    - `A03`: `S-ADAPT f32` independent replay / `fallback_or_downgrade=true` / `beta=1` -> exit `1` (or `2` when also a sequence contradiction, preserving reasons).
    - `A04`: `partial` controls-only + `--require-baseline` or missing baseline -> exit `3` (never `0` / `unbaselined`).
    - `A05`: Forged 20-row baseline variants (fake keys/empty metrics, empty/failing controls, invalid paths, wrong revision, fake pass top-level, tampered `NRMSE=123`) -> rejected by `validate_full_baseline` and `test_g01` (both semantic checks without digest lock and digest check on committed AMD file).
    - `A06`: Malformed T90 (`step_series=[]`, missing/duplicate step, scalar `1->32` inconsistent with curve, `status=[]`, 401-digit int `probe_spacing`) -> exit `2`, zero traceback; boundary T90 step 31/32 pass vs step 33 timeout.
    - `A07`: Same-row NRMSE breach + missing Bias under strict/non-strict -> exit `1` with breach preserved; exact equality at all 6 regression bounds passes, `> bound` fails.
    - `A08`: Concurrent lock contention on same `--out` (at most one writer, loser exits `2` leaving winner intact), distinct `--out` dirs succeed concurrently, failed run after prior pass cannot masquerade as pass.
    - `A09`: Real committed AMD baseline passes `test_g01` (byte-unchanged), unmutated positive full match passes, `smoke` never claims full sign-off, `partial` reports subset coverage, cross-device full against AMD returns exit `3`.

### Non-functional

- Python stdlib only; zero new dependencies.
- Zero changes to C++ engine, shaders, build system, VRAM, ABI, or existing baseline JSON bytes.
- Preserve LF line endings in `tools/ci/linux/run_tier2.sh` and CRLF in `docs/specs/README.md`.

## Proposed Design

- `tools/perf/gi_reference/compare.py`:
  - Add `APPROVED_BASELINES` canonical-LF SHA-256 registry, `_check_safe_relative_paths()`, `validate_full_baseline()`, per-run/per-sequence/per-case/anchor validators, strict float/int conversion helpers (`_safe_float`), zero-match `--require-baseline` guard, `signoff_status`, and atomic file write helper.
- `tools/perf/gi_reference/run.py`:
  - Add `OutputDirLock` context manager (`os.O_CREAT | os.O_EXCL`, PID + `run_id`, self-owned unlock in `finally`), atomic `repro.json` write, and clean non-zero exit banner.
- `tools/perf/gi_reference/report.py`:
  - Atomic HTML/PNG writes and explicit non-zero / unapproved-baseline / diagnostic-only banner status (never showing an unconditional pass badge when `exit_code != 0`).
- `tools/perf/gi_reference/test_compare.py`:
  - Upgrade `test_g01` to run `validate_full_baseline` + canonical SHA-256 registry check + self-comparison, and add `A01`–`A09` tests.
- `tools/ci/linux/run_tier2.sh`:
  - Replace `rm -rf "${ARTIFACT_DIR}/gi-reference"` with `mktemp -d "${ARTIFACT_DIR}/gi-reference.XXXXXX"`.
- `tests/performance/gi_reference_baselines/README.md`:
  - Document the canonical-LF SHA-256 integrity registry and how new hardware profiles are registered.

## Architectural Impact

None — operates strictly within [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) and [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) test/harness boundaries.

## Alternatives Considered

- **Skip canonical SHA-256 registry and rely only on structural validation:** Leaves `test_g01` unable to detect a semantically self-consistent forged replacement of the committed RX 7900 XT snapshot; keeping both semantic validation (tested independently on unhashed fixtures) and canonical-LF SHA-256 verification catches both classes of tampering.

## Testing & Verification Plan

- Tier 1 Python suite: `python -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v` (all existing 11 tests + `A01`–`A09` pass).
- Verify `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` is byte-identical (`git diff` empty, canonical LF SHA-256 unchanged).
- Verify fresh Windows `full --baseline ... --require-baseline` run on `build/Release` exits `0` (`Quality: pass`, `signoff_status: pass`, 20/20 rows, 3/3 controls, 1 T90) and cross-device/corrupted inputs fail with expected exit codes (`2` / `1` / `3`).
- Linux CI (`Classify Changes`, `Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL`, `Linux Release SDK Tier 3`, `Linux CI Gate`).

## Risks & Open Questions

- **Risk (backward compatibility of existing synthetic tests in `test_compare.py`):** Existing synthetic bundles omit some new fields (e.g., `compiler`, `backend`, `volume_half_extents`) or run partial 1-case bundles. Mitigation: keep `_make_manifest` defaults aligned with real `atlantis_gi_capture` output and distinguish `full` strict matrix validation from `partial` unit fixtures without weakening any `full` or `--require-baseline` check.
- **Open questions:** None.
