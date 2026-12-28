# Plan 0348: 3D Physics Gameplay Core (P1 — Kinematic, Shapes, Filtering, Queries, CCD & Events)

- **Spec:** [Spec 0348](../specs/0348-physics3d-p1-gameplay-core.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-28, [PR #774](https://github.com/slmao/Atlantis/pull/774) merged; M1–M6 implementation authorized)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0348](../specs/0348-physics3d-p1-gameplay-core.md) requirements and [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md) decisions rather than restating them.

## Objective

Implement P1 of Atlantis's Jolt 3D physics integration: Kinematic bodies (`MoveKinematic`), Sphere/Capsule/rotated Box shapes, `PhysicsMaterial3D` & `gravityFactor`, full 32-bit bidirectional layer/mask filtering, `AddForce`/`SetVelocity`, `LinearCast` CCD, batched deterministic spatial queries (`Raycast`/`Overlap`/`ShapeCast`), and deterministic Contact & Trigger events published to `IEventBus` over additive C ABI `v1.35`, verified across Windows, Linux CI, and Android without regressing P0 or legacy samples.

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` P1 Core & Unit Tests (R1–R4, ADR 0382 D1/D3):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `MotionType::Kinematic`, `ShapeKind` (`Box`/`Sphere`/`Capsule`), `MotionQuality` (`Discrete`/`LinearCast`), `PhysicsCommandV2` (unified `CreateBody`, `AddForce`, `SetVelocity`, `MoveKinematic`, `DestroyBody`, `SetBodyEnabled`, `AddImpulse`, `Teleport`), query types (`PhysicsQuery`, `PhysicsQueryHit`, `PhysicsQueryRange`), event types (`PhysicsEvent`, `PhysicsEventKind`), and `PhysicsWorld::{applyCommandsV2, queryBatch, readEvents}` (preserving P0 `applyCommands` intact).
   - Implement in `src/physics/src/physics_world.cpp`: 3-ObjectLayer/2-BroadPhaseLayer mapping + shared `BitmaskGroupFilter` over `JPH::CollisionGroup`; `SphereShape`/`CapsuleShape` + `LinearCast` + `gravityFactor` + `isTrigger`; deferred `MoveKinematic` and 1-step `AddForce` inside `step(fixedDt)`; `NarrowPhaseQuery` batched `Raycast`/`Overlap`/`ShapeCast` with `QueryBodyFilter` and deterministic sorting; non-reentrant `P1ContactListener`, deferred `BodyID` identity retention, multi-subshape deduplication, end-of-step trigger overlap diffing, and Exit-before-Enter event sorting.
   - Add native P1 tests in `tests/physics/physics_p1_tests.cpp` (registered under CTest label `physics3d`) covering all native T6 cases and verify `module_boundary_tests.cpp` remains clean.
2. **M2 — Additive C ABI `v1.35` & Conformance Tests (R5, ADR 0382 D2):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `34u -> 35u` (or next additive minor `1.N` if claimed on `main`) in `atlantis_runtime_capi.h` while keeping all `v1.34` structs and 7 exports frozen.
   - Append `AtlantisPhysicsCommandV2` (184 B), `AtlantisPhysicsQueryV1` (120 B), `AtlantisPhysicsQueryHitV1` (88 B), `AtlantisPhysicsQueryRangeV1` (8 B), `AtlantisPhysicsEventV1` (136 B), and 3 exports (`atlantis_physics_apply_commands_v2`, `atlantis_physics_query_batch`, `atlantis_physics_read_events`).
   - Implement bindings & `static_assert` layout guards in `src/runtime/capi/src/physics_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` (C11 compile/layout/linkage, standalone zero-GPU `v1.35` command/query/event fault & buffer reread tests, `v1.34` compatibility) and update `tests/tools/project_model/project_model_tests.cpp` (`1.35.`).
3. **M3 — Managed `Atlantis.Engine` P1 API, Value Components & `IEventBus` Bridge (R3–R5, ADR 0382 D4–D5):**
   - Extend quarantined `src/csharp/Atlantis.Engine/Native/NativePhysics{Types,Methods,Bridge}.cs` with `v1.35` blittable structs, `[LibraryImport]` declarations, layout parity verification, and reusable caller-buffered query/event wrappers.
   - Add pure-managed C11-blittable structs in `src/csharp/Atlantis.Engine/Physics3DComponents.cs` (`PhysicsMaterial3D`, `Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D`).
   - Extend `src/csharp/Atlantis.Engine/Physics3DTypes.cs` (`PhysicsContactEvent`, `PhysicsTriggerEvent`, query descriptors/hits/ranges, extended `IPhysics3DView` & `DisabledPhysics3DView`) and `Physics3DHost.cs` (unified `V2` command batching, initial-scene flush before tick 0 queries, `ExecuteQueries`/convenience query APIs, zero-alloc `IEventBus` publication of `PhysicsContactEvent` & `PhysicsTriggerEvent` inside `StepAndSync`).
   - Wire initial-scene flush & `IEventBus` handoff cleanly in `GameHost.cs` and `InputReplay.cs`.
4. **M4 — Managed T6 Verification Suite (R6):**
   - Add `tests/csharp/Atlantis.Engine.Tests/Physics3DP1Tests.cs` (wired into `Atlantis.Engine.Tests.csproj`, `Program.cs`, and `tests/csharp/CMakeLists.txt`) registering CTests under `physics3d` (and `physics3d;gpu` for Live Vulkan):
     - `physics3d-p1-layout-and-queries`: C# `v1.35` + component layout parity, rotated box, sphere/capsule, 32-bit layer/mask filtering (including upper bits `>= 16`), equidistant tie-breaking, ignore body/entity, `includeTriggers`, `Overlap`/`ShapeCast`, pre- vs post-step query visibility.
     - `physics3d-p1-gameplay-headless`: box pushing, kinematic moving platform carrying dynamic box, thin-wall `LinearCast` CCD vs `Discrete`, sleeping trigger enter/stay/wake/exit, multi-subshape contact no-spurious-exit, same-GUID destroy+respawn Exit-before-Enter old-generation isolation, disable/destroy exit events, 3x zero-GPU `ReplayRunner` exact determinism, and `0 B/tick` steady-state managed allocation.
     - `physics3d-p1-gameplay-live` (`physics3d;gpu`): Live Vulkan vs zero-GPU `ReplayRunner` state + event parity under `ATLANTIS_VVL_FATAL=1` (`VVL = 0`).
5. **M5 — Multi-Platform, SDK, Legacy T9 & Performance Gate (R6):**
   - Run Windows x64 Debug & Release suites (`-L physics3d`, `runtime_capi` C11 + `v1.34`/`v1.35`, `project_model`, `csharp: rules`, P0 `PhysicsPlayground`, and T9 legacy suites).
   - Build and test relocated `atlantis_windows_sdk_dist` (`atlantis_doctor` `1.35.0`, `PhysicsPlayground` build/replay/publish + zero-SDK run).
   - Verify Android `arm64-v8a` NDK build/link of `libatlantis_runtime_capi.so` and all 10 `atlantis_physics_*` dynamic exports (record on-device scope separately if no hardware attached).
   - Verify Linux x64 headless build/tests in WSL2 (`lavapipe` + Fatal VVL) and GitHub Actions `linux-ci.yml`.
   - Check `atlantis_runtime --gate --applies` and run `--gate --json` if applicable.
6. **M6 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md` (`Atlantis Physics` P1 summary & C ABI `v1.35`), `docs/specs/README.md`, and Spec/ADR/Plan status metadata; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `include/atlantis/physics/{physics_types,physics_world}.h`, `src/physics_world.cpp`
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`
- **Managed Engine (`src/csharp/Atlantis.Engine/`):** `Physics3DTypes.cs`, `Physics3DComponents.cs` (new), `Physics3DHost.cs`, `GameHost.cs`, `InputReplay.cs`, `Native/NativePhysics{Types,Methods,Bridge}.cs`
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p1_tests.cpp}` (new test file), `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs,Physics3DP1Tests.cs}}`
- **Docs (at M6):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0348-physics3d-p1-gameplay-core.md`, `docs/adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md`

## Sequencing & Dependencies

`M1 (Atlantis::Physics P1 + native T6)` -> `M2 (C ABI v1.35 + C11/CAPI tests)` -> `M3 (Atlantis.Engine + components + IEventBus bridge)` -> `M4 (Managed T6 headless/Live tests)` -> `M5 (Multi-platform, SDK, T9 legacy, perf gate)` -> `M6 (Docs & PR)`.

## Verification Checklist

- [x] **T6a — Native P1 shapes, motion & filtering (`tests/physics/`):** Rotated Box, Sphere, Capsule, Kinematic moving platform & box pushing, 1-step `AddForce`, `SetVelocity`, 32-bit bidirectional layer/mask filtering (including upper bits `>= 16`), thin-wall `LinearCast` CCD, module boundary include scan clean.
- [x] **T6b — Native P1 queries & events (`tests/physics/`):** `Raycast`/`Overlap`/`ShapeCast` equidistant tie-breaking, `ignoreBody`/`ignoreEntity`, `includeTriggers`; multi-subshape contact deduplication (no spurious Exit); trigger enter -> sleep -> stay -> wake/exit; destroyed/disabled body old-generation Exit; Exit-before-Enter ordering; `BufferTooSmall` non-resimulating rereads.
- [x] **T6c — C ABI `v1.35` & `v1.34` parity (`tests/runtime/capi/`, `tests/tools/project_model/`):** Strict C11 compile & layout checks for all `v1.35` structs and 10 exports; standalone zero-GPU `v1.35` command/query/event tests; frozen `v1.34` regression pass; `atlantis_doctor` `1.35.` check.
- [x] **T6d — Managed T6 Live vs zero-GPU parity & zero-alloc (`tests/csharp/`):** C# `v1.35` + P1 component layout parity; box pushing, moving platform, thin-wall CCD, sleeping trigger, same-GUID destroy+respawn old-generation isolation, `IEventBus` `PhysicsContactEvent`/`PhysicsTriggerEvent` deterministic order across 3x zero-GPU `ReplayRunner` and Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) with `0 B/tick` steady-state managed allocation.
- [x] **T9 — P0 & legacy preservation:** P0 T1–T5 + `PhysicsPlayground` (`stack_impulse.atlantis-replay.jsonl`), `csharp: rules`, and legacy managed physics/samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless) remain green with untouched baselines.
- [x] **Multi-platform, packaging & gate:** Windows Debug/Release + relocated SDK (`v1.35.0`) + zero-SDK publish, Linux x64 GCC 13 + `lavapipe` Fatal-VVL (local + CI), Android `arm64-v8a` `.so` build & 10 exports (on-device execution pending hardware), docs hygiene verified, and performance gate attempted with environment/incomparable-host status disclosed in PR.

## Rollback Plan

Revert the P1 PR commit(s) cleanly: P1 is strictly additive over P0 (`AtlantisPhysicsCommandV2`, `query_batch`, `read_events`, `Physics3DComponents.cs`, `PhysicsContactEvent`/`PhysicsTriggerEvent`). C ABI `v1.34`, P0 `PhysicsPlayground`, and all legacy managed `PhysicsWorld` samples revert cleanly with zero data migration; callers requiring P1 `v1.35` APIs fail explicitly on ABI version check.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with the same P0/P1 determinism scope delta: cross-platform bit-exact lockstep across Windows/Linux/Android remains deferred to P5 (P1 verifies same-platform, same-build exact reproducibility on each verified platform).
