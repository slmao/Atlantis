# Spec 0349: P1-B — Avalonia Editor Experiment Review Studio, Protection Overlays & One-Click Accept/Rollback

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-28
- **Related Plan(s):** [Plan 0349](../plans/0349-p1b-editor-experiment-review-panel.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-28), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0383](../adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (Accepted)

## Summary

Deliver **P1-B** ([Spec 0347](0347-p1a-threejs-web-exporter-and-fast-ci.md) Out of Scope / Future Work): add an **Experiment Review Studio** to `Atlantis.Editor` (`src/editor_app/`) backed by a strictly Avalonia-free headless workspace model (`Atlantis.Editor.Model.ExperimentReview`) so human reviewers can open any `ExperimentWorkspace`, inspect active versions/ledger history and AI candidate queues, visualize locked/writable protection boundaries and candidate entity/wave deltas in an interactive 2D protection map, trigger one-click **Verify / Accept / Rollback** or explicit owner human overrides, and bridge directly to P1-A's `export-web` / `import-web-intent` loop — with zero new NuGet packages, zero duplicate validators, and zero C++ engine or runtime changes.

## Motivation / Problem Statement

P0-B (`Atlantis.Experiment.Authoring`) and P1-A (`Atlantis.WebExport.Authoring`) established immutable snapshot isolation, CLI/MCP controls, and static Three.js browser review, but desktop reviewers inside `Atlantis.Editor` still lack a native studio to inspect candidate diffs, see red/teal protection overlays, resolve stale candidates after human edits, or execute safe one-click **Accept / Rollback** without dropping to CLI commands.

## Goals

- Provide a headless, strictly Avalonia-free `ExperimentReviewWorkspaceModel` in `Atlantis.Editor.Model` delegating 100% of state transitions and validation to `ExperimentWorkspace`, `WebExporter`, and `WebIntentImporter`.
- Add read-only workspace inspection helpers (`ExperimentWorkspace.ListCandidates`, `ExperimentWorkspace.ListLedgerEntries`, and in-memory `WebExporter.InspectWorkspaceSnapshot`) avoiding file I/O duplication or secondary scene/protection parsers.
- Ship a cohesive Avalonia **Experiment Review Studio** window (`ExperimentReviewWindow`) matching `VfxEditorWindow` / `UiEditorWindow` conventions, accessible from `MainWindow` (`Window` menu + Command Palette) and `--experiment-review [workspace-dir]`.
- Visualize locked (`#E05252`), writable (`#2EC4B6`), and candidate-changed (`#F59E0B` with baseline ghost vectors) entities plus wave pulse deltas, and surface `EX_UNVERIFIED_OR_TAMPERED`, `EX_STALE_BASE_VERSION`, and `EX_ROLLBACK_CONFLICT` verbatim without mutating active state.
- Keep zero new NuGet packages (`check_editor_app_packages.cmake` green), preserve `EditorArchitectureGuardTests` (`Atlantis.Editor.Model` zero Avalonia refs; `MainWindow*.cs` / `Panes/*.cs` <= 1,500 lines), and keep Linux headless CI untouched and green.

## Non-Goals

- Zero edits to C++ `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `ValidatedSceneData`, `NuGet.config`, `allowed_packages.txt`, `Directory.Packages.props`, or `.github/workflows/linux-ci.yml`.
- No embedded WebView / CEF / Chromium browser inside Avalonia (P1-A static Three.js bundles open via external export + browser).
- No live Vulkan viewport mutation or bypassing `workspace.lock` / `TidefrontOracle` verification gates.
- No cross-game `Atlantis.Rules.Core` extraction or second game slice (deferred to P1-C).

## Requirements

### Functional

- **R1 — Read-Only Authoring Inspection Seams:**
  - `ExperimentWorkspace` adds read-only `ListCandidates()` (`WorkspaceResult<IReadOnlyList<CandidateManifest>>`, sorted deterministically by `CandidateId`) and `ListLedgerEntries()` (`WorkspaceResult<IReadOnlyList<LedgerEntry>>`, chronological).
  - `WebExporter` adds pure in-memory `InspectWorkspaceSnapshot(ExperimentWorkspace, int? version = null, string? candidateId = null, int? compareBaseVersion = null)` returning `WorkspaceResult<WebSnapshotInspection>` (`WebObjectMapDocument` + optional `WebDiffOverlayDocument`) reusing the exact export pipeline without writing disk artifacts.

- **R2 — Headless `ExperimentReviewWorkspaceModel` (`src/editor_app/Atlantis.Editor.Model/ExperimentReview/`):**
  - Zero Avalonia assembly references (enforced by `EditorArchitectureGuardTests`).
  - Opens/initializes/refreshes an `ExperimentWorkspace`; exposes active version (`vN` + digests), chronological ledger timeline (`init` / `accept` / `human_edit` / `rollback`), candidate queue with computed `IsStale` (`baseVersion != activeVersion`), selected entity protection metadata, and selected candidate `WebDiffOverlayDocument`.
  - Computes deterministic `ExperimentProtectionOverlayModel` (normalized XZ bounds, parent-child edges, per-entity markers with `ProtectionMode`, lock reasons, `AllowedFields`, changed flag, and baseline ghost world coordinates when a candidate modifies an entity).
  - Operations delegate strictly to `ExperimentWorkspace` / `WebExporter` / `WebIntentImporter` and return structured `ExperimentReviewActionResult(Ok, Code, Message, RefreshedActiveVersion?)`:
    - `VerifyCandidate(candidateId, oracleDllPath)` → `VerifyCandidateWithOracle`
    - `AcceptCandidate(candidateId, requestKey?)` → `AcceptCandidate` (blocked if unverified, tampered, or stale)
    - `RollbackToVersion(targetVersion, requestKey?)` → `RollbackTo` (preserves active state on `EX_ROLLBACK_CONFLICT`)
    - `ProposeWritableEntityEdit(entityGuid, pos?, rot?, scale?)` → `ProposeScenePatch`
    - `CommitHumanTransformEdit(entityGuid, pos?, rot?, scale?, requestKey?)` → owner-only `ApplyHumanEdit` (advances `vN+1`, marking older candidates stale)
    - `ExportWebBundle(outDir, version?, candidateId?, threeModuleBase?)` → `WebExporter.ExportFromWorkspace`
    - `ImportWebIntentFile(intentPath, asHuman, requestKey?)` → `WebIntentImporter.ProposeFromIntent` or `ApplyHumanIntent`

- **R3 — Avalonia Experiment Review Studio Shell (`src/editor_app/Atlantis.Editor/ExperimentReview/`):**
  - Dedicated 3-pane `ExperimentReviewWindow` + `ExperimentReviewTheme` + `ExperimentProtectionMapPanel` + `ExperimentReviewInspectorPanel`:
    - **Top bar:** Open Workspace, Init from Project, Refresh, active `vN` + short content digest pill, status/error banner (verbatim error code + message).
    - **Left pane:** Version & Ledger history list (with one-click **Rollback** to selected historical version) + Candidate queue (showing `PENDING` / `VERIFIED_PASS` / `VERIFIED_FAIL` / `STALE` pills + one-click **Verify** and **Accept** buttons; **Accept** enabled only when `VERIFIED_PASS && !IsStale`).
    - **Center pane (`ExperimentProtectionMapPanel`):** Interactive 2D top-down protection & candidate-diff canvas plotting all nodes at world `(x, z)`, parent-child links, red lock indicators on locked entities/ancestors, teal writable highlights, amber candidate delta arrows + baseline ghost markers, and click-to-select entity sync.
    - **Right pane (`ExperimentReviewInspectorPanel`):** Selected entity GUID, protection mode, lock rules, numeric TRS fields (writable entities offer **Propose Edit** and **Owner Commit**; locked entities disable proposal and require explicit **Owner Override** toggle to invoke `ApplyHumanEdit`), candidate entity/wave pulse diff summary, and **Export Web Bundle** / **Import Web Intent** actions.
  - Integrated cleanly into `MainWindow` via `MainWindow.Menus.cs` (`Window → Experiment Review`), `MainWindow.CommandPalette.cs` (`studio.experiment_review`), `MainWindow.ProjectWorkflow.cs` (`OpenExperimentReviewWindow()`), and `Program.cs` (`--experiment-review [workspace-dir]`).

- **R4 — Package, Governance & Architecture Compliance:**
  - Zero new NuGet packages (`Directory.Packages.props`, `allowed_packages.txt`, `NuGet.config` untouched); only `<ProjectReference>` + locked `"type": "Project"` entries in `src/editor_app/**/packages.lock.json` (`check_editor_app_packages.cmake` + negative checks pass).
  - `tests/csharp/check_csharp_rules.cmake` and `EditorArchitectureGuardTests` pass 100% (no `MainWindow*.cs` or `Panes/*.cs` exceeds 1,500 lines; `Atlantis.Editor.Model` stays Avalonia-free; `ExperimentWorkspace.ForbiddenPublishedBinaries` unchanged and clean).

### Non-functional

- **Responsiveness:** `Refresh()` and `SelectCandidate()` complete in `< 20 ms` on `Tidefront` (pure in-memory inspection; zero disk export required for previewing diffs).
- **Safety:** Every destructive or state-changing action carries deterministic/explicit `requestKey` idempotency and never silently bypasses `TidefrontOracle` or human-edit rollback conflict checks.

## Architectural Impact

**Yes** — recorded in [ADR 0383](../adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md) (`Proposed`). Connects `Atlantis.Editor.Model` (headless) to `Atlantis.Experiment.Authoring` and `Atlantis.WebExport.Authoring` via project references only, adds a dedicated `ExperimentReview` Avalonia studio shell under `src/editor_app/Atlantis.Editor/`, and adds two read-only query helpers on `ExperimentWorkspace` plus one in-memory snapshot inspector on `WebExporter`. Zero native C++, RHI, Vulkan, `Atlantis.Engine`, `atlantis.remote/1`, or NuGet changes.

## Alternatives Considered

- **Embed a Chromium/WebView2 host inside `Atlantis.Editor` to render P1-A's Three.js viewer directly:** Rejected — adds heavy native OS/NuGet packaging dependencies and breaks `allowed_packages.txt` zero-new-package discipline; a lightweight Avalonia 2D protection/diff map plus one-click `Export Web Bundle` / `Import Web Intent` stays zero-dependency and instant.
- **Add new `atlantis.remote/1` RPCs to query offline workspaces via `atlantis_runtime`:** Rejected — violates [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) D1 (offline workspaces are completely decoupled from `atlantis_runtime`).

## Testing & Verification Plan

1. `Atlantis.Editor.Tests` (`ER-01`–`ER-08`, invoked inside `--repo` and standalone `--experiment-review`):
   - `ER-01`: Open/init workspace, ledger timeline projection, and 16-node protection overlay projection (`5` locked, `2` writable, exact world XZ bounds).
   - `ER-02`: Candidate selection builds live `WebDiffOverlayDocument` (buoy TRS delta + 12 moved spawns / 2 pulses) and marks changed entity + baseline ghost vector in `ExperimentProtectionOverlayModel`.
   - `ER-03`: Unverified candidate accept refused (`EX_UNVERIFIED_OR_TAMPERED`); `VerifyCandidate` via `TidefrontOracle` → `VERIFIED_PASS` → one-click `AcceptCandidate` commits monotonic `v2`.
   - `ER-04`: Owner `CommitHumanTransformEdit` on locked `turret_0` commits `v3` and immediately marks older candidates `IsStale = true`.
   - `ER-05`: `RollbackToVersion(1)` across overlapping human edit returns `EX_ROLLBACK_CONFLICT` leaving active version unchanged; clean non-overlapping rollback commits monotonic `vN+1`.
   - `ER-06`: `ExportWebBundle` → `ImportWebIntentFile` round-trip (propose-only `PENDING`, stale `EX_STALE_BASE_VERSION`, locked `EX_LOCKED_ENTITY`, and owner `asHuman` commit).
   - `ER-07`: `EditorArchitectureGuardChecks` passes (zero Avalonia refs in `Atlantis.Editor.Model`, line-count caps intact) + Avalonia `ExperimentReviewWindow` / `ExperimentProtectionMapPanel` / `ExperimentReviewInspectorPanel` construction & binding smoke.
   - `ER-08`: Existing `Atlantis.Editor.Tests --repo`, `Atlantis.WebExport.Tests`, `Atlantis.Experiment.Tests`, and `Atlantis.Mcp.Tests --experiment-mcp` pass 100%.
2. `check_editor_app_packages.cmake` + `src/editor_app/tests/check_policy_negative.cmake` and `tests/csharp/check_csharp_rules.cmake` pass 100%.
3. `atlantis_runtime --gate --applies` returns `{"applies":false,"matched":[]}` and docs hygiene passes clean.

## Risks & Open Questions

- **Oracle path discovery inside GUI:** `VerifyCandidate` accepts an explicit `oracleDllPath` (auto-discovered relative to workspace/repo build output when omitted, with a browse/input field in the window toolbar) so desktop reviewers work seamlessly across Debug/Release/relocated SDK layouts.

## Out of Scope / Future Work

- **P1-C:** Cross-game `Atlantis.Rules.Core` extraction (once a second vertical slice shares semantics) and M5-identified rebase-diff / pulse-detail authoring diagnostics.
- Linux desktop Avalonia Editor support (deferred to Stage 2 Linux desktop Spec per `AGENTS.md`).
