# Spec 0221: Scene-Driven Box Colliders, Trigger Volumes & Transform-Synced `PhysicsWorld` (M4-3)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0221](../plans/0221-m4-scene-driven-colliders-and-triggers.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md), [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-3** (scene-driven collision and trigger authoring synced deterministically to entity `Transform` and `Active` state) purely in managed `Atlantis.Engine` / `Atlantis.Engine.Generators` / `Atlantis.ComponentsCli`, and remove all hardcoded AABB/coordinate constants from `RuinsAdventure` — with **zero C++ / C ABI / shader / renderer / Editor changes**:
1. **Built-In Pure-Value Physics Components (`R1`):** Add unmanaged C11-blittable `BoxCollider` and `TriggerBox` structs in `Atlantis.Engine` with explicit `LocalCenter`, `LocalHalfExtents`, `LayerMask`, `InheritScale`, `InheritRotation`, `Enabled` (and `TriggerBox.TagId`).
2. **Built-In Schema & Binder Registration (`R2`):** Expose `BuiltInComponents` layouts & reflection-free binders in `Atlantis.Engine`, auto-register them inside generated `AtlantisGeneratedComponents.CreateBinderRegistry()`, and merge them into `Atlantis.ComponentsCli` / `SceneComponents` offline & runtime validation (`GSC001`–`GSC007`).
3. **Deterministic Transform & Active-State `PhysicsWorld` Sync (`R3`):** Add `PhysicsWorld.ComputeWorldAabb(...)` (ADR-0050 TRS tight-AABB transform) and zero-allocation `PhysicsWorld.SyncFromScene(IWorldView, ComponentStore, Func<uint, string>?)` using batched `IWorldView.GetTransforms`, automatically updating moved/scaled/rotated boxes and disabling/removing volumes for inactive or destroyed entities.
4. **`RuinsAdventure` Full Physics Migration (`R4`):** Delete `RuinsAdventureLevel.BuildPhysics()` and `CrystalX` constants; author all 4 platforms (`BoxCollider`), 2 checkpoints, 10 crystals, hazard, and exit (`TriggerBox`) in `ruins_level.scene.txt` + `21600000-0000-4000-8000-000000000002.components.json`, proving a data-only bridge/checkpoint transform edit shifts collision & triggers with zero C# recompilation while keeping all 4 existing replays bit-identical.

## Problem & Goals

- Today `RuinsAdventureLevel.cs` hardcodes world-space AABBs for every bridge, checkpoint, crystal, hazard, and exit in C# (`BuildPhysics()`), plus `CrystalX[]` positions. Moving or scaling a platform in `.scene.txt` (or later in the Editor Viewport) leaves collision and trigger bounds stranded at stale code coordinates.
- **Goals:** Make entity `Transform` + `atlantis.scene_components/1` the single source of truth for static box colliders and trigger volumes across Headless, Live Vulkan, and zero-SDK standalone packages, with zero steady-state allocations and full compatibility with M4-2 `SetActive`/`Spawn`/`Destroy`.

## Non-Goals

- No dynamic rigidbodies, continuous sweeping physics engine integration, OBB/mesh/capsule colliders, or joint constraints (static AABB + `CharacterController` + trigger volumes only).
- No Editor Viewport collider wireframe drawing or Inspector component UI (deferred to M4-4).
- Zero changes to C++ source (`src/core/`, `src/platform/`, `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/runtime/`, `src/editor/`, `src/editor_app/`, `src/tools/`), `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, `.github/`, or `tests/performance/baselines/`.

## Requirements

- **R1 — Built-In Unmanaged Physics Components (`Atlantis.Engine`):**
  - `BoxCollider` (`[StructLayout(LayoutKind.Sequential)]`, 32 bytes, C11 natural alignment):
    - `Vector3 LocalCenter`, `Vector3 LocalHalfExtents`, `uint LayerMask`, `byte InheritScale`, `byte InheritRotation`, `byte Enabled`.
  - `TriggerBox` (`[StructLayout(LayoutKind.Sequential)]`, 36 bytes, C11 natural alignment):
    - `Vector3 LocalCenter`, `Vector3 LocalHalfExtents`, `uint LayerMask`, `uint TagId`, `byte InheritScale`, `byte InheritRotation`, `byte Enabled`.
  - Both layouts are verified via `ComponentLayout.VerifyLayout<T>` (exact C11 `sizeof`/`offsetof` parity, zero managed references/strings).

- **R2 — Built-In Schema & AOT-Safe Binder Integration:**
  - `BuiltInComponents` in `Atlantis.Engine` exposes deterministic `Layouts` (`Atlantis.Engine.BoxCollider`, `Atlantis.Engine.TriggerBox`) and `RegisterAll(SceneComponentBinderRegistry)` (idempotent).
  - `AtlantisComponentGenerator` emits `global::Atlantis.Engine.BuiltInComponents.RegisterAll(registry);` in `AtlantisGeneratedComponents.CreateBinderRegistry()`.
  - `SceneComponents` / `Atlantis.ComponentsCli` merge `BuiltInComponents.Layouts` into the effective validation schema so sidecars using `BoxCollider` / `TriggerBox` validate cleanly with `GSC001`–`GSC007` (even in projects with zero user `[AtlantisComponent]` structs, rejecting name/TypeId collisions cleanly).
  - Sidecar field validation rejects non-finite or negative `LocalHalfExtents` or invalid values via existing `GSC005` / finite rules; `LocalHalfExtents` must be strictly finite and `>= 0`.

- **R3 — Deterministic Transform & Active-State `PhysicsWorld` Sync:**
  - `PhysicsWorld.ComputeWorldAabb(in TransformData transform, Vector3 localCenter, Vector3 localHalfExtents, bool inheritScale, bool inheritRotation)`:
    - Scales `localCenter` & `localHalfExtents` by `transform.Scale` (`|Scale|` for extents) when `inheritScale == true`.
    - When `inheritRotation == false` or `EulerAnglesRadians == Vector3.Zero`, computes exact `Aabb.FromCenterHalfExtents(transform.Position + scaledCenter, scaledHalf)` (zero trigonometric drift).
    - When `inheritRotation == true` and `EulerAnglesRadians != Vector3.Zero`, applies exact ADR-0050 rotation `R = Ry(y) * Rx(x) * Rz(z)` to `scaledCenter` and Arvo's tight AABB transform `|R| * scaledHalf` for half-extents.
  - `PhysicsWorld.SyncFromScene(IWorldView world, ComponentStore components, Func<uint, string>? resolveTriggerTag = null)`:
    - Walks `BoxCollider` and `TriggerBox` pools in deterministic `ComponentStore` order, batch-reads transforms via `IWorldView.GetTransforms` using reusable pre-allocated scratch buffers (zero steady-state heap allocations after warmup).
    - Computes `effectiveEnabled = (comp.Enabled != 0) && world.IsActive(entity)` and removes volumes whose entities were destroyed or had their physics component removed (preserving `TriggerEventKind.Exit` on removal/deactivation).
    - Supports dynamic entities spawned via `IGameContext.Commands.Spawn` + `SetComponent<BoxCollider/TriggerBox>` automatically on the next sync.

- **R4 — `RuinsAdventure` Scene-Driven Physics Migration:**
  - Add transform-only trigger anchor nodes for `HazardTriggerEntity` (`…0301`) and `ExitTriggerEntity` (`…0302`) to `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt`.
  - Author all 4 platform `BoxCollider`s (`InheritScale=1, InheritRotation=1`) and all 14 `TriggerBox`es (2 checkpoints `TagId=1`, 10 crystals `TagId=2`, hazard `TagId=3`, exit `TagId=4`, `InheritScale=0, InheritRotation=0`) in `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json`.
  - Delete `RuinsAdventureLevel.BuildPhysics()` and `RuinsAdventureLevel.CrystalX`; read crystal base positions from `context.World.GetTransform(crystal)` in `InitializeLevel` and sync physics via `_physics.SyncFromScene(context.World, context.Components, ResolveTriggerTag)`.
  - All 4 committed `RuinsAdventure` replays (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`) remain valid and bit-identical across Headless, Live Vulkan, and standalone published packages (`VVL_HITS=0`).

## Design

```mermaid
flowchart LR
    S[".scene.txt (Entity Transforms)"] --> W["IWorldView (Transform + IsActive)"]
    J[".components.json (BoxCollider / TriggerBox)"] --> B["BuiltInComponents + Generated Binders"]
    B --> CS["ComponentStore"]
    W -->|"Batched GetTransforms"| SYNC["PhysicsWorld.SyncFromScene (0 steady allocs)"]
    CS --> SYNC
    SYNC --> PW["StaticColliders + TriggerVolumes (World AABBs)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md) (engine-owned C11-blittable `BoxCollider`/`TriggerBox` components merged into `SceneComponents`/`Atlantis.ComponentsCli`, `uint TagId` keeping unmanaged layout purity, and batched Transform+Active sync into `PhysicsWorld`).

## Alternatives Considered

- **Embed collider/trigger fields directly into `.scene.txt` C++ grammar:** Rejected — churns native AssetSystem, cooker, binary scene schema, and remote authoring; reusing M4-1 `atlantis.scene_components/1` keeps native C++ and C ABI v1.5 completely frozen.
- **Store `string Tag` inside `TriggerBox`:** Rejected — violates `[AtlantisComponent]` unmanaged/C11-blittable contract; `uint TagId` + zero-alloc resolver callback preserves unmanaged layout and existing `TriggerEvent` API.
- **Always apply entity rotation to every trigger box:** Rejected — rotating visual props (e.g., spinning crystals) would cause bounding AABBs to pulse diagonally; explicit `InheritScale` + `InheritRotation` flags make visual-only spin safe while supporting rotated bridges/ramps cleanly.

## Verification Plan

1. **Managed Headless Suite (`ctest -L csharp`, `scene-physics-headless`):** Verify C11 `VerifyLayout` for `BoxCollider` (32B) and `TriggerBox` (36B), ADR-0050 tight-AABB math (identity, scaled, 45°/90° rotated), `SyncFromScene` on spawn/move/deactivate/destroy (including `TriggerEventKind.Exit`), `SceneComponents` round-trip & `GSC005` negative cases, and `0` steady-state allocations across 120 sync ticks.
2. **`RuinsAdventure` Data-Only Transform Move Proof (`ruins-adventure-headless` + `ruins-adventure-live`):** Verify existing 4 replays pass bit-identically with `BuildPhysics()` deleted; run a data-only test raising `CrystalPlaza` Y by `+0.5` in `.scene.txt` ONLY (unchanged `GameLogic`) and verify the player lands at `Y = +0.5` across both Headless and Live Vulkan (`VVL_HITS=0`).
3. **Relocated-SDK & Zero-SDK E2E (`atlantis_project`):** Verify `build` / `check` (`Atlantis.ComponentsCli` validates built-in `BoxCollider`/`TriggerBox`) / `publish` and all 4 standalone zero-SDK replays (`VVL_HITS=0`); confirm `atlantis_runtime --gate --applies` reports `applies:false`.
