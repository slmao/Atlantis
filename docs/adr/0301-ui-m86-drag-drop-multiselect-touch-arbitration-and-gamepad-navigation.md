# ADR 0301: UI-M8.6 Drag-and-Drop Safety, Business-Key Multi-Select, Touch-Scroll Arbitration, and Gamepad Navigation

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0264 + ADR 0301 + Plan 0264 sign-off)
- **Related Spec:** [Spec 0264](../specs/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad.md)

## Context

Complex game UI screens (such as RPG inventory & equipment) require drag-and-drop between virtualized grids and drop slots, multi-selection that survives list filtering and scrolling, touch scrolling that never triggers accidental taps or drops, 2D gamepad focus navigation, and seamless switching between mouse/keyboard, touch, and gamepad without leaking allocations or breaking existing M1–M8.5 contracts.

## Decision

1. **Unified single-commit drag-and-drop state machine with business-key verification:** Add declarative properties (`draggable`, `dragPayloadType`, `dropAcceptTypes`, `dragThreshold`, `dragPreviewNode`) and events (`dragStart`, `dragCancel`, `drop`) on `UiWidgetCatalog`, backed by one zero-alloc `UiDragState` in `UiInputRouter` shared across Mouse, Touch, and Gamepad pick-and-drop. Every drop validates live target eligibility, active modal/focus scope, and live source business `ItemKey` presence; invalid targets, cancellations, mid-drag data replacement, overlay transitions, and window focus loss immediately cancel drag with zero `drop` emissions.
2. **Business-key multi-select layered additively over `SelectedItemKey`:** Add `selectionMode` (`single`/`multiple`/`none`) to `List`/`Grid` and maintain a reused `SelectedItemKeys` list alongside `SelectedItemKey` (primary/anchor). Filtering/reordering reconciles membership strictly by business `ItemKey` and prunes missing keys so removed items cannot be acted upon or dropped.
3. **Sticky per-`TouchId` axis-aware scroll/tap/drag arbitration:** Add `touchScrollArbitration` (`auto`/`scrollFirst`/`dragFirst`) on `ScrollView`/`List`/`Grid`. Each touch slot transitions once from `Undecided` to `Scrolling` or `Dragging` (via scroll-axis vs cross-axis slope or deterministic `DeltaTimeSeconds` long-press), preventing mid-gesture flicker and keeping multi-touch slots isolated.
4. **2D spatial + explicit-link gamepad navigation and tracked input device switching:** Add `navUp`/`navDown`/`navLeft`/`navRight` properties, managed `UiGamepadState`, and `ActiveInputDevice`/`LastInputDeviceName` (`MouseKeyboard`/`Touch`/`Gamepad`) inside `UiInputRouter`/`UiInstance`/`UiInputAdapter` (zero C ABI or NuGet changes; closed 9-tool MCP tier preserved).

## Consequences

### Positive

- Mouse+Keyboard, Touch, and Gamepad share one commit/cancel safety gate and produce identical `UiActionEvent` outputs.
- Steady-state drag movement, multi-select updates, touch scrolling, and 2D gamepad navigation allocate `0 B/frame`.
- All M8.6 capabilities are schema-driven and editable uniformly by Editor Inspector and AI MCP tools without expanding the 9-tool tier.

### Negative / Trade-offs

- Native platform gamepad driver polling (e.g., XInput / Android `MotionEvent` GameController) is not bundled into M8.6 and remains a separate platform-layer addition feeding `UiGamepadState`.
