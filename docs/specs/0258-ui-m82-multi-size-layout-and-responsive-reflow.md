# Spec 0258: UI-M8.2 Multi-Size Layout, Size-Source Provenance & Responsive Reflow

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0258](../plans/0258-ui-m82-multi-size-layout-and-responsive-reflow.md)
- **Approval:** slmao, 2026-12-20 (joint Spec 0258 + ADR 0295 + Plan 0258 sign-off)
- **Related ADR(s):** [ADR 0295](../adr/0295-ui-m82-responsive-canvas-sizing-sources-and-conflict-diagnostics.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI (`atlantis.ui/1`, zero C++/shader/C ABI/NuGet changes, closed 9-tool `ui.*` MCP tier unchanged) with **M8.2 Multi-Size Layout & Responsive Reflow**: 16-preset edge-stretch anchors, explicit per-axis sizing modes (`auto`/`fixed`/`content`/`fill`), strict `minSize`/`maxSize` enforcement, responsive canvas mode (`canvas.fit: "responsive"`), width-adaptive `Grid` column auto-fit (`autoColumns`/`minCellWidth`/`maxColumns`), breakpoint focus/hit continuity, allocation-free size-source tracking shown on the Editor canvas/inspector, AI-queryable effective constraints via `ui.query_layout` / `ui.describe`, and deterministic mutual layout dependency conflict diagnostics.

## Motivation / Problem Statement

After M8.1 (`PR #667`), Atlantis has all 13 inventory/settings widgets, but layouts still rely on fixed `size` + `Contain`-scaled reference coordinates: long titles clip on narrow `800×600` viewports, `Grid` keeps a fixed column count regardless of available width, `stretch` ignores `minSize`/`maxSize`, single-axis edge stretches (`stretchTop`, `stretchLeft`, etc.) do not exist, breakpoint switches rebuild runtime nodes without preserving focus/selection, and neither Editor canvas nor AI can inspect why a node got its size or locate circular `content`↔`fill` conflicts. Per Blueprint Chapter 21 (M8.2), these capabilities must land before M8.3–M8.6 and M9 RPG Inventory.

## Goals

- Complete 16-preset anchor support (9 point + 6 single-axis stretch + full `stretch`), explicit `widthMode`/`heightMode`, and uniform `minSize`/`maxSize` clamping across Free, Stack, List, and Grid layouts.
- Add `canvas.fit: "responsive"` and `Grid` responsive column auto-fit (`autoColumns`, `minCellWidth`, `maxColumns`) shared across static and 1,000-item virtualized grids, keeping focus, selection, and hit-testing aligned across all 4 Chapter 19 viewports (`800×600`, `1280×720`, `1920×1080`, `2340×1080` safe `60,0,60,24`).
- Track allocation-free per-axis `UiResolvedLayoutInfo` size sources and emit structured `UiErrorCode.LayoutConflict` diagnostics pinpointing circular parent-child dependencies and contradictory constraints.
- Display size-source provenance and conflict highlights on the Editor canvas & Inspector, and expose effective constraints/sources/breakpoints to AI through existing `ui.query_layout`, `ui.preview_diff`, and `ui.describe`.
- Verify 3-way parity (manual Editor, independent AI MCP, human handoff) on a saveable responsive inventory/header fixture with `0 B/frame` Release steady state and live Vulkan (`VVL=0`).

## Non-Goals

- Visual component parameter/controller/upgrade editors (`M8.3`), standalone `Window`/`Popup`/`Modal`/`Tooltip` manager (`M8.4`), timeline transitions (`M8.5`), drag-and-drop/gamepad (`M8.6`), CSS Flexbox wrapping grids, or native C++/shader/C ABI changes.

## Requirements

### Functional

- **R1 (Anchors, Sizing Modes & Min/Max Enforcement):**
  - Extend `anchor` enum in `UiWidgetCatalog.Default` additively with `stretchTop`, `stretchBottom`, `stretchCenterX`, `stretchLeft`, `stretchRight`, `stretchCenterY` (16 total).
  - Add additive `widthMode` and `heightMode` (`"auto"`, `"fixed"`, `"content"`, `"fill"`; default `"auto"` preserves 100% legacy behavior) to `BaseProps`, and optional `padding` (`Vec4`) on `Panel`.
  - Enforce `minSize`/`maxSize` across Measure, Free Arrange (including all `stretch*` anchors), Stack Arrange (`grow`, `alignItems: "stretch"`, `fill`), and List/Grid. Pass resolved cross-axis width into child measure before multi-line `Text` wrapping so wrapped titles compute exact multi-line height on Pass 1 with zero overflow.
- **R2 (Responsive Canvas, Auto-Column `Grid` & Focus/Hit Continuity):**
  - Add additive `UiCanvasFit.Responsive` (`"responsive"` in `UiDocumentCodec`/`UiViewportTransform`) mapping safe-area inner viewport dimensions `(innerW, innerH)` directly as logical canvas bounds (`scale = 1`, `ContentRect = (saL, saT, innerW, innerH)`), preserving `contain`/`stretch`/`none` identically.
  - Add additive `Grid` properties `autoColumns` (`Bool`, default `false`), `minCellWidth` (`Double`, default `0`, `Min: 0`), and `maxColumns` (`Int`, default `0`, `Min: 0`). Share one effective-column formula between `UiLayoutEngine` and `UiVirtualGrid` so column counts adapt dynamically to available width (`>= 1`, capped by `maxColumns` if `> 0`) and cells fill row width cleanly.
  - Preserve `FocusedNodeId`, virtual `SelectedItemKey`/`FocusedItemKey`, and clamped scroll offsets across viewport resizes and `Breakpoint` tree rebuilds in `UiInstance`, ensuring keyboard focus and pointer hit-testing follow reflowed coordinates.
- **R3 (Size-Source Provenance & Mutual Layout Conflict Diagnostics):**
  - Record allocation-free `UiResolvedLayoutInfo` (`WidthSource`, `HeightSource` of `UiSizeSource`, min/max clamp flags, effective min/max, `EffectiveGridColumns`, cached active breakpoint IDs) on `UiRuntimeNode` during layout.
  - Add `UiErrorCode.LayoutConflict` and detect in both `UiDocumentValidator` and `UiLayoutEngine`: (a) parent-child circular dependency (`content`/auto-content axis containing direct child with `fill`, matching-axis `stretch*`, or `grow > 0`), (b) contradictory `minSize > maxSize` (both `> 0`), (c) `fixed` mode combined with matching-axis `stretch*` anchor or `Grid.minCellWidth > maxSize[0]`, and (d) viewport-specific `inset + minSize > parentSpan` warning. Emit exact `nodeId`, `property`, conflicting partner, and suggestion; fall back safely without NaN/crash.
- **R4 (Editor Size-Source Display & AI Constraint Queries):**
  - **Editor:** Add `UiViewportPreset.Narrow800` (`800×600`) and align `MobileSafe2340` safe area to `(60, 0, 60, 24)` in `UiViewportPreset.BuiltIn`; expose `GetSelectedLayoutInfo()` / `GetSelectedLayoutSummary()` on `UiEditorWorkspaceModel`; display size-source pill, stretch axis indicators, and conflict border in `UiCanvasControl`; surface M8.2 layout properties + resolved size-source chip in `UiInspectorPanel`; update `UiDragSnapController` for all 16 anchors.
  - **AI / MCP:** Keep closed 9-tool tier unchanged; add `UiPreviewDiffEngine.ResponsiveViewports` (all 4 Chapter 19 viewports); enrich `UiLayoutNodeReport`, `UiViewportProbeResult`, and `UiAuthoringProtocol.WriteViewportProbes` (`ui.query_layout`, `ui.preview_diff`) additively with `activeBreakpoints`, `hasLayoutConflict`, `widthSource`, `heightSource`, `clamped`, `effectiveMinSize`, `effectiveMaxSize`, `effectiveColumns`, `constraintOwner`, and `hasConflict`; enrich `ui.describe` with `canvasFitModes` and layout property allowed enums.
- **R5 (3-Way Parity Sample & 4-Viewport Verification):**
  - Add saveable `responsive_inventory.ui.json` exercising long wrapping titles, auto-height header, `min/max` panel, and `autoColumns` 1,000-item `Grid` across `800×600`, `1280×720`, `1920×1080`, and `2340×1080` (`safe: 60,0,60,24`), verified across manual Editor authoring, independent AI MCP authoring, human handoff + `T01` byte-identical round-trip, Release `0 B/frame` steady state, and live Vulkan (`VVL=0`).

### Non-functional

- **Performance:** Steady-state `UiInstance.BuildBatches()` and `UiLayoutEngine.ComputeLayout` remain `0 B/frame` in Release (value-struct `UiResolvedLayoutInfo`, cached breakpoint signature string).
- **Compatibility:** Existing `contain`/`stretch`/`none` documents (`RuinsAdventure`, `TimedRacing`, `settings_inventory.ui.json`, `T01–T10`) keep byte-identical serialization and unchanged layout behavior.
- **Portability:** Pure managed C#/.NET 10, zero NuGet additions, zero C++/shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Layout, Responsive Canvas & Virtual Grid (`Atlantis.Ui.Core`):** Extend `UiCanvasFit`/`UiDocumentCodec`/`UiViewportTransform` with `Responsive`; extend `UiWidgetCatalog` (`16` anchors, `widthMode`/`heightMode`, `Panel.padding`, `Grid` `autoColumns`/`minCellWidth`/`maxColumns`) and `UiDiagnostics` (`UiErrorCode.LayoutConflict`); upgrade `UiLayoutEngine` with two-phase cross-axis-aware measure/arrange, `UiResolvedLayoutInfo` recording, shared `ComputeEffectiveGridColumns`, and conflict detection; upgrade `UiVirtualGrid` for dynamic column reflow & `UiInstance` for focus/selection continuity across breakpoint rebuilds; add static conflict rules to `UiDocumentValidator`.
2. **Authoring & MCP Queries (`Atlantis.Ui.Authoring`):** Enrich `UiPreviewDiffEngine` (`ResponsiveViewports`, per-node size source/clamps/columns/conflict fields), `UiAuthoringProtocol.WriteViewportProbes`, and `UiAuthoringServer.HandleDescribe` (`canvasFitModes`, layout enum metadata).
3. **Editor Visualization & Controls (`Atlantis.Editor.Model`, `Atlantis.Editor`):** Add `Narrow800` + aligned `MobileSafe2340` in `UiEditorPlaytestState.cs`; add layout summary projection in `UiEditorWorkspaceModel.cs` and 16-anchor drag handling in `UiDragSnapController.cs`; render size-source pills & conflict chrome in `UiCanvasControl.cs`; add M8.2 layout fields + resolved size-source readout in `UiInspectorPanel.cs`.

## Architectural Impact

Yes — adds public `UiCanvasFit.Responsive`, `UiSizeSource`/`UiResolvedLayoutInfo` runtime layout provenance, `UiErrorCode.LayoutConflict`, and additive `ui.query_layout` / `ui.describe` constraint metadata. Recorded in [ADR 0295](../adr/0295-ui-m82-responsive-canvas-sizing-sources-and-conflict-diagnostics.md). Zero C++/shader/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Encode responsive layouts exclusively as manual `breakpoints` per viewport:** Rejected — requires duplicating column counts and widths for every screen aspect ratio and breaks smoothly across arbitrary window resizes; combining `canvas.fit: "responsive"` + `autoColumns` + `breakpoints` handles both continuous resizing and discrete structural switches cleanly.
- **Add a new `ui.query_constraints` MCP tool:** Rejected — violates ADR 0285 closed 9-tool tier; enriching `ui.query_layout` and `ui.describe` additively gives AI full constraint visibility without expanding tool count.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM82ResponsiveLayoutTests.cs` covering all 16 anchors, `widthMode`/`heightMode`, `minSize`/`maxSize` clamping, 4-viewport (`800×600`, `1280×720`, `1920×1080`, `2340×1080` safe) long-title readability (0 overflow), `Grid` `autoColumns` reflow (static + 1,000-item virtual) with focus & hit-test continuity across resizes/breakpoints, all 4 `LayoutConflict` cases, and `T01` byte-identical round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** 4-viewport preset switching, canvas/model size-source summary projection, manual Editor creation, independent AI MCP `ui.query_layout` effective-constraint inspection + build, conflict refusal & localization, and human handoff on `responsive_inventory.ui.json`.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state verification on `responsive_inventory.ui.json`, live Vulkan GPU render across viewports (`live-ui-batches`, `VVL=0`), Avalonia `--ui-smoke` (`exit=0`), and full regression suite (`csharp: rules`, `ui-*`, `editor_app:*`, `mcp:*`, `--gate --applies`).

## Risks & Open Questions

- **Legacy `auto` compatibility:** Existing documents omit `widthMode`/`heightMode` and rely on `size: [0,0]` semantics (`Panel` root fills, child `Panel` with `size:[0,0]` stays `0` unless `stretch`). Default `"auto"` preserves exact legacy rules; explicit `"content"`/`"fill"` opt into new behavior cleanly.
- **Conflict severity vs non-blocking narrow warnings:** Authoring-time structural contradictions (`content`↔`fill`/`stretch`/`grow`, `minSize > maxSize`, `fixed`+`stretch`) emit `Error`; viewport-dependent over-constraints (`inset + minSize > narrowViewportWidth`) emit `Warning` so documents stay inspectable and repairable across viewports.

## Out of Scope / Future Work

M8.3 visual component/controller/upgrade editors, M8.4 Window/Popup/Modal/Tooltip manager, M8.5 timeline transitions, M8.6 drag-and-drop/multi-select/gamepad, and M9 RPG Inventory sample.
