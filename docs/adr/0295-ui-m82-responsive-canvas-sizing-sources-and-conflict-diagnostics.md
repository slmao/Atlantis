# ADR 0295: UI-M8.2 Responsive Canvas Mode, Per-Axis Size-Source Provenance, and Layout Conflict Diagnostics

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint Spec 0258 + ADR 0295 + Plan 0258 sign-off)
- **Related Spec:** [Spec 0258](../specs/0258-ui-m82-multi-size-layout-and-responsive-reflow.md)

## Context

Atlantis UI (`atlantis.ui/1`) currently scales fixed `canvas.reference` dimensions via `Contain`/`Stretch`/`None`, offers 10 anchors (no single-axis stretch), lacks explicit per-axis auto-sizing modes (`content`/`fill`), keeps `Grid.columns` fixed across screen widths, drops focus/selection when `Breakpoint` switches rebuild `UiRuntimeNode` trees, and exposes neither resolved size-source provenance nor circular layout conflict diagnostics. Blueprint Chapter 21 (M8.2) requires multi-size responsive layout across `800×600`, `1280×720`, `1920×1080`, and `2340×1080` (safe `60,0,60,24`) with Editor size-source visualization and AI effective-constraint queries while preserving `atlantis.ui/1`, the closed 9-tool `ui.*` MCP tier, `0 B/frame` steady state, and zero C++/shader/C ABI/NuGet changes.

## Decision

1. **Additive `UiCanvasFit.Responsive` & 16-preset anchors (`atlantis.ui/1`):** Add `"responsive"` to `canvas.fit` mapping safe-area inner viewport dimensions directly as logical canvas bounds (`scale = 1`), leaving `contain`/`stretch`/`none` byte-identical. Add 6 single-axis stretch anchors (`stretchTop`/`Bottom`/`CenterX`/`Left`/`Right`/`CenterY`), explicit per-axis `widthMode`/`heightMode` (`auto`/`fixed`/`content`/`fill`, default `auto`), and `Grid` responsive column properties (`autoColumns`, `minCellWidth`, `maxColumns`) evaluated by one shared formula across static and virtual grids.
2. **Allocation-free size-source provenance (`UiResolvedLayoutInfo`):** Record a value-struct `UiResolvedLayoutInfo` (`UiSizeSource` per axis, min/max clamp flags, effective bounds, effective grid columns, cached breakpoint IDs) directly on `UiRuntimeNode` during `UiLayoutEngine.ComputeLayout` so Editor canvas/inspector and AI `ui.query_layout` read identical resolved constraints with `0 B/frame` steady-state overhead.
3. **Deterministic `UiErrorCode.LayoutConflict` detection:** Detect circular parent-child sizing (`content` axis containing `fill`/`stretch*`/`grow`), `minSize > maxSize`, `fixed`+`stretch*` contradictions (`Error`), and viewport over-constraints (`Warning`) in both `UiDocumentValidator` and `UiLayoutEngine`, always pinpointing `nodeId` + `property` + conflicting axis/partner and falling back safely without NaN.
4. **Closed 9-tool MCP surface preserved:** Expose effective constraints, size sources, active breakpoints, and conflicts additively on existing `ui.query_layout`, `ui.preview_diff`, and `ui.describe` payloads rather than adding new MCP tools.

## Consequences

### Positive

- Full backward compatibility with all existing M1–M8.1 documents (`RuinsAdventure`, `TimedRacing`, `settings_inventory.ui.json`) and zero native/NuGet impact.
- Single layout solver and provenance model shared identically by Runtime, Editor canvas/inspector, and AI MCP across all 4 Chapter 19 viewports.
- Deterministic breakpoint/resize focus & hit-test continuity and `0 B/frame` steady state preserved.

### Negative / Trade-offs

- Does not add arbitrary CSS Flexbox multi-line `Stack` wrapping or percentage/calc expressions; `Stack` reflows cleanly via `breakpoints` + `fill`/`grow` while `Grid` handles multi-column responsive wrapping natively via `autoColumns`.
