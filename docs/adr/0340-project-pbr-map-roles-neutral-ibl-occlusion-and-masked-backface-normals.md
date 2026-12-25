# ADR 0340 — Project PBR Map Roles, Neutral IBL Occlusion Binding, and Masked Mapped Backface Normals

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Atlantis maintainers
- **Acceptance:** Accepted (user, 2026-12-24; re-landed from reverted ADR 0325 / Spec 0288 / PR #703 and renumbered to ADR 0340 / Spec 0306 on merge with `main` `d83feaa5` per explicit user authorization)
- **Related Spec:** [Spec 0306](../specs/0306-project-pbr-maps-and-masked-foliage.md)
- **Extends:** [ADR 0241](0241-masked-backface-normals.md), [ADR-0096](0096-emissive-texture-slot.md), [ADR-0083](0083-gltf-importer-scope-and-design-rulings.md), [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0281](0281-standalone-texture-color-space-and-glb-embedded-image-import.md)

## Context

Atlantis's Forward IBL and Deferred G-Buffer shaders already support packed metallic-roughness (`G = roughness`, `B = metallic`), material occlusion (`R = AO`), alpha-cutout (`MaterialAlphaMode::Mask` with `alphaCutoff`), and tangent-plane-preserving backface normal mirroring (`mirrorBackfaceNormal`, ADR 0241). However, earlier milestones restricted MR/AO maps to `Opaque` managed `content:texture_*` / sealed `content:managed_*` paths, left MR-only materials without an IBL shader path, dropped MR/AO and `doubleSided` in standard `.gltf`/`.glb` imports, and kept `mirrorBackfaceNormal` (`source v14` / `artifact v13`) mutually exclusive with MR/AO maps.

Standalone game projects built with `atlantis_project` and standard `.gltf`/`.glb` assets (e.g., photogrammetry terrains with wet/dry ARM maps, PBR props with embedded `metallicRoughnessTexture` / `occlusionTexture`, and double-sided alpha-cutout foliage/fences) need these capabilities without weakening managed-content role guarantees or violating ADR 0238's shader-variant discipline.

## Decision

1. **Additive `source v15` / `artifact v14` / `metadata v14` schema + `Mask` widening on `v11..v13`.**
   - Keep `source v10..v14`, `artifact v9..v13`, and `metadata v9..v13` byte-identical for all existing materials, while allowing `alphaMode == Mask` (with `[0, 1]` `alphaCutoff`) alongside `Opaque` on `v11..v13` (`artifact v10..v12`) `PbrDirectLit` materials (`Blend` and `Additive` remain rejected).
   - Introduce `source v15` (`kMappedMirrorMaterialSourceSchemaVersion = 15`), `artifact v14` (`kMappedMirrorMaterialArtifactSchemaVersion = 14`, fixed **144 bytes**: 124 B v9 header + `uint64_t metallicRoughnessMap` + `uint64_t occlusionMap` + `uint32_t mirrorFlag = 1`), and `metadata v14` for `PbrDirectLit + Mask + normalMap + (metallicRoughnessMap || occlusionMap) + mirrorBackfaceNormal`. Reject all invalid combinations, non-1 mirror flags, and mismatched catalog `(sourceSchema, artifactSchema)` pairs fail-closed.

2. **Explicit boundary between managed texture roles and standalone / standard glTF textures.**
   - Define `isManagedTextureSource()` in `atlantis::asset_system` (`content:texture_<name>/...` and sealed `content:managed_<name>/source.gltf#texture-role/...`).
   - Enforce existing strict one-role-per-file isolation for every managed texture across `atlantis_asset_cooker`, `scene_load.cpp`, and `material_authoring.h`.
   - Allow non-managed `CatalogRoot::Assets` textures and standard (non-sealed) glTF manifest UNORM textures in `metallicRoughnessMap` and/or `occlusionMap`, including binding a single shared packed ARM/ORM texture GUID to both slots with a deduplicated catalog dependency edge and single GPU texture upload.
   - Load non-managed MR/AO textures in `scene_load.cpp` via `loadTextureAsset()` (enforcing `TextureColorSpace::Unorm` and `dependencies.empty()`, supporting both `Rgba8` and `Bc7` and mipmapped DDS artifacts).

3. **Zero-shader-variant neutral AO binding for MR-only IBL materials.**
   - Rather than adding new `pbr_ibl[_normal_map]_metallic_roughness` shader variants across Forward, LocalShadow, AO, SSGI, Planar, Instanced, and Skinned pipelines (which would multiply variant count contrary to ADR 0238), reuse the runtime's existing 1×1 white `defaultEmissiveTexture` (`Rgba8Unorm {255,255,255,255}`, ADR-0096) as the neutral `occlusionMap` (`r = 1.0`, mathematically equivalent to unoccluded AO) whenever `environmentEnabled && packedData && !aoData` and the existing `occlusion_packed` SPIR-V is available.
   - This preserves `Material`'s `Ibl + packed => occlusionMap != nullptr` invariant and activates Forward IBL, Deferred G-Buffer (`deferred/records_6|7`), GTAO, SSGI, LocalShadow, Planar, Hardware Instancing, GPU Skinning, and `captureMetallicEnvironmentDiagnostic` with **zero** new shaders.

4. **Standard `.gltf`/`.glb` PBR map and masked `doubleSided` mapping.**
   - In standard (non-managed) glTF/GLB import (`!texturedGroup`), map `metallicRoughnessTexture` and `occlusionTexture` as `TextureUsage::Data` (`--color-space=unorm`) on non-spec-gloss, non-`BLEND`, non-transmission materials (deduplicating shared ARM/ORM images to one texture GUID/cook line), and map `doubleSided: true` to `backface_normal: mirror` when `alphaMode == Mask && normalMapAsset.has_value()`.
   - Preserve managed `texturedGroup`, Bistro spec-gloss, `KHR_materials_transmission`, and `BLEND` reporting unchanged.

## Consequences

### Positive

- Unlocks full glTF 2.0 PBR roughness/metallic/AO maps, shared packed ARM textures (50% fewer texture uploads/memory), IBL on MR-only assets, and physically lit double-sided alpha-cutout foliage/fences across both Forward and Deferred paths.
- Adds **0** Slang shaders, **0** SPIR-V variants, **0** RHI/Vulkan/RenderGraph/C ABI changes, and **0** regressions to managed Editor authoring or existing schemas.

### Negative / Trade-offs

- MR-only IBL materials in Deferred G-Buffer sample the 1×1 white neutral AO texture (`deferred/records_6|7`) instead of compiling a separate path (`records_2|3`), adding one cached L1 1×1 texel fetch in exchange for unified `Material::occlusionMap()` invariants across Forward and Deferred.
- `occlusionTexture.strength != 1.0` remains unscaled (reported in glTF import logs) until a future push-constant/shader spec needs per-material AO strength.

## Alternatives Considered

- **Compile new `pbr_ibl[_normal_map]_metallic_roughness` shader permutations (no occlusion sampler):** Rejected — would add dozens of SPIR-V permutations across Forward, LocalShadow, AO, SSGI, and Planar passes in violation of ADR 0238 when a 1×1 white texture produces identical shading at zero shader cost.
- **Relax `isMetallicRoughnessSource()` / `isOcclusionSource()` globally:** Rejected — would break managed Editor texture-role guarantees and existing `cook_manifest_mode_tests` / `asset_rebuild_host_tests` security checks.
- **Widen `source v14` / `artifact v13` in place for mapped+mirrored materials:** Rejected — would alter the fixed 128-byte `artifact v13` layout asserted by existing ADR 0241 tests and break fail-closed schema validation.
