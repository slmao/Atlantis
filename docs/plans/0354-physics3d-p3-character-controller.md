# Plan 0354: 3D Physics Character Controller, Moving Platforms, Root Motion & `RuinsAdventure` Migration Sample (P3)

- **Spec:** [Spec 0354](../specs/0354-physics3d-p3-character-controller.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved in [PR #783](https://github.com/slmao/Atlantis/pull/783) (2026-12-29); additive C ABI minor bumped to `v1.39` per Spec R2 after [PR #785](https://github.com/slmao/Atlantis/pull/785) claimed `v1.38` on `main`.

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0354](../specs/0354-physics3d-p3-character-controller.md) requirements and [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) decisions rather than restating them.

## Objective

Implement P3 of Atlantis's Jolt 3D physics integration: native `JPH::CharacterVirtual` feet-anchored capsule with deterministic inner rigid-body proxy, 4-stage `step()` sequencing (kinematic platforms -> characters -> rigid bodies -> deduplicated Contact/Trigger reconciliation), slopes/stairs/stick-to-floor/jump-buffer/coyote-time/teleport/box-pushing/Root-Motion feedback, additive C ABI `v1.38`, built-in `CharacterController3D` (`72 B`) with zero-Jolt Editor Inspector/wireframe, and standalone `examples/csharp/RuinsAdventurePhysics3D/` verified across T8/T9 and Windows/Linux/Android.

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` `CharacterVirtual`, Inner Proxy & 4-Stage Step (`src/physics/`, `tests/physics/`, Spec R1, ADR 0388 D1–D2):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `CharacterHandle`, `CharacterGroundState`, `CharacterCreateDesc`, `CharacterControlInput`, `CharacterTeleportDesc`, `CharacterState`, `CharacterStateFlags`, and `createCharacter` / `destroyCharacter` / `setCharacterControls` / `teleportCharacter` / `readCharacterStates`.
   - Add `src/physics/src/character_controller.{h,cpp}` implementing feet-anchored capsule & inner rigid-body proxy, `P3CharacterContactListener`, `JPH::CharacterVsCharacterCollisionSimple`, coyote/jump-buffer timers, moving-platform velocity inheritance, slope clamping, `ExtendedUpdate` (step-up + stick-to-floor), `RefreshContacts` teleport, and capsule debug wireframe extraction.
   - Integrate the 4-stage pipeline and unified Contact/Trigger deduplication into `src/physics/src/physics_world.cpp`; add native T8a tests in `tests/physics/physics_p3_tests.cpp` and verify `module_boundary_tests.cpp` stays clean.
2. **M2 — Additive C ABI `v1.38` (`src/runtime/capi/`, `tests/runtime/capi/`, `tests/tools/project_model/`, Spec R2, ADR 0388 D3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `37u -> 38u` (or next additive minor `1.N` if claimed on `main`) in `atlantis_runtime_capi.h` while freezing `v1.34`–`v1.37`.
   - Append C11 `v1.38` structs (`AtlantisPhysicsCharacterHandle` 16 B, `CreateDescV1` 120 B, `ControlV1` 88 B, `TeleportV1` 64 B, `StateV1` 216 B) and 5 exports (`atlantis_physics_character_{create,destroy,set_controls,teleport,read_states}`) in `physics_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.38.`).
3. **M3 — Managed `Atlantis.Engine` `CharacterController3D`, `IPhysics3DView`, Scene Sync & Root Motion (`src/csharp/`, Spec R3, ADR 0388 D4):**
   - Add flat C11 `CharacterController3D` (`72 B`) in `Physics3DComponents.cs`, register in `SceneComponents.cs` (`BuiltInComponents` 10 -> 11) + semantic validation, and update legacy built-in count assertions (`Program.cs`, `GameplayComponentsAuthoringTests.cs`).
   - Extend `Native/NativePhysics{Types,Methods,Bridge}.cs` (`RequiredP3AbiMinor = 38u`, layout parity checks, zero-alloc scratch buffers), `Physics3DTypes.cs` (`Character3D*`, `CharacterRootMotionDelta`, `CharacterLocomotionFeedback`, `CharacterAnimationBridge`), `Physics3DHost.cs`, and `Physics3DSceneSync.cs` (binding `CharacterController3D`, validating `PHYS301`/`PHYS302`, auto-syncing feet poses to `IWorldView`).
4. **M4 — Zero-Jolt `Atlantis.Editor.Model` & `Atlantis.Editor` Support (`src/editor_app/`, Spec R3, ADR 0388 D4):**
   - Register `CharacterController3D` schema/defaults/validators in `GameplaySchemaInspectorModel.cs` & `GameplayComponentsDocument.cs`, add feet-anchored capsule wireframe rendering in `PhysicsColliderOverlay.cs`, and add T8d tests in `PhysicsColliderEditorTests.cs`.
5. **M5 — Standalone `RuinsAdventurePhysics3D` Sample, T8 & T9 Multi-Platform Verification (`examples/csharp/RuinsAdventurePhysics3D/`, `tests/csharp/`, Spec R4, ADR 0388 D5):**
   - Create standalone `examples/csharp/RuinsAdventurePhysics3D/` (`atlantis.project.json`, `assets/`, `gameplay/scenes/`, `replays/ruins_p3_clear_and_respawn.atlantis-replay.jsonl`, `src/GameLogic/`, `src/Launcher/`) exercising slopes, stairs, moving platform, pushable crate, collect-once crystals, checkpoint/hazard respawn, exit victory, character raycast, and locomotion animation feedback.
   - Add `tests/csharp/Atlantis.Engine.Tests/Physics3DP3Tests.cs` and CTests `physics3d-p3-character-and-sync` (`csharp;physics3d`) + `physics3d-p3-ruins-live` (`csharp;physics3d;gpu`).
   - Verify Windows Debug/Release, Editor tests, T9 untouched legacy suites (incl. untouched `examples/csharp/RuinsAdventure/`), relocated Windows SDK (`v1.38.0`) + zero-SDK `RuinsAdventurePhysics3D` publish, Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` `.so` build & 20 `atlantis_physics_*` exports, and performance gate check.
6. **M6 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and Spec 0354 / ADR 0388 / Plan 0354 status/checklists; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `CMakeLists.txt`, `include/atlantis/physics/{physics_types,physics_world}.h`, `src/physics_world.cpp`, `src/character_controller.{h,cpp}` (new)
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`
- **Managed Engine (`src/csharp/`):** `Atlantis.Engine/{Physics3DComponents.cs,SceneComponents.cs,Physics3DTypes.cs,Physics3DHost.cs,Physics3DSceneSync.cs,Native/NativePhysics{Types,Methods,Bridge}.cs}`
- **Editor App (`src/editor_app/`):** `Atlantis.Editor.Model/{GameplaySchemaInspectorModel.cs,GameplayComponentsDocument.cs,PhysicsColliderOverlay.cs}`, `tests/Atlantis.Editor.Tests/{GameplayComponentsAuthoringTests.cs,PhysicsColliderEditorTests.cs}`
- **Standalone Sample (`examples/csharp/RuinsAdventurePhysics3D/`):** `atlantis.project.json`, `assets/**`, `gameplay/scenes/**`, `replays/ruins_p3_clear_and_respawn.atlantis-replay.jsonl`, `src/{GameLogic,Launcher}/**` (all new; legacy `examples/csharp/RuinsAdventure/` untouched)
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p3_tests.cpp (new)}`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs,Physics3DP3Tests.cs (new)}}`
- **Docs (at M6):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0354-physics3d-p3-character-controller.md`, `docs/adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md`

## Sequencing & Dependencies

`M1 (Atlantis::Physics CharacterVirtual & 4-stage step)` -> `M2 (C ABI v1.38)` -> `M3 (Atlantis.Engine CharacterController3D, APIs & Root Motion)` -> `M4 (Zero-Jolt Editor Inspector & capsule wireframe)` -> `M5 (RuinsAdventurePhysics3D sample, T8 & T9 multi-platform)` -> `M6 (Docs & PR)`.

## Verification Checklist

- [x] **T8a — Native `CharacterVirtual` behavior (`tests/physics/`):** Walkable (`30°`) vs steep (`60°`) slopes around `45°` threshold, stair step-up (`0.25 m`) vs tall ledge (`0.60 m`), stick-to-floor on descending slope, kinematic moving-platform carry & jump-off momentum, dynamic crate pushing, jump buffer + coyote time + air control, teleport/respawn clearing stale contacts/velocity, `Raycast`/`Overlap`/`ShapeCast` hitting inner proxy & respecting `IgnoreEntity`, deduplicated `CharacterContactListener` + Trigger events, Root Motion desired vs actual wall-clamped displacement, and `module_boundary_tests.cpp` clean (`physics:*` 18/18 PASS on Windows Debug/Release & Linux x64).
- [x] **T8b — C ABI `v1.39` (`tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.39` structs & 20 `atlantis_physics_*` exports; frozen `v1.34`–`v1.38` pass; standalone zero-GPU `v1.39` character test (`[physics3d]` 134 assertions in 4 test cases); `project_model` `1.39.` ABI probe (12/12 PASS).
- [x] **T8c — Managed binding, Root Motion & `RuinsAdventurePhysics3D` Live/Headless/Publish parity (`tests/csharp/`):** `CharacterController3D` `atlantis.scene_components/1` + `Atlantis.ComponentsCli` + `SyncFromScene` (`PHYS301`/`PHYS302`), `CharacterAnimationBridge` wall-stop feedback, 3x zero-GPU `ReplayRunner` vs Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) 0-divergence parity (full clear `cleared=True`, `crystals=3/3`, `respawns=1`, `crateX=36.92`, `rayHits=21`, `steadyAlloc=0 B`), and zero-SDK `atlantis_project publish` parity.
- [x] **T8d — Zero-Jolt Editor (`src/editor_app/tests/`):** Zero-DLL Inspector add/edit/Undo/Redo/Save/Reload for `CharacterController3D`, feet-anchored capsule wireframe alignment in `PhysicsColliderOverlay`, and zero-Jolt assembly/source verification (`editor_app` 5/5 PASS).
- [x] **T9 — P0, P1, P2 & legacy preservation:** P0 T1–T5, P1 T6, P2 T7, `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless) pass with untouched baselines (`git diff` on `examples/csharp/RuinsAdventure/` empty).
- [x] **Multi-platform, packaging & gate:** Windows Release 57/57 + relocated SDK (`v1.39.0`) + zero-SDK `RuinsAdventurePhysics3D` publish (`VVL=0`), Linux x64 GCC 13 + `lavapipe` Fatal-VVL 48/48, Android `arm64-v8a` P3 targets (`libatlantis_physics.a` + `physics_capi.cpp.o` 20/20 `atlantis_physics_*` exports; pre-rebase `libatlantis_runtime_capi.so` linked 20/20 exports, while post-rebase `origin/main` PR #785/#786 introduced pre-existing base build breaks in `src/runtime/src/decal_host.cpp:681` and Windows Debug `src/runtime/src/runtime_application.cpp` C1128 disclosed in PR; on-device Android execution pending hardware), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the P3 PR commit(s) cleanly: C ABI `v1.38` is strictly additive over `v1.37`, `examples/csharp/RuinsAdventurePhysics3D/` is self-contained, and legacy `CharacterController`, `PhysicsWorld`, `RuinsAdventure`, and P0–P2 workflows remain untouched. Scenes authored with `CharacterController3D` fail cleanly in `Atlantis.ComponentsCli` / schema signature check if rolled back.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with the same determinism scope delta as P0–P2: cross-platform bit-exact lockstep across Windows/Linux/Android remains deferred to P5 (P3 verifies same-platform, same-build exact reproducibility on each verified platform).
