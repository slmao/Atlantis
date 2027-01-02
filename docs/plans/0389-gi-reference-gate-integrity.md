# Plan: GI Algorithm Reference Gate Integrity & Artifact Isolation (Wave 23 PR A)

- **Spec:** [Spec 0389](../specs/0389-gi-reference-gate-integrity.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02)

## Objective

Implement Wave 23 PR A (`P0-1`, `P0-2`, `P1-5`, `P2-6`) so GI Algorithm Reference validation catches intermediate-frame tampering, forged/incomplete baselines, malformed types, zero-match strict runs, and output contention before PR B/C execute against the comparator.

## Milestones / Task Breakdown

1. **Red-first negative suite (`R4`, commit 1 prep):**
   - Reproduce `A01`, `A04`, `A05`, `A06` failure modes against baseline `compare.py` / `test_g01` to confirm false passes/crashes before editing production harness code.
2. **Four-layer capture consistency & zero-match guard (`R1`):**
   - Upgrade `tools/perf/gi_reference/compare.py` with per-run, per-sequence, per-case/camera (`probe_dims`, `volume_half_extents`, `voxel_size_xyz ≈ 2H/n`, `total_frames`, `same_state_frozen`), and cross-experiment anchor (`2x`, `light-step`) validation.
   - Enforce fixed `full` matrix immutability and `--require-baseline` zero-match exit `3`.
3. **Standalone baseline validator & approved-snapshot integrity (`R2`):**
   - Add pure `validate_full_baseline()` and `APPROVED_BASELINES` canonical-LF SHA-256 registry in `compare.py`, wired into `compare_against_baseline` and `test_compare.py` (`test_g01`).
   - Add recursive unsafe-path rejection, per-row metric consistency, 3-control math verification, and T90 `1..34` step-curve recomputation.
4. **Type safety, sign-off clarity, locking & atomic isolation (`R3`):**
   - Harden numeric/type conversion boundaries (`_safe_float`, strict int/bool/container checks), preserve `2 → 1 → 3 → 0` exit priority, and add `signoff_status` + non-zero exit banner enforcement in `compare.py` and `report.py`.
   - Add `OutputDirLock` (`O_CREAT | O_EXCL` with `run_id`/PID) in `run.py`, atomic `os.replace` publishing (`summary.json` last), isolated `mktemp -d` output in `tools/ci/linux/run_tier2.sh`, and update `tests/performance/gi_reference_baselines/README.md`.
5. **Verification, docs & PR (`R4`):**
   - Implement and pass full `A01`–`A09` + all 11 existing tests in `test_compare.py`.
   - Run fresh Windows Release `--profile full --baseline ... --require-baseline` verification, verify AMD baseline JSON bytes untouched, update Spec/Plan status & `docs/specs/README.md` (preserving CRLF/LF), open PR, and verify Linux CI green.

## Files / Modules Touched (expected)

- `tools/perf/gi_reference/compare.py`
- `tools/perf/gi_reference/run.py`
- `tools/perf/gi_reference/report.py`
- `tools/perf/gi_reference/test_compare.py`
- `tools/ci/linux/run_tier2.sh`
- `tests/performance/gi_reference_baselines/README.md`
- `docs/specs/0389-gi-reference-gate-integrity.md`
- `docs/plans/0389-gi-reference-gate-integrity.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Depends on merged [Spec 0383](../specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md) (`fe54fea5`) and [Spec 0387](../specs/0387-gi-reference-formal-quality-baseline.md) (`ea2c33ed`). Must merge before Wave 23 PR B so PR B is verified by the hardened comparator.

## Verification Checklist

- [x] Negative reproduction: `A01`/`A04`/`A05`/`A06` confirmed pre-fix false pass (`A04` `rc=0`, `A05` `quality=pass`) and uncaught `OverflowError` (`A06`), then failed closed post-fix with expected exit codes (`2`/`1`/`3`).
- [x] Tier 1 Python suite: `python -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v` passes **20/20** (`11` existing + `A01`–`A09`).
- [x] Committed baseline untouched: `git diff tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` empty; canonical LF SHA-256 verified as `8873777e7e019f326b5c64da6a3911c498ae342890c7c63a888a7829a3b242fe` (208,227 B).
- [x] Positive Windows Release hardware run: `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` exits `0` (`quality_status=pass`, `baseline_approved=True`, `signoff_status=pass`, 20/20 rows, 3/3 controls, 1 T90 = `1`).
- [x] Hygiene & Linux CI: `git diff --check` clean, LF preserved in `tools/ci/linux/run_tier2.sh`, CRLF preserved in `docs/specs/README.md`, and Linux CI checks green on PR.

## Rollback Plan

Revert the PR commit; zero native C++, shader, build, ABI, or baseline JSON files are touched.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
