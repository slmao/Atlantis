# Spec 0359: 3D Physics Ragdoll, Wheeled Vehicle & `TimedRacingPhysics3D` Trial (P4-B)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-30
- **Related Plan(s):** [Plan 0359](../plans/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md)
- **Approval:** Approved via joint Spec+ADR+Plan human review ([PR #794](https://github.com/slmao/Atlantis/pull/794))
- **Related ADR(s):** [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0348](0348-physics3d-p1-gameplay-core.md), [Spec 0350](0350-physics3d-p2-scene-assets-and-editor.md), [Spec 0354](0354-physics3d-p3-character-controller.md), [Spec 0356](0356-physics3d-p4a-joints-and-constraints.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md), and [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Delivers **P4-B (Ragdoll & Wheeled Vehicle Physics)** completing Phase P4 of Atlantis's Jolt `v5.7.0` 3D physics stack: adds native `JPH::Ragdoll` articulated limb hierarchies (`SwingTwist`/`Hinge`/`Fixed`, `Stabilize()`, `Kinematic`/`Powered`/`Dynamic` mode switching, pose drive & impulse delivery), native `JPH::VehicleConstraint` + `JPH::WheeledVehicleController` suspension/steering/engine/transmission/differential/anti-roll physics with trigger-safe 32-bit wheel collision queries and automatic chassis detachment, additive **C ABI `v1.43`** (10 standalone zero-GPU exports), managed `IPhysics3DView` ragdoll/vehicle APIs + built-in declarative `VehicleChassis3D` (`84 B`) and `VehicleWheel3D` (`72 B`) scene components (`BuiltInComponents`: 14 → 16) with zero-Jolt Editor wheel/suspension wireframes, and a standalone `examples/csharp/TimedRacingPhysics3D/` circuit vehicle & crash-dummy ragdoll showcase while keeping legacy `TimedRacing` and all P0–P4A samples 100% untouched.

## Motivation / Problem Statement

P0–P4A ([PR #773](https://github.com/slmao/Atlantis/pull/773), [PR #776](https://github.com/slmao/Atlantis/pull/776), [PR #782](https://github.com/slmao/Atlantis/pull/782), [PR #788](https://github.com/slmao/Atlantis/pull/788), [PR #793](https://github.com/slmao/Atlantis/pull/793)) establish rigid bodies, queries/events, scene/Editor tooling, `CharacterVirtual`, and two-body joints, leaving two high-value P4 gameplay systems unaddressed:

- **Articulated Ragdolls:** Hand-assembling multi-limb skeletons from standalone P4-A joints lacks Jolt's mass/inertia stabilization (`RagdollSettings::Stabilize()`), root-to-leaf constraint priority ordering, atomic multi-body pose driving (`DriveToPoseUsingKinematics` / `DriveToPoseUsingMotors`), and unified multi-limb impulse/mode transitions.
- **Wheeled Vehicles:** Legacy `TimedRacing` uses kinematic box sliding (`PhysicsWorld.cs`) without suspension compression, tire longitudinal/lateral friction, engine RPM/gear shifting, differentials, anti-roll bars, or spinning/steering visual wheels; `JPH::VehicleConstraint` requires `PhysicsStepListener` registration, trigger-excluding wheel tests, and strict detachment before chassis destruction.

## Goals

- Implement deterministic `RagdollHandle` (`JPH::Ragdoll`, `1..64` parts) inside Core-only `Atlantis::Physics` preserving 32-bit `BitmaskGroupFilter` filtering via P4-A's `disabledBodyPairs_`, limb query metadata, `Disabled`/`Kinematic`/`Powered`/`Dynamic` modes, pose drive, and per-limb/whole-ragdoll impulses.
- Implement deterministic `VehicleHandle` (`JPH::VehicleConstraint` + `JPH::WheeledVehicleController`, `1..16` wheels) with `PhysicsStepListener` lifecycle management, `Ray`/`CastSphere`/`CastCylinder` trigger-safe 32-bit wheel collision filtering, automatic detachment on chassis destroy, engine/transmission/differential/anti-roll tuning, per-wheel pose/slip/contact readback, and `DebugFlagVehicles` (`1u << 5`) CPU wireframes.
- Expose additive **C ABI `v1.43`** (10 standalone zero-GPU exports; 34 `atlantis_physics_*` exports total), managed `IPhysics3DView` ragdoll/vehicle APIs (`0 B/tick` steady-state allocation), programmatic `Ragdoll3DPresets.CreateHumanoid(...)`, flat C11 `VehicleChassis3D` (`84 B`) + `VehicleWheel3D` (`72 B`) scene components (`BuiltInComponents`: 14 → 16) with two-pass `SyncFromScene` (`PHYS501`/`PHYS502`), and zero-Jolt Editor wheel/suspension wireframes.
- Deliver standalone `examples/csharp/TimedRacingPhysics3D/` adapting `TimedRacing`'s 4-gate circuit onto Jolt wheeled vehicle physics plus an articulated humanoid ragdoll showcase verified across Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), 3× zero-GPU `ReplayRunner`, and zero-SDK `atlantis_project publish`.

## Non-Goals

- Tracked vehicles (`TrackedVehicleController`) and motorcycles (`MotorcycleController`) — deferred unless a concrete follow-up Spec requests them.
- Native `AnimationHost` / GPU skinning bone-palette override C ABI (P4-B syncs multi-entity limb transforms and exposes world-space bone poses in C# so both multi-entity and future skinned-bone bridges work with zero native `AnimationHost`/shader/RHI changes).
- Flat scene JSON component serialization for arbitrary 64-part ragdoll trees (authored programmatically via `IPhysics3DView.CreateRagdoll` and `Ragdoll3DPresets`).
- P5 multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, runtime snapshot serialization, or batched AI physics worlds.
- Modifying legacy `examples/csharp/TimedRacing/`, P0–P4A samples, `RuntimeApplication`, shaders, RHI, or NuGet packages.

## Requirements

### Functional

- **R1 — Native `JPH::Ragdoll` Lifecycle, Pair Suppression & Pose Drive (`Atlantis::Physics`, [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D1):**
  - Manage generation-validated `RagdollHandle { worldId, slot, generation }` owning `JPH::Ref<JPH::Ragdoll>` for `1..64` topologically ordered parts (`part[0].parentIndex == -1`, `0 <= part[i].parentIndex < i` for `i > 0`).
  - Support `Box`, `Sphere`, and `Capsule` limb shapes with positive finite dimensions/mass, `SwingTwist` (twist min/max, normal/plane half-cone angles, motor frequency/damping/maxTorque), `Hinge` (axis + min/max limits + motor), or `Fixed` parent constraints; run `RagdollSettings::Stabilize()` (opt-out flag supported) and `CalculateConstraintPriorities()`.
  - Preserve full 32-bit `BitmaskGroupFilter` (`layerBits`, `collisionMask`) on every ragdoll body after `CreateRagdoll()` and suppress parent-child (plus optional `DisableAllSelfCollision`) pairs via P4-A's ref-counted `disabledBodyPairs_` inside `P1ContactListener::OnContactValidate` instead of `GroupFilterTable`.
  - Register each limb's `EntityRef`/`TagId`/`ColliderId` in the world's `BodyID` lookup so `Raycast`/`Overlap`/`ShapeCast` hit ragdoll limbs with exact metadata; refuse direct `destroyBody()` on ragdoll-owned bodies (destroyed atomically via `destroyRagdoll()` or `~PhysicsWorld()`).
  - Support runtime controls (`setRagdollControl`): mode switching (`Disabled` / `Kinematic` / `Powered` / `Dynamic`), instant `SetPose` (+ `ResetWarmStart`), `DriveToPoseUsingKinematics`, `DriveToPoseUsingMotors` (using per-part target world poses), `addRagdollImpulse` (single part or all parts), and deterministic index-ordered `readRagdollPoses` (position, rotation, linear/angular velocity, active flag).

- **R2 — Native `JPH::VehicleConstraint` & `WheeledVehicleController` (`Atlantis::Physics`, [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D2):**
  - Manage generation-validated `VehicleHandle { worldId, slot, generation }` attaching `JPH::Ref<JPH::VehicleConstraint>` + `JPH::WheeledVehicleController` to an existing live `Dynamic` chassis `BodyHandle` (`1..16` wheels, up to 4 differentials, up to 4 anti-roll bars, `maxPitchRollAngle` cone limit).
  - Register `VehicleConstraint` as both `Constraint` and `PhysicsStepListener` on `PhysicsSystem`; remove both cleanly on `destroyVehicle()`, automatically before `DestroyBody(chassis)` (`detachVehiclesForBody`), and before body teardown in `~Impl()`.
  - Provide `Ray`, `CastSphere`, and `CastCylinder` wheel collision testers backed by a dedicated `VehicleWheelBodyFilter` enforcing 32-bit `wheelCollisionMask`, skipping the chassis body, and excluding Trigger sensors.
  - Validate all engine (`maxTorque > 0`, `0 < minRpm < maxRpm`, `inertia > 0`), transmission (valid gear ratios, `shiftDownRpm < shiftUpRpm`), differential (`leftWheel`/`rightWheel` bounds, `limitedSlipRatio > 1`), anti-roll bar, and wheel (`radius > 0`, `width > 0`, `0 <= minLen <= maxLen`, finite unit axes) parameters atomically on creation.
  - Support atomic pre-validated batched `setVehicleControls` (`forward [-1,1]`, `right [-1,1]`, `brake [0,1]`, `handBrake [0,1]`, optional manual gear, wake), handle-sorted `readVehicleStates` (speed, forwardSpeed, engineRpm, currentGear, groundedWheelCount, active flag), and `readVehicleWheelStates` (local & world wheel center/rotation including steer & spin, suspensionLength, hitHardPoint, hasContact, contactBody/Entity/Point/Normal, steerAngle, angularVelocity, longitudinal/lateral slip).
  - Extend `DebugDrawOptions::flags` additively with `DebugFlagVehicles = 1u << 5` emitting pure-CPU wheel circles, suspension struts, steer directions, and contact normals (ragdoll limbs/constraints render under existing `SolidBodies`/`Joints`).

- **R3 — Additive C ABI `v1.43` (`src/runtime/capi/`, [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D3):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `43u` (or next free additive minor `1.N` if claimed on `main`), freezing `v1.34`–`v1.42` and keeping `NativeMethods.ExpectedAbiMinor = 11u` unchanged.
  - Add fixed-size C11 structs with zero implicit padding:
    - Ragdoll: `AtlantisPhysicsRagdollHandle` (`16 B`), `AtlantisPhysicsRagdollPartDescV1` (`160 B`), `AtlantisPhysicsRagdollCreateDescV1` (`48 B`), `AtlantisPhysicsRagdollPartPoseV1` (`32 B`), `AtlantisPhysicsRagdollControlV1` (`48 B`), `AtlantisPhysicsRagdollPartStateV1` (`112 B`).
    - Vehicle: `AtlantisPhysicsVehicleHandle` (`16 B`), `AtlantisPhysicsVehicleWheelDescV1` (`160 B`), `AtlantisPhysicsVehicleCreateDescV1` (`240 B`), `AtlantisPhysicsVehicleControlV1` (`48 B`), `AtlantisPhysicsVehicleStateV1` (`80 B`), `AtlantisPhysicsVehicleWheelStateV1` (`112 B`).
  - Add 10 standalone zero-GPU exports (34 `atlantis_physics_*` exports total):
    - `atlantis_physics_ragdoll_{create,destroy,set_control,add_impulse,read_poses}`
    - `atlantis_physics_vehicle_{create,destroy,set_controls,read_states,read_wheel_states}`
  - Gate P4-B managed bridge calls cleanly on `abiMinor >= 43u`.

- **R4 — Managed `IPhysics3DView`, Declarative Vehicle Components & Zero-Jolt Editor ([ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D4):**
  - Extend `IPhysics3DView` with `CreateRagdoll`, `DestroyRagdoll`, `SetRagdollControl`, `AddRagdollImpulse`, `ReadRagdollPoses`, `CreateVehicle`, `DestroyVehicle`, `SetVehicleControl`, `TryGetVehicleState`, `ReadVehicleWheelStates`, `LastVehicleStates`, plus `Ragdoll3DPresets.CreateHumanoid(...)`.
  - Register 2 flat C11 built-in scene components in `Physics3DComponents.cs` & `SceneComponents.cs` (`BuiltInComponents`: 14 → 16):
    - `VehicleChassis3D` (`84 B`, align `4`): `EngineMaxTorque`, `EngineMinRpm`, `EngineMaxRpm`, `EngineInertia`, `ShiftUpRpm`, `ShiftDownRpm`, `ClutchStrength`, `DifferentialLimitedSlipRatio`, `AntiRollStiffnessFront`, `AntiRollStiffnessRear`, `MaxPitchRollDegrees`, `LocalUp`, `LocalForward`, `WheelCollisionMask`, `TagId`, `Flags`, `DriveMode`, `CollisionTesterKind`, `TransmissionMode`.
    - `VehicleWheel3D` (`72 B`, align `4`): `LocalPosition`, `SuspensionDirection`, `SuspensionMinLength`, `SuspensionMaxLength`, `SuspensionFrequency`, `SuspensionDamping`, `Radius`, `Width`, `MaxSteerDegrees`, `MaxBrakeTorque`, `MaxHandBrakeTorque`, `LongitudinalFriction`, `LateralFriction`, `AxleIndex`, `WheelSide`, `Flags`.
  - Extend `Physics3DSceneSync` Pass 2 to bind each `VehicleChassis3D` dynamic body with its child `VehicleWheel3D` entities (building differentials/anti-roll bars by `AxleIndex`), emitting `PHYS501` (missing/non-dynamic chassis or zero wheels) / `PHYS502` (invalid suspension/wheel/engine config) with full transactional rollback, and automatically syncing `SyncVisualEntity` wheel transforms and ragdoll limb entity transforms during `StepAndSync`.
  - Register `VehicleChassis3D` and `VehicleWheel3D` in zero-Jolt `GameplaySchemaInspectorModel` & `GameplayComponentsDocument`, and render wheel tire circles + suspension travel struts + steer arrows in `PhysicsColliderOverlay`.

- **R5 — Standalone `TimedRacingPhysics3D` Showcase & T11/T9 Verification ([ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D5):**
  - Add self-contained `examples/csharp/TimedRacingPhysics3D/` (`atlantis.project.json`, circuit scene & component sidecar, `TimedRacingPhysics3DModule`, `Launcher`, recorded deterministic replay `replays/circuit_p4b_lap_and_ragdoll.atlantis-replay.jsonl`) exercising:
    1. A 4-wheel `VehicleChassis3D` + 4 child `VehicleWheel3D` racing car (lowered chassis COM, AWD/RWD traction, steering, braking/handbrake, suspension compression, spinning visual wheel sync) completing a full timed lap through 4 ordered checkpoint triggers, a boost pad, and finish gate without flipping or tunneling through circuit walls.
    2. An articulated multi-limb Humanoid `Ragdoll` placed alongside the circuit transitioning from `Powered` standing pose to `Dynamic` limp collapse upon impact/impulse and settling cleanly on the ground with raycast limb hit verification.
  - Keep legacy `examples/csharp/TimedRacing/` and all P0–P4A samples 100% untouched.

### Non-functional

- **Performance:** Steady-state `SetVehicleControl`, `SetRagdollControl`, `step()`, `ReadVehicleStates`/`ReadVehicleWheelStates`, `ReadRagdollPoses`, and entity transform writebacks preserve `0 B/tick` managed allocation after warmup via pre-sized reusable scratch buffers in `Physics3DHost`.
- **Memory:** Destroying a ragdoll, destroying a vehicle, destroying a vehicle's chassis body, or destroying `PhysicsWorld` unregisters `PhysicsStepListener`, removes constraints/bodies, decrements `disabledBodyPairs_`, and clears limb metadata with zero leaks or dangling `Body*` pointers.
- **Portability:** Pure CPU-only Jolt across Windows `win-x64`, Linux `linux-x64` headless (Stage 1 WSI-free), and Android `arm64-v8a` with zero new third-party dependencies or NuGet packages.

## Proposed Design

- **`src/physics/`:** Add `src/physics/src/ragdoll_and_vehicle.{h,cpp}` containing Jolt `RagdollSettings`/`Ragdoll` and `VehicleConstraint`/`WheeledVehicleController`/`VehicleWheelBodyFilter` builders, validation, pose/state readback, and `DebugFlagVehicles` segment generation; integrate handle tables, `detachVehiclesForBody`, ragdoll limb metadata lookup, and teardown order into `src/physics/src/physics_world.cpp`.
- **`src/runtime/capi/`:** Append additive `v1.43` structs and 10 standalone exports to `atlantis_runtime_capi.h` and `physics_capi.cpp` (zero edits to `runtime_application.*` or `runtime_capi.cpp`).
- **`src/csharp/Atlantis.Engine/`:** Add `VehicleChassis3D` (`84 B`) & `VehicleWheel3D` (`72 B`) to `Physics3DComponents.cs` & `SceneComponents.cs` (`BuiltInComponents` 14 → 16), add `v1.43` interop in `Native/NativePhysics{Types,Methods,Bridge}.cs`, add ragdoll/vehicle types & `Ragdoll3DPresets` in `Physics3DTypes.cs`, and wire lifecycle/controls/sync into `Physics3DHost.cs` and `Physics3DSceneSync.cs`.
- **`src/editor_app/` (Zero-Jolt):** Register `VehicleChassis3D` & `VehicleWheel3D` schemas/defaults/enums/validators in `GameplaySchemaInspectorModel.cs` / `GameplayComponentsDocument.cs`, add wheel & suspension wireframes in `PhysicsColliderOverlay.cs`, and extend `PhysicsColliderEditorTests.cs` & `GameplayComponentsAuthoringTests.cs`.
- **`examples/csharp/TimedRacingPhysics3D/` & `tests/`:** Add native T11a tests (`tests/physics/physics_p4b_tests.cpp`), C11 + standalone C ABI `v1.43` T11b tests (`tests/runtime/capi/`), managed T11c + `TimedRacingPhysics3D` Live/Headless parity tests (`tests/csharp/Atlantis.Engine.Tests/Physics3DP4BTests.cs`), and Editor T11d tests.

## Architectural Impact

Yes — introduces five cross-module architectural contracts recorded in [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md):
1. Native `JPH::Ragdoll` handle ownership preserving 32-bit `BitmaskGroupFilter` via `disabledBodyPairs_` and registering limb metadata for P1 spatial queries (D1).
2. Native `JPH::VehicleConstraint` + `PhysicsStepListener` registration, trigger-safe 32-bit `VehicleWheelBodyFilter`, and automatic detachment before chassis destruction (D2).
3. Additive standalone C ABI `v1.43` with 10 zero-GPU exports (`34` total `atlantis_physics_*`) and frozen `v1.34`–`v1.42` (D3).
4. Built-in `VehicleChassis3D` + child `VehicleWheel3D` hierarchy sync (`BuiltInComponents` 14 → 16), programmatic `Ragdoll` + `Ragdoll3DPresets`, and zero-Jolt Editor wheel/suspension wireframes (D4).
5. Standalone `examples/csharp/TimedRacingPhysics3D/` leaving legacy `TimedRacing` and P0–P4A samples untouched (D5).

## Alternatives Considered

See [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md#alternatives-considered).

## Testing & Verification Plan

Maps directly to [Plan 0359](../plans/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md) Verification Checklist (T11 & T9):
- **T11a (Native `tests/physics/physics_p4b_tests.cpp`):** 10-limb humanoid `Ragdoll` stabilization, `Disabled`/`Kinematic`/`Powered`/`Dynamic` transitions, pose drive, impulse collapse, parent-child collision suppression with intact 32-bit `BitmaskGroupFilter` raycast limb hits, clean teardown; 4-wheel `VehicleConstraint` (`Ray`/`CastSphere`/`CastCylinder`), suspension equilibrium on floor, steering turn radius, acceleration/braking/handbrake, anti-roll & max pitch/roll stability, trigger-sensor exclusion for wheels, chassis-destroy auto-detachment (`RemoveStepListener` + zero dangling `Body*`), `DebugFlagVehicles` segments, and `module_boundary_tests.cpp` clean.
- **T11b (C ABI `v1.43` `tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.43` structs & 34 `atlantis_physics_*` exports; frozen `v1.34`–`v1.42` pass; standalone zero-GPU `v1.43` ragdoll + vehicle lifecycle/control/readback/reread test; `project_model` `1.43.` ABI probe.
- **T11c (Managed & `TimedRacingPhysics3D` `tests/csharp/`):** `VehicleChassis3D`/`VehicleWheel3D` `atlantis.scene_components/1` (16 built-ins) + `Atlantis.ComponentsCli` + two-pass `SyncFromScene` (`PHYS501`/`PHYS502` + rollback), `Ragdoll3DPresets.CreateHumanoid` + limb entity sync, `0 B/tick` steady-state managed allocation, `TimedRacingPhysics3D` 3× zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`, `DebugDrawFlags.Vehicles`) **0-divergence** parity (full 4-gate lap + boost + visual wheel spin/steer + humanoid ragdoll collapse), and zero-SDK `atlantis_project publish`.
- **T11d (Zero-Jolt Editor `src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for `VehicleChassis3D` & `VehicleWheel3D`, wheel tire circle + suspension strut wireframe generation in `PhysicsColliderOverlay`, and zero-Jolt verification.
- **T9 Preservation:** P0–P4A (`physics3d-*`), `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`) remain green.

## Risks & Open Questions

- **Additive C ABI minor collision:** If another PR claims `v1.43` on `main` before P4-B merges, bump `ATLANTIS_CAPI_VERSION_MINOR` to the next free additive minor `1.N`.
- **Pre-existing `origin/main` non-Linux build issues:** Untouched `src/runtime/src/runtime_application.cpp` MSVC Debug `C1128` (`/bigobj`) and `src/runtime/src/decal_host.cpp:681` Android Clang `-Wunused-variable` remain outside P4-B scope unless fixed on `main` beforehand.
- **Android on-device execution:** NDK `arm64-v8a` cross-compile and 34 `atlantis_physics_*` symbol export verification run on host; physical-device execution remains pending hardware.

## Out of Scope / Future Work

- **P5 (Spec 0360+):** Multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, runtime physics state snapshots, and batched AI physics worlds.
- **Skinned GPU bone-palette override:** Wiring `ReadRagdollPoses` into native `AnimationHost` bone overrides when a skinned character ragdoll milestone is scheduled.
