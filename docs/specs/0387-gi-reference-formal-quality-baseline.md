# Spec: GI Algorithm Reference Formal Hardware Quality Baseline Freeze

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0387](../plans/0387-gi-reference-formal-quality-baseline.md)
- **Related ADR(s):** None (operates within [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) and [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) baseline/provenance contracts; builds on [Spec 0371](0371-gi-algorithm-reference-wave21c-automation-report-ci.md), [Spec 0374](0374-gi-algorithm-reference-wave21d-audit-hardening.md), [Spec 0383](0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md), [Spec 0385](0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md), and [Spec 0386](0386-surfel-maintain-fair-rotation-and-wave17b-temporal-suite.md))

## Summary

Freeze and commit Atlantis's first formal, hardware-matched `atlantis.gi_compare/1` GI Algorithm Reference quality baseline JSON (`tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`) captured cleanly from post-Spec 0386 `main` (`6a339126`), enabling real `Quality: pass / fail` regression gating (`run.py --profile full --baseline ... --require-baseline`) and automated Tier 1 schema/provenance validation of all committed GI Reference baselines.

## Motivation / Problem Statement

Through Specs 0369–0386, Atlantis built and audit-hardened the full GI Algorithm Reference pipeline (`W-DDA / W-ROMA / S-ROMA / S-ADAPT` across `cornell/front`, `cornell/offscreen_red`, `cornell_partition/front`, `mesh_room/front`, `pbr_material_demo/active`, 50-frame `T90`, and 3 physical controls) with bit-for-bit multi-process determinism on `pbr_material_demo`, `0.24 pp` spread on `cornell_partition`, and exact `same_state_frozen` diagnostics (`max(ws+ww) = 1.0`). However, no formal baseline JSON has been committed yet, leaving every `--profile full` run at `Quality: unbaselined`.

## Goals

- Commit an audited, host-path-free `atlantis.gi_compare/1` baseline JSON for the reference Windows desktop profile (`AMD Radeon RX 7900 XT`, driver `2.0.424 (0x008001a8)`, `win-x64`, `Release`, `80×60`, all 20 case/variant rows + `cornell_light_step` T90).
- Prove via **3× fresh independent** `run.py --profile full --baseline <path> --require-baseline` executions that the frozen baseline achieves `Quality: pass | Exit: 0` reproducibly with zero compatibility errors and zero flaky threshold breaches.
- Add a Tier 1 Python unit check in `tools/perf/gi_reference/test_compare.py` verifying every committed `tests/performance/gi_reference_baselines/*.json` parses strictly, carries complete provenance, contains zero host paths, and self-checks cleanly (`quality_status == "pass"`).

## Non-Goals

- Changing any native C++ engine code, shaders, `compare.py` regression thresholds, `run.py` capture logic, Linux Tier 2 `lavapipe` smoke behavior, or existing `tests/performance/gi_regression_baseline.json`.
- Freezing a `lavapipe` software-Vulkan baseline (Linux Tier 2 CI remains `smoke` / `smoke_only`).
- Hardware Bistro 1080p `--gate` baseline refresh (`P1-7`, handled separately).

## Requirements

### Functional

- **R1 (Committed Hardware GI Reference Baseline):**
  - Generate a fresh `--profile full` capture on clean `origin/main` (`6a339126`, Windows `x64` `Release`, AMD Radeon RX 7900 XT, driver `2.0.424 (0x008001a8)`) with `tool_status == "pass"`, `reference_status == "ok"`, `exit_code == 0`, 20/20 matched case/variant rows (`diagnostics_replay == "same_state_frozen"`), 3/3 passing controls, and converged `cornell_light_step` T90 (`t90_frames <= 32`).
  - Commit the resulting `summary.json` verbatim (UTF-8, trailing newline, zero host absolute paths) to `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`.
  - Add a concise [README.md](../../tests/performance/gi_reference_baselines/README.md) documenting the baseline directory contract, exact invocation command (`--baseline ... --require-baseline`), and explicit refresh policy (only on approved quality change, driver/hardware profile change, or reference-scene change — never silent overwrite).
- **R2 (Repeatability Proof & Tier 1 Baseline Integrity Guard):**
  - Verify **3× consecutive fresh** `run.py --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` runs ALL return `exit 0` with `quality_status == "pass"` and zero compatibility/regression/data errors.
  - Add `test_g01_committed_gi_reference_baselines_valid` in [test_compare.py](../../tools/perf/gi_reference/test_compare.py) verifying that every `tests/performance/gi_reference_baselines/*.json`:
    1. Loads strictly under `load_json_strict` with `schema == "atlantis.gi_compare/1"`, `profile == "full"`, `tool_status == "pass"`, `reference_status == "ok"`, `exit_code == 0`, `len(cases) == 20`, and `len(t90_experiments) >= 1`.
    2. Contains zero host absolute path strings (`C:/`, `C:\`, `D:/`, `D:\`, `/home/`, `/Users/`).
    3. Passes `compare_against_baseline(cases, t90_experiments, baseline_path, require_baseline=True)` with `quality_status == "pass"` and empty error lists (verifying every row & T90 provenance key is complete and non-duplicate under Spec 0383 strict rules).

### Non-functional

- **Zero native/shader/VRAM/CI-runtime impact:** Only adds committed JSON + concise README + fast (`< 50 ms`) Tier 1 Python test in `test_compare.py`.
- **Governance hygiene:** Preserves `tests/performance/gi_regression_baseline.json` untouched; strictly documents hardware/driver provenance so cross-driver runs fail closed with exit `3` (`baseline_missing_or_incompatible`) rather than silently passing.

## Proposed Design

- `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json`: frozen `atlantis.gi_compare/1` output from clean `6a339126` `run.py --profile full`.
- `tests/performance/gi_reference_baselines/README.md`: concise usage and baseline-refresh governance rules.
- `tools/perf/gi_reference/test_compare.py`: add `test_g01_committed_gi_reference_baselines_valid`.

## Architectural Impact

None — operates strictly inside [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) and [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) with zero engine, shader, build, or schema changes.

## Alternatives Considered

- **Auto-discover baseline inside `run.py` by default:** Risks surprising developers on mismatched GPUs/drivers with exit `3`; keeping `--baseline <path> --require-baseline` explicit matches `Spec 0371` / `Spec 0374` and keeps local/CI usage transparent.

## Testing & Verification Plan

- Repeatability: 3× fresh `python tools/perf/gi_reference/run.py --build-dir build --config Release --profile full --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json --require-baseline` all exit `0` with `Quality: pass`.
- Tier 1 Python suite: `python -m unittest discover -s tools/perf/gi_reference -p test_compare.py -v` passes (`11/11` including `test_g01`).
- Linux CI (`Classify Changes`, `Docs & Script Hygiene`, `Linux Debug Tier 1` running `test_compare.py` with `test_g01`).

## Risks & Open Questions

- **Risk (driver update):** Updating AMD Adrenalin beyond `2.0.424` will intentionally cause `--require-baseline` to return exit `3` (`baseline_missing_or_incompatible`), requiring an explicit human-reviewed baseline refresh. This is the intended fail-closed behavior per ADR 0404.
- **Open questions:** None.
