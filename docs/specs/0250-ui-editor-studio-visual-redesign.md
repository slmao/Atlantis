# Spec 0250: Atlantis UI Editor Studio Visual Redesign

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Approval:** slmao, 2026-12-20 (joint sign-off authorizing Spec 0250 + Plan 0250 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0250](../plans/0250-ui-editor-studio-visual-redesign.md)
- **Related ADR(s):** None (presentation & additive ViewModel polish only; preserves [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md) and [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md) unchanged)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Upgrade the Avalonia `Atlantis.Editor` UI Editor (`UiEditorWindow` and its four workspace panels) to faithfully reproduce the approved dark-studio HTML concept (`Atlantis_UI_Editor_Redesign.html`), aligned with Atlantis's existing [EditorVisuals.cs](../../src/editor_app/Atlantis.Editor/EditorVisuals.cs) design tokens and zero-NuGet constraints.

## Goals & Non-Goals

- **Goals:**
  - Unify UI Editor visual hierarchy with Atlantis 3D Editor's dark graphite studio tokens (`#0F1014` canvas, `#17181D` docks, `#1D1F26` headers, `#2867EB` primary blue, `AxisX/Y/Z` tags) and crisp vector icons.
  - Deliver all UX upgrades validated in the HTML concept: studio document tabs (auto-listing project `*.ui.json` screens), 3-section grouped toolbar (`Edit`/`Preview` segmented switch, viewport preset, `EN`/`zh-CN` locale switch, `Safe Area`/`Snap`/`Grid`, Playtest), canvas pixel rulers + dot grid + floating HUD/Zoom controls + corner selection handles, 2-column color-coded widget palette + live `Project Components` palette + filterable rich hierarchy rows, grouped card Inspector (4 pill lock toggles, 3×3 visual anchor picker, color-coded `X/Y/W/H`, color swatches & `$token:` chips, structured Bindings/Events), collapsible bottom drawer with live editable Mock Data pills and `Human`/`Ai` actor-tagged history, and bottom studio status bar.
  - Keep `Atlantis.Editor.Model` strictly Avalonia-free and preserve all existing M3–M7 editing, OCC, loopback co-editing, and Playtest guarantees.
- **Non-Goals:**
  - No changes to C++, Vulkan renderer/shaders, C ABI, `Atlantis.Ui.Core`, `Atlantis.Ui.Authoring`, `Atlantis.Mcp`, or NuGet dependencies (`allowed_packages.txt` untouched).
  - No docking into `MainWindow`'s 3D tab layout in this spec (`UiEditorWindow` remains reusable standalone via `--ui` and as `MainWindow`'s owned child window).

## Requirements

1. **R1 (Additive Headless Model State):** Add `Locale` / `SetLocale(string)` (wired into `UiInstance` preview), `ShowGrid` / `SetShowGrid(bool)`, `ZoomFactor` / `SetZoomFactor(double?)`, `ProjectScreenFiles` (sorted `*.ui.json` files under loaded catalog directory), and `InsertComponent(parentId, componentSpecifier, slot?)` on `UiEditorWorkspaceModel` with unit test coverage.
2. **R2 (Studio Header, Document Tabs & Grouped Toolbar):** Implement top header strip (brand badge, clickable project document tabs with dirty dot + `rN` pill, live Loopback status pill) and 3-section toolbar (`New`/`Open…`/`Save`/`Undo`/`Redo`; segmented `Edit`/`Preview`, viewport preset, `EN`/`中文`, `Safe Area`/`Snap`/`Grid`; `Playtest`) plus bottom studio status bar.
3. **R3 (Canvas Stage Polish):** Add toggleable dot-grid backdrop, pixel-aligned top X and left Y rulers, floating top-left status pills (`.afont` status, viewport/zoom readout, Playtest banner), floating bottom-right Zoom pill (`−`, `Fit/N%`, `+`, `Fit`), bottom-right `Safe Area` badge, and 4-corner selection handles + node/anchor label badge while preserving HighQuality `.afont` atlas parity and 1-drag=1-tx snap OCC.
4. **R4 (Left Dock Palette & Rich Hierarchy):** Replace flat buttons and plain-text list items with 2-column color-coded widget palette, dynamic `PROJECT COMPONENTS` section from `ProjectCatalog.Components`, real-time search box, compact reorder/delete icon tools, and styled hierarchy rows (color dot, `[slot]` badge, node ID, lock badge, muted type).
5. **R5 (Grouped Card Schema Inspector):** Reorganize `UiInspectorPanel` into a Node Hero Card (4 compact lock pill toggles), Layout & Transform Card (interactive 3×3 anchor grid picker + color-coded `X/Y/W/H` inputs + amber `Stack` constraint banner), Appearance & Typography Card (reset buttons, color swatches, `$token:` chips, remaining schema fields), and Bindings & Events Card.
6. **R6 (Collapsible Bottom Drawer):** Upgrade `UiBottomDrawerPanel` with a collapsible tab header (`Mock Data & Actions`, `Session & History`, `Diagnostics` with count badges), inline editable Mock Data pills, and `Human`/`Ai` actor badges on transaction history.

## Architectural Impact

**No** — stays strictly inside existing `Atlantis.Editor.Model` (headless pure-managed) and `Atlantis.Editor` (Avalonia presentation) boundaries defined by [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md). No new ADR required.

## Verification Plan

1. Unit tests in `Atlantis.Editor.Tests`: `SetLocale` (`en`/`zh-CN` preview text update), `SetShowGrid`, `SetZoomFactor`, `ProjectScreenFiles` discovery, and `InsertComponent` (via `UiEditorWorkspaceModel`).
2. `editor_app: camera convention`, `editor_app: package policy`, `csharp: rules`, and standalone `Atlantis.Editor.exe --ui-smoke`.
3. Visual verification: live desktop screenshots of `Atlantis.Editor.exe --ui examples/csharp/TimedRacing/assets/ui/race_hud.ui.json` (plus `title_menu.ui.json` & `zh-CN` toggle) inspected side-by-side against `Atlantis_UI_Editor_Redesign.html`.
