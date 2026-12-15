# Plan 0201 — Atlantis Editor UI Polish v2 and Direct Workflow Simplification

- **Spec:** [Spec 0201](../specs/0201-editor-ui-polish-v2-and-workflow-simplification.md)
- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-16)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0201](../specs/0201-editor-ui-polish-v2-and-workflow-simplification.md) R1–R5 and [ADR 0242](../adr/0242-editor-ui-visual-language-and-direct-workflow-surfaces.md) D1–D4 across four ordered milestones: establish the upgraded typography, cached vector icon set, `editor-switch` ToggleSwitch template, and shared menu/header/chip factories; upgrade main/context/viewport menus, toolbar Save/Apply state clarity, and centered modal New Scene / Save As dialogs; upgrade Hierarchy inline hover actions, Inspector 104px labels, RGB Transform axis pills, compact Node Identity Card, explicit `Rendering` pill toggle, and Assets type chips; and verify 100% green across all `editor_app` CTests, architecture guards, and live Avalonia UI suites.

## Joint Review Decisions (J1–J5)

- **J1 — Typography & Visual Primitives Split (R1, R2; ADR 0242 D1):** Upgrade `EditorVisuals` to `Segoe UI Variable Text` + `Cascadia Mono` tabular numerals, 4-tier typographic scale, and extract cached 14px SVG icon paths & factories into `EditorVisuals.Icons.cs` (partial class) with zero new NuGet packages.
- **J2 — `CheckBox`-Backed ToggleSwitch & RGB Transform Axes (R3; ADR 0242 D2):** Style boolean scene/rendering toggles via `CheckBox.Classes.Add("editor-switch")` (`FuncControlTemplate<CheckBox>`) to preserve `OfType<CheckBox>()` contracts, upgrade Transform `X/Y/Z` fields to colored scrubbable axis pills with `MonoFont`, widen Inspector labels to `104px`, and compact the selected-node Identity Card.
- **J3 — Explicit `Rendering` Pill Toggle & Iconified Menus (R2, R4; ADR 0242 D3):** Upgrade `_postProcessingMode` into a prominent `Sparkles + "Rendering"` pill button (preserving `AutomationProperties.Name == "Post Processing"` when closed and `WorkspaceTab` layout persistence), and add 14px icons + right-aligned monospace shortcut badges across main, context, quick-create, and Viewport menus.
- **J4 — Inline Hierarchy Eye/Focus Icons & Centered Scene File Modal (R4; ADR 0242 D3):** Add hover/selected/hidden-persistent inline `Eye`/`EyeOff` and `Focus` icon buttons on Hierarchy rows, highlight `Apply` (primary blue) / `Save` (amber dirty dot), move `New Scene` & `Save As…` into a centered in-window overlay card hosting `_newSceneName` / `_saveAsName`, and enable Enter/blur auto-commit in multi-select Batch Inspector.
- **J5 — Architecture Guards & Live UI Verification (R5; ADR 0242 D4):** Preserve `Atlantis.Editor.Model` Avalonia-free boundary and `<= 1,500`-line ceiling on every `MainWindow*.cs` / `Panes/*.cs` file; pass all 6 `editor_app` CTests + live Avalonia UI suites (`--rendering-panel-0190-ui`, `--visual-redesign-0184-ui`, `--main-menu-ui`).

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.**
   - Review Spec 0201, ADR 0242, and Plan 0201 together and resolve J1–J5 in one decision. Implementation starts from `main` after ADR 0242 is `Accepted` and the design PR is merged.

2. **M1 — Typography, Icon Library & ToggleSwitch Visual Primitives (R1, R2, R3; ADR 0242 D1, D2).**
   - Add `src/editor_app/Atlantis.Editor/EditorVisuals.Icons.cs` (`partial class EditorVisuals`) containing all cached 14px SVG path constants (including `Sparkles`, `Eye`, `EyeOff`, `Duplicate`, `Trash`, `Copy`, `Edit`, `Reset`, `DropToSurface`, `Texture`, `Environment`, `Bookmark`, `Compass`, `NewFile`, `SaveAs`) and helpers (`MenuRow`, `ComponentHeader`, `AssetTypeChip`, `AxisBadge`).
   - Update `src/editor_app/Atlantis.Editor/EditorVisuals.cs` with `UiFont` (`Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, $Default`), `MonoFont` (`Cascadia Mono, Consolas, $Default`), refined color/border contrast tokens, `editor-switch` `CheckBox` `ControlTemplate`, `hierarchy-inline-action` hover styles, and updated `AssetRow` using colored icon boxes + soft-tinted type chips.
   - Build `Atlantis.Editor` and run `Atlantis.Editor.Tests` unit suite.

3. **M2 — Iconified Menus, Toolbar State Clarity & Centered Scene File Modal (R2, R4; ADR 0242 D3).**
   - Update `MainWindow.Menus.cs` so `AddMenuAction` renders leading 14px icons + right-aligned monospace shortcut badges (`Ctrl+S`, `Ctrl+Z`, `Ctrl+Y`, `Ctrl+D`, `F`, `Del`, `End`, `Ctrl+Shift+C`), and iconify Hierarchy context menu items.
   - Update `MainWindow.Viewport.cs` to iconify `View` / `Surface` dropdown actions, add the amber unsaved-changes dot badge on `_save` (synced alongside `_titleDirtyDot`), and ensure `_retryApply` uses `.editor-primary` highlight when unapplied authoring changes exist.
   - Update `MainWindow.cs` and `MainWindow.DocumentLifecycle.cs` to host `_newSceneName`/`_newScene` and `_saveAsName`/`_saveAs` inside a clean centered in-window overlay card (Escape / Cancel / backdrop dismiss) triggered by `File -> New scene` and `File -> Save As…`, retiring the cramped bottom Hierarchy `Scene files` squeeze while preserving focus and field-reflection tests.

4. **M3 — Hierarchy Inline Icons, Inspector Polish & Explicit `Rendering` Pill Toggle (R1–R4; ADR 0242 D2, D3).**
   - Update `MainWindow.Hierarchy.cs` to add trailing inline `Eye`/`EyeOff` (visibility toggle) and `Focus` (`F`) icon buttons on `BuildHierarchyRow`, visible on hover, selection, or hidden state, and iconify Quick-Create node menu entries.
   - Update `MainWindow.Inspector.cs` to widen field labels to `104px`, render the compact Node Identity Card (semantic type badge, editable name, `Focus` / `Duplicate` / `Copy GUID` / `Delete` icon buttons, path & component-count subtitle), render semantic colored component headers, upgrade `Transform` `X/Y/Z` rows with RGB scrubbable axis tags + `MonoFont`, apply `editor-switch` to boolean checkboxes, and make multi-select Batch Inspector commit on Enter/blur with compact icon confirmation.
   - Update `MainWindow.PostProcessing.cs` to upgrade `_postProcessingMode` into the prominent `Sparkles + "Rendering"` pill toggle (preserving `AutomationProperties.Name == "Post Processing"` when closed and compact icon fallback `< 330px`), apply `editor-switch` to all rendering toggles, apply `MonoFont` to numeric inputs, and style numeric `"Set "` buttons cleanly while preserving `AutomationProperties.Name`.

5. **M4 — Tests, Architecture Guards & Live UI Verification (R5; ADR 0242 D4).**
   - Add focused tests in `src/editor_app/tests/Atlantis.Editor.Tests/` verifying `EditorVisuals` font stacks, `editor-switch` template presence, new icons, explicit `Rendering` pill toggle, Hierarchy inline row actions, and modal `New Scene`/`Save As` reveal + focus.
   - Run all `editor_app` CTest targets (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`), `EditorArchitectureGuardChecks`, and live Avalonia UI suites (`--rendering-panel-0190-ui`, `--visual-redesign-0184-ui`, `--main-menu-ui`) and confirm **100% pass**.

## Files / Modules Touched (expected)

- **Editor App (`src/editor_app/Atlantis.Editor/`):**
  - `EditorVisuals.cs` (typography, tokens, `editor-switch` template, row/chip styles)
  - `EditorVisuals.Icons.cs` (new partial — cached SVG path constants & menu/header/chip helpers)
  - `MainWindow.cs` (centered Scene File modal overlay mount, dirty-dot sync)
  - `MainWindow.Menus.cs` (icon + right-aligned shortcut menu items, context menu icons, modal launch)
  - `MainWindow.Viewport.cs` (Save amber dirty dot, Apply primary highlight, iconified `View`/`Surface` menus)
  - `MainWindow.Hierarchy.cs` (inline hover `Eye`/`Focus` row actions, iconified quick-create menu)
  - `MainWindow.Inspector.cs` (104px labels, compact Node Identity Card, semantic component headers, RGB `Transform` axis pills + `MonoFont`, `editor-switch`, Batch auto-commit)
  - `MainWindow.PostProcessing.cs` (`Sparkles + "Rendering"` pill toggle, `editor-switch`, `MonoFont`, compact numeric confirm buttons)
  - `MainWindow.DocumentLifecycle.cs` (sync Save dirty dot & Apply primary state, modal open/close helpers)
- **Editor App Tests (`src/editor_app/tests/Atlantis.Editor.Tests/`):**
  - `EditorUiPolishV2Tests.cs` (new — focused checks for typography, icons, `editor-switch`, inline row actions, and modal behavior)
  - `Program.cs` (wire `EditorUiPolishV2Tests`)

## Sequencing & Dependencies

1. **M0** (Joint Review & merge) gates all code changes.
2. **M1** (`EditorVisuals` primitives) must land before **M2** and **M3** so menus, toggles, headers, and chips consume the shared helpers directly.
3. **M2** (menus/chrome/modal) and **M3** (Hierarchy/Inspector/Rendering) build cleanly on M1.
4. **M4** runs all unit, architecture-guard, and live Avalonia UI suites end-to-end.

## Verification Checklist

- [ ] **Typography & Iconography (R1, R2):** `UiFont` / `MonoFont` applied, `104px` Inspector labels non-truncating, menu items show 14px icons + right-aligned shortcuts, component headers & asset chips styled consistently.
- [ ] **ToggleSwitch & Transform Controls (R3):** `editor-switch` template applied to `CheckBox` toggles (preserving `OfType<CheckBox>()`), `Transform` shows RGB scrubbable axis tags with `MonoFont`, compact Node Identity Card verified.
- [ ] **Direct Workflows (R4):** `_postProcessingMode` displays `Sparkles + "Rendering"` pill toggle; Hierarchy rows provide hover/hidden inline `Eye`/`Focus` actions; `File -> New scene` / `Save As…` opens centered modal and focuses `_newSceneName` / `_saveAsName`; `Apply` / `Save` dirty states are distinct; Batch Inspector commits cleanly on Enter/blur.
- [ ] **Architecture & UI Suites (R5):** `EditorArchitectureGuardChecks` passes (`Atlantis.Editor.Model` Avalonia-free, all `MainWindow*.cs` / `Panes/*.cs` <= 1,500 lines); `ctest -L editor_app` + live Avalonia UI suites (`--rendering-panel-0190-ui`, `--visual-redesign-0184-ui`, `--main-menu-ui`) pass 100%.
- [ ] **GPU / Performance gate:** N/A (managed Avalonia Editor App UI-only change; zero native C++, Vulkan, or shader changes).

## Rollback Plan

Revert the single implementation PR. Because no wire protocol, native module, C# SDK API, or `workspace_layout.json` schema changes, rollback is a clean git revert with zero migration cost.

## Definition of Done

- [ ] Spec 0201, ADR 0242, and Plan 0201 approved and merged in Design Review PR (M0).
- [ ] All M1–M4 tasks completed with zero out-of-scope edits.
- [ ] Every Verification Checklist item above backed by executed test output in the Implementation PR.
- [ ] `git diff --cached --check` clean; Implementation PR opened and left for human merge.
