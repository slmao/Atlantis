# Plan 0221: Scene-Driven Box Colliders, Trigger Volumes & Transform-Synced `PhysicsWorld` (M4-3)

- **Spec:** [Spec 0221](../specs/0221-m4-scene-driven-colliders-and-triggers.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0221 R1–R4 (M4-3): built-in pure-value `BoxCollider` and `TriggerBox` components in `Atlantis.Engine`, automatic schema/binder integration in `Atlantis.Engine.Generators` and `Atlantis.ComponentsCli`, zero-allocation batched `PhysicsWorld.SyncFromScene` with ADR-0050 tight-AABB math and M4-2 active-state sync, and complete elimination of hardcoded AABBs (`BuildPhysics` & `CrystalX`) in `RuinsAdventure`.

## Milestones

1. **M1 — Built-In Physics Components & Binder/Schema Integration (`R1`, `R2`):**
   - Add `BoxCollider` (32B), `TriggerBox` (36B), and `BuiltInComponents` (`Layouts`, `RegisterAll`, `MergeIntoSchema`) in `src/csharp/Atlantis.Engine/PhysicsTypes.cs` and `src/csharp/Atlantis.Engine/SceneComponents.cs`.
   - Update `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` so generated `CreateBinderRegistry()` invokes `BuiltInComponents.RegisterAll(registry)`.
   - Update `src/csharp/Atlantis.ComponentsCli/Program.cs` to merge `BuiltInComponents.Layouts` into the effective `GameplaySchemaDocument` (supporting sidecars with built-in physics components cleanly).
2. **M2 — Transform & Active-State `PhysicsWorld` Sync (`R3`):**
   - Extend `src/csharp/Atlantis.Engine/PhysicsWorld.cs` with `ComputeWorldAabb(...)` (ADR-0050 `Ry*Rx*Rz` tight AABB) and zero-allocation `SyncFromScene(IWorldView, ComponentStore, Func<uint, string>?)` using batched `IWorldView.GetTransforms`, honoring `world.IsActive(entity)` and cleaning up removed/destroyed entities with proper `TriggerEventKind.Exit`.
3. **M3 — `RuinsAdventure` Scene-Driven Physics Migration (`R4`):**
   - Add transform-only `HazardTriggerEntity` (`…0301`) and `ExitTriggerEntity` (`…0302`) nodes to `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt` and author all 4 `BoxCollider`s + 14 `TriggerBox`es in `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json`.
   - Remove `BuildPhysics()` and `CrystalX` from `examples/csharp/RuinsAdventure/src/GameLogic/{RuinsAdventureLevel.cs,RuinsAdventureModule.cs}`, deriving crystal base positions from `World.GetTransform` and syncing `_physics.SyncFromScene(...)` on level load and tick.
4. **M4 — Verification Suites, Relocated-SDK E2E & Doc Sync:**
   - Add `scene-physics-headless` suite in `tests/csharp/Atlantis.Engine.Tests/Program.cs` and `tests/csharp/CMakeLists.txt`, and extend `ruins-adventure-headless` + `ruins-adventure-live` with a data-only platform elevation test (`CrystalPlaza` Y `+0.5` in `.scene.txt` only, unchanged `GameLogic`).
   - Run `ctest -L csharp`, relocated-SDK & zero-SDK `RuinsAdventure` E2E (`VVL_HITS=0`), and confirm `atlantis_runtime --gate --applies` is `applies:false`; sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/{PhysicsTypes.cs,PhysicsWorld.cs,SceneComponents.cs}` (modified)
- `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` (modified)
- `src/csharp/Atlantis.ComponentsCli/Program.cs` (modified)
- `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt` (modified)
- `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json` (modified)
- `examples/csharp/RuinsAdventure/src/GameLogic/{RuinsAdventureLevel.cs,RuinsAdventureModule.cs}` (modified)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to C++ source (`src/core/`, `src/platform/`, `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/runtime/`, `src/editor/`, `src/editor_app/`, `src/tools/`), `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, `.github/`, or `tests/performance/baselines/`. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100%, including `csharp: rules`, `scene-physics-headless` (C11 layouts, ADR-0050 rotated AABB, active/destroy sync, 0 steady sync allocs), `ruins-adventure-headless`, `ruins-adventure-live` (existing 4 replays + data-only raised platform test, `VVL_HITS=0`), and `live-batch-record` (`0` loop allocs).
- [ ] Relocated-SDK & zero-SDK E2E for `RuinsAdventure` passes (`build`, `check`, `publish`, all 4 standalone replays, `VVL_HITS=0`).
- [ ] `atlantis_runtime --gate --applies` confirms `applies:false` (zero native C++ runtime/rendering files touched).

## Rollback & Definition of Done

Revert the implementation PR commit; all changes are additive managed engine types + `RuinsAdventure` sample data, with C ABI v1.5 and native Runtime untouched. See [definition-of-done.md](../process/definition-of-done.md).
