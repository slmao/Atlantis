# Plan 0240: Official Desktop UI Editor Workspace, Interactive Preview & Playtest Integration (UI-M3)

- **Spec:** [Spec 0240](../specs/0240-ui-desktop-editor-workspace-and-preview.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0240 + Plan 0240 + ADR 0281 and Spec 0241 + Plan 0241 + ADR 0282 jointly for continuous M3+M4 implementation; renumbered `+1` after PR #648)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0240](../specs/0240-ui-desktop-editor-workspace-and-preview.md) across four ordered milestones inside `src/editor_app/`: project/undo wiring, headless `UiEditorWorkspaceModel`, Avalonia `UiEditorWindow` + `UiCanvasControl`, and headless + smoke verification (`T04`, `T01`, `T08` parity).

## Milestones

1. **M1 — Project References & `CombinedUndoRouter` (`R1`/`R2`):** Wire `Atlantis.Ui.Core` + `Atlantis.Ui.Authoring` into `Atlantis.Editor.Model`, update `packages.lock.json` and `src/editor_app/CMakeLists.txt`, and add `UndoLane.Ui` to `CombinedUndoRouter` in `GameplayComponentsSession.cs`.
2. **M2 — Headless `UiEditorWorkspaceModel` (`R2`/`R3`):** Add `src/editor_app/Atlantis.Editor.Model/UiEditor/` (`UiEditorWorkspaceModel.cs`, `UiDragSnapController.cs`, `UiInspectorProjection.cs`, `UiEditorPlaytestState.cs`) covering document lifecycle, loopback `UiAuthoringServer`, 1-drag=1-tx snapping, schema-driven inspector, `UiInstance` preview evaluation, `lastGoodRevision` fallback, and Playtest snapshot/restore.
3. **M3 — Avalonia `UiEditorWindow` & `MainWindow` Entry (`R4`):** Add `src/editor_app/Atlantis.Editor/UiEditor/` (`UiCanvasControl.cs`, `UiEditorWindow.cs`, `UiInspectorPanel.cs`, `UiHierarchyPalettePanel.cs`, `UiBottomDrawerPanel.cs`), `--ui` / `--ui-listen` / `--ui-smoke` flags in `Program.cs`, and `MainWindow` menu/toolbar integration.
4. **M4 — Verification & Docs (`R1`–`R4`):** Add `UiEditorTests.cs` in `Atlantis.Editor.Tests`, run `editor_app: package policy`, `editor_app: camera convention` (full model suite), `Atlantis.Editor --ui-smoke`, `csharp: rules`, and sync `docs/specs/README.md` + `docs/architecture/module_boundaries.md`.

## Files Touched (expected)

- `src/editor_app/CMakeLists.txt`
- `src/editor_app/Atlantis.Editor.Model/Atlantis.Editor.Model.csproj`, `packages.lock.json`, `GameplayComponentsSession.cs`
- `src/editor_app/Atlantis.Editor.Model/UiEditor/` (new: `UiEditorWorkspaceModel.cs`, `UiDragSnapController.cs`, `UiInspectorProjection.cs`, `UiEditorPlaytestState.cs`)
- `src/editor_app/Atlantis.Editor/`: `Program.cs`, `MainWindow.Menus.cs`, `MainWindow.ProjectWorkflow.cs`, `UiEditor/` (new: `UiCanvasControl.cs`, `UiEditorWindow.cs`, `UiHierarchyPalettePanel.cs`, `UiInspectorPanel.cs`, `UiBottomDrawerPanel.cs`)
- `src/editor_app/tests/Atlantis.Editor.Tests/`: `Program.cs`, `UiEditorTests.cs` (new), `packages.lock.json`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ modules, `shaders/`, `src/csharp/Atlantis.Engine/`, `src/editor_app/allowed_packages.txt`, `Directory.Packages.props`, `NuGet.config`, or `tests/performance/`.

## Sequencing

M1 → M2 → M3 → M4.

## Verification Checklist

- [x] `editor_app: package policy` & negative policy test pass 100% (zero new NuGet packages).
- [x] `csharp: rules` passes 100% (`Atlantis.Ui.Authoring` remains excluded from Engine/Android/examples/templates).
- [x] `Atlantis.Editor.Tests` (`UiEditorTests.cs`): blank canvas menu build, snap-drag 1-gesture=1-tx, `CombinedUndoRouter` interleaving, save/reopen byte-identity (`T01`), loopback CLI co-edit, Interactive Preview layout/hit-test parity across `1280×720`/`1920×1080`/`2340×1080` safe area (`T08`), `lastGoodRevision` fallback, and Playtest snapshot preserving unsaved draft (`T04`).
- [x] `Atlantis.Editor --ui-smoke` exits `0` cleanly.
- [x] Performance gate: N/A (zero paths matched by `tests/performance/applicability.txt`).

## Rollback & Definition of Done

Revert the PR commit (strictly additive under `src/editor_app/`). See [definition-of-done.md](../process/definition-of-done.md).
