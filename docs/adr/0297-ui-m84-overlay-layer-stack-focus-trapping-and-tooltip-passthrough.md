# ADR 0297: UI-M8.4 Overlay Layer Stack, Focus Scope Trapping, and Tooltip Click-Through

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0260 + ADR 0297 + Plan 0260 sign-off)
- **Related Spec:** [Spec 0260](../specs/0260-ui-m84-windows-popups-modals-and-tooltips.md)

## Context

Atlantis UI (`atlantis.ui/1`) needs first-class `Window`, `Popup`, `Modal`, and `Tooltip` widgets for game dialogs, context menus, and item hover tips. Previously, rendering and hit-testing walked raw tree order without z-layering, clip-escape, scrim occlusion, popup outside-click dismissal, or guaranteed capture cleanup across nested/rapid overlay transitions.

## Decision

1. **Five-tier semantic overlay stack shared by layout, paint, and hit-testing:** Every node resolves a deterministic `UiOverlayLayer` (`Base=0`, `Window=1`, `Popup=2`, `Modal=3`, `Tooltip=4`), `EffectiveZIndex`, and monotonic `OpenSequence`. Overlay roots escape ancestor `clipContent` to viewport bounds and sort stably by `(EffectiveLayer, EffectiveZIndex, OpenSequence, TreeOrder)` using pre-allocated scratch buffers (`0 B/frame` steady state). Open `Dropdown` option popups paint between `Modal` and `Tooltip`.
2. **Opaque modal scrim barrier & unconditional `Tooltip` click-through:** An open `Modal` paints a full-viewport backdrop scrim and blocks all background hover, pointer, wheel, touch, and keyboard input behind the topmost modal; open `Window` (`blockBehind: true`) and `Popup` occlude hits within their own rects. Conversely, `Tooltip` and every descendant inside it unconditionally enforce `IsInteractable = false` and `IsFocusable = false` and are skipped by hit-testing and occlusion guards so tooltips never swallow clicks.
3. **Unified nested overlay & focus-scope stack with immediate capture purge:** Declarative `open` props/bindings/controllers, explicit `UiInstance.OpenOverlay`/`CloseOverlay`, and legacy `PushModal`/`PopModal` share one stack in `UiInputRouter`. Every open/close transition purges stale hover, pressed, dropdown, and multi-touch/scroll captures, traps `Tab`/`Shift+Tab`/directional navigation within the topmost trapping scope, evicts descendants on out-of-order parent close, and restores focus to the originating node (or virtualized `ItemKey`, with safe fallback) on close.
4. **Shared schema & closed 9-tool MCP surface:** All 4 widgets live in `UiWidgetCatalog.Default`; Editor and MCP consume the identical schema, with additive `overlayLayers` in `ui.describe` and overlay/focus-scope fields in `ui.query_layout`. Zero C++, shader, C ABI, NuGet, or MCP tool-count changes.

## Consequences

### Positive

- Opening a confirm `Modal` from an Item Detail `Window` reliably blocks background interaction and returns focus to the originating item on cancel/Escape.
- Rapid repeated toggles and nested `Window`/`Popup`/`Modal` stacks cannot leak focus, hover, press, or touch captures.
- Tooltips render cleanly above modals and never swallow clicks or cause false occlusion diagnostics on locked buttons.
- Preserves `0 B/frame` Release batching and full compatibility with M1–M8.3 screens and legacy `PushModal`/`PopModal`.

### Negative / Trade-offs

- Overlay widgets cannot be interactively clicked when authored as `Tooltip` (even if `interactable: true` is authored); interactive popovers must use `Popup` instead, with a clear validation warning guiding authors.
