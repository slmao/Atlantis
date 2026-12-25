# Plan 0306 — Standalone & glTF PBR Metallic-Roughness / Occlusion Maps, Neutral IBL Occlusion, and Masked Backface Normals

- **Spec:** [Spec 0306](../specs/0306-project-pbr-maps-and-masked-foliage.md)
- **ADR:** [ADR 0340](../adr/0340-project-pbr-map-roles-neutral-ibl-occlusion-and-masked-backface-normals.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Joint Human Review:** Approved (user, 2026-12-24; Q1/Q2/Q3 confirmed as recommended; re-landed from reverted Spec 0288 / PR #703 and renumbered to Spec 0306 / Plan 0306 / ADR 0340 on merge with `main` `d83feaa5` per explicit user authorization)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement standalone `root=assets` and standard `.gltf`/`.glb` PBR `metallicRoughnessMap` + `occlusionMap` (including shared packed ARM/ORM maps and MR-only IBL via neutral 1×1 white AO fallback) combined with `MaterialAlphaMode::Mask` and `mirrorBackfaceNormal` (`source v15` / `artifact v14` / `metadata v14`) across `AssetSystem`, `asset_cooker`, `gltf_importer`, `Runtime`, and `Renderer` — with zero new shaders, zero C ABI / RHI changes, and full preservation of managed-texture role isolation.

## Milestones / Task Breakdown

1. **M1 — AssetSystem Schema & Managed-Source Predicate (R1):**
   - Add `isManagedTextureSource()` in `asset_catalog.h` / `asset_catalog.cpp`.
   - Add `kMappedMirrorMaterialSourceSchemaVersion = 15` (`material_source.h`) and `kMappedMirrorMaterialArtifactSchemaVersion = 14` (`material_artifact.h`).
   - Update `material_source.cpp`, `material_artifact.cpp`, `material_metadata.cpp`, and `load_material.cpp` to allow `alphaMode == Mask` on `v11..v13` (artifact `v10..v12`), support `source v15` / `artifact v14` (144 B) / `metadata v14` for mapped+mirrored Mask materials, and cross-validate `15 <-> 14` (and `14 <-> 13`) in catalog loading while keeping `v10..v14` / `v9..v13` byte-identical.
2. **M2 — Asset Cooker & glTF Importer Integration (R2, R3):**
   - Update `src/tools/asset_cooker/cook_command.cpp`: separate managed texture role enforcement (`isManagedTextureSource`) from standalone `root=assets` and standard manifest UNORM texture validation; track cooked manifest texture color spaces for non-sealed `runCookManifestMode()`; deduplicate material `dependencies`; write `(artifactSchema=14, sourceSchema=15)` for mapped+mirrored materials; keep sealed `validGltfMapRoles()` untouched.
   - Update `src/tools/gltf_importer/material_import.cpp`: on standard (non-managed) glTF/GLB materials (`!specGloss`, not `BLEND`, no active transmission), validate and map `metallicRoughnessTexture` and `occlusionTexture` (deduplicated when sharing an image) as `TextureUsage::Data` (`--color-space=unorm`), report non-1.0 `occlusionTexture.scale`, and map `doubleSided` to `mirrorBackfaceNormal` when `alphaMode == Mask && normalMapAsset.has_value()`.
3. **M3 — Runtime Scene Load, Shared ARM Dedup, Neutral IBL AO & Renderer Contract (R4, R5):**
   - Update `src/renderer/src/material.cpp`: allow `Mask` with `metallicRoughnessMap` / `occlusionMap`, and allow `mirrorBackfaceNormal` alongside `metallicRoughnessMap` / `occlusionMap` on `PbrDirectLit + Mask + normalMapTexture`.
   - Update `src/runtime/src/scene_load.cpp`: preserve managed-texture role checks while allowing non-managed UNORM textures (RGBA8 or BC7, any mip count) via `loadTextureAsset()` in MR/AO slots (including shared ARM with deduplicated dependency edge).
   - Update `src/runtime/src/material_realization.cpp`: deduplicate GPU texture upload inside `realizeOneMaterialCandidate()` when `occlusionTextureAssetId == packedTextureAssetId`; bind `&defaultEmissiveTexture` as neutral 1×1 white AO fallback when `environmentEnabled && packedData && !aoData` so Forward IBL, Deferred, LocalShadow, GTAO, SSGI, Planar, Instancing, and Skinning stay enabled with zero new shaders.
   - Update `src/runtime/src/frame_capture.cpp`: update `captureMetallicEnvironmentDiagnostic` `expectsIbl` / neutral-AO check.
4. **M4 — Unit, Cooker, Importer & Fatal-VVL Live GPU Verification (R6):**
   - Extend unit/integration tests across `tests/asset_system/`, `tests/tools/asset_cooker/`, `tests/tools/gltf_importer/`, `tests/renderer/`, and `tests/runtime/scene_load_tests.cpp`.
   - Add Fatal-VVL (`VVL = 0`) GPU tests in `tests/runtime/material_realization_gpu_tests.cpp` covering shared ARM dedup, MR-only + IBL neutral AO fallback, and `source v15` / `artifact v14` (`Mask + normalMap + ARM + mirrorBackfaceNormal`) across Forward IBL and Deferred paths.
   - Build affected Release targets (`/WX`, 0 warnings), run all targeted CTests (`asset_system`, `asset_cooker`, `gltf_importer`, `renderer`, `runtime`, `material_realization_gpu`, `runtime_smoke_gpu` Spec 0212 R3), check performance gate applicability, and update `docs/specs/README.md`.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `docs/specs/0306-project-pbr-maps-and-masked-foliage.md`, `docs/plans/0306-project-pbr-maps-and-masked-foliage.md`, `docs/adr/0340-project-pbr-map-roles-neutral-ibl-occlusion-and-masked-backface-normals.md`, `docs/specs/README.md` | Governance spec, plan, ADR, and spec index row | Governance |
| `src/asset_system/include/atlantis/asset_system/asset_catalog.h`, `src/asset_system/src/asset_catalog.cpp` | Add `isManagedTextureSource()` predicate | R1, R2, R4 |
| `src/asset_system/include/atlantis/asset_system/{material_source.h,material_artifact.h}`, `src/asset_system/src/{material_source.cpp,material_artifact.cpp,material_metadata.cpp,load_material.cpp}` | Allow `Mask` on `v11..v13`/`v10..v12`; add additive `source v15` / `artifact v14` (144 B) / `metadata v14` mapped-mirror schema & catalog cross-check | R1 |
| `src/tools/asset_cooker/cook_command.cpp` | Standalone `root=assets` & standard manifest UNORM MR/AO validation, dependency dedup, `v15`/`v14` catalog schema emission, preserved managed-role isolation | R2 |
| `src/tools/gltf_importer/material_import.cpp` | Standard glTF/GLB `metallicRoughnessTexture`, `occlusionTexture` (shared ARM), and masked normal-mapped `doubleSided -> mirrorBackfaceNormal` mapping | R3 |
| `src/renderer/src/material.cpp` | Allow `Mask` with MR/AO and `mirrorBackfaceNormal` with MR/AO on `PbrDirectLit + Mask + normalMap` | R5 |
| `src/runtime/src/scene_load.cpp` | Non-managed UNORM MR/AO loading via `loadTextureAsset()` (RGBA8/BC7/mips, shared ARM), preserving managed-role checks | R4 |
| `src/runtime/src/material_realization.cpp` | Shared ARM single-upload dedup; neutral 1×1 white AO (`defaultEmissiveTexture`) fallback for IBL + MR-only | R4 |
| `src/runtime/src/frame_capture.cpp` | Update `captureMetallicEnvironmentDiagnostic` `expectsIbl` / neutral-AO invariant | R4 |
| `tests/asset_system/{material_source_tests.cpp,cook_material_tests.cpp,load_material_tests.cpp}` | Schema `v11..v13` Mask & `v15`/`v14` round-trip, byte layout, and refusal tests | R6 |
| `tests/tools/asset_cooker/cook_command_tests.cpp` | Standalone shared ARM cook, dependency dedup, and managed-role refusal tests | R6 |
| `tests/tools/gltf_importer/gltf_material_tests.cpp` | Standard glTF/GLB MR, AO, shared ARM, masked `doubleSided`, and BLEND/transmission drop tests | R6 |
| `tests/renderer/renderer_ownership_tests.cpp` | `Material` contract tests for `Mask` + MR/AO and `mirrorBackfaceNormal` + MR/AO | R6 |
| `tests/runtime/{scene_load_tests.cpp,material_realization_gpu_tests.cpp}` | Scene load UNORM/sRGB/managed-role tests + live Fatal-VVL GPU Forward & Deferred tests | R6 |

## Sequencing & Dependencies

`M1 (AssetSystem Schema)` → `M2 (Cooker & glTF Importer)` → `M3 (Renderer & Runtime Realization)` → `M4 (Unit + Fatal-VVL GPU Verification)`. Zero shader, RHI, Vulkan Backend, RenderGraph, or C ABI modifications.

## Verification Checklist

- [x] `R1`: `atlantis_asset_system_tests` (`685/685` PASS, `125,832` assertions) verified byte-identical `v10..v14`/`v9..v13`, `Mask` on `v11..v13`, exact 144-byte `artifact v14` / `source v15` / `metadata v14` round-trip, catalog `(15, 14)` cross-checks, and invalid-input refusals.
- [x] `R2`: `atlantis_asset_cooker_command_tests` (`65/65` PASS, `680` assertions) verified standalone `root=assets` shared ARM material cooking, deduplicated dependency edge, `v15`/`v14` catalog fragments, and unchanged managed `content:texture_*` / sealed `content:managed_*` role rejections.
- [x] `R3`: `atlantis_gltf_importer_tests` (`56/56` PASS, `2,955` assertions, incl. real 551-mesh/254-material Bistro E2E and managed `texturedGroup` seal tests) verified standard `.gltf`/`.glb` mapping of `metallicRoughnessTexture`, `occlusionTexture`, shared ARM single-manifest dedup, and masked normal-mapped `doubleSided`, while preserving Bistro spec-gloss, transmission, `BLEND`, and managed `texturedGroup` behavior.
- [x] `R4` & `R5`: `atlantis_shader_system_tests` (`53/53` PASS, `2,382` assertions, `0` new shader variants), `atlantis_renderer_tests` (`75/75` PASS, `4,832` assertions), `atlantis_runtime_tests` affected tags (`111/111` PASS, `4,120` assertions incl. `asset-rebuild`, `asset-import`, `scene_load_tests`, `reflection`, `spec0289`), `atlantis_project_model_tests` (`9/9` PASS, `206` assertions), Fatal-VVL (`VVL = 0`) GPU + C ABI CTest (`25/25` PASS: `Spec 0288/0305` `loadAndBakeScene`, `realizePendingMaterials` shared ARM single-upload + MR-only IBL neutral white AO, Forward IBL E2E, Deferred + ProbeHybrid E2E, `Spec 0212 R3` Forward/Deferred IBL parity + `captureMetallicEnvironmentDiagnostic`, `Spec 0289/0299` GPU 4/4, and C ABI v1.21 9/9), and `atlantis_image_regression_gpu_tests` (`166/166` PASS, `221,865` assertions, `0` golden diffs).
- [x] `R6` (Performance Gate applicability): All modified Release targets compiled cleanly with `/WX` (`0` warnings) and zero new shaders were added (`0` steady-state frame-loop edits; touches only load/init/diagnostic paths in `material.cpp`, `scene_load.cpp`, `material_realization.cpp`, `frame_capture.cpp`). No committed baseline under `tests/performance/baselines` matches this host's AMD driver `2.0.424` / Vulkan `1.4.367` (`verdict: "incomparable"` as established on `main`).

## Rollback Plan

Revert the PR commit(s): all existing material schemas (`v10..v14` source, `v9..v13` artifact/metadata), shaders, RHI, Vulkan Backend, C ABI, managed assemblies, and image-regression goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
