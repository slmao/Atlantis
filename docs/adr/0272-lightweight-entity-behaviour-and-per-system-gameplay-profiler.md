# ADR 0272: Lightweight Reflection-Free `EntityBehaviour` and Opt-In Per-System `GameplayProfiler`

- **Status:** Proposed
- **Date:** 2026-12-19
- **Spec / Plan:** [Spec 0231](../specs/0231-m5-entity-behaviour-and-gameplay-profiler.md), [Plan 0231](../plans/0231-m5-entity-behaviour-and-gameplay-profiler.md)
- **Supersedes / Amends:** Extends [ADR 0257](0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md) (per-system gameplay profiling beside `atlantis.game_timing/1`) and [ADR 0270](0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md) (`SystemScheduler` behaviour & profiler integration)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

With M5-2's `ComponentStore.Query`, `SystemScheduler`, and `EventBus` landed, two developer-facing gaps remain before animation state machines and Android host work:
1. Stateful per-entity gameplay scripts lack a familiar, deterministic `EntityBehaviour` lifecycle (`OnEnable`/`OnStart`/`OnFixedUpdate`/`OnUpdate`/`OnDisable`/`OnDestroy`) that stays synchronized with native entity `Active`/`Destroy` state without duplicating entity ownership or using reflection.
2. `FrameTimingSummary` (`atlantis.game_timing/1`) reports aggregate managed tick cost but cannot pinpoint which specific `IGameSystem` caused a slow frame, allocation spike, or GC collection.

## Decision

1. **Layered, Reflection-Free `EntityBehaviour` Over `SystemScheduler` & `GetEntityStates`:** Implement `EntityBehaviour` and `BehaviourHost` strictly inside `Atlantis.Engine` as two standard `IGameSystem` adapters (`BehaviourFixedSystem` in `FixedSimulation`, `BehaviourUpdateSystem` in `RenderUpdate`) registered via `SystemScheduler.AddBehaviours(...)`. Native `Exists|Active` status for all attached entities is queried once per tick via Spec 0227's batched `IWorldView.GetEntityStates` (`0 B/tick` steady state), driving deterministic `(ExecutionOrder, AttachSequence)` transitions and guaranteed `OnDisable`/`OnDestroy` teardown on entity destruction, scene transition, or shutdown. Zero reflection or parallel entity hierarchy is introduced.
2. **Opt-In Zero-Alloc `GameplayProfiler` (`atlantis.gameplay_profile/1`):** Hook an optional `GameplayProfiler` directly onto `SystemScheduler.Profiler` (`null` by default for zero production overhead). When enabled, preallocate one `FrameTimeHistogram` bucket per compiled system and a fixed slow-frame ring buffer (`0 B/tick` steady state) tracking wall time, thread-allocated bytes, GC generation deltas, and exact culprit `TopSystemName` on frames exceeding `SlowFrameThresholdMs`, exported deterministically as `atlantis.gameplay_profile/1`.

## Consequences

- **Positive:** Developers can freely mix bulk ECS `IGameSystem`s and stateful per-entity `EntityBehaviour`s under one deterministic scheduler and profiler, diagnose slow frames to the exact system and allocation byte count, and keep 100% NativeAOT/Trim safety with zero C++/C ABI/NuGet changes.
- **Trade-offs:** `EntityBehaviour` instances are explicitly attached in C# code rather than auto-instantiated from `.components.json` via reflection; scene-authored persistent data continues to use pure-value `[AtlantisComponent]` structs (Spec 0218) read by systems or behaviours.

## Alternatives Considered

- **Reflective scene-bound `MonoBehaviour` scripts:** Rejected — violates NativeAOT/Trim constraints (`csharp: rules`) and reintroduces GC/serialization fragility.
- **Always-on per-system timing inside `GameHost`:** Rejected — `Stopwatch` and `GC.GetAllocatedBytesForCurrentThread()` per system should remain opt-in to keep unprofiled frames minimal.
