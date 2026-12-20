# Plan 0240 — Standalone Project Texture/Environment Cooking and Native `.glb` Import

- **Spec:** [Spec 0240](../specs/0240-standalone-texture-cooking-and-glb-import.md)
- **ADR:** [ADR 0281](../adr/0281-standalone-texture-color-space-and-glb-embedded-image-import.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Joint Human Review:** slmao, 2026-12-20, chat joint sign-off approving Spec 0240, Plan 0240, and ADR 0281 and authorizing implementation through verification and review-ready PR (originally approved as Spec 0237 / Plan 0237 / ADR 0278; renumbered to 0240 / 0281 upon rebase onto `origin/main` `b8a5afb1`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement standalone `type=texture` / `type=environment` cooking (unique per-GUID stamps + deterministic color-space resolution) in `atlantis_project`, and native binary `.glb` import with embedded `bufferView` PNG/JPEG image extraction across `atlantis_gltf_importer` and `atlantis_project import-gltf [--reimport]`.

## File Scope

| File | Change | Maps to |
|---|---|---|
| `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` | Export narrow helper declaration(s) if needed for direct unit testing (`resolveStandaloneTextureColorSpace`, `extractGlbJsonChunk`) and update `usageText()` for `.glb` | R1, R2, R4 |
| `src/tools/project_cli/src/project_cli.cpp` | Extend `CookStep` with `guid`/`colorSpace`; pass `--stamp=t-<guid>.stamp`/`e-<guid>.stamp` and resolved `--color-space=` in `cookProjectAssets()`; include `colorSpace` in `computeCookCacheStamp()`; implement `resolveStandaloneTextureColorSpace()` and `extractGlbJsonChunk()` in `import-gltf [--reimport]` with format-mismatch guard | R1, R2, R4 |
| `src/tools/gltf_importer/material_import.cpp` | Extend `ResolvedTexture` / `resolveTexture()` / `checkTextureView()` / `collectMaterialAssetGuids()` / `writeMaterials()` to validate and extract embedded `bufferView` PNG/JPEG images to `<name>/_importer/embedded_image_<idx>.<ext>` with deterministic `#embedded_image/<idx>` sub-keys and dual-usage conflict rejection (leaving managed paths untouched) | R3 |
| `tests/tools/project_cli/project_cli_tests.cpp` | Add unit tests for standalone texture color-space resolution (suffix, material role inference, DDS/cube, color+data conflict), unique `t-<guid>`/`e-<guid>` cook plans, cache-stamp invalidation, GLB header/chunk-0 URI validation, and `--reimport` `.gltf`↔`.glb` mismatch rejection | R1, R2, R4 |
| `tests/tools/gltf_importer/gltf_test_builder.h` | Add minimal deterministic `.glb` binary test fixture builder helper (with embedded PNG/JPEG `bufferView` and optional skin/animation) | R3 |
| `tests/tools/gltf_importer/gltf_import_tests.cpp` | Add `.glb` import + `importAssetGuids()` parity + embedded PNG/JPEG `cook-manifest` round-trip + skinned `.glb` + malformed/oversized/dual-role/managed-rejection tests | R3 |
| `docs/sdk-quickstart.md` | Document `.glb` support in `atlantis_project import-gltf` and standalone PNG/DDS/HDR texture & environment cooking conventions | R1–R4 |

*(Confirmed: `src/tools/asset_cooker/cook_command.cpp` already supports `--stamp`, `--color-space=srgb|unorm`, `{import_dir}` texture sources via `stbi_load`, and `--guid=` / `--catalog-id=` on `cook-manifest` lines; `src/tools/project_model/src/project_diagnostics.cpp` already traces `gltf_import` roots and child assets via the cooked catalog. No `asset_cooker`, `project_model`, `asset_system`, `runtime`, `renderer`, or C# edits are expected.)*

## Milestones / Task Breakdown

1. **M1 — `atlantis_gltf_importer` Embedded `bufferView` Image Support (R3):**
   - Implement embedded image validation (bounds, `<= 32 MiB`, PNG/JPEG magic bytes + optional MIME cross-check), deterministic `embedded_image/<idx>` sub-key/GUID derivation, dual Color+Data conflict check, and `_importer/embedded_image_<idx>.<ext>` staging + `cook_manifest.txt` emission in `src/tools/gltf_importer/material_import.cpp`.
   - Keep `managedStaticMesh` / `stableKeys` / `textured` paths untouched.
   - Add `.glb` builder helpers and full positive/negative + `cook-manifest` round-trip tests in `tests/tools/gltf_importer/`.
2. **M2 — `atlantis_project` Standalone Texture/Environment Cooking & `.glb` Import (R1, R2, R4):**
   - Implement `resolveStandaloneTextureColorSpace()` (extension, `_unorm`/`_linear`/`_srgb` suffix, material-role scan + conflict failure) and per-GUID `--stamp=` (`t-<guid>.stamp` / `e-<guid>.stamp`) in `src/tools/project_cli/src/project_cli.cpp`.
   - Include resolved `colorSpace` in `computeCookCacheStamp()`.
   - Implement `extractGlbJsonChunk()` (strict GLB 2.0 header + chunk-0 bounds + URI scan strictly on chunk 0) and `.gltf`↔`.glb` reimport format-mismatch check in `CommandKind::ImportGltf`.
   - Add full unit tests in `tests/tools/project_cli/project_cli_tests.cpp`.
3. **M3 — Full Verification, Relocated SDK E2E Proof & Quickstart Docs (R1–R4):**
   - Build Release targets (`atlantis_gltf_importer`, `atlantis_project`, `atlantis_windows_sdk_dist`) and run all `tests/tools/gltf_importer`, `tests/tools/project_cli`, `tests/tools/project_model`, and `tests/tools/asset_cooker` suites (including module boundary include-scanning tests).
   - Run relocated Windows SDK E2E proof: standalone project with multiple PNG textures (sRGB + UNORM normal) + `.hdr` environment + `.glb` import/reimport (including real Gobkit `Rifleman.glb` verification), asserting `VVL_HITS=0`, stable GUIDs, and zero-SDK `publish` playback.
   - Update `docs/sdk-quickstart.md` and run `atlantis_runtime --gate --applies`.

## Sequencing & Dependencies

- **M1 before M2/M3:** `atlantis_project import-gltf <file.glb>` invokes `atlantis_gltf_importer` during cook, so embedded GLB image extraction must land before end-to-end `project_cli` `.glb` tests.
- No external dependency or CMake target changes.

## Verification Checklist

- [x] `R1`: Standalone project with ≥2 `type=texture` entries and ≥2 `type=environment` entries cooks into distinct `t-<guid>.atex` and `e-<guid>.aenv` artifacts with zero overwrites, and changing a texture's color-space invalidates the incremental cook cache (`project_cli_tests`: 252 assertions in 10 test cases passed).
- [x] `R2`: `resolveStandaloneTextureColorSpace()` handles `.dds` (omitted), `.cube` (`unorm`), `_unorm`/`_linear`/`_srgb` suffixes, material-role inference (`normal_map` → `unorm`, `texture`/`emissive_texture` → `srgb`, unreferenced → `srgb`), and fails fast on color+data role conflict (`project_cli_tests`).
- [x] `R3`: `atlantis_gltf_importer` imports `.glb` files with embedded PNG/JPEG textures (plus skins/animations), keeps `importAssetGuids()` consistent with `writeMaterials()`, completes `atlantis_asset_cooker --kind=cook-manifest`, rejects out-of-bounds/corrupt/unsupported/dual-role embedded images, leaves managed `.gltf` imports and Bistro byte-identical (`gltf_importer_tests`: 2,879 assertions in 52 test cases passed incl. full Bistro 520 cooks / 1,071 records; `asset_cooker` command 668/64 + determinism 145/6 passed).
- [x] `R4`: `atlantis_project import-gltf` accepts valid `.glb`, rejects malformed/truncated/v1/traversal `.glb`, preserves `rootGuid` and `keptGuids` across `.glb --reimport`, and rejects `.gltf`↔`.glb` reimport mismatch (`project_cli_tests` + relocated SDK E2E).
- [x] Relocated SDK E2E proof: standalone project with multi-PNG PBR materials + `.hdr` environment + real Gobkit `Rifleman.glb` import/reimport passes `atlantis_project test --json` and zero-SDK `publish` with Vulkan Validation Layers clean (`VVL_HITS=0`, `AMD Radeon RX 7900 XT`).
- [x] Module boundaries & performance gate: `project_cli`, `project_model` (70 assertions), and `gltf_importer` boundary tests pass; `git diff --name-only origin/main | atlantis_runtime --gate --applies` → `{"applies":false,"matched":[]}`.

## Rollback Plan

Revert the implementation PR cleanly: `project_cli.cpp` and `material_import.cpp` return to prior behavior with zero schema, catalog-format, or runtime-state migration needed.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; existing engine image goldens are unaffected (zero Renderer/Shader/Runtime changes).
