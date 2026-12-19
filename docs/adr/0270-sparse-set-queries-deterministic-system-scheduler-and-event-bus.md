# ADR 0270: Sparse-Set Multi-Component Queries, Serial System Scheduler, and Zero-Alloc EventBus

- **Status:** Proposed
- **Date:** 2026-12-19
- **Spec / Plan:** [Spec 0229](../specs/0229-m5-queries-system-scheduler-and-event-bus.md), [Plan 0229](../plans/0229-m5-queries-system-scheduler-and-event-bus.md)
- **Supersedes / Amends:** Extends [ADR 0249](0249-component-source-generator-and-deterministic-physics-boundary.md) (`ComponentStore` internal storage and queries) and [ADR 0260](0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md) (host tick/scene-swap event lifecycle)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Following M5-1's native-boundary optimizations (Spec 0227), pure-managed gameplay scaling and composition have three remaining structural gaps in `Atlantis.Engine`:
1. `ComponentStore` only offers single-pool `ForEach<T>` plus copying `TryGet<T>`, causing `headless_multicomp_query_100k` to perform 200K `Dictionary<EntityGuid, int>` hash lookups per tick (`11.8 ms/f`) and forcing extra `Set` calls to mutate joined components.
2. Games have no built-in deterministic system scheduler (`IGameSystem` / phases / explicit ordering), encouraging monolithic `OnFixedTick` methods without declared data dependencies.
3. Games have no shared zero-allocation typed event queue whose lifecycle is synchronized with `GameHost` and `ReplayRunner` fixed-tick and scene-swap boundaries.

## Decision

1. **Integer-Slot Sparse-Set Inside `ComponentStore`:** Map each active `EntityGuid` in `ComponentStore` to a dense integer slot (`_entitySlots` + recycled free-list) so every `Pool<T>` uses an O(1) `_sparse[slot]` array alongside dense `_denseSlots`/`_denseEntities`/`_values` arrays. Expose zero-allocation C# 11 `ref struct` `Query<T1..T4>()` (with `.Without<TExclude>()`) and `ForEach<T1..T4>(...)` driving from the smallest pool, plus `GetRef<T>`. All existing `ComponentStore` APIs and O(1) `SwapFrom` scene commits remain intact.
2. **Reflection-Free Deterministic Serial `SystemScheduler`:** Introduce `SystemPhase` (`FixedPrePhysics`, `FixedSimulation`, `FixedPostPhysics`, `RenderUpdate`), `IGameSystem`, declarative `SystemAccessBuilder` (compile-time generic component/world/event read-write tokens + `RunBefore`/`RunAfter`), fail-fast topological `SystemScheduler` (deterministic `(Order, Name Ordinal)` Kahn sort), and `SystemGameModule : IGameModule`. Execution remains strictly serial for deterministic replay; declared access sets prepare for M5-3 profiling and future opt-in Jobs without premature threading complexity.
3. **Pull-Based Unmanaged `EventBus` Owned by Host (`IGameContext.Events`):** Add `IEventBus` / `EventBus` (`where T : unmanaged`, FIFO contiguous active + deferred buffers returning `ReadOnlySpan<T>`) exposed via backward-compatible default interface property `IGameContext.Events`. Both `GameHost` and `ReplayRunner` advance the bus (`AdvanceTick()`) immediately before each `OnFixedTick` (keeping current-tick events readable in same-frame `OnUpdate`) and clear it atomically (`ClearAll()`) on every committed scene switch or restart.

## Consequences

- **Positive:** Projected 4×–10× speedup on 100K multi-component joins (`< 3 ms/f`), `0 B/tick` steady-state across queries, scheduler, and events, 100% NativeAOT/Trim-safe with zero reflection/unsafe/NuGet, and zero native C++/C ABI changes (`--gate --applies` is `false`).
- **Trade-offs:** Each `Pool<T>` allocates an `int[] _sparse` proportional to the highest active entity slot in `ComponentStore` (4 B/slot, reclaimed on scene swap via `SwapFrom` and reused via free-list on `RemoveAll`). Multi-component queries disallow structural mutation of participating pools during active iteration (deferred structural changes route through `IGameContext.Commands`).

## Alternatives Considered

- **Managed Archetype/Chunk ECS in C#:** Rejected — higher implementation complexity and archetype-migration cost on frequent tag/component toggles; sparse-set delivers near-ideal cache density for `T1..T4` joins with minimal footprint.
- **Attribute/Reflection System Discovery & Callback `EventBus`:** Rejected — violates Atlantis's zero-reflection AOT rules (`csharp: rules`), risks closure allocations, and introduces re-entrant callback ordering ambiguity during deterministic replays.
