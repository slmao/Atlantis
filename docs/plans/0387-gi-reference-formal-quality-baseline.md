# Plan: GI Algorithm Reference Formal Hardware Quality Baseline Freeze

- **Spec:** [Spec 0387](../specs/0387-gi-reference-formal-quality-baseline.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02)

## Objective

Freeze and commit Atlantis's first formal hardware-matched `atlantis.gi_compare/1` GI Reference quality baseline JSON (`AMD Radeon RX 7900 XT`, `win-x64`, `Release`) from post-Spec 0386 `main` (`6a339126`), verify `3/3` reproducible `Quality: pass` gated runs, and enforce baseline integrity in Linux Tier 1 CI.

## Milestones / Task Breakdown

1. **Generate & commit formal baseline (`R1`):**
   - Run clean `python tools/perf/gi_reference/run.py --build-dir build --config Release --profile full --out build/gi_0387_freeze` on `6a339126` (verify `tool_status=pass`, `reference_status=ok`, `exit=0`, 20/20 rows, 3/3 controls, converged T90, zero host paths).
   - Commit `summary.json` to `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` and add `tests/performance/gi_reference_baselines/README.md`.
2. **Tier 1 integrity guard (`R2`):**
   - Add `test_g01_committed_gi_reference_baselines_valid` to `tools/perf/gi_reference/test_compare.py`.
3. **Repeatability & verification (`R2`):**
   - Execute **3× consecutive fresh** `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` runs and verify `3/3` return `Quality: pass | Exit: 0`.
   - Run `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py -v` (`11/11` pass).
4. **Docs, index & PR:**
   - Mark Spec 0387 / Plan 0387 `Approved`, add Spec 0387 row to `docs/specs/README.md` (preserving CRLF), commit all 6 planned files, push, open PR, and verify Linux CI green.

## Files / Modules Touched (expected)

- `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`
- `tests/performance/gi_reference_baselines/README.md`
- `tools/perf/gi_reference/test_compare.py`
- `docs/specs/0387-gi-reference-formal-quality-baseline.md`
- `docs/plans/0387-gi-reference-formal-quality-baseline.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Depends on merged [Spec 0385](../specs/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md) (`1ec12998`) and [Spec 0386](../specs/0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md) (`6a339126`).

## Verification Checklist

- [x] Clean freeze capture (`R1`): `gi_0387_freeze` exits `0` (`tool_status=pass`, `reference_status=ok`, 20/20 rows, 3/3 controls, converged T90 = `1`, zero host paths).
- [x] Repeatability (`R2`): 3× fresh `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` all return `Quality: pass | Exit: 0` (`breaches = 0`, `max|ΔNRMSE| <= 0.00372`, `max|ΔBias| <= 0.00516`, `T90 = 1`).
- [x] Tier 1 Python suite (`R2`): `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py -v` passes (`11/11`).
- [x] Hygiene & Linux CI: `git diff --check` clean, CRLF preserved in `docs/specs/README.md`, and Linux CI checks green on PR.

## Rollback Plan

Revert the PR commit; zero engine, shader, build, or existing baseline files are touched.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
