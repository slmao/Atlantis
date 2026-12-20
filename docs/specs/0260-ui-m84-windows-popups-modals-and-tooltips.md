# Spec 0260: UI-M8.4 Window, Popup, Modal & Tooltip Layering, Occlusion & Focus Scoping

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0260](../plans/0260-ui-m84-windows-popups-modals-and-tooltips.md)
- **Approval:** slmao, 2026-12-21 (joint Spec 0260 + ADR 0297 + Plan 0260 sign-off)
- **Related ADR(s):** [ADR 0297](../adr/0297-ui-m84-overlay-layer-stack-focus-trapping-and-tooltip-passthrough.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI (`atlantis.ui/1`, zero C++/shader/C ABI/NuGet changes, closed 9-tool `ui.*` MCP tier unchanged) with **M8.4 Overlay Widgets & Focus Scoping**: four new core widgets (`Window`, `Popup`, `Modal`, `Tooltip`, expanding the catalog from 13 to 17), a deterministic zero-allocation z-layer & open-sequence stack shared across painting and hit-testing, opaque modal scrim blocking & local window/popup occlusion, unconditional click-through `Tooltip` rendering, nested focus-scope trapping (`Tab`/`Shift+Tab`/directional/Escape), and leak-free capture cleanup & focus restoration across rapid open/close and nested overlays.

## Motivation / Problem Statement

After M8.3 (`PR #669`), Atlantis supports inventory controls, responsive layout, and stateful components, but lacks dedicated overlay primitives (`Window`, `Popup`, `Modal`, `Tooltip`). `zIndex` is declared in schema without affecting paint or hit order; `UiInputRouter` has only a minimal `PushModal`/`PopModal` hook with no backdrop scrim, no popup outside-click dismissal, no `Shift+Tab`, no anchored positioning, no clip escape, and no guarantee that rapid toggles or nested popups purge lingering hover/press/touch captures. Per Blueprint Chapter 21 (M8.4), opening a confirmation dialog from an item detail window must block background interaction, restore focus to the originating item on cancel, leave zero lingering focus/captures under rapid or nested toggles, and keep tooltips strictly click-through.

## Goals

- Add `Window`, `Popup`, `Modal`, and `Tooltip` to `UiWidgetCatalog` (`atlantis.ui/1`) with unified schema, bindings, events (`open`/`close`/`cancel`), layout, and runtime visuals.
- Enforce deterministic paint & hit ordering across five semantic layers (`base` < `window` < `popup` < `modal` < `tooltip`, with open `Dropdown`s above `modal` and below `tooltip`) plus `zIndex` and open sequence at `0 B/frame`.
- Guarantee full background blocking under active `Modal` scrims, local body occlusion under `Window`/`Popup`, and unconditional click-through on `Tooltip` subtrees (never swallowing clicks, hover, wheel, touches, or focus).
- Support nested overlay stacks with focus-scope trapping, Escape/outside/close-button dismissal, immediate hover/press/dropdown/touch capture purge on transitions, and exact post-close focus restoration (including virtualized item keys and safe fallback).
- Surface all 4 widgets identically in the Editor (palette, theme accents, Inspector, canvas layer hit-test) and closed 9-tool MCP (`ui.describe`, `ui.query_layout`), verified 3 ways on a saveable M8.4 sample.

## Non-Goals

- Keyframe timeline transitions (`M8.5`), drag-and-drop/multi-select/gamepad navigation (`M8.6`), OS native multi-window docking, or draggable floating window repositioning during gameplay.

## Requirements

### Functional

- **R1 (4 Core Overlay Widgets, Bindings & Validation):**
  - Register `Window`, `Popup`, `Modal`, and `Tooltip` in `UiWidgetCatalog.Default` (17 widgets total):
    - `Window` (`AllowsChildren: true`, default `layer: "window"`): `open`, `title`, `titleKey`, `font`, `fontSize`, `titleColor`, `headerColor`, `headerHeight`, `closable`, `padding`, `layer`, `focusScope`, `blockBehind`; events `open`/`close`/`cancel`/`focus`/`blur`/`click`.
    - `Popup` (`AllowsChildren: true`, default `layer: "popup"`): `open`, `layer`, `placement` (`manual`/`top`/`bottom`/`left`/`right`/`topStart`/`topEnd`/`bottomStart`/`bottomEnd`/`center`), `anchorTarget`, `offset`, `dismissOnOutsideClick`, `dismissOnEscape`, `trapFocus`, `padding`; events `open`/`close`/`cancel`/`click`.
    - `Modal` (`AllowsChildren: true`, default `layer: "modal"`): `open`, `title`, `titleKey`, `font`, `fontSize`, `titleColor`, `headerColor`, `headerHeight`, `closable`, `layer`, `backdropColor`, `dismissOnBackdrop`, `dismissOnEscape`, `trapFocus`, `padding`; events `open`/`close`/`cancel`/`click`.
    - `Tooltip` (`AllowsChildren: true`, default `layer: "tooltip"`): `open`, `text`, `textKey`, `font`, `fontSize`, `textColor`, `wrap`, `align`, `lineHeight`, `layer`, `placement`, `anchorTarget`, `offset`, `padding`; events empty.
  - Extend `UiBindableProperties`, `UiBindingEvaluator`, `UiControllerDefinition`, and `UiDocumentValidator` to support binding/driving `open` (`Bool`), `title` (`Text`), `Tooltip.text` (`Text`), and `open`/`close`/`cancel` events, plus static localization of `titleKey` and diagnostic warnings for `Tooltip` `interactable`/`focusable` or missing `anchorTarget`.
  - Extend `UiLockSet` (`UiLocksAndScope.cs`) with overlay position/content/style properties so Editor/AI locks protect overlay placement, titles, and scrims.
- **R2 (Deterministic Z-Layer Ordering, Anchored Placement & Clip-Escape Rendering):**
  - Compute per-node `EffectiveLayer` (`UiOverlayLayer`: `Base=0`, `Window=1`, `Popup=2`, `Modal=3`, `Tooltip=4`), `EffectiveZIndex`, `IsOpen`, `IsTooltipSubtree`, and `OpenSequence`.
  - Arrange `Window`/`Modal` children below `headerHeight` + `padding`; resolve `anchorTarget` + `placement` + `offset` for `Popup`/`Tooltip` clamped inside canvas bounds; overlay roots escape parent `clipContent` to full viewport clip.
  - Paint overlays in `UiBatchBuilder` in exact `(EffectiveLayer, zIndex, OpenSequence, TreeOrder)` order at `0 B/frame`: `Window`/`Modal` headers & close affordance, full-viewport `Modal` backdrop scrim behind each open modal, open `Dropdown`s above `Modal`, and `Tooltip`s strictly topmost.
- **R3 (Hit Occlusion, Scrim Blocking & Tooltip Click-Through):**
  - `Tooltip` and all descendants unconditionally enforce `IsInteractable = false`, `IsFocusable = false`, and are skipped by hit-testing, wheel scroll targeting, touch routing, and `HitTestInteractive` — tooltips never swallow clicks or occlude locked controls.
  - Active `Modal` scrim blocks all background hover, mouse clicks, wheel scroll, touches, and keyboard navigation behind the topmost open modal (`ConsumedPointer = true`); clicking the scrim closes the modal only when `dismissOnBackdrop == true`.
  - Open `Window` (`blockBehind == true`) and `Popup` occlude hits behind their own bounds; clicking outside an open `Popup` with `dismissOnOutsideClick == true` closes it and consumes the dismiss click.
- **R4 (Nested Overlay Stack, Focus Scope Trapping & Zero-Leak Restoration):**
  - Add runtime overlay APIs on `UiInstance` (`OpenOverlay`, `CloseOverlay`, `CloseTopOverlay`, `IsOverlayOpen`, `ActiveOverlayStack`, `ActiveFocusScopeRootId`, `ShowTooltip`, `HideTooltip`) unified with declarative `open` bindings/controllers and backward-compatible `PushModal`/`PopModal`.
  - Add `bool ShiftPressed = false` to `UiNavKeys` for `Shift+Tab` reverse traversal strictly within the active trapping focus scope.
  - Opening or closing any trapping overlay purges stale hover, pressed, open-dropdown, and touch/scroll captures immediately, handles nested/out-of-order closes cleanly (evicting closed descendants), emits `"open"`/`"cancel"`/`"close"` once per transition, and restores focus to the exact originating node (or virtualized item key) with safe fallback if unavailable.
- **R5 (Shared Editor/MCP Surface & 3-Way Parity Sample):**
  - **Editor:** Add `Window`/`Popup`/`Modal`/`Tooltip` to `UiHierarchyPalettePanel`, `UiEditorTheme`, `UiEditorWorkspaceModel.DefaultInsertProps`, layer-aware `HitTestEditable`, and `UiInspectorPanel` property groups.
  - **MCP (closed 9-tool tier unchanged):** Project all 17 widgets + `overlayLayers` in `ui.describe`; add additive `layer`/`isOpen`/`blocksBehind`/`clickThrough` per node and `activeOverlayStack`/`activeFocusScope` per viewport in `ui.query_layout`.
  - **Sample (`m84_overlays/item_detail_modal_m84.ui.json`):** Item list + Item Detail `Window` + action `Popup` + Confirm Destroy `Modal` + nested `Modal` + `Tooltip` over clickable items, verified across manual Editor authoring, independent AI MCP authoring, human handoff, rapid open/close stress, Release `0 B/frame`, live Vulkan (`VVL=0`), and Avalonia `--ui-smoke`.

### Non-functional

- **Performance:** Steady-state `UiInstance.BuildBatches()` with open `Window`/`Popup`/`Modal`/`Tooltip` overlays stays `0 B/frame` in Release.
- **Compatibility:** Existing M1–M8.3 screens and legacy `PushModal`/`PopModal` tests remain fully compatible.
- **Portability:** Pure managed C#/.NET 10, zero NuGet additions, zero C++/shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Schema, Validation & Bindings (`Atlantis.Ui.Core`):** Register `Window`/`Popup`/`Modal`/`Tooltip` in `UiWidgetCatalog.cs`; extend `UiBindableProperties.cs`, `UiBindingEvaluator.cs`, `UiControllerDefinition.cs`, and `UiDocumentValidator.cs`.
2. **Core Layout, Layer Stack, Input & Batching (`Atlantis.Ui.Core`):** Add `UiOverlayLayer` & overlay state fields on `UiRuntimeNode` (`UiLayoutEngine.cs`); compute anchored placement, header content insets, and clip-escape in `UiLayoutEngine.cs`; share deterministic layer/zIndex ordering across `UiBatchBuilder.cs`, `UiInputRouter.cs`, and `UiInstance.cs` with unified nested overlay stack, focus trapping/restoration, and zero-leak capture purge.
3. **Authoring, Editor & MCP (`Atlantis.Ui.Authoring`, `Atlantis.Editor.Model`, `Atlantis.Editor`):** Update `UiLocksAndScope.cs`, `UiAuthoringServer.cs`, `UiPreviewDiffEngine.cs`, `UiAuthoringProtocol.cs`, `UiEditorWorkspaceModel.cs`, `UiHierarchyPalettePanel.cs`, `UiEditorTheme.cs`, and `UiInspectorPanel.cs`.

## Architectural Impact

Yes — adds 4 core overlay widgets (`Window`, `Popup`, `Modal`, `Tooltip`), a unified 5-tier z-layer paint/hit ordering model, unified nested overlay/focus-scope stack with click-through `Tooltip` invariant, and additive `ui.describe`/`ui.query_layout` overlay metadata. Recorded in [ADR 0297](../adr/0297-ui-m84-overlay-layer-stack-focus-trapping-and-tooltip-passthrough.md). Zero C++/shader/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Tree-order-only overlays requiring modals to be authored as root's last children:** Rejected — breaks modular authoring (e.g., an item detail panel owning its confirm modal or tooltip) and exposes overlays to parent `clipContent`. A deterministic 5-tier layer stack + clip-escape keeps tree structure clean and paint/hit order exact.
- **Separate overlay manager outside `UiDocument`:** Rejected — prevents Designer and AI from authoring, previewing, locking, diffing, and saving modals/popups/tooltips through the same single-writer document schema.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM84OverlaysAndFocusTests.cs` covering Item Detail `Window` → Confirm `Modal` background blocking (mouse/hover/wheel/touch/keyboard) & focus return to exact originating item on Cancel/Escape; nested `Window` → `Popup` → `Modal` → nested `Modal` and out-of-order close restoration; 50x rapid open/close toggle & mid-press/mid-touch open stress proving zero lingering focus/hover/press/touch captures; `Tooltip` click-through over clickable buttons & anchored clamping; `zIndex`/layer ordering; `T01` round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** Palette/Inspector/default-insert & Playtest modal blocking + tooltip click-through in Editor; MCP `ui.describe` (17 widgets, `overlayLayers`), `ui.query_layout` (`activeOverlayStack`, `activeFocusScope`, `clickThrough`), independent AI authoring of `Window`/`Popup`/`Modal`/`Tooltip`, locked-button occlusion parity (Modal blocks, Tooltip passes through), and human handoff.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state on `item_detail_modal_m84.ui.json`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke` (`exit=0`), and full regression suite + `--gate --applies`.

## Risks & Open Questions

- **Backward compatibility of `PushModal` with non-`Modal` nodes:** Existing `LayoutCjkInputTests.cs` calls `PushModal("modal_panel")` on a regular `Panel`; the unified overlay stack must continue supporting explicit `PushModal`/`PopModal` on any node ID alongside declarative `Modal`/`Popup` widgets.

## Out of Scope / Future Work

M8.5 animation timelines & transition interrupts, M8.6 drag-and-drop/multi-select/gamepad, and M9 full RPG Inventory playable sample.
