# Plan 0355: P2-B — Rich `WebExporter` PBR Materials/Textures (`KHR_materials_*`) & Skinned Mesh / Animation glTF Export

- **Spec:** [Spec 0355](../specs/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-30) alongside Spec 0355 and ADR 0389, authorizing implementation through verification and review-ready PR

## Objective

Implement P2-B per [Spec 0355](../specs/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md) and [ADR 0389](../adr/0389-web-exporter-pbr-materials-and-gltf-import-skinned-animation-resolution.md): native `.material.txt` v10–v15 PBR + `KHR_materials_*` + texture export, deterministic `type=gltf_import` skinned mesh / skeleton / animation (incl. companion `*.anim.gltf`) export inside `Atlantis.WebExport.Authoring`, upgraded Three.js viewer shell (PBR mode + `AnimationMixer`), CLI `--project`/`--scene` support, and Tier 1 `WE-09`–`WE-14` + Three.js `GLTFLoader` verification.

## Milestones / Task Breakdown

1. **M1 — Scene Material Parsing & Pure-Managed `.material.txt` Codec (`R1`):**
   - Extract optional `MaterialGuid` (`material=<guid>`) in `SceneSourceCodec.cs` while keeping lossless serialization unchanged.
   - Add `MaterialAssetCodec.cs` under `src/csharp/Atlantis.WebExport.Authoring/` supporting v10–v15 `.material.txt` (`pbr_direct_lit`, `pbr_clearcoat`, `pbr_sheen`, `pbr_anisotropic`, `unlit_textured`, `lit_textured`, optional emissive/alpha/normal/MR/occlusion/backface-mirror lines) and sampler mapping.

2. **M2 — Deterministic `type=gltf_import` Skinned Mesh, Skeleton & Animation Codec (`R2`):**
   - Add `GltfImportAssetCodec.cs` under `src/csharp/Atlantis.WebExport.Authoring/`: exact FNV-1a-128 UUIDv8 `DeriveAssetGuid`, catalog `type=gltf_import` indexing, glTF buffer/accessor reader (`POSITION`, `NORMAL`, `TEXCOORD_0`, `COLOR_0`, `JOINTS_0`, `WEIGHTS_0`, `indices`, `inverseBindMatrices`), embedded PBR material extraction, skeleton node subtree extraction, and embedded + companion `*.anim.gltf` animation clip ingestion.

3. **M3 — Upgraded `GltfBundleWriter`, `WebExporter`, Viewer Shell & CLI (`R1–R3`):**
   - Upgrade `GltfBundleWriter.cs` to emit `extensionsUsed`, deduplicated `samplers[]`/`images[]`/`textures[]`/`materials[]`, `(meshGuid, materialGuid)` primitives, per-instance skeleton joint subtrees, `skins[]`, and joint-remapped `animations[]`.
   - Update `WebExportModels.cs`, `WebExporter.cs` (texture file staging under `textures/`, `--scene` override, additive report/object-map fields), `WebViewerEmitter.cs` (PBR/Protection mode toggle + `THREE.AnimationMixer` clip UI), and `Atlantis.Experiment.Cli/Program.cs` (`export-web --project <dir> [--scene <relpath>]`).

4. **M4 — Tier 1 `WE-09`–`WE-14` Suite & Real Three.js `GLTFLoader` Validation (`R4`):**
   - Extend `tests/csharp/Atlantis.WebExport.Tests/Program.cs` with `WE-09`–`WE-14` and pass `--repo-root "${CMAKE_SOURCE_DIR}"` in `tests/csharp/CMakeLists.txt`.
   - Run real Three.js `GLTFLoader` (`0.175.0`) validation script against exported `pbr_materials_showcase` and `RuinsAdventure` bundles.

5. **M5 — Full Verification, Docs Sync & Review-Ready PR (`R1–R4`):**
   - Execute full verification checklist below, confirm zero unintended repo/C++ diffs, update `docs/specs/README.md`, and open review-ready PR linking Spec 0355, Plan 0355, and ADR 0389.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md`
  - `docs/plans/0355-p2b-web-exporter-pbr-materials-and-skinned-animations.md`
  - `docs/adr/0389-web-exporter-pbr-materials-and-gltf-import-skinned-animation-resolution.md`
  - `src/csharp/Atlantis.WebExport.Authoring/MaterialAssetCodec.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/GltfImportAssetCodec.cs`
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/Atlantis.Experiment.Authoring/SceneSourceCodec.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/AssetCatalogMeshCodec.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/GltfBundleWriter.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExportModels.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExporter.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebViewerEmitter.cs`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `tests/csharp/Atlantis.WebExport.Tests/Program.cs`
  - `tests/csharp/CMakeLists.txt`

## Sequencing & Dependencies

`M1` (scene material token + `.material.txt` codec) → `M2` (`gltf_import` skinned/animation codec) → `M3` (glTF writer, exporter, viewer shell, CLI) → `M4` (`WE-09`–`WE-14` + Three.js `GLTFLoader` verification) → `M5` (full verification & PR).

## Verification Checklist

- [x] Governance & package policies: `tests/csharp/check_csharp_rules.cmake` and `cmake/check_editor_app_packages.cmake` (Editor + MCP) pass 100%.
- [x] Build: Release `-warnaserror` builds across all 13 affected C#/MCP/Editor projects succeed with 0 warnings, 0 errors, plus empty-`NUGET_PACKAGES` offline build proof for `Atlantis.WebExport.Authoring` & `Atlantis.WebExport.Tests`.
- [x] Tier 1 `csharp: webexport`: `Atlantis.WebExport.Tests` passes `WE-01`–`WE-14` in `< 5s` (`1.42s`, 119/119 checks).
- [x] Real Three.js `GLTFLoader` (`0.175.0`): exported `pbr_materials_showcase` (57 meshes, `KHR_materials_clearcoat`/`sheen`/`anisotropy`, 7 PNG textures), `pbr_clearcoat_normal_map_demo` (`clearcoat` + `normalMap`), and `RuinsAdventure` (2 `THREE.SkinnedMesh` [7/8 bones], 8 clips incl. `Celebrate` `maxQuatDelta=0.9636`, exact world pos) validate cleanly with 0 errors.
- [x] Regressions: `Atlantis.Playtest.Tests` (53/53), `Atlantis.Rules.Tests` (25/25), `Atlantis.Experiment.Tests`, `TidefrontOracle headless`, `Atlantis.Mcp.Tests` (30/30 + M3 2836/2836), `Atlantis.Editor.Tests --repo` (2224/2224), and `self_test.py --fast-ci` pass 100%.
- [x] Performance gate & scope isolation: `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`; zero C++, shader, `cmake/`, `Atlantis.Engine`, `NuGet.config`, `packages.lock.json`, or `official_30_rounds.json` changes.
- [x] Docs hygiene: `git diff --check` and relative Markdown link check pass with 0 broken links.

## Rollback Plan

Revert the PR cleanly; all PBR material/texture/skin/animation export capabilities, CLI `--project`/`--scene` options, and report metadata fields are additive with zero impact on existing workspaces, MCP tools, or native engine code.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero native C++, shader, `cmake/`, or render-graph changes, so image-regression goldens, VVL native rebuilds, and performance gate are N/A (verified by `--gate --applies`).
