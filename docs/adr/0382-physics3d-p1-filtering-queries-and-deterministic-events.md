# ADR 0382: Physics3D P1 32-Bit Filtering, Additive C ABI v1.35 & Deterministic Event Reconciliation

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-28, merged [PR #774](https://github.com/slmao/Atlantis/pull/774))
- **Related Spec:** [Spec 0348](../specs/0348-physics3d-p1-gameplay-core.md)
- **Related Plan:** [Plan 0348](../plans/0348-physics3d-p1-gameplay-core.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0270](0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) established the Core-only `Atlantis::Physics` module, standalone C ABI `v1.34`, and unified fixed-step driver for P0 (Static/Dynamic Boxes and impulses). Advancing to P1 gameplay capabilities (Kinematic bodies, Sphere/Capsule, full 32-bit layer/mask filtering, batched spatial queries, `LinearCast` CCD, and Contact/Trigger events) exposes five architectural tensions:

1. **Mask width vs Jolt `ObjectLayer`:** Atlantis gameplay uses full 32-bit layer bitmasks (`PhysicsLayers`, `uint32_t`), whereas Jolt's `ObjectLayer` is a `uint16_t` index into a broadphase/pair table.
2. **Binary compatibility:** P0 shipped C ABI `v1.34` (`AtlantisPhysicsCommandV1` = 168 B); extending commands, queries, and events must not break `v1.34` callers or force `fixedDt` guesswork at command-queue time for `MoveKinematic`.
3. **Jolt listener and sensor semantics:** Jolt `ContactListener` callbacks run inside `PhysicsSystem::Update` under body locks, `OnContactRemoved` can reference already-removed/destroyed `BodyID`s, multi-subshape pairs emit per-subshape removals, and sleeping bodies inside Static sensors stop generating contact wakeups (so sensor `OnContactRemoved` cannot be treated directly as trigger exit).
4. **Managed `IEventBus` contract ([ADR 0270](0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md)):** `IEventBus` accepts only `unmanaged` structs (zero `string` references, `0 B/tick` steady-state allocation), incompatible with legacy string-tagged `TriggerEvent`.
5. **P1 vs P2 scope boundary:** Gameplay code needs clean value structs (`Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D`, `PhysicsMaterial3D`) in P1 without prematurely pulling P2's `atlantis.scene_components/1` JSON schema, `Atlantis.ComponentsCli`, and Editor Inspector work into P1.

## Decision

1. **D1 — 3-ObjectLayer BroadPhase Split + Full 32-Bit Bidirectional Filtering via `JPH::CollisionGroup`:**
   - Partition Jolt ObjectLayers into 3 explicit lanes mapped onto 2 BroadPhaseLayers: `StaticSolid (0) -> NON_MOVING (0)`, `Moving (1) -> MOVING (1)` (Dynamic, Kinematic, and moving sensors), and `StaticSensor (2) -> NON_MOVING (0)` (collides with `Moving` only).
   - Store each body's full 32-bit `layerBits` in `JPH::CollisionGroup::GroupID` and full 32-bit `collisionMask` in `JPH::CollisionGroup::SubGroupID` paired with one shared immutable `BitmaskGroupFilter : public JPH::GroupFilter` enforcing `(a.layerBits & b.collisionMask) != 0 && (b.layerBits & a.collisionMask) != 0` symmetrically across narrowphase and `LinearCast` CCD with zero bit truncation.
   - Enforce independent 32-bit `queryLayerMask`, `includeTriggers`, `ignoreBody`, and `ignoreEntity` inside a custom `QueryBodyFilter` for `Raycast`, `Overlap`, and `ShapeCast`.

2. **D2 — Additive C ABI `v1.35` with Frozen `v1.34` & Deferred `MoveKinematic`:**
   - Freeze all `v1.34` structs and 7 `atlantis_physics_*` exports unchanged; add `AtlantisPhysicsCommandV2` (184 B), `AtlantisPhysicsQueryV1` (120 B), `AtlantisPhysicsQueryHitV1` (88 B), `AtlantisPhysicsQueryRangeV1` (8 B), `AtlantisPhysicsEventV1` (136 B), and 3 additive exports (`atlantis_physics_apply_commands_v2`, `atlantis_physics_query_batch`, `atlantis_physics_read_events`) under C ABI `v1.35` (or next available additive minor `1.N` if an earlier parallel PR claims `v1.35`).
   - Queue `MoveKinematic(targetPos, targetRot)` in `apply_commands_v2` and invoke `JPH::BodyInterface::MoveKinematic(..., fixedDt)` inside `step(fixedDt)` so kinematic velocity always matches the step's exact `fixedDt`. `AddForce` applies for exactly one fixed step and clears after `step()`.
   - Keep `query_batch` and `read_events` strictly caller-buffered with non-resimulating `BufferTooSmall` + `out_required` reread semantics.

3. **D3 — Non-Reentrant Native `ContactListener`, Multi-SubShape Deduplication & End-of-Step Trigger Overlap Diffing:**
   - Native `P1ContactListener` records POD contact snapshots only during `PhysicsSystem::Update` — never invoking C#, calling `BodyInterface`, or mutating world state.
   - Retain `JPH::BodyID -> CachedBodyIdentity` (`BodyHandle`, `EntityRef`, `tagId`, `colliderId`, `isTrigger`) through end-of-step event reconciliation so destroyed or disabled bodies still emit accurate old-generation `Exit` events before their identity mapping is purged.
   - Track solid contacts per canonical `(bodyA, subShapeA, bodyB, subShapeB)` and aggregate per canonical body pair (`key(A) < key(B)`) so `ContactEnter`/`ContactStay`/`ContactExit` fire once per pair and partial sub-shape loss never emits spurious `ContactExit`.
   - Compute authoritative Trigger `Enter`/`Stay`/`Exit` by diffing the end-of-step overlap set `currTriggerPairs` (queried per live enabled trigger body against bidirectional 32-bit masks, covering awake, sleeping, stationary, kinematic, and teleported bodies) against `prevTriggerPairs`. Fast one-shot thin-trigger sweeps remain explicit caller `ShapeCast`/`Raycast(includeTriggers: true)` queries.
   - Sort finalized per-step events strictly by phase order `ContactExit -> TriggerExit -> ContactEnter -> TriggerEnter -> ContactStay -> TriggerStay`, then deterministic `(entityA, bodyA, colliderA, entityB, bodyB, colliderB)` keys — guaranteeing same-GUID destroy+respawn emits old-generation `Exit` strictly before new-generation `Enter`.

4. **D4 — Pure-Unmanaged `IEventBus` Events Coexisting with Legacy `TriggerEvent`:**
   - Publish `PhysicsContactEvent` and `PhysicsTriggerEvent` (pure `unmanaged` structs carrying `Physics3DBodyHandle`, `EntityRef`, numeric `TagId`/`ColliderId`, and contact geometry) onto `IGameContext.Events` immediately after `Physics3D.Step` (visible in `FixedPostPhysics` / `OnPostPhysics`, cleared by `Events.AdvanceTick()` next tick) with `0 B/tick` steady-state managed allocation.
   - Leave legacy string-tagged `TriggerEvent` and managed `PhysicsWorld` untouched.

5. **D5 — Pure-Managed C11-Blittable P1 Value Components Decoupled from P2 Scene/Editor Wiring:**
   - Define `PhysicsMaterial3D`, `Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, and `CapsuleCollider3D` as `[StructLayout(LayoutKind.Sequential)]` unmanaged structs in `Atlantis.Engine` (collider without `Rigidbody3D` maps to `Static`) with helper builders on `IPhysics3DView`.
   - Defer `atlantis.scene_components/1` JSON schema binding, `Atlantis.ComponentsCli` allow-list/generator registration, Editor Inspector authoring, and debug wireframes to P2.

## Consequences

### Positive

- Preserves full 32-bit gameplay layer/mask semantics in both simulation and spatial queries without modifying Jolt or truncating masks.
- Eliminates sleeping-sensor missed exits, multi-subshape duplicate/spurious exits, destroyed-body dangling IDs, and cross-language re-entrancy deadlocks.
- Guarantees deterministic tie-breaking for equidistant queries and Exit-before-Enter ordering across Live Vulkan and zero-GPU `ReplayRunner`.
- Maintains 100% binary compatibility with C ABI `v1.34`, P0 `PhysicsPlayground`, and all legacy samples.

### Negative / Trade-offs

- Authoritative end-of-step trigger overlap diffing runs one Jolt `CollideShape` query per live enabled trigger body each step (fast under broadphase AABB culling for typical P1 scenes; worlds with thousands of triggers may warrant broadphase-dirty caching in a future optimization).
- Introduces `AtlantisPhysicsCommandV2` alongside frozen `AtlantisPhysicsCommandV1` (minor translation code in `physics_capi.cpp`, avoiding ABI breakage).
- P1 components are usable programmatically in C# (`IPhysics3DView`) before scene-file authoring arrives in P2.

## Alternatives Considered

- **Truncate gameplay layers to 16-bit Jolt `ObjectLayer`:** Rejected — loses upper 16 mask bits and forces dynamic pair-filter rebuilds.
- **Trust Jolt sensor `OnContactRemoved` for Trigger Exit:** Rejected — breaks when bodies sleep inside static triggers or when sensors are disabled/destroyed.
- **Call managed delegates from `ContactListener`:** Rejected — violates lock safety, incurs per-contact P/Invoke overhead, and risks nondeterministic callback order.
- **Extend `AtlantisPhysicsCommandV1` in place:** Rejected — breaks binary compatibility with C ABI `v1.34`.
- **Bundle `atlantis.scene_components/1` and Editor Inspector into P1:** Rejected — balloons P1 scope across `Atlantis.ComponentsCli`, `Atlantis.Editor`, and RenderGraph before P1 simulation/query/event semantics are verified.
