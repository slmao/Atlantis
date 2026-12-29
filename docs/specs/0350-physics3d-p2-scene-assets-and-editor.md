# Spec 0350: 3D Physics Scene Components, Complex Collision Assets & Editor Tooling (P2)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-28
- **Related Plan(s):** [Plan 0350](../plans/0350-physics3d-p2-scene-assets-and-editor.md)
- **Approval:** Jointly approved with Plan 0350 and ADR 0384 in [PR #779](https://github.com/slmao/Atlantis/pull/779) (`5906b43b`)
- **Related ADR(s):** [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0348](0348-physics3d-p1-gameplay-core.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), and [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Delivers **P2 (Scene Components, Complex Collision Assets, Offline Cooking & Editor Tooling)** for Atlantis's Jolt `v5.7.0` 3D physics integration: connects P1/P2 3D physics components to `atlantis.scene_components/1`, `Atlantis.ComponentsCli`, zero-user-DLL Editor Inspector, Undo/Redo, Playtest, and SDK packaging; adds `LocalCenter`, valid shape scaling, parent-child hierarchy & compound collider folding, shear/scale validation, `ConvexHull` / simplified `StaticTriangleMesh` / `HeightField` / `StaticCompound` shapes with derived offline Jolt binary caching (`.aphysshape`) and strict invalidation; and adds zero-Jolt edit-time collider wireframes plus RenderGraph runtime debug line visualization over additive **C ABI `v1.36`**.

## Motivation / Problem Statement

P0 ([PR #773](https://github.com/slmao/Atlantis/pull/773)) and P1 ([PR #776](https://github.com/slmao/Atlantis/pull/776)) provide programmatic 3D rigid bodies, queries, CCD, and deterministic `IEventBus` events, but designers and projects cannot yet author or ship 3D collision scenes end-to-end:

- P1 3D physics components are not registered in `BuiltInComponents`, `Atlantis.ComponentsCli`, or `Atlantis.Editor` (`GameplaySchemaInspectorModel`), so they cannot be authored in `.components.json`, edited in the Inspector, undone/redone, or validated on build/publish.
- P0/P1 reject non-unit body scale, local collider center offsets, and parent-child hierarchies, and cannot express multi-collider compound bodies or distinguish entity origin from geometric center of mass (COM).
- Complex level geometry (`ConvexHull`, simplified static `TriangleMesh`, terrain `HeightField`, `StaticCompound`) and deterministic offline Jolt shape cooking/caching do not exist yet.
- Neither edit-time collider wireframes in `Atlantis.Editor` nor runtime RenderGraph physics debug wireframes exist to verify collision alignment against visual meshes.

## Goals

- Bind all P1/P2 built-in 3D physics components into `atlantis.scene_components/1`, `BuiltInComponents`, `Atlantis.ComponentsCli`, zero-user-DLL `Atlantis.Editor` Inspector, `CombinedUndoRouter` Undo/Redo, Playtest, and `atlantis_project build`/`publish`.
- Support `LocalCenter`, valid positive shape scaling, parent-child hierarchy composition, automatic `StaticCompound` folding, entity origin vs COM separation, transactional scene-switch rollback, and explicit entity-level diagnostics for shear and invalid scale.
- Keep render meshes and collision sources independent; support `ConvexHull`, simplified `StaticTriangleMesh`, `HeightField`, and `StaticCompound` shapes cooked offline into derived `.aphysshape` cache files with strict automatic invalidation on Jolt version/precision/layer-schema/config/content changes.
- Provide zero-Jolt edit-time collider wireframes in `Atlantis.Editor` via existing `ViewportOverlay` and runtime debug wireframes via RenderGraph (`atlantis_rt_set_debug_lines`), without adding ad-hoc GPU paths or linking Jolt in the Editor.
- Provide an explicit opt-in legacy migration helper (`BoxCollider` / `TriggerBox` -> `BoxCollider3D`) preserving rotation/scale and `TagId` semantics without touching legacy apps or baselines.
- Verify **T7** and **T9** using a small repo-distributable collision-level scene across Editor, Live Vulkan (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), zero-GPU `ReplayRunner`, relocated SDK, zero-SDK publish, Linux CI, and Android NDK build.

## Non-Goals

- P3 `CharacterVirtual` character controller, slopes/stairs locomotion, or `RuinsAdventure` migration.
- P4 joints/constraints, ragdolls, or vehicles.
- P5 multithreaded `JobSystemThreadPool`, cross-platform bit-exact lockstep, or runtime state snapshot serialization.
- Implicit/automatic conversion of legacy `BoxCollider` or `TriggerBox` components, or altering legacy `PhysicsWorld`, `CharacterController`, or legacy sample baselines.
- Adding Jolt linkage to `Atlantis.Editor` / `Atlantis.Editor.Model`, or committing derived `.aphysshape` binaries to version control / `asset_catalog.txt`.
- Making Bistro a mandatory automated CI fixture (Bistro remains optional manual inspection only).

## Requirements

### Functional

- **R1 — Complex Shapes, LocalCenter, Scaling & Derived Binary Cache (`Atlantis::Physics`, [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D2–D3):**
  - Extend `ShapeKind` additively with `ConvexHull = 4`, `TriangleMesh = 5`, `HeightField = 6`, and `Compound = 7` (preserving `Box = 1`, `Sphere = 2`, `Capsule = 3`).
  - Support `localCenter[3]` on every primitive/complex body via `JPH::RotatedTranslatedShapeSettings` so `Body::GetPosition()` remains anchored at the **Entity Origin** while `GetCenterOfMassPosition()` reflects true geometric COM (forces/impulses apply at COM by default).
  - Validate positive shape scaling and reject zero, negative, non-finite, or sheared transforms deterministically: `Box`/`ConvexHull`/`TriangleMesh`/`HeightField` accept positive non-uniform scale; `Sphere`/`Capsule` require positive uniform scale (matching `JPH::Shape::IsValidScale`).
  - Enforce `TriangleMesh` and `HeightField` as `Static`-only (`Dynamic`/`Kinematic` refused with explicit error); `ConvexHull` and convex-only `Compound` support `Static`, `Kinematic`, and `Dynamic` (compounds containing concave sub-shapes are `Static`-only).
  - Provide deterministic CPU `cookShape` into a versioned little-endian `.aphysshape` binary envelope (`APHYS1\0\0` magic, `cacheSchemaVersion = 1`, `joltFingerprint` encoding Jolt commit `cf16769bb0ed`, `DOUBLE_PRECISION=0`, `CROSS_PLATFORM_DETERMINISTIC=1`, object-layer schema version `2`, `shapeKind`, `sourceContentSha256[32]`, `configSha256[32]`, `payloadBytes`, followed by `JPH::Shape::SaveWithChildren` bytes) and `createShapeFromBlob` / `destroyShape` (`ShapeHandle` owned by `PhysicsWorld`, validated strictly against magic/version/fingerprint/size/checksum before `JPH::Shape::sRestoreWithChildren`).
  - Support deterministic `TriangleMesh` simplification when `simplifyTargetRatio` is in `(0, 1)` (spatial vertex-grid clustering + degenerate triangle removal; `1.0` = lossless).
  - Provide pure-CPU `extractDebugSegments` returning bounded, deterministic world-space `(a[3], b[3], colorRgba[4])` wireframe segments for live Jolt bodies/shapes (zero RHI/Renderer/Vulkan includes in `src/physics/`).

- **R2 — Built-In `atlantis.scene_components/1` Schema, Hierarchy Sync & Explicit Legacy Migration ([ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D1, D3):**
  - Keep all built-in 3D physics components flat, C11-blittable, directly persistable in `atlantis.scene_components/1` (zero nested `Struct` fields):
    - `PhysicsMaterial3D` (20 B): `Friction`, `Restitution`, `LinearDamping`, `AngularDamping`, `GravityFactor` (used for Static colliders or material overrides).
    - `Rigidbody3D` (28 B): `Mass`, `MotionType`, `MotionQuality`, `AllowSleep`, `SyncTransformToWorld`, followed by flat `Friction`, `Restitution`, `LinearDamping`, `AngularDamping`, `GravityFactor` at exact offsets `+8..+24` (retaining a C# `Material` property helper for P1 source compatibility).
    - `BoxCollider3D` (44 B), `SphereCollider3D` (36 B), `CapsuleCollider3D` (40 B): prepend `LocalCenter` (`Vector3`) while keeping all P1 `Create(...)` factories source-compatible (default `LocalCenter = Vector3.Zero`).
    - `MeshCollider3D` (56 B): `SourceMeshAsset` (`AssetGuid`, independent of visual `Renderable.meshAsset`), `LocalCenter` (`Vector3`), `ShapeMode` (`0=StaticTriangleMesh`, `1=ConvexHull`), `IsTrigger`, `Enabled`, `Reserved0`, `ConvexHullMaxError` (`Float32`), `SimplifyTargetRatio` (`Float32`), `LayerBits`, `CollisionMask`, `TagId`, `ColliderId`.
    - `HeightFieldCollider3D` (64 B): `HeightMapAsset` (`AssetGuid`, referencing a declared catalog `Texture` heightmap), `LocalCenter` (`Vector3`), `Scale` (`Vector3`), `SampleCount` (`UInt32`), `BlockSize` (`UInt32`), `LayerBits`, `CollisionMask`, `TagId`, `ColliderId`, `Enabled`, `Reserved0..2`.
  - Register all 7 built-in 3D physics components in `BuiltInComponents` (`SceneComponents.cs`) and `GameplaySchemaInspectorModel` (`Atlantis.Editor.Model`) so `Atlantis.ComponentsCli`, `Atlantis.Engine.Generators` binder registries, and zero-user-DLL Editor authoring work identically without changing `atlantis.scene_components/1`.
  - Extend `SceneNodeIndexEntry` / `SceneManifestEntityEntry` (`scene_components_manifest.json`) with optional backward-compatible `"parent"` (`EntityGuid?`, `null` when absent) so Live (`IWorldView.TryGetParent` / `TryGetWorldMatrix`) and zero-GPU `ReplayRunner` compute identical world hierarchies.
  - Provide `Physics3DHost.SyncFromScene(...)` implementing:
    - Entity-level validation diagnostics: `PHYS201` (Dynamic rigidbody under Dynamic ancestor), `PHYS202` (`StaticTriangleMesh`/`HeightField` on non-Static body), `PHYS203` (sheared world transform), `PHYS204` (zero/negative/non-finite scale), `PHYS205` (non-uniform scale on Sphere/Capsule), `PHYS206` (missing/invalid/stale cooked `.aphysshape` asset).
    - Automatic `StaticCompound` folding of collider-only child entities under an ancestor `Rigidbody3D` and multi-collider same-entity composition; collider-only entities without an ancestor `Rigidbody3D` instantiate as `Static` bodies.
    - Parent-local transform write-back when a simulated child body syncs to `IWorldView`.
    - Transactional prepare-then-commit scene transition: any validation or cooked-shape load failure aborts the swap, reports structured entity-level diagnostics, and preserves the active scene and prior physics world intact.
  - Provide explicit opt-in `Physics3DMigration.ConvertLegacyColliders(...)` (never invoked automatically) mapping `BoxCollider` / `TriggerBox` -> `BoxCollider3D` while preserving `LocalCenter`, `HalfExtents`, rotation/scale inheritance semantics, masks, and `TagId`.

- **R3 — Offline Shape Cooking, Derived Cache Invalidation & Packaging (`atlantis_asset_cooker`, `project_cli`, `project_model`, [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D2):**
  - Add `cook-physics` mode to `atlantis_asset_cooker` (privately linking `Atlantis::Physics` when `ATLANTIS_ENABLE_PHYSICS3D=ON`, keeping `Atlantis::AssetSystem` and `Atlantis::Physics` Core-only with zero mutual dependency and zero graphics/WSI dependencies).
  - Read `cooked/scene_components_manifest.json`, staged `gameplay/scenes/*.components.json`, and `cooked/asset_catalog.txt`; verify every `MeshCollider3D.SourceMeshAsset` resolves to a `Mesh` and every `HeightFieldCollider3D.HeightMapAsset` resolves to a `Texture` (also surfacing broken asset references and deletion impact in `atlantis_project check` / `project_model`).
  - Decode `.amesh` (schema 4 & 5) and heightmap textures, cook deterministic `.aphysshape` blobs under `cooked/physics_shapes/<cacheKey>.aphysshape`, emit `cooked/physics_shapes_manifest.json` (`atlantis.physics_shapes_manifest/1`), and prune orphaned `.aphysshape` files.
  - Automatically invalidate and re-cook whenever Jolt fingerprint, float precision, object-layer schema version, source asset SHA-256, generation config parameters, or cached file integrity changes; reuse unchanged valid blobs incrementally.
  - Invoke `cook-physics` automatically in `atlantis_project build`, `test`, `playtest`, and `publish` (fast no-op when a project declares no complex physics colliders), ensuring relocated SDK builds and zero-SDK published bundles contain identical pre-baked collision caches.

- **R4 — Additive C ABI `v1.36` & RenderGraph Debug Lines ([ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D4):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `36u` (or next additive minor `1.N` if claimed on `main`), keeping all `v1.34` (7 exports) and `v1.35` (3 exports) structs and entry points binary-frozen and `NativeMethods.ExpectedAbiMinor = 11u` unchanged.
  - Add pure-C11 structs (`AtlantisPhysicsShapeHandle` 16 B, `AtlantisPhysicsSubShapeDescV1`, `AtlantisPhysicsShapeCookDescV1`, `AtlantisPhysicsCommandV3`, `AtlantisPhysicsDebugDrawOptionsV1`, `AtlantisDebugLineV1`) and 7 additive exports:
    - `atlantis_physics_cook_shape`
    - `atlantis_physics_shape_create_from_blob`
    - `atlantis_physics_shape_destroy`
    - `atlantis_physics_apply_commands_v3`
    - `atlantis_physics_extract_debug_lines`
    - `atlantis_rt_set_debug_lines` (enables `RuntimeApplication::enableViewportOverlay` via existing `shader_manifest.json` `viewport_overlay`/`selection_mask`/`selection_outline` SPIR-V shaders and submits lines via `RuntimeApplication::setViewportOverlay` -> RenderGraph `drawViewportOverlayInto`, zero ad-hoc GPU submission)
    - `atlantis_rt_get_entity_parent`
  - Gate P2 managed bridge calls cleanly on `abiMinor >= 36u`.

- **R5 — Zero-Jolt Editor Inspector, Undo/Redo, Playtest & Edit-Time Collider Wireframes ([ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D5):**
  - `Atlantis.Editor` and `Atlantis.Editor.Model` must never link Jolt or call `atlantis_physics_*`.
  - Expose all 7 P2 3D physics built-in components in `GameplaySchemaInspectorModel`, `GameplayComponentsCodec` (sensible defaults & validation), and `GameplayComponentsInspectorControl` (typed enum/flag/asset-picker/numeric controls usable with no user DLL built), routed through `CombinedUndoRouter` Undo/Redo, atomic save/reload, and Playtest.
  - Add pure-managed `PhysicsColliderOverlay` in `Atlantis.Editor.Model` generating bounded world-space `OverlayGroup` wireframe segments for `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D`, `MeshCollider3D` (reading `.amesh` vertex/index positions directly without Jolt, AABB fallback if uncooked), `HeightFieldCollider3D` (heightmap grid preview without Jolt), and legacy `BoxCollider`/`TriggerBox`, color-coded by role (`Static`/`Dynamic`/`Kinematic`/`Trigger`/`InvalidTransform`), composed into `EditorWorker.Viewport.cs` `SendOverlay` with zero `atlantis.remote/1` protocol change and a Viewport `Physics Colliders` toggle.

- **R6 — Runtime Debug Overlay & Distributable T7 Collision-Level Fixture:**
  - Expose `IPhysics3DView.ExtractDebugLines(...)` and runtime debug wireframe forwarding to `atlantis_rt_set_debug_lines` (RenderGraph in Live; deterministic CPU extraction in zero-GPU `ReplayRunner`).
  - Ship a compact, repo-distributable P2 collision-level test project/scene (static simplified `TriangleMesh` ramp, `HeightField` terrain patch, dynamic `ConvexHull` prop, `Compound` child-collider entity, scaled/offset `Box`/`Sphere`/`Capsule`, and Trigger zone) driving automated **T7** verification across Editor save/reload/Undo, failed scene-switch rollback, cache invalidation & re-cook, relocated SDK + zero-SDK publish, wireframe-to-model alignment, and Live Vulkan Fatal-VVL vs zero-GPU `ReplayRunner` parity.

- **R7 — Multi-Platform, SDK & T9 Preservation:**
  - Verify Windows x64 Debug/Release + relocated SDK (`v1.36.0`) + zero-SDK publish + Editor tests, Linux x64 headless WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` NDK `.so` linkage & all 15 `atlantis_physics_*` exports, and full **T9** preservation of P0, P1, and all legacy managed samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`).

### Non-functional

- **Performance:** Offline `.aphysshape` loading eliminates runtime BVH/convex-hull cooking on scene load; steady-state simulation hot path preserves P0/P1 `0 B/tick` managed allocation (debug wireframe extraction is opt-in and caller-buffered with reusable buffers).
- **Memory:** World-owned `ShapeHandle` table releases every `JPH::ShapeRefC` on `destroyShape` / `world_destroy`; edit-time and runtime wireframe overlays enforce strict per-entity and per-frame segment caps (`<= 65,536` matching `ViewportOverlay` limits).
- **Portability:** Pure CPU Jolt `v5.7.0` (`CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded`); zero Vulkan/WSI/GPU-compute coupling in `src/physics/` or `src/tools/asset_cooker/`; C11-clean `atlantis_runtime_capi.h`; zero new NuGet packages in managed projects.
- **Determinism:** Identical `.aphysshape` cache keys/digests across repeated offline cooks; identical poses, events, and debug wireframe counts across Live Vulkan, zero-SDK published binary, and zero-GPU `ReplayRunner` on the same platform/build.

## Proposed Design

- **`src/physics/` (`Atlantis::Physics`, Core-only):**
  - Add `src/physics/src/shape_cooking.h/.cpp` implementing `ConvexHull`/`TriangleMesh` (with deterministic spatial vertex clustering)/`HeightField`/`StaticCompound` creation, versioned `.aphysshape` envelope encode/decode via `JPH::Shape::SaveWithChildren`/`sRestoreWithChildren`, `RotatedTranslatedShape`/`ScaledShape` wrapping, and pure-CPU `extractDebugSegments`.
  - Extend `PhysicsWorld` with a generation-checked `ShapeHandle` slot table and `applyCommandsV3` (sharing atomic pre-validation with V1/V2).
- **`src/tools/asset_cooker/` & `src/tools/project_cli/` & `src/tools/project_model/`:**
  - Add `physics_cook_command.{h,cpp}` in `atlantis_asset_cooker_lib` (privately linking `Atlantis::Physics` under `ATLANTIS_ENABLE_PHYSICS3D`) implementing `cook-physics` over staged component manifests and cooked `.amesh`/heightmaps.
  - Extend `SceneNodeIndexEntry` with optional `parentGuid` and add `MeshCollider3D`/`HeightFieldCollider3D` `AssetGuid` validation into `project_diagnostics.cpp`.
  - Invoke `cook-physics` inside `project_cli.cpp` for `build`, `test`, `playtest`, and `publish`.
- **`src/runtime/capi/` (C ABI `v1.36`):**
  - Append additive `v1.36` structs and 7 exports to `atlantis_runtime_capi.h` / `physics_capi.cpp` / `runtime_capi.cpp`; route `atlantis_rt_set_debug_lines` into `RuntimeApplication::enableViewportOverlay` (resolved from `boot.shaderManifestPath`) + `setViewportOverlay`.
- **`src/csharp/Atlantis.Engine/` & `src/csharp/Atlantis.ComponentsCli/`:**
  - Register all 7 P2 3D physics components in `BuiltInComponents`, add `Physics3DShapeManifest` loader + `Physics3DHost.SyncFromScene` (hierarchy, compound folding, shear/scale checks, prepare-then-commit rollback) + `Physics3DMigration`, and extend `SceneComponentsManifest` with optional `"parent"`.
- **`src/editor_app/Atlantis.Editor.Model/` & `src/editor_app/Atlantis.Editor/`:**
  - Mirror all 7 built-in schemas and defaults in `GameplaySchemaInspectorModel` / `GameplayComponentsCodec`, add typed controls in `GameplayComponentsInspectorControl`, add `PhysicsColliderOverlay.cs` (zero Jolt, `.amesh`/heightmap reader), and compose into `EditorWorker.Viewport.cs` `SendOverlay` with a Viewport toggle.

## Architectural Impact

Yes — introduces five cross-module architectural contracts recorded in [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md):
1. Built-in 3D physics component schemas on `atlantis.scene_components/1` and backward-compatible `"parent"` manifest entries (D1).
2. Derived-only `.aphysshape` offline cooking cache owned by `atlantis_asset_cooker` (`Atlantis Tools` privately linking Core-only `Atlantis::Physics`) with strict fingerprint/hash invalidation (D2).
3. Entity Origin vs COM separation, positive-scale/no-shear entity validation, and child-collider `StaticCompound` folding rules (D3).
4. Additive C ABI `v1.36` shape cooking/loading, parent query, and RenderGraph-backed debug lines via `RuntimeApplication::setViewportOverlay` (D4).
5. Zero-Jolt Editor collider wireframes composed into the existing `ViewportOverlay` protocol (D5).

## Alternatives Considered

See [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md#alternatives-considered).

## Testing & Verification Plan

Maps directly to [Plan 0350](../plans/0350-physics3d-p2-scene-assets-and-editor.md) Verification Checklist (T7 & T9):
- **T7a (Native `tests/physics/`):** `ConvexHull`, simplified `TriangleMesh`, `HeightField`, `StaticCompound`, `LocalCenter` (origin vs COM verification), valid/invalid scale & shear rejection, `.aphysshape` cook/restore round-trip & fingerprint/content/corruption invalidation, `extractDebugSegments` bounds & determinism, and `module_boundary_tests.cpp` clean.
- **T7b (C ABI `v1.36` & Cooker `tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for `v1.36` and 15 `atlantis_physics_*` + 2 runtime exports; frozen `v1.34`/`v1.35` pass; `atlantis_asset_cooker cook-physics` cache-hit, source/config/fingerprint invalidation, and stale blob pruning; `project_model` `1.36.` + broken collision-asset reference & deletion-impact tests.
- **T7c (Managed Scene Sync, Rollback & Live/Headless Parity `tests/csharp/`):** `atlantis.scene_components/1` round-trip for all 7 built-in components, `Atlantis.ComponentsCli` validation, hierarchy/compound folding, `PHYS201`–`PHYS206` entity-level diagnostics, failed scene-switch rollback preserving prior scene & world, explicit legacy `BoxCollider`/`TriggerBox` migration, runtime RenderGraph debug lines (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`), and Live Vulkan vs zero-GPU `ReplayRunner` + zero-SDK publish parity on the distributable P2 collision level.
- **T7d (Editor Zero-Jolt Tests `src/editor_app/tests/Atlantis.Editor.Tests/`):** Zero-DLL Inspector add/edit/remove for all 7 3D physics components, `CombinedUndoRouter` Undo/Redo, atomic Save/Reload, `PhysicsColliderOverlay` wireframe-to-model alignment for Box/Sphere/Capsule/Mesh/HeightField + invalid-transform red highlight, and automated check confirming zero Jolt/physics native references in Editor assemblies.
- **T9 & Multi-Platform:** P0 (`PhysicsPlayground` 600-tick + T5 1,000-box), P1 (T6), `csharp: rules`, legacy managed samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`), relocated Windows SDK (`v1.36.0`) + zero-SDK publish, Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` `.so` build & exports, and performance gate check.

## Risks & Open Questions

- **Additive C ABI minor numbering:** If an earlier parallel PR claims `v1.36` on `main` before P2 merges, bump additively to the next free minor `1.N` (no semantic change).
- **Android on-device execution:** NDK `arm64-v8a` compilation and dynamic symbol verification run automatically; physical device execution remains pending hardware availability and will be reported separately.
- **Simplification quality vs determinism:** Quantized vertex-grid clustering guarantees 100% cross-compiler deterministic `TriangleMesh` simplification without third-party mesh-decimation dependencies; very aggressive ratios (e.g. `< 0.1`) may collapse thin features and are guarded by minimum-triangle validation (`>= 1` non-degenerate triangle).

## Out of Scope / Future Work

- **P3:** `CharacterVirtual` capsule controller, slopes/stairs, moving-platform velocity inheritance, root motion, and `RuinsAdventure` migration sample.
- **P4:** Constraints/joints (Fixed, Hinge, Distance/Spring, 6DOF), ragdolls, and vehicle physics.
- **P5:** `JobSystemThreadPool` multithreading, cross-platform bit-exact lockstep, state snapshot serialization, and batched AI rollouts.
