# Plan 0364: 3D Physics ECS Generation-Bound Lifecycle Retirement, Batched Entity Hierarchy C ABI & `APSN` v2 Geometry Topology Validation

- **Spec:** [Spec 0364](../specs/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md)
- **Status:** Implemented
- **Author:** AI Agent
- **Joint Human Review:** Approved jointly with Spec 0364 & ADR 0397 ([PR #809](https://github.com/slmao/Atlantis/pull/809), 2027-01-01)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0364](../specs/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md) requirements and [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md) decisions rather than restating them.

## Objective

Implement Spec 0364 / ADR 0397 across native physics, Runtime/C ABI `v1.46`, and managed `Atlantis.Engine`: add `O(1)` batched entity binding & hierarchy queries (`atlantis_rt_get_entity_binding_states` + `IWorldView.GetEntityBindingStates`), retire stale `(EntityGuid, Generation)` physics bindings before each fixed step while filtering writebacks cleanly, and upgrade `APSN` snapshots to `formatVersion = 2` with immutable collision-geometry & constraint-binding topology fingerprints.

## Milestones / Task Breakdown

1. **M1 — `APSN` v2 Immutable Geometry & Structural Topology Fingerprinting (`src/physics/`, `tests/physics/`, Spec R3, ADR 0397 D3):**
   - Bump `kApsnFormatVersion` `1u -> 2u` in `src/physics/src/snapshot_and_digest.{h,cpp}` with explicit version-mismatch diagnostic.
   - Compute and store creation-time 64-bit FNV-1a immutable hashes on `ShapeSlotEntry`, `SlotEntry`, `CharacterSlotEntry`, `JointSlotEntry`, `RagdollSlotEntry`, and `VehicleSlotEntry` in `src/physics/src/physics_world.cpp` (and expose cooked-shape payload hash from `shape_cooking.{h,cpp}` as needed), folding all six into `computeTopologyHash()`.
   - Add T13c native tests in `tests/physics/physics_p5_tests.cpp` verifying atomic refusal of mismatched box extents, shape kinds, local center, scale, cooked shapes, character capsule dimensions, constraint/vehicle bindings, and synthetic `APSN` v1 blobs, while confirming compatible pose-differing and batch broadcast resets succeed.
2. **M2 — Additive C ABI `v1.46` Batched Entity Binding/Hierarchy Export (`src/runtime/`, `src/runtime/capi/`, `tests/runtime/capi/`, `tests/tools/`, Spec R1, ADR 0397 D1):**
   - Add `RuntimeApplication::getEntityBindingStatesBatch(...)` (`src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`) querying `entityLifecycle_`, `inactiveEntities_`, and (only when at least one entity has a live parent) `scene_->world.updateTransforms()` + `scene_->world.getWorldMatrix(parentId)`.
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `45u -> 46u` (or next free additive minor `1.N`) in `atlantis_runtime_capi.h` (`v1.34`–`v1.45` frozen), adding `ATLANTIS_ENTITY_BINDING_FLAG_*`, `AtlantisEntityBindingStateV1` (`104 B`, zero implicit padding), and `atlantis_rt_get_entity_binding_states` in `runtime_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.46.`).
3. **M3 — Managed `IWorldView` Batch Binding & `Physics3DHost` Generation-Bound Retirement (`src/csharp/Atlantis.Engine/`, Spec R1–R2, ADR 0397 D1–D2):**
   - Add `EntityBindingState`, `IWorldView.SupportsBatchEntityBindings`, and default-implemented `IWorldView.GetEntityBindingStates` in `Interfaces.cs`; implement direct batch override in `HeadlessWorldView` (`EntityLifecycle.cs`) and `O(1)` P/Invoke bridge in `Native/{NativeTypes,NativeMethods,NativeRuntimeBridge}.cs` + `LiveWorldView` (`GameHost.cs`).
   - Implement `EcsBindingState` (`Unbound`, `PendingObserve`, `BoundLive`) tracking, single-batch `BeginTick` stale-binding retirement (covering active & sleeping rigid bodies and characters, flushing destroys before pre-step queries), `O(1)` root writeback reuse, single-batch parented child / secondary visual matrix fetch, and strict live-generation writeback filtering in `Physics3DHost.cs` (`0 B/tick` steady-state managed allocation).
4. **M4 — T13 Regression Suite, Review Repro & Multi-Platform Verification (`tests/csharp/`, Spec R1–R3):**
   - Add T13a (`05 / 05b`: destroy-only, destroy+respawn `Y=50`, ghost collider non-hit, single old-generation Exit, sleeping body, `CharacterController3D`, standalone unseeded preservation) and T13b (`07`: `HeadlessWorldView` zero `TryGetParent`, reparent/delete-parent/moving-parent correctness, and Live `GameHost` `NativeRuntimeBridge.BoundaryCrossings` `O(1)` proof across `1` / `100` / `1,000` moving roots + `0 B/tick` steady-state allocation) in `tests/csharp/Atlantis.Engine.Tests/Physics3DTests.cs` (and `Physics3DP5Tests.cs` for managed `APSN` v2 shape-mismatch check).
   - Verify external `Atlantis_Physics3D_Repro_5b32ec3.zip` (`00`–`06` + `08` PASS; `07` Live `O(1)` counter + `CountingView` fallback comparison documented), Windows Release/Debug + relocated SDK (`v1.46.0`), Linux x64 WSL2 + CI (`GCC 13 -Werror`, `lavapipe` Fatal-VVL, cross-platform golden), Android `arm64-v8a`, `editor_app`, `csharp: rules`, and `--gate --applies`.
5. **M5 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and Spec 0364 / ADR 0397 / Plan 0364 lifecycle headers & checklists; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `src/{snapshot_and_digest.h,snapshot_and_digest.cpp,physics_world.cpp}` (plus `src/shape_cooking.{h,cpp}` if exposing blob hash helper)
- **Runtime & C ABI (`src/runtime/`):** `include/atlantis/runtime/runtime_application.h`, `src/runtime_application.cpp`, `capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `capi/src/runtime_capi.cpp`
- **Managed Engine (`src/csharp/Atlantis.Engine/`):** `Interfaces.cs`, `EntityLifecycle.cs`, `GameHost.cs`, `Physics3DHost.cs`, `Native/{NativeTypes.cs,NativeMethods.cs,NativeRuntimeBridge.cs}`
- **Tests:** `tests/physics/physics_p5_tests.cpp`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/{Physics3DTests.cs,Physics3DP5Tests.cs}`
- **Docs (at M5):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md`, `docs/adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md`

## Sequencing & Dependencies

`M1 (APSN v2 Immutable Geometry Hash)` -> `M2 (RuntimeApplication & C ABI v1.46)` -> `M3 (IWorldView Batch Binding & Physics3DHost Retirement)` -> `M4 (T13 Tests, Review Repro & Multi-Platform)` -> `M5 (Docs & PR)`.

## Verification Checklist

- [x] **T13a — ECS Binding Retirement (`05 / 05b`, `tests/csharp/`):** Destroy-only keeps `Exists == false`; destroy+respawn preserves `Y = 50`; ghost collider is un-hittable; old-generation `ContactExit`/`TriggerExit` emitted once; sleeping body & `CharacterController3D` retired cleanly; unseeded standalone physics preserved.
- [x] **T13b — `O(1)` Batched Hierarchy C ABI `v1.46` (`07`, `tests/runtime/capi/`, `tests/csharp/`, `tests/tools/`):** Strict C11 layout/linkage checks for `AtlantisEntityBindingStateV1` (`104 B`) & `atlantis_rt_get_entity_binding_states`; `project_model` `1.46.` probe; Live `GameHost` `1 / 100 / 1,000` moving roots constant `O(1)` boundary crossings (`88 / 88 / 88`); reparent / parent-delete / moving-parent verified; `0 B/tick` steady-state allocation preserved.
- [x] **T13c — `APSN` v2 Immutable Geometry Validation (`03`, `tests/physics/`, `tests/csharp/`):** Rejects box-size, shape-kind, localCenter, scale, cooked-shape, character-capsule, joint/vehicle mismatches and synthetic v1 blobs atomically; compatible pose-differing & 32-world batch broadcast restores succeed.
- [x] **Multi-platform, review repro & regression:** `Atlantis_Physics3D_Repro_5b32ec3.zip` verified (`00`–`06` + `08` PASS; `07` Live `O(1)` counter verified), all `-L physics3d` (46/46), `editor_app` (5/5), `csharp: rules`, Windows Release/Debug (30/30) + relocated SDK (`v1.46.0`), Linux x64 GCC 13 + `lavapipe` Fatal-VVL (59/59 local + CI on PR, cross-platform golden match), Android `arm64-v8a` (Clang 21 + `llvm-nm` export), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the Spec 0364 PR commit(s): C ABI `v1.46` is strictly additive over `v1.45`, `IWorldView.GetEntityBindingStates` carries a backward-compatible default implementation, and `APSN` snapshots are transient runtime buffers with no persisted disk assets.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md). Android `arm64-v8a` verification covers warning-free compilation and symbol export (on-device runtime verification remains pending physical ARM64 hardware).
