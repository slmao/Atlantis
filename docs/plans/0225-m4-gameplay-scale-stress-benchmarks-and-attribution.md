# Plan 0225: Gameplay Scale Stress Benchmarks, GC & Native-Boundary Attribution (M4-6)

- **Spec:** [Spec 0225](../specs/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0225 R1–R4 (M4-6) strictly inside `src/csharp/Atlantis.Engine/` and `tests/csharp/`: additive GC Gen0/1/2 attribution in `atlantis.game_timing/1`, a zero-NuGet reproducible gameplay stress benchmark suite (`1K`/`10K`/`100K` entities, `10K` projectiles, `1K`/`10K` triggers, `1K` spawn+destroy/frame, `10K` events/frame, `1K`/`10K` scene-component parse/bind/swap, and memory soak), fast CTest smoke coverage, and a report-only Release baseline.

## Milestones

1. **M1 — Additive GC Attribution in `atlantis.game_timing/1` (`R1`):**
   - Extend `src/csharp/Atlantis.Engine/FrameTiming.cs` with `GcGen0`, `GcGen1`, `GcGen2` (`gcGen0Collections`, `gcGen1Collections`, `gcGen2Collections`) and sample deltas in `src/csharp/Atlantis.Engine/GameHost.cs` and `src/csharp/Atlantis.Engine/InputReplay.cs` (zero per-frame allocations; existing JSON fields unchanged).
2. **M2 — Deterministic Gameplay Stress Harness & `atlantis.gameplay_benchmark/1` (`R2`, `R3`):**
   - Add `tests/csharp/Atlantis.Engine.Tests/GameplayBenchmarks.cs` and wire `gameplay-bench` in `tests/csharp/Atlantis.Engine.Tests/Program.cs`, implementing headless (`1K`/`10K`/`100K`), live C ABI + Vulkan (`1K`/`10K`), scene-component load/swap (`1K`/`10K`), and memory-soak workloads plus `atlantis.gameplay_benchmark/1` JSON and Markdown summary writers.
   - Ensure strict zero-NuGet, LF line endings, and full environment/hardware/seed/warmup metadata recording.
3. **M3 — CTest Smoke Integration, Release Baseline Run & Doc Sync (`R4`):**
   - Register `csharp: engine gameplay-bench-smoke` in `tests/csharp/CMakeLists.txt`.
   - Build Debug & Release, pass `ctest -L csharp` (`csharp: rules` + all engine/SDK/smoke suites, `VVL_HITS=0`), execute Release `full` + `live` + `soak` benchmarks, commit report-only baseline under `tests/csharp/baselines/<machine>/gameplay_benchmark.json`, confirm `atlantis_runtime --gate --applies` is `applies:false`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/FrameTiming.cs` (modified)
- `src/csharp/Atlantis.Engine/GameHost.cs` (modified)
- `src/csharp/Atlantis.Engine/InputReplay.cs` (modified)
- `tests/csharp/Atlantis.Engine.Tests/GameplayBenchmarks.cs` (new)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified)
- `tests/csharp/CMakeLists.txt` (modified)
- `tests/csharp/baselines/<machine>/gameplay_benchmark.json` (new, report-only baseline)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to C++ engine/runtime/rendering/tools/editor source (`src/core/`..`src/tools/`, `src/editor_app/`), `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or any NuGet/lock file. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100% (including `csharp: rules`, `FrameTimingSummary` GC fields, `csharp: engine gameplay-bench-smoke`, and all live GPU C# suites with `VVL_HITS=0`).
- [ ] Release `gameplay-bench --mode full` (1K/10K/100K headless + 1K/10K scene components + soak) and `--mode live` (1K/10K live C ABI + Vulkan, `VVL_HITS=0`) complete cleanly and produce a committed report-only baseline under `tests/csharp/baselines/<machine>/gameplay_benchmark.json` with full hardware/bottleneck summary in the PR.
- [ ] `atlantis_runtime --gate --applies` confirms `applies:false` (zero C++ engine/rendering files touched) and `tests/performance/baselines/` is untouched.

## Rollback & Definition of Done

Revert the implementation PR commit; all changes are additive GC counters in `atlantis.game_timing/1` plus benchmark test harness and report-only JSON baseline. See [definition-of-done.md](../process/definition-of-done.md).
