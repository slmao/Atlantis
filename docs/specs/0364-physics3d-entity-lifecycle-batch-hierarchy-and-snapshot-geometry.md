# Spec 0364: 3D Physics ECS Generation-Bound Lifecycle Retirement, Batched Entity Hierarchy C ABI & `APSN` v2 Geometry Topology Validation

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0364](../plans/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md)
- **Approval:** Joint Spec 0364 + ADR 0397 + Plan 0364 human sign-off ([PR #809](https://github.com/slmao/Atlantis/pull/809), 2027-01-01)
- **Related ADR(s):** [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md); extends [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0350](0350-physics3d-p2-scene-assets-and-editor.md), [Spec 0361](0361-physics3d-p5-threading-snapshots-and-batch-ai.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), and [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Resolves the three remaining post-P5 architectural/contract gaps identified during the `5b32ec3` 3D physics review (items `05/05b`, `07`, and `03`; pure bugfix items `01`, `02`, `04`, `06`, `08` already merged in [PR #807](https://github.com/slmao/Atlantis/pull/807)): (1) adds additive **C ABI `v1.46`** (`atlantis_rt_get_entity_binding_states` + `AtlantisEntityBindingStateV1`) and a matching `IWorldView.GetEntityBindingStates` batch query reducing Live physics writeback & hierarchy lookups from `O(N)` per-entity P/Invokes to `O(1)`; (2) binds ECS-associated physics bodies and characters by `(EntityGuid, Generation)`, automatically retiring stale bindings before the next fixed step and filtering writeback without altering `SetTransform` creation semantics or standalone unseeded physics simulations; and (3) tightens `APSN` snapshot `topologyHash` (bumping `APSN` `formatVersion` `1 -> 2`) to fingerprint immutable collision geometry, cooked shape content, and constraint/ragdoll/vehicle bindings so incompatible worlds are rejected atomically.

## Motivation / Problem Statement

- **Entity resurrection & generation overwrite (`05 / 05b`):** `EntityCommandBuffer.Flush` destroys ECS entities and removes components without unbinding `Physics3DHost` objects, while `Physics3DHost` writeback passes only `EntityGuid` to `IWorldView.SetTransforms`. Under `HeadlessWorldView.SetTransform`, a stale rigid body or character resurrects a destroyed entity (with a bumped generation) or overwrites a same-GUID respawned entity's transform, and its ghost collider stays hittable in Jolt.
- **`O(N)` Live P/Invoke parent lookups (`07`):** `Physics3DHost.StepAndSync` calls `world.TryGetParent(guid, out _)` per moving body/character/secondary visual. Under `LiveWorldView`, every moving root triggers an `atlantis_rt_get_entity_parent` P/Invoke (`1,000` moving roots = `1,000` crossings/tick), diverging from [Spec 0344](0344-physics3d-jolt-p0-foundation.md#L104-L106)'s `O(1)` boundary-crossing goal.
- **Silent cross-geometry snapshot restore (`03`):** `PhysicsWorld::Impl::computeTopologyHash()` hashes slot occupancy, generation, motion type, and Jolt `BodyID`, omitting immutable shape kind, dimensions, local center, scale, cooked shape content, and constraint bindings. Restoring a `0.5 m` box snapshot into a `1.5 m` box world succeeds silently while transplanting pose onto mismatched collision geometry.

## Goals

- Add additive **C ABI `v1.46`** (or next free minor `1.N`; `v1.34`–`v1.45` frozen) with `AtlantisEntityBindingStateV1` (`104 B`, zero implicit padding) and `atlantis_rt_get_entity_binding_states`, backed by `RuntimeApplication::getEntityBindingStatesBatch` and exposed via `IWorldView.GetEntityBindingStates` (`LiveWorldView` `O(1)` P/Invoke; `HeadlessWorldView` direct batch; safe default fallback for custom `IWorldView`).
- Retire ECS-bound `Physics3DHost` bodies (active or sleeping) and characters whose `(EntityGuid, Generation)` is no longer alive before the next fixed step—eliminating ghost raycast/collision hits, emitting old-generation `ContactExit`/`TriggerExit` exactly once, and preventing stale writeback (including secondary visual wheel / ragdoll limb transforms)—while preserving `HeadlessWorldView.SetTransform` semantics and standalone/unseeded physics simulations.
- Fingerprint immutable collision geometry, cooked `.aphysshape` content, character capsule dimensions, and joint/ragdoll/vehicle bindings into `PhysicsWorld::Impl::computeTopologyHash()`, bumping `APSN` `formatVersion` from `1` to `2` with explicit diagnostic refusal of v1 blobs while keeping compatible multi-world broadcast resets (`PhysicsWorldBatch`) intact.

## Non-Goals

- Changing `HeadlessWorldView.SetTransform` auto-create behavior for non-physics callers.
- Caching parent hierarchy across ticks without invalidation on arbitrary custom `IWorldView` implementations (which lack a hierarchy version counter).
- Supporting cross-geometry pose transplantation via `APSN` snapshots (if ever desired, that is a separate pose-transfer API, not exact rollback).
- Modifying shaders, RHI, Renderer, `Atlantis.Editor*`, existing samples, or NuGet allow-lists.

## Requirements

### Functional

- **R1 — Additive C ABI `v1.46` & `IWorldView` Batched Entity Binding/Hierarchy Query (`src/runtime/`, `src/runtime/capi/`, `src/csharp/`, [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md) D1):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `46u` (or next free additive minor `1.N`; freeze `v1.34`–`v1.45`).
  - Add zero-implicit-padding C11 struct `AtlantisEntityBindingStateV1` (`104 B`: `uint32_t struct_size`, `uint32_t flags`, `uint64_t generation`, `AtlantisGuid parent_guid`, `float parent_world_col_major[16]`, `uint32_t reserved[2]`) with flags `ATLANTIS_ENTITY_BINDING_FLAG_{EXISTS,ACTIVE,HAS_PARENT,HAS_PARENT_WORLD_MATRIX}` and export `atlantis_rt_get_entity_binding_states(const AtlantisRuntime* rt, const AtlantisGuid* guids, AtlantisEntityBindingStateV1* out_states, uint32_t count)`.
  - Implement `RuntimeApplication::getEntityBindingStatesBatch(...)` calling `scene_->world.updateTransforms()` at most once when any queried entity has a live parent, then populating `flags`, `generation`, `parent_guid`, and `parent_world_col_major` in a single pass (root entities skip matrix evaluation cleanly).
  - Add pure-managed `readonly struct EntityBindingState` and default-implemented `IWorldView.SupportsBatchEntityBindings` + `IWorldView.GetEntityBindingStates(ReadOnlySpan<EntityGuid>, Span<EntityBindingState>)`; override directly in `HeadlessWorldView` (zero `TryGetParent` calls) and `LiveWorldView` (single `atlantis_rt_get_entity_binding_states` P/Invoke with reusable scratch buffers, `0 B/tick` steady-state allocation).
- **R2 — Generation-Validated ECS Binding Retirement & Writeback Filtering (`src/csharp/Atlantis.Engine/Physics3DHost.cs`, [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md) D2):**
  - Track per-body and per-character ECS binding state (`Unbound` for nil/zero-generation or batch/no-world usage; `BoundLive` once `(EntityGuid, Generation)` is observed alive in `IWorldView` at creation, `SyncFromScene`, or `BeginTick`; `PendingObserve` before first observation so unseeded standalone headless tests and same-tick `Commands.Spawn` + `CreateBody` both work cleanly).
  - At `Physics3DHost.BeginTick(world, ...)`, perform a single batched `world.GetEntityBindingStates(...)` across all occupied `BoundLive`/`PendingObserve` bodies (active and sleeping) and characters:
    - Promote any `PendingObserve` entry whose `(Guid, Generation)` is alive to `BoundLive`.
    - Immediately retire (`DestroyBody` + flush, or `DestroyCharacter`) any `BoundLive` entry whose `(Guid, Generation)` is missing or mismatched—removing its collider before `OnFixedTick` queries and before `_bridge.Step(...)`, letting Jolt/reconciler emit old-generation `ContactExit`/`TriggerExit` exactly once on the step, and auto-detaching attached joints/vehicles.
    - Cache the fetched `EntityBindingState` in reusable scratch slots so `StepAndSync` performs `O(1)` root writeback without re-querying roots; re-query in one batch only for parented bodies/characters (and secondary ragdoll limbs / visual wheels) after root transforms are applied so moving/reparented/deleted parents remain exact.
  - Filter every transform writeback (`SetTransforms` for bodies, characters, ragdoll limbs, and visual wheels) strictly to entities confirmed alive with matching `(Guid, Generation)` (never invoking `SetTransform` for missing/stale entities, while leaving `HeadlessWorldView.SetTransform` semantics unchanged globally).
- **R3 — `APSN` v2 Immutable Geometry & Structural Topology Fingerprinting (`src/physics/`, [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md) D3):**
  - Bump `kApsnFormatVersion` from `1u` to `2u` (keeping the 64-byte header layout and C ABI snapshot functions unchanged). Explicitly reject `formatVersion != 2u` with `PhysicsErrorCode::InvalidArgument` naming the version mismatch.
  - Compute and store immutable creation-time 64-bit FNV-1a content fingerprints (canonicalizing IEEE-754 `-0.0f` to `+0.0f`, excluding monotonic `worldId`):
    - `ShapeSlotEntry::geometryHash`: hash of validated cooked `.aphysshape` payload bytes (`ConvexHull`, `StaticTriangleMesh`, `HeightField`, `StaticCompound`).
    - `SlotEntry::geometryHash`: hash of `shapeKind`, `shapeParams[0..2]`, `localCenter[0..2]`, `scale[0..2]`, referenced `ShapeSlotEntry::geometryHash` (when cooked), `layerBits`, `collisionMask`, `motionQuality`, `mass`, material (`friction`, `restitution`), `linearDamping`, `angularDamping`, `gravityFactor`.
    - `CharacterSlotEntry`: hash `radius`, `height`, `maxSlopeRadians`, `maxStepHeight`, `stickToFloorStepDown`, `layerBits`, `collisionMask`, `enableInnerBody`, and inner body slot index.
    - `JointSlotEntry::bindingHash`: hash `kind`, connected body slot/generation pairs, local/world anchors & axes, limits, `configDisablesCollision`, `breakForce`, `breakTorque`.
    - `RagdollSlotEntry::structureHash`: hash `partCount`, `partBodySlots`, parent indices, and part constraint kinds/limits.
    - `VehicleSlotEntry::configHash`: hash chassis body slot/generation, `wheelCollisionMask`, collision tester kind/radius, wheel count & per-wheel attachment/radius/suspension bounds, and drivetrain parameters.
  - Fold all six immutable fingerprints into `PhysicsWorld::Impl::computeTopologyHash()`, excluding mutable dynamic state (pose, velocity, sleep, contacts, motors/controls, joint break state, ragdoll mode) so compatible worlds with different poses/velocities remain restorable (including `PhysicsWorldBatch::restoreSnapshots` broadcast reset).

### Non-functional

- **Performance:** `LiveWorldView` cross-boundary call count per tick is `O(1)` across `1`, `100`, and `1,000` moving root entities (verified via `NativeRuntimeBridge.BoundaryCrossings`), eliminating the `O(N)` `atlantis_rt_get_entity_parent` regression; `0 B/tick` steady-state managed allocation preserved across single-world and 32-world batch loops.
- **Memory:** Reusable managed scratch arrays in `Physics3DHost` and `NativeRuntimeBridge`; creation-time `uint64_t` hashes add `<= 8 B` per physics slot with zero per-tick allocation.
- **Portability:** Preserves `Atlantis::Physics` Core-only boundary (zero `<Jolt/...>` or OS headers in `src/physics/include/`); warning-free on Windows MSVC, Linux GCC 13 `-Werror`, and Android `arm64-v8a` Clang 21.
- **Compatibility:** C ABI `v1.34`–`v1.45` frozen; `APSN` v1 blobs cleanly rejected with explicit version error (`v2` required); all existing P0–P5 and legacy C# tests remain green.

## Proposed Design

- **Batch hierarchy query (`runtime_application.cpp`, `runtime_capi.cpp`, `NativeRuntimeBridge.cs`, `GameHost.cs`, `EntityLifecycle.cs`):** Mirror `atlantis_rt_get_entity_states` using `RuntimeApplication::entityLifecycle_` + `scene_->world.getWorldMatrix(parentEntityId)` into a single `AtlantisEntityBindingStateV1[]` output span.
- **ECS binding lifecycle (`Physics3DHost.cs`):** Add `EcsBindingState` (`Unbound`, `PendingObserve`, `BoundLive`) + `EntityRef BoundEntity` on `BodyEntry` and `CharacterEntry`. `BeginTick` queries all occupied `BoundLive`/`PendingObserve` entries in one `GetEntityBindingStates` call, retires stale `BoundLive` entries immediately (flushing body destroys so pre-step queries never hit ghost colliders), and stores per-slot binding state for `StepAndSync` to skip redundant root queries and filter writebacks.
- **Immutable geometry hash (`physics_world.cpp`, `shape_cooking.cpp`, `snapshot_and_digest.{h,cpp}`):** Reuse `detail::Fnv1a64` at creation time on each slot entry and feed those 64-bit digests into `computeTopologyHash()`.

## Architectural Impact

**Yes — introduces an additive C ABI `v1.46` batch entity binding/hierarchy export + `IWorldView` batch contract, formalizes ECS `(EntityGuid, Generation)` retirement semantics in `Physics3DHost`, and bumps `APSN` snapshot `formatVersion` `1 -> 2` with immutable collision-geometry topology hashing (amending [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D2).** Recorded in [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md) (must reach `Accepted` during joint Human Review before implementation begins).

## Alternatives Considered

- **Changing `HeadlessWorldView.SetTransform` to silently ignore missing GUIDs:** Rejected because non-physics tests/tooling rely on `HeadlessWorldView.SetTransform` behavior and ignoring missing GUIDs would neither remove ghost Jolt colliders nor prevent overwriting a respawned same-GUID entity.
- **Caching `parent == nil` forever in `Physics3DHost` without a C ABI batch query:** Rejected because dynamic reparenting, parent deletion, or moving parents would go stale unless paired with a hierarchy version channel; a single `v1.46` batch query solves both `05` (generation) and `07` (parent + parent world matrix) in `O(1)` crossings with zero staleness.
- **Keeping `APSN` `formatVersion = 1` when tightening `topologyHash`:** Rejected in favor of bumping `formatVersion = 2` so any older v1 snapshot produces an unambiguous version-mismatch diagnostic rather than an opaque topology hash failure.

## Testing & Verification Plan

- **T13a — ECS Generation Binding & Retirement (`05 / 05b`, `tests/csharp/Atlantis.Engine.Tests/Physics3DTests.cs`):**
  - Destroy-only (`05b`): `Exists(id)` stays `false` across subsequent ticks; old collider no longer hit by raycast; old-generation `ContactExit`/`TriggerExit` emitted exactly once.
  - Destroy + same-GUID respawn (`05`): respawned generation-2 entity preserves `Y = 50` untouched.
  - Sleeping rigid bodies, `CharacterController3D` (with inner body proxy), and secondary visual wheels / ragdoll limbs retire/filter cleanly on entity destruction; standalone/unseeded physics (`syncTransformToWorld: false` or nil `EntityRef`) remains untouched.
- **T13b — `O(1)` Batched Hierarchy Query & Live Boundary Counter (`07`, `tests/runtime/capi/`, `tests/csharp/`):**
  - Strict C11 layout/linkage checks for `AtlantisEntityBindingStateV1` (`104 B`) & `atlantis_rt_get_entity_binding_states`; live C ABI test covering roots, parented entities, moving parents, reparenting, deleted parents, and generation increments; `project_model` `1.46.` probe.
  - Live `GameHost` boundary-crossing verification comparing `1`, `100`, and `1,000` moving roots (confirming constant `O(1)` `NativeRuntimeBridge.BoundaryCrossings` per tick and `0` `atlantis_rt_get_entity_parent` calls), plus `HeadlessWorldView` batch test and reparent / delete-parent / moving-parent correctness tests.
- **T13c — `APSN` v2 Immutable Geometry Topology Validation (`03`, `tests/physics/physics_p5_tests.cpp`):**
  - Rejects differing box half-extents (`0.5` vs `1.5`), differing shape kind (`Box` vs `Sphere`), differing `localCenter`, differing `scale`, differing cooked `.aphysshape` content, differing character radius/height, and differing joint/vehicle bindings **atomically** without mutating target world.
  - Rejects synthetic `APSN` v1 header with explicit version diagnostic.
  - Accepts worlds with identical geometry/topology but differing poses/velocities (including 24/32-world `PhysicsWorldBatch` broadcast reset).
- **External Review Repro & Multi-Platform:** Re-run `Atlantis_Physics3D_Repro_5b32ec3.zip` (`00`–`08` — verifying `00`–`06` + `08` PASS and documenting `07` Live `O(1)` counter + `CountingView` fallback comparison), full Windows Release/Debug + relocated SDK (`v1.46.0`), Linux x64 WSL2 + CI (`GCC 13 -Werror`, `lavapipe` Fatal-VVL, cross-platform golden), Android `arm64-v8a`, `editor_app`, `csharp: rules`, and performance gate applicability check.

## Risks & Open Questions

- **Live `GameHost` performance gate applicability:** Because R1 touches `src/runtime/src/runtime_application.cpp` and `src/runtime/capi/`, `atlantis_runtime --gate --applies` will select this change; the implementation PR will report exact `--gate --applies` output and host baseline comparability per `AGENTS.md`.
- **Unseeded standalone tests passing synthetic `EntityRef`:** Handled explicitly via the `PendingObserve -> BoundLive` promotion rule so existing standalone tests (`Sliding`, `Stress1000Module`, etc.) never falsely retire synthetic unseeded bodies.
- **Custom `IWorldView` fallback for `07`:** Custom views that do not override `GetEntityBindingStates` fall back to per-entity `TryGetParent` (preserving reparent safety), while `LiveWorldView` and `HeadlessWorldView` execute `O(1)` batched queries with zero `TryGetParent` calls.

## Out of Scope / Future Work

- Cross-geometry pose migration API independent of `APSN` exact rollback snapshots.
- Automatic `IEntityCommandBuffer` / `Physics3DHost` scene-graph reparenting hooks beyond per-tick `GetEntityBindingStates`.
