# ADR 0305: UI-M10 Batch Authoring, Task-Scoped Context Projection, Per-Document Review Handoff & Benchmark Schema

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0268 + Plan 0268 review)
- **Related Spec:** [Spec 0268](../specs/0268-ui-m10-authoring-and-ai-efficiency.md)

## Context

Blueprint Ch. 23 (UI-M10) optimizes human batch editing, AI task-scoped context and repair, multi-document review/handoff, and regression/cost measurement on top of the verified UI-M9 `RpgInventory` baseline (Spec 0267, ADR 0304). Four architectural constraints apply:
1. **Closed 9-tool `ui.*` MCP tier (ADR 0285):** Adding extra MCP tools increases model selection error and violates existing MCP contract tests.
2. **Per-document single-writer authority (ADR 0282/0290):** Each UI document has its own revision, locks, and undo history; multi-document review cannot weaken per-document OCC or bypass shared-template protection.
3. **Zero runtime/native churn (ADR 0278/0304):** `Atlantis.Ui.Core`, C++ runtime, Vulkan backend, C ABI, and NuGet dependencies must stay untouched so M9's `0 B/frame` and `VVL=0` guarantees hold unchanged.
4. **Reproducible efficiency verification:** Paired M9->M10 comparisons require versioned inputs, explicit failure retention in denominators, and strict zero-violation asset-protection counters.

## Decision

1. **Pure Authoring-Layer Batch Transactions (`UiBatchEditOperations`):** Multi-select align, distribute, batch property/part-override/binding edits, and selected-instance component replacement live in `Atlantis.Ui.Authoring` and compile down to one atomic `UiCommitRequest` per document. Inherited vs overridden values are projected without mutating `Atlantis.Ui.Core`; **1 Undo per document** restores the pre-batch document atomically.
2. **Additive Task-Scoped Context Inside Existing `ui.describe`:** Keep the closed 9-tool `ui.*` MCP tier intact. `ui.describe` gains optional additive parameters (`document`, `focusNodes`, `taskGoal`, `includeLayout`, `viewports`) that emit a compact `taskContext` block (focus subtree, locks, scope ceiling, referenced component digests/overrides, compatible typed ports, layout rects/size-sources, active diagnostics) while `{}` preserves full backward compatibility. `UiAutoRepairEngine` gains narrow-screen clip/width repair and structured `UiRepairFailureHandoff` records without relaxing lock/scope/budget limits.
3. **Per-Document Review Queue & Separate Shared-Template Gate (`UiReviewHandoffQueue` + `AllowSharedTemplateWrites`):** Multi-document edits are staged as independent `(DocumentId, GroupId)` proposals carrying per-document `BaseRevision`/`BaseFileDigest` preconditions, semantic diffs, 4-viewport before/after comparisons, affected instances/assets, and independent `Accept`/`Reject`/`Undo`/`Redo`. Editing a shared component template is gated behind a separate `UiSessionPolicy.AllowSharedTemplateWrites` flag (default `false`), never implied by document draft authorization.
4. **Versioned 4-Category Benchmark & Cost Schema (`atlantis.ui_m10_benchmark/1`):** `UiEfficiencyBenchmark` (exposed via `Atlantis.Ui.Cli benchmark`) runs fixed Menu, HUD, Scoped-AI, and RPG Inventory tasks across `ManualOnly`, `AiDraftThenHumanHandoff`, and `ScopedAiAutoEdit`, compares paired metrics against `examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json`, preserves failure & human-correction samples in denominators, reports `costPerSuccessfulTask` (`"uncomputable"` at 0 successes), and enforces `0` across all 6 asset-protection counters.

## Consequences

### Positive

- Zero changes to `Atlantis.Ui.Core`, native engine, shaders, C ABI, NuGet packages, or the 9-tool MCP surface.
- Eliminates repeated per-node edits/undos for designers and cuts unnecessary schema/port token bloat for AI agents on scoped tasks.
- Enforces strict per-document isolation and shared-template safety during multi-document AI/human review handoff.
- Produces auditable, version-controlled M9->M10 paired metrics in `examples/csharp/RpgInventory/baselines/m10_efficiency_report.json`.

### Negative / Trade-offs

- Multi-document review proposals cannot commit atomically across two files in one transaction; by design, each document verifies its own revision/locks independently so a concurrent edit in doc B never blocks or corrupts doc A.
- Local offline benchmark token/cost metrics use deterministic payload-byte/token estimators alongside exact tool-call/op/latency measurements; external cloud-model billing remains pluggable rather than hardcoded.

## Alternatives Considered

- **Add new MCP tools (`ui.batch_edit`, `ui.get_context`, `ui.review_queue`):** Rejected; breaks ADR 0285's closed 9-tool tier and duplicates existing atomic transaction primitives.
- **Cross-document single global revision lock:** Rejected; violates Blueprint Ch. 23 M10.3's requirement for independent per-document precondition checks and selective accept/reject.
- **Store review proposals inside `.ui.json` files:** Rejected; pollutes runtime-loaded screen JSON and risks breaking `T01` byte-identical serialization round-trip. Proposals stay ephemeral in authoring session memory.
