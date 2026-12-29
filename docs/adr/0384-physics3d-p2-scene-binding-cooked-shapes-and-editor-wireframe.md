# ADR 0384: Physics3D P2 Scene Binding, Derived Offline Shape Cache & Zero-Jolt Editor Wireframes

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** slmao
- **Acceptance:** Accepted in [PR #779](https://github.com/slmao/Atlantis/pull/779) (`5906b43b`)
- **Related Spec:** [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md)
- **Related Plan:** [Plan 0350](../plans/0350-physics3d-p2-scene-assets-and-editor.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0262](0262-builtin-scene-physics-components-and-transform-sync.md), [ADR 0132](0132-viewport-overlay-surface.md), [ADR 0348](0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) and [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md) delivered Core-only `Atlantis::Physics` and C ABI `v1.35` with programmatic P1 shapes, filtering, queries, CCD, and `IEventBus` events. Advancing to P2 (scene component authoring, complex shapes, offline cooking, and Editor/runtime wireframes) introduces five architectural tensions:

1. **Nested `Struct` restriction in `atlantis.scene_components/1`:** P1 defined `Rigidbody3D` with a nested `PhysicsMaterial3D Material;` field, while `atlantis.scene_components/1` (`SceneComponents.IsPersistedFieldKindSupported`) explicitly forbids `ComponentFieldKind.Struct` fields so JSON schemas and zero-DLL Editor Inspector fields stay flat.
2. **Module-boundary purity for offline shape cooking:** `Atlantis::Physics` and `Atlantis::AssetSystem` are both strictly Core-only (verified by include-scanning tests) and must not depend on each other, yet offline cooking must read `.amesh` / heightmap assets and emit Jolt `SaveWithChildren` binary caches.
3. **Origin vs Center-of-Mass (COM), non-unit scale & parent-child hierarchies:** Jolt distinguishes entity origin (`GetPosition`) from COM (`GetCenterOfMassPosition`), requires uniform scale for `Sphere`/`Capsule`, rejects shear/negative scale, and represents multi-part rigid bodies as `StaticCompoundShape`. Additionally, `scene_components_manifest.json` currently stores flat local transforms without parent links.
4. **RenderGraph-only runtime debug lines:** `AGENTS.md` forbids ad-hoc Vulkan submission outside the RenderGraph, while `RuntimeApplication` already owns the RenderGraph `ViewportOverlay` pass and compiled `viewport_overlay` SPIR-V shaders in `shader_manifest.json`.
5. **Zero-Jolt Editor constraint:** `Atlantis.Editor` and `Atlantis.Editor.Model` are pure-managed .NET assemblies that must never link Jolt or P/Invoke native physics, yet designers need accurate edit-time collider wireframes aligned with visual meshes.

## Decision

1. **D1 — Flat Pure-Value Built-In P2 Components on Existing `atlantis.scene_components/1` & Optional Manifest `"parent"`:**
   - Flatten `Rigidbody3D`'s 5 material floats (`Friction`, `Restitution`, `LinearDamping`, `AngularDamping`, `GravityFactor`) directly at offsets `+8..+24` (identical 28-byte C11 layout, preserving a C# `Material` convenience property), add `LocalCenter` (`Vector3`) to `BoxCollider3D` (44 B), `SphereCollider3D` (36 B), and `CapsuleCollider3D` (40 B), and add `MeshCollider3D` (56 B) and `HeightFieldCollider3D` (64 B).
   - Register all 7 built-in 3D physics components (`PhysicsMaterial3D`, `Rigidbody3D`, `BoxCollider3D`, `SphereCollider3D`, `CapsuleCollider3D`, `MeshCollider3D`, `HeightFieldCollider3D`) in both `BuiltInComponents` (`Atlantis.Engine`) and `GameplaySchemaInspectorModel` (`Atlantis.Editor.Model`) with zero changes to `atlantis.scene_components/1`.
   - Add an optional backward-compatible `"parent"` (`EntityGuid?`, omitted/`null` for roots) field to `SceneNodeIndexEntry` / `SceneManifestEntityEntry` so Live (`atlantis_rt_get_entity_parent`) and zero-GPU `ReplayRunner` compute identical world transforms.
   - Keep legacy `BoxCollider` and `TriggerBox` untouched; provide an explicit opt-in `Physics3DMigration.ConvertLegacyColliders(...)` helper only.

2. **D2 — Derived-Only `.aphysshape` Cache Cooked Offline by `atlantis_asset_cooker cook-physics`:**
   - Preserve Core-only isolation for both `Atlantis::Physics` and `Atlantis::AssetSystem` (zero mutual dependency).
   - Permit `atlantis_asset_cooker_lib` (`Atlantis Tools`, an existing composition root in `sdk/bin/`) to link `Atlantis::Physics` privately when `ATLANTIS_ENABLE_PHYSICS3D=ON` (CPU-only, zero RHI/Renderer/Shader/Window/WSI dependency, compliant with Linux Stage 1 [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) D5).
   - Authoritative collision sources remain project assets (`Mesh` and `Texture` heightmap `AssetGuid`s in `asset_catalog.txt` plus generation parameters in `.components.json`). Jolt binary blobs (`JPH::Shape::SaveWithChildren`) are strictly derived artifacts stored under `cooked/physics_shapes/<cacheKey>.aphysshape` + `cooked/physics_shapes_manifest.json` (`atlantis.physics_shapes_manifest/1`), wrapped in a versioned header (`APHYS1\0\0`, schema version, Jolt commit/precision/layer-schema fingerprint, source SHA-256, config SHA-256).
   - Any mismatch in Jolt fingerprint, float precision, object-layer schema, source content, generation config, or file integrity invalidates the cache and triggers deterministic re-cooking; stale `.aphysshape` files are pruned automatically.

3. **D3 — Entity Origin vs COM Separation, Scale/Shear Validation & Compound Hierarchy Folding:**
   - Wrap offset shapes with `JPH::RotatedTranslatedShapeSettings(localCenter, ...)` so `Body::GetPosition()` always represents Entity Origin while Jolt's `GetCenterOfMassPosition()` reflects true geometric COM; apply `JPH::ScaledShapeSettings` for valid positive shape scales.
   - Validate every composed world transform before committing bodies: reject Dynamic-under-Dynamic (`PHYS201`), concave shapes on non-Static bodies (`PHYS202`), sheared matrices (`PHYS203`), zero/negative/non-finite scale (`PHYS204`), non-uniform scale on `Sphere`/`Capsule` (`PHYS205`), and missing/corrupt/stale cooked shapes (`PHYS206`). On scene transition failure, abort prepare-then-commit and preserve the active scene and physics world intact.
   - Automatically fold collider-only child entities under an ancestor `Rigidbody3D` (and multiple colliders on one entity) into a single `JPH::StaticCompoundShape`; write simulated child poses back in parent-local space.

4. **D4 — Additive C ABI `v1.36` & RenderGraph-Only Runtime Debug Lines:**
   - Freeze all `v1.34` and `v1.35` structs and exports; bump `ATLANTIS_CAPI_VERSION_MINOR` to `36u` (or next free minor `1.N`) with 7 additive exports: `atlantis_physics_cook_shape`, `atlantis_physics_shape_create_from_blob`, `atlantis_physics_shape_destroy`, `atlantis_physics_apply_commands_v3`, `atlantis_physics_extract_debug_lines`, `atlantis_rt_set_debug_lines`, and `atlantis_rt_get_entity_parent`.
   - Implement `atlantis_rt_set_debug_lines` by enabling `RuntimeApplication::enableViewportOverlay(...)` using the SDK's existing `viewport_overlay` / `selection_mask` / `selection_outline` SPIR-V shaders from `boot.shaderManifestPath` and forwarding segments through `RuntimeApplication::setViewportOverlay` into the existing RenderGraph `drawViewportOverlayInto` pass (zero new shaders, zero ad-hoc GPU submission).

5. **D5 — Zero-Jolt Edit-Time Collider Wireframes via Existing `ViewportOverlay`:**
   - Build edit-time collider wireframes purely in `Atlantis.Editor.Model` (`PhysicsColliderOverlay`, following [ADR 0348](0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md) D3's `SceneVfxPreviewOverlay` pattern) from `GameplayComponentsSession`, world transforms, and direct `.amesh`/heightmap reads — zero Jolt linkage, zero native P/Invoke, and zero `atlantis.remote/1` protocol changes.
   - Compose the resulting `OverlayGroup` into `EditorWorker.Viewport.cs` `SendOverlay` behind an explicit Viewport `Physics Colliders` toggle.

## Consequences

### Positive

- Preserves strict Core-only boundaries on `Atlantis::Physics` and `Atlantis::AssetSystem`, zero Jolt in `Atlantis.Editor`, and RenderGraph-only GPU rendering.
- Reuses `atlantis.scene_components/1`, `Atlantis.ComponentsCli`, `CombinedUndoRouter`, `ViewportOverlay`, `shader_manifest.json`, and `atlantis_asset_cooker` with zero new standalone binaries in `sdk_manifest.json` and zero new NuGet packages.
- Eliminates runtime BVH/convex-hull cooking in published and headless builds while guaranteeing automatic cache invalidation whenever Jolt, layer rules, configs, or source assets change.
- Prevents silent transform corruption from shear, negative/non-uniform scale, or partial scene-switch failures.

### Negative / Trade-offs

- Linking static `Atlantis::Physics` (`Jolt::Jolt`) into `atlantis_asset_cooker` adds ~2 MB to the offline cooker binary in addition to `atlantis_runtime_capi` (CPU-only, negligible build impact via shared static library target).
- Flattening `Rigidbody3D`'s `Material` fields into direct scalar fields requires updating P1's managed layout offset test (`nameof(Rigidbody3D.Friction)` at offset `+8`); C ABI `v1.34`/`v1.35` binary layouts remain 100% untouched.
- Edit-time `MeshCollider3D` wireframes display bounded subsampled `.amesh` edges rather than post-Jolt convex-hull facets (runtime debug draw displays exact Jolt cooked hull/triangle-mesh/heightfield geometry).

## Alternatives Considered

- **Add `ComponentFieldKind.Struct` persistence to `atlantis.scene_components/2`:** Rejected — ripples across `SceneComponents`, `AtlantisComponentGenerator`, `Atlantis.ComponentsCli`, and Editor Inspector for one 5-float struct that flattens cleanly with identical 28-byte layout.
- **Link `Atlantis::Physics` into `Atlantis::AssetSystem`:** Rejected — violates Core-only module boundary (`tests/asset_system/module_boundary_tests.cpp` and `tests/physics/module_boundary_tests.cpp`).
- **Commit Jolt binary shapes as first-class `asset_catalog.txt` assets:** Rejected — Jolt binary state is not stable across Jolt versions/precision/layer changes and must stay a derived, auto-invalidated cache.
- **Link Jolt into `Atlantis.Editor` or add a custom debug-line Vulkan pipeline:** Rejected — violates zero-Jolt Editor isolation and duplicates `ViewportOverlay` RenderGraph infrastructure already in `RuntimeApplication`.
- **Add a separate `atlantis_physics_cooker` executable:** Rejected — duplicates `.amesh`/PNG decoding and `sdk_manifest.json` tool plumbing already owned by `atlantis_asset_cooker`.
