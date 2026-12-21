# Spec 0268: UI-M10 Authoring Efficiency, Task-Scoped AI Context, Review Handoff & Cost Benchmarking

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0268](../plans/0268-ui-m10-authoring-and-ai-efficiency.md)
- **Approval:** slmao, 2026-12-21 (joint Spec+ADR+Plan sign-off)
- **Related ADR(s):** [ADR 0305](../adr/0305-ui-m10-batch-authoring-scoped-context-review-handoff-and-benchmarking.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **Blueprint Ch. 23 (UI-M10)** on top of the verified **UI-M9** official `RpgInventory` baseline (`Spec 0267` / `m9_inventory_baseline.json`): manual multi-select batch authoring (align/distribute, batch properties/bindings with inherited-vs-override projection, component find/replace, shortcuts & diagnostic jump), task-scoped AI context & bounded failure-handoff repair on the existing closed 9-tool MCP tier, per-document/per-operation-group review & accept/reject/undo/redo handoff with a separate shared-template authorization gate, and a fixed 4-category versioned regression & cost-attribution harness comparing M10 against M9 with zero asset-protection violations. Zero C++, shader, C ABI, `Atlantis.Ui.Core`, NuGet, or MCP tool-count changes.

## Motivation / Problem Statement

M9 proved that Atlantis UI handles a complete 1,000-item RPG Inventory & Equipment workflow end-to-end, but exposed four authoring/AI friction points that Blueprint Ch. 23 targets:
1. Designers edit one node at a time (no multi-select align/distribute, batch property/binding editing, component instance find/replace, or diagnostic jump).
2. `ui.describe` returns full unfiltered workspace schemas regardless of task scope, and repair failures lack structured localization/explanation/handoff records.
3. Multi-document changes lack an explicit per-document / per-group review queue (before/after viewport diffs, affected instances/assets, independent Accept/Reject/Undo/Redo, and separate shared-template gating).
4. No repeatable paired benchmark suite measures manual ops/rework, AI first-pass/final success, payload/tool cost, or the 6 asset-protection invariants against the M9 baseline.

## Goals

- **M10.1 Manual Batch Authoring:** Multi-select (`SelectedNodeIds`), atomic align/distribute, batch property/part-override/binding edits showing inherited vs overridden values, component find & selected-instance replace, keyboard shortcuts, and diagnostic jump-to-node; **1 Undo per document** restores original draft.
- **M10.2 Task-Scoped AI Context & Bounded Repair:** Additive task-scoped context projection in `ui.describe` (selection, locks, component versions/digests, compatible typed ports, actual layout & diagnostics); bounded narrow-screen/theme/overflow repair with structured failure localization/explanation/draft handoff and 0 duplicate writes on retried `requestId`.
- **M10.3 Per-Document Review & Handoff:** Per-document and per-operation-group review proposals with before/after diffs, 4-viewport layout deltas, affected instances/assets, independent preconditions (`expectedRevision`/`fileDigest`), Accept/Reject/Undo/Redo, concurrent manual-edit conflict detection (`StaleRevision`), and separate `AllowSharedTemplateWrites` authorization for shared component templates.
- **M10.4 Regression & Cost Attribution:** Fixed 4-category task suite (Menu authoring, HUD co-editing, Scoped AI generation, RPG Inventory & Equipment) with versioned inputs, paired comparison against `m9_inventory_baseline.json`, preserved failure/human-correction records, and zero violations across all 6 asset-protection metrics.

## Non-Goals

- Adding new MCP tools (closed 9-tool `ui.*` tier in ADR 0285 stays unchanged).
- Modifying `Atlantis.Ui.Core` runtime/renderer/C++/shaders/C ABI or adding NuGet dependencies.
- In-game authoring, online multiplayer co-editing, or UGC platform services (explicitly excluded by Blueprint Ch. 23).

## Requirements

### Functional

- **R1 (M10.1 Manual Batch Authoring & Diagnostic Jump):**
  - `UiEditorWorkspaceModel` maintains ordered multi-selection (`SelectedNodeIds`; `SelectedNodeId` remains lead/backward-compatible) per open tab.
  - `UiBatchEditOperations` supports `Align` (`Left`/`CenterX`/`Right`/`Top`/`CenterY`/`Bottom`), `Distribute` (`Horizontal`/`Vertical`), `BatchSetProperty` (node or component part), `BatchClearOverride`, `BatchBindData`, `FindComponentInstances`, and `BatchReplaceComponent` (selected instances only).
  - `UiInspectorProjection.BuildBatchInspector(...)` exposes per-property inherited vs local-override values, mixed state, override/inherited counts, and lock flags across selected nodes/instances.
  - Every batch edit commits as **one single atomic transaction per document** respecting locks and layout constraints (refuses atomically on locked/controlled targets), so **1 Undo per document** restores the exact pre-batch state.
  - `JumpToDiagnostic` switches tab if needed, selects target node, and highlights target property; `UiEditorWindow` wires standard shortcuts (`Ctrl+Z`/`Ctrl+Y`/`Ctrl+S`, `F8` next diagnostic, align/find actions).
- **R2 (M10.2 Task-Scoped AI Context & Bounded Repair):**
  - Existing `ui.describe` accepts optional additive filters (`document`, `focusNodes`, `taskGoal`, `includeLayout`, `viewports`) while remaining 100% backward compatible with `{}`. When filtered, it emits a compact `taskContext` containing only selection/focus subtree, active locks + effective `scopeCeiling`, referenced component versions/digests/overrides, compatible typed data/action ports, actual layout rects/size sources, and active diagnostics.
  - `UiAutoRepairEngine` handles narrow-screen/clip/width-overflow repairs in addition to text wrap/height overflow strictly within unlocked authorized scope and `MaxAttempts`/`MaxOperations` budgets, never moving locked nodes (`CurrencyBar`, `EquipmentPanel`).
  - On failure (lock, scope, or exhausted budget), `UiAutoRepairResult` returns structured `UiRepairFailureHandoff` (`FailureStage`, `LocalizedNodeIds`, `Explanation`, `SuggestedNextAction`, `DraftPreserved: true`, `RemainingBudget`) with 0 writes; repeated calls with the same `requestId` return cached receipt with 0 duplicate writes.
- **R3 (M10.3 Per-Document Review, Independent Operation Groups & Shared-Template Gate):**
  - `UiReviewHandoffQueue` stages candidate `(DocumentId, GroupId)` proposals with independent `BaseRevision`/`BaseFileDigest` preconditions, semantic `UiDiffEntry` list, 4-viewport before/after `UiViewportComparison`, `AffectedInstanceIds`, `ReferencedAssets`, and `TouchesSharedTemplate` flag.
  - `UiSessionPolicy` gains additive `bool AllowSharedTemplateWrites = false`; proposals or edits modifying a shared component template fail atomically with `UiErrorCode.AuthorizationRequired` unless explicitly granted separately from per-document draft authorization.
  - `AcceptProposal` verifies that document's preconditions independently and commits atomically; `RejectProposal` discards with 0 writes; `UndoAcceptedProposal`/`RedoProposal` use forward-revision inverses without affecting other documents; concurrent manual edits trigger `StaleRevision` cleanly with failure-recovery re-preview support.
  - `UiEditorWorkspaceModel` and `UiBottomDrawerPanel` expose the per-document/group review queue (`Accept`/`Reject`/`Undo`/`Redo`).
- **R4 (M10.4 Fixed 4-Category Benchmark, Paired M9 Baseline Comparison & Cost Attribution):**
  - `UiEfficiencyBenchmark` (and `Atlantis.Ui.Cli benchmark`) runs fixed versioned tasks across all 4 Blueprint Ch. 23 categories (`menu_authoring`, `hud_coediting`, `scoped_generation`, `rpg_inventory`) covering `ManualOnly`, `AiDraftThenHumanHandoff`, and `ScopedAiAutoEdit` (explicit `"notApplicable"` where inapplicable).
  - Outputs `atlantis.ui_m10_benchmark/1` JSON (`examples/csharp/RpgInventory/baselines/m10_efficiency_report.json`) containing per-group manual/rework stats (elapsed, ops, undos, handoff fixes, sample count, median, failures), AI first-pass & final success rates + repair rounds + human interventions, cost/latency attribution (tool calls, input/output bytes & estimated tokens, latency, `costPerSuccessfulTask` or `"uncomputable"` at 0 successes), preserved failed & human-corrected samples, paired deltas vs `m9_inventory_baseline.json`, and all 6 asset-protection counters (each asserted `== 0`).

### Non-functional

- **Performance:** Zero changes to `Atlantis.Ui.Core`; M9 Release `0 B/frame` steady state (600 frames on 1,000 items) and `O(visible)` pooling (`poolCap=36`) remain strictly preserved.
- **Memory:** Authoring/benchmark allocations stay outside the runtime frame loop; 200-reload GPU texture leak check (`X-2`) stays `0` leaked textures.
- **Portability:** Pure managed .NET 10, zero new NuGet packages, zero C++/shader/C ABI/Android regressions.
- **Safety / Determinism:** Closed 9-tool `ui.*` MCP tier unchanged; all 6 asset-protection counters (`unauthorizedWrites`, `silentDraftLoss`, `lockedRegionMutations`, `erroneousActions`, `postUndoInconsistencies`, `duplicateCommits`) strictly `0`.

## Proposed Design

1. **Authoring Layer (`Atlantis.Ui.Authoring`):**
   - `UiBatchEditOperations.cs`: pure atomic transaction builders for multi-select align/distribute, batch property/override/binding writes, component find & selected-instance replace.
   - `UiLocksAndScope.cs`: additive `AllowSharedTemplateWrites = false` on `UiSessionPolicy`.
   - `UiAuthoringServer.cs`: additive task-scoped `taskContext` projection inside existing `ui.describe` wire handler + `failureHandoff` serialization on `ui.validateAndRepair`.
   - `UiAutoRepairEngine.cs`: narrow-screen width/clip bounds repair + structured `UiRepairFailureHandoff`.
   - `UiReviewHandoff.cs`: per-document/group `UiReviewProposal`, 4-viewport `UiViewportComparison`, `UiReviewHandoffQueue` (`Stage`, `Accept`, `Reject`, `Undo`, `Redo`, shared-template gate).
   - `UiEfficiencyBenchmark.cs`: deterministic 4-category task runner, M9 baseline pairing, cost attribution, and failure/correction sample logger (`atlantis.ui_m10_benchmark/1`).
2. **CLI & MCP (`Atlantis.Ui.Cli`, `Atlantis.Mcp`):**
   - `UiToolRegistry.cs`: add optional filter properties to `ui.describe` JSON schema only (still 9 tools).
   - `Atlantis.Ui.Cli/Program.cs`: add `benchmark --repo <dir> [--out <json>]` subcommand.
3. **Editor Model & View (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - `UiEditorWorkspaceModel.cs` & `UiInspectorProjection.cs`: multi-selection, batch operations, inherited-vs-overridden batch inspector, `JumpToDiagnostic`, and `UiReviewHandoffQueue` integration.
   - `UiEditorWindow.cs`, `UiBottomDrawerPanel.cs`: shortcuts (`F8` diagnostic jump, align/find) and lightweight `Review` drawer tab + clickable diagnostic jump.

## Architectural Impact

**Yes** — extends `Atlantis.Ui.Authoring` public APIs (batch ops, task-scoped `ui.describe` projection, per-document review queue, `AllowSharedTemplateWrites` policy gate, and `atlantis.ui_m10_benchmark/1` schema) and `Atlantis.Editor.Model` multi-select/review state while keeping `Atlantis.Ui.Core`, native C++/Vulkan/C ABI, NuGet allow-list, and the 9-tool `ui.*` MCP tier unchanged. Recorded in [ADR 0305](../adr/0305-ui-m10-batch-authoring-scoped-context-review-handoff-and-benchmarking.md).

## Alternatives Considered

- **Add dedicated MCP tools (`ui.batch`, `ui.review`, `ui.context`):** Rejected; violates ADR 0285 closed 9-tool `ui.*` MCP tier and bloats model tool-selection overhead. Additive optional params on `ui.describe` and existing atomic `ui.commit`/`ui.preview_diff`/`ui.validate_and_repair`/`ui.undo` achieve higher efficiency with zero tool-count growth.
- **Allow multi-document atomic commits sharing one revision:** Rejected; violates Blueprint Ch. 23 M10.3 ("每份文档独立核对前置条件与回执，共享模板另行授权"). Independent per-document preconditions prevent silent cross-document overwrite under concurrent edits.

## Testing & Verification Plan

- `tests/csharp/Atlantis.Ui.Tests/UiM10EfficiencyTests.cs` (wired into `ui-m7-stability` + standalone `ui-m10-efficiency`): verifies M10.1 batch ops + 1-Undo, M10.2 task-scoped context token reduction + narrow-screen repair + failure handoff + duplicate `requestId` 0-write, M10.3 2-document Accept/Reject/concurrent-edit/recovery + shared-template gate, and M10.4 4-category benchmark + 0/6 protection violations.
- `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`: M10.1 multi-select `ItemSlot` batch style replace (selected-only, inherited vs overridden, 1 Undo), align/distribute, diagnostic jump, and M10.3 Editor review queue Accept/Reject/Undo.
- `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`: real stdio MCP M10.2 task-scoped `ui.describe` payload reduction, `ItemDetailPanel` re-theme + narrow-screen adaptation preserving locked `CurrencyBar`/`EquipmentPanel`, failure handoff on locked/budget exhaustion, duplicate `requestId` 0-write, and closed 9-tool count assertion.
- Full regression gate: 24/24 CTests (incl. M9 `RpgInventory`, `RuinsAdventure` `T02`, `TimedRacing` `T03`, live Vulkan `live-ui-batches` `VVL=0`), Release `0 B/frame`, Avalonia `--ui-smoke`, and `atlantis_runtime --gate --applies`.

## Risks & Open Questions

- **Risk:** Align/distribute must never silently mutate layout-controlled children inside `Stack`/`Grid`. **Mitigation:** Refuse or report diagnostic via existing `UiWidgetCatalog.IsLayoutControlledByParent` check before mutating any node.
- **Open Question:** None blocking; all M10.1–M10.4 acceptance criteria map directly to Blueprint Ch. 23.

## Out of Scope / Future Work

- Live LLM cloud benchmarking (deterministic local protocol/payload/tool-call benchmark harness ships here; optional real-model runs plug into the same `atlantis.ui_m10_benchmark/1` report schema later).
- In-game authoring, online multi-user collaboration, and UGC distribution.
