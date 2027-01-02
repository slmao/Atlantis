# Spec 0384: Prototype Bridge P0–P3 Audit Hardening (Gate Soundness, In-Process Soak, Touch & Cross-Runtime Parity)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0384](../plans/0384-prototype-bridge-p0-p3-audit-hardening.md)
- **Related ADR(s):** [ADR 0411](../adr/0411-prototype-bridge-gate-soundness-cache-isolation-and-resident-soak.md) (Accepted; amends [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0406](../adr/0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md), [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md) & [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md))

## Summary

Remediate all 15 findings (`B1–B5`, `M1–M8`, `m1–m2`) from the `572527c8` independent P0–P3 audit across three ordered stages (`R1 → R2 → R3`): eliminate false-positive promotion in P2/P3 gates, bind `O1` toggles to actual package execution, prevent warm caches from reverting edited C# source, replace restart-only soak with single-process resident cycling, wire screen-space touch actions, and close cross-runtime clock, `Int32` overflow, and `HR-1K` telemetry/spacing gaps.

## Non-Goals

- Modifying C++ `src/`, `shaders/`, C ABI, `src/editor_app/`, `NuGet.config`, or `official_30_rounds.json`.
- Claiming live Android `A1` verification without an attached `adb` device (`A1` remains honestly `BLOCKED` alongside `Build PASS`).

## Requirements

- **R1 — P0/P2 Gate Soundness & Cache Integrity (`B1, B2, B3, M1, M5, M6, m1`; `ADR 0411 D1`):**
  - `OptimizationPipeline.Verify` derives the mandatory matrix strictly from immutable `N0` + prototype manifest (IR, all schedules/workloads, inputStreams, all policies, `N0.RuntimeData`), failing closed on missing IR, `verifiedPolicies == 0`, swapped workloads, or Path A without an executor.
  - Generated v2 `CreateEngine` reads `gameplay/optimization/optimization_state.json` (`o1OptimizedKernel`, default `false` on unmodified `N0`); `Verify` & `optimize-bench-o1` execute each project's actual kernel state (keeping pure kernel micro-ablation separate); `Select` rejects `> 5%` regression on any primary or secondary metric.
  - Content-addressed cache stores only transformed `assets/` + `gameplay/optimization/` + `atlantis.project.json`, always copying fresh `src/` from input (never reverting edited `GameLogic` C#); `O3` reachability unions `scene ∪ behavior_ir ∪ runtimeData ∪ protected`.
  - Remove `--execution-source` spoofing from production Launchers; hash the actual executed schedule into `scheduleSha256`; wire all flags through `--policy all` or return exit `2`; forward `projectRoot`/`policy` to `BeaconRelayModule` (fail loudly if missing) and label `PB-39` honestly (`8 strict v2 + 4 compat v1`).
  - Add explicit `digestRecorded` (`FinalDigest = null` when untrace-recorded) in `BehaviorIrRunSummary` and optional `recordTickDigests: false` in TS `BehaviorIrRuntime`.
- **R2 — P3 Strict Verdicts, Raw-Artifact Recompute, Resident Soak & Touch (`B4, B5, M3, M4, m2`; `ADR 0411 D2`):**
  - `run_p3_campaign.py` separates infra/subprocess errors (campaign invalid/FAIL) from genuine metric rejections (rendered PNG SSIM breach + real slow candidate through the same selector), gates both `hr_play` and `hr_1k` visuals, verifies recovered `N0` via actual launch, and uses a dedicated unseen holdout schedule.
  - `evaluate_device_verdicts` requires `vvlLoadedConfirmed`, non-null secondary metrics (`packageSize`, `peakRss`, `liveFrameP95`, `launch`, `hr_1k` workload telemetry), `>= 4/5` groups meeting `>= 15%/20%` threshold, per-group joint `(P95 && P99)` budget compliance `>= 4/5`, `semantic && visual` + raw `T`/`N1` + explicit `hrPlayRegressionPct` for migration, and fails on zero/missing soak samples; `--recompute-dir` rebuilds all evidence strictly from raw disk files.
  - Add single-process `--soak-cycles <N>` / `--soak-seconds <S>` in-process reset cycling in v2 `Module`/`Launcher` for true resident soak (separate from restart stress); bind `TouchZone` via `BindTouchAction(...)` in v2 `CreateDefaultInputActions()` with headless coordinate→action tests; keep A1 explicitly `BLOCKED` without an executed `adb` runner; enforce unique ticks, expected set, and distinct source paths in `compare_frames.py`.
- **R3 — Cross-Runtime Clock, Safe-Int Bounds & `HR-1K` Non-Overlap (`M2, M7, M8`; `ADR 0411 D3`):**
  - Offline `HarborRushModule` emits `null` for `sceneBound` and `submittedInstances` (no GPU fabrication); track per-tick `301..900` logical/bound minimums and separate `submittedActorInstances` from whole-scene draws; adjust `HarborRush` `HR-1K` ship length/spacing to eliminate all 976 same-lane overlaps.
  - Fix browser `main.ts` (both `templates/threejs_prototype` and `HarborRush`) to freeze accumulation during pause and preserve sub-tick remainders on slow frames; enforce shared `Int32` bounds on scaled HP/reward in both TS and C# (`[BIR_OVERFLOW]`); add `PB-57`–`PB-65`, expanded `test_p3_harness.py`, and cross-runtime Node+C# regression checks.

## Architectural Impact

**Yes** — see [ADR 0411](../adr/0411-prototype-bridge-gate-soundness-cache-isolation-and-resident-soak.md) (Accepted).
