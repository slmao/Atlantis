# Spec 0275: UI M10-R Batch C — Window Multi-Select, Component Part Describe, MCP Review Staging, Benchmark Integrity & Cross-Frame Vulkan/Package Verification

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-22
- **Related Plan(s):** [Plan 0275](../plans/0275-ui-m10r-batch-c-editor-mcp-bench-packages.md)
- **Approval:** slmao, 2026-12-22 (joint Spec 0275 + ADR 0312 + Plan 0275 sign-off)
- **Related ADR(s):** [ADR 0312](../adr/0312-ui-window-multiselect-part-describe-review-staging-and-benchmark-integrity.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Closes the final M10-R review batch (**M10-R5** + **M10-R6**: `P1-07`–`P1-11`): wires end-to-end window-level multi-selection and batch editing across Hierarchy, Canvas, and Inspector (`P1-07`); resolves expanded component parts (`instance/part`) and invalid focus targets cleanly in `ui.describe` (`P1-08`); adds an explicit opt-in preview-to-review staging path on `ui.preview_diff` wired into the Editor's live `Review` drawer without expanding the closed 9-tool `ui.*` MCP tier (`P1-09`); enforces M9 baseline digest verification, real sequential-vs-batch replay measurement, and Manual-vs-AI metric separation in `UiEfficiencyBenchmark` (`P1-10`); and upgrades `LiveUiBatchesModule` to a real cross-frame Vulkan capture/reload harness alongside 3-package (`RuinsAdventure`, `TimedRacing`, `RpgInventory`) standalone offline replay verification (`P1-11`).

## Motivation / Problem Statement

The `ae29bfe` M10-R audit identified five remaining P1 gaps across Editor UX, MCP collaboration, benchmarking, and end-to-end GPU/packaging evidence:
1. **`P1-07`:** `UiEditorWorkspaceModel` implements multi-select (`_selectedNodeIds`) and atomic batch operations, but `UiHierarchyPalettePanel` and `UiCanvasControl` ignore `Ctrl`/`Shift` click modifiers and only highlight single `SelectedNodeId`, while `UiInspectorPanel` only calls `GetSelectedInspector()` and never renders `GetBatchInspector()`.
2. **`P1-08`:** In `UiAuthoringServer.WriteScopedDescribe`, `doc.Root.FindNode(fid)` misses expanded component parts (`equipWeaponSlot/title`), silently dropping them and returning `ok: true` with empty `nodes: []` and empty `layout` nodes.
3. **`P1-09`:** `ui.preview_diff` only returns a transient diff result and never connects to `UiReviewHandoffQueue`, leaving `Review` staging unreachable from external AI/MCP clients.
4. **`P1-10`:** `UiEfficiencyBenchmark` silently falls back to a synthetic baseline label when `m9_inventory_baseline.json` is missing and hardcodes `sequentialTxBaseline = 2; atomicBatchTxM10 = 1` (`50%`) without executing a real sequential baseline replay or verifying baseline digests.
5. **`P1-11`:** `LiveUiBatchesModule` executes M8.1–M9 inside a single `OnUpdate` call and immediately clears batches and exits before any frame is rendered by Vulkan or captured as before/after PNGs; standalone packaging + offline replay parity must cover all 3 official packages (`RuinsAdventure`, `TimedRacing`, `RpgInventory`).

## Goals

- Deliver seamless `Ctrl`/`Shift` multi-select, multi-node canvas highlight, mixed-value batch Inspector, align/distribute controls, locked-target whole-group refusal, and 1-Undo per document in the Avalonia UI Editor (`P1-07`).
- Make `ui.describe` resolve authored nodes, component instances, and expanded component parts identically for implicit active-selection and explicit `focusNodes`, without elevating part permissions or silently dropping missing focus targets (`P1-08`).
- Connect `ui.preview_diff` (opt-in `stageForReview`) through `UiAuthoringServer` into the Editor's shared `UiReviewHandoffQueue` while preserving the closed 9-tool `ui.*` MCP tier (`P1-09`).
- Ensure `UiEfficiencyBenchmark` verifies baseline integrity (`comparable` vs. `incomparable` without fabricated improvements), measures real sequential-vs-batch transaction/undo/tool receipts, and reports Manual vs. AI latency, context bytes, estimated tokens, and cost status separately (`P1-10`).
- Capture real cross-frame Vulkan before/after PNGs (`VVL = 0`) and cross-frame 200-reload GPU lifecycle evidence across `RuinsAdventure`, `TimedRacing`, and `RpgInventory`, plus standalone package + offline parity verification for all 3 packages (`P1-11`).

## Non-Goals

- Adding a 10th `ui.*` MCP tool (closed 9-tool tier per ADR 0285 / Spec 0268 remains strictly 9 tools).
- Native C++ `Platform` / C ABI v1.13 XInput gamepad and Win32 IME forwarding (deferred to a separate Spec).
- Any C++, shader, C ABI, or NuGet dependency changes.

## Requirements

### Functional

- **R1 (`P1-07` Window Multi-Select & Batch Edit):**
  - `UiHierarchyPalettePanel` handles plain click (single select), `Ctrl+Click` (toggle via `ToggleSelectNode`), and `Shift+Click` (contiguous visible-hierarchy range select via `SelectNodeRange`), highlighting all `SelectedNodeIds` with primary focus distinction.
  - `UiCanvasControl` handles `Ctrl+Click` / `Shift+Click` on hit nodes, draws selection borders around every node in `SelectedNodeIds` (with primary handle chrome on `SelectedNodeId`), and supports multi-selection without breaking single-node drag/resize.
  - `UiInspectorPanel` switches to a dedicated Batch Inspector view whenever `SelectedNodeIds.Count > 1` using `GetBatchInspector()`: shows selected count & types, mixed-value indicator (`— mixed —`), batch property edit (`BatchSetProperty`), batch override reset (`BatchResetProperty`), batch data binding (`BatchBindData`), Align (`Left`/`CenterX`/`Right`/`Top`/`CenterY`/`Bottom`) & Distribute (`H`/`V`) buttons, and batch component instance replace (`BatchReplaceComponent`) when component instances are selected.
  - Any locked or parent-layout-controlled target inside a multi-select batch refuses the entire group atomically (`0` partial mutations); every successful multi-node batch commits as 1 transaction / 1 Undo step per document.
- **R2 (`P1-08` Scoped `ui.describe` Component Part Resolution):**
  - `UiAuthoringServer.WriteScopedDescribe` resolves each focus target via `doc.Root.FindNode(fid)` first and falls back to `UiComponentResolver.TryResolveExpandedPart(...)` for expanded component parts (`instance/part`).
  - For an expanded component part, emit its `id` (`instance/part`), `isComponentPart: true`, `parentInstanceId`, `partId`, `type`, `componentSpecifier`, `componentVersion`, `componentDigest`, overridable/exposed properties (`overridableProps`), current local overrides vs. effective values, effective authorization (`aiWriteAuthorized`, computed strictly for that part — never elevating part scope to its parent instance or sibling parts), and resolved per-viewport layout rect inside `layout`.
  - For a component instance, also include `componentVersion`, `componentDigest`, declared `parts`, and expanded part rects in `layout`.
  - Implicit active selection (Editor selecting `equipWeaponSlot/title` with omitted `focusNodes`) and explicit `focusNodes: ["equipWeaponSlot/title"]` produce identical node/part/layout payloads.
  - When explicit `focusNodes` contains any unresolvable ID, return `ok: false` with structured `UiErrorCode.NodeNotFound` diagnostics (never silently returning `ok: true` with `nodes: []`).
- **R3 (`P1-09` Formal Preview-to-Review Staging via `ui.preview_diff`):**
  - Keep the closed 9-tool `ui.*` MCP tier unchanged; add optional additive inputs to `ui.preview_diff` (`UiToolRegistry` + `UiAuthoringServer.HandlePreviewDiff`): `stageForReview` (bool, default `false`), `groupId` (string, optional), `summary` (string, optional), and `touchesSharedTemplate` (bool, default `false`).
  - Plain `ui.preview_diff` (`stageForReview` false/omitted) writes `0` revisions and stages `0` review proposals; `stageForReview: true` writes `0` revisions to the document and stages a `UiReviewProposal` (capturing `baseRevision`, `baseDocumentDigest`, `groupId`, semantic `diff`, 4-viewport `viewportDeltas`, `affectedInstanceIds`, `referencedAssets`, and `diagnostics`) in the shared `UiReviewHandoffQueue`, returning `stagedProposal` in the response JSON.
  - `UiAuthoringServer` accepts a shared `UiReviewHandoffQueue` (injected by `UiEditorWorkspaceModel.StartLoopbackServer`) and fires `ReviewProposalStaged` outside `_writerLock`; `UiEditorWorkspaceModel` marshals notifications onto the UI thread so `UiBottomDrawerPanel`'s `Review` tab updates immediately with `Accept`, `Reject`, `Undo`, `Redo`, `Rebase`, stale-revision conflict detection (`StaleRevision` on concurrent human edit), and the separate `AllowSharedTemplateWrites` toggle.
- **R4 (`P1-10` Benchmark Baseline Integrity & Real Measured Metrics):**
  - `UiEfficiencyBenchmark.RunSuite` verifies `m9_inventory_baseline.json` existence, schema (`atlantis.ui_m9_baseline/1`), and `ItemSlot@1.0.0` digest against the loaded project catalog. When missing or mismatched, mark `Comparable = false` (`comparisonStatus: "incomparable"` with explicit `incomparableReason`) and set all improvement percentages to `null` (never fabricating numbers).
  - Replace hardcoded `sequentialTxBaseline = 2; atomicBatchTxM10 = 1` with actual replay execution: run the multi-node edit sequentially (1 commit & 1 undo per target) and atomically (1 batch commit & 1 undo) on isolated sessions, verifying identical post-edit document state and deriving transaction counts, undo counts, and tool-call counts strictly from actual receipts.
  - Separate **Manual** vs. **AI** sample groups (`ActorGroup`), recording measured wall-clock elapsed ms, raw context payload bytes, explicitly labeled estimated tokens (`bytes / 4`), success counts, and explicit `costStatus: "uncomputable"` whenever token pricing is unavailable or `successCount == 0`.
- **R5 (`P1-11` Cross-Frame Vulkan GPU Evidence & 3-Package Standalone Verification):**
  - Refactor `LiveUiBatchesModule` in `tests/csharp/Atlantis.Engine.Tests/Program.cs` into a cross-frame state machine that renders and captures real Vulkan before/after PNGs (`remote.Control.Step(1, pngPath)`) across advancing frame indices with `VVL == 0` for all 3 official samples (`RuinsAdventure` menu, `TimedRacing` HUD, and `RpgInventory` 1,000-item templated screen + `ConfirmDialog`), asserting non-blank output and visible pixel delta between before/after interaction states.
  - Run a real cross-frame GPU 200-reload lifecycle stage inside `LiveUiBatchesModule` verifying bounded GPU texture handles, `0` leaked GPU textures on shutdown, and `VVL == 0`.
  - Verify standalone packaging (`Atlantis.Ui.Cli build-package`) and offline source-vs-package replay parity across all 3 packages (`RuinsAdventure`, `TimedRacing`, `RpgInventory`), asserting valid `atlantis.ui_package/1` manifests, `0` `MissingGlyph`, zero Authoring/CLI/MCP/Editor binaries inside package directories, and identical replay behavior when loaded offline from the package alone.

### Non-functional

- **Thread Safety:** `UiReviewHandoffQueue` operations are synchronized so background loopback staging and UI-thread Review drawer reads never race.
- **Performance & Purity:** Zero new NuGet packages in `src/csharp/`, zero C++/shader/C ABI edits, closed 9-tool `ui.*` MCP tier preserved.
- **Compatibility:** Existing M1–M10, Batch A, and Batch B tests remain 100% green.

## Proposed Design

1. **Editor Window Multi-Select & Batch UI (`P1-07`):**
   - `UiEditorWorkspaceModel.cs`: add `SelectNodeRange(IReadOnlyList<string> orderedVisibleIds, string targetNodeId)` (maintaining anchor selection for `Shift+Click`) and preserve multi-select state cleanly across hierarchy/canvas refreshes.
   - `UiHierarchyPalettePanel.cs`: inspect `PointerPressed` modifiers (`Control` -> `ToggleSelectNode`, `Shift` -> `SelectNodeRange`, plain -> `SelectNode`), render multi-select highlight styling for every node in `SelectedNodeIds`.
   - `UiCanvasControl.cs`: inspect `PointerPressed` modifiers on hit nodes for multi-select, draw secondary selection rectangles for all selected nodes alongside primary handles on `SelectedNodeId`.
   - `UiInspectorPanel.cs`: render `BuildBatchInspector(...)` when `SelectedNodeIds.Count > 1` using `GetBatchInspector()` with Align/Distribute action bar, mixed-value property editors (`BatchSetProperty`/`BatchResetProperty`), batch data-binding row (`BatchBindData`), and batch component replace card (`BatchReplaceComponent`).
2. **Component Part Describe & Preview-to-Review Staging (`P1-08`, `P1-09`):**
   - `UiLocksAndScope.cs` & `UiAuthoringServer.cs`: resolve expanded component parts (`instance/part`) in `WriteScopedDescribe` (with non-elevating part authorization check and explicit `NodeNotFound` failure on invalid explicit `focusNodes`); accept shared `UiReviewHandoffQueue` and optional `stageForReview`/`groupId`/`summary`/`touchesSharedTemplate` on `HandlePreviewDiff`, firing `ReviewProposalStaged` outside `_writerLock`.
   - `UiReviewHandoff.cs`: add internal thread-safety lock & snapshot copies; normalize `ExpectedRevision == 0` on staging to current revision while still flagging mismatched non-zero revisions as `StaleRevision`.
   - `UiToolRegistry.cs`: add optional `stageForReview`, `groupId`, `summary`, `touchesSharedTemplate` properties to the existing `ui.preview_diff` schema and forward them to loopback `ui.previewDiff` (9 tools total unchanged).
   - `UiEditorWorkspaceModel.cs`: pass `_reviewQueue` into `UiAuthoringServer`, subscribe `ReviewProposalStaged` via `_uiDispatcher`, and expose multi-selection context cleanly.
3. **Benchmark Integrity (`P1-10`):**
   - `UiEfficiencyBenchmark.cs`: verify baseline file & component digest (`Comparable` / `IncomparableReason`), replay sequential vs. atomic batch operations against isolated sessions to measure true transaction/undo/tool counts, and emit separated Manual vs. AI sample summaries with raw bytes, estimated tokens, wall-clock ms, and explicit `costStatus`.
4. **Cross-Frame Vulkan Capture & 3-Package Standalone Parity (`P1-11`):**
   - `tests/csharp/Atlantis.Engine.Tests/Program.cs`: refactor `LiveUiBatchesModule` into a multi-frame state machine capturing real Vulkan before/after PNGs for `RuinsAdventure`, `TimedRacing`, and `RpgInventory` + cross-frame GPU 200-reload stress (`VVL == 0`); add 3-package `build-package` + offline replay parity verification test.

## Architectural Impact

**Yes** — defines additive contracts on `UiAuthoringServer` (`ui.describe` component-part resolution & explicit missing-focus errors; `ui.preview_diff` opt-in `stageForReview` integration with shared `UiReviewHandoffQueue`), `UiToolRegistry` (`ui.preview_diff` additive parameters while preserving the closed 9-tool `ui.*` tier), `UiEfficiencyBenchmark` (`Comparable`/measured-replay report schema), and `UiEditorWorkspaceModel` (`SelectNodeRange` + shared review queue wiring). Recorded in [ADR 0312](../adr/0312-ui-window-multiselect-part-describe-review-staging-and-benchmark-integrity.md). Zero C++, shader, C ABI, or NuGet changes.
