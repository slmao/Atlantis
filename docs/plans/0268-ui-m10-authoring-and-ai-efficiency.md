# Plan 0268: UI-M10 Authoring Efficiency, Task-Scoped AI Context, Review Handoff & Cost Benchmarking

- **Spec:** [Spec 0268](../specs/0268-ui-m10-authoring-and-ai-efficiency.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0268, ADR 0305, and Plan 0268 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Blueprint Ch. 23 (**M10.1–M10.4**) across `Atlantis.Ui.Authoring`, `Atlantis.Ui.Cli`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, and `Atlantis.Editor` with zero `Atlantis.Ui.Core`/C++/shader/C ABI/NuGet/MCP-tool-count changes, record the paired M9->M10 benchmark report at `examples/csharp/RpgInventory/baselines/m10_efficiency_report.json`, and pass all M10, M9, Editor, MCP, Release `0 B/frame`, and live Vulkan regression gates.

## Milestones / Task Breakdown

1. **M10.1 Manual Batch Authoring & Diagnostic Jump:**
   - Add `src/csharp/Atlantis.Ui.Authoring/UiBatchEditOperations.cs` (atomic `Align`, `Distribute`, `BatchSetProperty`, `BatchClearOverride`, `BatchBindData`, `FindComponentInstances`, `BatchReplaceComponent`).
   - Extend `UiEditorWorkspaceModel.cs` & `UiInspectorProjection.cs` with per-tab multi-selection (`SelectedNodeIds`), `UiBatchInspectorSnapshot` (inherited vs overridden values, mixed state, lock flags), batch edit methods (1 atomic tx / 1 Undo per document), and `JumpToDiagnostic`.
   - Wire keyboard shortcuts (`F8` next diagnostic, align/find) and clickable diagnostic jump in `UiEditorWindow.cs` & `UiBottomDrawerPanel.cs`.
2. **M10.2 Task-Scoped AI Context & Bounded Repair:**
   - Extend `UiAuthoringServer.cs` (`ui.describe`) and `UiToolRegistry.cs` (additive optional filter schema on `ui.describe` only — still 9 tools) to emit compact `taskContext` (selection/focus subtree, locks, `scopeCeiling`, referenced component versions/digests/overrides, compatible typed ports, actual layout & diagnostics).
   - Extend `UiAutoRepairEngine.cs` with narrow-screen clip/width repair (strictly skipping/refusing locked regions) and structured `UiRepairFailureHandoff` (localization, explanation, draft preserved, remaining budget) + wire serialization in `UiAuthoringServer.cs`.
3. **M10.3 Per-Document Review, Operation-Group Diffs & Shared-Template Gate:**
   - Add `AllowSharedTemplateWrites = false` to `UiSessionPolicy` (`UiLocksAndScope.cs`) and enforce it separately from per-document draft authorization.
   - Add `src/csharp/Atlantis.Ui.Authoring/UiReviewHandoff.cs` (`UiReviewProposal`, 4-viewport `UiViewportComparison`, `UiReviewHandoffQueue`: `Stage`, `Accept`, `Reject`, `Undo`, `Redo`, independent per-document revision/digest checks & concurrent-edit recovery).
   - Expose review queue in `UiEditorWorkspaceModel.cs` and add a lightweight `Review` tab in `UiBottomDrawerPanel.cs`.
4. **M10.4 Fixed 4-Category Benchmark, Cost Attribution & Verification Gate:**
   - Add `src/csharp/Atlantis.Ui.Authoring/UiEfficiencyBenchmark.cs` and `benchmark` subcommand in `src/csharp/Atlantis.Ui.Cli/Program.cs` running all 4 Blueprint Ch. 23 task categories (`menu_authoring`, `hud_coediting`, `scoped_generation`, `rpg_inventory`) across all 3 workflow paths, comparing paired metrics against `examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json`, preserving failed & human-corrected samples, and asserting `0` across all 6 asset-protection counters.
   - Generate & commit `examples/csharp/RpgInventory/baselines/m10_efficiency_report.json`.
   - Add M10 tests in `tests/csharp/Atlantis.Ui.Tests/UiM10EfficiencyTests.cs` (+ `Program.cs`), `UiEditorTests.cs`, and `UiMcpTests.cs`; run full 24-CTest + Release `0 B/frame` + Avalonia `--ui-smoke` + live Vulkan `VVL=0` + `--gate --applies`.

## Files / Modules Touched (expected)

- **Authoring & CLI & MCP:**
  - `src/csharp/Atlantis.Ui.Authoring/UiBatchEditOperations.cs` (new)
  - `src/csharp/Atlantis.Ui.Authoring/UiReviewHandoff.cs` (new)
  - `src/csharp/Atlantis.Ui.Authoring/UiEfficiencyBenchmark.cs` (new)
  - `src/csharp/Atlantis.Ui.Authoring/UiLocksAndScope.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAutoRepairEngine.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringServer.cs`
  - `src/csharp/Atlantis.Ui.Cli/Program.cs`
  - `src/mcp/Atlantis.Mcp/UiToolRegistry.cs`
- **Editor Model & View:**
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiInspectorProjection.cs`
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiBottomDrawerPanel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiEditorWindow.cs`
- **Baseline, Tests & Docs:**
  - `examples/csharp/RpgInventory/baselines/m10_efficiency_report.json` (new)
  - `tests/csharp/Atlantis.Ui.Tests/UiM10EfficiencyTests.cs` (new), `tests/csharp/Atlantis.Ui.Tests/Program.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `docs/specs/0268-ui-m10-authoring-and-ai-efficiency.md`, `docs/adr/0305-ui-m10-batch-authoring-scoped-context-review-handoff-and-benchmarking.md`, `docs/plans/0268-ui-m10-authoring-and-ai-efficiency.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. M10.1 (`UiBatchEditOperations` + Editor multi-select/inspector/diagnostic jump) first.
2. M10.2 (`ui.describe` `taskContext` + `UiAutoRepairEngine` narrow-screen repair & `UiRepairFailureHandoff`) second.
3. M10.3 (`AllowSharedTemplateWrites` + `UiReviewHandoffQueue` + Editor `Review` tab) third.
4. M10.4 (`UiEfficiencyBenchmark` + CLI `benchmark` + `m10_efficiency_report.json` + M10 test suites + full regression gate) last.

## Verification Checklist

- [x] **M10.1 Manual Batch Authoring (`UiM10EfficiencyTests`, `UiEditorTests`):** Batch-replace style/overrides on selected subset of `ItemSlot@1.0.0` instances modifies ONLY selected instances, projects inherited vs overridden values, aligns/distributes unlocked siblings atomically (refusing `Stack`-controlled children with `LayoutConflict`), jumps cleanly on diagnostics, and **1 Undo per document** restores exact original draft.
- [x] **M10.2 Task-Scoped AI Context & Repair (`UiM10EfficiencyTests`, `UiMcpTests`):** Closed 9-tool `ui.*` MCP tier preserved (`mcp: ui authoring tools` 130/130); scoped `ui.describe` shrinks payload by **69.1%** (`20,149 B -> 6,226 B`) while delivering selection/locks/digests/compatible ports/4-viewport layout/diagnostics; `ItemDetailPanel` re-theme + narrow-screen adaptation preserves human layout & locked `CurrencyBar`/`EquipmentPanel`; failed repair returns structured `UiRepairFailureHandoff` with 0 writes; repeated `requestId` produces 0 duplicate writes.
- [x] **M10.3 Per-Document Review & Handoff (`UiM10EfficiencyTests`, `UiEditorTests`):** Across 2 documents adjusting sibling `ItemSlot` instances: Accept doc A, Reject doc B, concurrent manual edit on doc B triggers `StaleRevision` with clean `RebaseProposal` recovery, independent Accept/Reject/Undo/Redo verified, shared template edits refused unless `AllowSharedTemplateWrites=true`.
- [x] **M10.4 Regression, Cost Attribution & Existing Gates (`UiM10EfficiencyTests`, CLI `benchmark`, CTest):** Fixed 4-category suite generates `m10_efficiency_report.json` paired against `m9_inventory_baseline.json` (`batchUndoReductionPercent=50%`, `contextPayloadReductionPercent=69.1%`) with preserved failed/human-corrected samples, valid `costPerSuccessfulTask` (`"uncomputable"` at 0 successes), `0/6` asset-protection violations; 24/24 CTests (M9 + `RuinsAdventure` `T02` + `TimedRacing` `T03` + live Vulkan `VVL=0`), Release `0 B/frame` (`poolCap=36`, `reloads=200`), Avalonia `--ui-smoke` (`exit=0`), and `--gate --applies` (`applies:false`) clean.

## Rollback Plan

Revert the PR commit(s); zero `Atlantis.Ui.Core`, C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
