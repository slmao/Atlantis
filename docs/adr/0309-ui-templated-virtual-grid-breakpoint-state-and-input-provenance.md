# ADR 0309: Templated Virtual Grid Instantiation, Breakpoint State Preservation, Opaque-Panel Hit Blocking, and Input Source Provenance

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-22 (joint Spec 0272 + ADR 0309 + Plan 0272 sign-off)
- **Related Spec:** [Spec 0272](../specs/0272-ui-m10r-batch-b-runtime-templates-fonts-perf.md)

## Context

The M10-R review (`ae29bfe`) revealed structural limitations in `Atlantis.Ui.Core`:
1. `HitTestDropTarget` only stopped at overlay blockers (`Modal`/`Popup`/`Window`), letting opaque sibling panels pass drag drops through to underlying drop zones when layouts overlap or clip.
2. `UiInstance.RebuildResolvedTree` rebuilt `Root` on viewport breakpoint crossings without preserving controller active pages or the overlay/modal stack, and blindly restored `prevItems` whenever `vg.ItemCount == 0` (indistinguishable from a live bound empty collection).
3. `UiVirtualGrid` ignored component `itemTemplate` specifiers (`@`) and constructed bare `Button` nodes, breaking component template reuse between grids and fixed panels; meanwhile `UiTextLayout` and `UiVirtualGrid` allocated scratch lists and interpolated strings on every scroll cell rebind (~24–58 KB/frame).
4. `UiInputSnapshot` carried no source provenance to distinguish native host input captures from simulated replay snapshots, and cold-start keyboard/gamepad focus required callers to pre-inject focus.

## Decision

1. **Opaque Surface & Clip-Bounded Hit/Drop Routing:** Treat opaque `Panel` nodes (`backgroundColor.A >= 0.05` and `interactable` not explicitly `false`) as hit/drop blockers in back-to-front paint order, while preserving pass-through on transparent containers (`alpha == 0`) and explicit `interactable: false` decorations (`DragPreview`, `Tooltip`). Enforce `clipChildren` clipping in `UiLayoutEngine`.
2. **Breakpoint State Continuity & Explicit Bound-Empty Flag:** Snapshot and restore `UiControllerState` active pages and `UiInputRouter` overlay/modal stack across `RebuildResolvedTree`. Add `UiVirtualGrid.HasBoundItems` and sync live `UiDataContext` bindings before falling back to imperative `prevItems`, preventing emptied collections from resurrecting stale rows.
3. **Component-Templated Virtual Cells & Zero-Alloc Text/Scroll Scratch:** Allow `UiVirtualGrid` to instantiate and recycle pooled subtrees expanded from registered component templates (`itemTemplate` containing `@`) via `UiComponentResolver`, validating missing templates at check/validate time. Replace per-call `List` allocations in `UiTextLayout.Layout` with cleared `[ThreadStatic]` scratch buffers and eliminate per-scroll string concatenation.
4. **Managed Input Source Provenance & Cold-Start Focus:** Add `UiInputSourceKind` (`NativeHost`, `SimulatedReplay`) to `UiInputSnapshot` (`UiInputAdapter.Capture` marks `NativeHost`), and auto-acquire first valid focus on cold-start navigation input when `_focused` is null. Native C++ XInput gamepad and Win32 IME forwarding remain decoupled in a separate future C ABI v1.13 Spec.

## Consequences

### Positive

- Closes all M10-R3 and M10-R4 managed defects (`P0-05`–`P0-07`, `P1-03`–`P1-05`, managed `P1-06`) cleanly inside `Atlantis.Ui.Core` / `Atlantis.Ui.Cli` / `Atlantis.Engine` / `RpgInventory` with zero C++, shader, C ABI, NuGet, or MCP tool-count changes.
- Makes `InventoryGrid` and `EquipmentPanel` share the exact `ItemSlot@1.0.0` component while slashing scroll-frame allocations and enforcing `MissingGlyph == 0` at build time.

### Negative / Trade-offs

- `[ThreadStatic]` scratch buffers in `UiTextLayout` retain modest backing array capacity per UI thread (cleared after each call so no object references leak).
- Native hardware XInput gamepad and Win32 IME preedit remain explicitly tracked as a separate C++ Platform / C ABI v1.13 follow-up rather than bundled here.

## Alternatives Considered

- **Re-resolve component templates per frame during scroll:** Rejected; violates `O(visible)` pooling and zero-alloc goals. Pooling expanded component cell subtrees once in `EnsurePoolForViewport` keeps scroll steady-state allocation-free.
- **Require `blockBehind: true` manually on every `Panel`:** Rejected; opaque `Panel` cards are expected by authors to occlude controls behind them unless explicitly marked `interactable: false` or transparent (`alpha == 0`).
