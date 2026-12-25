# Spec 0306 — Standalone & glTF PBR Metallic-Roughness / Occlusion Maps, Neutral IBL Occlusion, and Masked Backface Normals

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Approval:** Approved (user, 2026-12-24; Q1/Q2/Q3 confirmed as recommended; re-landed from reverted Spec 0288 / ADR 0325 / PR #703 and renumbered to Spec 0306 / ADR 0340 on merge with `main` `d83feaa5` per explicit user authorization)
- **Related Plan(s):** [Plan 0306](../plans/0306-project-pbr-maps-and-masked-foliage.md)
- **Related ADR(s):** [ADR 0340](../adr/0340-project-pbr-map-roles-neutral-ibl-occlusion-and-masked-backface-normals.md) (extends [ADR 0241](../adr/0241-masked-backface-normals.md), [ADR-0096](../adr/0096-emissive-texture-slot.md), [ADR-0083](../adr/0083-gltf-importer-scope-and-design-rulings.md), [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0281](../adr/0281-standalone-texture-color-space-and-glb-embedded-image-import.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Enables real-world PBR `metallicRoughnessMap` and `occlusionMap` textures (including shared packed ARM/ORM maps where `R = AO, G = Roughness, B = Metallic` and MR-only maps in IBL scenes) together with `MaterialAlphaMode::Mask` alpha-cutout and `mirrorBackfaceNormal` (`doubleSided` foliage/fences) for standalone `root=assets` projects and standard (non-managed) `.gltf`/`.glb` imports — with **zero new Slang shaders or shader variants**, **zero C ABI / RHI / Vulkan Backend changes**, and **100% preservation of managed `content:texture_*` / sealed `content:managed_*` role isolation and existing material schemas `v10..v14`**.

## Motivation / Problem Statement

Atlantis's GPU shaders already implement all of these material features across both Forward IBL (`pbr_ibl[_normal_map]_occlusion_packed`, plus `local_shadow/`, `ao/`, `ssgi/`, `planar/`, `instanced/`, `skinned/`) and Deferred G-Buffer (`deferred/records_0..7`), including `base.a < alphaCutoff` alpha-cutout discard, `mirrorBackfaceNormal` tangent-plane-preserving backface normal flipping (ADR 0241), `packed.b` metallic, `packed.g` roughness, and `occlusionSampler.r` AO, plus alpha-tested cutout shadow casters (`shadow_cast/mask`, `instanced/shadow_cast_mask`, `skinned/shadow_cast_mask`).

However, five upstream CPU-side gates currently block standalone game projects (such as `atlantis_project`-built projects) and generic `.gltf`/`.glb` imports from using these shaders:

1. **AssetSystem schema (`material_source.cpp`, `material_artifact.cpp`, `material_metadata.cpp`, `load_material.cpp`):** `v11`/`v12`/`v13` reject `alpha_mode: mask` (and non-`0.5` `alpha_cutoff`), and `v14` (`backface_normal: mirror`) is mutually exclusive with `metallic_roughness_map_asset` / `occlusion_map_asset` (ADR 0241 explicitly noted that combining them requires a reviewed format extension).
2. **Asset Cooker (`cook_command.cpp`):** `validManagedMapRoles()` rejects every non-managed `root=assets` and standard glTF `cook-manifest` material referencing `metallic_roughness_map_asset` or `occlusion_map_asset` because it requires `content:texture_<name>/metallic-roughness.png` or `occlusion.png` (which also precludes binding one packed ARM texture to both slots).
3. **glTF Importer (`material_import.cpp`):** Standard (non-managed) `.gltf`/`.glb` import drops `metallicRoughnessTexture`, `occlusionTexture`, and `doubleSided` (for masked normal-mapped foliage/fences), forcing games to lose per-texel metallic/roughness/AO detail or manually approximate scalars.
4. **Runtime Scene Load & Material Realization (`scene_load.cpp`, `material_realization.cpp`, `frame_capture.cpp`):**
   - `scene_load.cpp` rejects non-managed MR/AO textures, requires `loadPreviewBaseColorTexture` + `Rgba8 && mipCount == 1` (preventing BC7 UNORM / mipmapped DDS / >preview-cap textures), and expects duplicate-free unique edges.
   - `material_realization.cpp` falls back from IBL to DirectLit whenever `packedData && !aoData`, and does not deduplicate GPU upload when `metallicRoughnessMap == occlusionMap` (a shared packed ARM texture on the same material).
5. **Renderer (`material.cpp`):** `Material::Material()` asserts `alphaMode == Opaque` whenever `metallicRoughnessMap` or `occlusionMap` is set, and asserts `!metallicRoughnessMap && !occlusionMap` whenever `mirrorBackfaceNormal` is set.

## Goals

- Allow standalone `root=assets` `.material.txt` sources and standard (non-managed) `.gltf`/`.glb` imports to use `metallic_roughness_map_asset` and/or `occlusion_map_asset` — including a **single shared packed ARM/ORM UNORM texture** referenced by both slots with one deduplicated catalog dependency and one GPU texture upload.
- Allow `PbrDirectLit` materials with `alpha_mode: mask` (any `[0, 1]` `alpha_cutoff`) to carry `metallic_roughness_map_asset` and/or `occlusion_map_asset`, and add an explicit additive material schema (`source v15` / `artifact v14` / `metadata v14`) combining `backface_normal: mirror` with `metallic_roughness_map_asset` and/or `occlusion_map_asset` on `PbrDirectLit + Mask + normal_map`.
- Enable IBL rendering (Forward, Deferred, LocalShadow, GTAO, SSGI, Planar, Instancing, Skinning, and `captureMetallicEnvironmentDiagnostic`) for `metallicRoughnessMap`-only materials without an authored `occlusionMap` by reusing the existing 1×1 white `defaultEmissiveTexture` (`{255,255,255,255}` `Rgba8Unorm`, `r = 1.0`) as a neutral occlusion binding — adding **zero** new Slang shaders or shader variants (`ADR 0238`).
- Map standard (non-managed) `.gltf`/`.glb` `metallicRoughnessTexture`, `occlusionTexture` (including shared ARM/ORM), and `doubleSided` (when `alphaMode == MASK` with `normalTexture`) automatically in `atlantis_gltf_importer`, while keeping managed `texturedGroup` glTFs and Bistro spec-gloss / transmission / `BLEND` import semantics unchanged.
- Preserve 100% of existing managed texture role isolation (`content:texture_*` and sealed `content:managed_*` bundles), existing `v10..v14` source / `v9..v13` artifact & metadata byte layouts, Editor managed material authoring (`material_authoring.h`), and all existing image-regression goldens.

## Non-Goals

- Adding any new Slang shader source, SPIR-V shader variant, or `shader_manifest.json` entry.
- Supporting `metallicRoughnessMap` or `occlusionMap` on `MaterialAlphaMode::Blend`, `MaterialAlphaMode::Additive`, `UnlitTextured`, `LitTextured`, `PbrClearcoat`, `PbrSheen`, or `PbrAnisotropic`.
- Supporting `mirrorBackfaceNormal` without `normalMapTexture` or on non-`Mask` materials (ADR 0241 and `renderer_ownership_tests.cpp` invariants remain intact).
- Supporting `occlusionTexture.strength != 1.0` scalar scaling in shaders (non-1.0 values continue to be reported as dropped in the glTF import report, matching `normalTexture.scale`).
- Changing managed `content:texture_*` / `content:managed_*` sealed bundle rules, `Atlantis.Editor` material authoring recipes (`material_authoring.h`), C ABI, RHI, Vulkan Backend, RenderGraph, or `atlantis_project` CLI flags.

## Requirements

### Functional

- **R1 (AssetSystem Material Schemas — `v11..v13` Mask Support & Additive `v15`/`v14` Mapped-Mirror Format).**
  - Add `isManagedTextureSource(CatalogRoot, std::string_view path, std::string_view subKey)` in `asset_catalog.h/.cpp` identifying managed `content:texture_<name>/...` and sealed `content:managed_<name>/source.gltf#texture-role/...` sources.
  - Keep existing `v10..v14` source, `v9..v13` artifact, and `v9..v13` metadata byte-for-byte identical for every currently valid material.
  - On `v11`/`v12`/`v13` source (and `v10`/`v11`/`v12` artifact), accept `alphaMode == MaterialAlphaMode::Opaque || alphaMode == MaterialAlphaMode::Mask` on `MaterialKind::PbrDirectLit` (when `Opaque`, `alphaCutoff == 0.5f` remains required; when `Mask`, any finite `alphaCutoff` in `[0, 1]` is accepted; `Blend` and `Additive` remain rejected).
  - Add additive schema constants:
    - `kMappedMirrorMaterialSourceSchemaVersion = 15` (`material_source.h`)
    - `kMappedMirrorMaterialArtifactSchemaVersion = 14` (`material_artifact.h`)
    - Metadata version line `atlantis_material_metadata_version: 14` (`material_metadata.cpp`)
  - `source v15` / `artifact v14` / `metadata v14` is accepted **iff** `kind == PbrDirectLit`, `alphaMode == Mask`, `normalMapAsset` is present (non-nil / non-zero), at least one of `metallicRoughnessMap` or `occlusionMap` is present (non-nil / non-zero), `mirrorBackfaceNormal == true`, and all lobe extension fields (`clearcoat*`, `sheen*`, `anisotropy*`) are zero.
  - Exact binary layout of `artifact v14` (**144 bytes** fixed): 124-byte v9 header (`schema_version = 14`), little-endian `uint64_t metallicRoughnessMap` (offset `124`, `0` = none), little-endian `uint64_t occlusionMap` (offset `132`, `0` = none), little-endian `uint32_t mirrorFlag = 1` (offset `140`; any value `!= 1` rejected).
  - Cross-validate `sourceSchema == 15 <-> artifactSchema == 14` (and `14 <-> 13` for unmapped mirror) strictly in `load_material.cpp`.

- **R2 (Asset Cooker — Standalone & Standard glTF Role Validation, Dependency Dedup, and Schema Recording).**
  - Preserve `validGltfMapRoles()` for sealed managed glTFs (`--managed-gltf-seal`) and preserve rejection of sealed `texture-role/*` manifests cooked without `--managed-gltf-seal`.
  - In `validManagedMapRoles()` (`cook_command.cpp`):
    - Keep strict role isolation for every managed texture (`isManagedTextureSource`): managed MR/AO textures cannot be bound to `baseColor`/`normal`/`emissive` or swapped with each other, and managed non-MR/AO textures (`source.png`, `normal.png`, etc.) cannot be bound to MR/AO slots.
    - Permit standalone `CatalogRoot::Assets` `CatalogAssetType::Texture` entries in `metallic_roughness_map_asset` and/or `occlusion_map_asset`, including binding the exact same GUID to both slots (shared packed ARM/ORM).
    - In standard (non-sealed) `runCookManifestMode()`, track textures cooked earlier in the same manifest (`Guid -> TextureColorSpace`) and permit non-managed UNORM textures from the manifest in MR/AO slots (including shared ARM/ORM) while rejecting sRGB or un-cooked GUIDs.
  - Deduplicate `dependencies` in `runCookMaterialMode()` (preserving first-seen order) so a shared ARM texture bound to both MR and AO produces exactly one catalog dependency edge.
  - Emit `(artifactSchema = 14, sourceSchema = 15)` in the catalog fragment when `mirrorBackfaceNormal && (mapped || occluded)`.

- **R3 (glTF Importer — Standard `.gltf`/`.glb` PBR Map & Masked Double-Sided Import).**
  - Keep managed (`texturedGroup == true`) import behavior 100% unchanged.
  - For standard (non-managed) `.gltf`/`.glb` materials where `!has_pbr_specular_glossiness`, `alpha_mode != BLEND`, and effective transmission is not active (`!(has_transmission && 0 < transmission_factor <= 1)`):
    - Validate and map `pbr_metallic_roughness.metallic_roughness_texture` to `metallicRoughnessMapAsset` with `TextureUsage::Data` (`--color-space=unorm`), supporting external PNG/JPG/DDS and embedded `.glb` `bufferView` PNG/JPEG images.
    - Validate and map `occlusion_texture` to `occlusionMapAsset` with `TextureUsage::Data` (`--color-space=unorm`); when it references the same image/URI as `metallicRoughnessTexture`, both reuse the identical texture GUID and single `cook_manifest.txt` entry. Report `occlusionTexture.strength=<v>` as dropped when `scale != 1.0f`.
    - Include both mapped textures in `collectMaterialAssetGuids()` and `checkMaterials()` (`TextureUsage::Data`, preventing accidental PNG/JPG sharing with `TextureUsage::Color`).
  - For standard (non-managed) `.gltf`/`.glb` materials with `m.double_sided`:
    - When `source.kind == PbrDirectLit && source.alphaMode == MaterialAlphaMode::Mask && source.normalMapAsset.has_value()`, set `source.mirrorBackfaceNormal = true` and emit a report line mapping `doubleSided -> backface_normal=mirror`.
    - Otherwise (including `OPAQUE`, `BLEND`, `KHR_materials_transmission`, or `MASK` without `normalTexture`), keep reporting `doubleSided` as dropped under Ruling 3.
  - On `BLEND`, active-transmission, or spec-gloss materials, keep reporting `metallicRoughnessTexture` / `occlusionTexture` as dropped.

- **R4 (Runtime Scene Load, Shared ARM Dedup, Neutral IBL Occlusion Fallback & Diagnostics).**
  - In `scene_load.cpp`:
    - Preserve strict managed-role rejection whenever `isManagedTextureSource(record.source)` is true (managed MR/AO cannot appear in base/normal/emissive or swapped; managed non-MR/AO cannot appear in MR/AO).
    - For non-managed textures referenced by `metallicRoughnessMap` or `occlusionMap`: require `dependencies.empty()`, require a matching dependency edge in `materialEntry.dependencies` (`count == 1`), load via `as::loadTextureAsset(entry.artifact, entry.metadata)` (supporting RGBA8 and BC7 UNORM and multi-mip DDS textures without preview size caps), and require `colorSpace == TextureColorSpace::Unorm` (failing fatally with `SceneDependencyLoadFailed` otherwise).
  - In `material_realization.cpp`:
    - When `occlusionTextureData != nullptr && candidate.occlusionTextureAssetId == candidate.packedTextureAssetId`, reuse the already-created `packedTexture` pointer inside `realizeOneMaterialCandidate()` without allocating or uploading a second GPU texture.
    - When `environmentEnabled && packedData != nullptr && aoData == nullptr` and the existing `occlusionPackedFragmentSpirv` / `occlusionNormalPackedFragmentSpirv` SPIR-V is available:
      - Keep `ibl = true`.
      - Bind `&defaultEmissiveTexture` (existing 1×1 `{255,255,255,255}` `Rgba8Unorm`, `r = 1.0`) as the material's `occlusionTexture` so Forward IBL (`pbr_ibl[_normal_map]_occlusion_packed`), Deferred (`deferred/records_6|7`), LocalShadow, GTAO, SSGI, Planar, Hardware Instancing, and GPU Skinning all operate with **zero** new shaders.
  - In `frame_capture.cpp` (`captureMetallicEnvironmentDiagnostic`):
    - Update `expectsIbl` and `ao != nullptr` validation to account for packed MR-only IBL materials bound with the neutral `defaultEmissiveTexture_` AO fallback.

- **R5 (Renderer Material Contract Widening).**
  - In `src/renderer/src/material.cpp`:
    - Allow `alphaMode_ == MaterialAlphaMode::Opaque || alphaMode_ == MaterialAlphaMode::Mask` when `occlusionMap` or `metallicRoughnessMap` is non-null.
    - Lift `!metallicRoughnessMap_ && !occlusionMap_` from the `mirrorBackfaceNormal_` assertion while keeping all ADR 0241 invariants (`PbrDirectLit`, `Mask`, `normalMapTexture_ != nullptr`, zero lobe extensions).

- **R6 (Verification & Regression Coverage).**
  - Unit tests in `tests/asset_system/` (`material_source_tests.cpp`, `cook_material_tests.cpp`, `load_material_tests.cpp`), `tests/tools/asset_cooker/cook_command_tests.cpp`, `tests/tools/gltf_importer/gltf_material_tests.cpp`, `tests/renderer/renderer_ownership_tests.cpp`, and `tests/runtime/scene_load_tests.cpp` covering every new path and negative refusal plus unchanged managed-role isolation.
  - Live Fatal-VVL (`VVL = 0`) GPU test in `tests/runtime/material_realization_gpu_tests.cpp` verifying:
    1. Shared packed ARM texture (`metallicRoughnessMap == occlusionMap`) uploads once and renders cleanly.
    2. MR-only material under IBL binds neutral white AO fallback and renders with `MaterialEnvironmentBinding::Ibl` in both Forward and Deferred paths.
    3. `Mask + normalMap + ARM + mirrorBackfaceNormal` (`source v15` / `artifact v14`) cooks, loads, and renders cleanly in both Forward IBL and Deferred paths with `VVL = 0`.
  - All existing affected test suites (`asset_system`, `asset_cooker`, `gltf_importer`, `renderer`, `runtime_scene`, `asset_rebuild_host`, `material_realization_gpu`, `runtime_smoke_gpu` Spec 0212 R3) pass with zero regressions.

### Non-functional

- **Zero Shader & Zero VRAM Overhead When Unused:** `0` new Slang shaders or SPIR-V files (`ADR 0238`), `0 B` extra GPU memory when a scene does not use MR/AO maps, and `50%` VRAM savings on shared ARM textures via single-upload deduplication.
- **No C ABI / Managed Assembly Breakage:** Zero changes to `atlantis_runtime_capi.h`, `Atlantis.Engine`, `Atlantis.Editor`, RHI, Vulkan Backend, or RenderGraph.

## Proposed Design

1. **Additive Schema `v15`/`v14` + `Mask` Widening (`asset_system`):** Existing `v10..v14` sources and `v9..v13` artifacts stay untouched; `v11..v13` sources (`v10..v12` artifacts) accept `Mask`; `v15` source (`v14` artifact, 144 B; `v14` metadata) encodes `mirrorBackfaceNormal` alongside `metallicRoughnessMap` and/or `occlusionMap`.
2. **Managed vs. Standalone Role Boundary (`asset_catalog`, `cook_command`, `scene_load`):** Factor out `isManagedTextureSource()` so managed `content:texture_*` and sealed `content:managed_*` assets keep their exact closed role rules, while standalone `root=assets` and standard glTF UNORM textures can freely bind to MR and/or AO slots (including shared ARM/ORM) and load through `loadTextureAsset()` with full RGBA8/BC7/mip support.
3. **Standard glTF/GLB Mapping (`material_import.cpp`):** Map `metallicRoughnessTexture`, `occlusionTexture` (deduplicated when sharing an image), and `doubleSided` (on masked normal-mapped PBR materials) into the native material grammar; keep managed `texturedGroup` and spec-gloss / transmission / `BLEND` untouched.
4. **Neutral 1×1 White AO Fallback (`material_realization.cpp`, `frame_capture.cpp`, `material.cpp`):** Reuse the runtime's already-resident `defaultEmissiveTexture` (`Rgba8Unorm {255,255,255,255}`) as the neutral AO texture when `environmentEnabled && packedData && !aoData`, satisfying `Material`'s existing `Ibl + packed => occlusionMap != nullptr` invariant and automatically activating every existing Forward/Deferred/Shadow/AO/SSGI/Planar/Instanced/Skinned shader path with zero new shader variants.

## Architectural Impact

Extends [ADR 0241](../adr/0241-masked-backface-normals.md) (additive `source v15` / `artifact v14` / `metadata v14` material schema combining masked backface normal mirroring with MR/AO maps), [ADR-0083](../adr/0083-gltf-importer-scope-and-design-rulings.md) (standard glTF/GLB MR/AO and masked `doubleSided` mapping), and [ADR-0096](../adr/0096-emissive-texture-slot.md) (reusing the 1×1 white `defaultEmissiveTexture` as neutral AO for MR-only IBL materials under [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)), recorded in [ADR 0340](../adr/0340-project-pbr-map-roles-neutral-ibl-occlusion-and-masked-backface-normals.md). Introduces no new module dependencies, shaders, RHI/Vulkan/RenderGraph APIs, C ABI symbols, threads, or third-party dependencies.

## Risks & Open Questions

- **Q1 (Reuse `defaultEmissiveTexture` as neutral 1×1 white AO fallback for MR-only IBL materials):** Bind the existing 1×1 `{255,255,255,255}` `Rgba8Unorm` `defaultEmissiveTexture` as `occlusionMap` when `environmentEnabled && packedData && !aoData` so Forward IBL, Deferred, LocalShadow, GTAO, SSGI, Planar, Instancing, and Skinning all work with **zero** new shaders (`ADR 0238`)? **(Recommended: yes)**
- **Q2 (Additive `source v15` / `artifact v14` / `metadata v14` for mapped + mirrored Mask materials):** Introduce additive `v15`/`v14` (fixed 144 B artifact) for `mirrorBackfaceNormal` + MR/AO while leaving `v10..v14` sources and `v9..v13` artifacts byte-identical for all existing content? **(Recommended: yes)**
- **Q3 (Standard glTF `doubleSided` mapping scope):** Map glTF `doubleSided: true` to `backface_normal: mirror` only on standard (non-managed) `PbrDirectLit + MASK + normalTexture` materials (matching ADR 0241), leaving `OPAQUE`/`BLEND`/transmission/no-normal-map `doubleSided` reported as dropped? **(Recommended: yes)**

## Out of Scope / Future Work

- Adding `occlusionTexture.strength` push-constant scaling or `normalTexture.scale` scaling.
- Exposing `Mask` or `mirrorBackfaceNormal` editing inside the managed `Atlantis.Editor` material recipe panel (`material_authoring.h`).
- Supporting MR/AO maps on `Blend` / `Additive` or clearcoat/sheen/anisotropic material kinds.
