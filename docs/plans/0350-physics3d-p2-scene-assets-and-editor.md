# Plan 0350: 3D Physics Scene Components, Complex Collision Assets & Editor Tooling (P2)

- **Spec:** [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved via [PR #779](https://github.com/slmao/Atlantis/pull/779) (`5906b43b`) — M1–M7 implementation authorized and verified

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md) requirements and [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) decisions rather than restating them.

## Objective

Implement P2 of Atlantis's Jolt 3D physics integration: complex shapes (`ConvexHull`, simplified `StaticTriangleMesh`, `HeightField`, `StaticCompound`), `LocalCenter` (origin vs COM) & scale/shear validation, derived offline `.aphysshape` cooking with strict invalidation in `atlantis_asset_cooker` / `atlantis_project`, built-in `atlantis.scene_components/1` + hierarchy binding & transactional rollback, additive C ABI `v1.36` + RenderGraph debug lines, zero-Jolt Editor Inspector/Undo/wireframes, and full T7/T9 verification across Windows, Linux CI, and Android.

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` Complex Shapes, Binary Cache & Debug Extraction (Spec R1, ADR 0384 D2–D3):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `ShapeKind::{ConvexHull, TriangleMesh, HeightField, Compound}`, `ShapeHandle`, `ShapeCookDesc`, `SubShapeDesc`, `PhysicsCommandV3` (`localCenter[3]`, `shapeHandle`), `DebugLineSegment`, `DebugDrawOptions`, and `cookShape` / `createShapeFromBlob` / `destroyShape` / `applyCommandsV3` / `extractDebugSegments`.
   - Add `src/physics/src/shape_cooking.{h,cpp}` implementing deterministic mesh simplification (`simplifyTargetRatio`), Jolt `ConvexHull`/`Mesh`/`HeightField`/`StaticCompound`/`RotatedTranslated`/`Scaled` builders, versioned `.aphysshape` envelope (`APHYS1\0\0` + Jolt commit/precision/layer fingerprint + source/config SHA-256) around `JPH::Shape::SaveWithChildren`/`sRestoreWithChildren`, and pure-CPU `extractDebugSegments`.
   - Wire `ShapeHandle` table and `applyCommandsV3` into `src/physics/src/physics_world.cpp`; add native T7a tests in `tests/physics/physics_p2_tests.cpp` and confirm `module_boundary_tests.cpp` stays clean.
2. **M2 — Additive C ABI `v1.36` & RenderGraph Debug Lines (Spec R4, ADR 0384 D4):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `35u -> 36u` (or next additive minor `1.N` if claimed on `main`) in `atlantis_runtime_capi.h` while freezing all `v1.34`/`v1.35` structs & 10 physics exports.
   - Add C11 `v1.36` structs and 7 exports (`atlantis_physics_cook_shape`, `atlantis_physics_shape_create_from_blob`, `atlantis_physics_shape_destroy`, `atlantis_physics_apply_commands_v3`, `atlantis_physics_extract_debug_lines`, `atlantis_rt_set_debug_lines`, `atlantis_rt_get_entity_parent`) in `physics_capi.cpp` and `runtime_capi.cpp` (wiring `atlantis_rt_set_debug_lines` into `RuntimeApplication::enableViewportOverlay` + `setViewportOverlay`).
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.36.`).
3. **M3 — Offline Cooking Cache, Hierarchy Index & Project Pipeline (Spec R2–R3, ADR 0384 D1–D2):**
   - Extend `src/tools/project_model/{include/atlantis/tools/project_model/project_diagnostics.h,src/project_diagnostics.cpp}` with optional `parentGuid` in `SceneNodeIndexEntry` and `MeshCollider3D`/`HeightFieldCollider3D` `AssetGuid` validation + deletion-impact tracking.
   - Privately link `Atlantis::Physics` (when `ATLANTIS_ENABLE_PHYSICS3D=ON`) into `atlantis_asset_cooker_lib` and add `src/tools/asset_cooker/physics_cook_command.{h,cpp}` + `cook-physics` dispatch in `main.cpp` to produce `cooked/physics_shapes/*.aphysshape` + `cooked/physics_shapes_manifest.json` with fingerprint/content/config invalidation and orphan pruning.
   - Wire `cook-physics` into `src/tools/project_cli/src/project_cli.cpp` for `build`, `test`, `playtest`, and `publish`; add T7b tests in `tests/tools/asset_cooker/physics_cook_command_tests.cpp` and `tests/tools/project_model/project_model_tests.cpp`.
4. **M4 — Managed `Atlantis.Engine` Built-In Scene Binding, Hierarchy Sync & Migration (Spec R2, R4, R6, ADR 0384 D1, D3–D4):**
   - Update `Physics3DComponents.cs` (flatten `Rigidbody3D` material fields keeping `Material` property helper; add `LocalCenter` to Box/Sphere/Capsule; add `MeshCollider3D` & `HeightFieldCollider3D`), register all 7 built-in components in `SceneComponents.cs` (`BuiltInComponents`), and support optional `"parent"` in `SceneManifestEntityEntry` + `Atlantis.ComponentsCli`.
   - Extend `Native/NativePhysics{Types,Methods,Bridge}.cs`, `Native/NativeRuntimeBridge.cs`, `Interfaces.cs`, `Physics3DTypes.cs`, `Physics3DHost.cs`, `GameHost.cs`, and `InputReplay.cs` with `v1.36` shape loading (`Physics3DShapeManifest`), `SyncFromScene` (parent-child transforms, compound folding, `PHYS201`–`PHYS206` entity diagnostics, transactional scene-switch rollback), runtime debug wireframe forwarding, and explicit `Physics3DMigration.ConvertLegacyColliders(...)`.
   - Update P1 layout offset check in `tests/csharp/Atlantis.Engine.Tests/Physics3DP1Tests.cs` (`Rigidbody3D.Friction`).
5. **M5 — Zero-Jolt Editor Inspector, Undo/Redo & Collider Wireframes (Spec R5, ADR 0384 D1, D5):**
   - Add all 7 built-in 3D physics schemas/defaults/validators in `src/editor_app/Atlantis.Editor.Model/{GameplaySchemaInspectorModel.cs,GameplayComponentsDocument.cs}` and typed Inspector editors in `src/editor_app/Atlantis.Editor/GameplayComponentsInspectorControl.cs`.
   - Add pure-managed `src/editor_app/Atlantis.Editor.Model/PhysicsColliderOverlay.cs` (Box/Sphere/Capsule/Mesh `.amesh`/HeightField/legacy wireframes, zero Jolt) and compose into `EditorWorker.Viewport.cs` `SendOverlay` + Viewport `Physics Colliders` toggle in `MainWindow.{Viewport,GameplayComponents}.cs`.
   - Add headless Editor tests in `src/editor_app/tests/Atlantis.Editor.Tests/PhysicsColliderEditorTests.cs` (zero-DLL add/edit/Undo/Redo/save/reload, wireframe alignment, invalid-transform red highlight, zero Jolt reference check).
6. **M6 — Distributable P2 Collision Level, T7 & T9 Multi-Platform Verification (Spec R6–R7):**
   - Add compact P2 collision-level fixture/tests in `tests/csharp/Atlantis.Engine.Tests/Physics3DP2Tests.cs` + `tests/csharp/CMakeLists.txt` (`physics3d-p2-scene-and-cooking`, `physics3d-p2-level-live` under `csharp;physics3d;gpu`) covering `TriangleMesh`, `HeightField`, `ConvexHull`, `Compound`, `LocalCenter`, scaling/shear errors, scene-switch rollback, cache invalidation, runtime RenderGraph debug lines (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), and Live vs zero-GPU `ReplayRunner` + relocated SDK + zero-SDK publish parity.
   - Run Windows x64 Debug/Release, Editor tests, T9 legacy + P0/P1 suites, relocated Windows SDK (`v1.36.0`) + zero-SDK publish, Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` `.so` build & 15 `atlantis_physics_*` exports, and performance gate check.
7. **M7 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md` (documenting `atlantis_asset_cooker` private `Atlantis::Physics` link, C ABI `v1.36`, zero-Jolt Editor wireframe), `docs/specs/README.md`, and Spec/ADR/Plan status metadata; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `CMakeLists.txt`, `include/atlantis/physics/{physics_types,physics_world}.h`, `src/physics_world.cpp`, `src/shape_cooking.{h,cpp}` (new)
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`, `src/runtime_capi.cpp`
- **Tools (`src/tools/`):** `asset_cooker/{CMakeLists.txt,main.cpp,physics_cook_command.{h,cpp}}`, `project_model/{include/atlantis/tools/project_model/project_diagnostics.h,src/project_diagnostics.cpp}`, `project_cli/src/project_cli.cpp`
- **Managed Engine & CLI (`src/csharp/`):** `Atlantis.Engine/{Interfaces.cs,SceneComponents.cs,Physics3DComponents.cs,Physics3DTypes.cs,Physics3DHost.cs,Physics3DSceneSync.cs (new),GameHost.cs,InputReplay.cs,Native/NativePhysics{Types,Methods,Bridge}.cs,Native/NativeRuntimeBridge.cs}`, `Atlantis.ComponentsCli/Program.cs`
- **Editor App (`src/editor_app/`):** `Atlantis.Editor.Model/{GameplaySchemaInspectorModel.cs,GameplayComponentsDocument.cs,PhysicsColliderOverlay.cs (new)}`, `Atlantis.Editor/{GameplayComponentsInspectorControl.cs,MainWindow.GameplayComponents.cs,MainWindow.Viewport.cs,Session/EditorWorker.Viewport.cs}`, `tests/Atlantis.Editor.Tests/{Program.cs,PhysicsColliderEditorTests.cs (new)}`
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p2_tests.cpp (new)}`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/asset_cooker/{CMakeLists.txt,physics_cook_command_tests.cpp (new)}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs,Physics3DP1Tests.cs,Physics3DP2Tests.cs (new)}}`
- **Docs (at M7):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0350-physics3d-p2-scene-assets-and-editor.md`, `docs/adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md`

## Sequencing & Dependencies

`M1 (Atlantis::Physics complex shapes & cache)` -> `M2 (C ABI v1.36 & RenderGraph debug lines)` -> `M3 (asset_cooker cook-physics, project_model & project_cli)` -> `M4 (Atlantis.Engine scene sync, hierarchy & migration)` -> `M5 (Zero-Jolt Editor Inspector & collider wireframes)` -> `M6 (T7 distributable level, T9 legacy & multi-platform)` -> `M7 (Docs & PR)`.

## Verification Checklist

- [x] **T7a — Native complex shapes, COM, scaling/shear & cache (`tests/physics/`):** `ConvexHull`, simplified `TriangleMesh`, `HeightField`, `StaticCompound`, `LocalCenter` (origin vs COM), valid/invalid scale & shear errors, `.aphysshape` round-trip & invalidation, `extractDebugSegments`, and `module_boundary_tests.cpp` clean.
- [x] **T7b — C ABI `v1.37` (bumped additively from `v1.36` per Spec 0350 R4), offline cooker & project diagnostics (`tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.37` (15 physics + 2 runtime exports); frozen `v1.34`/`v1.35`/`v1.36` pass; `cook-physics` cache reuse, source/config/fingerprint invalidation, stale pruning; `project_model` `1.37.` + broken collision-asset refs & deletion impact.
- [x] **T7c — Managed scene binding, rollback, debug lines & Live/Headless/Publish parity (`tests/csharp/`):** All 7 built-in components round-trip through `atlantis.scene_components/1` + `Atlantis.ComponentsCli`, hierarchy/compound folding, `PHYS201`–`PHYS206` diagnostics, failed scene-switch rollback preserving prior world, explicit legacy migration, RenderGraph debug lines (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), and Live vs zero-GPU `ReplayRunner` + zero-SDK publish parity on the distributable P2 collision level.
- [x] **T7d — Zero-Jolt Editor authoring & wireframes (`src/editor_app/tests/`):** Zero-DLL Inspector add/edit/remove for all 7 built-in 3D physics components, `CombinedUndoRouter` Undo/Redo, atomic Save/Reload, `PhysicsColliderOverlay` wireframe-to-model alignment & invalid-transform highlight, and zero Jolt linkage verification.
- [x] **T9 — P0, P1 & legacy preservation:** P0 T1–T5 (`PhysicsPlayground` 600-tick + 1,000-box `0 B/tick`), P1 T6, `csharp: rules`, and legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront`) remain green with untouched baselines.
- [x] **Multi-platform, packaging & gate:** Windows Debug/Release + relocated SDK (`v1.37.0`) + zero-SDK publish, Linux x64 GCC 13 + `lavapipe` Fatal-VVL (local verified; GitHub Actions CI runs on PR), Android `arm64-v8a` `.so` build & 17/17 dynamic exports (`15 atlantis_physics_*` + `atlantis_rt_set_debug_lines` + `atlantis_rt_get_entity_parent`; on-device execution pending hardware), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the P2 PR commit(s) cleanly: C ABI `v1.36` and `cook-physics` are strictly additive over P1 `v1.35`, `.aphysshape` files are derived build artifacts under `cooked/physics_shapes/`, and legacy `BoxCollider`/`TriggerBox` plus P0/P1 workflows remain untouched. Projects authored with P2 scene components will fail cleanly in `Atlantis.ComponentsCli` / schema signature check if rolled back, preventing silent collision loss.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with the same determinism scope delta as P0/P1: cross-platform bit-exact lockstep across Windows/Linux/Android remains deferred to P5 (P2 verifies same-platform, same-build exact reproducibility on each verified platform).
