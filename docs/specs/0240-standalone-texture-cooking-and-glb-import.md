# Spec 0240 — Standalone Project Texture/Environment Cooking and Native `.glb` Import

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0240](../plans/0240-standalone-texture-cooking-and-glb-import.md)
- **Approval:** slmao, 2026-12-20, chat joint sign-off authorizing implementation (drafted/approved as Spec 0237, renumbered to Spec 0240 upon rebase onto `origin/main` `b8a5afb1`)
- **Related ADR(s):** [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md) (Accepted), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) (Accepted), [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md) (Accepted), [ADR 0281](../adr/0281-standalone-texture-color-space-and-glb-embedded-image-import.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Close two concrete standalone content-pipeline blockers surfaced while building an external game project (`Tidefront`) on the public Windows SDK:
1. Fix `atlantis_project` (`build` / `run` / `test` / `publish`) so standalone projects declaring `type=texture` (`.png`, `.jpg`, `.dds`, `.cube`) and `type=environment` (`.hdr`) assets in `assets/asset_catalog.txt` cook cleanly with collision-free `--stamp=` output stems and deterministic `--color-space=` resolution without changing `asset_catalog.txt` v1 grammar.
2. Add native binary glTF 2.0 (`.glb`) ingestion—including embedded `bufferView` PNG/JPEG textures alongside existing mesh/skin/animation extraction—to `atlantis_gltf_importer` (standard non-managed path) and `atlantis_project import-gltf [--reimport]`.

Zero changes to `Core`, `Platform`, `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `ShaderSystem`, `AssetSystem`, `World`, `Runtime`, `RuntimeCapi`, `Connection`, `Remote`, `Authoring`, `Editor`, `EditorApp`, `Atlantis.Engine`, `asset_cooker`, or any binary artifact schema.

## Motivation / Problem Statement

1. **Standalone `type=texture` & `type=environment` cooking is broken in `atlantis_project`:**
   - `cookProjectAssets()` (`src/tools/project_cli/src/project_cli.cpp`) invokes `atlantis_asset_cooker --kind=<kind>` without `--stamp=` and without `--color-space=`.
   - `atlantis_asset_cooker` derives texture/environment output basenames from `fs::path(request.stampPath).stem()` (`cook_command.cpp:637, 687, 752, 845`). With an empty stamp path, every `type=texture` writes `.atex` (colliding when a project has ≥2 textures) and every `type=environment` writes `.aenv`.
   - For `.png` / `.jpg` / `.cube` textures, omitting `--color-space=` causes an immediate fatal cook failure (`unrecognized --color-space value:`). Standalone games using PBR materials with albedo/normal/roughness PNGs or custom HDR IBLs cannot build with `atlantis_project`.
2. **Real-world `.glb` assets cannot be imported through `atlantis_project import-gltf`:**
   - Public 3D asset packs (e.g. Gobkit `Rifleman.glb`, KayKit, Quaternius) ship as self-contained binary `.glb` files containing embedded mesh buffers, rigs, animations, and `bufferView`-embedded PNG/JPEG images.
   - `project_cli.cpp` currently reads the input as text and scans the raw bytes with `extractGltfExternalUris()`, while `material_import.cpp`'s `decodedUri()` returns `std::nullopt` whenever `image->uri == nullptr` (`image->buffer_view != nullptr`), rejecting every textured `.glb` with `GltfImportError::TextureWithoutSource`.

## Goals

- Cook any combination of multiple `type=texture` (`.png`, `.jpg`/`.jpeg`, `.dds`, `.cube`) and `type=environment` (`.hdr`) assets declared in a standalone project's `assets/asset_catalog.txt` cleanly and deterministically across `atlantis_project build`, `run`, `test`, and `publish` (Windows and Android).
- Support `atlantis_project import-gltf <file.gltf|file.glb> [--name <slug>] [--reimport] [--json]` and `atlantis_gltf_importer` on binary `.glb` files with embedded buffers, embedded PNG/JPEG textures, skins, and animations, preserving stable root and derived child `AssetGuid`s across reimports.
- Leave the Editor's sealed managed-import contract (`managedStaticMesh` / `stableKeys` / `textured`), Bistro's existing import outputs, and all binary artifact formats byte-identical.

## Non-Goals

- Changing `asset_catalog.txt` v1 grammar, `.atex`/`.aenv`/`.amesh`/`.amaterial`/`.ascene`/`.askin`/`.aanim` binary schemas, or `atlantis_asset_cooker` CLI semantics.
- Relaxing the Editor's sealed managed static-mesh / static-group `.gltf` import contract (`validManagedStaticMesh` / `validManagedStaticGroup` / `textured_gltf`).
- Adding KTX2 / BasisU / WebP / Draco / meshopt glTF extensions, or widening `material_import.cpp`'s PBR channel mapping beyond existing base-color, normal, and emissive texture slots.
- Adding C ABI render telemetry, frame capture, or GPU instancing (separate future specs).

## Requirements

### Functional

- **R1 — Collision-Free Standalone Texture & Environment Stamping (`src/tools/project_cli/`):**
  - Extend `CookStep` in `project_cli.cpp` to carry the entry's canonical `AssetGuid` and resolved optional `colorSpace`.
  - In `cookProjectAssets()`:
    - For `type=texture`, pass `--stamp=<cookedOutDir>/t-<guid>.stamp` (producing unique `t-<guid>.atex`, `t-<guid>.atex.meta.txt`, and `t-<guid>.atex.catalog.txt` matching `material_import.cpp`'s existing `"t-" + toString(guid)` convention).
    - For `type=environment`, pass `--stamp=<cookedOutDir>/e-<guid>.stamp` (producing unique `e-<guid>.aenv`, `e-<guid>.aenv.meta.txt`, and `e-<guid>.aenv.catalog.txt`).
  - Include resolved `colorSpace` in `computeCookCacheStamp()` so a texture's color-space change always invalidates the incremental dev cook cache.

- **R2 — Deterministic Standalone Texture Color-Space Resolution (`src/tools/project_cli/`):**
  - Resolve `--color-space=` for each standalone `type=texture` catalog entry as follows (case-insensitive extension matching):
    1. `.dds`: **omit** `--color-space=` so the DDS DXGI header stays sole color-space authority (Spec 0038 / ADR-0085).
    2. `.cube`: pass `--color-space=unorm` (required for 3D LUT linear data).
    3. Decoded 2D images (`.png`, `.jpg`, `.jpeg`):
       - **Filename suffix rule (highest priority):** stem ending in `_unorm` or `_linear` (case-insensitive) → `unorm`; stem ending in `_srgb` → `srgb`.
       - **Material-reference inference (when no suffix is present):** scan all `type=material` entries in `assets/asset_catalog.txt` via `atlantis::asset_system::parseMaterialSource()`:
         - Color roles: `textureAsset`, `emissiveTextureAsset`.
         - Data roles: `normalMapAsset`, `metallicRoughnessMapAsset`, `occlusionMapAsset`.
         - If the same texture GUID is referenced in **both** a color role and a data role without an explicit suffix, fail fast in `buildCookPlan()` with a clear diagnostic naming the texture GUID/path and advising separate assets or explicit `_srgb`/`_unorm` suffixes (preserving Spec 0016's single-color-space-per-GUID invariant).
         - If referenced only in data roles → `unorm`.
         - Otherwise (color roles only, or unreferenced) → `srgb`.

- **R3 — Embedded `bufferView` Image Support in `atlantis_gltf_importer` (`src/tools/gltf_importer/`):**
  - Apply strictly to the standard (non-managed) import path (`managedStaticMesh == false`); sealed managed paths remain unchanged.
  - Extend `resolveTexture()` and `checkTextureView()` in `material_import.cpp` to accept glTF images whose `uri == nullptr` and `buffer_view != nullptr`:
    - Validate `buffer_view->buffer != nullptr`, `buffer_view->buffer->data != nullptr` (or `data.bin` for `importAssetGuids()`), `0 < buffer_view->size <= 32 MiB`, and `buffer_view->offset <= buffer->size && buffer_view->size <= buffer->size - buffer_view->offset` (rejecting out-of-range/zero/oversized views with `OutOfRangeAccessor` / `TextureWithoutSource`).
    - Verify payload magic bytes against supported `stb_image` formats and cross-check `image->mime_type` when present:
      - PNG (`89 50 4E 47 0D 0A 1A 0A`, optional `image/png`) → `.png`
      - JPEG (`FF D8 FF`, optional `image/jpeg`) → `.jpg`
      - Unsupported formats/MIME mismatches (e.g. WebP, KTX2, corrupt bytes) → reject cleanly (`UnsupportedTextureFeature` / `TextureWithoutSource`).
    - Assign deterministic logical path `<name>/_importer/embedded_image_<imageIndex>.<ext>` and deterministic sub-key `embedded_image/<imageIndex>` for `deriveImportAssetGuid(importRoot, subKey)` (used identically by `importAssetGuids()` and `writeMaterials()`).
    - Reject dual `Color` + `Data` usage of the same embedded image index with `UnsupportedTextureFeature`.
    - In `writeMaterials()`, write validated embedded image bytes to `stagingDir / (name + "/_importer/embedded_image_<imageIndex>.<ext>")` and emit a `cook_manifest.txt` line pointing to `--source={import_dir}/<name>/_importer/embedded_image_<imageIndex>.<ext> --asset-root={import_dir}` with `--color-space=srgb` (`Color`) or `--color-space=unorm` (`Data`), `--guid=<derivedGuid>`, and `--catalog-id=<importRootId>#embedded_image/<imageIndex>`.
  - Preserve existing `cgltf_parse_file` + `cgltf_load_buffers` `.glb` binary buffer loading, `.amesh` generation, `.amesh.askin` skin emission, `.amesh.aanim` animation emission, and `.scene.txt` emission.

- **R4 — Binary `.glb` Ingestion & Stable-GUID Reimport in `atlantis_project import-gltf` (`src/tools/project_cli/`):**
  - Accept both `.gltf` and `.glb` inputs in `atlantis_project import-gltf <file.gltf|file.glb> [--project <dir>] [--name <slug>] [--reimport] [--sdk <dir>] [--json]`.
  - Detect binary GLB via `.glb` extension (case-insensitive) or 4-byte `"glTF"` magic (`0x46546C67`). Strictly validate the 12-byte GLB header (`magic == "glTF"`, `version == 2`, `totalLength == fileSize`, `20 <= fileSize <= 128 MiB`) and chunk 0 (`chunkType == "JSON"`, `chunkLength > 0`, `20 + chunkLength <= fileSize`), rejecting malformed/truncated/v1 GLBs with a clear usage/config error before touching the project.
  - Run `extractGltfExternalUris()` strictly on chunk 0's UTF-8 JSON bytes for `.glb` inputs (never scanning raw BIN payload bytes); reject unsafe relative/traversal URIs as for `.gltf`.
  - Preserve Spec 0209 R1 stable-GUID import/reimport rules for `.glb`: initial import mints one root `AssetGuid` (`type=gltf_import root=content path=<slug>/<filename>.glb`); `--reimport` preserves `rootGuid`, `logicalPath`, and derived child GUIDs (`mesh/*`, `material/*`, `embedded_image/*`, `scene`), and rejects mismatched format extensions (`.gltf` ↔ `.glb`) with an actionable error.

### Non-functional

- **Determinism:** Cooking multiple standalone textures/environments and importing `.glb` files with embedded images must produce byte-identical cooked artifacts and catalog records across repeated runs.
- **Security / Bounds:** Untrusted `.glb` headers, chunk bounds, buffer views, image sizes (`<= 32 MiB` per embedded image, `<= 128 MiB` total `.glb`), and relative URIs are bounds-checked before allocating or writing files.
- **Module Boundaries:** `project_cli`, `project_model`, and `gltf_importer` include-scanning boundary tests remain 100% green; `atlantis_asset_cooker`, `AssetSystem`, `Runtime`, `Renderer`, and `Atlantis.Engine` remain unmodified.
- **Backward Compatibility:** All existing `.gltf` imports (including Bistro), `.dds` cooks, `RuinsAdventure`, `TimedRacing`, and standalone projects continue to pass with byte-identical outputs.

## Proposed Design

```mermaid
flowchart TD
    CAT["assets/asset_catalog.txt (v1, unchanged)"] --> PLAN["project_cli::buildCookPlan()"]
    PLAN -->|"type=texture (.png/.jpg/.dds/.cube)"| CS["Resolve colorSpace (suffix -> material role -> default srgb) + stamp t-<guid>"]
    PLAN -->|"type=environment (.hdr)"| ES["Assign stamp e-<guid>"]
    PLAN -->|"type=gltf_import (.gltf / .glb)"| IMP["atlantis_gltf_importer"]
    CS --> COOKER["atlantis_asset_cooker (unchanged)"]
    ES --> COOKER
    GLB["Authoring model.glb"] -->|"project_cli import-gltf (GLB header + chunk-0 URI check)"| CONTENT["content/<slug>/model.glb"]
    CONTENT --> IMP
    IMP -->|"Extract validated bufferView PNG/JPEG -> _importer/embedded_image_N.<ext>"| MAN["cook_manifest.txt ({import_dir} source + stable #embedded_image/N GUID)"]
    MAN --> COOKER
    COOKER --> OUT["cooked/asset_catalog.txt (unique artifacts, zero collisions)"]
```

1. **`project_cli`:** Keep all texture color-space inference and per-GUID stamp naming localized to `buildCookPlan()`, `computeCookCacheStamp()`, and `cookProjectAssets()` in `src/tools/project_cli/src/project_cli.cpp`. Add a narrow `extractGlbJsonChunk()` helper beside `extractGltfExternalUris()` for `CommandKind::ImportGltf`.
2. **`gltf_importer`:** Keep embedded `buffer_view` image validation, format sniffing, deterministic `embedded_image/<idx>` GUID derivation, and extraction strictly inside `src/tools/gltf_importer/material_import.cpp` (mirroring the existing `_importer/white_4x4_bc7.dds` staging pattern). Because `cook_command.cpp` already consumes `--source={import_dir}/... --asset-root={import_dir} --guid=... --color-space=srgb|unorm` via `stbi_load()`, `atlantis_asset_cooker` requires zero changes.

## Architectural Impact

**Yes — defines (1) the standalone project `assets/` texture color-space resolution & per-GUID stamp contract in `atlantis_project`, and (2) the deterministic `embedded_image/<index>` derived asset identity and `{import_dir}/_importer/` extraction contract for binary `.glb` imports in `atlantis_gltf_importer`.** Recorded in [ADR 0281](../adr/0281-standalone-texture-color-space-and-glb-embedded-image-import.md) (extending ADR 0247 and ADR 0250 without altering module boundaries or binary artifact schemas).

## Alternatives Considered

- **Add a `color_space=` field to `asset_catalog.txt` (catalog source v2):** Rejected — forces a catalog grammar/serializer/editor/SDK-wide version bump for a policy already expressible deterministically from existing `_srgb`/`_unorm` conventions and material slots.
- **Unpack `.glb` into `.gltf + .bin + .png` inside `atlantis_project import-gltf`:** Rejected — mutates authoring source files on import, breaks single-file `.glb` provenance/checksum tracking, and leaves `atlantis_gltf_importer` unable to consume `.glb` directly.
- **Make `atlantis_asset_cooker` default empty `--color-space` to `srgb` and derive basename from source path when `--stamp` is empty:** Rejected — weakens the cooker's explicit CMake contract (Spec 0016 deliberately requires explicit `--color-space` and `--stamp` to prevent accidental linear/sRGB mis-cooking and same-PNG dual-cook collisions).

## Testing & Verification Plan

1. **`tests/tools/project_cli/project_cli_tests.cpp`:**
   - Standalone `buildCookPlan()` color-space resolution tests: `.dds` (omitted), `.cube` (`unorm`), `*_unorm.png` / `*_linear.png` (`unorm`), `*_srgb.png` (`srgb`), unsuffixed PNG referenced as `normal_map` (`unorm`), unsuffixed PNG referenced as `texture` (`srgb`), unsuffixed unreferenced PNG (`srgb`), and conflicting color+data PNG reference (rejected with actionable error).
   - Unique stamp generation tests (`t-<guid>.stamp`, `e-<guid>.stamp`) and cook cache invalidation when resolved color-space changes.
   - `extractGlbJsonChunk()` tests: valid minimal `.glb`, valid `.glb` with external URI (verified/rejected on traversal), truncated header, wrong magic/version `1`, out-of-bounds JSON chunk, and `--reimport` extension-mismatch rejection (`.gltf` ↔ `.glb`).
   - `project_cli` module boundary include scan passes 100%.
2. **`tests/tools/gltf_importer/gltf_import_tests.cpp` & `gltf_material_tests.cpp`:**
   - Synthetic `.glb` with embedded PNG base-color texture (and optional embedded normal PNG): verifies `importGltf()`, `importAssetGuids()` parity, deterministic `embedded_image/0` GUID, extracted `_importer/embedded_image_0.png`, `cook_manifest.txt` `--color-space=srgb`/`unorm`, and end-to-end `cook-manifest` execution through unmodified `atlantis_asset_cooker`.
   - Skinned + animated `.glb` with embedded PNG: verifies `.amesh`, `.amesh.askin`, `.amesh.aanim`, `.atex`, `.amaterial`, and `.ascene` are all emitted cleanly.
   - Failure-mode tests: out-of-bounds `buffer_view`, zero-length image, unsupported MIME / bad magic bytes, dual color+data usage of one embedded image, and managed-import path still rejecting `.glb`.
   - `gltf_importer` module boundary include scan + existing Bistro tests remain 100% green.
3. **Relocated Windows SDK End-to-End Proof (Vulkan Validation Layers Clean):**
   - Stage `atlantis_windows_sdk_dist` (Release) -> create a standalone project -> add two PNG textures (one albedo `srgb`, one normal `unorm`) + one `.hdr` environment + two PBR materials -> `atlantis_project build` & `test --json` pass (`VVL_HITS=0`, distinct `t-<guid>.atex` & `e-<guid>.aenv` in cooked catalog).
   - Run `atlantis_project import-gltf <model.glb> --name unit_glb --json` (including real Gobkit `Rifleman.glb` verification) -> add scene node referencing imported mesh/material GUID -> `atlantis_project test --json` & `publish` pass (`VVL_HITS=0`), then `--reimport` preserves identical `rootGuid` and `keptGuids`.
4. **Performance Gate:** Run `git diff --name-only origin/main...HEAD | atlantis_runtime --gate --applies` and report its exact applicability verdict.

## Risks & Open Questions

- **Non-normalized normals or unsupported extensions in arbitrary third-party `.glb` files:** Existing `atlantis_gltf_importer` validation rules (unit normals within ADR-0063 tolerance, indexed triangle primitives, supported glTF extensions) remain strictly enforced and report named `GltfImportError` codes rather than silently degrading geometry.
- **JPEG embedded images in `.glb`:** Supported directly via `stb_image` (`stbi_load`) in `atlantis_asset_cooker` with no new dependency; color-space rules match PNG identically.

## Out of Scope / Future Work

- **Follow-up spec (planned next):** C ABI frame capture, main-view renderer telemetry (`mainPassDraws`, `visibleInstances`, `gpuFrameMs`), and uncapped present mode for standalone game profiling.
- **Future:** GPU instancing for 3K–10K units and shared-pose / GPU skeletal skinning when real Tidefront `art-play` measurements warrant them.
