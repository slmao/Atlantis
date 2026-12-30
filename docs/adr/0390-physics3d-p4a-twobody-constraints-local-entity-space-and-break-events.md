# ADR 0390: Physics3D P4-A Two-Body Constraints, Entity-Local Space, Pair Suppression & Break Events

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** slmao
- **Acceptance:** Accepted and merged in [PR #789](https://github.com/slmao/Atlantis/pull/789) (2026-12-30); D3 additive C ABI minor realized as `v1.42` after PR #791/#792 claimed `v1.40`/`v1.41`
- **Related Spec:** [Spec 0356](../specs/0356-physics3d-p4a-joints-and-constraints.md)
- **Related Plan:** [Plan 0356](../plans/0356-physics3d-p4a-joints-and-constraints.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0388](0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

P0–P3 delivered deterministic CPU-only Jolt rigid bodies, shapes, queries, events, scene binding, and `CharacterVirtual`. Introducing P4-A two-body constraints (`Fixed`, `Hinge`, `Distance`, `SixDOF`) exposes five architectural choices:

1. **Body ownership & Entity-Origin vs COM anchor space:** `JPH::TwoBodyConstraint` holds raw `Body*` pointers (destroying a body while attached to a constraint causes UB) and `EConstraintSpace::LocalToBodyCOM` anchors relative to Center of Mass rather than P2 Entity Origin (`LocalCenter != 0`).
2. **Disabling collision between connected bodies without sacrificing 32-bit layer masks:** [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D1 stores full 32-bit `(layerBits, collisionMask)` inside `JPH::CollisionGroup` via `BitmaskGroupFilter`; replacing it with `JPH::GroupFilterTable` would break arbitrary 32-bit gameplay layer masks.
3. **Breakable joint detection & event plumbing:** Jolt exposes per-step Lagrange multiplier impulses (`GetTotalLambda*`) rather than built-in break callbacks; `AtlantisPhysicsEventV1` (`136 B`, `v1.35`) is binary-frozen.
4. **Scene component surface vs runtime flexibility:** `Fixed`, `Hinge`, and `Distance` joints have compact flat C11 layouts suitable for Inspector editing, whereas `SixDOF` requires 30+ per-axis limit/spring/friction/motor fields.
5. **Sample isolation:** Task plan requires validating a hinged door before P4-B ragdolls/vehicles while keeping P0–P3 and legacy samples completely untouched.

## Decision

1. **D1 — Generation-Validated `JointHandle`, `Body::sFixedToWorld` Anchoring, `LocalToEntity` COM Compensation & Auto-Detachment:**
   - Manage `Fixed`, `Hinge`, `Distance`, and `SixDOF` constraints in `PhysicsWorld` via `JointHandle { worldId, slot, generation }` owning `JPH::Ref<JPH::TwoBodyConstraint>` with monotonic deterministic `mConstraintPriority`.
   - Define `bodyA` as parent/anchor (zero handle → `JPH::Body::sFixedToWorld`) and `bodyB` as child/constrained body, requiring at least one `Dynamic` body and `bodyA != bodyB`.
   - Support `JointSpace::LocalToEntity` by subtracting each body's `Shape::GetCenterOfMass()` when populating Jolt's `EConstraintSpace::LocalToBodyCOM` (plus `JointSpace::WorldSpace` for runtime world pivots).
   - Auto-detach and remove any live constraints referencing a body **before** `BodyInterface::DestroyBody`, invalidating their handles cleanly.

2. **D2 — Ref-Counted `OnContactValidate` Connected-Pair Suppression & Deterministic Post-Step Break Evaluation:**
   - Keep `BitmaskGroupFilter` 100% intact for 32-bit `(layerBits, collisionMask)` filtering; implement `DisableConnectedCollision` via a ref-counted per-world `disabledBodyPairs_` map (keyed by sorted canonical Jolt `BodyID` pair) queried inside `P1ContactListener::OnContactValidate` (`ValidateResult::RejectAllContactsForThisBodyPair`).
   - Evaluate break thresholds (`breakForce > 0`, `breakTorque > 0`) inside `PhysicsWorld::step()` immediately after Stage 3 (`PhysicsSystem::Update`) in ascending slot order using Jolt's `GetTotalLambdaPosition()` / `GetTotalLambdaRotation()` impulses divided by `fixedDt`. Breaking disables the Jolt constraint, decrements `disabledBodyPairs_` (restoring collisions), wakes both bodies, and sets `JointStateFlags::Broken | JointStateFlags::JustBroke` (`JustBroke` cleared on the next `step()`).

3. **D3 — Additive Standalone C ABI `v1.40` (4 Exports, Frozen `v1.34`–`v1.39`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `40u` (or next free minor `1.N`) with 4 fixed-size C11 structs (`AtlantisPhysicsJointHandle` `16 B`, `CreateDescV1` `256 B`, `ControlV1` `112 B`, `StateV1` `128 B`) and 4 standalone zero-GPU exports (`atlantis_physics_joint_{create,destroy,set_controls,read_states}` — 24 `atlantis_physics_*` exports total).
   - Carry `JustBroke`, `AppliedForce`, `AppliedTorque`, and `EntityA`/`EntityB` inside `AtlantisPhysicsJointStateV1` so `Physics3DHost` emits `PhysicsJointBrokenEvent` onto `IEventBus` during its existing `0 B/tick` post-step readback without modifying frozen `AtlantisPhysicsEventV1` or adding a fifth export.

4. **D4 — Flat Scene Components (`FixedJoint3D`, `HingeJoint3D`, `DistanceJoint3D`), Two-Pass `SyncFromScene` & Zero-Jolt Editor:**
   - Register flat C11 `FixedJoint3D` (`56 B`), `HingeJoint3D` (`112 B`), and `DistanceJoint3D` (`68 B`) in `BuiltInComponents` (`atlantis.scene_components/1`, 11 → 14 built-ins), using existing `EntityGuid` field support for `ConnectedEntity` (empty = static world anchor). Keep `SixDOF` programmatic via `IPhysics3DView.CreateJoint(Joint3DCreateDesc.CreateSixDof(...))` to avoid bloating scene JSON/Inspector with 30+ flat fields.
   - Upgrade `Physics3DSceneSync` to two-pass transactional binding (Pass 1 bodies/characters → Pass 2 joints) with `PHYS401`/`PHYS402` diagnostics and full rollback.
   - Register all 3 scene joint schemas in `GameplaySchemaInspectorModel` and draw anchor/connector/hinge-axis/limit-arc wireframes in pure-managed `PhysicsColliderOverlay` (zero Jolt in Editor).

5. **D5 — Standalone `PhysicsJointsPlayground` Showcase Sample:**
   - Ship `examples/csharp/PhysicsJointsPlayground/` exercising a character-pushable + motorized `HingeJoint3D` door, breakable `FixedJoint3D` latch, `DistanceJoint3D` spring pendulum, and runtime `SixDOF` bridge gate with recorded deterministic replay, leaving all P0–P3 and legacy samples untouched.

## Consequences

### Positive

- Preserves full 32-bit `(layerBits, collisionMask)` filtering while cleanly supporting multiple joints per body pair and immediate collision restoration on break/destroy.
- Eliminates dangling `Body*` crashes on runtime entity/body destruction and keeps joint pivots aligned with P2 `LocalCenter` entity origins.
- Keeps the C ABI surface minimal (4 exports, zero changes to frozen structs, zero changes to `RuntimeApplication`, shaders, RHI, or NuGet packages) and directly unlocks P4-B ragdolls and vehicles.

### Negative / Trade-offs

- `OnContactValidate` performs an `O(1)` lookup on `disabledBodyPairs_` only when at least one active joint disables pair collision (empty-map fast path costs one branch).
- `SixDOF` constraints cannot be edited as a single flat Inspector component in P4-A; projects construct them via `IPhysics3DView.CreateJoint` (or a future typed preset component in P4-B).

## Alternatives Considered

- **Replace `BitmaskGroupFilter` with `JPH::GroupFilterTable` for connected-body collision suppression:** Rejected — `GroupFilterTable` consumes `(GroupID, SubGroupID)` slots and breaks [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D1's full 32-bit bidirectional gameplay layer masks.
- **Require callers to pass Body-COM-relative anchors (`LocalToBodyCOM`) directly:** Rejected — forces gameplay/scene authors to manually query and subtract `LocalCenter` / asymmetric compound COM offsets whenever a collider changes.
- **Add a separate `atlantis_physics_joint_read_broken_events` export or extend `AtlantisPhysicsEventV1`:** Rejected — mutating `AtlantisPhysicsEventV1` breaks frozen `v1.35` ABI, while piggybacking `JustBroke` onto `AtlantisPhysicsJointStateV1` avoids a redundant boundary crossing.
- **Bundle P4-B Ragdoll & VehicleConstraint into the same Spec:** Rejected — per the phased roadmap ("先做铰链门，再做布娃娃和 TimedRacing 车辆试验"), landing P4-A joints first keeps review, ABI, and verification tightly scoped.
