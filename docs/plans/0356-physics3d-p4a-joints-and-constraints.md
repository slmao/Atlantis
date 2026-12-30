# Plan 0356: 3D Physics Joints & Constraints — Fixed, Hinge, Distance/Spring & 6DOF (P4-A)

- **Spec:** [Spec 0356](../specs/0356-physics3d-p4a-joints-and-constraints.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved in [PR #789](https://github.com/slmao/Atlantis/pull/789) (2026-12-30); M1–M6 implemented & verified (additive C ABI realized as `v1.42` after PR #791/#792 claimed `v1.40`/`v1.41`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0356](../specs/0356-physics3d-p4a-joints-and-constraints.md) requirements and [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) decisions rather than restating them.

## Objective

Implement P4-A of Atlantis's Jolt 3D physics stack: native `Fixed`, `Hinge`, `Distance`/Spring, and `SixDOF` two-body constraints with `Body::sFixedToWorld` anchoring, `LocalToEntity` COM compensation, ref-counted connected-pair collision suppression, body-destroy auto-detachment, runtime motors/limits/springs, impulse-based breakable joints & `PhysicsJointBrokenEvent`, `DebugFlagJoints` CPU wireframes, additive C ABI `v1.40`, flat built-in `FixedJoint3D`/`HingeJoint3D`/`DistanceJoint3D` scene components with zero-Jolt Editor support, and standalone `examples/csharp/PhysicsJointsPlayground/`.

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` Constraints, Collision Suppression & Break Detection (`src/physics/`, `tests/physics/`, Spec R1, ADR 0390 D1–D2):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `JointHandle`, `JointKind`, `JointSpace`, `JointSpringMode`, `JointMotorState`, `JointCreateDesc`, `JointControlInput`, `JointState`, `JointStateFlags`, `DebugFlagJoints`, and `createJoint` / `destroyJoint` / `setJointControls` / `readJointStates`.
   - Add `src/physics/src/joint_constraints.{h,cpp}` implementing `Fixed`/`Hinge`/`Distance`/`SixDOF` Jolt builders (`LocalToEntity` COM subtraction + `Body::sFixedToWorld`), deterministic priority assignment, ref-counted `disabledBodyPairs_`, atomic batched controls, post-Stage-3 Lagrange-multiplier break evaluation, and `DebugFlagJoints` wireframe segments.
   - Wire `OnContactValidate` pair suppression, body-destroy auto-detachment, and post-Stage-3 break checks into `src/physics/src/physics_world.cpp`; add native T10a tests in `tests/physics/physics_p4a_tests.cpp` and verify `module_boundary_tests.cpp` clean.
2. **M2 — Additive C ABI `v1.40` (`src/runtime/capi/`, `tests/runtime/capi/`, `tests/tools/project_model/`, Spec R2, ADR 0390 D3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `39u -> 40u` (or next free additive minor `1.N`) in `atlantis_runtime_capi.h` while freezing `v1.34`–`v1.39`.
   - Append C11 `v1.40` structs (`AtlantisPhysicsJointHandle` 16 B, `CreateDescV1` 256 B, `ControlV1` 112 B, `StateV1` 128 B) and 4 standalone zero-GPU exports (`atlantis_physics_joint_{create,destroy,set_controls,read_states}`) in `physics_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.40.`).
3. **M3 — Managed `Atlantis.Engine` Joint APIs, Scene Components & Two-Pass Sync (`src/csharp/`, Spec R3, ADR 0390 D4):**
   - Add flat C11 `FixedJoint3D` (`56 B`), `HingeJoint3D` (`112 B`), and `DistanceJoint3D` (`68 B`) in `Physics3DComponents.cs`, register in `SceneComponents.cs` (`BuiltInComponents` 11 → 14) + semantic validation, and update built-in count assertions (`Program.cs`, `GameplayComponentsAuthoringTests.cs`).
   - Extend `Native/NativePhysics{Types,Methods,Bridge}.cs` (`RequiredP4AAbiMinor = 40u`, layout parity checks, zero-alloc scratch buffers), `Physics3DTypes.cs` (`Physics3DJointHandle`, `Joint3DCreateDesc`, `Joint3DControl`, `Physics3DJointState`, `PhysicsJointBrokenEvent`, `IPhysics3DView`), `Physics3DHost.cs` (joint slot table, batched controls, post-step `ReadJointStates` + `PhysicsJointBrokenEvent` emission), and `Physics3DSceneSync.cs` (two-pass Pass 1 bodies/characters → Pass 2 joints, `PHYS401`/`PHYS402`, transactional rollback).
4. **M4 — Zero-Jolt `Atlantis.Editor.Model` & `Atlantis.Editor` Support (`src/editor_app/`, Spec R3, ADR 0390 D4):**
   - Register `FixedJoint3D`, `HingeJoint3D`, and `DistanceJoint3D` schemas/defaults/validators in `GameplaySchemaInspectorModel.cs` & `GameplayComponentsDocument.cs`, add anchor/connector/hinge-axis/limit-arc wireframe rendering in `PhysicsColliderOverlay.cs`, and add T10d tests in `PhysicsColliderEditorTests.cs` & `GameplayComponentsAuthoringTests.cs`.
5. **M5 — Standalone `PhysicsJointsPlayground` Sample, T10 & T9 Multi-Platform Verification (`examples/csharp/PhysicsJointsPlayground/`, `tests/csharp/`, Spec R4, ADR 0390 D5):**
   - Create standalone `examples/csharp/PhysicsJointsPlayground/` (`atlantis.project.json`, `assets/`, `gameplay/scenes/`, `replays/joints_p4a_door_and_bridge.atlantis-replay.jsonl`, `src/{GameLogic,Launcher}/`) exercising character-pushed + motorized `HingeJoint3D` door, breakable `FixedJoint3D` latch, `DistanceJoint3D` spring pendulum, and runtime `SixDOF` bridge gate.
   - Add `tests/csharp/Atlantis.Engine.Tests/Physics3DP4ATests.cs` and CTests `physics3d-p4a-joints-and-sync` (`csharp;physics3d`) + `physics3d-p4a-playground-live` (`csharp;physics3d;gpu`).
   - Verify Windows Release (and Debug if `/bigobj` fixed on `main`), Editor tests, T9 P0–P3 & untouched legacy suites, relocated Windows SDK (`v1.40.0`) + zero-SDK `PhysicsJointsPlayground` publish, Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` P4-A compile & 24 `atlantis_physics_*` exports, and performance gate check.
6. **M6 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and Spec 0356 / ADR 0390 / Plan 0356 status/checklists; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `CMakeLists.txt`, `include/atlantis/physics/{physics_types,physics_world}.h`, `src/physics_world.cpp`, `src/joint_constraints.{h,cpp}` (new)
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`
- **Managed Engine (`src/csharp/`):** `Atlantis.Engine/{Physics3DComponents.cs,SceneComponents.cs,Physics3DTypes.cs,Physics3DHost.cs,Physics3DSceneSync.cs,Native/NativePhysics{Types,Methods,Bridge}.cs}`
- **Editor App (`src/editor_app/`):** `Atlantis.Editor.Model/{GameplaySchemaInspectorModel.cs,GameplayComponentsDocument.cs,PhysicsColliderOverlay.cs}`, `tests/Atlantis.Editor.Tests/{GameplayComponentsAuthoringTests.cs,PhysicsColliderEditorTests.cs}`
- **Standalone Sample (`examples/csharp/PhysicsJointsPlayground/`):** `atlantis.project.json`, `assets/**`, `gameplay/scenes/**`, `replays/joints_p4a_door_and_bridge.atlantis-replay.jsonl`, `src/{GameLogic,Launcher}/**` (all new)
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p4a_tests.cpp (new)}`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs,Physics3DP4ATests.cs (new)}}`
- **Docs (at M6):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0356-physics3d-p4a-joints-and-constraints.md`, `docs/adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md`

## Sequencing & Dependencies

`M1 (Atlantis::Physics Constraints & Break Detection)` -> `M2 (C ABI v1.40)` -> `M3 (Atlantis.Engine Joint APIs, Scene Components & Two-Pass Sync)` -> `M4 (Zero-Jolt Editor Inspector & Joint Wireframes)` -> `M5 (PhysicsJointsPlayground sample, T10 & T9 multi-platform)` -> `M6 (Docs & PR)`.

## Verification Checklist

- [x] **T10a — Native constraints (`tests/physics/`):** `Fixed` rigidity & breakable `BreakForce`/`BreakTorque` + `JustBroke`, `Hinge` limits/soft-spring/friction/Velocity & Position motors + world-anchored door, `Distance` rigid & damped spring oscillation, `SixDOF` per-axis Fixed/Limited/Free + Cone/Pyramid swing + motors, `DisableConnectedCollision` ref-count & post-break collision restoration, body-destroy auto-detachment, `LocalCenter != 0` `LocalToEntity` pivot accuracy, `DebugFlagJoints` segments, and `module_boundary_tests.cpp` clean (`physics:*` 21/21 PASS on Windows Release/Debug & Linux GCC 13).
- [x] **T10b — C ABI `v1.42` (`tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks (`v1.42`, checks `366..381`) & 24 `atlantis_physics_*` exports; frozen `v1.34`–`v1.41` pass; standalone zero-GPU `v1.42` joint lifecycle/motor/break/reread test (246 assertions in 5 `[physics3d]` cases PASS on Windows & Linux); `project_model` `1.42.` ABI probe PASS.
- [x] **T10c — Managed binding, events & `PhysicsJointsPlayground` parity (`tests/csharp/`):** `FixedJoint3D`/`HingeJoint3D`/`DistanceJoint3D` `atlantis.scene_components/1` (14 built-ins) + `Atlantis.ComponentsCli` + two-pass `SyncFromScene` (`PHYS401`/`PHYS402` + rollback), `PhysicsJointBrokenEvent` on `IEventBus`, `0 B/tick` steady-state managed allocation, 3× zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`, `DebugDrawFlags.Joints`) 0-divergence parity (hinged door push/motor close, breakable latch event, spring pendulum, 6DOF gate), and zero-SDK `atlantis_project publish` parity.
- [x] **T10d — Zero-Jolt Editor (`src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for all 3 joint components (incl. nil world-anchor `ConnectedEntity`), joint anchor/axis/limit/coil wireframe generation & self-link red highlight in `PhysicsColliderOverlay`, and zero-Jolt verification (`editor_app` 5/5 non-bistro PASS).
- [x] **T9 — P0–P3 & legacy preservation:** P0 T1–T5, P1 T6, P2 T7, P3 T8 (`RuinsAdventurePhysics3D`), `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless) green with 0 diff on baseline samples.
- [x] **Multi-platform, packaging & gate:** Windows Release (58/58) + Debug native `physics:*` (21/21) + relocated SDK (`v1.42.0`) + zero-SDK `PhysicsJointsPlayground.exe` (`ATLANTIS_VVL_FATAL=1`), Linux x64 GCC 13 + `lavapipe` Fatal-VVL (48/48 + 246 CAPI assertions), Android `arm64-v8a` Clang 21 `-Werror` (`atlantis_physics` + `physics_capi.cpp.o`, 24/24 `atlantis_physics_*` exports; on-device execution pending hardware), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the P4-A PR commit(s) cleanly: C ABI `v1.40` is strictly additive over `v1.39`, `examples/csharp/PhysicsJointsPlayground/` is self-contained, and P0–P3 plus legacy workflows remain untouched. Scenes authored with `FixedJoint3D`/`HingeJoint3D`/`DistanceJoint3D` fail cleanly in `Atlantis.ComponentsCli` / schema signature checks if rolled back.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with the same determinism scope delta as P0–P3: cross-platform bit-exact lockstep across Windows/Linux/Android remains deferred to P5 (P4-A verifies same-platform, same-build exact reproducibility on each verified platform).
