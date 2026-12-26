# Plan 0320: Multi-Layer Terrain Splatting & Height-Blend Material (`pbr_terrain_splat`)

- **Spec:** [Spec 0320](../specs/0320-terrain-multilayer-splatting-and-height-blend.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human maintainer joint sign-off (2026-12-27); authorized implementation of Specs/Plans 0313–0315 and ADRs 0347–0349 on `feat/0313-0315-terrain-water-contact-shadows`

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement `MaterialKind::PbrTerrainSplat` (`v16` source / `v15` artifact / `v15` metadata), its 2×2 packed-atlas height-blended Slang shaders (`deferred/terrain_splat`, `pbr_terrain_splat_ibl`, `pbr_terrain_splat_direct_lit`), Renderer/Deferred/Forward integration, Runtime material realization/loading, and cooker support per Spec 0320 and [ADR 0354](../adr/0354-terrain-splat-packed-atlas-material-kind-and-height-blend.md).

## Milestones / Task Breakdown

1. **M1 — Asset System Schema, Parser, Cooker & Loader (`v16` / `v15` / `v15`):**
   - Add `MaterialKind::PbrTerrainSplat` and `MaterialTerrainTilingSpace` to `material_types.h`.
   - Extend `MaterialAssetData`, `ParsedMaterialSource`, `DecodedMaterialArtifact`, and `MaterialMetadata` with trailing inert-by-default terrain splat fields.
   - Implement additive `atlantis_material_source_version: 16` parsing/serialization, `188 B` v15 binary artifact encode/decode, v15 metadata parse/serialize/cross-validation, schema registration in `asset_system_schema.cpp`, and `cookMaterial()` + `atlantis_cook` / `project_cli` / `project_diagnostics` dependency wiring.
   - Add Asset System unit tests covering valid round-trips, invalid field/alpha rejection, and `v10..v15` compatibility.

2. **M2 — Slang Terrain Splat Shaders & Shader Manifest:**
   - Author shared `shaders/common/terrain_splat.slang` (mip-safe BC7-aligned 2×2 quadrant sampling with `maxTileLod = max(0, floor(log2(quadSize)) - 2)`, height-blend, macro tint/AO, and world-XZ/mesh-UV tangent basis).
   - Author `shaders/deferred_opaque_probe/terrain_splat.slang` (`deferred/terrain_splat`) and `shaders/pbr_terrain_splat/pbr_terrain_splat.slang` (`pbr_terrain_splat_ibl` and `pbr_terrain_splat_direct_lit`).
   - Register the 3 shader entries in `shaders/CMakeLists.txt` (Forward pair in `"android"` group, Deferred Windows-only) and update `tests/shader_system/shader_manifest_tests.cpp` caps (`61 → 62` vertex, `229 → 233` graphics total, `63 → 65` Android).

3. **M3 — Renderer `Material`, Push Constants, Deferred & Forward Recording:**
   - Add `MaterialPushConstantLayout::PbrTerrainSplat`, `TerrainSplatMaterialData`, and `PbrTerrainSplatPushConstants` (`128 B`, static-asserted).
   - Wire texture binding (`b1..b5` in Deferred; `b1` + `b5..b8` in Forward IBL; `b1` + `b3..b6` in Forward DirectLit) and push-constant recording in `material.cpp`, `deferred_frame.cpp`, `renderer.cpp`, `scene_render_pipeline.cpp`, and `view_effects.cpp`.
   - Permit opaque `PbrTerrainSplat` in `receivesAmbientOcclusion()` and `deferredMaterialShader()` (`deferred/terrain_splat`) so terrain receives CSM, GTAO, GI, fog, decals, water, and contact shadows seamlessly.

4. **M4 — Runtime Realization, Scene/Async Loading & Verification:**
   - Extend `material_realization.h/.cpp`, `scene_load.cpp`, `async_asset_loader.cpp`, `runtime_application.h/.cpp`, `frame_capture.cpp`, `deferred_opaque_probe.cpp`, and `mesh_preview.cpp` to load, upload, cache, and bind all 5 terrain textures and resolve the 3 terrain shaders from `ShaderManifest`.
   - Add headless Vulkan GPU tests (`tests/vulkan_backend/terrain_splat_gpu_tests.cpp`) verifying Deferred + Forward rendering, height-blend sharpness, macro tinting, zero quadrant mip-bleed, and `VVL_HITS=0`.
   - Run full unit test suite, `shader_manifest_tests`, GPU tests, `image_regression`, and Android build check; update `docs/specs/README.md` on PR.

## Files / Modules Touched (expected)

- **Asset System (`src/asset_system/`):**
  - `include/atlantis/asset_system/material_types.h`
  - `include/atlantis/asset_system/material_source.h`
  - `include/atlantis/asset_system/material_artifact.h`
  - `include/atlantis/asset_system/material_metadata.h`
  - `src/asset_system_schema.cpp`
  - `src/material_source.cpp`
  - `src/material_artifact.cpp`
  - `src/material_metadata.cpp`
  - `src/cook_material.cpp`
  - `src/load_material.cpp`
- **Tools (`src/tools/`):**
  - `asset_cooker/cook_command.cpp`
  - `project_cli/src/project_cli.cpp`
  - `project_model/src/project_diagnostics.cpp`
- **Shaders (`shaders/`):**
  - `common/terrain_splat.slang` (new)
  - `deferred_opaque_probe/terrain_splat.slang` (new)
  - `pbr_terrain_splat/pbr_terrain_splat.slang` (new)
  - `CMakeLists.txt`
- **Renderer (`src/renderer/`):**
  - `include/atlantis/renderer/material.h`
  - `include/atlantis/renderer/scene_render_pipeline.h`
  - `src/pbr_terrain_splat_push_constants.h` (new, private)
  - `src/material.cpp`
  - `src/deferred_frame.cpp`
  - `src/renderer.cpp`
  - `src/scene_render_pipeline.cpp`
  - `src/view_effects.cpp`
- **Runtime (`src/runtime/`):**
  - `include/atlantis/runtime/material_realization.h`
  - `include/atlantis/runtime/runtime_application.h`
  - `src/material_realization.cpp`
  - `src/scene_load.cpp`
  - `src/async_asset_loader.cpp`
  - `src/runtime_application.cpp`
  - `src/frame_capture.cpp`
  - `src/deferred_opaque_probe.cpp`
  - `src/mesh_preview.cpp`
- **Tests (`tests/`):**
  - `asset_system/` (material source/artifact/metadata/cook/load tests)
  - `shader_system/shader_manifest_tests.cpp`
  - `renderer/` (material/push-constant unit tests)
  - `vulkan_backend/terrain_splat_gpu_tests.cpp` (new) + `tests/vulkan_backend/CMakeLists.txt`
- **Docs (`docs/`):**
  - `docs/specs/README.md`, `docs/specs/0313-*.md`, `docs/plans/0313-*.md`, `docs/adr/0347-*.md`

## Sequencing & Dependencies

`M1 (Asset System) → M2 (Shaders & Manifest) → M3 (Renderer) → M4 (Runtime + GPU Verification)`. No dependency on Spec 0321 or Spec 0322; may land before, after, or alongside them.

## Verification Checklist

- [ ] Unit tests: Asset System material `v16`/`v15`/`v15` round-trip, rejection, and `v10..v15` backwards-compatibility tests pass.
- [ ] Unit tests: `shader_manifest_tests` passes with updated caps and Android group closure (`65` entries).
- [ ] Unit tests: Renderer `Material` invariant and `PbrTerrainSplatPushConstants` (`128 B`) layout tests pass.
- [ ] Headless GPU tests: `terrain_splat_gpu_tests` passes on Deferred and Forward IBL paths (height-blend contrast, macro modulation, mip-bleed bounds).
- [ ] Image regression tests: Existing `165/165` golden baselines pass with zero pixel diff.
- [ ] Vulkan Validation Layers clean: `VVL_HITS=0` with Fatal VVL on all new and existing GPU tests.
- [ ] Other: Android shader/library build stays clean (no Deferred/Windows-only leakage into Android group).

## Rollback Plan

Revert the PR commit(s). Because `v16`/`v15`/`v15` material schemas and `MaterialKind::PbrTerrainSplat` are strictly additive, no existing `.amat`, `.meta`, `.ascene`, RHI, or C ABI consumer is affected on rollback.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond standard Vulkan Validation Layers clean, unit/GPU tests green, and human PR review.
