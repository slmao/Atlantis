# Plan 0229: Multi-Component Queries, Deterministic System Scheduler & Zero-Alloc EventBus (M5-2)

- **Spec:** [Spec 0229](../specs/0229-m5-queries-system-scheduler-and-event-bus.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0229 (M5-2)** purely inside `Atlantis.Engine` (zero C++, C ABI, protocol, shader, or NuGet changes): upgrade `ComponentStore` to an O(1) sparse-set with multi-component `Query<T1..T4>` / `Without<T>`, add deterministic serial `IGameSystem` / `SystemScheduler` / `SystemGameModule`, and wire a zero-allocation typed `EventBus` into `IGameContext.Events` across `GameHost` and `ReplayRunner`.

## Milestones

1. **M1 — Sparse-Set `ComponentStore` & Multi-Component `Query` (`R1`):**
   - Refactor `ComponentStore` internals in `src/csharp/Atlantis.Engine/Components.cs` to dense integer entity slots + per-pool `_sparse`/`_denseSlots`/`_denseEntities`/`_values` (slot recycling on `RemoveAll`/`Clear`, O(1) `SwapFrom`).
   - Add `GetRef<T>`, `ForEach<T1..T4>`, and `ref struct` `Query<T1..T4>()` + `.Without<TExclude>()` driving from the smallest pool (`src/csharp/Atlantis.Engine/ComponentQueries.cs`).
2. **M2 — Zero-Allocation `EventBus` & Host Lifecycle Integration (`R3`):**
   - Implement `IEventBus` and `EventBus` (`Publish<T>`, `PublishDeferred<T>`, `Read<T>()`, `AdvanceTick()`, `ClearAll()`) in `src/csharp/Atlantis.Engine/EventBus.cs`.
   - Add backward-compatible default `IEventBus Events => EmptyEventBus.Instance;` on `IGameContext` (`Interfaces.cs`), and wire `AdvanceTick()` before `OnFixedTick` + atomic `ClearAll()` on committed scene swap/restart in `GameHost.cs` and `InputReplay.cs`.
3. **M3 — Deterministic Serial `IGameSystem`, `SystemScheduler` & `SystemGameModule` (`R2`):**
   - Implement `SystemPhase`, `IGameSystem`, `SystemAccessBuilder`, `SystemExecutionPlan`, `SystemScheduler` (fail-fast cycle/duplicate/cross-phase/unknown validation + deterministic `(Order, Name)` Kahn sort), and `SystemGameModule` in `src/csharp/Atlantis.Engine/SystemScheduler.cs`.
4. **M4 — Tests, Benchmarks, SDK Verification & Doc Sync (`R4`):**
   - Add `query-scheduler-events` tests in `tests/csharp/Atlantis.Engine.Tests/Program.cs` and register CTest entry in `tests/csharp/CMakeLists.txt`.
   - Update `GameplayBenchmarks.cs` (`RunHeadlessMultiComponentQuery` -> `ComponentStore.Query<T1, T2, T3>`, `RunHeadlessEvents` -> `EventBus`) and run Release `gameplay-bench --mode all`, refreshing report-only `tests/csharp/baselines/<machine>/gameplay_benchmark.json`.
   - Verify Debug `ctest -L csharp` 100% pass (`VVL_HITS=0`, `csharp: rules`), Release `atlantis_windows_sdk_dist` staging, `--gate --applies` == `false`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/Components.cs`
- `src/csharp/Atlantis.Engine/ComponentQueries.cs` (new)
- `src/csharp/Atlantis.Engine/EventBus.cs` (new)
- `src/csharp/Atlantis.Engine/SystemScheduler.cs` (new)
- `src/csharp/Atlantis.Engine/Interfaces.cs`
- `src/csharp/Atlantis.Engine/GameHost.cs`
- `src/csharp/Atlantis.Engine/InputReplay.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `tests/csharp/Atlantis.Engine.Tests/GameplayBenchmarks.cs`
- `tests/csharp/CMakeLists.txt`
- `tests/csharp/baselines/amd-radeon-rx-7900-xt-windows-60hz/gameplay_benchmark.json` (report-only refresh)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/world/`, `src/runtime/`, `src/rhi/`, `src/renderer/`, `src/remote/`, `src/editor_app/`, `shaders/`, `tests/performance/baselines/`, or NuGet/lock files. Zero new dependencies.

## Verification Checklist

- [ ] Debug `ctest -L csharp` passes 100% (`csharp: rules`, `query-scheduler-events`, `scene-physics-headless`, `ruins-adventure-live`, `timed-racing-live`, `VVL_HITS=0`).
- [ ] Release `gameplay-bench --mode all` meets Spec 0229 targets (`headless_multicomp_query_100k < 3 ms/f` at `0 B/frame`, `headless_events_10k` at `0 B/frame` via `EventBus`) and `atlantis_windows_sdk_dist` stages cleanly.
- [ ] `atlantis_runtime --gate --applies` confirms `applies: false`; zero forbidden files modified; `BROKEN_LINKS=0`.

## Rollback & Definition of Done

Revert the implementation PR commit; all additions to `ComponentStore`, `IGameContext`, `SystemScheduler`, and `EventBus` are strictly additive and pure-managed. See [definition-of-done.md](../process/definition-of-done.md).
