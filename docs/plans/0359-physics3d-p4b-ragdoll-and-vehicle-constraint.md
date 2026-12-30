# Plan 0359: 3D Physics Ragdoll, Wheeled Vehicle & `TimedRacingPhysics3D` Trial (P4-B)

- **Spec:** [Spec 0359](../specs/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved & merged ([PR #794](https://github.com/slmao/Atlantis/pull/794)), authorizing M1–M6 implementation

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0359](../specs/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md) requirements and [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) decisions rather than restating them.

## Objective

Implement P4-B of Atlantis's Jolt 3D physics stack: native `JPH::Ragdoll` (`RagdollHandle`, `BitmaskGroupFilter` + `disabledBodyPairs_`, limb query metadata, `Disabled`/`Kinematic`/`Powered`/`Dynamic` pose drive & impulses), native `JPH::VehicleConstraint` + `JPH::WheeledVehicleController` (`VehicleHandle`, `PhysicsStepListener`, trigger-safe 32-bit `VehicleWheelBodyFilter`, chassis auto-detachment, `DebugFlagVehicles`), additive C ABI `v1.43` (10 standalone exports), managed `IPhysics3DView` APIs + `Ragdoll3DPresets` + declarative `VehicleChassis3D`/`VehicleWheel3D` scene components with zero-Jolt Editor wireframes, and standalone `examples/csharp/TimedRacingPhysics3D/`.

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` Ragdoll & Wheeled Vehicle (`src/physics/`, `tests/physics/`, Spec R1–R2, ADR 0393 D1–D2):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `RagdollHandle`, `RagdollPartDesc`, `RagdollCreateDesc`, `RagdollMode`, `RagdollControlInput`, `RagdollPartState`, `VehicleHandle`, `VehicleWheelDesc`, `VehicleCreateDesc`, `VehicleControlInput`, `VehicleState`, `VehicleWheelState`, `DebugFlagVehicles = 1u << 5`, and `PhysicsWorld` ragdoll/vehicle methods.
   - Add `src/physics/src/ragdoll_and_vehicle.{h,cpp}` implementing `RagdollSettings`/`Ragdoll` creation (`Stabilize()`, `CalculateConstraintPriorities()`, `SwingTwist`/`Hinge`/`Fixed`), mode/pose/motor/impulse controls, `VehicleConstraint`/`WheeledVehicleController` builders, `VehicleWheelBodyFilter` (32-bit mask, chassis & trigger exclusion), wheel pose/slip readback, and `DebugFlagVehicles` CPU wireframes.
   - Wire ragdoll/vehicle handle tables, `BitmaskGroupFilter` restoration + `disabledBodyPairs_` registration, limb `BodyID` metadata lookup, `detachVehiclesForBody` (`RemoveStepListener` + `RemoveConstraint` before `DestroyBody`), and `~Impl()` teardown order into `src/physics/src/physics_world.cpp`; add native T11a tests in `tests/physics/physics_p4b_tests.cpp` and verify `module_boundary_tests.cpp` clean.
2. **M2 — Additive C ABI `v1.43` (`src/runtime/capi/`, `tests/runtime/capi/`, `tests/tools/project_model/`, Spec R3, ADR 0393 D3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `42u -> 43u` (or next free additive minor `1.N`) in `atlantis_runtime_capi.h` while freezing `v1.34`–`v1.42`.
   - Append C11 `v1.43` ragdoll/vehicle structs (12 fixed-size structs, zero implicit padding) and 10 standalone zero-GPU exports (`atlantis_physics_ragdoll_*` × 5, `atlantis_physics_vehicle_*` × 5; 34 total) in `physics_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.43.`).
3. **M3 — Managed `Atlantis.Engine` Ragdoll/Vehicle APIs, Scene Components & Two-Pass Sync (`src/csharp/`, Spec R4, ADR 0393 D4):**
   - Add flat C11 `VehicleChassis3D` (`84 B`) and `VehicleWheel3D` (`72 B`) in `Physics3DComponents.cs`, register in `SceneComponents.cs` (`BuiltInComponents` 14 → 16) + semantic validation, and update built-in count assertions (`Program.cs`, `Physics3DP4ATests.cs`).
   - Extend `Native/NativePhysics{Types,Methods,Bridge}.cs` (`RequiredP4BAbiMinor = 43u`, layout parity checks, zero-alloc scratch buffers), `Physics3DTypes.cs` (ragdoll/vehicle handles, descriptors, states, `Ragdoll3DPresets.CreateHumanoid`, `Physics3DDebugDrawFlags.Vehicles`, `IPhysics3DView`), `Physics3DHost.cs` (ragdoll & vehicle slot tables, batched controls, post-step readback, automatic visual wheel & ragdoll limb entity transform sync, body-destroy vehicle detachment), and `Physics3DSceneSync.cs` (Pass 2 `VehicleChassis3D` + child `VehicleWheel3D` pairing, `PHYS501`/`PHYS502`, transactional rollback).
4. **M4 — Zero-Jolt `Atlantis.Editor.Model` & `Atlantis.Editor` Support (`src/editor_app/`, Spec R4, ADR 0393 D4):**
   - Register `VehicleChassis3D` & `VehicleWheel3D` schemas/defaults/enums (`DriveMode`, `CollisionTesterKind`, `TransmissionMode`, `WheelSide`)/validators in `GameplaySchemaInspectorModel.cs` & `GameplayComponentsDocument.cs`, add wheel tire circles + suspension travel struts + steer axis wireframes in `PhysicsColliderOverlay.cs`, and add T11d tests in `PhysicsColliderEditorTests.cs` & `GameplayComponentsAuthoringTests.cs`.
5. **M5 — Standalone `TimedRacingPhysics3D` Showcase, T11 & T9 Multi-Platform Verification (`examples/csharp/TimedRacingPhysics3D/`, `tests/csharp/`, Spec R5, ADR 0393 D5):**
   - Create standalone `examples/csharp/TimedRacingPhysics3D/` (`atlantis.project.json`, `assets/`, `gameplay/scenes/`, `replays/circuit_p4b_lap_and_ragdoll.atlantis-replay.jsonl`, `src/{GameLogic,Launcher}/`) exercising a 4-wheel `VehicleChassis3D` + 4 `VehicleWheel3D` timed circuit lap (4 ordered gates, boost pad, finish, spinning/steering visual wheels) plus a roadside `Powered -> Dynamic` humanoid `Ragdoll` collapse.
   - Add `tests/csharp/Atlantis.Engine.Tests/Physics3DP4BTests.cs` and CTests `physics3d-p4b-ragdoll-vehicle-and-sync` (`csharp;physics3d`) + `physics3d-p4b-timed-racing-live` (`csharp;physics3d;gpu`).
   - Verify Windows Release (+ Debug native `physics:*`) + relocated SDK (`v1.43.0`) + zero-SDK `TimedRacingPhysics3D` publish, Editor tests, T9 P0–P4A & untouched legacy suites (`TimedRacing`, `RuinsAdventure`, `RuinsPrototype`, `Tidefront`), Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` P4-B compile & 34 `atlantis_physics_*` exports, and performance gate check.
6. **M6 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and Spec 0359 / ADR 0393 / Plan 0359 status/checklists; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `CMakeLists.txt`, `include/atlantis/physics/{physics_types,physics_world}.h`, `src/physics_world.cpp`, `src/ragdoll_and_vehicle.{h,cpp}` (new)
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`
- **Managed Engine (`src/csharp/`):** `Atlantis.Engine/{Physics3DComponents.cs,SceneComponents.cs,Physics3DTypes.cs,Physics3DHost.cs,Physics3DSceneSync.cs,Native/NativePhysics{Types,Methods,Bridge}.cs}`
- **Editor App (`src/editor_app/`):** `Atlantis.Editor.Model/{GameplaySchemaInspectorModel.cs,GameplayComponentsDocument.cs,PhysicsColliderOverlay.cs}`, `tests/Atlantis.Editor.Tests/{GameplayComponentsAuthoringTests.cs,PhysicsColliderEditorTests.cs}`
- **Standalone Sample (`examples/csharp/TimedRacingPhysics3D/`):** `atlantis.project.json`, `assets/**`, `gameplay/scenes/**`, `replays/circuit_p4b_lap_and_ragdoll.atlantis-replay.jsonl`, `src/{GameLogic,Launcher}/**` (all new)
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p4b_tests.cpp (new)}`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs,Physics3DP4ATests.cs,Physics3DP4BTests.cs (new)}}`
- **Docs (at M6):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md`, `docs/adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md`

## Sequencing & Dependencies

`M1 (Native Ragdoll & VehicleConstraint)` -> `M2 (C ABI v1.43)` -> `M3 (Atlantis.Engine Ragdoll/Vehicle APIs & Declarative Wheel Sync)` -> `M4 (Zero-Jolt Editor Vehicle Schemas & Wireframes)` -> `M5 (TimedRacingPhysics3D sample, T11 & T9 multi-platform)` -> `M6 (Docs & PR)`.

## Verification Checklist

- [x] **T11a — Native Ragdoll & Vehicle (`tests/physics/`):** 10-limb humanoid `Ragdoll` (`Stabilize`, `Disabled`/`Kinematic`/`Powered`/`Dynamic`, pose drive, impulse collapse, parent-child suppression + 32-bit `BitmaskGroupFilter` raycast limb hits, clean teardown); 4-wheel `VehicleConstraint` (`Ray`/`CastSphere`/`CastCylinder`, suspension equilibrium, steering/braking/handbrake, anti-roll, trigger exclusion, chassis-destroy auto-detachment, `DebugFlagVehicles`); `module_boundary_tests.cpp` clean.
- [x] **T11b — C ABI `v1.43` (`tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.43` structs & 34 `atlantis_physics_*` exports; frozen `v1.34`–`v1.42` pass; standalone zero-GPU `v1.43` ragdoll + vehicle lifecycle/control/readback/reread test; `project_model` `1.43.` ABI probe.
- [x] **T11c — Managed binding & `TimedRacingPhysics3D` parity (`tests/csharp/`):** `VehicleChassis3D`/`VehicleWheel3D` `atlantis.scene_components/1` (16 built-ins) + `Atlantis.ComponentsCli` + two-pass `SyncFromScene` (`PHYS501`/`PHYS502` + rollback), `Ragdoll3DPresets.CreateHumanoid` + limb entity sync, `0 B/tick` steady-state managed allocation, 3× zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`, `DebugDrawFlags.Vehicles`) 0-divergence parity (4-gate lap + boost + visual wheel sync + ragdoll collapse), and zero-SDK `atlantis_project publish`.
- [x] **T11d — Zero-Jolt Editor (`src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for `VehicleChassis3D` & `VehicleWheel3D`, tire/suspension/steer wireframe generation in `PhysicsColliderOverlay`, and zero-Jolt verification.
- [x] **T9 — P0–P4A & legacy preservation:** P0–P4A (`physics3d-*`), `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless) remain green with 0 diff on baseline samples.
- [x] **Multi-platform, packaging & gate:** Windows Release (+ Debug native `physics:*`) + relocated SDK (`v1.43.0`) + zero-SDK `TimedRacingPhysics3D` publish, Linux x64 GCC 13 + `lavapipe` Fatal-VVL (local verified; CI runs on PR), Android `arm64-v8a` P4-B targets & 34 `atlantis_physics_*` exports (on-device execution pending hardware), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the P4-B PR commit(s) cleanly: C ABI `v1.43` is strictly additive over `v1.42`, `examples/csharp/TimedRacingPhysics3D/` is self-contained, and legacy `TimedRacing` plus P0–P4A workflows remain untouched. Scenes authored with `VehicleChassis3D`/`VehicleWheel3D` fail cleanly in `Atlantis.ComponentsCli` / schema signature checks if rolled back.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with the same determinism scope delta as P0–P4A: cross-platform bit-exact lockstep across Windows/Linux/Android remains deferred to P5 (P4-B verifies same-platform, same-build exact reproducibility on each verified platform).
