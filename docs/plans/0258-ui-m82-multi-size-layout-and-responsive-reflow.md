# Plan 0258: UI-M8.2 Multi-Size Layout, Size-Source Provenance & Responsive Reflow

- **Spec:** [Spec 0258](../specs/0258-ui-m82-multi-size-layout-and-responsive-reflow.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0258, ADR 0295, and Plan 0258 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement complete 16-preset anchors, `widthMode`/`heightMode` auto-sizing, strict `minSize`/`maxSize` enforcement, `canvas.fit: "responsive"`, width-adaptive `Grid` `autoColumns` (static + 1,000-item virtual), breakpoint focus/hit continuity, allocation-free `UiResolvedLayoutInfo` provenance, `UiErrorCode.LayoutConflict` diagnostics, Editor size-source display, AI `ui.query_layout`/`ui.describe` constraint queries, and 4-viewport 3-way parity tests on branch `feat/0258-ui-m82-multi-size-layout-and-responsive-reflow` with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Core Schema, Responsive Canvas & Conflict Code (`Atlantis.Ui.Core`):**
   - Add `UiCanvasFit.Responsive` in `UiDocument.cs`, `UiDocumentCodec.cs`, and `UiViewportTransform.cs` (R2).
   - Add `UiErrorCode.LayoutConflict` in `UiDiagnostics.cs` and extend `UiWidgetCatalog.cs` with 6 single-axis stretch anchors, `widthMode`/`heightMode`, `Panel.padding`, and `Grid` `autoColumns`/`minCellWidth`/`maxColumns` (R1, R2, R3).
2. **Core Layout Solver, Provenance, Virtual Grid & Focus Continuity (`Atlantis.Ui.Core`):**
   - Upgrade `UiLayoutEngine.cs` with `UiSizeSource`/`UiResolvedLayoutInfo`, two-phase cross-axis-aware Measure/Arrange (ensuring wrapped multi-line `Text` measures exact height), strict `minSize`/`maxSize` clamping everywhere, 16-anchor Free layout, shared `ComputeEffectiveGridColumns`, and deterministic `LayoutConflict` detection (R1, R2, R3).
   - Upgrade `UiVirtualGrid.cs` for dynamic viewport-width `autoColumns` reflow (re-sizing columns, pool, cells, text wrap) and `UiInstance.cs` to preserve focus, selection, business-key focus, and scroll offsets across resizes and `Breakpoint` rebuilds (R2).
   - Add static `LayoutConflict` checks (`minSize > maxSize`, circular `content`↔`fill`/`stretch`/`grow`, `fixed`+`stretch`, `Grid` bounds) in `UiDocumentValidator.cs` (R3).
3. **Authoring & MCP Effective-Constraint Queries (`Atlantis.Ui.Authoring`):**
   - Add `ResponsiveViewports` (all 4 Chapter 19 viewports) and enrich `UiLayoutNodeReport` / `UiViewportProbeResult` / `UiAuthoringProtocol.WriteViewportProbes` with size sources, clamp flags, effective min/max, `effectiveColumns`, `constraintOwner`, `activeBreakpoints`, and `hasLayoutConflict` (R4).
   - Enrich `UiAuthoringServer.HandleDescribe` with `canvasFitModes` and layout property allowed enums while preserving closed 9-tool tier (R4).
4. **Editor Canvas Size Sources, Inspector & 4-Viewport Presets (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Add `UiViewportPreset.Narrow800` and align `MobileSafe2340` safe area `(60,0,60,24)` in `UiEditorPlaytestState.cs`; add `GetSelectedLayoutInfo()` / `GetSelectedLayoutSummary()` in `UiEditorWorkspaceModel.cs`; update `UiDragSnapController.cs` for 16 anchors (R4).
   - Display size-source pill, stretch axis indicators, and conflict highlight in `UiCanvasControl.cs`; add M8.2 layout fields + resolved size-source readout card in `UiInspectorPanel.cs` (R4).
5. **Sample, 4-Viewport 3-Way Parity Tests & Verification Gate:**
   - Add saveable `responsive_inventory.ui.json` and `UiM82ResponsiveLayoutTests.cs` (16 anchors, auto-sizing, 4 viewports long-title + `Grid` auto-columns + focus/hit follow, all `LayoutConflict` cases, `T01` round-trip) (R1–R5).
   - Add Editor & MCP 4-viewport / size-source / conflict / 3-way handoff tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan check (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke`, `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `UiDocument.cs`, `UiDocumentCodec.cs`, `UiDiagnostics.cs`, `UiWidgetCatalog.cs`, `UiDocumentValidator.cs`
  - `Layout/UiViewportTransform.cs`, `Layout/UiLayoutEngine.cs`, `Layout/UiVirtualGrid.cs`
  - `Runtime/UiInstance.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiPreviewDiffEngine.cs`, `UiAuthoringProtocol.cs`, `UiAuthoringServer.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiEditorPlaytestState.cs`, `UiEditorWorkspaceModel.cs`, `UiDragSnapController.cs`
  - `Atlantis.Editor/UiEditor/UiCanvasControl.cs`, `UiInspectorPanel.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM82ResponsiveLayoutTests.cs` (new), `Program.cs`, `Fixtures/responsive_inventory.ui.json` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0258-ui-m82-multi-size-layout-and-responsive-reflow.md`, `docs/adr/0295-ui-m82-responsive-canvas-sizing-sources-and-conflict-diagnostics.md`, `docs/plans/0258-ui-m82-multi-size-layout-and-responsive-reflow.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Schema/canvas/diagnostic enums land first (`UiDocument`, `UiDocumentCodec`, `UiViewportTransform`, `UiDiagnostics`, `UiWidgetCatalog`).
2. `UiLayoutEngine` + `UiVirtualGrid` + `UiInstance` + `UiDocumentValidator` land next (single source of layout & provenance truth).
3. Authoring (`UiPreviewDiffEngine`, `UiAuthoringProtocol`, `UiAuthoringServer`) and Editor (`UiEditorWorkspaceModel`, `UiCanvasControl`, `UiInspectorPanel`) consume the finalized Core contracts.
4. Comprehensive 4-viewport tests, Release `0 B`, live Vulkan, and Avalonia smoke gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): all 16 anchors, `widthMode`/`heightMode`, `minSize`/`maxSize` clamping, 4-viewport (`800×600`, `1280×720`, `1920×1080`, `2340×1080` safe `60,0,60,24`) long-title readability (0 overflow), `Grid` `autoColumns` reflow (static + 1,000-item virtual) with focus & hit-test continuity across viewport/breakpoint switches, all `LayoutConflict` cases localized to exact node/property, and `T01` byte-identical round-trip (`10/10` UI + rules CTests PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): 4-viewport preset switching, canvas/model size-source projection, manual Editor creation, independent AI MCP `ui.query_layout` effective-constraint inspection + build, conflict refusal, and human handoff on `responsive_inventory.ui.json` (9-tool tier preserved; Editor `5/5` non-bistro CTests PASS, MCP `4/4` UI/mapping/policy CTests PASS).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state verification on `responsive_inventory.ui.json` + existing samples (`0 B` over 1,000 forced rebuilds), live Vulkan `live-ui-batches` (`VVL=0`, `1.16s`), plus Avalonia `--ui-smoke` (`exit=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*`, `mcp: ui`, and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
