# ADR 0266: Reproducible Gameplay Stress Benchmark Harness and Report Schema

- **Status:** Proposed
- **Date:** 2026-12-19
- **Spec / Plan:** [Spec 0225](../specs/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md), [Plan 0225](../plans/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md)
- **Supersedes / Amends:** Amends [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md) (additive GC fields in `atlantis.game_timing/1`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

`RuinsAdventure` (Spec 0216 / ADR 0257) established `atlantis.game_timing/1` for a ~22-entity vertical slice, leaving high-scale gameplay behavior (1K–100K entities, 10K projectiles/triggers/events, 1K spawn/destroy churn, 1K–10K scene-component parse/bind/swap, and multi-minute memory soak) unmeasured. Choosing M5 optimization investments (query indexing, physics broadphase, batched C ABI fast paths, or Jobs) without reproducible attribution risks optimizing non-bottlenecks.

## Decision

1. **Additive GC attribution in `atlantis.game_timing/1`:** Extend `FrameTimingSummary` with optional `init` properties `GcGen0`, `GcGen1`, and `GcGen2` (`gcGen0Collections`, `gcGen1Collections`, `gcGen2Collections`) sampled via `GC.CollectionCount(0/1/2)` deltas outside the frame loop in `GameHost.Run` and `ReplayRunner.Run` (zero hot-path allocations, zero C ABI changes).
2. **Zero-NuGet benchmark harness inside `Atlantis.Engine.Tests`:** Implement deterministic, seeded workloads (`gameplay-bench` mode) using pure-BCL `Stopwatch`, `GC.GetAllocatedBytesForCurrentThread`, `GC.CollectionCount`, and existing `FrameTimeHistogram`, preserving `check_csharp_rules.cmake`'s zero-NuGet invariant and exercising the exact public `Atlantis.Engine` / `atlantis_runtime_capi` surfaces.
3. **Versioned `atlantis.gameplay_benchmark/1` report with separated attribution:** Emit compact JSON recording full hardware/OS/GPU/driver/refresh/sync-mode/`.NET`/config/seed/warmup/frame provenance and separating `headless_logic`, `live_boundary`, `scene_load`, and `soak` categories so VSync/`Present` waits are never attributed to managed CPU cost.
4. **Report-only baselines separated from rendering gates:** Guard harness integrity with a fast `< 3 s` headless CTest (`csharp: engine gameplay-bench-smoke`) and store report-only Release baselines under `tests/csharp/baselines/<machine>/gameplay_benchmark.json`, keeping `tests/performance/baselines/` and `atlantis_runtime --gate` strictly untouched.

## Consequences

- **Positive:** Exposes exact measured bottlenecks across C# logic, `ComponentStore`, `PhysicsWorld`, `IEntityCommands`, `SceneComponents`, GC, and `atlantis_runtime_capi` P/Invoke before designing M5 optimizations; zero engine runtime overhead or new dependencies.
- **Trade-offs:** Hardware-specific baselines are report-only rather than cross-machine pass/fail thresholds until target-device budgets are defined; full 100K / 30-minute soak runs execute on demand rather than on every CTest invocation.

## Alternatives Considered

- **Third-party BenchmarkDotNet package:** Rejected — violates zero-NuGet C# SDK rules and complicates live Vulkan `GameHost` ownership.
- **Preemptive M5 optimizations bundled with M4-6:** Rejected — mixes measurement with speculative architecture changes; measurements must land cleanly first.
- **Writing gameplay baselines into `tests/performance/baselines/`:** Rejected — conflates GPU/C++ rendering regression gates with report-only gameplay scale profiles.
