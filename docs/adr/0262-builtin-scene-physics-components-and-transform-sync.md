# ADR 0262: Built-In Scene Physics Components (`BoxCollider`, `TriggerBox`) and Batched Transform/Active Sync

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0221](../specs/0221-m4-scene-driven-colliders-and-triggers.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

After M4-1 (Spec 0218) and M4-2 (Spec 0219), gameplay configs persist per scene and entities toggle visibility cleanly, but `RuinsAdventure` still hardcodes all 18 platform and trigger AABBs in `RuinsAdventureLevel.BuildPhysics()`. Moving or scaling a platform in `.scene.txt` or the Editor therefore diverges from gameplay collision and triggers.

## Decision

1. **Built-In C11-Blittable Engine Physics Components:** Define unmanaged `Atlantis.Engine.BoxCollider` (32B) and `Atlantis.Engine.TriggerBox` (36B) directly in `Atlantis.Engine`, exposing static `BuiltInComponents` layouts and reflection-free binders auto-registered in generated `CreateBinderRegistry()` and merged into `Atlantis.ComponentsCli` / `SceneComponents` validation. Keep `TriggerBox` string-free via `uint TagId` paired with an optional zero-alloc resolver callback.
2. **Explicit `InheritScale` & `InheritRotation` Tight-AABB Derivation:** Derive world-space AABBs from entity `TransformData` using exact ADR-0050 `Ry*Rx*Rz` rotation and Arvo's `|R| * halfExtents` method when `InheritRotation == 1`, while allowing axis-aligned visual-spin triggers (e.g. spinning crystals) to opt out (`InheritScale = 0, InheritRotation = 0`) for exact replay determinism.
3. **Batched Zero-Allocation `PhysicsWorld.SyncFromScene`:** Synchronize `BoxCollider` and `TriggerBox` pools into `PhysicsWorld` using reusable scratch arrays and batched `IWorldView.GetTransforms`, automatically honoring `world.IsActive(entity)` and entity destruction (emitting `TriggerEventKind.Exit`) with zero C++ or C ABI changes.

## Consequences

- **Positive:** Eliminates hardcoded AABB tables in `RuinsAdventure`; moving/scaling scene geometry moves collision and triggers automatically without recompiling C#; keeps C ABI v1.5, native Runtime, `worldSchema()`, and `.scene.txt` grammar completely untouched; preserves AOT safety and zero steady-state allocations.
- **Trade-offs:** Static collision remains world-aligned AABB (rotated boxes use tight bounding AABBs rather than oriented OBB narrow-phase); collider/trigger wireframe visualization and Inspector UI editing remain scoped to M4-4.

## Alternatives Considered

- **Add collider/trigger syntax to `.scene.txt` C++ grammar:** Rejected — forces native AssetSystem/cooker/binary scene schema changes whereas `atlantis.scene_components/1` already handles scene-scoped gameplay data cleanly.
- **Put `string Tag` inside `TriggerBox`:** Rejected — violates unmanaged C11-blittable component rules and introduces GC references into dense `ComponentStore` pools.
- **Always apply entity rotation to all triggers:** Rejected — breaks pickup timing determinism on visually spinning entities like crystals.
