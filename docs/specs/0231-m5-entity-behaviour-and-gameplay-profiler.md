# Spec 0231: Lightweight `EntityBehaviour` & Per-System `GameplayProfiler` (M5-3)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0231](../plans/0231-m5-entity-behaviour-and-gameplay-profiler.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md), [ADR 0270](../adr/0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md), [ADR 0272](../adr/0272-lightweight-entity-behaviour-and-per-system-gameplay-profiler.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver two pure-managed `Atlantis.Engine` developer-productivity and diagnostics layers on top of M5-2's `SystemScheduler`, with **zero C++, C ABI, protocol, shader, or NuGet changes**:

1. **Lightweight Reflection-Free `EntityBehaviour` (`R1`):** Add an optional object-oriented behaviour layer (`EntityBehaviour`, `BehaviourHost`, and `SystemScheduler.AddBehaviours`) sharing the same native `EntityGuid` / `EntityRef` identity, `ComponentStore`, `EventBus`, and batched `IWorldView.GetEntityStates` sync (1 crossing/tick, `0 B/tick` steady state), with deterministic `OnEnable` → `OnStart` → `OnFixedUpdate` → `OnUpdate` → `OnDisable` → `OnDestroy` lifecycle and automatic cleanup on entity destruction, scene switch, or shutdown.
2. **Zero-Alloc Per-System `GameplayProfiler` (`R2`):** Add opt-in per-system profiling hooked directly into `SystemScheduler` (zero overhead when disabled; `0 B/tick` steady state when enabled), recording per-system invocation counts, `P50/P95/P99/Max ms` (reusing `FrameTimeHistogram`), thread-allocated bytes, in-system GC triggers, and a fixed ring buffer of slow-frame hotspot records (`TopSystemName`, `TopSystemMs`, `TopSystemAllocatedBytes`), serialized as `atlantis.gameplay_profile/1` JSON and readable summaries.
3. **Headless & Live Vulkan Verification (`R3`):** Add `behaviour-profiler` and `live-behaviour-profiler` CTests proving deterministic lifecycle/active-state transitions, batched `GetEntityStates` efficiency, slow-frame culprit attribution, `0 B/tick` steady-state allocations, and Headless vs Live Vulkan replay parity (`VVL_HITS=0`).

## Problem & Goals

- Pure data-oriented `IGameSystem` + `Query<T1..T4>` excels for bulk simulation, while entity-specific stateful controllers (doors, bosses, puzzle scripts, camera rigs) benefit from an ergonomic per-entity behaviour lifecycle without duplicating entity ownership or introducing reflection/GC overhead.
- `FrameTimingSummary` (`atlantis.game_timing/1`) attributes total `managedTickMs`, `boundaryMs`, and `nativeFrameMs`, but cannot pinpoint *which* `IGameSystem` caused a slow frame, GC spike, or per-tick managed allocation.
- **Goals:** Provide opt-in `EntityBehaviour` and per-system `GameplayProfiler` strictly inside `Atlantis.Engine`, 100% NativeAOT/Trim-safe, reflection-free, deterministic across replays, and allocation-free in steady state.

## Non-Goals

- No reflection-based script discovery, Editor Inspector serializing arbitrary C# behaviour classes, or dynamic hot-reload (persisted scene data remains `[AtlantisComponent]` structs per Spec 0218).
- No native Tracy/RenderDoc integration or Editor GUI profiler window in M5-3 (`atlantis.gameplay_profile/1` JSON serves CLI/CI/tests and future Editor tooling).
- No C++, `atlantis_runtime_capi`, `atlantis.remote/1`, or shader changes.

## Requirements

- **R1 — Reflection-Free `EntityBehaviour` & Batched `BehaviourHost`:**
  - Define abstract `EntityBehaviour` with `EntityGuid Entity`, `EntityRef EntityRef`, `bool Enabled` (default `true`), `bool IsDestroyed`, `int ExecutionOrder => 0`, virtual no-op lifecycle hooks (`OnEnable`, `OnStart`, `OnFixedUpdate`, `OnUpdate`, `OnDisable`, `OnDestroy`), and convenience component/transform accessors (`GetTransform`, `SetTransform`, `TryGetComponent<T>`, `GetComponentRef<T>`, `SetComponent<T>`).
  - Define `BehaviourHost` managing explicit `Attach(EntityGuid, EntityBehaviour)`, `Detach(EntityBehaviour)`, `DetachAll(EntityGuid)`, `GetBehaviours(EntityGuid, List<EntityBehaviour>)`, `Count`, `StepFixed(IGameContext, float)`, `StepUpdate(IGameContext, float)`, `ResetForSceneTransition(IGameContext)`, and `Shutdown(IGameContext)`.
  - Ordering & safety: behaviours execute in deterministic `(ExecutionOrder, AttachSequence)` order; mid-iteration `Attach`/`Detach` operations are queued and applied safely without invalidating iteration; multiple behaviours may attach to one entity.
  - Native sync: `StepFixed` queries all attached entities' `Exists|Active` flags via **at most 1 batched `IWorldView.GetEntityStates` call** per tick using reusable scratch buffers (`0 B/tick` steady state). Destroyed native entities automatically trigger `OnDisable` (if active) → `OnDestroy` and detach; inactive native entities or `Enabled == false` trigger `OnDisable` and skip `OnFixedUpdate`/`OnUpdate` until re-enabled.
  - Provide `SystemScheduler.AddBehaviours(BehaviourHost host, int fixedOrder = 0, int updateOrder = 0)` registering `BehaviourFixedSystem` (`SystemPhase.FixedSimulation`) and `BehaviourUpdateSystem` (`SystemPhase.RenderUpdate`) so behaviours automatically participate in `SystemScheduler`, `OnSceneLoaded` reset, `OnShutdown` teardown, and `GameplayProfiler`.
- **R2 — Per-System `GameplayProfiler` & `atlantis.gameplay_profile/1`:**
  - Define `GameplayProfiler` (constructor taking `double slowFrameThresholdMs = 16.67`, `int maxSlowFrames = 16`) with `Reset()`, `BuildReport()`, and optional `SystemScheduler.Profiler` property (`null` by default for zero overhead when disabled).
  - When attached to `SystemScheduler`, `RunFixedTick` and `RunUpdate` measure each system's wall time (`Stopwatch`), thread-allocated bytes (`GC.GetAllocatedBytesForCurrentThread()`), and GC generation deltas (`GC.CollectionCount(0/1/2)`), recording timings into per-system preallocated `FrameTimeHistogram` buckets (`0 B/tick` steady state).
  - Whenever a fixed tick or update pass exceeds `SlowFrameThresholdMs`, record a `GameplaySlowFrame` (`Tick`, `PhaseGroup`, `TotalMs`, `TopSystemName`, `TopSystemMs`, `TopSystemAllocatedBytes`) into a preallocated ring buffer (`0 B/tick` steady state).
  - Define `GameplaySystemProfile` and `GameplayProfileReport` (`SchemaId = "atlantis.gameplay_profile/1"`) with deterministic `ToJson()`, atomic `Save(string path)`, and `FormatSummary()` Markdown table.
- **R3 — Verification & Replay Parity:**
  - Add CTests `csharp: engine behaviour-profiler` (headless) and `csharp: engine live-behaviour-profiler` (Headless vs Live Vulkan replay parity, `VVL_HITS=0`) verifying full `EntityBehaviour` lifecycle & active/destroy transitions, single-call `GetEntityStates` batching, mid-tick attach/detach, scene-transition cleanup, `GameplayProfiler` accuracy & slow-frame culprit attribution, `atlantis.gameplay_profile/1` JSON output, and `0 B/tick` steady-state allocations.

## Design

```mermaid
flowchart LR
    SCHED["SystemScheduler (FixedPrePhysics | FixedSimulation | FixedPostPhysics | RenderUpdate)"]
    SCHED -->|"0-alloc per-system hooks (when enabled)"| PROF["GameplayProfiler -> atlantis.gameplay_profile/1"]
    SCHED -->|"BehaviourFixedSystem / BehaviourUpdateSystem"| BHOST["BehaviourHost"]
    BHOST -->|"1 batched GetEntityStates() / tick"| WV["IWorldView"]
    BHOST -->|"Deterministic (Order, AttachSeq)"| BEH["EntityBehaviour (OnEnable/Start/FixedUpdate/Update/Disable/Destroy)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0272](../adr/0272-lightweight-entity-behaviour-and-per-system-gameplay-profiler.md) (authorizing the reflection-free `EntityBehaviour` lifecycle contract layered strictly on top of `SystemScheduler` + `IWorldView.GetEntityStates`, and the opt-in `GameplayProfiler` / `atlantis.gameplay_profile/1` reporting surface inside `Atlantis.Engine` with zero native/C ABI/protocol impact).

## Alternatives Considered

- **Reflective `MonoBehaviour`-style method lookup (`GetMethod("Update")`) and duplicate `GameObject` tree:** Rejected — breaks NativeAOT/Trim rules (`csharp: rules`), adds GC/reflection overhead, and violates ADR-0103's single native entity authority.
- **Always-on per-system profiling inside `GameHost`:** Rejected — `Stopwatch` + `GC.GetAllocatedBytesForCurrentThread()` per system should remain opt-in (`scheduler.Profiler = ...`) so unprofiled production builds pay zero measurement cost.

## Verification Plan

1. **C# Full Suite (`ctest -L csharp`):** All 54 C# suites pass 100% (`VVL_HITS=0`, `csharp: rules` PASS), including `behaviour-profiler` and `live-behaviour-profiler`.
2. **Release SDK & Smoke Check:** Build Release `atlantis_csharp_engine_tests_native` & `atlantis_windows_sdk_dist` cleanly; run `gameplay-bench --mode smoke` cleanly.
3. **Performance Gate Applicability:** Confirm `atlantis_runtime --gate --applies` returns `applies: false` (zero C++/shader/renderer changes).
