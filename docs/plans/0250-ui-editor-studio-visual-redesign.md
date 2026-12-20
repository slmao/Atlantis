# Plan 0250: Atlantis UI Editor Studio Visual Redesign

- **Spec:** [Spec 0250](../specs/0250-ui-editor-studio-visual-redesign.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0250 + Plan 0250 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Strictly implement the approved dark-studio HTML redesign (`Atlantis_UI_Editor_Redesign.html`) in `Atlantis.Editor.Model` and `Atlantis.Editor` with zero new NuGet packages and full visual + automated verification.

## Tasks & Sequencing

1. **Model Additions (`Atlantis.Editor.Model`):**
   - Extend `UiEditorWorkspaceModel.cs` with `Locale`/`SetLocale`, `ShowGrid`/`SetShowGrid`, `ZoomFactor`/`SetZoomFactor`, `ProjectScreenFiles`, and `InsertComponent`, keeping the model 100% Avalonia-free.
2. **Shared UI Editor Presentation Kit (`Atlantis.Editor`):**
   - Add `src/editor_app/Atlantis.Editor/UiEditor/UiEditorTheme.cs` centralizing `EditorVisuals`-aligned brushes, widget-type accent colors, rounded card/pill/badge helpers, and compact vector `PathIcon` builders.
3. **Window Shell, Canvas Stage & Panels (`Atlantis.Editor`):**
   - Redesign `UiEditorWindow.cs` (studio header + clickable project doc tabs + MCP loopback status pill + 3-section grouped toolbar + `GridSplitter` 3-pane layout + studio status bar).
   - Upgrade `UiCanvasControl.cs` (dot grid, X/Y pixel rulers, zoom `Fit/+/-`, floating HUD pills, corner selection handles + label tag, bottom-right `Safe Area` badge).
   - Upgrade `UiHierarchyPalettePanel.cs` (2-col color-coded widget palette, dynamic `PROJECT COMPONENTS`, live search filter, rich custom hierarchy rows).
   - Upgrade `UiInspectorPanel.cs` (Node Hero Card + 4 lock pill toggles, Layout Card with 3×3 visual anchor grid + `X/Y/W/H` axis fields + `Stack` constraint banner, Appearance Card with swatches/`$token:` chips, Bindings & Events Card).
   - Upgrade `UiBottomDrawerPanel.cs` (collapsible tab strip with count badges, inline editable Mock Data pills, `Human`/`Ai` actor-tagged history, clickable diagnostics).
4. **Tests, Visual Capture & PR:**
   - Add unit checks in `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`.
   - Run `editor_app: camera convention`, `editor_app: package policy`, `csharp: rules`, `--ui-smoke`, and capture & visually verify live Avalonia screenshots on `race_hud.ui.json` (EN & zh-CN) + live loopback co-edit.

## Files Touched

- `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiEditorTheme.cs` (new)
- `src/editor_app/Atlantis.Editor/UiEditor/UiEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiCanvasControl.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiInspectorPanel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiBottomDrawerPanel.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
- `docs/specs/0250-ui-editor-studio-visual-redesign.md`, `docs/plans/0250-ui-editor-studio-visual-redesign.md`, `docs/specs/README.md`

## Verification Checklist

- [x] `UiEditorTests` passes new model checks (`Locale` EN/zh-CN, `ShowGrid`, `ZoomFactor`, `ProjectScreenFiles`, `InsertComponent`) and all existing Editor checks (`editor_app: camera convention` — 1498/1498 checks passed; plus `editor_app: headless smoke against atlantis_runtime --listen` and `editor_app: integration on the default scene`).
- [x] `editor_app: package policy`, `editor_app: package policy refuses unpinned, unlisted and unlocked packages`, `csharp: rules`, and `Atlantis.Editor.exe --ui-smoke` (exit `0`) pass cleanly.
- [x] Live Avalonia desktop screenshots (`TimedRacing/assets/ui/race_hud.ui.json` cold start `r1`, `zh-CN` switch rendering CJK `暂停` / `剩余 2`, live loopback `r1 → r2` commit, and `RuinsAdventure/assets/ui/title_menu.ui.json` with `$token:` & `Vec4` color swatches) visually match `Atlantis_UI_Editor_Redesign.html` with zero overlap or broken text.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++/shader/C ABI/runtime/package changes. See [definition-of-done.md](../process/definition-of-done.md).
