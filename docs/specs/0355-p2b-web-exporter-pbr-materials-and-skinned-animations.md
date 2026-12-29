# Spec 0355: P2-B — Rich `WebExporter` PBR Materials/Textures (`KHR_materials_*`) & Skinned Mesh / Animation glTF Export

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-30
- **Related Plan(s):** [Plan 0355](../plans/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-30), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0389](../adr/0389-web-exporter-pbr-materials-and-gltf-import-skinned-animation-resolution.md) (Accepted), [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted)

## Summary

Deliver **P2-B** (Phase 02 Stage 2): upgrade pure-managed `Atlantis.WebExport.Authoring` from flat vertex-colored static meshes to full **PBR materials/textures** (`.material.txt` v10–v15 → glTF 2.0 `pbrMetallicRoughness`, normal/occlusion/emissive/MR maps, alpha modes, `KHR_materials_clearcoat`, `KHR_materials_sheen`, `KHR_materials_anisotropy`, `KHR_materials_unlit`) and **skinned meshes + skeletal animations** (resolving `type=gltf_import` catalog assets and companion `*.anim.gltf` clips via deterministic FNV-1a-128 derived GUIDs into glTF `JOINTS_0`/`WEIGHTS_0`, skeleton node hierarchies, `skins[]`, `inverseBindMatrices`, and `animations[]`), plus PBR/animation playback upgrades in the static Three.js viewer shell — with zero C++, shader, `Atlantis.Engine`, `cmake/` SDK, or NuGet/lockfile changes.

## Motivation / Problem Statement

P1-A delivered deterministic glTF 2.0 export for static `v3` meshes (`Tidefront`, `SignalOutpost`), but `GltfBundleWriter` currently ignores `material=<guid>` bindings, omits textures and PBR extensions, cannot resolve `type=gltf_import` skinned characters (`examples/csharp/RuinsAdventure`), and overwrites meshes with flat protection colors in `viewer.js`. Supporting Atlantis's native PBR material showcase (`assets/scenes/pbr_materials_showcase.scene.txt`) and rigged animated characters (`ruins_hero.gltf` + `ruins_hero_celebrate.anim.gltf`, `ruins_guardian.gltf`) makes browser review and future Web/Three.js publishing visually faithful without leaving the pure-managed authoring boundary.

## Goals

- Parse native Atlantis `.material.txt` (v10–v15) and emit deduplicated glTF 2.0 `materials[]`, `textures[]`, `images[]`, `samplers[]`, copied web-native `textures/<guid>.<ext>` assets (`.png`/`.jpg`/`.webp`), and standard extensions (`KHR_materials_clearcoat`, `KHR_materials_sheen`, `KHR_materials_anisotropy`, `KHR_materials_unlit`).
- Resolve `type=gltf_import` meshes, embedded PBR materials, skeleton joint hierarchies, `skins[]`, and `animations[]` (including companion `*.anim.gltf` clip files matched by joint name) via exact FNV-1a-128 UUIDv8 derived GUID parity with `src/asset_system/src/asset_guid.cpp`.
- Upgrade `WebViewerEmitter` (`viewer/index.html` + `viewer/viewer.js`) to render real PBR materials by default with a **PBR / Protection Colors** toggle and `THREE.AnimationMixer` clip playback controls.
- Extend `Atlantis.Experiment.Cli export-web` additively with `--project <dir> [--scene <relpath>]` for direct project/showcase export while keeping all existing workspace/CLI/MCP/Editor contracts 100% backward-compatible.
- Verify deterministically in GPU-free Tier 1 `csharp: webexport` (`WE-09`–`WE-14`) and real Three.js `GLTFLoader` (`0.175.0`) validation.

## Non-Goals

- Zero edits to C++ `src/`, `shaders/`, `cmake/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `NuGet.config`, `allowed_packages.txt`, `Directory.Packages.props`, `packages.lock.json`, or `official_30_rounds.json`.
- No DDS/BC7/KTX2 GPU texture transcoding inside pure-managed C# (non-web texture formats like `.dds` are skipped gracefully with a warning in `WebExportReport` while preserving `baseColorFactor`).
- No `pbr_terrain_splat` (v16 multi-layer terrain shader) glTF baking or animation state-machine runtime evaluation in browser JS (raw clip playback only).
- No MCP tool count change (remains closed 12-tool surface) and no `atlantis.web_intent/1` mutation-scope expansion.

## Requirements

### Functional

- **R1 — Native Atlantis `.material.txt` (v10–v15) Parser & glTF 2.0 PBR Extension Mapping:**
  - Parse `MaterialGuid` (`material=<guid>`) on scene nodes in `SceneSourceCodec` without breaking lossless line serialization.
  - Implement `MaterialAssetCodec` inside `Atlantis.WebExport.Authoring` supporting v10–v15 `.material.txt`:
    - `pbr_direct_lit` → `pbrMetallicRoughness` (`baseColorFactor`, `metallicFactor`, `roughnessFactor`, `baseColorTexture`, `metallicRoughnessTexture`), `normalTexture`, `occlusionTexture`, `emissiveFactor`, `emissiveTexture`, `alphaMode` (`OPAQUE`/`MASK`/`BLEND`), `alphaCutoff`, `doubleSided` (`backface_normal: mirror` or `alpha_mode: mask/blend`).
    - `pbr_clearcoat` → `KHR_materials_clearcoat` (`clearcoatFactor`, `clearcoatRoughnessFactor`).
    - `pbr_sheen` → `KHR_materials_sheen` (`sheenColorFactor`, `sheenRoughnessFactor`).
    - `pbr_anisotropic` → `KHR_materials_anisotropy` (`anisotropyStrength`, `anisotropyRotation`).
    - `unlit_textured` → `KHR_materials_unlit` (`{}`) + `baseColorTexture`; `lit_textured` → dielectric PBR (`metallicFactor: 0`, `roughnessFactor: 1`) + `baseColorTexture`.
  - Map `filter` (`linear`/`nearest`) and `address_mode` (`repeat`/`clamp_to_edge`) to deduplicated glTF `samplers[]`.
  - Copy referenced web-native textures (`.png`, `.jpg`, `.jpeg`, `.webp`) deterministically to `<outDir>/textures/<guid>.<ext>`, emit relative `images[].uri` + `mimeType`, deduplicate `(meshGuid, materialGuid)` primitives, and emit sorted `extensionsUsed` only when referenced.

- **R2 — Deterministic `type=gltf_import` Skinned Mesh, Skeleton & Animation Resolution:**
  - Implement `GltfImportAssetCodec` with exact FNV-1a-128 UUIDv8 `DeriveAssetGuid(owner, subKey)` matching `src/asset_system/src/asset_guid.cpp` (`mesh/{m}/{p}`, `material/{i}`).
  - Read source `.gltf` buffers (`data:application/octet-stream;base64,`, `data:application/gltf-buffer;base64,`, or relative `.bin`), supporting `JOINTS_0` (`UNSIGNED_BYTE`/`UNSIGNED_SHORT`), `WEIGHTS_0` (`FLOAT`), and `indices` (`UNSIGNED_BYTE`/`UNSIGNED_SHORT`/`UNSIGNED_INT`).
  - For skinned nodes, attach a per-instance skeleton joint hierarchy underneath the entity node in `scene.gltf`, emit `skins[]` (`joints`, `inverseBindMatrices` in `scene.bin`, `skeleton`), and emit `animations[]` (`samplers` + `channels` remapped to exported joint node indices).
  - Auto-discover companion `*.anim.gltf` files in the same content directory (e.g. `ruins_hero_celebrate.anim.gltf`) and append compatible animation clips matched by joint name onto the exported character's skeleton.

- **R3 — Additive Provenance, CLI `--project`/`--scene` & Upgraded Three.js Review Shell:**
  - Extend `WebExportOptions` (`SceneRelativePath?`), `WebExportReport` (`MaterialCount`, `TextureCount`, `SkinCount`, `AnimationCount`, `ExtensionsUsed`, `Warnings`), and `WebObjectMapDocument`/`WebObjectMapNode` (`MaterialGuid`, `SkinName`, `AnimationClips`, exported `Materials`/`Textures`/`Animations` summaries) with backward-compatible defaults.
  - Extend `Atlantis.Experiment.Cli export-web` additively to accept `--project <dir> [--scene <relpath>]` alongside existing `--workspace <dir>`.
  - Upgrade `WebViewerEmitter` (`viewer/index.html`, `viewer/viewer.js`) so exported PBR materials/textures display by default with a **PBR / Protection Colors** toggle (keeping locked wireframe outlines & writable gizmo editing) plus `THREE.AnimationMixer` clip selector & Play/Pause controls when `gltf.animations.length > 0`.

- **R4 — Tier 1 Verification (`WE-09`–`WE-14`) & Real Three.js `GLTFLoader` Parity:**
  - Extend `tests/csharp/Atlantis.WebExport.Tests/` (`csharp: webexport`, GPU-free, Node-free, `< 5s`) with `WE-09`–`WE-14` covering material codec, `pbr_materials_showcase.scene.txt`, alpha/emissive/unlit variants, FNV-1a-128 GUID parity, `RuinsAdventure` skinned + 8-clip animation export, viewer/CLI parity, and byte-level determinism.
  - Verify real Three.js `GLTFLoader` (`0.175.0`) loading of exported PBR showcase (`MeshPhysicalMaterial` clearcoat/sheen/anisotropy/textures) and `RuinsAdventure` (`THREE.SkinnedMesh` + `THREE.AnimationMixer` bone pose evaluation).

### Non-functional

- **Determinism:** Repeated exports of identical scenes/materials/rigs produce byte-identical `scene.gltf`, `scene.bin`, `object_map.json`, and `textures/*` SHA-256 digests.
- **Performance:** Full 58-node `pbr_materials_showcase` and `RuinsAdventure` skinned exports complete in `< 200 ms` each; `csharp: webexport` (`WE-01`–`WE-14`) completes in `< 5 s`.

## Architectural Impact

**Yes** — recorded in [ADR 0389](../adr/0389-web-exporter-pbr-materials-and-gltf-import-skinned-animation-resolution.md) (`Accepted`). Adds cohesive pure-managed `.material.txt` and `type=gltf_import` codecs inside existing `Atlantis.WebExport.Authoring` with exact FNV-1a-128 derived GUID parity and zero native/NuGet/lockfile/MCP-surface changes.

## Alternatives Considered

- **Shell out to native `atlantis_asset_cooker` / `atlantis_gltf_importer` during Web export:** Rejected — breaks `Atlantis.WebExport.Authoring`'s pure-managed zero-native portability, slows Tier 1 tests, and requires native binaries to export web review bundles.
- **Reference `Atlantis.Editor.Model`'s `MaterialSourceCodec` from `Atlantis.WebExport.Authoring`:** Rejected — inverts the dependency DAG (`Atlantis.Editor.Model` already depends on `Atlantis.WebExport.Authoring`).

## Testing & Verification Plan

1. `tests/csharp/check_csharp_rules.cmake` and `cmake/check_editor_app_packages.cmake` (Editor + MCP) pass 100%, including empty-`NUGET_PACKAGES` offline build proof.
2. `Atlantis.WebExport.Tests` (`WE-01`–`WE-14`, `< 5s`):
   - `WE-01`–`WE-08`: All existing P1-A workspace/intent/Tidefront checks unchanged and green.
   - `WE-09`: `MaterialAssetCodec` v10–v15 parsing & strict rejection.
   - `WE-10`: `assets/scenes/pbr_materials_showcase.scene.txt` (58 nodes) deterministic export with `KHR_materials_clearcoat`, `KHR_materials_sheen`, `KHR_materials_anisotropy`, deduplicated `.png` textures, and `(mesh, material)` primitive deduplication.
   - `WE-11`: Cutout (`MASK`), transparency (`BLEND`), emissive, and unlit (`KHR_materials_unlit`) glTF material fidelity.
   - `WE-12`: FNV-1a-128 `DeriveAssetGuid` bit-for-bit parity against `RuinsAdventure` catalog GUIDs.
   - `WE-13`: `examples/csharp/RuinsAdventure` (`ruins_level.scene.txt`) deterministic skinned + animated export (`RuinsHeroSkin` 8 joints + `RuinsGuardianSkin` 7 joints + 8 clips incl. companion `Celebrate`).
   - `WE-14`: Upgraded viewer HTML/JS controls + CLI `export-web --project --scene` parity.
3. Real Three.js `GLTFLoader` (`0.175.0`) validation script verifies exported `pbr_materials_showcase` and `RuinsAdventure` bundles load with `MeshPhysicalMaterial`, textures, `THREE.SkinnedMesh`, and live `THREE.AnimationMixer` stepping.
4. Full regressions pass 100%: `Atlantis.Playtest.Tests`, `Atlantis.Rules.Tests`, `Atlantis.Experiment.Tests`, `TidefrontOracle headless`, `Atlantis.Mcp.Tests` (12 tools + M3), `Atlantis.Editor.Tests --repo`, `self_test.py --fast-ci`, `atlantis_runtime --gate --applies` (`applies: false`), and docs hygiene.

## Risks & Open Questions

- **Non-web `.dds` textures:** Scenes referencing `.dds` (e.g., Bistro BC7) cannot be loaded natively by standard Three.js `GLTFLoader` without GPU transcoding; P2-B skips `.dds` cleanly with a warning in `WebExportReport.Warnings` while keeping `baseColorFactor` valid.

## Out of Scope / Future Work

- **P2-C (Stage 3):** Live LLM diagnostics gain validation & lightweight TypeScript rule builder A/B ablation (ADR 0362 D5).
