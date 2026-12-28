# Spec 0346: Scene-Authored Area Lights, Pure GI Emissive Cards & Per-Node Emissive Overrides (Wave 16A)

- **Status:** Approved
- **Date:** 2026-12-28
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-28; joint Spec 0346 + ADR 0380 + Plan 0346 sign-off authorizing implementation through verification and review-ready PR)
- **Related:** [ADR 0380](../adr/0380-scene-authored-area-lights-emissive-override-and-editor-mcp-loop.md), [Plan 0346](../plans/0346-scene-area-lights-emissive-authoring.md), [Spec 0340](0340-incremental-dynamic-surface-cache-and-emissive-gi.md), [Spec 0342](0342-area-lights-emissive-cards-and-surfel-bent-normal.md), [Spec 0049](0049-scene-semantic-schema.md), [Spec 0065](0065-authoring-document-and-connection.md)

## Problem

Wave 15A ([Spec 0340](0340-incremental-dynamic-surface-cache-and-emissive-gi.md)) and Wave 15B ([Spec 0342](0342-area-lights-emissive-cards-and-surfel-bent-normal.md)) delivered runtime per-entity dynamic emissive overrides (`atlantis_rt_set_entity_emissive`) and up to 16 local rectangular Area Lights / Pure GI Emissive Cards (`atlantis_rt_set_area_lights`) over C ABI and `Atlantis.Engine`. However, neither capability can be persisted in `.scene.txt` / `.ascene`, edited through `AuthoringConnection` / `Atlantis.Editor`, visualized with a 3D viewport light guide, or authored by AI agents via `Atlantis.Mcp`.

## Goals

1. **Persistent Scene Schema & Lossless Serialization (`R1`):**
   - Extend `scene::Light` (`DecodedLight`, `world::Light`) with `LightKind::Area`, rectangular `areaWidth` / `areaHeight`, `AreaTwoSidedSwitch`, and `AreaEmissionMode` (`DirectAndGi`, `GiOnly`, `DirectOnly`).
   - Extend `scene::Renderable` (`DecodedRenderable`, `world::Renderable`) with per-node `EmissiveOverrideSwitch` (`Off` / `On`) and linear HDR `emissiveColor` (`[0, 65504]`).
   - Support lossless round-trip serialization in scene source `v27` and binary projection in scene artifact `v24`, preserving byte-identical output for all existing `v7..v26` sources and `v7..v23` artifacts that do not use the new fields.
2. **Authoring, World & Runtime Live Projection (`R2`):**
   - Enforce all domain and scene-level constraints in `sceneSchema()` (`kSemanticVersion = 16`, `kMaxAreaLightsPerScene = 16`) and `World` access (`kMaxAreaLights = 16`) without modifying `atlantis.remote/1` wire errors or C ABI `v1.34`.
   - Extract scene-authored `Area` lights (from live `WorldMatrix`, front normal `-column2` matching `Camera`/`Directional`) and merge them cleanly with runtime C ABI `DynamicLightHost::areaLights()` (up to 16) for both `DeferredResolve` / `light_surfaces` and Wave 15A zero-`waitIdle()` Pure GI Emissive Card voxelization.
   - Apply scene-authored per-node `Renderable` emissive overrides to both `DrawItem` shading and Wave 15A incremental Surface Cache voxelization, with runtime C ABI `atlantis_rt_set_entity_emissive` taking precedence when set.
3. **Editor App & MCP End-to-End Authoring Loop (`R3`):**
   - Expose all new `Light` and `Renderable` fields automatically in `Atlantis.Editor` Inspector via `authoring.schema`, add `Area Light` and `Emissive Card (GI)` presets to Create menu & Command Palette, add `Area` to Hierarchy light filters, and render a 3D wireframe rectangle + emission normal guide (`ViewportGuides.Area`) for selected Area Lights / Emissive Cards.
   - Verify `Atlantis.Mcp` end-to-end authoring (`authoring.schema` -> `create_node` / `set_properties` -> `authoring.drain_failures` -> `authoring.apply_tracked` -> `authoring.save`) with zero new wire methods or closed-tool bloat.
4. **Zero-Regression & Budget Discipline (`R4`):**
   - `+0` new shaders (desktop `<= 66` VS / `<= 273` Gfx / `<= 19` CS, Android `88/3`), `+0` C ABI version bump (stays `v1.34`), `+0` wire protocol changes, `0` VVL errors, Android `arm64-v8a` Clang `-Werror` clean, and zero regression on existing goldens and Bistro `1920x1080` benchmarks.

## Non-Goals

- Adding new `connection::authoring::Error` wire values, new `atlantis.remote/1` RPC methods, or new C ABI functions.
- Custom 2D/3D scale-handle dragging widgets for `areaWidth`/`areaHeight` (standard Transform move/rotate gizmo + Inspector float scrubbing cover authoring).
- Textured/polygonal area lights, area-light shadow maps, or Forward-path direct area-light shading.
- Changing material asset schema (`.material.txt`) or `MaterialStudio` (`emissive_factor` is already supported on materials).

## Requirements

### R1 — Asset System Scene Grammar, Binary Artifact & Semantic Schema

- **Types (`scene_types.h`, `scene_semantic_types.h`):**
  - `DecodedLightKind` & `scene::LightKind`: `{ Directional = 0, Point = 1, Area = 2 }`.
  - `DecodedAreaEmissionMode` & `scene::AreaEmissionMode`: `{ DirectAndGi = 0, GiOnly = 1, DirectOnly = 2 }`.
  - `scene::AreaTwoSidedSwitch`: `{ Off = 0, On = 1 }`; `scene::EmissiveOverrideSwitch`: `{ Off = 0, On = 1 }`.
  - `DecodedLight` / `scene::Light` append: `areaWidth = 0.0f`, `areaHeight = 0.0f`, `areaTwoSided = Off`, `areaMode = DirectAndGi`.
  - `DecodedRenderable` / `scene::Renderable` append: `emissiveOverride = Off`, `emissiveColor = {0.0f, 0.0f, 0.0f}` (`DecodedRenderableEmissive` with `isDefault()` bit-exact check matching `DecodedCameraShadowGrade`).
  - Constant: `kMaxAreaLightsPerScene = 16`, `kEmissiveOverrideColorMax = 65504.0f`.
- **Scene Source `v27` (`kSceneAreaLightEmissiveSourceVersion = 27`):**
  - Only emitted when at least one node uses `light=area` or non-default `emissive_override`; older scenes stay `<= v26`.
  - Area light syntax:
    `light=area color=<r> <g> <b> intensity=<f> range=<f> area_size=<w> <h> [area_two_sided=1] [area_mode=<gi_only|direct_only>]`
  - Renderable emissive override syntax (trailing on mesh node, before optional `planar_reflection=1`):
    `emissive_override=<0|1> <r> <g> <b>`
  - Lossless round-trip: `serializeSceneSource()` writes shortest round-trip floats and emits `emissive_override` whenever `!isDefault()` (preserving HDR color even when toggled `Off`).
- **Scene Artifact `v24` (`kSceneAreaLightEmissiveArtifactSchemaVersion = 24`):**
  - Only emitted when at least one node uses Area lights (header extension bit `1 << 17 = 131072U`) or non-default renderable emissive override (bit `1 << 18 = 262144U`).
  - Bit 17 appends 16 B/node (`areaWidth f32`, `areaHeight f32`, `areaTwoSided u32`, `areaMode u32`).
  - Bit 18 appends 16 B/node (`emissiveEnabled u32`, `emissiveR/G/B f32x3`).
- **Semantic Schema (`kSemanticVersion = 16`):**
  - Register `Area` constant in `asset_system::scene::LightKind`, new enums (`AreaTwoSidedSwitch`, `AreaEmissionMode`, `EmissiveOverrideSwitch`), and leaf fields in `assetSystemSchema()`.
  - Domains: `Light.areaWidth` / `Light.areaHeight` `AtLeast(0.0f)`, `Renderable.emissiveColor` `Closed(0.0f, 65504.0f)`, new enums `Enumerated`.
  - Constraints:
    - `LightRangeMatchesKind`: `Point` and `Area` require `range > 0.0f`; `Directional` requires `range == 0.0f`.
    - `AreaLightExtentsMatchKind`: `Area` requires `areaWidth > 0.0f && areaHeight > 0.0f`; `Directional`/`Point` require `areaWidth == 0.0f && areaHeight == 0.0f && areaTwoSided == Off && areaMode == DirectAndGi`.
    - `MaxAreaLights`: at most `16` `Area` lights per scene.
    - Existing Directional-only shadow constraints and `LocalShadowSelection` (Point-only) reject non-default shadow params on `Area` lights.
  - All new validation failures in `Authoring` map to existing `ac::Error::FieldOutOfDomain` (or `LightRangeMatchesKind` / `InvalidLocalShadowSelection`) so `connection::authoring::Error` and `atlantis.remote/1` remain untouched.

### R2 — World, SDK Codegen & Runtime Integration

- **World (`world::Light`, `world::Renderable`, `worldSchema()`, `RuntimeWorldAccess`):**
  - Add `LightKind::Area = 2` to `world::LightKind` and `worldSchema()` (keeping 1:1 alignment with `scene::LightKind`).
  - Add applied-scene fields to `world::Light` (`areaWidth`, `areaHeight`, `areaTwoSided`, `areaMode`) and `world::Renderable` (`emissiveOverride`, `emissiveColor`) outside `worldSchema()`, matching `shadowWidth`/`shadowPcf`/`planarReflection`.
  - Expand `RuntimeWorldAccess` light slots from 2 to 3 (`kMaxDirectionalLights = 1`, `kMaxPointLights = 64`, `kMaxAreaLights = 16`).
  - Regenerate committed `world.h`, `World.g.cs`, and `tests/csharp/conformance/` vectors via `atlantis_sdk_codegen`.
- **Runtime (`scene_extraction.cpp`, `runtime_application.cpp`, `frame_capture.cpp`):**
  - `extractFrameLightingData()` ignores `LightKind::Area` (Directional/Point budgets unchanged).
  - Add `extractSceneAreaLights()` converting active `world::LightKind::Area` entities into `AreaLightCommand`:
    - `position = col3`, `right = normalize(-col0)`, `up = orthonormalize(col1, right)` -> front normal `N = cross(right, up) = normalize(-col2)` (identical forward `-Z` sign convention to `Camera` and `DirectionalLight`), `halfWidth = areaWidth * 0.5f`, `halfHeight = areaHeight * 0.5f`, flags mapped from `areaTwoSided` + `areaMode`.
  - Merge scene Area lights with runtime C ABI `lightHost_.areaLights()` (C ABI entries retain priority ordering; merged total capped at `renderer::kMaxAreaLights = 16`), feeding both `populateAreaLightGpuScratch()` (`DeferredResolve` + `light_surfaces`) and `syncDynamicDiffuseGi()` (pure GI Emissive Cards where `areaMode == GiOnly` -> `affectDirect = false, affectGi = true`, updated incrementally with `0 waitIdle()`).
  - Resolve effective per-entity emissive for both `DrawItem` and `syncDynamicDiffuseGi()` as: runtime C ABI `entityEmissiveOverrides_[entity]` if present, else scene `renderable.emissiveOverride ? renderable.emissiveColor : none`.

### R3 — Atlantis Editor App & Atlantis MCP

- **`Atlantis.Editor.Model` & `Atlantis.Editor`:**
  - `SceneObjectPreset`: add `AreaLight` (`"Area Light"`, `2.0 x 0.5 m`, `DirectAndGi`, `intensity = 6`, `range = 10`, pitched `-pi/2` facing `-Y`) and `EmissiveCard` (`"Emissive Card (GI)"`, `2.0 x 1.0 m`, `GiOnly`, `TwoSided = On`, `intensity = 12`, `range = 10`, pitched `-pi/2`), wired into Create menu (`MainWindow.Hierarchy.cs`) and Command Palette (`MainWindow.CommandPalette.cs`), plus default snapshots for all new `Light`/`Renderable` fields in `SceneObjectPresets.Build()`.
  - `HierarchyLightKind`: add `Area` (`All`, `Directional`, `Point`, `Area`), read in `SceneMarkers.ReadLightKinds()`, exposed in `MainWindow.Hierarchy.cs` light filter dropdown (`"Area lights"`).
  - `ViewportGuides.Area(...)`: render world-space rectangle wireframe (`4` border edges + center cross) plus front normal arrow along `-col2` (and opposite arrow when `areaTwoSided == On`), using distinct cyan accent for `GiOnly` pure GI cards and standard light accent for `DirectAndGi`/`DirectOnly`.
  - Inspector: automatically reflects all new `Light` and `Renderable` fields from `authoring.schema` with zero custom protocol code.
- **`Atlantis.Mcp`:**
  - Keep the closed exact/composed tool set and wire protocol unchanged; verify end-to-end MCP discovery (`authoring.schema`), node creation (`create_node`), property authoring (`set_properties`), failure settlement (`authoring.drain_failures`), reload (`authoring.apply_tracked`), and persistence (`authoring.save`) for Area Light, Emissive Card, and Renderable emissive override.

## Architectural Impact

- **ADR required:** [ADR 0380](../adr/0380-scene-authored-area-lights-emissive-override-and-editor-mcp-loop.md).
- **Module boundaries:** Preserved (`AssetSystem` stays independent of `World`/`Renderer`/`Runtime`; `World` carries applied-scene fields without `Renderer`/`Runtime` dependencies; `Connection`/`Remote`/`MCP` keep wire protocol and closed tool set unchanged; `Editor.Model` stays UI-free).
- **Android / Linux:** Both platforms compile cleanly (`build-android` Clang `-Werror`, Linux headless CI Tier 1–3) with `+0` shaders and `+0` C ABI bump.

## Acceptance Criteria

1. **Asset System & Conformance Tests:** Scene source `v27` / artifact `v24` lossless round-trip, legacy `v7..v26` byte preservation, `scene_semantic_schema_tests` (`kSemanticVersion = 16` + new fingerprint pin), `scene_conformance_tests`, and all new domain/constraint refusals pass.
2. **World, Authoring & Codegen Tests:** `scene_world_alignment_tests`, `world_access_validation_tests` (`kMaxAreaLights = 16`), `authoring_validity_tests`, `authoring_session_tests`, `sdk_codegen_tests`, and `csharp: conformance` pass.
3. **Runtime & GPU End-to-End Tests:** Scene-authored Area Light (`DirectAndGi`), Pure GI Emissive Card (`GiOnly`), and `Renderable` emissive override load from cooked `.ascene`, render measurable live Deferred GI PNG deltas (with `0` VVL errors in Debug Fatal-VVL), honor C ABI override precedence, and survive live authoring `Apply` reload.
4. **Editor & MCP Tests:** `Atlantis.Editor.Tests` (`SceneObjectPresets`, `HierarchyFilter`, `Inspector`, `ViewportGuides.Area`) and `Atlantis.Mcp.Tests` (schema + Area Light / Emissive Card / Renderable emissive round-trip) pass with `0` warnings / `0` errors.
5. **Cross-Platform & Zero Regression:** `shader_system` (`<= 66/273/19`, Android `88/3`), `build-android` Clang `-Werror`, `vulkan_backend -L gpu`, and `image_regression -L gpu` pass cleanly.
