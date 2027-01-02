# GI Algorithm Reference Quality Baselines

Committed `atlantis.gi_compare/1` hardware quality baselines for gated GI Algorithm Reference runs ([Spec 0371](../../../docs/specs/0371-gi-algorithm-reference-wave21c-automation-report-ci.md), [Spec 0374](../../../docs/specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md), [Spec 0383](../../../docs/specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md), [Spec 0387](../../../docs/specs/0387-gi-reference-formal-quality-baseline.md), [ADR 0404](../../../docs/adr/0404-rhi-device-info-and-gi-reference-hardening.md)).

## Committed Profiles

| File | GPU | Driver | Platform / Config | Source Rev | Canonical LF SHA-256 |
|---|---|---|---|---|---|
| `amd-radeon-rx-7900-xt-win-x64-release.json` | AMD Radeon RX 7900 XT | `2.0.424 (0x008001a8)` | `win-x64` / `Release` | `6a339126` | `8873777e7e019f326b5c64da6a3911c498ae342890c7c63a888a7829a3b242fe` (208,227 B) |

## Gated Invocation

```powershell
python tools/perf/gi_reference/run.py --build-dir build --config Release --profile full `
  --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json `
  --require-baseline --out build/gi_ref_gated
```

- Exit `0` (`Quality: pass`): all 20 case/variant rows, `cornell_light_step` T90, and 3 controls match provenance and stay within `compare.py` regression limits.
- Exit `1` (`Quality: fail`): quality regression breach on one or more rows.
- Exit `3` (`Quality: baseline_missing_or_incompatible`): GPU, driver, platform, build config, resolution, or GI config mismatch (fail-closed by design; never silently ignored).

## Refresh Policy

Never overwrite a committed baseline silently. Refresh or add a profile only in a human-reviewed PR when one of the following applies:

1. An approved GI shader/renderer change intentionally shifts quality metrics (cite the Spec/PR and attach before/after delta).
2. A hardware or GPU driver upgrade changes the matched `(gpu_name, driver_info)` tuple (record clean `3/3` consecutive `Quality: pass` runs on the new driver).
3. An approved reference-scene or `full`-profile case-matrix update changes scene inputs.

All `*.json` files in this directory are validated in Tier 1 CI by `test_g01_committed_gi_reference_baselines_valid` in `tools/perf/gi_reference/test_compare.py` using `validate_full_baseline` + `APPROVED_BASELINES` canonical-LF SHA-256 verification (Spec 0387/0389: strict JSON, `atlantis.gi_compare/1`, exact 20-row `full` matrix + 3 controls + recomputed T90 curve, zero host/escaping paths, byte-integrity check, and clean self-comparison under `require_baseline=True`). Any new or refreshed baseline PR must register its canonical-LF SHA-256 in `APPROVED_BASELINES` (`tools/perf/gi_reference/compare.py`) in the same reviewed PR.
