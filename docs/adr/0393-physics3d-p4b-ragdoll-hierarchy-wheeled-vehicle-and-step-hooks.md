# ADR 0393: Physics3D P4-B Ragdoll Hierarchy, Wheeled Vehicle StepListener & Declarative Wheel Binding

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** slmao
- **Acceptance:** Accepted via joint Spec+ADR+Plan human review ([PR #794](https://github.com/slmao/Atlantis/pull/794))
- **Related Spec:** [Spec 0359](../specs/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md)
- **Related Plan:** [Plan 0359](../plans/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0388](0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md), [ADR 0390](0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

P0–P4A delivered deterministic CPU-only Jolt rigid bodies, shapes, queries, events, scene/Editor tooling, `CharacterVirtual`, and two-body constraints. Implementing P4-B (`JPH::Ragdoll` and `JPH::VehicleConstraint` + `JPH::WheeledVehicleController`) introduces five architectural constraints verified against Jolt `v5.7.0`:

1. **Ragdoll self-collision suppression vs 32-bit `BitmaskGroupFilter`:** `RagdollSettings::DisableParentChildCollisions()` replaces each body's filter with `JPH::GroupFilterTable`, and `RagdollSettings::CreateRagdoll()` overwrites every limb's `CollisionGroup::GroupID` and `UserData`. Using `GroupFilterTable` directly would break [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D1's full 32-bit `(layerBits, collisionMask)` filtering and strip per-limb query metadata.
2. **Vehicle `PhysicsStepListener` ownership & Trigger exclusion:** `JPH::VehicleConstraint` inherits both `Constraint` and `PhysicsStepListener` and holds a raw `Body*` chassis pointer; omitting `RemoveStepListener` before chassis destruction causes dangling pointers, while unfiltered wheel casts would bounce off Trigger sensors (race checkpoints/boost pads) or collide with the chassis.
3. **Entity-Origin wheel space vs lowered chassis COM:** `VehicleConstraint::OnStep()` evaluates `mBody->GetWorldTransform() * WheelSettings::mPosition` in Entity-Origin space (not COM space), allowing P2 `LocalCenter` / `OffsetCenterOfMassShape` chassis COM lowering without shifting authored wheel hardpoints.
4. **Declarative authoring vs variable-length topologies:** 4-wheel vehicles map naturally onto a chassis entity plus child wheel entities in `atlantis.scene_components/1`, whereas arbitrary 10–64 bone ragdolls with per-limb twist/cone/motor descriptors would bloat flat scene JSON.
5. **Sample preservation:** Legacy `examples/csharp/TimedRacing/` (pure-managed `PhysicsWorld.cs`) must retain untouched replays and baselines while P4-B validates real wheeled racing physics and ragdoll collapse.

## Decision

1. **D1 — Native `JPH::Ragdoll` (`RagdollHandle`), `BitmaskGroupFilter` + `disabledBodyPairs_` Suppression & Limb Query Metadata:**
   - Own `JPH::Ref<JPH::Ragdoll>` under generation-validated `RagdollHandle { worldId, slot, generation }` (`1..64` topologically ordered parts, `SwingTwist`/`Hinge`/`Fixed` parent joints, `Stabilize()` default ON, `CalculateConstraintPriorities()`).
   - Never call `RagdollSettings::DisableParentChildCollisions()`; instead restore Atlantis's `BitmaskGroupFilter` + 32-bit `(layerBits, collisionMask)` on each limb body immediately after `CreateRagdoll()` (before `AddToPhysicsSystem`) and register parent-child (plus optional all-self) body pairs in P4-A's ref-counted `disabledBodyPairs_` checked inside `P1ContactListener::OnContactValidate`.
   - Register each limb's `EntityRef`/`TagId`/`ColliderId` in the world's `BodyID` metadata lookup so P1 `Raycast`/`Overlap`/`ShapeCast` hit limbs cleanly, while locking limb lifetimes atomically to `destroyRagdoll()`.
   - Support 4 explicit runtime modes (`Disabled`, `Kinematic`, `Powered`, `Dynamic`), `SetPose` (+ `ResetWarmStart`), `DriveToPoseUsingKinematics`, `DriveToPoseUsingMotors`, `AddImpulse` (per-part or whole ragdoll), and index-ordered pose readback.

2. **D2 — Native `JPH::VehicleConstraint` (`VehicleHandle`), `PhysicsStepListener` Lifecycle, Trigger-Safe `VehicleWheelBodyFilter` & Auto-Detachment:**
   - Own `JPH::Ref<JPH::VehicleConstraint>` + `JPH::WheeledVehicleController` under generation-validated `VehicleHandle { worldId, slot, generation }` attached to a live `Dynamic` chassis `BodyHandle` (`1..16` wheels, up to 4 differentials, up to 4 anti-roll bars, `Ray`/`CastSphere`/`CastCylinder` testers).
   - Register both `AddConstraint` and `AddStepListener` on creation; always invoke `RemoveStepListener` + `RemoveConstraint` on `destroyVehicle()`, automatically inside `detachVehiclesForBody` **before** `BodyInterface::DestroyBody(chassis)`, and before body teardown in `~Impl()`.
   - Attach a dedicated `VehicleWheelBodyFilter` to every `VehicleCollisionTester` that rejects the chassis `BodyID`, rejects Trigger sensors, and enforces the vehicle's 32-bit `wheelCollisionMask`.
   - Extend `DebugDrawOptions::flags` additively with `DebugFlagVehicles = 1u << 5` for pure-CPU wheel/suspension/contact wireframes.

3. **D3 — Additive Standalone C ABI `v1.43` (10 Exports, Frozen `v1.34`–`v1.42`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `43u` (or next free additive minor `1.N`) with 12 fixed-size C11 structs (zero implicit padding) and 10 standalone zero-GPU exports (`atlantis_physics_ragdoll_{create,destroy,set_control,add_impulse,read_poses}` and `atlantis_physics_vehicle_{create,destroy,set_controls,read_states,read_wheel_states}` — 34 `atlantis_physics_*` exports total).

4. **D4 — Built-In `VehicleChassis3D` (`84 B`) + Child `VehicleWheel3D` (`72 B`), Programmatic `Ragdoll` + `Ragdoll3DPresets` & Zero-Jolt Editor Wireframes:**
   - Register flat C11 `VehicleChassis3D` (`84 B`) and `VehicleWheel3D` (`72 B`) in `BuiltInComponents` (`atlantis.scene_components/1`, 14 → 16 built-ins); `Physics3DSceneSync` Pass 2 pairs each `VehicleChassis3D` dynamic body with its child `VehicleWheel3D` entities (`PHYS501`/`PHYS502` + transactional rollback) and `Physics3DHost.StepAndSync` updates visual wheel entities and ragdoll limb entities automatically (`0 B/tick` steady-state managed allocation).
   - Keep `Ragdoll` creation programmatic via `IPhysics3DView.CreateRagdoll` + `Ragdoll3DPresets.CreateHumanoid(...)`.
   - Register `VehicleChassis3D` & `VehicleWheel3D` in zero-Jolt `GameplaySchemaInspectorModel` / `GameplayComponentsDocument` and draw tire circles, suspension travel struts, and steer arrows in `PhysicsColliderOverlay`.

5. **D5 — Standalone `examples/csharp/TimedRacingPhysics3D/` Vehicle & Ragdoll Showcase:**
   - Ship `examples/csharp/TimedRacingPhysics3D/` adapting `TimedRacing`'s 4-gate circuit onto `VehicleChassis3D` + 4 `VehicleWheel3D` entities alongside a `Powered -> Dynamic` humanoid `Ragdoll` crash dummy with deterministic replay, leaving legacy `TimedRacing` and P0–P4A samples 100% untouched.

## Consequences

### Positive

- Unifies ragdoll self-collision suppression with P4-A's `disabledBodyPairs_` so full 32-bit layer masks and per-limb spatial queries work seamlessly across the entire physics stack.
- Eliminates dangling `PhysicsStepListener` / chassis `Body*` crashes and prevents wheel-vs-trigger launch bugs in circuit racing.
- Enables declarative Editor authoring and live visual wheel sync for vehicles while keeping ragdoll authoring ergonomic via typed C# descriptors and presets, with zero edits to `RuntimeApplication`, `AnimationHost`, shaders, RHI, or NuGet packages.

### Negative / Trade-offs

- Ragdoll limb trees are not editable as a single flat Inspector component in P4-B (programmatic builder/presets only; a dedicated skeletal ragdoll asset format can layer on top later).
- Vehicle wheel/engine tuning via `VehicleChassis3D`/`VehicleWheel3D` covers standard wheeled cars (FWD/RWD/AWD); custom torque curves or 5+ gear ratios remain available through programmatic `Vehicle3DCreateDesc`.

## Alternatives Considered

- **Use `RagdollSettings::DisableParentChildCollisions()` (`GroupFilterTable`):** Rejected — overrides `BitmaskGroupFilter` and breaks 32-bit layer/mask compatibility with queries and triggers.
- **Simulate vehicles using 4 P4-A `SixDOF` + `Hinge` wheel rigid bodies instead of `JPH::VehicleConstraint`:** Rejected — rigid wheel colliders snag on triangle seams, lack slip-ratio/slip-angle tire friction models, and require far more solver iterations at racing speeds.
- **Modify `examples/csharp/TimedRacing/` in place:** Rejected — violates T9 preservation of legacy `PhysicsWorld.cs` replays and baselines.
- **Expose only programmatic vehicles with zero scene components/Editor overlay:** Rejected — declarative `VehicleChassis3D` + child `VehicleWheel3D` fits Atlantis's existing parent-child scene sync (P2) and makes suspension/wheel alignment inspectable directly in the zero-Jolt Editor viewport.
