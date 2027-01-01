# Plan 0378: Explainable & Rollbackable Offline Auto-Optimization Pipeline (O1–O5)

- **Spec:** [Spec 0378](../specs/0378-prototype-bridge-auto-optimization-pipeline.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0378, Plan 0378, ADR 0408)

## Milestones & Sequencing

`M1` → `M2` → `M3` → `M4`:
1. **M1 (`Spec R2 O1`):** Implement `O1` optimized kernel inside `BehaviorIrEngine.cs` (pre-sorted schedule cursor, compact active-actor index table preserving exact tie-break, pre-bound integer var/action indices, zero-alloc steady-state timing mode, `useOptimizedKernel` + `recordTickDigests` options) and verify 0-divergence parity vs `N0` across all 3 games + 32 seeds.
2. **M2 (`Spec R1/R2 O2–O5`):** Implement `src/csharp/Atlantis.PrototypeBridge/Optimization/` (`OptimizationModels.cs`, `OptimizationAnalyzer.cs`, `GeometryMaterialDeduplicator.cs`, `AssetClosurePruner.cs`, `OptimizationPipeline.cs`) and wire `optimize-{analyze,plan,apply,verify,select}` into `Atlantis.Experiment.Cli/Program.cs`.
3. **M3 (`Spec R3`):** Add **`PB-45`–`PB-52`** in `Atlantis.PrototypeBridge.Tests` (32-seed `N0`/`N1` equivalence, `O1` 0 B/tick alloc & speedup, `O2` ≥ 80% dedup + protection/winding preservation, `O3` ≥ 25% pruning, `O4/O5` idempotence/toggles/cache invalidation/fault-injected rollback) and `tools/perf/prototype_bridge/run_opt_bench.py` (separate micro-probe & real-game `HR-Play`/`HR-1K` reports).
4. **M4 (`Spec R3`):** Run `run_opt_bench.py` on Windows (confirming `O1 ≥ 25%`, `O2 ≥ 80%`, `O3 ≥ 25%`, `HR-Play`/`HR-1K` clean), run full C#/Python/governance regression suites (`PB-01..PB-52` Release & Debug), and open PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0378-*.md`, `docs/plans/0378-*.md`, `docs/adr/0408-*.md`, `docs/specs/README.md`.
- **Core & Bridge:** `src/csharp/Atlantis.Rules.Core/BehaviorIrEngine.cs`, `src/csharp/Atlantis.PrototypeBridge/Optimization/*.cs`, `src/csharp/Atlantis.Experiment.Cli/Program.cs`.
- **Bench & Tests:** `tools/perf/prototype_bridge/run_opt_bench.py`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [x] Semantic equivalence: 3 games (12/12 policies), `HR-Play` KBM/touch, `HR-1K`, and 32 fixed seeds show `0` divergent ticks (`N0` vs `N1`).
- [x] Pre-registered micro-probes & real showcase: `O1` `6480` `-86.97%` (`1620` `-5.73%`, `11` `-85.45%`, `0 B` steady-state alloc), `O2` `-91.2%/-90.0%` dedup, `O3` `-82.3%` payload reduction, plus separate `HR-Play` (`-47.90%`) & `HR-1K` (`-40.99%`) short bench PASS.
- [x] Cache & rollback: cold/warm identity, same-mtime invalidation, `--disable-all` == `N0`, idempotent re-apply, and bad-candidate rejection/rollback verified.
- [x] Suites & governance: `PB-01..PB-52` (Release & Debug), `Rules` (31/31), `Experiment` (EX-01..07), `Playtest` (76/76), `WebExport` (133/133), `self_test.py --fast-ci`, `ablation_self_test.py`, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet edits; `BeaconRelay`, `PulseCorridor`, `HarborRush` `N0` baselines untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
