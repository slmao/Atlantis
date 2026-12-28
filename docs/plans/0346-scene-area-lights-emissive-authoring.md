# Plan 0346: Scene-Authored Area Lights, Pure GI Emissive Cards & Per-Node Emissive Overrides (Wave 16A)

- **Status:** Approved
- **Spec:** [Spec 0346](../specs/0346-scene-area-lights-emissive-authoring.md)
- **ADR:** [ADR 0380](../adr/0380-scene-authored-area-lights-emissive-override-and-editor-mcp-loop.md)
- **Joint Human Review:** Approved (owner, 2026-12-28; joint sign-off authorizing implementation through verification and review-ready PR)
- **Branch:** `spec/0346-scene-area-lights-emissive-authoring`

## Ordered Task Breakdown

### Task 1 — Asset System: Scene Types, Semantic Schema `v16`, Source `v27` & Artifact `v24`
- **Files:**
  - `src/asset_system/include/atlantis/asset_system/scene_types.h`
  - `src/asset_system/include/atlantis/asset_system/scene_semantic_types.h`
  - `src/asset_system/include/atlantis/asset_system/scene_semantic_schema.h`
  - `src/asset_system/include/atlantis/asset_system/scene_source.h`
  - `src/asset_system/include/atlantis/asset_system/scene_artifact.h`
  - `src/asset_system/src/asset_system_schema.cpp`
  - `src/asset_system/src/scene_semantic_schema.cpp`
  - `src/asset_system/src/authoring_scene_mapping.cpp`
  - `src/asset_system/src/scene_source.cpp`
  - `src/asset_system/src/scene_artifact.cpp`
  - `src/asset_system/src/cook_scene.cpp`
- **Work:** Add `LightKind::Area`, `AreaEmissionMode`, `AreaTwoSidedSwitch`, `EmissiveOverrideSwitch`, `DecodedRenderableEmissive`, `kMaxAreaLightsPerScene = 16`, bump `kSemanticVersion = 16`, implement lossless `v27` text parse/serialize and `v24` binary encode/decode (extension bits 17 & 18) with full validation and legacy byte-preservation.

### Task 2 — World, Authoring Validation & SDK Codegen Sync
- **Files:**
  - `src/world/include/atlantis/world/light.h`
  - `src/world/include/atlantis/world/renderable.h`
  - `src/world/include/atlantis/world/access/runtime_world_access.h`
  - `src/world/src/world.cpp`
  - `src/world/src/world_schema.cpp`
  - `src/world/src/scene_instantiation.cpp`
  - `src/world/src/access/runtime_world_access.cpp`
  - `src/authoring/src/document_access.cpp`
  - `src/authoring/src/document_validation.cpp`
  - `src/gameplay_sdk/include/atlantis/gameplay/generated/world.h` (regenerated)
  - `src/csharp/Atlantis.Gameplay/Generated/World.g.cs` (regenerated)
  - `tests/csharp/conformance/` (regenerated `schema.world` vector if changed)
- **Work:** Add `world::LightKind::Area`, applied-scene Area/Emissive fields, 3-slot `RuntimeWorldAccess` light limits (`kMaxAreaLights = 16`), Authoring schema validation for `AreaLightExtentsMatchKind` / `MaxAreaLights` / `LightRangeMatchesKind` / `Renderable.emissiveColor`, and regenerate committed SDK bindings & conformance vectors.

### Task 3 — Runtime Extraction & Live GI / Emissive Composition
- **Files:**
  - `src/runtime/src/scene_extraction.h`
  - `src/runtime/src/scene_extraction.cpp`
  - `src/runtime/src/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
- **Work:** Add `extractSceneAreaLights()` (`N = -col2`, `right = -col0`, `up = orthonormal(col1)`), merge active scene Area lights with C ABI `lightHost_.areaLights()` (cap 16) for both `populateAreaLightGpuScratch()` and `syncDynamicDiffuseGi()` (Pure GI Emissive Cards with `0 waitIdle()`), and apply scene `Renderable.emissiveOverride` as fallback beneath C ABI `entityEmissiveOverrides_` in both `DrawItem` assembly and incremental Surface Cache voxelization.

### Task 4 — Atlantis Editor App (`Model` + UI) & MCP Verification
- **Files:**
  - `src/editor_app/Atlantis.Editor.Model/SceneObjectPresets.cs`
  - `src/editor_app/Atlantis.Editor.Model/HierarchyFilter.cs`
  - `src/editor_app/Atlantis.Editor.Model/SceneMarkers.cs`
  - `src/editor_app/Atlantis.Editor.Model/ViewportGuides.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.Hierarchy.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.CommandPalette.cs`
- **Work:** Add `AreaLight` and `EmissiveCard` creation presets + defaults for all new `Light`/`Renderable` fields, add `HierarchyLightKind.Area` filter, and add `ViewportGuides.Area(...)` wireframe rectangle + emission normal arrow overlay (with dual arrows for two-sided and distinct cyan tint for `GiOnly`).

### Task 5 — Unit, Conformance, GPU Fatal-VVL, Editor & MCP Tests
- **Files:**
  - `tests/asset_system/scene_semantic_schema_tests.cpp`
  - `tests/asset_system/scene_conformance_tests.cpp`
  - `tests/asset_system/scene_source_tests.cpp` / `scene_artifact_tests.cpp` (as applicable)
  - `tests/world/scene_world_alignment_tests.cpp`
  - `tests/world/world_access_validation_tests.cpp`
  - `tests/authoring/authoring_validity_tests.cpp`
  - `tests/runtime/scene_extraction_tests.cpp` / `tests/runtime/capi/runtime_capi_tests.cpp`
  - `src/editor_app/tests/Atlantis.Editor.Tests/SceneObjectCreationTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/HierarchyFilterTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/ViewportGuideTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/IntegrationTest.cs` (or dedicated test)
- **Work:** Cover every Spec 0346 R1–R4 requirement, re-pin `kSemanticVersion = 16` fingerprint, verify live Deferred GI PNG deltas from scene-authored Area Light, Pure GI Emissive Card, and Renderable emissive override under Debug Fatal-VVL, and verify Editor + MCP end-to-end authoring.

## Verification Checklist

- [ ] `asset_system` tests (`scene_semantic_schema`, `scene_conformance`, `scene_source`, `scene_artifact`, `cook_scene`) — R1
- [ ] `world`, `authoring`, `connection`, `remote`, `sdk_codegen`, `gameplay_sdk`, `csharp: conformance` — R2
- [ ] `runtime`, `runtime_capi` (Release & Debug Fatal-VVL, `0` VVL errors), `shader_system` (`<= 66/273/19`, Android `88/3`) — R2, R4
- [ ] `Atlantis.Editor.Tests` & `Atlantis.Mcp.Tests` (`0` warnings / `0` errors) — R3
- [ ] `vulkan_backend -L gpu` & `image_regression -L gpu` — R4
- [ ] Full `build-android` (`arm64-v8a` Clang `-Werror`, `0` warnings / `0` errors) — R4
- [ ] Bistro `1920x1080` static zero-regression check (`build-prof`, Deferred High `gpu_span p50`) — R4
