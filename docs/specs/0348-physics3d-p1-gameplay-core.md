# Spec 0348: 3D Physics Gameplay Core (P1 — Kinematic, Shapes, Filtering, Queries, CCD & Events)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-28
- **Related Plan(s):** [Plan 0348](../plans/0348-physics3d-p1-gameplay-core.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-28, [PR #774](https://github.com/slmao/Atlantis/pull/774) merged)
- **Related ADR(s):** [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md) and [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Extends Atlantis's Jolt `v5.7.0` 3D physics vertical slice ([Spec 0344](0344-physics3d-jolt-p0-foundation.md)) from P0 boxes/impulses into the **P1 gameplay core**: `Kinematic` rigid bodies (`MoveKinematic`), `Sphere` and `Capsule` shapes, `PhysicsMaterial3D` and gravity scaling, explicit 32-bit `(layerBits, collisionMask)` bidirectional filtering, opt-in `LinearCast` CCD, batched deterministic spatial queries (`Raycast`, `Overlap`, `ShapeCast`), and deterministic Contact & Trigger lifecycle events published to `IGameContext.Events` (`IEventBus`) over additive **C ABI `v1.35`** (zero breaks to `v1.34` or legacy managed `PhysicsWorld`).

## Motivation / Problem Statement

P0 ([PR #773](https://github.com/slmao/Atlantis/pull/773)) ships Static/Dynamic unit-scale Boxes, single impulses, and Live vs zero-GPU replay parity, which suffices for stacking demos (`PhysicsPlayground`) but cannot yet drive real 3D gameplay:

- No `Kinematic` motion type or `MoveKinematic` for moving platforms, doors, or box pushers.
- No `Sphere` or `Capsule` shapes, per-body gravity scaling, continuous force application, or explicit velocity setters.
- Fixed 2-layer P0 filtering (`NON_MOVING` / `MOVING`) cannot separate gameplay layers (World, Player, Projectile, Trigger, Hazard) or query masks.
- No `Raycast`, `Overlap`, or `ShapeCast` queries across Jolt bodies.
- No `LinearCast` CCD to stop fast projectiles tunneling through thin static walls.
- No deterministic Contact (`Enter`/`Stay`/`Exit`) or Trigger (`Enter`/`Stay`/`Exit`) event pipeline bridged to `IEventBus`.

## Goals

- Support `Kinematic` rigid bodies (`MoveKinematic`), `Sphere` and `Capsule` colliders, rotated `Box` colliders, `PhysicsMaterial3D` properties, `gravityFactor`, `AddForce` (one fixed step), `SetVelocity`, and per-body `Discrete` / `LinearCast` CCD.
- Enforce full, non-truncated 32-bit bidirectional `(layerBits, collisionMask)` collision filtering plus independent 32-bit query masks and body/entity ignore filters.
- Provide caller-buffered, zero-steady-state-allocation batched spatial queries (`Raycast`, `Overlap`, `ShapeCast`) with deterministic distance and tie-break ordering.
- Reconcile solid contacts (canonical multi-subshape deduplication, no C# callbacks) and triggers (authoritative end-of-step overlap set diff covering sleeping/stationary bodies), publishing pure-unmanaged `PhysicsContactEvent` and `PhysicsTriggerEvent` onto `IGameContext.Events` in deterministic Exit-before-Enter order.
- Expose P1 purely additively via **C ABI `v1.35`** (preserving all `v1.34` structs/exports verbatim) and pure-managed C11-blittable value components (`PhysicsMaterial3D`, `Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D`) in `Atlantis.Engine`.
- Preserve 100% compatibility with P0 (`PhysicsPlayground` 600-tick replay, T1–T5) and all legacy managed `PhysicsWorld` samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`).

## Non-Goals

- P2 scene serialization (`atlantis.scene_components/1` schema binding, `Atlantis.ComponentsCli` generator/allow-list wiring, Editor Inspector UI, debug wireframe rendering, ConvexHull / Static TriangleMesh / HeightField / offline shape cooking cache, non-unit body scale or local collider center offsets).
- P3 `CharacterVirtual` controller, slope/stair locomotion, or `RuinsAdventure` migration.
- P4 joints/constraints, ragdolls, or vehicles.
- P5 multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, or state snapshot serialization.
- Altering legacy managed `PhysicsWorld`, `CharacterController`, `BoxCollider`, `TriggerBox`, or string-tagged `TriggerEvent`.

## Requirements

### Functional

- **R1 — Bodies, Shapes, Materials & Motion Control (`Atlantis::Physics`):**
  - Extend `MotionType` with `Kinematic = 2` alongside `Static = 0` and `Dynamic = 1`.
  - Support `ShapeKind::Box (1)` (`halfExtents[3] > 0`, oriented by unit quaternion), `ShapeKind::Sphere (2)` (`radius > 0`), and `ShapeKind::Capsule (3)` (`radius > 0`, `halfHeight > 0`, Y-axis aligned, total height `2 * (halfHeight + radius)`). Reject non-finite values, non-positive dimensions, invalid quaternions, or non-unit `scale` (`(1, 1, 1)` required until P2).
  - Support body attributes: `isTrigger` (Jolt `mIsSensor = true`, valid on Static/Kinematic/Dynamic), `motionQuality` (`Discrete = 0` default, `LinearCast = 1` for Dynamic CCD; `LinearCast` refused on Static/Kinematic), `gravityFactor` (finite, default `1.0f`), `friction >= 0`, `restitution >= 0`, `linearDamping >= 0`, `angularDamping >= 0`, `allowSleep`, `layerBits` (`uint32_t`, non-zero), `collisionMask` (`uint32_t`), `tagId` (`uint32_t`), and `colliderId` (`uint32_t`).
  - Support atomic pre-validated commands (failing whole batch with `outFailedIndex` on any error):
    - `CreateBody` (unified Box/Sphere/Capsule), `DestroyBody`, `SetBodyEnabled`, `Teleport` (any motion type; optional `clearVelocity`), `AddImpulse` (enabled Dynamic only; instant impulse),
    - `AddForce` (enabled Dynamic only; finite force vector applied for **exactly one fixed step** and cleared at end of `step()`),
    - `SetVelocity` (enabled Dynamic or Kinematic; bitmask selects linear and/or angular velocity),
    - `MoveKinematic` (enabled Kinematic only; stores target `(position, rotation)` and invokes Jolt `BodyInterface::MoveKinematic(id, targetPos, targetRot, fixedDt)` at the start of `step(fixedDt)` so swept kinematic velocity pushes Dynamic bodies and carries riders on moving platforms).
  - Preserve P0 `CreateBoxBody` (`AtlantisPhysicsCommandV1`) semantics verbatim with defaults `layerBits = 1u << 0`, `collisionMask = 0xFFFFFFFFu`, `gravityFactor = 1.0f`, `Discrete`, non-trigger, `tagId = 0`, `colliderId = 0`.

- **R2 — Explicit 32-Bit Layer/Mask Filtering ([ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D1):**
  - Separate body membership (`layerBits`, 32-bit) from pair mask (`collisionMask`, 32-bit); two bodies collide or overlap iff `(a.layerBits & b.collisionMask) != 0 && (b.layerBits & a.collisionMask) != 0`.
  - Map Jolt BroadPhase/ObjectLayers explicitly to 3 ObjectLayers (`StaticSolid -> NON_MOVING`, `Moving -> MOVING`, `StaticSensor -> NON_MOVING`) and enforce the full 32-bit bidirectional check without truncation via `JPH::CollisionGroup` + shared `BitmaskGroupFilter`.
  - Spatial queries accept an independent 32-bit `queryLayerMask` (`(body.layerBits & queryLayerMask) != 0`), `includeTriggers` flag, `ignoreBody` handle, and `ignoreEntity` (`EntityRef`; when `generation == 0`, matches any generation of `guid`; when `generation != 0`, matches exact `(guid, generation)`).

- **R3 — Deterministic Batched Spatial Queries (`Atlantis::Physics`):**
  - Provide `queryBatch(queries, outHits, outRanges, outRequiredHits)` supporting `Raycast`, `Overlap` (`Sphere`, `Box`, `Capsule`), and `ShapeCast` (`Sphere`, `Box`, `Capsule` swept along `direction * maxDistance`).
  - Reject invalid query arguments (`maxDistance < 0` on Raycast/ShapeCast, zero/non-finite direction, non-positive shape dimensions, invalid quaternion, invalid `ignoreBody` world mismatch) deterministically with no state mutation.
  - Sort hits per query deterministically:
    - `Raycast` / `ShapeCast`: `(distance asc, entityGuid lex, entityGeneration asc, body.slot asc, colliderId asc, subShapeId asc)`.
    - `Overlap`: `distance = 0.0f`, sorted strictly by `(entityGuid lex, entityGeneration asc, body.slot asc, colliderId asc, subShapeId asc)`.
  - `ClosestOnly` keeps at most the first hit after deterministic tie-breaking; `maxHits > 0` caps hits per query after sorting.
  - Caller-buffered semantics: when `outHits` capacity is smaller than total required hits, return `BufferTooSmall` (`ATLANTIS_RESULT_REFUSED`) and write `*outRequiredHits` without mutating simulation state so callers can resize and retry.
  - Visibility contract: initial bodies queued during `OnInit` / scene setup are flushed before tick 0's `FixedSimulation` opens queries; within a tick, pre-step queries observe the last committed physics state, post-step queries (`FixedPostPhysics` / `OnPostPhysics`) observe the newly stepped state, and forces/impulses/kinematic targets queued post-step take effect on the next fixed tick.

- **R4 — Deterministic Contact & Trigger Event Reconciliation ([ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D3–D4):**
  - Native `ContactListener` captures POD snapshots only during `PhysicsSystem::Update`; zero C# callbacks, zero `BodyInterface` calls, and zero world mutations from listener hooks.
  - Retain `JPH::BodyID -> CachedBodyIdentity` (`BodyHandle`, `EntityRef`, `tagId`, `colliderId`, `isTrigger`) through end-of-step event reconciliation so destroyed or disabled bodies still emit accurate old-generation `Exit` events before purging the identity record.
  - Solid contacts: maintain canonical active sub-shape pairs; aggregate per canonical body pair (`key(A) < key(B)`) so `ContactEnter` fires once (`0 -> >=1`), `ContactStay` once per step (`>=1`), and `ContactExit` once only when active sub-shape count drops to `0` (removing 1 of N sub-shapes never emits spurious `ContactExit`). Representative point/normal picks maximum penetration depth with deterministic sub-shape tie-break.
  - Triggers: compute authoritative end-of-step overlap set `currTriggerPairs` across all live enabled trigger bodies (covering awake, sleeping, stationary, kinematic, and teleported bodies) and diff against `prevTriggerPairs` to emit `TriggerEnter`, `TriggerStay`, and `TriggerExit` (`bodyA` = Trigger, `bodyB` = Visitor). One-shot high-speed thin-trigger detection uses caller `ShapeCast`/`Raycast(includeTriggers: true)`.
  - Sort all emitted events per step by phase priority `ContactExit -> TriggerExit -> ContactEnter -> TriggerEnter -> ContactStay -> TriggerStay`, then `(entityA.Guid, entityA.Generation, bodyA.Slot, colliderIdA, entityB.Guid, entityB.Generation, bodyB.Slot, colliderIdB)` so same-GUID destroy+respawn always emits old-generation `Exit` strictly before new-generation `Enter`.
  - Provide `readEvents(outEvents, outRequired)` with non-resimulating `BufferTooSmall` reread semantics identical to `readChanges`.

- **R5 — Additive C ABI `v1.35` & Managed `Atlantis.Engine` Surface ([ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md) D2, D4–D5):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `35u` (or next available additive minor `1.N` if an earlier PR claims `v1.35`); keep `v1.34` structs and all 7 `v1.34` exports binary-frozen.
  - Add pure-C11 structs (`AtlantisPhysicsCommandV2` 184 B, `AtlantisPhysicsQueryV1` 120 B, `AtlantisPhysicsQueryHitV1` 88 B, `AtlantisPhysicsQueryRangeV1` 8 B, `AtlantisPhysicsEventV1` 136 B) and 3 exports:
    - `atlantis_physics_apply_commands_v2`
    - `atlantis_physics_query_batch`
    - `atlantis_physics_read_events`
  - Add pure-managed C11-blittable unmanaged value components in `Atlantis.Engine`: `PhysicsMaterial3D`, `Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D` (collider without `Rigidbody3D` maps to `Static`), plus pure-unmanaged event structs `PhysicsContactEvent` and `PhysicsTriggerEvent` (numeric `TagId`, zero `string` fields).
  - Extend `IPhysics3DView` with `CreateBody`, `CreateSphere`, `CreateCapsule`, `AddForce`, `SetVelocity`, `MoveKinematic`, `Raycast`, `TryRaycastClosest`, `Overlap`, `ShapeCast`, `TryShapeCastClosest`, `ExecuteQueries`, and `LastContactEvents` / `LastTriggerEvents` alongside automatic publication to `IGameContext.Events` (`IEventBus`) right after `Physics3D.Step`.
  - Gate P1 managed bridge features cleanly on `abiMinor >= 35u` while keeping `NativeMethods.ExpectedAbiMinor = 11u` untouched for legacy non-physics callers.

- **R6 — Verification, Preservation & Multi-Platform:**
  - Deliver full **T6** verification (native C++, C ABI `v1.35`, C# zero-GPU `ReplayRunner` 3x determinism, and Live Vulkan Fatal-VVL `VVL = 0`) and **T9** legacy/P0 preservation across Windows x64 (Debug/Release + relocated SDK), Linux x64 headless CI (`lavapipe` + Fatal VVL), and Android `arm64-v8a` NDK `.so` linkage.

### Non-functional

- **Performance:** Batched `apply_commands_v2`, `query_batch`, and `read_events` cross the native boundary once per batch/tick (zero per-body or per-contact P/Invoke callbacks); `0 B/tick` steady-state managed allocation after warmup across step, event bus publication, and caller-buffered queries.
- **Memory:** Reusable per-world C++ and C# scratch buffers for commands, contacts, trigger diffs, events, and queries; bounded identity retention purged immediately at end of `step()`.
- **Portability:** Pure CPU Jolt `v5.7.0` (`CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded`); zero Vulkan/WSI/GPU-compute coupling in `src/physics/`; C11-clean `atlantis_runtime_capi.h` with zero hidden struct padding on MSVC, GCC, Clang, and .NET `LayoutKind.Sequential`.
- **Determinism:** Same-platform, same-build exact repeatability for poses, velocities, query hits (including equidistant ties), and event ordering across Live Vulkan and zero-GPU `ReplayRunner`.

## Proposed Design

- **`src/physics/` (`Atlantis::Physics`):**
  - Replace P0's 2-layer filter with `P1ObjectLayerPairFilter` (3 ObjectLayers), `P1BroadPhaseLayerInterface` (2 BroadPhaseLayers), and shared `BitmaskGroupFilter : public JPH::GroupFilter` operating on full 32-bit `(layerBits, collisionMask)` stored in `JPH::CollisionGroup`.
  - Keep `PhysicsWorld::applyCommands` (`V1`) forwarding to unified internal `applyCommandsV2` so both APIs share one atomic pre-validation & execution path.
  - Attach private `P1ContactListener` to `JPH::PhysicsSystem`; buffer raw contact snapshots during `Update()`, reconcile solid multi-subshape pairs via canonical sorted maps, run end-of-step `CollideShape` trigger overlap queries per enabled sensor body, diff against previous trigger set, sort finalized events in Exit-before-Enter order, then purge retired `BodyID` identity records.
  - Implement `queryBatch` via `NarrowPhaseQuery` (`CastRay`, `CollideShape`, `CastShape`) with a custom `QueryBodyFilter` (32-bit `queryLayerMask`, `includeTriggers`, `ignoreBody`, `ignoreEntity`), collecting hits into scratch buffers and applying deterministic sort + `ClosestOnly` / `maxHits` truncation.
- **`src/runtime/capi/` (C ABI `v1.35`):**
  - Append `v1.35` structs and 3 exports in `atlantis_runtime_capi.h`, validated by `static_assert` sizes/offsets in `physics_capi.cpp` and strict C11 checks in `capi_header_c11_test.c`.
- **`src/csharp/Atlantis.Engine/`:**
  - Add quarantined P/Invoke & blittable structs in `Native/NativePhysics{Types,Methods,Bridge}.cs` (verified by `Physics3DMath.VerifyNativeLayoutParity()`).
  - Add pure-managed value components in `Physics3DComponents.cs`, extend `Physics3DTypes.cs` and `Physics3DHost.cs` (adding initial-scene command flush prior to first tick and `IEventBus` publication of `PhysicsContactEvent` / `PhysicsTriggerEvent` inside `StepAndSync`).

## Architectural Impact

Yes — introduces three public/cross-module architectural contracts:
1. 32-bit gameplay layer/mask filtering mapped onto Jolt `CollisionGroup`/`GroupFilter` and 3 ObjectLayers.
2. Additive C ABI `v1.35` batched commands (`V2`), spatial queries (`query_batch`), and event readback (`read_events`) with deferred `MoveKinematic`.
3. Non-reentrant native `ContactListener` + end-of-step Trigger overlap diffing + pure-unmanaged `IEventBus` physics events + P1 vs P2 component boundary.

All decisions are recorded in [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md). No new third-party dependencies, no threading model change (stays single-threaded per world), and no renderer/RHI/Platform coupling.

## Alternatives Considered

- **Mutate `AtlantisPhysicsCommandV1` in place:** Rejected — breaks C ABI `v1.34` binary compatibility.
- **Encode 32-bit gameplay masks into Jolt `ObjectLayer` (`uint16_t`):** Rejected — truncates 32-bit masks or explodes broadphase filter tables; `JPH::CollisionGroup` + `BitmaskGroupFilter` preserves all 32 bits cleanly.
- **Derive Trigger Exit from Jolt `ContactListener::OnContactRemoved` alone:** Rejected — sleeping bodies inside static sensors or sensor disable/destroy transitions can produce missed or stale exits; authoritative end-of-step overlap diffing handles awake, sleeping, disabled, and destroyed bodies identically.
- **Invoke C# delegates directly from Jolt `ContactListener`:** Rejected — violates zero-reentrancy, allocates/crosses P/Invoke per contact, and risks deadlocks under Jolt body locks.
- **Wire `atlantis.scene_components/1` and `Atlantis.ComponentsCli` in P1:** Rejected — conflates core simulation semantics with P2 scene/editor/Inspector tooling; defining C11-blittable structs in P1 prepares cleanly for P2 schema binding without premature coupling.

## Testing & Verification Plan

Maps directly to [Plan 0348](../plans/0348-physics3d-p1-gameplay-core.md) Verification Checklist:
- **Native unit tests (`tests/physics/`, CTest label `physics3d`):** Rotated Box / Sphere / Capsule creation & collisions; Kinematic moving platform & box pushing; `AddForce` (1-tick duration) & `SetVelocity`; 32-bit bidirectional layer/mask matrix (including upper bits `>= 16`); `Raycast`/`Overlap`/`ShapeCast` equidistant tie-breaking, ignore filters, and `includeTriggers`; `LinearCast` thin-wall CCD vs `Discrete`; multi-subshape contact deduplication (no spurious Exit); trigger enter -> sleep -> stay -> wake/exit; destroyed/disabled body Exit with retained old generation; `BufferTooSmall` non-resimulating rereads; module boundary include scan.
- **C ABI tests (`tests/runtime/capi/`, `tests/tools/project_model/`):** Strict C11 compile + `sizeof`/`offsetof` parity for all `v1.35` structs and exports; standalone zero-GPU `v1.35` command/query/event fault & buffer reread tests; `v1.34` backwards-compatibility regression; `atlantis_doctor` `1.35.` check.
- **Managed & Replay parity tests (`tests/csharp/Atlantis.Engine.Tests/`, CTest labels `physics3d` & `physics3d;gpu`):** C# struct/component layout parity; T6 end-to-end gameplay scenario (box pushing, kinematic platform, thin-wall CCD, equidistant queries, sleeping trigger, same-GUID destroy+respawn old-generation isolation, `IEventBus` ordering) verified across 3x zero-GPU `ReplayRunner` runs and Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) with `0 B/tick` steady-state managed allocation; P0 `PhysicsPlayground` & T9 legacy suites untouched and passing.
- **Multi-platform & Performance Gate:** Windows Debug/Release + relocated SDK, Linux x64 GCC 13 + Mesa `lavapipe` Fatal-VVL CI, Android `arm64-v8a` NDK `.so` link & symbol export check, and `atlantis_runtime --gate --applies` / `--gate --json`.

## Risks & Open Questions

- **Parallel C ABI minor collision:** Local in-flight Spec 0346 targets C ABI `v1.35`. If Spec 0346 merges before P1 implementation, P1 bumps its additive minor cleanly to `v1.36` on merge (identical to PR #773's `v1.33 -> v1.34` sync).
- **Trigger end-of-step query cost:** Querying per enabled trigger body scales linearly with active trigger count; acceptable for P1 gameplay worlds (tens to hundreds of triggers), and Jolt broadphase AABB culling keeps per-trigger cost microseconds. Profiled and capped in T6/stress checks; broadphase-pair caching can optimize further if a future workload has thousands of triggers.
- **Jolt `LinearCast` CCD + resting contacts:** `LinearCast` is strictly opt-in per Dynamic body (default `Discrete`) so normal stacking workloads pay zero CCD overhead.

## Out of Scope / Future Work

- **P2:** `atlantis.scene_components/1` schema & `Atlantis.ComponentsCli` registration, Inspector authoring, runtime/editor collision wireframes, local center offsets & non-unit scale, ConvexHull / Static TriangleMesh / HeightField shapes & offline cooking cache.
- **P3:** `CharacterVirtual` controller and independent `RuinsAdventure` migration sample.
- **P4–P5:** Constraints/joints, ragdoll, vehicles, multithreaded job pools, cross-platform bit-exact lockstep, state snapshots.
