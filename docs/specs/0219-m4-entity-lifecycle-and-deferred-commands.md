# Spec 0219: Entity Lifecycle (`Spawn`, `Destroy`, `Active`), Generation Validation & Deferred Structural Commands (M4-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0219](../plans/0219-m4-entity-lifecycle-and-deferred-commands.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md), [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-2** (dynamic entity lifecycle, active/inactive visibility semantics, generation-checked references, and deterministic deferred structural commands) across `RuntimeHost`, `atlantis_runtime_capi` v1.5, and `Atlantis.Engine`, and eliminate the `Y = -1000` hiding hack in `RuinsAdventure` — with **zero changes to `worldSchema()`, `Atlantis.Gameplay`, RHI, Vulkan Backend, RenderGraph, Renderer, Shaders, or Editor**:
1. **Runtime Active State & Dynamic Spawn/Destroy with Monotonic Generations (`R1`):** Add runtime-owned inactive entity tracking, monotonic per-entity `uint64_t` incarnation generations, and validated `spawnEntity` / `destroyEntity` / `setEntityActive` operations in `RuntimeApplication`, automatically skipping inactive entities during render, lighting, and picking extraction.
2. **Additive `atlantis_runtime_capi` v1.5 (`1.5.0`, `R2`):** Export five pure-C11 lifecycle endpoints (`get_entity_generation`, `get_entity_active`, `set_entity_active`, `spawn_entity`, `destroy_entity`) with optional `expected_generation` staleness checks, keeping all v1.0–v1.4 exports binary/source-compatible.
3. **Managed `EntityRef` & Deterministic Deferred `IEntityCommands` (`R3`, `R4`):** Add pure-value `EntityRef(EntityGuid, ulong Generation)`, read-only `IWorldView` liveness/active queries, and FIFO deferred `IGameContext.Commands` (`Spawn`, `Destroy`, `SetActive`, `SetComponent<T>`, `RemoveComponent<T>`) flushed deterministically at safe phase boundaries in both `GameHost` and `ReplayRunner`, automatically stripping `ComponentStore` entries on `Destroy` and safely ignoring stale `EntityRef` mutations.
4. **`RuinsAdventure` Crystal Active Migration & Full Verification (`R5`):** Replace `HiddenCrystalY = -1000` with `Commands.SetActive(crystalGuid, false)` (and clean `true` restoration on `Play Again` / `Continue`), preserving existing replays and proving live Vulkan spawn/active/destroy/generation-rejection parity (`VVL_HITS=0`).

## Problem & Goals

- Today `RuinsAdventure` hides collected crystals by moving them to `Y = -1000`, because gameplay cannot deactivate renderable entities or spawn/destroy runtime entities through `Atlantis.Engine`.
- Without generation-checked entity references and deferred structural command flushing, destroying an entity and spawning another (or mutating structural state during component/trigger iteration) risks stale references mutating newly spawned entities or breaking Headless/Live determinism.

**Goals:** Give managed gameplay a deterministic, AOT-safe, generation-checked entity lifecycle (`Spawn`, `Destroy`, `SetActive`) that works identically across Headless `ReplayRunner`, Live Vulkan `GameHost`, and zero-SDK published packages while keeping `worldSchema()` and the rendering stack untouched.

## Non-Goals

- No changes to `worldSchema()`, `Atlantis.Gameplay` remote SDK, `atlantis.remote/1` wire protocol, or `.scene.txt` scene grammar.
- No parent/child hierarchy attachment or Prefab instantiation during `Spawn` (flat baked world transforms only; Prefabs are deferred).
- No multithreaded/parallel command recording, ECS `System` scheduler, or Inspector UI changes.
- Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor/`, `src/editor_app/`, `src/tools/`, `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, `.github/`, or `tests/performance/baselines/`.

## Requirements

- **R1 — Native Runtime Lifecycle (`RuntimeApplication`):**
  - Track a monotonic per-instance `uint64_t` incarnation generation (`>= 1`) for every live entity in the active `BakedScene` (seeded sequentially in deterministic scene-node order on scene load/swap, incremented on every `spawnEntity`, retired permanently on `destroyEntity`, and reset on `performSceneSwap()`).
  - Track runtime inactive entities (`std::unordered_set` cleared on `performSceneSwap()` and cleaned on `destroyEntity`):
    - Inactive entities remain alive (`findEntity == true`, transforms/components readable and writable, generation unchanged).
    - `collectRenderables` / `collectVisibleRenderables`, `collectLights`, and `pickViewport` exclude inactive entities (they are not drawn, cast no light, and are not raycast-picked).
    - `setEntityActive(guid, active, expectedGeneration)`: validates liveness + optional generation (`0` = unchecked, non-zero must match live generation else `Refused`), updates inactive set idempotently.
  - `spawnEntity(guid, transform, optionalMeshGuid, optionalMaterialGuid, active)`:
    - Rejects nil or already-live `guid` (`InvalidArgument`/`Refused`) and non-finite transforms (`InvalidArgument`).
    - If `meshGuid` is present: reuses already-loaded GPU mesh in `meshResourceMap_` (`O(1)`), or lazily loads a declared `Mesh` record from `assetCatalogPath_` into `meshResourceMap_` (and optional `Material` + textures into `materialDataMap_`/`textureDataMap_` so `runFrame`'s existing `realizePendingMaterials()` uploads them cleanly); rejects unknown/mismatched catalog GUIDs with `NotFound` without mutating the scene.
    - Creates the entity via `RuntimeWorldAccess` (`CreateEntity` + `Transform` + `WorldMatrix` + optional `Renderable`), applies pending world commands cleanly, assigns a strictly greater `uint64_t` generation, records inactive state if `!active`, and returns the assigned generation.
  - `destroyEntity(guid, expectedGeneration)`:
    - Rejects unknown/dead entities (`NotFound`), mismatched non-zero `expectedGeneration` (`Refused`), and active-camera destruction (`Refused`).
    - Destroys the entity via `RuntimeWorldAccess`, erases it from inactive tracking and `animationHost_`, and retires its generation so any prior handle can never match a subsequent entity (even if an ECS slot or the same `EntityGuid` is later re-spawned).

- **R2 — Additive `atlantis_runtime_capi` v1.5 (`1.5.0`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `5u` (`ExpectedAbiMinor = 5u`).
  - Add C11 struct `AtlantisSpawnEntityDesc` (`struct_size`, `AtlantisGuid entity_guid`, `AtlantisTransform transform`, `uint8_t has_mesh`, `uint8_t has_material`, `uint8_t active`, `uint8_t reserved`, `AtlantisGuid mesh_guid`, `AtlantisGuid material_guid`).
  - Add 5 exports in `atlantis_runtime_capi.h` / `runtime_capi.cpp`:
    - `atlantis_rt_get_entity_generation(rt, guid, out_alive, out_generation)`
    - `atlantis_rt_get_entity_active(rt, guid, out_active)`
    - `atlantis_rt_set_entity_active(rt, guid, active, expected_generation)`
    - `atlantis_rt_spawn_entity(rt, desc, out_generation)`
    - `atlantis_rt_destroy_entity(rt, guid, expected_generation)`
  - All new P/Invokes stay strictly quarantined inside `src/csharp/Atlantis.Engine/Native/`.

- **R3 — Managed `EntityRef`, `IWorldView` Extensions & Deferred `IEntityCommands`:**
  - Add pure-value unmanaged `EntityRef(EntityGuid Guid, ulong Generation)` (`IsValid => !Guid.IsNil && Generation != 0`).
  - Extend `IWorldView` with default-implemented backward-compatible read methods:
    - `ulong GetGeneration(EntityGuid entity)` (`0` when absent/dead)
    - `EntityRef GetRef(EntityGuid entity)`
    - `bool IsAlive(EntityRef entity)` (`entity.IsValid && GetGeneration(entity.Guid) == entity.Generation`)
    - `bool IsActive(EntityGuid entity)` and `bool IsActive(EntityRef entity)` (`false` when dead or inactive)
  - Add `IEntityCommands` (`IGameContext.Commands`) with deterministic FIFO deferred structural commands:
    - `EntityGuid Spawn(TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true)` (allocates deterministic per-scene sequential runtime `EntityGuid` with prefix `21900000-0000-4000-8000-…`)
    - `EntityGuid Spawn(EntityGuid explicitGuid, TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true)`
    - `void Destroy(EntityGuid entity)` and `void Destroy(EntityRef entity)`
    - `void SetActive(EntityGuid entity, bool active)` and `void SetActive(EntityRef entity, bool active)`
    - `void SetComponent<T>(EntityGuid entity, in T value) where T : unmanaged` and `void RemoveComponent<T>(EntityGuid entity) where T : unmanaged`
  - Add `HeadlessWorldView` / extend `ReplayRunner` so headless worlds track exact live/active/generation state with zero native calls and identical semantics to `GameHost`.

- **R4 — Deterministic Safe-Boundary Flush, Stale-Handle Safety & Scene Reset:**
  - Both `GameHost` and `ReplayRunner` flush `Commands` in strict FIFO order at safe phase boundaries: after `OnStart`, after each `OnFixedTick`, after `OnUpdate`, and after `OnSceneLoaded` (before `RunFrame`), and **discard** any unflushed commands when a scene switch/reload commits.
  - When a queued `Destroy` commits: native/headless entity is destroyed AND `context.Components.RemoveAll(entity)` is invoked automatically (no orphaned gameplay components).
  - Stale `EntityRef` commands (`expectedGeneration != liveGeneration`) or commands targeting already-destroyed entities safely no-op without throwing or mutating a newly spawned entity.
  - Steady-state ticks with no queued commands perform **zero allocations** (`live-batch-record` stays `0` loop allocations).

- **R5 — `RuinsAdventure` Crystal Active Migration:**
  - Remove `HiddenCrystalY = -1000.0f` from `RuinsAdventureLevel.cs` and `RuinsAdventureModule.cs`.
  - On crystal pickup, deactivate via `context.Commands.SetActive(ev.TriggerEntity, false)` instead of moving to `Y = -1000`.
  - On `InitializeLevel` (both fresh start / `Play Again` and `Continue` save restore), sync crystal active flags via `context.Commands.SetActive(crystalGuid, !_collected[i])` so restored games hide already-collected crystals and clean restarts re-activate all 10 crystals.
  - Existing `RuinsAdventure` replays (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`) remain valid and pass across Headless, Live Vulkan, and standalone published packages (`VVL_HITS=0`).

## Design

```mermaid
flowchart LR
    G["GameLogic (OnStart / OnFixedTick / OnUpdate)"] -->|"FIFO Queue"| Q["EntityCommandBuffer (Spawn / Destroy / SetActive / Components)"]
    Q -->|"Phase Boundary Flush"| C["Generation Check + Native C ABI v1.5 / Headless World"]
    C -->|"Destroy"| CS["ComponentStore.RemoveAll(entity)"]
    C -->|"SetActive(false)"| RT["RuntimeApplication inactiveEntities_"]
    RT -->|"Filtered"| EX["collectRenderables / collectLights / pickViewport"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md) (runtime-owned active state outside `worldSchema()`, monotonic incarnation generations for stale-handle immunity, additive `atlantis_runtime_capi` v1.5, and deterministic FIFO deferred `IEntityCommands` with automatic `ComponentStore` cleanup).

## Alternatives Considered

- **Add a `world::Active` component to `worldSchema()`:** Rejected — ripples into `worldSchema` conformance vectors and `Atlantis.Gameplay` generated bindings; runtime-owned inactive tracking keeps `worldSchema()` frozen and matches existing `viewportVisible()` filtering.
- **Mutate entities immediately inside `IWorldView.Spawn`/`Destroy`:** Rejected — risks invalidating `ComponentStore.ForEach<T>` or trigger loops mid-iteration and complicates replay ordering.
- **Use random `Guid.NewGuid()` for auto-spawned entities:** Rejected — breaks bit-identical Headless/Live replay determinism; a deterministic per-scene sequence counter guarantees identical GUIDs across every run.

## Verification Plan

1. **Managed Headless Suite (`ctest -L csharp`, `entity-lifecycle-headless`):** Verify `Spawn` (auto + explicit GUID), `SetActive(false/true)`, `Destroy` + automatic `ComponentStore.RemoveAll`, generation increment on same-GUID re-spawn, stale `EntityRef` rejection (cannot `SetActive`/`Destroy` new entity), FIFO intra-tick ordering (`Spawn -> SetActive -> Destroy`), scene-switch command discard, and zero steady-state allocations.
2. **Live Vulkan Suite (`ctest -L csharp`, `live-entity-lifecycle` + `ruins-adventure-live`):** Verify dynamic mesh `Spawn` renders on Vulkan, `SetActive(false)` removes draw item and `SetActive(true)` restores it, `Destroy` + re-spawn increments generation and rejects stale `EntityRef`, active-camera destruction is refused, `RuinsAdventure` collects crystals via `SetActive(false)` (crystal Y stays `0.85`, never `-1000`) and restores all 10 active on `Play Again` (`VVL_HITS=0`), plus existing `live-batch-record` (`0` loop allocations).
3. **Native Runtime & C API Tests (`ctest -R runtime`) & Relocated-SDK E2E:** Run `RuinsAdventure` published package replays (`VVL_HITS=0`); check `atlantis_runtime --gate --applies` and record verbatim.
