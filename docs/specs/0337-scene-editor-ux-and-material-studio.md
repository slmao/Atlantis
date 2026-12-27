# Spec 0337 — Scene Editor Interaction Polish and Full Material Studio

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0337](../plans/0337-scene-editor-ux-and-material-studio.md)
- **Approval:** slmao, 2026-12-27, chat joint sign-off authorizing Spec 0337 + Plan 0337 + ADR 0371 implementation, verification, and PR
- **Related ADR(s):** [ADR 0371](../adr/0371-editor-material-source-studio-and-ux-primitives.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Upgrade the Windows **Atlantis Editor App** (`src/editor_app/`) with two cohesive improvements—strictly within the managed C#/.NET 10 layer (zero native C++, wire protocol, C ABI, shader, or NuGet changes):
1. **Full Material Studio:** Enable creating, editing, duplicating, and live-previewing `.material.txt` assets directly in standalone (`--project`) and checkout/external-catalog workspaces without requiring `--asset-build-profile`, including direct image import/assignment across all 5 PBR texture slots, full material state & shading-kind editing (`v10..v15`), presets, and one-click cook + Runtime viewport reload.
2. **Scene Editor Interaction Polish:** Add Hierarchy subtree folding, Inspector numeric label drag-scrubbing, an inline `Edit Material` entry on `Renderable.materialAsset`, a `Ctrl+K` Quick Command Palette, direct `Scene -> Scene Environment…` access, streamlined Assets quick-actions/context menu, Gizmo shortcut icons + inline camera speed selector, and always-visible transient action feedback in the status bar.

## Motivation / Problem Statement

1. **Materials cannot be edited in ordinary Scene Editor sessions:** `AssetRebuildHost` only activates under `--asset-build-profile`, leaving `New/Duplicate/Edit material` permanently disabled in `--project` and default launches. Even when opened, legacy `MaterialEditorWindow` rejects non-opaque/non-`PbrDirectLit` materials (`material_authoring.h:136`), lacks an image file picker or texture thumbnails, exposes only 8 raw text boxes, and cannot edit `kind`, `alpha_mode`, `alpha_cutoff`, `base_color_factor.a`, `filter`, `address_mode`, `backface_normal: mirror`, or `clearcoat`/`sheen`/`anisotropy` lobes.
2. **Daily Scene Editor interaction friction:** Hierarchy parent rows cannot collapse/expand; non-Transform numeric Inspector fields lack drag-scrubbing; `Renderable.materialAsset` has no inline `Edit Material` button; `Assets` buries material creation and image import beneath 5 stacked disclosures and has no double-click or context menu; `Scene Environment` is buried inside Bistro Reference Views; `_editLine` feedback is hidden unless `Status details` is expanded; and users have no searchable command palette (`Ctrl+K`).

## Goals

- Make materials directly creatable, editable, duplicable, and assignable from both `Inspector` and `Assets` in `--project`, `--catalog-source`/`--assets-root`, checkout, and standalone `--material` modes.
- Support direct image file import (`.png`/`.jpg`/`.jpeg`/`.dds`) with live thumbnails, deterministic `_srgb`/`_unorm` naming (Spec 0240 R2), and full engine material state editing (`v10..v15`, Spec 0306 / ADR 0241).
- Eliminate top Scene Editor interaction detours while preserving 100% compatibility with `EditorArchitectureGuardTests`, existing `Atlantis.Editor.Tests`, `WorkspaceTab` layout persistence, and legacy `--asset-build-profile` `MaterialEditorWindow`.

## Non-Goals

- Modifying native C++ modules, `atlantis.remote/1`, C ABI, shaders, `.amaterial`/`.atex` binary formats, or `src/editor_app/allowed_packages.txt`.
- Editing `v16` `pbr_terrain_splat` atlas fields (parsed read-only with clear diagnostic).
- Removing or breaking legacy `--asset-build-profile` `MaterialEditorWindow` / `worker.SaveMaterial` paths.

## Requirements

### Functional

- **R1 — Lossless Material & Catalog Source Codecs (`Atlantis.Editor.Model/MaterialEditor/`):**
  - `MaterialSourceCodec`: lossless parser/serializer/validator matching `src/asset_system/src/material_source.cpp` for `v10..v15` (`unlit_textured`, `lit_textured`, `pbr_direct_lit`, `pbr_clearcoat`, `pbr_sheen`, `pbr_anisotropic`) and read-only parse for `v16` (`pbr_terrain_splat`), using shortest round-trip floats and exact engine validation rules (Spec 0306 / ADR 0241).
  - `AssetCatalogSourceCodec`: lossless parser/serializer matching `src/asset_system/src/asset_catalog_source.cpp` (`v1`, `entry_count`, strict bytewise `(root, path)` order, duplicate GUID/path guards, atomic write).
  - `MaterialTextureImporter`: copies selected `.png`/`.jpg`/`.jpeg`/`.dds` images into `<assetsRoot>/textures/<slug>_{srgb|unorm}.<ext>` (preserving `.dds` extension without suffix), mints canonical RFC-4122 v4 `AssetGuid`, registers `type=texture root=assets` in `asset_catalog.txt` (deduplicating identical paths), and enforces safe relative paths and `<= 32 MiB` size limit.

- **R2 — Headless Material Studio Workspace Model (`Atlantis.Editor.Model/MaterialEditor/`):**
  - `MaterialStudioWorkspaceModel` (Avalonia-free): resolves writable `(CatalogSourcePath, AssetsRootPath)` from `--project`, explicit `--catalog-source`/`--assets-root`, or checkout discovery from open scene source / `--saved-scene-checkout`.
  - Exposes undo/redo stack, dirty flag, live validation errors/warnings, 1-click presets (`Matte`, `Metal`, `Clearcoat`, `Fabric Sheen`, `Brushed Aniso`, `Cutout Foliage`, `Glass Blend`, `Emissive`, `Unlit`), `Create` / `Edit` / `Duplicate as Editable` (including cloning read-only glTF-imported materials), and atomic save of `.material.txt` + `asset_catalog.txt`.
  - Covers all editable engine material states: `Kind`, `AlphaMode` (`Opaque|Mask|Blend|Additive`), `AlphaCutoff`, `MirrorBackfaceNormal`, `Filter` (`Linear|Nearest`), `AddressMode` (`Repeat|ClampToEdge`), `BaseColor RGBA`, `Metallic`, `Roughness`, `Emissive RGB + HDR Intensity`, kind-specific lobes (`Clearcoat`, `Sheen`, `Anisotropic`), and all 5 texture slots (`BaseColor`, `NormalMap`, `MetallicRoughnessMap`, `OcclusionMap` with shared packed ARM/ORM support, `EmissiveTexture`).

- **R3 — Material Studio Window & Scene Editor Integration (`Atlantis.Editor/MaterialEditor/`, `MainWindow.MaterialStudio.cs`):**
  - `MaterialStudioWindow`: dark-studio 2-column workspace with real-time interactive software PBR preview (`Sphere`/`Cube`/`Plane`, drag-to-orbit lighting, alpha checkerboard, optional `Runtime Preview` trigger) and grouped Inspector cards (`Shading & Render State`, `Surface & PBR`, conditional `Lobe` card, `Texture Maps` with 40×40 image thumbnails, searchable texture picker + color-space badge, direct `Import Image…` file picker, and `Clear`).
  - Footer with live validation bar, `Undo`/`Redo`, `Save Source`, and `Save & Apply`: in `--project` mode runs `atlantis_project build` off-UI-thread and reloads the owned Runtime via `RestartOwnedRuntimeAsync` preserving camera pose + selection (and assigns newly created/duplicated materials when launched from `Renderable.materialAsset`).
  - Entry points: inline `Edit Material` button on Inspector `Renderable -> Material`, `Assets` top quick-actions (`+ Material`, `+ Image`), double-click/context-menu on Assets rows, `Window -> Material Studio`, and standalone `--material [<path>]` / `--material-smoke` in `Program.cs`.

- **R4 — Scene Editor Interaction & UX Polish (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - **Hierarchy Folding (`HierarchyFoldState`):** interactive `▶`/`▼` chevron on parent rows, `Collapse All` / `Expand All`, auto-expand on search/select/reveal, and inline clear (`×`) button in Hierarchy search.
  - **Inspector Scalar Scrubbing (`ScalarFieldScrub`):** horizontal pointer drag-scrub on non-Transform float field labels (`Shift` fine `0.1×`, `Ctrl` snap) with clean Enter/release commit.
  - **Quick Command Palette (`Ctrl+K`, `EditorCommandPalette`):** in-window searchable modal for high-frequency commands (Create presets, Mode/Tab switching, Studios, Scene Environment, Focus, Drop to Surface, Reset Transform, Guides, View Directions, Shortcuts).
  - **Direct Chrome & Feedback:** expose `Scene -> Scene Environment…`; add icons + `(W)/(E)/(R)` tooltips to Gizmo buttons and an inline Camera Speed selector (`0.5×`/`1×`/`2×`) in the Viewport bar; surface transient `_editLine` action feedback in the bottom status strip; streamline Assets header/actions (`+ Material`, `+ Image`, right-click menu, double-click action) without changing `_assetTabs` order or `Panes/*Control`.

- **R5 — Guardrails & Backward Compatibility:**
  - `Atlantis.Editor.Model` stays Avalonia-free; every `MainWindow*.cs` and `Panes/*.cs` remains `<= 1,500` lines; `Session/*.cs` remains `<= 1,600` lines; `allowed_packages.txt` unchanged.
  - Legacy `--asset-build-profile` `MaterialEditorWindow` behavior and all reflected test fields remain intact.

### Non-functional

- **Performance:** Pure managed UI/preview updates; software preview renders at interactive frame rate without blocking the UI thread; asset cooking runs off-UI-thread.
- **Safety:** Atomic temp-file write + replace for `.material.txt` and `asset_catalog.txt`; path traversal and oversized image inputs rejected before disk mutation.
- **Portability:** Windows primary Editor target (matching existing `Atlantis.Editor` scope).

## Proposed Design

1. **Headless Models (`Atlantis.Editor.Model`):** Add `MaterialEditor/` (`MaterialSourceDocument`, `MaterialSourceCodec`, `AssetCatalogSourceCodec`, `MaterialStudioWorkspaceModel`) plus `HierarchyFoldState`, `ScalarFieldScrub`, and `EditorCommandPalette`—all pure C# with zero Avalonia dependency.
2. **Modular Avalonia Views (`Atlantis.Editor`):** Add `MaterialEditor/` (`MaterialPreviewRenderer`, `MaterialStudioWindow`, `MaterialStudioInspectorPanel`) and thin MainWindow partials (`MainWindow.MaterialStudio.cs`, `MainWindow.CommandPalette.cs`, `MainWindow.InspectorUx.cs`) so every `MainWindow*.cs` stays well below 1,500 lines.
3. **Reuse Existing Reload Pipeline:** Reuse `ProjectWorkflowRunner.RunBuildAsync` and `MainWindow.RenderDoc.cs`'s `RestartOwnedRuntimeAsync` for zero-protocol-change cook + reload in `--project` mode, while keeping legacy `MaterialEditorWindow` intact when `--asset-build-profile` is active.

## Architectural Impact

**Yes** — establishes `Atlantis.Editor`'s direct `.material.txt` / `asset_catalog.txt` source authoring & texture-import boundary (parallel to existing standalone UI/Animation/VFX/Gameplay-component authoring) and reusable managed UX model primitives without altering native C++ or `atlantis.remote/1`. Recorded in [ADR 0371](../adr/0371-editor-material-source-studio-and-ux-primitives.md) (`Accepted`).

## Alternatives Considered

- **Widen `atlantis.remote/1` + `AssetRebuildHost` for full material states:** Rejected — requires cross-cutting C++ `connection`/`remote`/`runtime`/`cli`/C# SDK/conformance-vector churn and still only works under `--asset-build-profile`, failing standalone `--project` users.
- **Replace legacy `MaterialEditorWindow` in place:** Rejected — breaks reflected test contracts in `BistroReferenceViewTests` and couples managed-profile settlement to standalone source editing.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Editor.Tests`):** `MaterialStudioTests.cs` (codec round-trip `v10..v16`, catalog `v1` sort/dedup/atomic write, `_srgb`/`_unorm` image import, validation rules, presets, undo/redo, `--material` arg parse) and `SceneEditorUxTests.cs` (`HierarchyFoldState`, `ScalarFieldScrub`, `EditorCommandPalette`).
- **Regression & policy gates:** `Atlantis.Editor.Tests --repo` (including `EditorArchitectureGuardTests`), `editor_app: package policy`, `csharp: rules`, Release build (`0` warnings/errors), standalone `Atlantis.Editor.exe --material-smoke` (exit `0`), and `tools/ci/linux/check_docs_hygiene.sh` (or equivalent link/whitespace check).

## Risks & Open Questions

- **Dev checkout cook vs. `--project` cook:** `--project` mode has `atlantis_project.exe` for full incremental cook + live Runtime reload; raw repo checkout launches without `--project` save `.material.txt` + `asset_catalog.txt` cleanly on disk and notify if a CMake asset-catalog rebuild is required to reflect changes in a static build.
- **Open question:** None blocking; confirm during Human Review whether raw-checkout CMake auto-cook is needed or if `--project` auto-cook + source save in checkout mode is sufficient.
