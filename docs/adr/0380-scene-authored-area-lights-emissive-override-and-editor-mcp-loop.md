# ADR 0380: Scene-Authored Area Lights, Renderable Emissive Overrides & Zero-Protocol-Bump Editor/MCP Loop

- **Status:** Accepted
- **Date:** 2026-12-28
- **Spec:** [Spec 0346](../specs/0346-scene-area-lights-emissive-authoring.md)
- **Plan:** [Plan 0346](../plans/0346-scene-area-lights-emissive-authoring.md)

## Context

Wave 15A ([Spec 0340](../specs/0340-incremental-dynamic-surface-cache-and-emissive-gi.md)) and Wave 15B ([Spec 0342](../specs/0342-area-lights-emissive-cards-and-surfel-bent-normal.md)) introduced runtime per-entity emissive overrides and 16 rectangular Area Lights / Pure GI Emissive Cards via C ABI `v1.30`–`v1.32`. Bringing these features into persistent scenes, `Atlantis.Editor`, and `Atlantis.Mcp` requires deciding:

1. How Area Lights and Emissive Cards are modeled in `scene::Light` / `world::Light` and oriented from node transforms.
2. Whether new `Light` / `Renderable` fields belong in `worldSchema()` or follow the existing applied-scene (`sceneOnly`) pattern.
3. How new authoring validation failures map onto `connection::authoring::Error` and `atlantis.remote/1`.
4. How scene-authored lights/emissives compose with runtime C ABI overrides in `RuntimeApplication`.

## Decision

1. **Unified `LightKind::Area` with `AreaEmissionMode` & `-Z` Forward Convention (`D1`):**
   - Extend `LightKind` (`DecodedLightKind`, `scene::LightKind`, `world::LightKind`) with `Area = 2` instead of introducing a fourth exclusive node component. This reuses all existing Light exclusivity, hierarchy, marker, and gizmo plumbing.
   - Model direct/GI routing with a single 3-state enum `AreaEmissionMode { DirectAndGi = 0, GiOnly = 1, DirectOnly = 2 }` plus `AreaTwoSidedSwitch { Off = 0, On = 1 }`, eliminating impossible `(affectDirect=false, affectGi=false)` configurations and keeping value `0` as the zero-cost default for non-Area lights.
   - Derive world-space orientation strictly from the owning node's `WorldMatrix` with front normal `N = normalize(-col2)` (`right = normalize(-col0)`, `up = orthonormalize(col1, right)` so `cross(right, up) == N`), matching `Camera` and `DirectionalLight` forward conventions so Editor rotation gizmos and `ViewportGuides.Area` behave consistently across all light types.

2. **Schema-Driven Authoring (`kSemanticVersion = 16`), Applied-Scene Fields in `World`, Zero Wire/C ABI Break (`D2`):**
   - Put all new fields (`Light.areaWidth`, `Light.areaHeight`, `Light.areaTwoSided`, `Light.areaMode`, `Renderable.emissiveOverride`, `Renderable.emissiveColor`) in `assetSystemSchema()` + `sceneSchema()` (`kSemanticVersion = 16`), with additive scene source `v27` and scene artifact `v24` (bits 17 & 18) leaving existing `v7..v26` / `v7..v23` assets byte-identical.
   - Add `LightKind::Area = 2` to `world::LightKind` (`worldSchema()`) for 1:1 enum alignment (`scene_world_alignment_tests`) and regenerate `world.h` / `World.g.cs` / conformance vectors; keep the new Area geometry/mode and Renderable emissive fields as applied-scene members on `world::Light` / `world::Renderable` outside `worldSchema()`, matching `shadowDepthOffset`, `shadowWidth`, `shadowPcf`, `shadowCascadeDistance`, and `planarReflection`.
   - Map all new authoring constraint refusals to existing `connection::authoring::Error::FieldOutOfDomain` (plus `LightRangeMatchesKind` / `InvalidLocalShadowSelection`), preserving `atlantis.remote/1`, C ABI `v1.34`, and MCP's closed tool list without wire churn.

3. **Lossless `emissive_override=<0|1> <r> <g> <b>` Encoding & Deterministic Runtime Composition (`D3`):**
   - Serialize `Renderable` emissive overrides whenever `!isDefault()` (`enabled || color != {0,0,0}` bit-for-bit), matching `CameraShadowGrade` so toggling `emissiveOverride` Off/On in the Inspector preserves the artist's HDR color losslessly.
   - In `RuntimeApplication`, runtime C ABI `atlantis_rt_set_entity_emissive` overrides scene-authored `Renderable.emissiveOverride` per entity; scene-authored active `Area` lights merge deterministically with C ABI `lightHost_.areaLights()` (capped at `16`, C ABI retaining priority ordering) and feed both `DeferredResolve`/`light_surfaces` and Wave 15A's zero-`waitIdle()` Pure GI Emissive Card incremental voxelizer.

## Consequences

- **Positive:** Artists and AI agents gain full persistent authoring, Inspector editing, Create presets, Hierarchy filtering, 3D rectangle + normal viewport guides, and live GI preview with zero new shaders, zero C ABI bump, and zero wire protocol changes.
- **Trade-offs:** Changing `world::LightKind` requires regenerating committed `world.h`, `World.g.cs`, and `schema.world` conformance vectors; new authoring constraint errors share `FieldOutOfDomain` rather than dedicated wire codes (matching Specs 0044–0339 precedent).

## Alternatives Considered

- **Separate `AreaLight` node component:** Rejected; adds a 4th mutually-exclusive component type, duplicates color/intensity/range plumbing, and breaks existing light filtering/marker/inspector grouping.
- **Two independent booleans (`affectDirect`, `affectGi`):** Rejected; admits a nonsensical `(Off, Off)` state and requires extra cross-field validation.
- **Adding dedicated MCP `create_area_light` tool:** Rejected per ADR-0138; MCP stays a thin closed-tool client over `authoring.schema` + `create_node` + `set_properties`.
