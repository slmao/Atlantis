# ADR 0389: Pure-Managed PBR Material Codecs & Deterministic `gltf_import` Skinned/Animation Resolution in `Atlantis.WebExport.Authoring`

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-30) alongside Spec 0355 and Plan 0355
- **Related Spec:** [Spec 0355](../specs/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md)

## Context

After P1-A ([ADR 0381](0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md)) through P2-A ([ADR 0387](0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md)), `Atlantis.WebExport.Authoring` exports static `v3` meshes deterministically to glTF 2.0, but ignores native `.material.txt` PBR definitions/textures and cannot export `type=gltf_import` rigged characters or animations (such as `examples/csharp/RuinsAdventure`). Phase 02 Stage 2 (P2-B) requires rich PBR material/texture fidelity and skeletal animation export while preserving zero-NuGet pure-managed isolation and zero native-tool coupling.

## Decision

### D1 — Pure-Managed `.material.txt` (v10–v15) → glTF 2.0 PBR + `KHR_materials_*` Mapping
- Implement `MaterialAssetCodec` directly inside `Atlantis.WebExport.Authoring` (avoiding a circular dependency on `Atlantis.Editor.Model`) supporting Atlantis `.material.txt` v10–v15.
- Map `pbr_clearcoat` → `KHR_materials_clearcoat`, `pbr_sheen` → `KHR_materials_sheen`, `pbr_anisotropic` → `KHR_materials_anisotropy`, `unlit_textured` → `KHR_materials_unlit`, plus `pbrMetallicRoughness`, `normalTexture`, `occlusionTexture`, `emissiveFactor`/`emissiveTexture`, `alphaMode`/`alphaCutoff`, `doubleSided`, and deduplicated `samplers[]`/`images[]`/`textures[]`.
- Stage web-native texture sources (`.png`/`.jpg`/`.webp`) deterministically under `<outDir>/textures/<guid>.<ext>`; skip non-web GPU textures (e.g. `.dds`) gracefully with a structured warning rather than adding native transcoders.

### D2 — Deterministic FNV-1a-128 Derived GUID Resolution for `type=gltf_import` Skinned Meshes & Companion Clips
- Mirror `atlantis::asset_system::deriveAssetGuid` (FNV-1a-128 UUIDv8 from `src/asset_system/src/asset_guid.cpp`) in pure managed C# inside `GltfImportAssetCodec` to map scene `mesh=<guid>` / `material=<guid>` tokens back to `type=gltf_import` catalog `.gltf` sources (`mesh/{m}/{p}`, `material/{i}`) without invoking native `atlantis_gltf_importer`.
- Emit per-instance skeleton joint subtrees underneath skinned entity nodes, write `JOINTS_0`/`WEIGHTS_0`/`inverseBindMatrices` and keyframe buffers into `scene.bin`, remap animation channel node indices deterministically, and auto-merge companion `*.anim.gltf` clips in the same content directory by joint name.

### D3 — Backward-Compatible Additive Contracts & Viewer PBR Default
- Keep `WebExportOptions`, `WebExportReport`, and `WebObjectMapDocument` strictly additive with backward-compatible defaults; preserve the closed 12-tool MCP surface and existing `atlantis.web_intent/1` mutation guardrails.
- Default `viewer.js` to rendering real exported PBR materials with a **PBR / Protection Colors** toggle and `THREE.AnimationMixer` clip playback controls when animations exist.

## Consequences

- **Positive:** Exports real Atlantis PBR material showcases (`pbr_materials_showcase.scene.txt`) and rigged animated games (`RuinsAdventure`) deterministically in `< 200 ms` with zero native binaries, zero new NuGet packages, and zero lockfile or C++ churn.
- **Negative / Trade-offs:** Pure-managed `.material.txt` parsing mirrors `src/asset_system/src/material_source.cpp` v10–v15 (future material versions > v15 or `.dds` GPU textures require explicit follow-up support).
- **Neutral:** Existing static-mesh workspaces (`Tidefront`, `SignalOutpost`), MCP tools, and Avalonia review studio remain 100% compatible.

## Alternatives Considered

- **Invoke native `atlantis_gltf_importer` / `atlantis_asset_cooker` during Web export:** Rejected — couples managed authoring tools to platform-specific C++ builds and complicates headless/CI execution.
- **Move `MaterialSourceCodec` out of `Atlantis.Editor.Model` into a new shared `.csproj`:** Rejected — introduces unnecessary project/lockfile/CMake churn across Editor and MCP for ~160 LOC of read-only v10–v15 parsing.
