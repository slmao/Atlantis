# Plan 0219: Entity Lifecycle (`Spawn`, `Destroy`, `Active`), Generation Validation & Deferred Structural Commands (M4-2)

- **Spec:** [Spec 0219](../specs/0219-m4-entity-lifecycle-and-deferred-commands.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0219 R1–R5 (M4-2): runtime entity `Spawn` / `Destroy` / `SetActive` with monotonic incarnation generations in `RuntimeApplication`, additive `atlantis_runtime_capi` v1.5 exports, managed `EntityRef` + FIFO deferred `IEntityCommands` flushed deterministically in `GameHost` and `ReplayRunner` (with automatic `ComponentStore.RemoveAll` on destroy), and migration of `RuinsAdventure` collected crystals from `Y = -1000` to `SetActive(false)`.

## Milestones

1. **M1 — Runtime Lifecycle & Active Filtering (`R1`):**
   - Extend `src/runtime/include/atlantis/runtime/runtime_application.h` and `src/runtime/src/runtime_application.cpp`:
     - Add monotonic per-entity `uint64_t` incarnation generation tracking (seeded deterministically on initial scene load and `performSceneSwap()`, incremented on spawn, retired on destroy) and `inactiveEntities_` set (cleared on `performSceneSwap()` and cleaned on destroy).
     - Filter inactive entities out of `collectRenderables`/`collectVisibleRenderables`, `collectLights`, and `pickViewport` (extending `src/runtime/include/atlantis/runtime/scene_extraction.h` and `src/runtime/src/scene_extraction.cpp` with optional entity-filter predicate on `collectLights`).
     - Implement `getEntityGeneration`, `isEntityActive`, `setEntityActive`, `spawnEntity` (reusing `meshResourceMap_` or lazily loading catalog `Mesh`/`Material` on demand), and `destroyEntity` (refusing active-camera destruction and clearing `animationHost_` per-entity state).
2. **M2 — Additive `atlantis_runtime_capi` v1.5 (`R2`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `5u` and add `AtlantisSpawnEntityDesc` plus the 5 lifecycle exports (`atlantis_rt_get_entity_generation`, `atlantis_rt_get_entity_active`, `atlantis_rt_set_entity_active`, `atlantis_rt_spawn_entity`, `atlantis_rt_destroy_entity`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` and `src/runtime/capi/src/runtime_capi.cpp`.
3. **M3 — Managed `EntityRef`, `IEntityCommands` & Host Flush (`R3`, `R4`):**
   - Add `src/csharp/Atlantis.Engine/EntityLifecycle.cs` (`EntityRef`, `IEntityCommands`, `EntityCommandBuffer`, deterministic sequential `EntityGuid` generator, and `HeadlessWorldView`).
   - Update `src/csharp/Atlantis.Engine/Interfaces.cs` (default-implemented `IWorldView` liveness/generation/active methods and `IGameContext.Commands`), `src/csharp/Atlantis.Engine/Native/{NativeTypes.cs,NativeMethods.cs,NativeRuntimeBridge.cs}` (v1.5 struct + P/Invokes + `ExpectedAbiMinor = 5u`), `src/csharp/Atlantis.Engine/GameHost.cs`, and `src/csharp/Atlantis.Engine/InputReplay.cs` (`ReplayRunner` FIFO flush at safe phase boundaries, automatic `ComponentStore.RemoveAll` on destroy, scene-switch discard, zero allocations when queue empty).
4. **M4 — `RuinsAdventure` Active Migration, Tests & Docs (`R5`):**
   - Remove `HiddenCrystalY = -1000.0f` from `examples/csharp/RuinsAdventure/src/GameLogic/{RuinsAdventureLevel.cs,RuinsAdventureModule.cs}` and replace crystal hiding/restoration with `context.Commands.SetActive(crystalGuid, ...)`.
   - Add headless (`entity-lifecycle-headless`) and live Vulkan (`live-entity-lifecycle`) suites in `tests/csharp/Atlantis.Engine.Tests/Program.cs` and `tests/csharp/CMakeLists.txt`, plus pure-C11 header & runtime lifecycle unit tests in `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`.
   - Verify `ctest -L csharp`, native runtime tests, relocated-SDK E2E (`VVL_HITS=0`), and `atlantis_runtime --gate --applies`; sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/runtime/include/atlantis/runtime/{runtime_application.h,scene_extraction.h,animation_host.h}` (modified)
- `src/runtime/src/{runtime_application.cpp,scene_extraction.cpp,animation_host.cpp}` (modified)
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` (modified)
- `src/csharp/Atlantis.Engine/EntityLifecycle.cs` (new)
- `src/csharp/Atlantis.Engine/{Interfaces.cs,GameHost.cs,InputReplay.cs}` (modified)
- `src/csharp/Atlantis.Engine/Native/{NativeTypes.cs,NativeMethods.cs,NativeRuntimeBridge.cs}` (modified)
- `examples/csharp/RuinsAdventure/src/GameLogic/{RuinsAdventureLevel.cs,RuinsAdventureModule.cs}` (modified)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt` (modified)
- `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor/`, `src/editor_app/`, `src/tools/`, `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, `.github/`, or `tests/performance/baselines/`. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100%, including `entity-lifecycle-headless`, `live-entity-lifecycle` (`VVL_HITS=0`), `ruins-adventure-headless`, `ruins-adventure-live` (`VVL_HITS=0`, crystals stay at `Y = 0.85` and toggle `IsActive`), and `live-batch-record` (`0` loop allocations).
- [ ] `ctest -R runtime_capi` passes 100%, verifying C ABI v1.5 version, spawn/active/destroy, stale generation refusal, and active-camera destroy refusal.
- [ ] Relocated-SDK & zero-SDK E2E for `RuinsAdventure` passes (`full_clear`, `save_quit` → `continue`, `checkpoint_b_fall`, `VVL_HITS=0`).
- [ ] `atlantis_runtime --gate --applies` checked and executed per protocol if selected, with verbatim results recorded.

## Rollback & Definition of Done

Revert the implementation PR commit; C ABI v1.5 exports are strictly additive over v1.4, `worldSchema()` is unchanged, and `RuinsAdventure` replays are preserved. See [definition-of-done.md](../process/definition-of-done.md).
