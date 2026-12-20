# Spec 0264: UI-M8.6 Drag-and-Drop, Multi-Select, Touch-Scroll Arbitration, Gamepad Navigation & Device Switching

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0264](../plans/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad.md)
- **Approval:** slmao, 2026-12-21 (joint Spec 0264 + ADR 0301 + Plan 0264 sign-off)
- **Related ADR(s):** [ADR 0301](../adr/0301-ui-m86-drag-drop-multiselect-touch-arbitration-and-gamepad-navigation.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI (`atlantis.ui/1`, zero C++/shader/C ABI/NuGet changes, closed 9-tool `ui.*` MCP tier unchanged) with **M8.6 Complex Input**: declarative drag-and-drop with business-key capture and anti-misdrop safety guards, single/multi-select with business-key persistence across filtering and virtualization, axis-aware touch-scroll vs tap vs drag arbitration, 2D spatial + explicit-link gamepad navigation, and deterministic `MouseKeyboard`/`Touch`/`Gamepad` device switching with live device recording.

## Motivation / Problem Statement

After M8.5 (`PR #673`), Atlantis UI supports core inventory/settings widgets, responsive layout, component parameters/upgrades, layered overlays/focus scopes, and keyframe transitions, but lacks the complex input flows needed for M9's RPG Inventory & Equipment screen: dragging an item from a virtualized bag into an equipment slot without mis-drops on invalid targets/cancellations/data replacement/window blur, multi-selecting items by business key, arbitrating touch scroll vs drag inside scrollable lists/grids, navigating 2D grids with a gamepad, and completing identical actions across mouse+keyboard, touch, and gamepad.

## Goals

- Add opt-in drag-and-drop schema (`draggable`, `dragPayloadType`, `dropAcceptTypes`, `dragThreshold`, `dragPreviewNode`, events `dragStart`/`dragCancel`/`drop`) and a zero-alloc drag state machine guaranteeing **exactly one** `drop` action on a valid target and **zero** mis-drops on invalid targets, cancellation, mid-drag data replacement, or window focus loss.
- Add `selectionMode` (`single`/`multiple`/`none`) on `List`/`Grid` with `Ctrl`/toggle and `Shift`/range selection persisted strictly by business `ItemKey` across filtering, scrolling, and breakpoint reflows.
- Add deterministic axis-aware touch-scroll vs tap vs drag arbitration (`touchScrollArbitration`: `auto`/`scrollFirst`/`dragFirst`) per `TouchId` with multi-touch isolation.
- Add 2D spatial + explicit-link (`navUp`/`navDown`/`navLeft`/`navRight`) gamepad/keyboard navigation, `UiGamepadState` input snapshot support, gamepad pick-and-drop parity, and `ActiveInputDevice`/`LastInputDeviceName` tracking (`MouseKeyboard` / `Touch` / `Gamepad`).
- Keep Editor Inspector, `UiAuthoringServer` (`ui.describe`), and MCP (`ui.preview_diff`/`ui.commit`) projected from the same `UiWidgetCatalog` schema (9-tool tier unchanged), verified with a saveable 3-way M8.6 sample.

## Non-Goals

- Native OS gamepad driver polling or C ABI changes (managed `UiGamepadState` / `UiInputSnapshot` / `UiInputAdapter` is pure C#; native XInput/Android GameController host wiring belongs to a separate platform Spec).
- Android physical-device capture (recorded explicitly as hardware-pending while deterministic Windows/headless touch, gamepad, mouse+keyboard replays and live Vulkan verification run in CI/local gates).
- Full M9 RPG Inventory & Equipment project assembly (follows immediately after M8.6 merges).

## Requirements

### Functional

- **R1 (Drag-and-Drop Schema, Business-Key Capture & Anti-Misdrop Safety):**
  - Add base widget properties `draggable` (`Bool`, default `false`), `dragPayloadType` (`String`, default `""`), `dropAcceptTypes` (`StringList`, default `[]`), `dragThreshold` (`Double`, default `8`, min `0`), and `dragPreviewNode` (`String`, default `""`) plus events `dragStart`, `dragCancel`, `drop` on `UiWidgetCatalog` and `UiDocumentValidator` (checking `dragPreviewNode` target existence and action ports when catalog attached).
  - Track active drag state in a zero-alloc value struct (`UiDragState`: `IsActive`, `SourceNodeId`, `SourceContainerId`, `ItemKey`, `PayloadType`, `InputDevice`, `HoverDropTargetId`, `IsHoverTargetValid`, `DraggedItemCount`, screen coords).
  - Dropping onto a valid, visible, enabled target inside the active focus/modal scope whose `dropAcceptTypes` matches `PayloadType` (or `"*"`) emits **exactly one** `UiActionEvent` for `"drop"` carrying the primary business `ItemKey` and payload summary.
  - Dropping on an invalid target (incompatible type, empty space, disabled, behind modal, or self), cancelling (`Escape`/right-click/Gamepad `East`/`TouchPhase.Cancelled`), mid-drag business-key removal or data replacement on the source collection/node, overlay transition, `WindowFocused = false`, or `Dispose()` cancels drag cleanly and emits **zero** `"drop"` actions.
  - Render a zero-alloc drop-target border accent and floating drag ghost in `UiBatchBuilder` (or reposition `dragPreviewNode` transiently without triggering hit-test interception or layout rebuilds).
- **R2 (Single-Select & Multi-Select with Business-Key Persistence):**
  - Add `selectionMode` (`"single"` default, `"multiple"`, `"none"`) on `List` and `Grid` and expose `SelectedItemKeys` / `SetSelectedKeys` on `UiVirtualGrid`, `UiRuntimeNode`, and `UiInstance` (preserving existing `SelectedItemKey` as primary/anchor key for 100% M8.1–M8.5 compatibility).
  - Support plain click/submit (single replace + anchor), `CtrlPressed` / `ToggleSelectPressed` (toggle item in/out of selection), and `ShiftPressed` (contiguous range selection from anchor to target skipping disabled items).
  - Preserve selected business keys across `SetItems` filtering/reordering, virtual scrolling, and responsive breakpoint rebuilds, automatically pruning keys no longer present in live items so removed items can never be dropped.
- **R3 (Touch-Scroll vs Tap vs Drag Arbitration):**
  - Add `touchScrollArbitration` (`"auto"` default, `"scrollFirst"`, `"dragFirst"`) on `ScrollView`, `List`, and `Grid`.
  - Track per-`TouchId` gesture state (`Undecided`, `Scrolling`, `Dragging`, `SliderDragging`, `Cancelled`) with screen-space start position, drag/slop threshold, and deterministic `DeltaTimeSeconds` hold accumulator.
  - Within slop, release on the same business key triggers a normal Tap. Past slop inside a scrollable container: in `auto`, movement along the scroll axis locks to `Scrolling` (cancelling press/drag with zero clicks/drops), while cross-axis pull (`|dx| > |dy| * 1.15` on vertical scroll) or hold `>= 0.30s` on a draggable item locks to `Dragging` (locking out scroll). Multi-touch slots remain strictly isolated per `TouchId`.
- **R4 (2D Spatial Gamepad Navigation & Input Device Switching):**
  - Add base navigation properties `navUp`, `navDown`, `navLeft`, `navRight` (`String`, default `""`) on `UiWidgetCatalog` and validate target IDs in `UiDocumentValidator` (warning on missing link targets).
  - Add `UiInputDeviceKind` (`MouseKeyboard`, `Touch`, `Gamepad`), `UiGamepadState` (stick axes, D-pad, South/East/West/North, LB/RB, optional `DeviceName`), and additive fields on `UiNavKeys` (`CtrlPressed`, `ToggleSelectPressed`, `DragTogglePressed`, `PagePrevPressed`, `PageNextPressed`, `FromGamepad`) and `UiInputSnapshot` (`RightDown`, `DeltaTimeSeconds`, `Gamepad`).
  - Resolve directional navigation inside the active focus scope in order: (1) explicit `nav*` target, (2) logical `UiVirtualGrid` cell movement (`±1` / `±columns`) with automatic scroll-into-view, falling through at container edges to container `nav*` or (3) 2D geometric half-plane scoring (`primaryDist + 2.5 * orthoDist`).
  - Support Gamepad/Keyboard pick-and-drop mode (`DragTogglePressed` / Gamepad `North` picks up focused draggable item, directional nav moves drop highlight, `Submit`/`South` commits single valid drop, `Cancel`/`East` cancels cleanly).
  - Track `ActiveInputDevice`, `LastInputDeviceName`, and `InputDeviceChanged` event on `UiInstance`/`UiInputRouter` (clearing mouse hover on Touch/Gamepad switch and ensuring visible focus on Gamepad switch), and extend `Atlantis.Engine.UiInputAdapter` to pass `Ctrl`/`Shift`/`RightDown` + optional `UiGamepadState` at `0 B/frame`.
- **R5 (Shared Editor/MCP Schema & 3-Way M8.6 Sample):**
  - Project all M8.6 widget properties/events and `selectionModes`, `touchScrollArbitrationModes`, `inputDevices` through `UiAuthoringServer.HandleDescribe` (9-tool MCP tier unchanged) and group them in `UiInspectorPanel` (`Interaction & Navigation` card) plus `UiEditorWorkspaceModel.ActiveInputDevice` preview helper.
  - Add saveable `Fixtures/m86_complex_input/` (`ui_catalog.json`, `complex_input_m86.ui.json`) verified across manual Editor authoring, independent AI MCP authoring + locked-slot protection, human handoff on the same slot, save/reopen, identical equip transfer via MouseKeyboard/Touch/Gamepad (recording `LastInputDeviceName`), Release `0 B/frame`, live Vulkan (`VVL=0`), and Avalonia `--ui-smoke`.

### Non-functional

- **Performance:** Steady-state `UiInstance.ProcessInput` + `BuildBatches` during active drag, multi-select, touch scrolling, and gamepad navigation stays `0 B/frame` in Release.
- **Compatibility:** Existing M1–M8.5 documents, `UiInputSnapshot`/`UiNavKeys` call sites, and single-select `UiActionEvent` payloads remain 100% compatible.
- **Portability:** Pure managed C#/.NET 10, zero NuGet additions, zero C++/shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Schema & Validation (`Atlantis.Ui.Core`):** Extend `UiWidgetCatalog.cs`, `UiDocumentValidator.cs`, and `UiLayoutEngine.cs` (`UiRuntimeNode` drag/multi-select state).
2. **Core Multi-Select, Drag-Drop, Touch Arbitration & Gamepad Routing (`Atlantis.Ui.Core`):** Extend `UiVirtualGrid.cs`, `UiInputRouter.cs`, `UiInstance.cs`, and `UiBatchBuilder.cs`.
3. **Engine Input Adapter (`Atlantis.Engine`):** Extend `UiRuntimeHost.cs` (`UiInputAdapter.Capture` with `Ctrl`/`Shift`/`RightDown` + optional `UiGamepadState` & `deltaTimeSeconds`).
4. **Authoring & Editor (`Atlantis.Ui.Authoring`, `Atlantis.Editor.Model`, `Atlantis.Editor`):** Extend `UiAuthoringServer.cs` (`HandleDescribe`), `UiEditorWorkspaceModel.cs`, and `UiInspectorPanel.cs`.

## Architectural Impact

Yes — extends `atlantis.ui/1` widget schemas with declarative drag/drop, multi-select, touch-scroll arbitration, and 2D navigation properties/events, introduces a zero-alloc drag/touch-arbitration/device-switching state machine in `UiInputRouter`, and adds `UiGamepadState` + business-key multi-select persistence in `UiVirtualGrid`/`UiInstance`. Recorded in [ADR 0301](../adr/0301-ui-m86-drag-drop-multiselect-touch-arbitration-and-gamepad-navigation.md). Zero C++/shader/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Separate pointer, touch, and gamepad drag code paths:** Rejected — duplicates anti-misdrop checks and risks divergent behavior; one shared `UiDragState` commit/cancel gate enforces identical safety invariants across all 3 input devices.
- **Add new C ABI gamepad functions in M8.6:** Rejected — violates M8's zero-C-ABI boundary; keeping `UiGamepadState` as a pure managed input struct enables immediate 100% deterministic testing and leaves native controller polling cleanly decoupled.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM86ComplexInputTests.cs` covering valid single-request drop, invalid-target/cancel/data-replacement/window-blur zero-misdrop guards, single & multi-select (`Ctrl`/`Shift`/gamepad) business-key persistence across 1,000 filtered items, touch-scroll vs tap vs cross-axis/long-press drag arbitration & 2-finger isolation, 2D spatial + explicit `nav*` gamepad navigation, identical equip transfer across MouseKeyboard/Touch/Gamepad recording `LastInputDeviceName`, and `T01` round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** Manual Editor drag/multi-select/nav editing + preview check, MCP `ui.describe` M8.6 schema projection & 9-tool tier guard, AI authoring drop/nav props + locked-slot refusal, human handoff on same slot, save/reopen runtime parity.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state over 600 frames of drag movement + gamepad nav + `BuildBatches`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke` (`exit=0`), and full regression CTest suite + `--gate --applies`.

## Risks & Open Questions

- **Android physical touch/resume evidence:** Per Blueprint Ch. 21, host Windows verification covers deterministic touch/gamepad/mouse+keyboard replays and live Vulkan rendering; real Android device touch/resume remains explicitly tracked as hardware-gated verification for M9/Android validation.

## Out of Scope / Future Work

M9 official RPG Inventory & Equipment playable sample (combining M8.1–M8.6 end-to-end with standalone publish) and native host gamepad driver polling.
