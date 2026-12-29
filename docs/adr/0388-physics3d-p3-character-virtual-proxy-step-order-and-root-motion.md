# ADR 0388: Physics3D P3 `CharacterVirtual` Inner Proxy, Step Ordering & Root-Motion Feedback

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** slmao
- **Acceptance:** Accepted by human review in [PR #783](https://github.com/slmao/Atlantis/pull/783) (2026-12-29); D3 additive C ABI minor assigned to `v1.39` after [PR #785](https://github.com/slmao/Atlantis/pull/785) claimed `v1.38` on `main`.
- **Related Spec:** [Spec 0354](../specs/0354-physics3d-p3-character-controller.md)
- **Related Plan:** [Plan 0354](../plans/0354-physics3d-p3-character-controller.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0262](0262-builtin-scene-physics-components-and-transform-sync.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), and [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) delivered deterministic CPU-only Jolt rigid bodies, complex shapes, offline cooking, and zero-Jolt Editor tooling. Adding P3 character locomotion (`JPH::CharacterVirtual`) introduces five architectural decisions:

1. **Query & CCD visibility of virtual characters:** `JPH::CharacterVirtual` is not inserted into `PhysicsSystem`'s broadphase, so standard `Raycast`/`Overlap`/`ShapeCast` queries and fast `LinearCast` projectiles miss it unless a proxy or separate query path exists.
2. **Step sequencing with kinematic platforms & dynamic boxes:** Moving platforms must have their current-tick velocity applied before characters sample `GetGroundVelocity()`, and dynamic boxes pushed by characters should integrate within the same fixed tick.
3. **Deduplicating `CharacterContactListener` vs `ContactListener` / Trigger overlaps:** Enabling an inner rigid body creates both `CharacterVirtual` contacts and `PhysicsSystem` broadphase overlaps; without canonical deduplication, crystals/hazards would emit duplicate `TriggerEnter`/`TriggerExit` events.
4. **Root Motion & Animation coupling without violating module boundaries:** `Atlantis::Physics` is Core-only and must not know about `AnimationHost`, while gameplay animations must read collision-resolved movement rather than raw input.
5. **Preserving legacy `RuinsAdventure`:** Legacy `RuinsAdventure` drives its own pure-managed `PhysicsWorld`/`CharacterController` with committed replays and baselines that must remain untouched (T9).

## Decision

1. **D1 — Feet-Anchored `JPH::CharacterVirtual` with Deterministic Inner Rigid-Body Proxy:**
   - Represent every P3 character as a feet-anchored `RotatedTranslatedShape(0, halfHeight + radius, 0, CapsuleShape)` with `mSupportingVolume = Plane(+Y, -radius)` so `Position` matches both Jolt's convention and legacy `CharacterController.Position`.
   - Enable Jolt's native `CharacterVirtualSettings::mInnerBodyShape` (`mInnerBodyLayer = kMoving`, `CollisionGroup` carrying full 32-bit `(layerBits, collisionMask)`, `EntityRef`, `TagId`, `ColliderId`) by default so existing P1 `Raycast`/`Overlap`/`ShapeCast` queries and `LinearCast` CCD hit characters natively with zero extra query APIs.
   - Exclude each character's own `mInnerBodyID` during its `ExtendedUpdate`, skip inner-proxy slots in `readChanges()` and solid-body `extractDebugSegments()` (drawing the character capsule once), and register active characters with `JPH::CharacterVsCharacterCollisionSimple` in deterministic ID order.

2. **D2 — Deterministic 4-Stage `PhysicsWorld::step()` Pipeline & Unified Trigger Deduplication:**
   - Execute each fixed tick in four strict stages inside `PhysicsWorld::step(fixedDt, tickIndex)`:
     1. Apply deferred `MoveKinematic` targets and single-step `AddForce` accumulations.
     2. Update enabled `CharacterVirtual` instances in ascending slot order (`UpdateGroundVelocity` -> coyote/jump-buffer & velocity composition -> `ExtendedUpdate` -> record `actualDisplacement` & `CharacterState`).
     3. Run `PhysicsSystem::Update(fixedDt, 1, ...)`.
     4. Reconcile solid contacts (`ContactListener` + `CharacterContactListener`) and authoritative end-of-step triggers (`CharacterContactListener` sensor contacts unioned with end-of-step `CollideShape` trigger overlaps) through one `ContactReconciler` keyed by canonical `(entityPair, colliderPair)` with Exit-before-Enter ordering.
   - Implement `teleportCharacter` as an immediate pose update + `RefreshContacts` (clearing stale ground/platform velocity and optional timers) so hazard respawns never carry residual momentum or stale platform references.

3. **D3 — Additive Standalone C ABI `v1.38`:**
   - Freeze all `v1.34`–`v1.37` structs and exports; bump `ATLANTIS_CAPI_VERSION_MINOR` to `38u` (or next free minor `1.N`) with 5 standalone zero-GPU physics exports (`atlantis_physics_character_create`, `atlantis_physics_character_destroy`, `atlantis_physics_character_set_controls`, `atlantis_physics_character_teleport`, `atlantis_physics_character_read_states`) and fixed-size C11 structs (zero `AtlantisRuntime*` or Vulkan changes).

4. **D4 — Flat `CharacterController3D` (`72 B`) Component, Zero-Jolt Editor Wireframe & Root-Motion Feedback:**
   - Register flat C11 `CharacterController3D` (`72 B`, 18 × 4 B fields, zero padding) in `BuiltInComponents` (`atlantis.scene_components/1`, 11 built-ins total) and `GameplaySchemaInspectorModel`, with pure-managed feet-anchored capsule wireframes in `PhysicsColliderOverlay` (zero Jolt in Editor) and `SyncFromScene` conflict validation (`PHYS301` if combined with `Rigidbody3D`, `PHYS302` for invalid capsule dimensions/scale).
   - Keep Root Motion decoupled across modules: gameplay submits optional per-tick `CharacterRootMotionDelta` into `SetCharacterInput`, Jolt resolves collisions/slopes/stairs inside `ExtendedUpdate`, and `TryGetCharacterLocomotionFeedback` / `CharacterAnimationBridge.ApplyLocomotionFeedback` feeds collision-resolved `ActualDisplacement` / `PlanarSpeed` / `IsGrounded` back into `AnimatorHost` (zero changes to native `AnimationHost` or `.aanim`).

5. **D5 — Standalone `RuinsAdventurePhysics3D` Migration Sample:**
   - Ship `examples/csharp/RuinsAdventurePhysics3D/` as an independent, self-contained P3 migration project with its own scene, `.components.json`, and deterministic replay (`ruins_p3_clear_and_respawn.atlantis-replay.jsonl`), leaving `examples/csharp/RuinsAdventure/` and all legacy replays/baselines 100% untouched.

## Consequences

### Positive

- Existing P1 `Raycast`, `Overlap`, `ShapeCast`, `LinearCast` CCD, `IEventBus` triggers, `atlantis.scene_components/1`, `Atlantis.ComponentsCli`, and zero-Jolt Editor wireframes work seamlessly with 3D characters without duplicating query/event APIs.
- Moving platforms carry characters with exact same-tick velocity inheritance and zero 1-tick lag; dynamic crates react immediately when pushed.
- Single canonical `(entityPair, colliderPair)` reconciliation eliminates duplicate Trigger/Contact events between `CharacterVirtual` and its inner rigid body.
- Zero changes to `src/runtime/src/runtime_application.*`, `AnimationHost`, shaders, RHI, or NuGet packages.

### Negative / Trade-offs

- Each active character with `EnableInnerBody = true` occupies one body slot in `PhysicsSystem`'s `maxBodies` budget (documented and pre-checked on creation).
- Dynamic stance/crouch shape switching (`CharacterVirtual::SetShape`) is deferred from P3 to keep the first character ABI surface minimal; projects needing crouch can add an additive follow-up export later.

## Alternatives Considered

- **Use `JPH::Character` (dynamic rigid-body character) instead of `JPH::CharacterVirtual`:** Rejected — less deterministic control over stair walking, stick-to-floor, slope clamping, and platform velocity inheritance; Jolt recommends `CharacterVirtual` for player/AI locomotion.
- **Omit inner rigid body and add bespoke `raycastCharacters` / `overlapCharacters` APIs:** Rejected — forces every gameplay raycast/AI sightline/projectile to query two separate systems and merge/re-sort hits manually, and leaves `LinearCast` CCD blind to characters.
- **Migrate `examples/csharp/RuinsAdventure/` in place:** Rejected — breaks T9 legacy preservation and invalidates committed `RuinsAdventure` replays and baselines.
- **Coupling `Atlantis::Physics` directly to `AnimationHost` for Root Motion:** Rejected — violates Core-only module boundary (`tests/physics/module_boundary_tests.cpp`).
