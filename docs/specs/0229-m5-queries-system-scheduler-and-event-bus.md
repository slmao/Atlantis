# Spec 0229: Multi-Component Queries, Deterministic System Scheduler & Zero-Alloc EventBus (M5-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0229](../plans/0229-m5-queries-system-scheduler-and-event-bus.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md), [ADR 0266](../adr/0266-reproducible-gameplay-stress-benchmark-harness-and-report-schema.md), [ADR 0270](../adr/0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver the core M5 pure-managed C# gameplay composition layer in `Atlantis.Engine` with **zero C++, C ABI, protocol, shader, or NuGet changes**, preserving 100% backward compatibility with existing `IGameModule` samples (`RuinsAdventure`, `TimedRacing`, `RuinsPrototype`):

1. **Sparse-Set `ComponentStore` & Multi-Component `Query` (`R1`):** Upgrade `ComponentStore` internals to an integer entity-slot sparse-set (`O(1)` array indirection per pool instead of per-entity `Dictionary<EntityGuid, int>` hash lookups), add zero-allocation `ref struct` `Query<T1..T4>()` (with optional `.Without<TExclude>()`) and `ForEach<T1..T4>(...)` driving from the smallest pool, plus `GetRef<T>` mutable access — cutting `headless_multicomp_query_100k` from **`11.8 ms/f`** to **`< 3 ms/f`** at `0 B/frame`.
2. **Deterministic Serial System Scheduler (`R2`):** Add `SystemPhase` (`FixedPrePhysics`, `FixedSimulation`, `FixedPostPhysics`, `RenderUpdate`), reflection-free `IGameSystem`, declarative `SystemAccessBuilder` (component/world/event read-write metadata + `RunBefore`/`RunAfter`), fail-fast topological `SystemScheduler` (cycle/duplicate/unknown-target refusal, deterministic `(Order, Name)` tie-breaking), and composable `SystemGameModule : IGameModule` (`0 B/tick` steady state).
3. **Zero-Allocation Typed `EventBus` (`R3`):** Add `IEventBus` / `EventBus` exposed via additive `IGameContext.Events` (`Publish<T>`, `PublishDeferred<T>`, `Read<T>()` returning FIFO `ReadOnlySpan<T>` for unmanaged `T`), automatically advanced at each `OnFixedTick` boundary and cleared atomically on scene switches/restarts in both `GameHost` and `ReplayRunner` (`0 B/tick` steady state, zero cross-scene leakage).
4. **Benchmark & Replay Verification (`R4`):** Wire `GameplayBenchmarks` (`headless_multicomp_query_*` and `headless_events_10k`) directly to `ComponentStore.Query` and `EventBus` (replacing the raw `BenchEvent[]` placeholder), add dedicated Headless + Live Vulkan deterministic replay parity tests (`query-scheduler-events`), and refresh report-only Release `gameplay_benchmark.json`.

## Problem & Goals

- Today's `ComponentStore` only supports single-pool `ForEach<T>` plus copying `TryGet<T>`; joining 3 components on 100K entities performs 200K `Dictionary<EntityGuid, int>` hash lookups (`11.8 ms/f`), cannot mutate secondary components without extra `Set` calls, and always scans the caller-specified pool even when another pool is smaller.
- Larger gameplay modules (`RuinsAdventure`, `TimedRacing`) currently hand-wire all update phases in a single monolithic `OnFixedTick` method and have no shared zero-allocation typed event queue with guaranteed scene-transition cleanup.
- **Goals:** Provide ergonomic, reflection-free, AOT/Trim-safe, zero-allocation multi-component iteration, explicit serial system ordering, and deterministic FIFO event passing with identical behavior across Headless, Live Vulkan, and standalone published builds.

## Non-Goals

- No multi-threaded C# Jobs or parallel system execution (serial deterministic execution first; `SystemAccessBuilder` records read/write metadata now so future Profiler/Jobs can inspect it).
- No `EntityBehaviour` OOP wrapper or per-system Gameplay Profiler UI (scoped to M5-3).
- No C++, `atlantis_runtime_capi`, `atlantis.remote/1`, Editor, or shader changes.

## Requirements

- **R1 — Sparse-Set `ComponentStore`, Multi-Component `Query` & `ForEach`:**
  - Assign dense integer entity slots inside `ComponentStore` (reclaimed on `RemoveAll`/`Clear`, preserved across O(1) `SwapFrom`) so every `Pool<T>` indexes elements via `int[] _sparse` + dense `int[] _denseSlots` / `EntityGuid[] _denseEntities` / `T[] _values`.
  - Keep all existing `ComponentStore` methods (`Set`, `TryGet`, `Has`, `Remove`, `RemoveAll`, `Count`, `ForEach<T>`, `Clear`, `SwapFrom`) 100% source- and behavior-compatible; add `ref T GetRef<T>(EntityGuid entity)` (throws `KeyNotFoundException` when absent).
  - Add zero-alloc `ComponentStore.Query<T1>()`, `Query<T1, T2>()`, `Query<T1, T2, T3>()`, `Query<T1, T2, T3, T4>()` returning `ref struct` enumerables yielding `ComponentRow<T1..T4>` (`EntityGuid Entity` + C# 11 `ref` component fields), each supporting optional `.Without<TExclude>()`, and add matching `ForEach<T1, T2>`, `ForEach<T1, T2, T3>`, `ForEach<T1, T2, T3, T4>` delegates.
  - All multi-component queries drive from the smallest participating pool (`O(min(|P_i|))`), perform zero hash lookups per entity, allocate `0 B` during iteration, and produce deterministic iteration order identical across runs.
- **R2 — Deterministic Serial `IGameSystem`, `SystemScheduler` & `SystemGameModule`:**
  - Define `SystemPhase { FixedPrePhysics = 0, FixedSimulation = 1, FixedPostPhysics = 2, RenderUpdate = 3 }`, `IGameSystem` (`Name`, `Phase`, default `Order => 0`, `ConfigureAccess`, `OnStart`, `OnSceneLoaded`, `OnTick`, `OnShutdown`), and reflection-free `SystemAccessBuilder` (`Read<T>`, `Write<T>`, `ReadWorld`, `WriteWorld`, `UseCommands`, `PublishEvent<T>`, `ConsumeEvent<T>`, `RunBefore`, `RunAfter`).
  - `SystemScheduler.Build()` validates unique non-empty names, rejects unknown or cross-phase `RunBefore`/`RunAfter` targets and dependency cycles with clear diagnostics, and computes a deterministic topological order per phase using `(Order, Name Ordinal)` priority tie-breaking.
  - Expose read-only `SystemExecutionPlan` (`IReadOnlyList<SystemScheduleEntry>` with declared access sets and resolved phase/index) for inspection, tests, and future M5-3 profiler attribution.
  - Provide `SystemGameModule : IGameModule` executing compiled `FixedPrePhysics -> FixedSimulation -> FixedPostPhysics` in `OnFixedTick`, `RenderUpdate` in `OnUpdate`, and `OnStart` / `OnSceneLoaded` / `OnShutdown` in deterministic system order with `0 B/tick` steady-state allocations.
- **R3 — Zero-Allocation Typed `EventBus` & Deterministic Host Boundaries:**
  - Define `IEventBus` (`Publish<T>(in T)`, `PublishDeferred<T>(in T)`, `Read<T>()` returning `ReadOnlySpan<T>`, `Count<T>()`, `Clear<T>()`, `ClearAll()`) for `where T : unmanaged`, implemented by `EventBus` using contiguous grow-only per-type `T[]` active + deferred buffers (`0 B/tick` once warmed, strict FIFO order).
  - Add `IEventBus Events => EmptyEventBus.Instance;` (default interface member for full backward compatibility with custom mocks) on `IGameContext`, backed by a live `EventBus` instance on both `GameHost` (`LiveGameContext`) and `ReplayRunner` (`HeadlessContext`).
  - Host lifecycle contract: call `events.AdvanceTick()` immediately before each `OnFixedTick` (clearing the previous tick's active events and promoting `PublishDeferred` events into active `Read<T>()` so same-frame `OnUpdate` can observe events published during `OnFixedTick`); call `events.ClearAll()` atomically on every committed scene switch or clean restart (preserving Scene A's events untouched if a scene swap fails/rolls back).
- **R4 — Benchmark Upgrade & Parity Verification:**
  - Update `GameplayBenchmarks.RunHeadlessMultiComponentQuery` to use `ComponentStore.Query<BenchVelocity, BenchHealth, BenchDecision>()` and `RunHeadlessEvents` to use `EventBus` (`Publish` + `Read` + `AdvanceTick`), enforcing `0 B/frame` steady-state allocation and verifying `headless_multicomp_query_100k < 3 ms/f`.
  - Add CTest suite `csharp: engine query-scheduler-events` verifying sparse-set CRUD/churn/swap, `Query`/`Without`/`ForEach` parity, `SystemScheduler` topological/cycle/phase validation, `EventBus` FIFO/deferred/rollback/clear semantics, `0 B/tick` steady-state allocations, and Headless vs Live Vulkan replay parity (`VVL_HITS=0`).

## Design

```mermaid
flowchart LR
    MOD["SystemGameModule / IGameModule"] --> SCHED["SystemScheduler (FixedPrePhysics -> FixedSimulation -> FixedPostPhysics | RenderUpdate)"]
    SCHED -->|"0-alloc ref struct foreach"| CS["ComponentStore (Sparse-Set Pools + Query<T1..T4> / Without<T>)"]
    SCHED -->|"0-alloc FIFO ReadOnlySpan<T>"| BUS["IGameContext.Events (EventBus: Active + Deferred)"]
    SCHED -->|"existing Spec 0219/0227"| CMD["IGameContext.Commands (Batched Flush)"]
    HOST["GameHost & ReplayRunner"] -->|"AdvanceTick() before FixedTick / ClearAll() on Scene Swap"| BUS
```

## Architectural Impact

**Yes** — recorded in [ADR 0270](../adr/0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md) (authorizing the internal integer-slot sparse-set layout on `ComponentStore`, reflection-free serial `SystemScheduler`, and additive `IGameContext.Events` host boundary strictly within `Atlantis.Engine`, with zero native/C ABI/protocol impact).

## Alternatives Considered

- **Archetype / Chunk storage in C# `ComponentStore`:** Rejected for M5-2 — moving components across archetypes on every `Set`/`Remove` adds significant complexity and structural churn overhead for small/medium component sets, whereas an integer-slot sparse-set achieves `O(1)` array-indexed joins, preserves `O(1)` `Set`/`Remove`, and eliminates >80% of multi-component lookup cost with zero API breakage.
- **Reflection attribute discovery (`[RunBefore(typeof(...))]`, `[ReadComponent(...)]`):** Rejected — violates Atlantis's zero-reflection NativeAOT/Trim contract (`csharp: rules`); declarative `SystemAccessBuilder` is statically analyzable, trim-safe, and allocation-free after `Build()`.
- **Managed class / delegate subscriber callbacks (`Action<T>`) for `EventBus`:** Rejected — boxing/closure allocations and re-entrant callback ordering hazards undermine `0 B/tick` steady-state and deterministic replay; pull-based `ReadOnlySpan<T>` queues guarantee explicit system-ordered consumption and `0 B/tick` allocations.

## Verification Plan

1. **C# Unit & Live Suite (`ctest -L csharp`):** All 50+ C# suites pass 100% (`VVL_HITS=0`, `csharp: rules` PASS), including new `csharp: engine query-scheduler-events` covering sparse-set CRUD/slot reuse, `Query<T1..T4>` + `.Without<T>`, `SystemScheduler` topological ordering & cycle diagnostics, `EventBus` FIFO/deferred/scene-rollback semantics, `0 B/tick` steady-state checks, and Headless/Live replay parity.
2. **Release Benchmarks & SDK Staging:** Build Release `atlantis_csharp_engine_tests_native` & `atlantis_windows_sdk_dist` cleanly; run Release `gameplay-bench --mode all` verifying `headless_multicomp_query_100k < 3 ms/f` (`0 B/frame`) and `headless_events_10k` (`0 B/frame` via `EventBus`), refreshing report-only `tests/csharp/baselines/<machine>/gameplay_benchmark.json`.
3. **Performance Gate Applicability:** Confirm `atlantis_runtime --gate --applies` returns `applies: false` (zero C++/shader/renderer changes).
