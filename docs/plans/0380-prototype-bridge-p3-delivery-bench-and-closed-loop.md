# Plan 0380: Windows W1 & Android A1 Delivery, Paired T/N0/N1 Benchmarks, Visual SSIM Gate & Closed-Loop Demo

- **Spec:** [Spec 0380](../specs/0380-prototype-bridge-p3-delivery-bench-and-closed-loop.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved

## Milestones & Sequencing

`M1` → `M2` → `M3` → `M4`:
1. **M1 (`Spec R1/R2`):** Add frozen `benchmarks/prototype_bridge/p3_config.json` and pure-stdlib PNG luminance SSIM/MAE comparator `tools/perf/prototype_bridge/compare_frames.py` (with amplified diff PNG export and fail-closed threshold checks).
2. **M2 (`Spec R3`):** Implement `tools/perf/prototype_bridge/run_p3_campaign.py` (relocated W1 Validation/Timing dual-build closure check, paired `N0`/`N1` + optional `T` rounds, cold/warm launch, soak drift evaluator, live `adb` A1 probe with honest `Blocked` fallback, closed-loop 3-reject + 1-retain + holdout demo, and 3-verdict report emitter).
3. **M3 (`Spec R4`):** Add `tools/perf/prototype_bridge/test_p3_harness.py` and **`PB-53`–`PB-56`** in `Atlantis.PrototypeBridge.Tests` (update `tests/csharp/CMakeLists.txt` comment).
4. **M4 (`Spec R4`):** Execute real Windows W1 relocated `HarborRush` (`N0`/`N1`, `VVL = 0`, 12-tick visual SSIM/MAE, 5× cold/warm launch, paired rounds, closed-loop demo, soak smoke/run), run full C#/Python/governance regression (`PB-01..PB-56` Release & Debug), and open PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0380-*.md`, `docs/plans/0380-*.md`, `docs/adr/0409-*.md`, `docs/specs/README.md`.
- **Benchmarks & Tooling:** `benchmarks/prototype_bridge/p3_config.json`, `tools/perf/prototype_bridge/{compare_frames,run_p3_campaign,test_p3_harness}.py`.
- **Tests:** `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [ ] Harness & visual comparator self-tests: `python tools/perf/prototype_bridge/test_p3_harness.py` PASS (SSIM/MAE, 3-verdict separation, soak/launch drift, closed-loop 3-reject + 1-retain).
- [ ] Real Windows W1 live campaign (`HarborRush` relocated, `ATLANTIS_SDK_ROOT` unset): Validation (`VVL = 0`, 12-tick N0 vs N1 SSIM ≥ 0.99 & MAE ≤ 2/255), Timing (`--no-validation`), 5× cold/warm launch, closed-loop demo (3 rejections + 1 retained `N1` + holdout PASS), soak check, and honest `A1` disposition recorded.
- [ ] Suites & governance: `PB-01..PB-56` (Release & Debug), `Rules`, `Experiment`, `Playtest`, `WebExport`, `self_test.py --fast-ci`, `ablation_self_test.py`, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet/runtime edits; all existing showcases and tests unaffected). Follows [definition-of-done.md](../process/definition-of-done.md).
