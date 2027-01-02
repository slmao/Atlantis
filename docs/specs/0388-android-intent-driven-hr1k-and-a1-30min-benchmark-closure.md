# Spec 0388: Android Intent-Driven HR-1K & Live A1 30-Minute Benchmark Closure

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0388](../plans/0388-android-intent-driven-hr1k-and-a1-30min-benchmark-closure.md)
- **Related ADR(s):** [ADR 0414](../adr/0414-android-intent-launch-contract-and-live-a1-benchmark-closure.md) (Accepted; extends [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md), [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md) & [ADR 0411](../adr/0411-prototype-bridge-gate-soundness-cache-isolation-and-resident-soak.md))

## Summary

Add a pure-managed, path-contained Android Intent launch contract to `Atlantis.Engine` / `Atlantis.Android` and generic v2 `IGameModule` hooks so physical Android `A1` devices execute deterministic `HR-Play`, `HR-1K`, `unseen_holdout_pincer`, 12-tick visual SSIM/MAE capture, official `VK_LAYER_KHRONOS_validation` `VVL=0` verification, paired ARM64 `N0` vs `N1` benchmarks, cold/warm launch checks, and single-process 30-minute resident soak end-to-end inside `run_p3_campaign.py` with independent raw-artifact `--recompute-dir` verification.

## Non-Goals

- Modifying C++ `src/`, `shaders/`, C ABI, `NuGet.config`, `src/editor_app/`, `official_30_rounds.json`, or frozen `benchmarks/prototype_bridge/p3_config.json`.
- Adding an `Atlantis.Rules.Core` reference to `Atlantis.Engine` or `Atlantis.Android`.
- Fabricating or extrapolating `W1` metrics onto `A1`, or bypassing Android security/sandbox restrictions.

## Requirements

- **R1 — Pure-Managed Android Intent Launch Contract & Host Fixes (`ADR 0414 D1`):**
  - Add `AndroidLaunchConfig` in `Atlantis.Engine` (zero Android SDK dependency, testable on desktop CI) supporting `atlantis_config_json` plus matching single extras (`atlantis_mode`, `atlantis_policy`, `atlantis_workload`, `atlantis_schedule`, `atlantis_input_stream`, `atlantis_headless`, `atlantis_width`, `atlantis_height`, `atlantis_replay`, `atlantis_exit_on_complete`, `atlantis_max_frames`, `atlantis_validation`, `atlantis_trace_out`, `atlantis_workload_report`, `atlantis_timing_json`, `atlantis_soak_cycles`, `atlantis_soak_seconds`, `atlantis_soak_report`, `atlantis_captures`, `atlantis_o1_bench_out`, `atlantis_o1_warmup`, `atlantis_o1_runs`, `atlantis_done_marker`).
  - Strictly contain every Intent-supplied input/output path under normalized app-private `FilesDir` or `GetExternalFilesDir(null)` (`/sdcard/Android/data/<pkg>/files/...`), rejecting `..` traversal or external paths.
  - Preserve 100% unchanged default Interactive launch when no `atlantis_*` extras are passed.
  - Update `GameHost.cs`: (a) guard surface-wait as `(!isSurfaceReady && !options.Headless && replayReader is null)` so Android offscreen headless soak never stalls on `SurfaceView`; (b) fall back to Linux/Android `/proc/self/status` (`VmHWM`, then `WorkingSet64`) when `Process.PeakWorkingSet64 <= 0` so `FrameTimingSummary.PeakWorkingSetBytes` reports genuine positive peak RSS.
  - Update `AtlantisGameActivity.cs`: parse Intent/JSON config, apply `WindowManagerFlags.KeepScreenOn` in automated mode, skip `SurfaceView` native attach when `options.Headless == true`, reflect optional module hooks `CreateFromLaunchArgs(string dataRoot, IReadOnlyDictionary<string, string> args)` and `RunLaunchUtility(string dataRoot, IReadOnlyDictionary<string, string> args)` (falling back cleanly to default constructor for v1 / Path A modules), and emit atomic `atlantis_done_marker` JSON (`exitCode`, `pid`, `elapsedSec`, `mode`, `deviceModel`) after `GameHost.Run` / utility completion.
- **R2 — Generic v2 Scaffolder & Zero-Edit HarborRush Lockstep:**
  - Emit `CreateFromLaunchArgs` and `RunLaunchUtility` (`mode == "o1_bench"`, executing `BehaviorIrEngine.RunPolicy` inside the packaged `N0`/`N1` APK against its own extracted `optimization_state.json` with `recordTickDigests: false`) plus `/proc/self/status` `VmRSS` soak fallback in `PrototypeProjectScaffolder.cs`.
  - Sync `examples/csharp/HarborRush/src/GameLogic/HarborRushModule.cs` verbatim so `PB-39` zero-edit verification stays green.
- **R3 — Live Physical `A1` Runner & Raw-Artifact Recompute (`ADR 0414 D2`):**
  - Extend `tools/perf/prototype_bridge/run_p3_campaign.py` with `--run-a1`, `--android-serial`, `--a1-soak-minutes` (default `30.0`), `--a1-only`, and `--android-browser-timing-json` (omitted -> `migration_gain_established = INCOMPARABLE`); without `--run-a1` or an attached device, `A1` remains strictly `BLOCKED`.
  - Persist all live `A1` raw artifacts symmetrically under `run_dir/a1/`: `packages/closure.json` (`N0 Release`, `N1 Release`, `N1 Debug`), `parity/vvl_summary.json` (official `gpu_debug_layers = VK_LAYER_KHRONOS_validation` with guaranteed `try/finally` device cleanup + `svc power stayon` restore), `parity/{hr_play,hr_1k,holdout}_{n0,n1}.trace.json`, `parity/hr_1k_n1.workload.json` (`301..900` `1000/1000/1000`), `visual/{hr_play,hr_1k}/` (12 ticks SSIM/MAE), `perf/{hr_play,hr_1k}/summary.json` (5 interleaved groups with on-device ARM64 `gameplayStepP50Ms` + live `1280×720` `frameP95Ms`/`frameP99Ms`/`peakWorkingSetBytes`), `perf/launch/launch_summary.json` (5 cold + 5 warm windowed `am start -W`), `perf/soak/resident_soak_raw.json` + `adb_telemetry.json` (single-process resident soak with periodic `adb` PID/PSS/RSS/battery-temp monitoring), and `device_info.json`.
  - Extend `recompute_verdicts_from_run_dir` to independently reconstruct `A1` strictly from `run_dir/a1/` raw files whenever present while remaining 100% backward compatible with legacy `a1_probe.json` (`BLOCKED`) directories.
- **R4 — Verification:**
  - Add `PB-66`–`PB-68` in `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs` (and update `tests/csharp/CMakeLists.txt`), expand `tools/perf/prototype_bridge/test_p3_harness.py` for `A1` raw-artifact recompute / `< 30 min` `INCONCLUSIVE` / VVL-unconfirmed `FAIL` / `BLOCKED` compatibility, and execute live Xiaomi 14 (`b4c5620a`) 1-min smoke + 30-min formal soak + `--recompute-dir`.

## Architectural Impact

**Yes** — see [ADR 0414](../adr/0414-android-intent-launch-contract-and-live-a1-benchmark-closure.md) (Accepted).
