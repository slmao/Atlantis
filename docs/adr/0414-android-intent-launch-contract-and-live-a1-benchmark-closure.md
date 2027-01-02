# ADR 0414: Android Intent Launch Contract & Live Physical A1 Benchmark Closure

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** slmao
- **Related Spec:** [Spec 0388](../specs/0388-android-intent-driven-hr1k-and-a1-30min-benchmark-closure.md)
- **Extends:** [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md), [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0409](0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md), [ADR 0411](0411-prototype-bridge-gate-soundness-cache-isolation-and-resident-soak.md)

## Context

`Spec 0384 / ADR 0411` hardened `W1` P3 benchmarking, raw-artifact recomputation, and single-process resident soak, leaving `A1` honestly `BLOCKED` because `AtlantisGameActivity` lacked an automated launch contract for non-interactive `HR-1K`, 12-tick frame capture, on-device ARM64 `O1` benchmarking, and 30-minute soak orchestration on non-rooted Release APKs (where `run-as` is unavailable).

## Decision

- **D1 — Zero-C++ Managed Intent Contract & App-Scoped Path Containment:** Place `AndroidLaunchConfig` in `Atlantis.Engine` (no Android SDK or `Atlantis.Rules.Core` dependency) to parse `atlantis_config_json` / extras and enforce strict containment under normalized `FilesDir` or `GetExternalFilesDir(null)` (`/sdcard/Android/data/<pkg>/files/...`, accessible to both the app and `adb push`/`pull` on non-rooted Release APKs). `AtlantisGameActivity` discovers optional `CreateFromLaunchArgs` and `RunLaunchUtility` hooks via reflection, sets `KeepScreenOn` in automated mode, skips `SurfaceView` attach in headless mode, and emits an atomic `atlantis_done_marker` JSON. `GameHost` skips surface-wait when `options.Headless` is true and falls back to `/proc/self/status` `VmHWM`/`WorkingSet64` when `Process.PeakWorkingSet64 <= 0`. Zero-extra default Interactive launches remain unchanged.
- **D2 — Physical A1 Official `gpu_debug_layers` VVL, On-Device ARM64 O1 & Raw-Artifact Recompute:** `run_p3_campaign.py --run-a1` executes the real packaged `N0 Release`, `N1 Release`, and `N1 Debug` APKs on the target physical device, activates `VK_LAYER_KHRONOS_validation` solely via Android's sanctioned `gpu_debug_layers` settings (always reset in `try/finally`), measures on-device ARM64 `gameplayStepP50Ms` inside each APK (`o1_bench`), runs single-process resident soak with independent `adb` PID/PSS/RSS/battery-temp monitoring, persists all raw artifacts under `run_dir/a1/`, and recomputes `A1` verdicts in `--recompute-dir` strictly from those raw disk files without extrapolating `W1`.

## Consequences

- **Positive:** Closes live physical `A1` verification (`VVL=0`, 12-tick SSIM/MAE, `HR-1K` 301..900 telemetry, paired ARM64 `N0`/`N1`, 30-minute resident soak, and raw-artifact `--recompute-dir`) with zero C++/ABI/shader/NuGet changes and full desktop CI testability of the launch parser.
- **Trade-offs:** Interleaved 5-group `N0`/`N1` benchmarking reinstalls the same `com.atlantis.harborrush` package 6 times (~25s total over USB) to keep packaged APKs 100% unmodified.

## Alternatives Considered

- *Adding a C++ JNI bridge or custom C ABI launch struct:* rejected because `RuntimeApplication` already supports Android headless/capture/swapchain, and a pure-managed contract avoids C++ churn while staying testable on desktop CI.
- *Shipping separate N0/N1 Android package IDs:* rejected because modifying package IDs alters release packaging parity; reusing consecutive identical arms limits `adb install -r` to 6 installs across 5 groups.
