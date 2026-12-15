# Spec 0201 — Atlantis Editor UI Polish v2 and Direct Workflow Simplification

- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-16)
- **Created:** 2026-12-16
- **Related Plan(s):** [Plan 0201](../plans/0201-editor-ui-polish-v2-and-workflow-simplification.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0242](../adr/0242-editor-ui-visual-language-and-direct-workflow-surfaces.md) (`Proposed`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Upgrade the Windows **Atlantis Editor App** (`src/editor_app/Atlantis.Editor/`) visual language and daily scene-editing ergonomics in one cohesive pass, strictly within the managed Avalonia presentation layer (zero native C++, wire-protocol, or `Atlantis.Gameplay` SDK changes, and preserving every existing UI test & architecture guard from [Spec 0184](0184-editor-visual-redesign.md), [Spec 0190](0190-editor-rendering-and-post-processing-panel.md), and [Spec 0199](0199-editor-operation-coordinator-and-modular-panes.md)):

1. **Crisp Typography & Tabular Numerals:** Upgrade the UI font stack to `Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, $Default`, add a dedicated monospace/tabular-numeral font helper (`Cascadia Mono, Consolas, $Default`) for numeric fields, GUIDs, and status telemetry, establish a 4-tier typographic scale, and widen Inspector field labels (`78px` -> `104px`) so property names never truncate.
2. **Consistent Vector Iconography:** Add unified 14px vector line icons and right-aligned keyboard shortcut badges across main menus (`File / Edit / Scene / View / Window`), Viewport dropdowns (`View / Surface`), Hierarchy context & quick-create menus, Inspector component headers, and soft-tinted Asset type chips.
3. **Modern Control Craft & Clean Layout:** Style boolean controls (`SSAO / SSGI / TAA / DoF / Shadow Grade / Planar Reflection / Cast Local Shadow`) as modern pill **ToggleSwitch** visuals on `CheckBox` (preserving `OfType<CheckBox>()` automation contracts), give `Transform` `X / Y / Z` fields color-coded red/green/blue scrubbable axis badges with monospace values, compact the Inspector selected-node identity card with quick action icons (`Focus`, `Duplicate`, `Copy GUID`, `Delete`), and keep top chrome uncluttered.
4. **Direct, Non-Roundabout Workflows:** Make the **Rendering & Post Processing** entry unmistakable with an explicit `Rendering` pill toggle (icon + label) instead of an unlabeled corner lightbulb icon; add inline hover **Eye (hide/show) + Focus** action icons on Hierarchy rows; make **Apply** (primary blue highlight) and **Save** (amber dirty dot) state unmistakable at a glance; move **New Scene / Save As…** entry from the cramped bottom Hierarchy drawer to a centered overlay modal card while keeping existing control fields focused and testable; and enable direct Enter/blur commit in multi-selection Batch Inspector without per-row `Set` button clutter.

## Motivation / Problem Statement

Following [Spec 0184](0184-editor-visual-redesign.md), [Spec 0190](0190-editor-rendering-and-post-processing-panel.md), and [Spec 0199](0199-editor-operation-coordinator-and-modular-panes.md), the Editor App has a clean modular architecture (`EditorOperationCoordinator`, 6 `Panes/*Control`, `Session/*`), but direct inspection of `EditorVisuals.cs`, `MainWindow.Menus.cs`, `MainWindow.Viewport.cs`, `MainWindow.Hierarchy.cs`, `MainWindow.Inspector.cs`, and `MainWindow.PostProcessing.cs` reveals concrete visual and workflow friction:

1. **Typography & Label Crowding:** A single `Segoe UI` 13px font is used everywhere; numeric values lack monospace/tabular alignment and jitter during scrubbing; the `78px` Inspector label column truncates multi-word properties (`Shadow Depth Offset`, `Ambient Occlusion`, `Screen-Space Indirect Light`).
2. **Text-Heavy Menus & Controls:** Main menus, Viewport `View`/`Surface` menus, Inspector component headers, and Asset kind labels rely on plain text; keyboard shortcuts (`Ctrl+S`, `Ctrl+Z`, `Ctrl+D`, `F`, `Del`, `End`) are hidden inside tooltips instead of visible inline.
3. **Hidden / Roundabout High-Frequency Actions:**
   - **Rendering & Post Processing** (`_postProcessingMode`) is a 28×28 corner button reusing the `Light` bulb icon with no text label.
   - Hiding/showing or focusing a Hierarchy node requires expanding the top `...` drawer and scanning plain-text buttons.
   - `File -> New scene` / `Save As…` expands and scrolls a bottom `Scene files` drawer inside Hierarchy, squeezing the node tree.
   - Boolean rendering toggles use plain checkboxes rather than clear on/off toggle switches, and multi-select Batch Inspector repeats a `Set` button on every property row.

## Goals

- Deliver crisp typography (`Segoe UI Variable` + `Cascadia Mono` tabular numerals) and widened `104px` Inspector labels across the Editor App.
- Provide consistent 14px vector icons + right-aligned shortcut badges in menus, colored semantic component headers, soft-tinted Asset type chips, RGB axis badges for `Transform`, and pill ToggleSwitch styling for boolean flags.
- Eliminate the 5 high-friction workflow detours (unlabeled Post Processing toggle, Hierarchy hide/focus detour, cramped bottom `Scene files` drawer for New/Save As, unclear Apply/Save dirty state distinction, and noisy per-row Batch Inspector `Set` buttons).
- Maintain **100% compatibility** with all existing `Atlantis.Editor.Tests` unit tests, `EditorArchitectureGuardTests` (`MainWindow*.cs` / `Panes/*.cs` <= 1,500 lines; `Atlantis.Editor.Model` strictly Avalonia-free), and live Avalonia UI test suites (`--rendering-panel-0190-ui`, `--visual-redesign-0184-ui`, `--main-menu-ui`, etc.).

## Non-Goals

- **No changes to native C++ modules, `atlantis.remote/1` wire protocol, or `Atlantis.Gameplay` C# SDK.**
- **No changes to `WorkspaceTab` persisted enum values (`Inspector`, `Assets`, `SavedScenes`)** — existing user `workspace_layout.json` files remain 100% compatible.
- **No light-theme variant or custom user theme editor** — stays on the dark studio palette refined in this spec.
- **No breaking changes to reflected `MainWindow` test fields or `AutomationProperties.Name` contracts** (`_postProcessingMode`, `_newSceneName`, `_saveAsName`, `_retryApply`, `_gizmoSnap`, `OfType<CheckBox>()`, `"Set " + field.Path` on Post Processing numeric fields).

## Requirements

### Functional

- **R1 — Typography Scale, Font Stack & Inspector Label Clarity:**
  - Set application UI font stack to `"Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, $Default"` with `12.5px` base size and a 4-level scale (section title `11px Bold`, primary body `12.5px`, field label `12px`, hint/shortcut/telemetry `11px`).
  - Provide a shared `EditorVisuals.MonoFont` (`"Cascadia Mono, Consolas, $Default"`) applied to numeric `TextBox` inputs, Transform axis inputs, GUID details, status telemetry, and menu shortcut badges.
  - Widen Inspector field label columns from `78px` to `104px` (with clean ellipsis fallback on ultra-narrow right panes).

- **R2 — Unified Vector Iconography & Menu Shortcut Badges:**
  - Extend `EditorVisuals` icon library with consistent 14px line glyphs (`Sparkles`, `Eye`, `EyeOff`, `Duplicate`, `Trash`, `Copy`, `Edit`, `Reset`, `DropToSurface`, `Texture`, `Environment`, `Bookmark`, `Compass`, `NewFile`, `SaveAs`).
  - Render main menu items (`File / Edit / Scene / View / Window`), Hierarchy context menu items, Quick-Create node items, and Viewport `View`/`Surface` menu items with a leading 14px icon, label, and right-aligned monospace shortcut badge (`Ctrl+S`, `Ctrl+Z`, `Ctrl+Y`, `Ctrl+D`, `F`, `Del`, `End`, `Ctrl+Shift+C`, etc.).
  - Render Inspector component card headers (`Transform`, `Renderable`, `Light`, `Camera`, `Rendering Effects`, `Fog`, `Bloom`, `Depth of Field`, `Shadow Grading`, `3D Look LUT`, `Planar Reflection`) with colored semantic icons.
  - Render `Assets` rows with colored semantic icons inside subtle icon wells and soft-tinted type chips (`Mesh`, `Material`, `Texture`, `Env`, `Scene`).

- **R3 — Modern ToggleSwitch CheckBox Style, RGB Transform Axis Badges & Compact Identity Card:**
  - Add a reusable `editor-switch` style in `EditorVisuals` targeting `CheckBox` with a modern pill sliding ToggleSwitch `ControlTemplate` (track + thumb + accent fill when checked), applied to all boolean scene/rendering toggles (`SSAO`, `SSGI`, `TAA`, `Depth of Field`, `Shadow Grade`, `Planar Reflection`, `Cast Local Shadow`). Keeping the CLR type as `CheckBox` preserves `OfType<CheckBox>()` accessibility and test contracts.
  - Render `Transform` (`Position`, `Rotation`, `Scale`) `X / Y / Z` cells with colored `AxisX` (red) / `AxisY` (green) / `AxisZ` (blue) left pill tags supporting existing pointer drag-scrubbing and monospace right-aligned values.
  - Compact the selected-node Inspector header into a single Node Identity Card: semantic type badge, editable node name field, quick icon actions (`Focus`, `Duplicate`, `Copy GUID`, `Delete`), and compact hierarchy-path + component-count subtitle.

- **R4 — Direct Workflow Surfaces (Rendering Entry, Hierarchy Inline Actions, Modal Scene File Dialog, Clear Apply/Save State, Batch Auto-Commit):**
  - **Explicit Rendering Entry:** Upgrade `_postProcessingMode` from a 28×28 unlabeled lightbulb button to a prominent pill toggle button with `Sparkles` icon + `"Rendering"` label (collapsing cleanly to icon-only only when right-pane width `< 330px`), keeping `AutomationProperties.Name == "Post Processing"` when closed and existing `Inspector`-tab visibility rules so `PostProcessingPanelTests` and `VisualRedesignTests` remain green.
  - **Hierarchy Inline Hover Actions:** Add trailing inline icon buttons on each Hierarchy row (`Eye`/`EyeOff` visibility toggle and `Focus` button), visible on row hover, selection, or whenever the node is hidden, invoking the existing visibility and `NavigateViewport` flows directly without opening the overflow drawer.
  - **Centered Modal Card for `New Scene` & `Save As…`:** Host `_newSceneName` / `_newScene` and `_saveAsName` / `_saveAs` in a clean centered overlay dialog inside `MainWindow` (with Escape/backdrop dismiss and clear header) triggered by `File -> New scene` and `File -> Save As…`, eliminating Hierarchy vertical squeeze while keeping `Field<TextBox>("_newSceneName")` / `Field<TextBox>("_saveAsName")` focusable and testable in place.
  - **Clear Apply & Save State Distinction:** Highlight `_retryApply` with `.editor-primary` when unapplied authoring edits exist (neutral when runtime is in sync) and display an amber unsaved-changes dot badge on `_save` alongside the title-bar dirty dot.
  - **Clean Multi-Select Batch Inspector:** Commit multi-selection property edits automatically on Enter or focus loss and replace verbose per-row `"Set"` text buttons with compact subtle confirm icons (keeping accessible `AutomationProperties.Name == "Set " + path` for keyboard/test parity).

- **R5 — Architecture Guard & Zero-Regression Verification:**
  - Keep `Atlantis.Editor.Model` strictly Avalonia-free and every `MainWindow*.cs` / `Panes/*.cs` file `<= 1,500` lines (enforced by `EditorArchitectureGuardTests`).
  - Keep all `editor_app` CTest targets and live Avalonia UI suites passing 100%, plus add focused unit/UI checks covering the new typography, `editor-switch` template, menu shortcut layout, inline Hierarchy row icons, explicit `Rendering` pill toggle, and modal `New Scene` / `Save As` presentation.

### Non-functional

- **Performance:** Pure Avalonia styling/layout updates; zero per-frame allocation increase during gizmo drag or viewport orbit, zero native Runtime overhead.
- **Maintainability:** New icon definitions, typography constants, switch template, and menu item builders live in dedicated helpers (`EditorVisuals.cs` + a focused `EditorVisuals.Icons.cs` or `EditorThemeHelpers.cs` partial if `EditorVisuals.cs` approaches 1,200 lines) so no single file becomes monolithic.
- **Portability:** Windows primary target (Atlantis Editor App is Windows-only); font fallbacks degrade gracefully (`Segoe UI Variable Text -> Segoe UI -> Microsoft YaHei UI -> $Default`).

## Proposed Design

1. **Modular Visual Primitives (`EditorVisuals.cs` + `EditorVisuals.Icons.cs`):**
   - Split SVG path constants and icon/switch/chip factories into `EditorVisuals.Icons.cs` (partial `EditorVisuals`) to keep `EditorVisuals.cs` clean and well below 1,000 lines.
   - Define `EditorVisuals.UiFont`, `EditorVisuals.MonoFont`, `EditorVisuals.SwitchTemplate()` (pure code-built `FuncControlTemplate<CheckBox>` for `editor-switch`), `EditorVisuals.MenuRow(icon, label, shortcut)`, `EditorVisuals.ComponentHeader(icon, tint, title, trailing)`, and `EditorVisuals.AssetTypeChip(type)`.
2. **Workflow Surface Wiring (`MainWindow.*.cs`):**
   - `MainWindow.Menus.cs`: update `AddMenuAction` to take optional `icon` and `shortcut` strings and render a 3-column grid (`18px icon | * label | Auto monospace shortcut`). Wire `File -> New scene` / `Save As…` to open the centered modal overlay hosting `_newSceneName` / `_saveAsName`.
   - `MainWindow.Hierarchy.cs`: add trailing `Eye`/`EyeOff` and `Focus` buttons to `BuildHierarchyRow`, styled with `hierarchy-inline-action` opacity transitions on `:pointerover` / `:selected` / hidden state.
   - `MainWindow.Inspector.cs` & `MainWindow.PostProcessing.cs`: widen labels to `104px`, apply `editor-switch` to boolean `CheckBox` controls, apply `MonoFont` and colored `X`/`Y`/`Z` axis pills to `Transform`, compact the selected-node identity card, and upgrade `_postProcessingMode` to the `Sparkles` + `"Rendering"` pill toggle.
   - `MainWindow.Viewport.cs` & `MainWindow.cs`: add amber unsaved dot badge on `_save`, keep `_retryApply` primary-blue when unapplied changes exist, and mount the lightweight centered modal overlay host in `BuildWorkspace()`'s root `Grid`.

## Architectural Impact

Yes — establishes the Editor App's reusable visual language primitives (typography scale, `CheckBox`-backed ToggleSwitch template, icon+shortcut menu chrome) and direct workflow surface conventions (modal scene-file overlay, inline Hierarchy row actions, explicit `Rendering` pill toggle) while preserving all Spec 0199 module boundaries and UI automation contracts. Recorded in [ADR 0242](../adr/0242-editor-ui-visual-language-and-direct-workflow-surfaces.md) (`Proposed`).

## Alternatives Considered

1. **Switch boolean toggles from `CheckBox` to Avalonia `ToggleSwitch`:** Rejected because `PostProcessingPanelTests` and existing automation locate boolean toggles via `OfType<CheckBox>()`. Styling `CheckBox` via `ControlTemplate` delivers the identical modern ToggleSwitch look and interaction with zero breaking test/automation churn.
2. **Add a 4th `WorkspaceTab.Rendering` enum member:** Rejected because `WorkspaceTab` is persisted to user `workspace_layout.json` files and asserted by `WorkspaceLayoutTests` and `VisualRedesignTests` (`_postProcessingMode` hides outside `Inspector` tab). Upgrading `_postProcessingMode` into a prominent `Sparkles + "Rendering"` pill toggle gives immediate discoverability while remaining 100% backwards-compatible.
3. **Introduce external icon-font packages (NuGet):** Rejected to avoid adding a new managed dependency; inline SVG `PathIcon` geometry cached in `EditorVisuals` is crisp at every DPI, zero-dependency, and already used across the Editor App.

## Open Questions

None — interactive HTML mockup (`editor_ui_polish_v2_mockup.html`) was reviewed and approved by the maintainer on 2026-12-16 prior to drafting this spec.
