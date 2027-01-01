# Spec 0380: Windows W1 & Android A1 Delivery, Paired T/N0/N1 Benchmarks, Visual SSIM Gate & Closed-Loop Demo

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0380](../plans/0380-prototype-bridge-p3-delivery-bench-and-closed-loop.md)
- **Related ADR(s):** [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md) (Accepted; extends [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0406](../adr/0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md) & [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md))

## Summary

Deliver **BR-P3**: (1) frozen pre-registered benchmark/verdict manifest (`benchmarks/prototype_bridge/p3_config.json`); (2) pure-stdlib PNG luminance **SSIM / MAE** visual comparator (`tools/perf/prototype_bridge/compare_frames.py`); (3) Windows W1 + Android A1 relocated delivery, paired `T / N0 / N1` benchmark, cold/warm launch, soak drift, and closed-loop optimization orchestrator (`tools/perf/prototype_bridge/run_p3_campaign.py`) emitting **three strictly separated verdicts** (`native_deliverable`, `auto_opt_effective`, `migration_gain_established`) with honest `PASS / FAIL / BLOCKED / INCOMPARABLE / INCONCLUSIVE` classification; and (4) self-tests (`test_p3_harness.py` + `PB-53`–`PB-56`).

## Non-Goals

- Modifying C++ `src/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.
- Extrapolating absent hardware (when no live `adb` Android device/emulator is attached, Android APK build is recorded as `Build PASS` and live `A1` is explicitly reported `Blocked`).
- Auto-accepting visual golden updates or claiming relative speedup without paired `T` vs `N1` data.

## Requirements

- **R1 — Frozen Pre-Registered Configuration & Dual-Build Closure (`ADR 0409 D1`):**
  - Commit `benchmarks/prototype_bridge/p3_config.json` freezing W1 (`1920×1080` / `1280×720`, 120 FPS: P95 ≤ 8.33 ms, P99 ≤ 12.5 ms) and A1 (`1280×720`, 60 FPS: P95 ≤ 16.67 ms, P99 ≤ 25 ms) budgets, frame-interval `>1.5×` ≤ 1%, visual thresholds (N0 vs N1 luminance **SSIM ≥ 0.99**, per-channel **MAE ≤ 2/255** across ≥ 12 ticks), paired improvement gates (`(N0−N1)/N0 ≥ 15%` & `(T−N1)/T ≥ 20%` on ≥ 4/5 interleaved groups), soak drift (`≤ 10%` P95, `≤ 5%` RSS), and cold/warm launch (`≥ 5` runs, regression ≤ 5%).
  - Verify separate **Validation** (VVL enabled, `0` errors/warnings, trace/PNG capture) vs **Timing** (Release `--no-validation`, no per-tick trace/PNG) relocated Windows packages (`ATLANTIS_SDK_ROOT` unset, cwd outside package, zero forbidden binaries/dev-server/source refs) and Android APK build closure (`runtimeData` + content-stamp verified; `Build PASS` distinct from live `A1`).
- **R2 — Visual Image-Regression Comparator (`tools/perf/prototype_bridge/compare_frames.py`, `ADR 0409 D2`):**
  - Pure-stdlib PNG reader computing exact per-frame luminance SSIM and RGB channel MAE across ≥ 12 ticks (`HR-Play` & `HR-1K`, covering spawn, peak, combat, emissive/transparent, clear, HUD), emitting per-frame amplified diff PNGs and `atlantis.visual_parity_report/1`. Fails closed on missing ticks, dimension mismatch, or threshold breach; never auto-updates goldens.
- **R3 — Paired `T / N0 / N1`, Soak & Closed-Loop Orchestrator (`tools/perf/prototype_bridge/run_p3_campaign.py`, `ADR 0409 D3`):**
  - Runs paired interleaved `N0` vs `N1` (+ optional browser `T`) short rounds, cold/warm launch measurements, soak stability window (configurable `--soak-minutes`, default `30` in full mode; compares first vs last 5-min P95 & RSS), and optional live `adb` Android `A1` execution (reporting `A1 = Blocked` cleanly if `adb devices` is empty).
  - Executes the **Closed-Loop Auto-Optimization Demo (`P3.4`)**: collects `N0` baseline → runs `Analyze/Plan/Apply` → verifies 4 mandatory dispositions in one report (`atlantis.p3_closed_loop_report/1`): (a) reject semantic-divergent candidate, (b) reject visually-degraded candidate (`SSIM < 0.99`), (c) reject perf-regressed candidate, (d) retain measured improving `N1` on real `HarborRush` + holdout wave check; recovers baseline `N0` after every rejection.
  - Emits the **3 separate verdicts** per device (`native_deliverable`, `auto_opt_effective`, `migration_gain_established`) enforcing `Blocked`/`Incomparable`/`Inconclusive`/`Fail`/`Pass` rules.
- **R4 — Verification (`test_p3_harness.py` + `PB-53`–`PB-56` + Live W1 Run):**
  - `test_p3_harness.py` tests SSIM/MAE accuracy & degradation detection, 3-verdict separation & `Blocked`/`Incomparable` rules, soak/launch drift math, and closed-loop 3-reject + 1-retain recovery.
  - Add **`PB-53`–`PB-56`** in `Atlantis.PrototypeBridge.Tests` (frozen `p3_config.json` validation, `N1` package closure quarantine, `HarborRush` `N0`/`N1` strict equivalence + `O1–O5` end-to-end, and closed-loop multi-fault recovery).
  - Execute live Windows W1 campaign (`HarborRush` relocated `N0` vs `N1`, 12-tick visual SSIM/MAE with `VVL = 0`, 5× cold/warm launch, paired short rounds, closed-loop 3-reject + 1-retain demo, and soak run) and record raw evidence & honest `A1` status.

## Architectural Impact

**Yes** — see [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md) (Accepted).
