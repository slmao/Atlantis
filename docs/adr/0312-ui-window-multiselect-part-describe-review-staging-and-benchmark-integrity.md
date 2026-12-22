# ADR 0312: Editor Multi-Select Wiring, Component-Part Describe Resolution, Opt-In `ui.preview_diff` Review Staging, and Measured Benchmark Integrity

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-22 (joint Spec 0275 + ADR 0312 + Plan 0275 sign-off)
- **Related Spec:** [Spec 0275](../specs/0275-ui-m10r-batch-c-editor-mcp-bench-packages.md)

## Context

The M10-R5 and M10-R6 review (`ae29bfe`) exposed four structural gaps in UI authoring/editor/benchmark contracts:
1. Multi-selection and batch operations existed only in `UiEditorWorkspaceModel` / `UiBatchEditOperations`, leaving the Avalonia Editor panels (`UiHierarchyPalettePanel`, `UiCanvasControl`, `UiInspectorPanel`) single-select only.
2. `UiAuthoringServer.WriteScopedDescribe` only looked up authored nodes (`doc.Root.FindNode`), silently dropping expanded component parts (`instance/part`) and missing focus IDs with `ok: true` and empty `nodes: []`.
3. `UiReviewHandoffQueue` existed in `Atlantis.Ui.Authoring` and `UiBottomDrawerPanel`, but had no loopback/MCP entry point because `ui.preview_diff` did not connect to it — while ADR 0285 / Spec 0268 mandates keeping the closed 9-tool `ui.*` MCP tier fixed at 9 tools.
4. `UiEfficiencyBenchmark` fell back silently when `m9_inventory_baseline.json` was absent and hardcoded `sequentialTxBaseline = 2; atomicBatchTxM10 = 1` instead of measuring a real sequential replay and verifying baseline digests.

## Decision

1. **Shared Ordered Multi-Selection Across Editor Views:** Wire `Ctrl` (toggle) and `Shift` (contiguous visible-hierarchy range via `SelectNodeRange`) pointer modifiers in `UiHierarchyPalettePanel` and `UiCanvasControl`, render multi-node selection outlines on canvas, and switch `UiInspectorPanel` to `GetBatchInspector()` when `SelectedNodeIds.Count > 1` (exposing mixed values, batch property/reset/binding, Align/Distribute, and batch component replace, while refusing any batch containing a locked or layout-controlled target atomically as 1 Undo per document).
2. **Component-Part Resolution & Non-Silent Focus Errors in `ui.describe`:** Resolve focus targets against both authored nodes and `UiComponentResolver.TryResolveExpandedPart(...)` in `UiAuthoringServer.WriteScopedDescribe`, emitting parent instance/component version/digest/exposed props/part layout rects and strict non-elevated part authorization (`instance/part` never grants parent write access). Explicit unresolvable `focusNodes` return `ok: false` with `UiErrorCode.NodeNotFound`.
3. **Opt-In Review Staging on Existing `ui.preview_diff` (Closed 9-Tool Tier Preserved):** Add optional `stageForReview`, `groupId`, `summary`, and `touchesSharedTemplate` parameters to `ui.preview_diff` (`UiToolRegistry` + `UiAuthoringServer.HandlePreviewDiff`) backed by a thread-safe shared `UiReviewHandoffQueue` injected by `UiEditorWorkspaceModel.StartLoopbackServer`. Plain `ui.preview_diff` stages nothing; `stageForReview: true` writes `0` document revisions and immediately surfaces the staged proposal in the Editor `Review` drawer for human `Accept`/`Reject`/`Undo`/`Redo`/`Rebase` (with independent `AllowSharedTemplateWrites` gating).
4. **Verified Baseline & Measured Replay in `UiEfficiencyBenchmark`:** Require `m9_inventory_baseline.json` schema and component digest validation (`Comparable = false` and `null` improvement percentages on missing/mismatched baseline), replay sequential vs. atomic batch edits against real sessions to derive transaction/undo/tool counts from receipts, and report Manual vs. AI latency, context bytes, estimated tokens, and explicit `costStatus` separately.

## Consequences

### Positive

- Closes all five remaining M10-R P1 findings (`P1-07`–`P1-11`) while strictly preserving the 9-tool `ui.*` MCP tier, pure-managed architecture, and zero C++/shader/C ABI/NuGet footprint.
- Makes AI-to-human review handoff work end-to-end over real loopback MCP calls and turns benchmark & Vulkan GPU/package verification into falsifiable, artifact-backed evidence.

### Negative / Trade-offs

- Adding `stageForReview` to `ui.preview_diff` gives one read-only tool an opt-in queue side effect when explicitly requested (`stageForReview: true`); this is bounded strictly to the non-persistent review queue (`0` document revisions written) and avoids expanding the 9-tool MCP surface.

## Alternatives Considered

- **Add a 10th MCP tool (`ui.stage_review`):** Rejected; violates ADR 0285 / Spec 0268's closed 9-tool `ui.*` tier constraint.
- **Skip Vulkan PNG capture in `LiveUiBatchesModule` and rely on CPU batch counts:** Rejected; M10-R6 specifically requires real cross-frame GPU presentation, visible before/after pixel deltas, and `VVL == 0` across all 3 official packages.
