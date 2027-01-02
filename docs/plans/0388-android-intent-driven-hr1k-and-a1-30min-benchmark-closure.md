# Plan 0388: Android Intent-Driven HR-1K & Live A1 30-Minute Benchmark Closure

- **Spec:** [Spec 0388](../specs/0388-android-intent-driven-hr1k-and-a1-30min-benchmark-closure.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved (2027-01-02; Option A — 1-min smoke + full 30-min live Xiaomi 14 A1 closure in one PR)

## Milestones & Sequencing

`M1` → `M2` → `M3` → `M4`:
1. **M1 (`Spec R1`):** Write Spec 0388 / Plan 0388 / ADR 0414 + `docs/specs/README.md` row; add `src/csharp/Atlantis.Engine/AndroidLaunchConfig.cs`; apply minimal `GameHost.cs` headless surface-wait & Linux/Android `VmHWM` fallback fixes; update `src/csharp/Atlantis.Android/AtlantisGameActivity.cs` with Intent/JSON parsing, `KeepScreenOn`, headless surface skip, reflection hooks, and atomic `atlantis_done_marker`.
2. **M2 (`Spec R2` & `R4` C# tests):** Add `CreateFromLaunchArgs`, `RunLaunchUtility("o1_bench")`, and `/proc/self/status` `VmRSS` fallback to `PrototypeProjectScaffolder.cs` and sync `examples/csharp/HarborRush/src/GameLogic/HarborRushModule.cs`; add `PB-66`–`PB-68` in `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs` (update `tests/csharp/CMakeLists.txt`); run Release & Debug `PB-01..PB-68` plus `Rules`/`Experiment`/`Playtest`/`WebExport`.
3. **M3 (`Spec R3` & `R4` Python tests):** Implement live `A1` `adb` runner (`--run-a1`, `--android-serial`, `--a1-soak-minutes`, `--a1-only`, `--android-browser-timing-json`) and `A1` raw-artifact `--recompute-dir` in `tools/perf/prototype_bridge/run_p3_campaign.py`; expand and run `tools/perf/prototype_bridge/test_p3_harness.py`.
4. **M4 (Live Xiaomi 14 Verification & PR):** Stage updated SDK with `arm64-v8a` runtime; execute live Xiaomi 14 (`b4c5620a`) 1-min full-pipeline `A1` smoke + `--recompute-dir`, then execute full 30-minute formal `A1` soak closure + `--recompute-dir`; run governance & diff checks; open review-ready PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0388-android-intent-driven-hr1k-and-a1-30min-benchmark-closure.md`, `docs/plans/0388-android-intent-driven-hr1k-and-a1-30min-benchmark-closure.md`, `docs/adr/0414-android-intent-launch-contract-and-live-a1-benchmark-closure.md`, `docs/specs/README.md`.
- **Managed Runtime & Android Host:** `src/csharp/Atlantis.Engine/AndroidLaunchConfig.cs` (new), `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Android/AtlantisGameActivity.cs`.
- **Scaffolder & HarborRush:** `src/csharp/Atlantis.PrototypeBridge/PrototypeProjectScaffolder.cs`, `examples/csharp/HarborRush/src/GameLogic/HarborRushModule.cs`.
- **Benchmarks & Tests:** `tools/perf/prototype_bridge/run_p3_campaign.py`, `tools/perf/prototype_bridge/test_p3_harness.py`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [ ] `PB-01..PB-68` pass 100% in both Release and Debug (`PB-39` zero-edit match, `PB-66` path-containment & parsing, `PB-67` `CreateFromLaunchArgs` + `o1_bench`, `PB-68` default/headless regressions); `Rules`/`Experiment`/`Playtest`/`WebExport` pass.
- [ ] `test_p3_harness.py` passes 100% including `A1` raw-artifact `--recompute-dir`, `< 30 min` `INCONCLUSIVE`, VVL-unconfirmed `FAIL`, and legacy `BLOCKED` backward compatibility.
- [ ] Live Xiaomi 14 (`b4c5620a`) 1-min smoke & full 30-minute formal `A1` campaign complete cleanly with `VVL = 0` (`Loaded layer VK_LAYER_KHRONOS_validation` confirmed), `gpu_debug_layers` & `stayon` restored, and `--recompute-dir` reporting `matchesSaved: true`.
- [ ] Governance clean: zero C++/shader/C ABI/NuGet/`p3_config.json` diffs, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet edits). Follows [definition-of-done.md](../process/definition-of-done.md).
