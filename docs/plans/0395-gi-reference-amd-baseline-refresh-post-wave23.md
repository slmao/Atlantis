# Plan: GI Algorithm Reference Post-Wave-23 AMD Hardware Quality Baseline Refresh

- **Spec:** [Spec 0395](../specs/0395-gi-reference-amd-baseline-refresh-post-wave23.md)
- **ADR:** None (operates within ADR 0401, ADR 0404, ADR 0416)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02; Option 1a)

## Objective

Refresh `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` and `APPROVED_BASELINES` (`tools/perf/gi_reference/compare.py`) from merged post-Wave-23 `main` (`85391916`), verify `3/3` consecutive `Quality: pass | Exit: 0` gated runs under Fatal VVL + Sync, and restore green hardware GI quality sign-off.

## Milestones / Task Breakdown

1. **Freeze capture (`R1`):**
   - Run clean `run.py --build-dir build --config Release --profile full` on `85391916` under `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1`.
   - Write canonical-LF `summary.json` to `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`.
   - Update `APPROVED_BASELINES` (`sha256_lf`, `bytes_lf`, `revision = "85391916"`) in `tools/perf/gi_reference/compare.py`.
2. **Documentation alignment (`R1`):**
   - Update `tests/performance/gi_reference_baselines/README.md` with new revision/SHA-256/byte size and Wave 23 refresh note.
   - Update `docs/architecture/gi_reference_known_limitations.md` to record refreshed `85391916` AMD baseline numbers alongside historical `6a339126` context.
3. **Repeatability & integrity verification (`R2`):**
   - Run **3× consecutive fresh** `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` under Fatal VVL + Sync; verify `3/3` `Quality: pass | Exit: 0` and zero breaches.
   - Run `python -m unittest discover -s tools/perf/gi_reference -p "test_*.py" -v` (`20/20` PASS).
4. **Docs index & PR:**
   - Flip Spec 0395 / Plan 0395 to `Approved`, update `docs/specs/README.md` (preserving CRLF), verify `git diff --check` & links, push, open PR with before/after delta table, and confirm 5/5 Linux CI green.

## Files / Modules Touched (expected)

- `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`
- `tools/perf/gi_reference/compare.py` (`APPROVED_BASELINES` registry entry only)
- `tests/performance/gi_reference_baselines/README.md`
- `docs/architecture/gi_reference_known_limitations.md`
- `docs/specs/0395-gi-reference-amd-baseline-refresh-post-wave23.md`
- `docs/plans/0395-gi-reference-amd-baseline-refresh-post-wave23.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Depends on merged Wave 23 PRs #837 (`4f500eba`), #839 (`d8764490`), and #841 (`85391916`).

## Verification Checklist

- [x] Clean freeze capture on `85391916` (`Fatal VVL + Sync`): `tool_status=pass`, `reference_status=ok`, `exit=0`, 20/20 rows, 3/3 controls, converged `T90`, zero host paths.
- [x] Repeatability (`R2`): `3/3` fresh `run.py --profile full --baseline ... --require-baseline` return `Quality: pass | Sign-off: pass | Approved Baseline: True | Exit: 0`.
- [x] Tier 1 Python suite (`R2`): `test_compare.py` `20/20` PASS (including `test_g01` and `A01`–`A09`).
- [x] Hygiene & CI: `git diff --check` clean, `docs/specs/README.md` pure CRLF, all relative Markdown links valid, 5/5 Linux CI green.

## Rollback Plan

Revert the PR commit to restore the `6a339126` baseline snapshot and `APPROVED_BASELINES` entry.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
