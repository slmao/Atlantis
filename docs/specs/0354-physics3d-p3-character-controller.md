# Spec 0354: 3D Physics Character Controller, Moving Platforms, Root Motion & `RuinsAdventure` Migration Sample (P3)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-29
- **Related Plan(s):** [Plan 0354](../plans/0354-physics3d-p3-character-controller.md)
- **Approval:** Joint Spec+ADR+Plan human sign-off & merged in [PR #783](https://github.com/slmao/Atlantis/pull/783) (2026-12-29); additive C ABI minor bumped from `v1.38` to `v1.39` per R2 after [PR #785](https://github.com/slmao/Atlantis/pull/785) claimed `v1.38` on `main`.
- **Related ADR(s):** [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0348](0348-physics3d-p1-gameplay-core.md), [Spec 0350](0350-physics3d-p2-scene-assets-and-editor.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), and [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Delivers **P3 (Character Controller & Animation Integration)** for Atlantis's Jolt `v5.7.0` 3D physics stack: adds a native `JPH::CharacterVirtual` feet-anchored capsule controller with an inner rigid-body query/CCD proxy, deterministic fixed-step ordering (kinematic platforms -> characters -> rigid bodies -> unified Contact/Trigger reconciliation), slope-limit clamping, stair step-up & stick-to-floor, moving-platform velocity inheritance, dynamic-box pushing, jump buffering / coyote time / air control, immediate teleport/respawn, Root Motion input & collision-resolved locomotion feedback, a built-in `CharacterController3D` scene component with zero-Jolt Editor Inspector/wireframe support, additive **C ABI `v1.38`**, and a standalone `examples/csharp/RuinsAdventurePhysics3D/` migration sample while keeping legacy `RuinsAdventure` and all legacy baselines 100% untouched.

## Motivation / Problem Statement

P0–P2 ([PR #773](https://github.com/slmao/Atlantis/pull/773), [PR #776](https://github.com/slmao/Atlantis/pull/776), [PR #782](https://github.com/slmao/Atlantis/pull/782)) provide rigid bodies, complex shapes, queries, events, offline cooking, and Editor tooling, but Atlantis lacks a 3D physics character controller:

- Legacy `CharacterController` (`CharacterController.cs`) operates only over static AABBs in `PhysicsWorld` and cannot climb arbitrary 3D slopes/meshes, ride kinematic moving platforms, push dynamic rigid bodies, or participate in Jolt spatial queries and `IEventBus` triggers.
- Pure `JPH::CharacterVirtual` instances are invisible to `NarrowPhaseQuery::CastRay`/`Overlap`/`ShapeCast` and fast `LinearCast` projectiles unless paired with a managed inner rigid-body proxy and deduplicated `CharacterContactListener` event handling.
- Gameplay animations need a clean contract where Root Motion supplies desired displacement while locomotion state machines read collision-resolved actual displacement so characters do not slide or moonwalk against walls.

## Goals

- Implement deterministic `JPH::CharacterVirtual` capsule control inside Core-only `Atlantis::Physics` with feet-origin `(0, 0, 0)` alignment, slope limits, stair step-up, stick-to-floor, moving-platform velocity inheritance, dynamic-body pushing, jump buffer, coyote time, air control, and immediate teleport/respawn.
- Make characters natively discoverable by existing P1 `Raycast`/`Overlap`/`ShapeCast` queries and `LinearCast` CCD via Jolt's inner rigid-body proxy, while deduplicating `CharacterContactListener` and end-of-step `Trigger` / `Contact` events into one canonical `IEventBus` stream.
- Expose additive **C ABI `v1.38`** (5 standalone zero-GPU physics exports) and pure-managed `IPhysics3DView` character APIs with `0 B/tick` steady-state managed allocation.
- Add flat C11 `CharacterController3D` (`72 B`) to `atlantis.scene_components/1`, `BuiltInComponents`, `Physics3DHost.SyncFromScene`, and zero-Jolt `Atlantis.Editor` Inspector + `PhysicsColliderOverlay`.
- Provide Root Motion input (`CharacterRootMotionDelta`) and collision-resolved locomotion feedback (`CharacterLocomotionFeedback` + `CharacterAnimationBridge`) with zero native `AnimationHost` or `.aanim` format changes.
- Deliver a standalone `examples/csharp/RuinsAdventurePhysics3D/` migration sample with deterministic replay verified across Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), zero-GPU `ReplayRunner`, and zero-SDK `atlantis_project publish`, while keeping legacy `RuinsAdventure` and T9 baselines completely untouched.

## Non-Goals

- P4 joints/constraints (Fixed, Hinge, Distance/Spring, 6DOF), ragdolls, or vehicles.
- P5 multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, or runtime state snapshot serialization.
- Modifying legacy `PhysicsWorld`, `CharacterController`, `examples/csharp/RuinsAdventure/`, or any legacy replay/baseline.
- Adding new native `AnimationHost` C ABI entry points, `.aanim` binary changes, or root-motion curve extraction from glTF (callers/gameplay supply per-tick `CharacterRootMotionDelta`).
- Dynamic crouch/stance shape resizing (`CharacterVirtual::SetShape`) or networking client-side prediction (deferred to follow-up specs if needed).

## Requirements

### Functional

- **R1 — Native `CharacterVirtual` Capsule, Inner Proxy & Deterministic Step Order (`Atlantis::Physics`, [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) D1–D2):**
  - Manage generation-validated `CharacterHandle { worldId, slot, generation }` instances backed by `JPH::CharacterVirtual` with a feet-anchored capsule shape (`RotatedTranslatedShape(0, halfHeight + radius, 0, CapsuleShape(halfHeight, radius))`, `halfHeight = (height - 2*radius) * 0.5f >= 0.01f`) and `mSupportingVolume = Plane(+Y, -radius)`.
  - Configure optional (default-on) inner rigid-body proxy (`mInnerBodyShape` matching the feet-anchored capsule, `mInnerBodyLayer = kMoving`, `CollisionGroup` carrying full 32-bit `(layerBits, collisionMask)`, `EntityRef`, `TagId`, `ColliderId`) so existing P1 `Raycast`, `Overlap`, `ShapeCast`, and `LinearCast` CCD hit characters deterministically while:
    - Each character's own update excludes its own `mInnerBodyID`.
    - `readChanges()` excludes inner-proxy slots (preventing duplicate entity transform writebacks).
    - `extractDebugSegments()` draws active character capsules (colored by grounded/air state + ground normal indicator) without double-drawing the inner proxy.
    - Multiple characters collide deterministically via `JPH::CharacterVsCharacterCollisionSimple` in stable `CharacterID` order.
  - Enforce exact per-step ordering inside `PhysicsWorld::step(fixedDt, tickIndex)`:
    1. Apply deferred `MoveKinematic` targets and single-step `AddForce` accumulations (giving moving platforms their exact current-tick linear/angular velocities).
    2. Update all enabled `CharacterVirtual` instances in ascending slot order: `UpdateGroundVelocity()` -> evaluate coyote-time & jump-buffer timers, compose velocity (ground velocity inheritance when `OnGround`, `CancelVelocityTowardsSteepSlopes` + gravity slide when `OnSteepGround`, `airControl` blending + gravity when `InAir`/`NotSupported`, optional `rootMotionDelta / fixedDt`) -> `ExtendedUpdate` (disabling `StickToFloor` on jump/ascent ticks and `WalkStairs` while airborne) -> push dynamic bodies bounded by `(mass, maxStrength)` -> record `actualDisplacement = newPos - prevPos` and `CharacterState`.
    3. Execute `PhysicsSystem::Update(fixedDt, 1, ...)`.
    4. Reconcile solid contacts and authoritative end-of-step triggers across both `ContactListener` and `CharacterContactListener`, deduplicating by canonical `(entityPair, colliderPair)` so character-vs-sensor overlaps emit each `TriggerEnter` / `TriggerStay` / `TriggerExit` exactly once (Exit-before-Enter).
  - Support immediate `teleportCharacter(...)`: sets feet position (and optional rotation), optionally clears velocity and coyote/jump-buffer timers, invokes `RefreshContacts(...)` so stale ground/platform state clears immediately, and flags `Teleported` for deterministic sync.

- **R2 — Additive C ABI `v1.38` (`src/runtime/capi/`, [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) D3):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `38u` (or next free additive minor `1.N` if claimed on `main`), freezing all `v1.34`–`v1.37` structs/exports and leaving `NativeMethods.ExpectedAbiMinor = 11u` unchanged.
  - Add pure-C11 structs (`AtlantisPhysicsCharacterHandle` 16 B, `AtlantisPhysicsCharacterCreateDescV1` 120 B, `AtlantisPhysicsCharacterControlV1` 88 B, `AtlantisPhysicsCharacterTeleportV1` 64 B, `AtlantisPhysicsCharacterStateV1` 216 B) and 5 standalone zero-GPU exports:
    - `atlantis_physics_character_create`
    - `atlantis_physics_character_destroy`
    - `atlantis_physics_character_set_controls` (atomic pre-validated batch)
    - `atlantis_physics_character_teleport`
    - `atlantis_physics_character_read_states` (handle-sorted, `BufferTooSmall` reread-safe)
  - Gate P3 managed bridge calls cleanly on `abiMinor >= 38u`.

- **R3 — Managed `IPhysics3DView`, Scene Component `CharacterController3D`, Root Motion & Zero-Jolt Editor ([ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) D4):**
  - Add flat C11 `CharacterController3D` (`72 B`, align `4`, zero padding: `Radius`, `Height`, `Mass`, `MaxStrength`, `MaxSlopeDegrees`, `MaxStepHeight`, `StickToFloorStepDown`, `MoveSpeed`, `JumpSpeed`, `AirControl`, `CoyoteTime`, `JumpBufferTime`, `GravityFactor`, `LayerBits`, `CollisionMask`, `TagId`, `ColliderId`, `Flags`) registered in `BuiltInComponents` (`SceneComponents.cs`, 11 total built-ins), `Atlantis.ComponentsCli`, `Physics3DHost.SyncFromScene` (rejecting entities that combine `CharacterController3D` with `Rigidbody3D` via `PHYS301` and invalid dimensions/scale via `PHYS302`), and zero-Jolt `GameplaySchemaInspectorModel` + `PhysicsColliderOverlay` (feet-anchored capsule wireframe in `Atlantis.Editor`).
  - Extend `IPhysics3DView` with `CreateCharacter`, `DestroyCharacter`, `SetCharacterInput`, `TeleportCharacter`, `TryGetCharacterState`, `TryGetCharacterLocomotionFeedback`, and `LastCharacterStates`; auto-sync `SyncTransformToWorld` character feet poses back to `IWorldView` inside `Physics3DHost` post-step (writing parent-local poses when parented).
  - Provide `CharacterRootMotionDelta`, `CharacterLocomotionFeedback` (`ActualDisplacement`, `ActualVelocity`, `PlanarSpeed`, `VerticalSpeed`, `GroundState`, `IsGrounded`, `SteppedUp`, `HitWall`, `GroundNormal`, `GroundVelocity`), and `CharacterAnimationBridge.ApplyLocomotionFeedback(...)` so animations consume collision-resolved movement rather than raw input.

- **R4 — Standalone `RuinsAdventurePhysics3D` Migration Sample & T8/T9 Verification ([ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) D5):**
  - Add compact, standalone `examples/csharp/RuinsAdventurePhysics3D/` (`atlantis.project.json`, cooked assets/scene/components, `RuinsAdventurePhysics3DModule`, `Launcher`, recorded deterministic replay `replays/ruins_p3_clear_and_respawn.atlantis-replay.jsonl`) covering: walkable (`30°`) vs steep (`60°`) slopes, climbable stairs (`0.25 m`) vs tall ledge (`0.60 m`), kinematic moving platform ride & jump-off, dynamic crate pushing, collect-once crystals, checkpoint activation, hazard fall & respawn, locked-then-unlocked exit victory, raycast hitting the character inner proxy, and Root Motion / locomotion animation feedback.
  - Keep `examples/csharp/RuinsAdventure/` (code, scenes, components, replays, baselines) 100% unmodified.

### Non-functional

- **Performance:** Steady-state character control submission, stepping, state readback, transform sync, and `IEventBus` trigger delivery preserve `0 B/tick` managed allocation after warmup (reusable pre-sized buffers in `Physics3DHost`).
- **Memory:** Destroying a character or `PhysicsWorld` releases its `JPH::CharacterVirtual`, removes it from `CharacterVsCharacterCollisionSimple`, and destroys its inner rigid body cleanly with zero leaked Jolt references.
- **Portability:** Pure CPU Jolt `v5.7.0` (`CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded`); zero graphics/WSI dependencies in `src/physics/`; C11-clean `atlantis_runtime_capi.h`; zero Jolt linkage in `Atlantis.Editor` / `Atlantis.Editor.Model`; zero new NuGet packages.
- **Determinism:** Fixed slot/ID update ordering, deterministic `mInnerBodyIDOverride` allocation, and handle-sorted state/event output guarantee 0 divergences across repeated zero-GPU `ReplayRunner` runs, Live Vulkan (`ATLANTIS_VVL_FATAL=1`), and zero-SDK published executables on the same platform/build.

## Proposed Design

- **`src/physics/` (`Atlantis::Physics`, Core-only):**
  - Add `src/physics/src/character_controller.h/.cpp` encapsulating `CharacterSlotEntry`, `P3CharacterContactListener`, `JPH::CharacterVsCharacterCollisionSimple`, coyote/jump-buffer state, velocity composition, `ExtendedUpdate`, `RefreshContacts`, and capsule debug wireframe extraction.
  - Extend `PhysicsWorld` with `createCharacter`, `destroyCharacter`, `setCharacterControls`, `teleportCharacter`, `readCharacterStates`, and the 4-stage `step()` pipeline.
- **`src/runtime/capi/` (C ABI `v1.38`):**
  - Append additive `v1.38` structs and 5 standalone exports to `atlantis_runtime_capi.h` and `physics_capi.cpp` (zero edits to `runtime_application.*` or `runtime_capi.cpp` needed).
- **`src/csharp/Atlantis.Engine/`:**
  - Add `CharacterController3D` to `Physics3DComponents.cs`, register in `SceneComponents.cs` (`BuiltInComponents`), add `v1.38` interop in `Native/NativePhysics{Types,Methods,Bridge}.cs`, add `Character3D` types & `CharacterAnimationBridge` in `Physics3DTypes.cs`, and wire character lifecycle/control/sync into `Physics3DHost.cs` and `Physics3DSceneSync.cs`.
- **`src/editor_app/` (Zero-Jolt):**
  - Register `CharacterController3D` in `GameplaySchemaInspectorModel.cs` / `GameplayComponentsDocument.cs`, add feet-anchored capsule wireframe rendering in `PhysicsColliderOverlay.cs`, and extend `PhysicsColliderEditorTests.cs`.
- **`examples/csharp/RuinsAdventurePhysics3D/` & `tests/`:**
  - Add native T8a tests (`tests/physics/physics_p3_tests.cpp`), C11 + standalone C ABI `v1.38` T8b tests (`tests/runtime/capi/`), managed T8c + `RuinsAdventurePhysics3D` Live/Headless parity tests (`tests/csharp/Atlantis.Engine.Tests/Physics3DP3Tests.cs`), and Editor T8d tests.

## Architectural Impact

Yes — introduces five cross-module architectural contracts recorded in [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md):
1. `JPH::CharacterVirtual` feet-origin capsule backed by a deterministic inner rigid-body proxy (D1).
2. 4-stage `PhysicsWorld::step()` ordering (`MoveKinematic` -> `CharacterVirtual::ExtendedUpdate` -> `PhysicsSystem::Update` -> unified deduplicated Contact/Trigger reconciliation) (D2).
3. Additive standalone C ABI `v1.38` with 5 zero-GPU character exports (D3).
4. Flat `CharacterController3D` (`72 B`) built-in scene component, zero-Jolt Editor wireframe, and Root Motion -> collision-resolved animation feedback contract (D4).
5. Standalone `RuinsAdventurePhysics3D` migration sample leaving legacy `RuinsAdventure` untouched (D5).

## Alternatives Considered

See [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md#alternatives-considered).

## Testing & Verification Plan

Maps directly to [Plan 0354](../plans/0354-physics3d-p3-character-controller.md) Verification Checklist (T8 & T9):
- **T8a (Native `tests/physics/physics_p3_tests.cpp`):** Walkable (`30°`) vs steep (`60°`) slope clamping/sliding around `45°` threshold, stair step-up (`0.25 m <= 0.40 m`) vs blocked ledge (`0.60 m > 0.40 m`), stick-to-floor on descending ramps, kinematic moving-platform carry & jump-off momentum, dynamic-box pushing, jump buffer + coyote time + air control, teleport/respawn clearing stale ground/triggers, `Raycast`/`Overlap`/`ShapeCast` hitting character inner proxy & respecting `IgnoreEntity`, deduplicated `CharacterContactListener` + end-of-step `Trigger` events, Root Motion desired vs collision-resolved actual displacement against a wall, and `module_boundary_tests.cpp` clean.
- **T8b (C ABI `v1.38` `tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.38` structs & 20 `atlantis_physics_*` exports; frozen `v1.34`–`v1.37` pass; standalone zero-GPU `v1.38` character lifecycle/control/teleport/readback reread test; `project_model` `1.38.` ABI probe.
- **T8c (Managed & `RuinsAdventurePhysics3D` `tests/csharp/`):** `CharacterController3D` `atlantis.scene_components/1` + `Atlantis.ComponentsCli` + `SyncFromScene` (`PHYS301`/`PHYS302`) round-trip, `CharacterAnimationBridge` wall-stop feedback, `RuinsAdventurePhysics3D` 3x zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) **0-divergence** parity covering full clear, crystal collect-once, hazard fall & checkpoint respawn, trigger event ordering, and `0 B/tick` steady-state managed allocation.
- **T8d (Zero-Jolt Editor `src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for `CharacterController3D`, feet-anchored capsule wireframe alignment in `PhysicsColliderOverlay`, and zero-Jolt assembly/source verification.
- **T9 & Multi-Platform:** P0 (`PhysicsPlayground` + T5 1,000-box), P1 (T6), P2 (T7), `csharp: rules`, untouched legacy `RuinsAdventure` + `RuinsPrototype` + `TimedRacing` (headless) + `Tidefront`, relocated Windows SDK (`v1.38.0`) + zero-SDK `RuinsAdventurePhysics3D` publish, Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` `.so` build & 20 `atlantis_physics_*` exports, and performance gate check.

## Risks & Open Questions

- **Additive C ABI minor numbering:** If an earlier parallel PR claims `v1.38` on `main` before P3 merges, bump additively to the next free minor `1.N` (no semantic change).
- **Android on-device execution:** NDK `arm64-v8a` compilation and dynamic symbol verification run automatically; physical device execution remains pending hardware availability and will be reported separately.
- **Moving platform angular rotation:** Linear + orbital velocity inheritance uses Jolt's `CharacterVirtual::GetGroundVelocity()` (which computes `v_lin + omega x r` from the ground body); explicit character yaw follow for spinning platforms is opt-in via caller `FacingRotation`.

## Out of Scope / Future Work

- **P4:** Constraints/joints (Fixed, Hinge, Distance/Spring, 6DOF), ragdolls, and vehicle physics (`TimedRacing` vehicle trial).
- **P5:** `JobSystemThreadPool` multithreading, cross-platform bit-exact lockstep, state snapshot serialization, and batched AI rollouts.
