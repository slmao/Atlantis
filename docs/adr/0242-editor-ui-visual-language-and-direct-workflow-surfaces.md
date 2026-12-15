# ADR 0242 — Editor UI Visual Language and Direct Workflow Surfaces

- **Status:** Proposed
- **Date:** 2026-12-16
- **Related Spec(s):** [Spec 0201](../specs/0201-editor-ui-polish-v2-and-workflow-simplification.md)
- **Related ADR(s):** [ADR 0137](0137-csharp-model-port-held-by-vectors.md), [ADR 0240](0240-editor-operation-coordinator-and-shell-decomposition.md)

## Context

`Atlantis.Editor` already runs on a modular shell (`EditorOperationCoordinator`, 6 `Panes/*Control`, `Session/*` per [ADR 0240](0240-editor-operation-coordinator-and-shell-decomposition.md)) and is guarded by extensive headless and live Avalonia UI test suites (`PostProcessingPanelTests`, `VisualRedesignTests`, `MainWindowMenuTests`, `InspectorTests`, `EditorArchitectureGuardTests`). Upgrading the Editor App's typography, iconography, toggle controls, and high-frequency workflows must avoid adding third-party NuGet dependencies, widening module boundaries, or silently breaking UI automation contracts and persisted `workspace_layout.json` schemas.

## Decision

- **D1 — Zero-Dependency Visual Primitives & Split `EditorVisuals` Partial:**
  - Standardize the Editor App on Windows-native system font stacks (`Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, $Default` for prose; `Cascadia Mono, Consolas, $Default` for numeric fields, GUIDs, telemetry, and shortcut badges) and cached inline SVG `PathIcon` geometries in `EditorVisuals` (split into `EditorVisuals.cs` + `EditorVisuals.Icons.cs` so files stay concise and well under 1,500 lines). Add zero new NuGet packages.

- **D2 — `CheckBox`-Backed ToggleSwitch ControlTemplate:**
  - Render modern pill toggle switches via an `editor-switch` Avalonia `ControlTemplate` applied to `CheckBox` rather than replacing controls with `Avalonia.Controls.ToggleSwitch`. This achieves identical visual clarity and click/keyboard semantics while preserving `OfType<CheckBox>()` test and accessibility selectors across the Inspector and Rendering & Post Processing panels.

- **D3 — Direct Workflow Surfaces Preserving Existing Control & Persistence Contracts:**
  - **Explicit Rendering Toggle:** Keep `_postProcessingMode` as the Inspector-tab mode toggle (and keep persisted `WorkspaceTab` values `Inspector | Assets | SavedScenes` unchanged) while upgrading its chrome to a prominent `Sparkles + "Rendering"` pill button (`AutomationProperties.Name == "Post Processing"` when closed).
  - **Centered Modal Overlay for Scene Files:** Host the existing `_newSceneName` / `_newScene` and `_saveAsName` / `_saveAs` controls inside a centered in-window overlay dialog launched by `File -> New scene` / `Save As…`, removing Hierarchy vertical squeeze while keeping direct focus and field-reflection compatibility.
  - **Inline Hierarchy Row Actions:** Place hover/selection/hidden-persistent `Eye` (visibility) and `Focus` icon buttons directly on Hierarchy rows, wired to existing visibility and camera-focus paths without widening `Atlantis.Editor.Model` or touching native Runtime protocols.

- **D4 — Presentation-Only Boundary:**
  - All changes stay inside `src/editor_app/Atlantis.Editor/` (and `src/editor_app/tests/Atlantis.Editor.Tests/`). `Atlantis.Editor.Model` remains strictly Avalonia-free ([ADR 0137](0137-csharp-model-port-held-by-vectors.md), [ADR 0240](0240-editor-operation-coordinator-and-shell-decomposition.md) D4); zero changes to `Atlantis.Gameplay`, `atlantis.remote/1`, or native C++ targets.

## Consequences

- **Positive:**
  - Immediate visual crispness (tabular monospace numbers, 104px non-truncating Inspector labels, unified 14px icons, RGB scrubbable Transform axes, ToggleSwitch clarity) and significantly shorter click paths for Rendering settings, node visibility/focus, and scene creation.
  - Zero NuGet churn, zero wire-protocol or `workspace_layout.json` migration, and 100% compatibility with existing live Avalonia UI test suites.
- **Trade-offs / Risks:**
  - Styling `CheckBox` via a code-constructed `FuncControlTemplate<CheckBox>` requires explicit `:checked`, `:pointerover`, `:focus-visible`, and `:disabled` visual states; mitigated by focused style/UI tests in `Atlantis.Editor.Tests`.
  - Adding inline hover buttons to Hierarchy rows increases visual children per row slightly; mitigated by keeping `VirtualizingStackPanel` row recycling intact and sharing cached `Geometry` instances from `EditorVisuals`.

## Alternatives Considered

- Replacing `CheckBox` with `Avalonia.Controls.ToggleSwitch`: rejected due to unnecessary test-selector churn across `PostProcessingPanelTests`.
- Adding a 4th persisted `WorkspaceTab.Rendering` enum value: rejected to keep `workspace_layout.json` backward-compatible and avoid duplicating Inspector tab state.
- Bundling an icon font NuGet package: rejected to keep the Editor App dependency-free and crisp at arbitrary Windows DPI scaling.
