# ADR 0260: Runtime-Owned Entity Active State, Monotonic Incarnation Generations, and Deferred Structural Commands

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0219](../specs/0219-m4-entity-lifecycle-and-deferred-commands.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

After M4-1 (Spec 0218), gameplay components persist cleanly per scene, but runtime gameplay still lacks entity activation, dynamic spawning, and destruction — forcing `RuinsAdventure` to hide collected crystals by moving them to `Y = -1000`. Adding a new component to `worldSchema()` would churn remote SDK codegen and conformance vectors, while immediate structural mutations during gameplay iteration risk stale-handle corruption and non-deterministic ordering.

## Decision

1. **Runtime-Owned Active State Outside `worldSchema()`:** Store inactive entities in `RuntimeApplication` (reset on `performSceneSwap()` and cleaned on `destroyEntity`) and filter them out of renderable, light, and picking extraction alongside existing viewport visibility filtering, leaving `worldSchema()`, `Atlantis.Gameplay`, and the rendering pipeline untouched.
2. **Monotonic Incarnation Generations & Stale-Handle Immunity:** Assign every live entity a strictly monotonic `uint64_t` incarnation generation (seeded deterministically on scene load/swap, incremented on every `spawnEntity`, retired permanently on `destroyEntity`). Expose `EntityRef(EntityGuid, ulong Generation)` in `Atlantis.Engine` and optional `expected_generation` validation across additive `atlantis_runtime_capi` v1.5 exports so stale handles can never mutate or destroy a newly spawned entity even if an ECS slot or `EntityGuid` is reused.
3. **Deterministic FIFO Deferred `IEntityCommands` Buffer:** Expose `IGameContext.Commands` queueing `Spawn` (explicit or deterministic per-scene sequential GUID), `Destroy`, `SetActive`, and deferred component updates. Both `GameHost` and `ReplayRunner` flush queued commands in strict FIFO order at safe phase boundaries, automatically calling `ComponentStore.RemoveAll(entity)` on `Destroy`, discarding unflushed commands on scene switch/reload, and allocating zero bytes on steady ticks with an empty queue.

## Consequences

- **Positive:** Eliminates `Y = -1000` hiding workarounds; prevents mid-iteration structural mutation hazards and stale-reference bugs; preserves `worldSchema()` stability, `Atlantis.Gameplay` wire compatibility, AOT/trim safety, and zero steady-state loop allocations; keeps Headless and Live Vulkan replay semantics identical.
- **Trade-offs:** Dynamic runtime spawning operates on flat baked-world entities without parent/child hierarchy or Prefab instantiation (deferred to later specs); `atlantis_runtime_capi` bumps additively to `1.5.0`; lazy catalog mesh loading on first dynamic spawn of an unreferenced mesh pays a one-time CPU/GPU upload cost on that frame.

## Alternatives Considered

- **Add `world::Active` to `worldSchema()`:** Rejected — forces `worldSchema` bump, remote wire changes, and C# `Atlantis.Gameplay` codegen churn without adding remote-protocol value.
- **Immediate `IWorldView.Spawn`/`Destroy` mutations:** Rejected — risks invalidating active component/trigger iteration and diverges from future CommandBuffer architecture.
- **Random `Guid.NewGuid()` for auto-spawned entities:** Rejected — breaks bit-identical Headless/Live replay determinism.
