# Plan 0337 — Scene Editor Interaction Polish and Full Material Studio

- **Spec:** [Spec 0337](../specs/0337-scene-editor-ux-and-material-studio.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-27, chat joint sign-off approving Spec 0337 + Plan 0337 + ADR 0371 and authorizing implementation through verification and PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0337](../specs/0337-scene-editor-ux-and-material-studio.md) (`R1`–`R5`) and [ADR 0371](../adr/0371-editor-material-source-studio-and-ux-primitives.md) strictly inside `src/editor_app/`, delivering full Material Studio authoring/image import/render-state editing and high-impact Scene Editor interaction upgrades with zero regressions.

## Milestones / Task Breakdown

1. **M1 — Headless Material Codecs & Studio Model (`R1`, `R2`):**
   - Implement `MaterialSourceDocument`, `MaterialSourceCodec` (`v10..v16` parse, `v10..v15` serialize, engine validation), `AssetCatalogSourceCodec` (`v1` parse/sort/atomic update), `MaterialTextureImporter` (`_srgb`/`_unorm` copy + GUID mint + catalog registration), and `MaterialStudioWorkspaceModel` (presets, undo/redo, dirty state, workspace discovery).
2. **M2 — Headless Scene Editor UX Models (`R4`):**
   - Implement `HierarchyFoldState` (collapse/expand, ancestor reveal, collapse/expand all), `ScalarFieldScrub` (float label scrub with `Shift` fine / `Ctrl` snap), and `EditorCommandPalette` (ranked fuzzy/substring command search).
3. **M3 — Material Studio Avalonia UI & Live Preview (`R3`):**
   - Implement `MaterialPreviewRenderer` (software PBR preview sphere/cube/plane + alpha checkerboard + local image thumbnail decoding), `MaterialStudioInspectorPanel` (Shading & Render State, Surface & PBR RGBA/HDR, conditional Clearcoat/Sheen/Aniso cards, 5 Texture Map slots with thumbnails + direct `Import Image…`), and `MaterialStudioWindow` (preview stage, toolbar, validation footer, undo/redo, Save / Save & Apply).
   - Wire `--material [<path>]` and `--material-smoke` in `Program.cs`.
4. **M4 — Scene Editor Integration & UX Polish (`R3`, `R4`):**
   - Add `MainWindow.MaterialStudio.cs` (open Material Studio from Inspector `Renderable.materialAsset`, Assets quick-bar/double-click/context menu, `Window -> Material Studio`, cook + `RestartOwnedRuntimeAsync` reload in `--project` mode, auto-assign new material).
   - Add `MainWindow.CommandPalette.cs` (`Ctrl+K` overlay modal) and `MainWindow.InspectorUx.cs` (scalar label scrub helper to keep `MainWindow.Inspector.cs <= 1,500` lines).
   - Update `MainWindow.Hierarchy.cs` (interactive fold chevrons, Collapse/Expand All, inline search clear), `MainWindow.Inspector.cs` (inline `Edit Material` button + scalar label scrub), `MainWindow.Assets.cs` (top `+ Material` / `+ Image` bar, double-click & context menu), `MainWindow.Viewport.cs` (Gizmo W/E/R icons/tooltips, inline Camera Speed chip, `Ctrl+K`), `MainWindow.Menus.cs` (`Scene -> Scene Environment…`, `Window -> Material Studio`), and `MainWindow.DocumentLifecycle.cs` (transient status feedback strip).
5. **M5 — Tests, Policy Checks & Live Smoke Verification (`R5`):**
   - Add `MaterialStudioTests.cs` and `SceneEditorUxTests.cs`, wire into `Atlantis.Editor.Tests/Program.cs`, run full managed build, `Atlantis.Editor.Tests --repo`, policy checks, `--material-smoke`, and docs hygiene.

## Files / Modules Touched (expected)

- **Docs:**
  - `docs/specs/0337-scene-editor-ux-and-material-studio.md`
  - `docs/plans/0337-scene-editor-ux-and-material-studio.md`
  - `docs/adr/0371-editor-material-source-studio-and-ux-primitives.md`
- **New headless models (`src/editor_app/Atlantis.Editor.Model/`):**
  - `MaterialEditor/MaterialSourceDocument.cs`
  - `MaterialEditor/MaterialSourceCodec.cs`
  - `MaterialEditor/AssetCatalogSourceCodec.cs`
  - `MaterialEditor/MaterialStudioWorkspaceModel.cs`
  - `HierarchyFoldState.cs`
  - `ScalarFieldScrub.cs`
  - `EditorCommandPalette.cs`
- **New Avalonia UI (`src/editor_app/Atlantis.Editor/`):**
  - `MaterialEditor/MaterialPreviewRenderer.cs`
  - `MaterialEditor/MaterialStudioInspectorPanel.cs`
  - `MaterialEditor/MaterialStudioWindow.cs`
  - `MainWindow.MaterialStudio.cs`
  - `MainWindow.CommandPalette.cs`
  - `MainWindow.InspectorUx.cs`
- **Modified Avalonia UI (`src/editor_app/Atlantis.Editor/`):**
  - `EditorVisuals.Icons.cs`, `Program.cs`, `MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.Hierarchy.cs`, `MainWindow.Inspector.cs`, `MainWindow.Assets.cs`, `MainWindow.Viewport.cs`, `MainWindow.DocumentLifecycle.cs`, `MainWindow.RenderDoc.cs`
- **Tests (`src/editor_app/tests/Atlantis.Editor.Tests/`):**
  - `MaterialStudioTests.cs`, `SceneEditorUxTests.cs`, `Program.cs`

## Sequencing & Dependencies

`M1` → `M3` (Material Studio UI depends on headless codecs/model); `M2` + `M3` → `M4` (MainWindow wiring depends on both UX models and `MaterialStudioWindow`); `M4` → `M5` (full build, unit tests, architecture guards, and `--material-smoke`).

## Verification Checklist

- [ ] Unit tests (`R1`, `R2`, `R4`): `MaterialStudioTests` (round-trip `v10..v16`, catalog `v1` sort/atomic update, `_srgb`/`_unorm` texture import, validation refusals, presets, undo/redo) and `SceneEditorUxTests` (`HierarchyFoldState`, `ScalarFieldScrub`, `EditorCommandPalette`).
- [ ] Architecture & regression suite (`R5`): `dotnet build` (`Release`, 0 warnings/errors), `Atlantis.Editor.Tests --repo` (incl. `EditorArchitectureGuardTests`: Model Avalonia-free, `MainWindow*.cs`/`Panes/*.cs <= 1,500` lines).
- [ ] Policy checks (`R5`): `cmake -P cmake/check_editor_app_packages.cmake` and `tests/csharp/check_csharp_rules.cmake` pass.
- [ ] Standalone smoke (`R3`): `Atlantis.Editor.exe --material-smoke` exits `0`.
- [ ] Docs hygiene: no trailing whitespace or broken relative Markdown links.
- [ ] Vulkan Validation Layers / image regression / perf gate: N/A (zero native C++, shader, or frame-path edits).

## Rollback Plan

Revert the feature PR commit(s); zero native, wire-protocol, schema, or persisted workspace-layout migrations are introduced.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md); native C++/VVL/golden/performance gates are N/A because all changes are confined to `src/editor_app/` and `docs/`.
