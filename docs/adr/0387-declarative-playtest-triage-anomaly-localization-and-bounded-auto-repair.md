# ADR 0387: Declarative Playtest Triage, Anomaly Localization & Bounded Auto-Repair Inside `Atlantis.Experiment.Authoring`

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-29) alongside Spec 0353 and Plan 0353
- **Related Spec:** [Spec 0353](../specs/0353-p2a-automated-ai-playtest-and-triage.md)

## Context

After completing P1 ([ADR 0381](0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md), [ADR 0383](0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md), [ADR 0385](0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md)), Atlantis has deterministic snapshot workspaces, multi-game `Atlantis.Rules.Core`, Three.js browser review, and an Avalonia Experiment Review Studio. Phase 02 Stage 1 (P2-A) must close the automated AI playtest critique loop so broken candidates produce localized defects and bounded repair proposals without weakening single-validator protection guarantees or expanding NuGet/CMake complexity.

## Decision

### D1 — Cohesive Placement Inside `Atlantis.Experiment.Authoring`
- Implement `PlaytestModels` and `PlaytestTriageEngine` inside `src/csharp/Atlantis.Experiment.Authoring/` rather than introducing another authoring `.csproj`.
- This preserves existing zero-NuGet and runtime-exclusion guards (`check_csharp_rules.cmake`, `ForbiddenPublishedBinaries`), avoids redundant lockfile/CMake churn across `src/mcp/` and `src/editor_app/`, and keeps `ExperimentWorkspace` as the single authoritative entry point.

### D2 — Digest-Safe Sidecar Triage Artifact & Runtime Trace Ingestion
- Persist candidate triage reports (`atlantis.playtest_triage/1`) at `candidates/cand_<id>/playtest_triage.json` and exclude `"playtest_triage.json"` in `WorkspaceIO.MetadataFileNames` alongside `candidate_manifest.json` and `verification_receipt.json`, ensuring running playtest evaluation never invalidates candidate content digests or `FrozenTemplateFiles`.
- Support optional ingestion of existing `Atlantis.Engine` `atlantis.playtest_trace/1` JSON reports to unify static/schedule/spatial checks with live/headless runtime assertion failures into one localized anomaly stream.

### D3 — Strictly Bounded, Propose-Only Auto-Repair
- `ProposeAutoRepairCandidate` synthesizes deterministic schedule/spatial repairs strictly within `prot.EditableWindow` and `prot.WritableEntities`, and submits them exclusively through `ExperimentWorkspace.ProposeCombinedPatch`.
- Auto-repair never mutates the source candidate, never touches locked entities/ancestors/protected groups, never auto-accepts, and refuses stale bases (`EX_STALE_BASE_VERSION`) or over-constrained specs (`EX_REPAIR_INFEASIBLE`) explicitly.
- Exposed over MCP as read-only `experiment.playtest` and propose-only `experiment.auto_repair` (closed surface 10 → 12 tools).

## Consequences

- **Positive:** Closes the AI iterative critique/repair loop across CLI, MCP, and Avalonia Editor with `< 20 ms` evaluation, zero new NuGet packages, zero lockfile changes, and zero C++/engine churn; works identically on `Tidefront` and `SignalOutpost`.
- **Negative / Trade-offs:** Built-in auto-repair covers bounded schedule pacing and writable-entity bounds/clearance repairs rather than arbitrary creative gameplay redesigns (which remain the external AI agent's responsibility).
- **Neutral:** `TidefrontOracle` verification and human `accept` remain mandatory gates before any repaired candidate becomes active `vN+1`.

## Alternatives Considered

- **Split into a standalone `Atlantis.Playtest.Authoring` library:** Rejected — adds unnecessary project/lockfile/CMake overhead for ~450 LOC tightly coupled to `ExperimentWorkspace` internals.
- **Let `experiment.auto_repair` mutate the broken candidate in place or auto-accept:** Rejected — violates immutable candidate provenance and human/oracle gating (ADR 0365).
