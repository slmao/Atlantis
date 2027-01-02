# Spec: GI Algorithm Reference Post-Wave-23 AMD Hardware Quality Baseline Refresh

- **Status:** Approved (Joint human review 2027-01-02; Option 1a)
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0395](../plans/0395-gi-reference-amd-baseline-refresh-post-wave23.md)
- **Related ADR(s):** None (operates strictly inside [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md), [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md), and [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md); zero engine, shader, VRAM, threshold, or C ABI changes)

## Summary

Refreshes the committed Windows RX 7900 XT `atlantis.gi_compare/1` GI Algorithm Reference hardware quality baseline (`tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`) and its canonical-LF SHA-256 entry in `APPROVED_BASELINES` (`tools/perf/gi_reference/compare.py`) from post-Wave-23 `main` (`85391916`), closing the GI Quality Sign-off HOLD recorded in [Spec 0393](0393-gi-wave23-hardware-qualification-and-kl1.md) (PR #841) after explicit maintainer selection of Option 1a.

## Motivation / Problem Statement

Following Wave 23 PR B ([Spec 0391](0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md), `d8764490`) and PR C ([Spec 0393](0393-gi-wave23-hardware-qualification-and-kl1.md), `85391916`), the legacy `6a339126` baseline fails closed with `Exit: 3` on every `full --require-baseline` run for two fully attributed reasons proven in PR #841's 3-way cross-measurement:
1. **`P2-2` (`offsetPrimaryBounceOrigin` edge-only pullback):** Removed `~100 µm` flat-interior pullback in CPU path tracing, changing `ref_digest` on all 5 `full` cases (`ref_mean_Y` delta `+2.3..+7.9 ppm`, `< 0.0008%`).
2. **`P2-3` (`surfelStableKey` sequential avalanche hash):** Eliminated XOR mirror-pair hash collisions (`0x19ba6971`), re-seeding the 16-ray cosine RNG on low-res `80×60` surfels (`25` surfels on `pbr_material_demo`, `143` on `cornell/front`). Single-variable ablation in PR #841 proved `P1-1`/`P1-2`/`P1-3`/`P2-1`/`P2-4` introduce **0 regressions** (`Exit: 0`, 20/20 pass), while `P2-3` alone moved `cornell/front S-ADAPT` Bias (`+0.13% → +3.23%`) and `pbr_material_demo/active S-ADAPT` single-frame f32 NRMSE (`43.50% → 46.21%`) while improving PBR `80×60` Bias into the historical `±15%` target (`+16.56% → +14.34%`, `320×240` `+20.15%`, `1080p` `+14.58%` / NRMSE `25.11%`).

Maintainer selected Option 1a (accept `P2-2` and `P2-3` with zero shader edits) to restore an active `Quality: pass | Exit: 0` hardware regression gate on `main`.

## Goals

- Capture a clean, Fatal-VVL + Sync-validated `--profile full` baseline JSON on `85391916` (`AMD Radeon RX 7900 XT`, driver `2.0.424 (0x008001a8)`, `win-x64`, `Release`, `80×60`, 20 rows, 3/3 passing controls, converged `T90`).
- Commit the updated `amd-radeon-rx-7900-xt-win-x64-release.json` (canonical LF, trailing newline, zero host paths), register its exact canonical-LF SHA-256, byte count, and revision (`85391916`) in `APPROVED_BASELINES` (`tools/perf/gi_reference/compare.py`), and update `tests/performance/gi_reference_baselines/README.md` + `docs/architecture/gi_reference_known_limitations.md` committed-baseline citations.
- Prove `3/3` consecutive fresh `run.py --profile full --baseline ... --require-baseline` executions return `Quality: pass | Exit: 0` with `Approved Baseline: True` and empty failure lists, and `test_compare.py` (`20/20`, including `test_g01` and `test_h05_a05`) passes.

## Non-Goals

- Zero native C++ engine, shader, `compare.py` threshold, `run.py`, VRAM, or C ABI changes.
- Does not touch `tests/performance/gi_regression_baseline.json` or Bistro official `--gate` baselines (handled separately in Step 2).

## Requirements

### Functional

- **R1 (Baseline Freeze & Registry Update):**
  - Generate fresh `run.py --build-dir build --config Release --profile full` on `85391916` under `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1`.
  - Verify `validate_full_baseline` passes (`schema == "atlantis.gi_compare/1"`, `profile == "full"`, `tool_status == "pass"`, `reference_status == "ok"`, `exit_code == 0`, 20 unique rows, 3/3 passing controls, converged `T90`, zero host/escaping paths).
  - Replace `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` (canonical LF bytes) and update `APPROVED_BASELINES["amd-radeon-rx-7900-xt-win-x64-release.json"]` (`sha256_lf`, `bytes_lf`, `revision = "85391916"`) in `tools/perf/gi_reference/compare.py`.
  - Update `tests/performance/gi_reference_baselines/README.md` (table revision/SHA/size) and `docs/architecture/gi_reference_known_limitations.md` (add `85391916` refreshed AMD baseline figures alongside historical `6a339126` context).
- **R2 (Repeatability & Gate Integrity Proof):**
  - Execute **3× consecutive fresh** `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` runs under Fatal VVL + Sync Validation; all `3/3` must return `Exit: 0`, `Sign-off: pass`, `Quality: pass`, `Approved Baseline: True`, 0 breaches, 0 compatibility errors.
  - Run full `test_compare.py` (`20/20` PASS, verifying `test_g01` and all `A01`–`A09` single-mutation anti-forgery tests remain green against the new baseline).

### Non-functional

- Zero regression threshold relaxation; zero engine/shader/VRAM/ABI changes.

## Architectural Impact

None — baseline data, `APPROVED_BASELINES` registry entry, and documentation citations only. No ADR required.

## Testing & Verification Plan

- 3× fresh `run.py --build-dir build --config Release --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` (Fatal VVL + Sync): `3/3` `Quality: pass | Exit: 0`.
- `python -m unittest discover -s tools/perf/gi_reference -p "test_*.py" -v` (`20/20` PASS).
- `git diff --check`, pure CRLF on `docs/specs/README.md`, relative Markdown link verification, and 5/5 Linux CI green.

## Risks & Open Questions

- **Risk (`cornell_partition/front` low-res atomic free-list pop variance):** Observed `<= 0.15 pp` run-to-run spread across 3 fresh `full` runs in PR #841, well inside `compare.py` limits (`±2.00 pp` Bias / `±1.72 pp` NRMSE); verified directly by 3/3 consecutive gated passes.
- **Open questions:** None (Option 1a selected by maintainer).
