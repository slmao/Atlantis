# ADR 0371: Editor Material Source Studio and Reusable Managed UX Primitives

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-27, chat joint sign-off with Spec 0337 / Plan 0337
- **Related Spec:** [Spec 0337](../specs/0337-scene-editor-ux-and-material-studio.md)

## Context

`Atlantis.Editor`'s legacy `MaterialEditorWindow` relies on `AssetRebuildHost` (`--asset-build-profile`), which is absent in standalone `--project` and default Scene Editor launches, rejects every non-opaque or non-`PbrDirectLit` material (`material_authoring.h:136`), and cannot import images or edit full engine material states (`v10..v15`, Spec 0306 / ADR 0241). Meanwhile, standalone projects already authorize `Atlantis.Editor` to author project files directly (UI/Animation/VFX/Gameplay-component JSONs) and invoke `atlantis_project build` (`ProjectWorkflowRunner`, ADR 0250 / ADR 0251) plus seamless owned-Runtime reloads (`RestartOwnedRuntimeAsync`). Additionally, `MainWindow.Inspector.cs` (1,467 lines) is near the 1,500-line guard (ADR 0240).

## Decision

1. **Direct Source Material Authoring Boundary:** Add pure-managed lossless codecs (`MaterialSourceCodec` matching `material_source.cpp` `v10..v16` and `AssetCatalogSourceCodec` matching `asset_catalog_source.cpp` `v1`) plus `MaterialStudioWorkspaceModel` in `Atlantis.Editor.Model/MaterialEditor/`. Direct texture imports copy images to `<assetsRoot>/textures/<slug>_{srgb|unorm}.<ext>` (matching Spec 0240 R2 color-space resolution) and register `type=texture root=assets` atomically in `asset_catalog.txt`.
2. **Reuse Cook + Owned-Runtime Reload (Zero Protocol Churn):** In `--project` mode, `MaterialStudioWindow`'s `Save & Apply` runs `atlantis_project build` off-UI-thread and reloads the embedded Runtime via `RestartOwnedRuntimeAsync` preserving camera pose and selection. Legacy `--asset-build-profile` `MaterialEditorWindow` and `atlantis.remote/1` remain unchanged for full backward compatibility.
3. **Avalonia-Free UX Models & Domain Partials:** Place new interaction state (`HierarchyFoldState`, `ScalarFieldScrub`, `EditorCommandPalette`) in `Atlantis.Editor.Model` and new UI wiring in dedicated partials (`MainWindow.MaterialStudio.cs`, `MainWindow.CommandPalette.cs`, `MainWindow.InspectorUx.cs`) to preserve ADR 0240's Avalonia-free model and `<= 1,500`-line file bounds.

## Consequences

### Positive

- Materials (textures, shading kind, alpha mode/cutoff, backface mirror, sampler, PBR/lobe parameters) become immediately editable in every standalone project and checkout session without C++ or wire-protocol changes.
- Real-time Avalonia software preview provides instant visual feedback across all material states, including newly imported images prior to cooking.
- Zero risk to existing `BistroReferenceViewTests`, `EditorArchitectureGuardTests`, or C# SDK zero-NuGet rules.

### Negative / Trade-offs

- `MaterialSourceCodec` and `AssetCatalogSourceCodec` mirror C++ source grammars in C#; unit tests enforce parity against real repository `.material.txt` and `asset_catalog.txt` fixtures.
- Applying cooked material changes to the live 3D Vulkan viewport in `--project` mode triggers a fast incremental cook + owned-Runtime restart (~1–2s) rather than live in-process GPU descriptor patching.

## Alternatives Considered

- **Add full-material CRUD and GPU hot-reload RPCs to `atlantis.remote/1`:** Deferred — requires cross-module C++/protocol/CLI/SDK/conformance changes and an ADR superseding ADR-0106; can be added later as an optimization on top of the exact same `MaterialStudioWindow` UI.
- **Modify legacy `MaterialEditorWindow` in place:** Rejected — breaks existing `BistroReferenceViewTests` reflection contracts and conflates `--asset-build-profile` settlement with direct project source editing.
