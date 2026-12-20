# ADR 0281: Standalone Texture Color-Space Resolution, Per-GUID Cook Stamping, and Binary `.glb` Embedded Image Extraction

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20, chat joint sign-off with Spec 0240 and Plan 0240 (originally approved as ADR 0278; renumbered to ADR 0281 upon rebase onto `origin/main` `b8a5afb1`)
- **Related Spec:** [Spec 0240](../specs/0240-standalone-texture-cooking-and-glb-import.md)
- **Extends:** [ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md) (Accepted), [ADR 0250](0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md) (Accepted), [ADR 0097](0097-guid-keyed-asset-and-entity-identity.md) (Accepted)

## Context

Building the first texture- and `.glb`-backed external game (`Tidefront`) strictly on the precompiled Windows SDK surfaced two tool-layer gaps in the standalone project pipeline:

1. `atlantis_project` (`project_cli.cpp`) invokes `atlantis_asset_cooker --kind=texture` and `--kind=environment` without `--stamp=` or `--color-space=`. Because `atlantis_asset_cooker` derives `.atex` / `.aenv` artifact basenames from `--stamp=` (Spec 0016 D9) and intentionally requires explicit `--color-space=srgb|unorm` for PNG/JPEG/LUT inputs, standalone projects cannot cook any PNG texture or more than one DDS/HDR asset.
2. `atlantis_project import-gltf` scans raw file bytes as JSON text, and `atlantis_gltf_importer` (`material_import.cpp`) rejects glTF images whose `uri == nullptr` (`image->buffer_view != nullptr`). Virtually all third-party game-ready `.glb` assets embed both binary geometry buffers and PNG/JPEG textures inside the GLB `BIN` chunk.

We must solve both cleanly without introducing a new `asset_catalog.txt` schema version, weakening `atlantis_asset_cooker`'s explicit CMake contract, mutating authored `.glb` files on disk, or touching the Editor's sealed managed-import contract.

## Decision

1. **Per-GUID stamp stems for standalone `texture` and `environment` cooks (`project_cli`):** When cooking `assets/` entries in `cookProjectAssets()`, `atlantis_project` passes `--stamp=<cookedOutDir>/t-<guid>.stamp` for `type=texture` and `--stamp=<cookedOutDir>/e-<guid>.stamp` for `type=environment`. This matches `gltf_importer`'s existing `"t-" + toString(guid)` convention, eliminates `.atex`/`.aenv` filename collisions across subdirectories, and requires zero `atlantis_asset_cooker` changes.
2. **Deterministic color-space resolution without bumping `asset_catalog.txt` v1 (`project_cli`):** For standalone `type=texture` entries:
   - `.dds` omits `--color-space=` (DXGI format stays sole authority per ADR-0085).
   - `.cube` passes `--color-space=unorm`.
   - Decoded 2D images (`.png`, `.jpg`, `.jpeg`) resolve in strict priority order: (a) explicit filename stem suffix (`_unorm` / `_linear` → `unorm`; `_srgb` → `srgb`, matching existing `assets/textures/` naming), then (b) project material reference roles (`parseMaterialSource()` — data-only maps `normal_map`/`metallic_roughness_map_asset`/`occlusion_map_asset` → `unorm`; color-only or unreferenced → `srgb`; mixed color+data references without an explicit suffix → fail-fast error). Resolved `colorSpace` is hashed into the incremental dev cook cache stamp.
3. **Binary `.glb` embedded `bufferView` image extraction under `{import_dir}/_importer/` with stable `#embedded_image/<index>` sub-keys (`gltf_importer` + `project_cli`):**
   - `atlantis_project import-gltf` validates the 12-byte GLB 2.0 header and chunk-0 JSON bounds (`<= 128 MiB`), extracts any external relative URIs strictly from chunk 0, stores the unmodified `.glb` under `content/<slug>/<filename>.glb`, and rejects `.gltf`↔`.glb` extension changes on `--reimport`.
   - In the standard (non-managed) `atlantis_gltf_importer` path, `image->buffer_view != nullptr` images are bounds-checked (`<= 32 MiB`), magic-byte validated as PNG or JPEG (cross-checked against `image->mime_type` if present), assigned deterministic derived sub-key `embedded_image/<imageIndex>` (`deriveImportAssetGuid(importRoot, ...)`), checked against dual Color+Data conflicts, and extracted to `<stagingDir>/<name>/_importer/embedded_image_<imageIndex>.<ext>` referenced via `--source={import_dir}/... --asset-root={import_dir}` in `cook_manifest.txt` (identical to the existing `_importer/white_4x4_bc7.dds` staging path). The Editor's sealed managed paths remain `.gltf`-only and unchanged.

## Consequences

### Positive

- Standalone projects can declare and cook arbitrarily many PNG/JPEG/DDS/LUT textures and HDR environments using standard `assets/asset_catalog.txt` v1 with zero CMake or engine source changes.
- Third-party self-contained `.glb` files (meshes, embedded textures, PBR materials, skins, and animations) import and reimport in one `atlantis_project import-gltf` command while preserving original `.glb` bytes and stable child GUIDs.
- Zero changes to `atlantis_asset_cooker`, `AssetSystem`, `Runtime`, `Renderer`, `Editor`, or any binary artifact schema.

### Negative / Trade-offs

- Standalone projects using a single unsuffixed PNG as both a color map and a data map fail fast until split into two catalog entries (intentional safety trade-off preserving Spec 0016's single-color-space invariant).
- Embedded image GUIDs in `.glb` files are keyed by `imageIndex` (`embedded_image/<idx>`), matching existing mesh/material index sub-keys (`mesh/<m>/<p>`, `material/<i>`); reordering embedded images during a `.glb` reimport surfaces cleanly as `addedGuids`/`removedGuids` via `import-gltf --reimport` and `atlantis_project check`.

## Alternatives Considered

- **Catalog source v2 with explicit `color_space=` attribute:** Rejected — requires updating catalog parser/serializer, authoring, editor, and all existing fixtures when deterministic suffix + material-role resolution already covers every valid case without ambiguity.
- **Unpacking `.glb` into loose `.gltf` + `.bin` + `.png` files inside `content/<slug>/`:** Rejected — destroys original single-file `.glb` provenance/hash verification and forces every tool outside `project_cli` to repeat the unpacking step.
- **Relaxing `atlantis_asset_cooker` to default missing `--color-space` to `srgb`:** Rejected — weakens the cooker's CMake-side guardrails (Spec 0016) where explicit color space is deliberate.
