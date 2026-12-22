# Plan 0275: UI M10-R Batch C — Window Multi-Select, Component Part Describe, MCP Review Staging, Benchmark Integrity & Cross-Frame Vulkan/Package Verification

- **Spec:** [Spec 0275](../specs/0275-ui-m10r-batch-c-editor-mcp-bench-packages.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-22 (joint Spec 0275 + ADR 0312 + Plan 0275 sign-off)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement and verify [Spec 0275](../specs/0275-ui-m10r-batch-c-editor-mcp-bench-packages.md) and [ADR 0312](../adr/0312-ui-window-multiselect-part-describe-review-staging-and-benchmark-integrity.md) (`M10-R5` + `M10-R6`: `P1-07`–`P1-11`) across `Atlantis.Ui.Authoring`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, `Atlantis.Editor`, and the C# test suites.

## Milestones / Task Breakdown

1. **Window Multi-Select & Batch Edit Wiring (`P1-07`):**
   - Add `SelectNodeRange` and multi-selection anchor handling to `UiEditorWorkspaceModel.cs`.
   - Wire `Ctrl` (toggle) and `Shift` (range) click modifiers plus multi-node highlight styling in `UiHierarchyPalettePanel.cs` and `UiCanvasControl.cs`.
   - Add `BuildBatchInspector` UI in `UiInspectorPanel.cs` (mixed-value display, Align/Distribute toolbar, batch property/reset/binding, batch component replace, locked-target error display).
2. **Component-Part `ui.describe` & Opt-In `ui.preview_diff` Review Staging (`P1-08`, `P1-09`):**
   - Update `UiAuthoringServer.WriteScopedDescribe` (and `UiLocksAndScope.cs` if needed) to resolve expanded component parts (`instance/part`), emit parent/component/part metadata + non-elevated part authorization + per-viewport part layout rects, and return `ok: false` + `NodeNotFound` on unresolvable explicit `focusNodes`.
   - Make `UiReviewHandoffQueue` thread-safe and wire it into `UiAuthoringServer` (`HandlePreviewDiff` opt-in `stageForReview`/`groupId`/`summary`/`touchesSharedTemplate` + `ReviewProposalStaged` event), `UiToolRegistry.cs` (`ui.preview_diff` schema/forwarding, keeping 9 tools), and `UiEditorWorkspaceModel.StartLoopbackServer` (live UI-thread sync to `UiBottomDrawerPanel`).
3. **Benchmark Baseline Integrity & Real Measured Replay (`P1-10`):**
   - Harden `UiEfficiencyBenchmark.cs`: verify `m9_inventory_baseline.json` existence/schema/`ItemSlot@1.0.0` digest (`comparable` vs. `incomparable` with `null` improvement percentages), execute real sequential vs. atomic batch replays from session receipts, and separate Manual vs. AI sample metrics (elapsed ms, context bytes, estimated tokens, `costStatus`).
4. **Cross-Frame Vulkan GPU Evidence & 3-Package Standalone Verification (`P1-11`):**
   - Refactor `LiveUiBatchesModule` in `tests/csharp/Atlantis.Engine.Tests/Program.cs` into a cross-frame state machine capturing real Vulkan before/after PNGs (`VVL == 0`, distinct non-blank pixels, advancing frames) for `RuinsAdventure`, `TimedRacing`, and `RpgInventory` plus cross-frame GPU 200-reload stress.
   - Add 3-package (`RuinsAdventure`, `TimedRacing`, `RpgInventory`) `Atlantis.Ui.Cli build-package` + offline source-vs-package replay parity verification (asserting valid manifest, `MissingGlyph == 0`, zero authoring/MCP/CLI binaries inside packages).
5. **Tests, Full Regression Gate & PR:**
   - Add Batch C unit/integration tests across `Atlantis.Ui.Tests`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests --ui-mcp`, and `Atlantis.Engine.Tests`.
   - Run full regression gate (`check_csharp_rules`, `Atlantis.Ui.Tests`, `Atlantis.Engine.Tests` incl. `live-ui-batches` `VVL = 0`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests --ui-mcp`, Avalonia `--ui-smoke`, `atlantis_runtime --gate --applies`), update `docs/specs/README.md`, and open PR.

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Ui.Authoring/UiLocksAndScope.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiReviewHandoff.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiAuthoringServer.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiEfficiencyBenchmark.cs`
- `src/mcp/Atlantis.Mcp/UiToolRegistry.cs`
- `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiCanvasControl.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiInspectorPanel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiBottomDrawerPanel.cs`
- `tests/csharp/Atlantis.Ui.Tests/UiM10RBatchCTests.cs` *(new)*
- `tests/csharp/Atlantis.Ui.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
- `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `docs/specs/README.md`

## Sequencing & Dependencies

Step 1 (`P1-07` Editor multi-select) and Step 2 (`P1-08`/`P1-09` Authoring/MCP) are independent and land first; Step 3 (`P1-10` Benchmark) builds on `Atlantis.Ui.Authoring` batch/describe APIs; Step 4 (`P1-11` Vulkan cross-frame + 3 packages) validates the complete runtime + packaging stack; Step 5 executes the full regression gate.

## Verification Checklist

- [x] `P1-07`: `Ctrl`/`Shift` multi-select in Hierarchy & Canvas highlights all selected nodes; Inspector displays mixed values, aligns/distributes, batch-edits/resets/binds, replaces components in 1 Undo; locked/controlled target refuses whole group atomically (`0` partial writes).
- [x] `P1-08`: `ui.describe` resolves expanded component part (`equipWeaponSlot/title`) identically for active selection and explicit `focusNodes`, emitting parent instance/version/digest/overridable props/part layout rects and non-elevated part auth; invalid explicit `focusNodes` returns `ok: false` + `NodeNotFound`.
- [x] `P1-09`: Closed `ui.*` MCP tool count stays `9`; plain `ui.preview_diff` stages `0` proposals and writes `0` revs; `ui.preview_diff(stageForReview: true)` writes `0` revs and live-stages into Editor `Review` drawer with `Accept`/`Reject`/`Undo`/`Redo`/`Rebase`, stale-edit `StaleRevision` refusal, and separate `AllowSharedTemplateWrites` gate.
- [x] `P1-10`: Missing/mismatched `m9_inventory_baseline.json` yields `comparable: false` and `null` improvement percentages; valid baseline executes real sequential vs. atomic batch replays and reports real receipts plus separated Manual vs. AI latency, context bytes, estimated tokens, and `costStatus`.
- [x] `P1-11`: `live-ui-batches` captures real cross-frame Vulkan before/after PNGs (`VVL = 0`, non-blank, distinct pixels, advancing frames) for `RuinsAdventure`, `TimedRacing`, and `RpgInventory` + cross-frame 200-reload GPU stress (`0` leaks); all 3 standalone packages pass `build-package` (`MissingGlyph == 0`, no authoring/CLI/MCP binaries) and offline source-vs-package replay parity.
- [x] Regression gate: `check_csharp_rules`, `Atlantis.Ui.Tests`, `Atlantis.Engine.Tests` (Release + `live-ui-batches` `VVL = 0`), `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests --ui-mcp`, Avalonia `--ui-smoke`, `atlantis_runtime --gate --applies`.

## Rollback Plan

Revert the Batch C merge commit; all changes are pure-managed + tests with zero C++/shader/C ABI or schema migrations.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
