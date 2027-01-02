# GI Algorithm Reference Quality Baselines

Committed `atlantis.gi_compare/1` hardware quality baselines for gated GI Algorithm Reference runs ([Spec 0371](../../../docs/specs/0371-gi-algorithm-reference-wave21c-automation-report-ci.md), [Spec 0374](../../../docs/specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md), [Spec 0383](../../../docs/specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md), [Spec 0387](../../../docs/specs/0387-gi-reference-formal-quality-baseline.md), [ADR 0404](../../../docs/adr/0404-rhi-device-info-and-gi-reference-hardening.md)).

## Committed Profiles

| File | GPU | Driver | Platform / Config | Source Rev | Canonical LF SHA-256 |
|---|---|---|---|---|---|
| `amd-radeon-rx-7900-xt-win-x64-release.json` | AMD Radeon RX 7900 XT | `2.0.424 (0x008001a8)` | `win-x64` / `Release` | `85391916` | `b2fb90aacf5c9b707a713ce634154cdd4c26b049f189dee1dd92962420835e0a` (208,298 B; refreshed [Spec 0395](../../../docs/specs/0395-gi-reference-amd-baseline-refresh-post-wave23.md) post-Wave-23) |

## Gated Invocation

```powershell
python tools/perf/gi_reference/run.py --build-dir build --config Release --profile full `
  --baseline tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json `
  --require-baseline --out build/gi_ref_gated
```

- Exit `0` (`Quality: pass`): all 20 case/variant rows, `cornell_light_step` T90, and 3 controls match provenance and stay within `compare.py` relative regression limits.
- Exit `1` (`Quality: fail`): quality regression breach on one or more rows (never waived by KL-1).
- Exit `3` (`Quality: baseline_missing_or_incompatible`): GPU, driver, platform, build config, resolution, `ref_digest`, or GI config mismatch (fail-closed by design; never silently ignored).

## Relative Regression vs Historical Absolute Targets

- **Relative regression gate (`compare.py`):** Compares each matched row against the committed baseline (`ΔNRMSE <= max(0.01, 5% · base)`, `|ΔBias| <= 0.02`, `ΔContact MAE/W <= max(0.005, 10% · base)`, `ΔDark excess <= max(0.005, 10% · base)`, `ΔJitter/W <= max(0.002, 10% · base)`, `ΔT90 <= 2` frames). Passing relative gating does **not** certify historical absolute targets.
- **Historical absolute targets (tracked separately):** e.g. `pbr_material_demo/active S-ADAPT` `±15%` at `80×60` and `+25%` ceiling at `320×240` ([Spec 0377](../../../docs/specs/0377-diffuse-gi-directional-roma-continuation.md), [Spec 0382](../../../docs/specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md); see [KL-1](../../../docs/architecture/gi_reference_known_limitations.md)). Sign-off reports always show relative and absolute verdicts side-by-side without hiding breaches.

## Refresh Policy

Never overwrite a committed baseline silently. Refresh or add a profile only in a human-reviewed PR when one of the following applies:

1. An approved GI shader/renderer change intentionally shifts quality metrics (cite the Spec/PR and attach before/after delta).
2. A hardware or GPU driver upgrade changes the matched `(gpu_name, driver_info)` tuple (record clean `3/3` consecutive `Quality: pass` runs on the new driver).
3. An approved reference-scene, CPU reference, or `full`-profile case-matrix update changes scene inputs or `ref_digest`. When `ref_digest` changes, keep the committed baseline read-only (preserving honest `Exit: 3`) and present a **3-way cross-measurement** on identical hardware and inputs — `(old GPU + old Ref)`, `(new GPU + old Ref)`, `(new GPU + new Ref)` — plus `3/3` reproducible `full` runs before human review authorizes any refresh ([Spec 0393](../../../docs/specs/0393-gi-wave23-hardware-qualification-and-kl1.md)).

All `*.json` files in this directory are validated in Tier 1 CI by `test_g01_committed_gi_reference_baselines_valid` in `tools/perf/gi_reference/test_compare.py` using `validate_full_baseline` + `APPROVED_BASELINES` canonical-LF SHA-256 verification (Spec 0387/0389: strict JSON, `atlantis.gi_compare/1`, exact 20-row `full` matrix + 3 controls + recomputed T90 curve, zero host/escaping paths, byte-integrity check, and clean self-comparison under `require_baseline=True`). Any new or refreshed baseline PR must register its canonical-LF SHA-256 in `APPROVED_BASELINES` (`tools/perf/gi_reference/compare.py`) in the same reviewed PR.
