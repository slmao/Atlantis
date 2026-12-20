# Plan 0260: UI-M8.4 Window, Popup, Modal & Tooltip Layering, Occlusion & Focus Scoping

- **Spec:** [Spec 0260](../specs/0260-ui-m84-windows-popups-modals-and-tooltips.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0260, ADR 0297, and Plan 0260 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement `Window`, `Popup`, `Modal`, and `Tooltip` core widgets, deterministic 5-tier z-layer paint/hit ordering (`0 B/frame`), modal scrim blocking & tooltip click-through, unified nested overlay/focus-scope stack with leak-free capture cleanup and focus restoration, shared Editor/MCP projection (closed 9-tool tier unchanged), and 3-way verified M8.4 sample tests on branch `feat/0260-ui-m84-windows-popups-modals-and-tooltips` with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Core Overlay Schema, Bindings, Controllers & Validation (`Atlantis.Ui.Core`):**
   - Register `Window`, `Popup`, `Modal`, and `Tooltip` in `UiWidgetCatalog.cs` (17 widgets total) with full property/enum/event schemas (R1).
   - Extend `UiBindableProperties.cs`, `UiBindingEvaluator.cs`, `UiControllerDefinition.cs`, and `UiDocumentValidator.cs` for `open` (`Bool`), `title`/`Tooltip.text` (`Text`), `titleKey` localization, `open`/`close`/`cancel` events, and `Tooltip`/`anchorTarget` diagnostics (R1).
2. **Core Layout, Z-Layer Ordering, Batching & Unified Focus/Overlay Stack (`Atlantis.Ui.Core`):**
   - Add `UiOverlayLayer` and overlay state fields on `UiRuntimeNode` in `UiLayoutEngine.cs`; implement `Window`/`Modal` header content insets, clip-escape for overlay roots, anchored `Popup`/`Tooltip` placement + viewport clamping, and unconditional `Tooltip` subtree non-interactivity (R2, R3).
   - Upgrade `UiBatchBuilder.cs` to sort overlay roots by `(EffectiveLayer, EffectiveZIndex, OpenSequence, TreeOrder)` via reusable scratch lists (`0 B/frame`), paint `Window`/`Modal` headers + close affordance, full-viewport `Modal` backdrop scrim, late `Dropdown` popups below `Tooltip`, and topmost `Tooltip`s (R2).
   - Upgrade `UiInputRouter.cs` and `UiInstance.cs` with unified nested overlay & focus-scope stack (`OpenOverlay`/`CloseOverlay`/`CloseTopOverlay`/`ShowTooltip`/`HideTooltip` + `open` binding sync + legacy `PushModal`/`PopModal`), `UiNavKeys.ShiftPressed`, full modal scrim blocking, local `Window`/`Popup` occlusion, `Popup` outside-click & Escape dismissal, `Window`/`Modal` close button handling, `Tooltip` click-through, immediate capture purge on transitions, and exact focus restoration with virtual `ItemKey` + fallback (R3, R4).
3. **Authoring, Editor & Shared MCP Surface (`Atlantis.Ui.Authoring`, `Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Update `UiLocksAndScope.cs` with overlay position/content/style properties; enrich `UiAuthoringServer.cs` (`overlayLayers`), `UiPreviewDiffEngine.cs`, and `UiAuthoringProtocol.cs` (`layer`, `isOpen`, `blocksBehind`, `clickThrough`, `activeOverlayStack`, `activeFocusScope`) (R1, R5).
   - Add `Window`/`Popup`/`Modal`/`Tooltip` to `UiHierarchyPalettePanel.cs`, `UiEditorTheme.cs`, `UiEditorWorkspaceModel.cs` (`DefaultInsertProps` + layer-aware `HitTestEditable`), and `UiInspectorPanel.cs` (R5).
4. **M8.4 Sample Fixture, 3-Way Parity Tests & Verification Gate:**
   - Add `Fixtures/m84_overlays/` (`ui_catalog.json`, `item_detail_modal_m84.ui.json`) and `UiM84OverlaysAndFocusTests.cs` covering all M8.4 exit criteria (R1–R5).
   - Add Editor & MCP M8.4 tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan M8.4 overlay verification (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke`, `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `UiWidgetCatalog.cs`, `UiDocumentValidator.cs`
  - `Bindings/UiBindableProperties.cs`, `Bindings/UiBindingEvaluator.cs`
  - `Controllers/UiControllerDefinition.cs`
  - `Layout/UiLayoutEngine.cs`
  - `Runtime/UiBatchBuilder.cs`, `Runtime/UiInputRouter.cs`, `Runtime/UiInstance.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiLocksAndScope.cs`, `UiAuthoringServer.cs`, `UiPreviewDiffEngine.cs`, `UiAuthoringProtocol.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`, `UiInspectorProjection.cs`
  - `Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`, `UiEditorTheme.cs`, `UiInspectorPanel.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM84OverlaysAndFocusTests.cs` (new), `Program.cs`, `Fixtures/m84_overlays/*` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0260-ui-m84-windows-popups-modals-and-tooltips.md`, `docs/adr/0297-ui-m84-overlay-layer-stack-focus-trapping-and-tooltip-passthrough.md`, `docs/plans/0260-ui-m84-windows-popups-modals-and-tooltips.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Core widget schemas, bindings, validation, layout, layer sorting, batching, and unified focus/overlay stack land first.
2. Authoring locks and `ui.describe`/`ui.query_layout` overlay projections land next.
3. Editor palette, theme, default props, Inspector groups, and layer-aware picking consume the finalized schema.
4. Sample fixture, unit/Editor/MCP tests, Release `0 B`, live Vulkan, and Avalonia smoke gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): Item Detail `Window` → Confirm `Modal` blocks background mouse/hover/wheel/touch/keyboard & restores focus to original item on Cancel/Escape; nested `Window`/`Popup`/`Modal` & out-of-order close restoration; 50x rapid toggle & mid-press/mid-touch open leaves zero lingering focus/hover/press/touch captures; `Tooltip` click-through over interactive buttons & viewport clamping; z-layer ordering & `T01` round-trip (`10/10` UI + rules CTests PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): Editor palette/Inspector/Playtest modal blocking & tooltip click-through; MCP `ui.describe` (17 widgets, `overlayLayers`) & `ui.query_layout` (`activeOverlayStack`, `activeFocusScope`, `clickThrough`), independent AI authoring, locked-button occlusion parity, human handoff, and closed 9-tool tier preserved (`5/5` non-bistro Editor CTests PASS, `4/4` MCP UI/mapping/policy CTests PASS).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state on `item_detail_modal_m84.ui.json` + existing samples (`0 B` over 1,000 forced rebuilds, `REL_EXIT=0`), live Vulkan `live-ui-batches` (`VVL=0`, `1.18s`), plus Avalonia `--ui-smoke` (`SMOKE_EXIT=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*`, `mcp: ui`, and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
