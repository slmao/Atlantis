# Spec 0356: 3D Physics Joints & Constraints — Fixed, Hinge, Distance/Spring & 6DOF (P4-A)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-30
- **Related Plan(s):** [Plan 0356](../plans/0356-physics3d-p4a-joints-and-constraints.md)
- **Approval:** Approved and merged in [PR #789](https://github.com/slmao/Atlantis/pull/789) (2026-12-30); C ABI realized as additive `v1.42` after PR #791/#792 claimed `v1.40`/`v1.41`
- **Related ADR(s):** [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0348](0348-physics3d-p1-gameplay-core.md), [Spec 0350](0350-physics3d-p2-scene-assets-and-editor.md), [Spec 0354](0354-physics3d-p3-character-controller.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), and [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Delivers **P4-A (3D Physics Joints & Constraints)** for Atlantis's Jolt `v5.7.0` 3D physics stack: adds native `Fixed`, `Hinge`, `Distance`/Spring, and `SixDOF` two-body constraints (including world-anchored joints via `JPH::Body::sFixedToWorld`), Entity-Origin local vs World-Space anchor conversion, ref-counted connected-body collision disabling, runtime motors/limits/springs, impulse-based breakable joints with deterministic `PhysicsJointBrokenEvent` delivery onto `IEventBus`, CPU debug wireframes, additive **C ABI `v1.40`** (4 standalone zero-GPU exports), flat built-in scene components (`FixedJoint3D`, `HingeJoint3D`, `DistanceJoint3D`) with zero-Jolt Editor Inspector/wireframe support, and a standalone `examples/csharp/PhysicsJointsPlayground/` hinged-door & constraint showcase sample while keeping P0–P3 and all legacy samples 100% untouched.

## Motivation / Problem Statement

P0–P3 ([PR #773](https://github.com/slmao/Atlantis/pull/773), [PR #776](https://github.com/slmao/Atlantis/pull/776), [PR #782](https://github.com/slmao/Atlantis/pull/782), [PR #788](https://github.com/slmao/Atlantis/pull/788)) establish rigid bodies, queries/CCD/events, complex shapes/Editor tooling, and virtual character locomotion, but rigid bodies cannot yet be linked mechanically:

- Interactive world mechanics (hinged doors pushed by `CharacterController3D`, motorized gates, breakable welded latches, swinging/spring-suspended loads, and multi-axis 6DOF mechanisms) require native Jolt `TwoBodyConstraint` primitives rather than kinematic scripts.
- Jolt's `TwoBodyConstraint` holds raw `Body*` pointers and expects `LocalToBodyCOM` coordinates; unmanaged body destruction or `LocalCenter != 0` entity offsets would cause dangling references or shifted pivots without an Atlantis-owned handle table, auto-detachment, and Entity-Origin coordinate conversion.
- P4-B ragdolls and vehicle constraints depend on deterministic constraint ordering, connected-pair collision suppression, motors/springs, and clean break/state readback established in P4-A.

## Goals

- Implement deterministic `Fixed`, `Hinge`, `Distance`/Spring, and `SixDOF` constraints inside Core-only `Atlantis::Physics` with generation-validated `JointHandle`, world anchoring (`JPH::Body::sFixedToWorld`), `LocalToEntity` (COM-compensated) and `WorldSpace` setup, ref-counted `DisableConnectedCollision`, safe auto-detachment on body destruction, runtime motor/limit/spring controls, breakable `BreakForce`/`BreakTorque` thresholds, and `DebugFlagJoints` CPU wireframes.
- Expose additive **C ABI `v1.40`** (4 standalone zero-GPU physics exports, 24 `atlantis_physics_*` exports total) and pure-managed `IPhysics3DView` joint APIs with `0 B/tick` steady-state managed allocation and deterministic `PhysicsJointBrokenEvent` publication on `IEventBus`.
- Register flat C11 `FixedJoint3D` (`56 B`), `HingeJoint3D` (`112 B`), and `DistanceJoint3D` (`68 B`) in `BuiltInComponents` (`atlantis.scene_components/1`, 14 built-ins total), two-pass `Physics3DHost.SyncFromScene` (`PHYS401`/`PHYS402`), and zero-Jolt `Atlantis.Editor` Inspector + `PhysicsColliderOverlay`.
- Deliver standalone `examples/csharp/PhysicsJointsPlayground/` featuring a character-pushable & motorized hinged door, breakable welded seal, spring pendulum tether, and 6DOF sliding/swinging gate verified across Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), 3× zero-GPU `ReplayRunner`, and zero-SDK `atlantis_project publish`.

## Non-Goals

- P4-B `JPH::Ragdoll` skeleton binding and `JPH::VehicleConstraint` / `TimedRacingPhysics3D` vehicle trials (dedicated follow-up Spec 0357+ after P4-A lands).
- P5 multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, or runtime state snapshot serialization.
- Specialized single-purpose constraints (`Pulley`, `Gear`, `RackAndPinion`, `Path`) not needed by P4-A gameplay or P4-B foundations.
- Flat scene component serialization for 30+ field `SixDOF` joints (authored programmatically via `IPhysics3DView.CreateJoint(Joint3DCreateDesc.CreateSixDof(...))` in P4-A).
- Modifying P0–P3 samples (`PhysicsPlayground`, `RuinsAdventurePhysics3D`), legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`), `RuntimeApplication`, shaders, RHI, or NuGet packages.

## Requirements

### Functional

- **R1 — Native `TwoBodyConstraint` Lifecycle, Local-Entity Space, Collision Suppression & Break Detection (`Atlantis::Physics`, [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) D1–D2):**
  - Manage generation-validated `JointHandle { worldId, slot, generation }` backed privately by `JPH::Ref<JPH::TwoBodyConstraint>` for `Fixed` (`JPH::FixedConstraint`), `Hinge` (`JPH::HingeConstraint`), `Distance` (`JPH::DistanceConstraint`), and `SixDOF` (`JPH::SixDOFConstraint`).
  - Enforce body pairing rules: `bodyA` is parent/anchor (zero/invalid handle attaches `bodyB` to `JPH::Body::sFixedToWorld`), `bodyB` must be a live rigid body, `bodyA != bodyB`, and at least one of `{bodyA, bodyB}` must be `Dynamic`; reject invalid handles, `Static+Static`, `Kinematic+Kinematic`, `Static+World`, `Kinematic+World`, self-links, zero-length axes, inverted limits, or non-finite parameters deterministically.
  - Support `JointSpace::LocalToEntity` (subtracting each body's `Shape::GetCenterOfMass()` when constructing `EConstraintSpace::LocalToBodyCOM` so anchors stay relative to P2 Entity Origin even when `LocalCenter != 0`) and `JointSpace::WorldSpace`.
  - Assign deterministic unique `mConstraintPriority` / insertion ordering so Jolt solves constraints deterministically regardless of slot reuse.
  - Support `DisableConnectedCollision` (default ON) via a ref-counted per-world `disabledBodyPairs_` map checked inside `P1ContactListener::OnContactValidate` (returning `ValidateResult::RejectAllContactsForThisBodyPair`), preserving full 32-bit `BitmaskGroupFilter` masks and restoring body-pair collisions immediately when the last joint suppressing that pair breaks or is destroyed.
  - Auto-detach and remove any live constraints attached to a rigid body **before** destroying that body (`BodyInterface::DestroyBody`), invalidating their `JointHandle`s cleanly with zero dangling `Body*`.
  - Support atomic pre-validated batched runtime updates (`setJointControls`): enable/disable, Hinge motor state (`Off`/`Velocity`/`Position`/`PositionAndVelocity`) + target angular velocity/angle + max torque + friction + limits + soft spring, Distance `[minDistance, maxDistance]` + spring, and SixDOF per-axis motor states + linear/angular targets, waking connected dynamic bodies on state changes.
  - Evaluate post-step Lagrange multiplier impulses inside `PhysicsWorld::step()` after Stage 3 (`PhysicsSystem::Update`) in ascending slot order: compute `appliedForce = |lambdaPos| / fixedDt` and `appliedTorque = |lambdaRot| / fixedDt`; when enabled and exceeding `breakForce > 0` or `breakTorque > 0`, disable the Jolt constraint, release its `disabledBodyPairs_` ref-count, wake both bodies, and mark `JointStateFlags::Broken | JointStateFlags::JustBroke` (`JustBroke` cleared on the subsequent `step()`).
  - Extend `DebugDrawOptions::flags` additively with `DebugFlagJoints = 1u << 4` to emit pure-CPU joint anchor crosshairs, connector lines, Hinge axis arrows + angular limit arcs, and red broken-joint markers.

- **R2 — Additive C ABI `v1.40` (`src/runtime/capi/`, [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) D3):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `40u` (or next free additive minor `1.N` if claimed on `main`), freezing all `v1.34`–`v1.39` structs and exports while keeping `NativeMethods.ExpectedAbiMinor = 11u` unchanged.
  - Add pure-C11 fixed-size structs with zero implicit padding:
    - `AtlantisPhysicsJointHandle` (`16 B`, align `4`)
    - `AtlantisPhysicsJointCreateDescV1` (`256 B`, align `4`)
    - `AtlantisPhysicsJointControlV1` (`112 B`, align `4`)
    - `AtlantisPhysicsJointStateV1` (`128 B`, align `8`)
  - Add 4 standalone zero-GPU exports (24 `atlantis_physics_*` exports total):
    - `atlantis_physics_joint_create`
    - `atlantis_physics_joint_destroy`
    - `atlantis_physics_joint_set_controls` (atomic pre-validated batch)
    - `atlantis_physics_joint_read_states` (handle-sorted, `BufferTooSmall` reread-safe)
  - Gate P4-A managed bridge calls cleanly on `abiMinor >= 40u`.

- **R3 — Managed `IPhysics3DView`, Built-in Scene Joint Components & Zero-Jolt Editor ([ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) D4):**
  - Extend `IPhysics3DView` with `CreateJoint`, `DestroyJoint`, `SetJointControl`, `TryGetJointState`, and `LastJointStates`; emit unmanaged `PhysicsJointBrokenEvent` (`Joint`, `EntityA`, `EntityB`, `TagId`, `AppliedForce`, `AppliedTorque`) onto `IEventBus` in deterministic handle order whenever `JustBroke` is set.
  - Register 3 flat C11 built-in scene components in `Physics3DComponents.cs` & `SceneComponents.cs` (`BuiltInComponents`: 11 → 14) with zero implicit padding:
    - `FixedJoint3D` (`56 B`, align `4`): `ConnectedEntity`, `LocalAnchor`, `ConnectedLocalAnchor`, `BreakForce`, `BreakTorque`, `TagId`, `Flags`
    - `HingeJoint3D` (`112 B`, align `4`): `ConnectedEntity`, `LocalAnchor`, `LocalAxis`, `ConnectedLocalAnchor`, `ConnectedLocalAxis`, `LimitsMinDegrees`, `LimitsMaxDegrees`, `LimitSpringFrequency`, `LimitSpringDamping`, `MaxFrictionTorque`, `MotorTargetVelocity`, `MotorTargetAngleDegrees`, `MotorMaxTorque`, `BreakForce`, `BreakTorque`, `TagId`, `MotorMode`, `Flags`, `Reserved0`, `Reserved1`
    - `DistanceJoint3D` (`68 B`, align `4`): `ConnectedEntity`, `LocalAnchor`, `ConnectedLocalAnchor`, `MinDistance`, `MaxDistance`, `SpringFrequency`, `SpringDamping`, `BreakForce`, `TagId`, `SpringMode`, `Flags`, `Reserved0`, `Reserved1`
  - Upgrade `Physics3DSceneSync` to two-pass transactional binding (Pass 1 bodies/characters → Pass 2 joints) with explicit diagnostics `PHYS401` (invalid/missing/non-dynamic/self body pairing) and `PHYS402` (zero axis, inverted/out-of-range limits, negative spring/break/friction values, non-finite floats) and full rollback on failure.
  - Register `FixedJoint3D`, `HingeJoint3D`, and `DistanceJoint3D` in zero-Jolt `GameplaySchemaInspectorModel` & `GameplayComponentsDocument`, and render joint anchor/connector/hinge-axis/limit-arc wireframes in `PhysicsColliderOverlay`.

- **R4 — Standalone `PhysicsJointsPlayground` Sample & T10/T9 Verification ([ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) D5):**
  - Add self-contained `examples/csharp/PhysicsJointsPlayground/` (`atlantis.project.json`, cooked assets/scene/components, `PhysicsJointsPlaygroundModule`, `Launcher`, recorded deterministic replay `replays/joints_p4a_door_and_bridge.atlantis-replay.jsonl`) demonstrating:
    1. A `CharacterController3D` pushing open a `HingeJoint3D` door clamped to `[-5°, +95°]` followed by motor-assisted closing.
    2. A breakable `FixedJoint3D` crate latch snapped by an impulse, emitting `PhysicsJointBrokenEvent` on `IEventBus` and restoring collision.
    3. A `DistanceJoint3D` damped spring pendulum oscillating within `[minDistance, maxDistance]`.
    4. A runtime `SixDOF` sliding/swinging bridge gate driven via `SetJointControl`.
  - Keep all P0–P3 samples and all legacy samples 100% unmodified.

### Non-functional

- **Performance:** Steady-state `SetJointControl`, `step()`, `ReadJointStates`, and `PhysicsJointBrokenEvent` delivery preserve `0 B/tick` managed allocation after warmup via pre-sized reusable buffers in `Physics3DHost`.
- **Memory:** Destroying a joint, destroying an attached rigid body, or destroying `PhysicsWorld` releases every `JPH::Ref<JPH::TwoBodyConstraint>` and decrements `disabledBodyPairs_` cleanly with zero leaks or dangling `Body*` pointers.
- **Portability:** Pure CPU Jolt `v5.7.0` (`CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded`); zero graphics/WSI dependencies in `src/physics/`; C11-clean `atlantis_runtime_capi.h`; zero Jolt linkage in `Atlantis.Editor` / `Atlantis.Editor.Model`; zero new NuGet packages.
- **Determinism:** Monotonic constraint priority assignment, ascending slot-order post-step break checks, and handle-sorted state/event output guarantee 0 divergences across repeated zero-GPU `ReplayRunner` runs, Live Vulkan (`ATLANTIS_VVL_FATAL=1`), and zero-SDK published executables on the same platform/build.

## Proposed Design

- **`src/physics/` (`Atlantis::Physics`, Core-only):**
  - Add `src/physics/src/joint_constraints.{h,cpp}` encapsulating `JointSlotEntry`, `Fixed`/`Hinge`/`Distance`/`SixDOF` Jolt builders with `LocalToEntity` COM compensation, ref-counted `disabledBodyPairs_` management, batched control updates, post-step Lagrange-multiplier break evaluation, and `DebugFlagJoints` wireframe extraction.
  - Extend `PhysicsWorld` (`physics_types.h`, `physics_world.{h,cpp}`) with `createJoint`, `destroyJoint`, `setJointControls`, `readJointStates`, `P1ContactListener::OnContactValidate` pair filtering, body-destroy auto-detachment, and post-Stage-3 break checks.
- **`src/runtime/capi/` (C ABI `v1.40`):**
  - Append additive `v1.40` structs and 4 standalone exports to `atlantis_runtime_capi.h` and `physics_capi.cpp` (zero edits to `runtime_application.*` or `runtime_capi.cpp`).
- **`src/csharp/Atlantis.Engine/`:**
  - Add `FixedJoint3D`, `HingeJoint3D`, `DistanceJoint3D` to `Physics3DComponents.cs`, register in `SceneComponents.cs` (`BuiltInComponents` 11 → 14), add `v1.40` interop in `Native/NativePhysics{Types,Methods,Bridge}.cs`, add joint types + `PhysicsJointBrokenEvent` in `Physics3DTypes.cs`, and wire lifecycle/control/events/two-pass sync into `Physics3DHost.cs` and `Physics3DSceneSync.cs`.
- **`src/editor_app/` (Zero-Jolt):**
  - Register the 3 joint schemas/defaults/validators in `GameplaySchemaInspectorModel.cs` / `GameplayComponentsDocument.cs`, add joint wireframes in `PhysicsColliderOverlay.cs`, and extend `PhysicsColliderEditorTests.cs` & `GameplayComponentsAuthoringTests.cs`.
- **`examples/csharp/PhysicsJointsPlayground/` & `tests/`:**
  - Add native T10a tests (`tests/physics/physics_p4a_tests.cpp`), C11 + standalone C ABI `v1.40` T10b tests (`tests/runtime/capi/`), managed T10c + `PhysicsJointsPlayground` Live/Headless parity tests (`tests/csharp/Atlantis.Engine.Tests/Physics3DP4ATests.cs`), and Editor T10d tests.

## Architectural Impact

Yes — introduces five cross-module architectural contracts recorded in [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md):
1. Native `TwoBodyConstraint` handle table (`Fixed`, `Hinge`, `Distance`, `SixDOF`), `Body::sFixedToWorld` world anchoring, `LocalToEntity` COM compensation, and auto-detachment on body destroy (D1).
2. Ref-counted `OnContactValidate` connected-pair collision suppression and deterministic post-step Lagrange-multiplier break evaluation (D2).
3. Additive standalone C ABI `v1.40` with 4 zero-GPU joint exports and zero changes to frozen `AtlantisPhysicsEventV1` (D3).
4. Three flat built-in scene joint components (`FixedJoint3D`, `HingeJoint3D`, `DistanceJoint3D`), two-pass `SyncFromScene`, and zero-Jolt Editor wireframes (D4).
5. Standalone `PhysicsJointsPlayground` showcase sample leaving P0–P3 and legacy samples untouched (D5).

## Alternatives Considered

See [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md#alternatives-considered).

## Testing & Verification Plan

Maps directly to [Plan 0356](../plans/0356-physics3d-p4a-joints-and-constraints.md) Verification Checklist (T10 & T9):
- **T10a (Native `tests/physics/physics_p4a_tests.cpp`):** `Fixed` rigidity & `BreakForce`/`BreakTorque` break + `JustBroke`, `Hinge` limits/soft-spring/friction/Velocity & Position motors + world-anchored door, `Distance` rigid & spring oscillation, `SixDOF` per-axis Fixed/Limited/Free + Cone/Pyramid swing + motors, `DisableConnectedCollision` ref-count & post-break collision restoration, body-destroy auto-detachment (zero dangling `Body*`), `LocalCenter != 0` `LocalToEntity` pivot accuracy, `DebugFlagJoints` segments, and `module_boundary_tests.cpp` clean.
- **T10b (C ABI `v1.40` `tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.40` structs & 24 `atlantis_physics_*` exports; frozen `v1.34`–`v1.39` pass; standalone zero-GPU `v1.40` joint lifecycle/motor/break/reread test; `project_model` `1.40.` ABI probe.
- **T10c (Managed & `PhysicsJointsPlayground` `tests/csharp/`):** `FixedJoint3D`/`HingeJoint3D`/`DistanceJoint3D` `atlantis.scene_components/1` (14 built-ins) + `Atlantis.ComponentsCli` + two-pass `SyncFromScene` (`PHYS401`/`PHYS402` + rollback), `PhysicsJointBrokenEvent` on `IEventBus`, `0 B/tick` steady-state managed allocation, `PhysicsJointsPlayground` 3× zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) **0-divergence** parity, and zero-SDK `atlantis_project publish`.
- **T10d (Zero-Jolt Editor `src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for all 3 joint components, joint anchor/axis/limit wireframe generation in `PhysicsColliderOverlay`, and zero-Jolt verification.
- **T9 Preservation:** P0–P3 (`physics3d-*`), `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`) remain green.

## Risks & Open Questions

- **Additive C ABI minor collision:** If another PR claims `v1.40` on `main` before P4-A merges, bump `ATLANTIS_CAPI_VERSION_MINOR` to the next free minor `1.N` (strictly additive).
- **Pre-existing `origin/main` non-Linux build issues (PR #785/#786):** `src/runtime/src/runtime_application.cpp` MSVC Debug `C1128` (`/bigobj`) and `src/runtime/src/decal_host.cpp:681` Android Clang `-Wunused-variable` remain separate from P4-A scope unless fixed on `main` beforehand.
- **Jolt `SixDOFConstraint` angular motor frame:** Jolt evaluates `SixDOF` angular velocity motors in Body 2 constraint space and target orientation motors in Body 1 constraint space; `joint_constraints.cpp` and `Physics3DTypes.cs` XML docs must state and test this explicitly.
- **Android on-device execution:** NDK `arm64-v8a` cross-compile and symbol export verification run on host; physical-device execution remains pending hardware.

## Out of Scope / Future Work

- **P4-B (Spec 0357+):** `JPH::Ragdoll` skeleton integration and `JPH::VehicleConstraint` + independent `TimedRacingPhysics3D` vehicle trial building directly on P4-A's constraint/motor/spring foundations.
- **P5:** Multithreaded `JobSystemThreadPool`, cross-platform lockstep, runtime snapshot serialization, and batched AI physics worlds.
