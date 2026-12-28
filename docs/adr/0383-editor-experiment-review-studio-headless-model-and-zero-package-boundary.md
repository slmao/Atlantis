# ADR 0383: Editor Experiment Review Studio — Headless Model & Zero-Package Boundary

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-28) alongside Spec 0349 and Plan 0349
- **Related Spec:** [Spec 0349](../specs/0349-p1b-editor-experiment-review-panel.md)

## Context

P1-A ([ADR 0381](0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md)) bridged offline `ExperimentWorkspace` snapshots to Three.js browser review, leaving desktop human reviewers inside `Atlantis.Editor` (`src/editor_app/`) without a visual studio to inspect candidate queues, protection overlays, diff deltas, and one-click Accept/Rollback.

`Atlantis.Editor` enforces strict architectural invariants: `Atlantis.Editor.Model` must remain Avalonia-free ([ADR-0137](0137-csharp-model-port-held-by-vectors.md), verified by `EditorArchitectureGuardTests`), packages are locked under `src/editor_app/allowed_packages.txt` ([ADR-0127](0127-editor-application-managed-dependency-policy.md)), and offline snapshot workspaces must remain decoupled from `atlantis_runtime` and `atlantis.remote/1` ([ADR 0365](0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) D1).

## Decision

### D1 — Headless Model Ownership in `Atlantis.Editor.Model`
- Place all experiment review state, candidate/ledger queries, protection-map projection, and action orchestration in `src/editor_app/Atlantis.Editor.Model/ExperimentReview/` with zero Avalonia assembly references.
- Connect `Atlantis.Editor.Model` to `Atlantis.Experiment.Authoring` and `Atlantis.WebExport.Authoring` solely via `<ProjectReference>` (zero new NuGet packages; `Directory.Packages.props`, `allowed_packages.txt`, and `NuGet.config` remain unchanged).

### D2 — Single Validator & In-Memory Read-Only Inspection Seams
- Add read-only `ListCandidates()` and `ListLedgerEntries()` on `ExperimentWorkspace` and pure in-memory `WebExporter.InspectWorkspaceSnapshot(...)` so the editor never re-parses `.scene.txt`, `protection.json`, or `waves.json` and never writes temporary disk bundles merely to display candidate diffs.
- Route every mutation (**Verify**, **Accept**, **Rollback**, **Propose**, **Owner Human Edit**, **Import Web Intent**) exclusively through `ExperimentWorkspace` and `WebIntentImporter`, preserving `workspace.lock`, `requestKey` idempotency, `EX_UNVERIFIED_OR_TAMPERED`, `EX_STALE_BASE_VERSION`, and `EX_ROLLBACK_CONFLICT`.

### D3 — Dedicated Avalonia Studio Window & Native 2D Protection Map
- Implement the UI as a dedicated `ExperimentReviewWindow` under `src/editor_app/Atlantis.Editor/ExperimentReview/` (matching `VfxEditorWindow`, `UiEditorWindow`, and `AnimationEditorWindow`), keeping `MainWindow*.cs` and `Panes/*.cs` strictly below the 1,500-line architecture guard ceiling.
- Render locked/writable/changed protection overlays and candidate baseline ghost vectors with a zero-dependency Avalonia 2D top-down canvas (`ExperimentProtectionMapPanel`), complementing (not embedding) P1-A's external Three.js 3D browser viewer via one-click **Export Web Bundle** and **Import Web Intent**.

## Consequences

- **Positive:** Zero new NuGet or native browser-host dependencies; deterministic `< 20 ms` in-memory candidate diffing; full headless testability (`ER-01`–`ER-08`) without GPU or live runtime; single validator across CLI, MCP, Web review, and Desktop Editor.
- **Negative / Trade-offs:** The in-editor protection map is 2D top-down rather than an embedded 3D WebGL view; reviewers wanting full 3D orbit/gizmo inspection click **Export Web Bundle** to open P1-A's Three.js shell.
- **Neutral:** `src/editor_app/` remains Windows-only (`ATLANTIS_BUILD_EDITOR_APP AND WIN32`), so Linux headless CI stays unchanged and green.

## Alternatives Considered

- **Embed WebView2 / CEF inside `Atlantis.Editor`:** Rejected — violates zero-new-package policy and adds heavy native platform packaging burden.
- **Route offline workspace review through `atlantis_runtime --listen` (`atlantis.remote/1`):** Rejected — couples offline immutable snapshot governance to live runtime sessions, violating ADR 0365 D1.
