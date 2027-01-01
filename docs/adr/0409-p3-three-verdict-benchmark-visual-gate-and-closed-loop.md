# ADR 0409: BR-P3 Three-Verdict Benchmark Contract, Pure-Stdlib Visual SSIM Gate & Closed-Loop Harness

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Related Spec:** [Spec 0380](../specs/0380-prototype-bridge-p3-delivery-bench-and-closed-loop.md)
- **Extends:** [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0406](0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md), [ADR 0408](0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md)

## Context

Shipping Three.js-to-Atlantis migration and auto-optimization (`O1–O5`) requires pre-registered hardware budgets, strict separation of Validation vs Timing builds, objective image-regression checks (`N0` vs `N1`), honest handling of unavailable target hardware (`A1 = Blocked` vs `Build PASS`), and an automated closed-loop demonstration that rejects semantic, visual, and performance regressions before retaining a candidate.

## Decision

- **D1 — Frozen Pre-Registered Manifest (`benchmarks/prototype_bridge/p3_config.json`):** Freeze W1/A1 frame budgets, visual SSIM/MAE thresholds, capture tick sets, paired-round ratios, and soak drift caps in version control prior to measurement so candidate selection cannot cherry-pick metrics.
- **D2 — Zero-Dependency Visual SSIM/MAE Gate (`compare_frames.py`):** Implement PNG decoding (`zlib`/filter reconstruction), luminance SSIM (`≥ 0.99`), per-channel MAE (`≤ 2/255`), and diff PNG output in pure Python stdlib (no Pillow/NumPy dependency) so Linux CI and Windows hosts verify visual parity deterministically without altering golden files.
- **D3 — Three Strictly Separated Verdicts & Closed-Loop Orchestrator (`run_p3_campaign.py`):** Emit independent verdicts per platform for `native_deliverable`, `auto_opt_effective`, and `migration_gain_established` using closed states (`PASS | FAIL | BLOCKED | INCOMPARABLE | INCONCLUSIVE`), explicitly prohibiting cross-device extrapolation and requiring 3 fault rejections + 1 valid retention + holdout check for the closed-loop demo.

## Consequences

- **Positive:** Auditable, reproducible delivery/performance/visual governance across Windows W1 and future Android A1 devices with zero third-party Python packages and zero engine/C++ churn.
- **Trade-offs:** Pure-stdlib SSIM on full 1280×720 PNGs takes ~1–2 s/frame in Python (mitigated by 8×8 block luminance windowing and small 12-tick capture sets).

## Alternatives Considered

- *Collapsing delivery, optimization speedup, and Three.js comparison into a single pass/fail boolean:* rejected (conflates independent claims and hides missing hardware or incomparable measurement conditions).
- *Adding Pillow/scikit-image dependencies for SSIM:* rejected (breaks zero-dependency CI/tooling hygiene across Windows and Linux runners).
