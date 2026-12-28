# Plan 0349: P1-B — Avalonia Editor Experiment Review Studio, Protection Overlays & One-Click Accept/Rollback

- **Spec:** [Spec 0349](../specs/0349-p1b-editor-experiment-review-panel.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-28) alongside Spec 0349 and ADR 0383, authorizing implementation through verification and review-ready PR

## Objective

Implement P1-B per [Spec 0349](../specs/0349-p1b-editor-experiment-review-panel.md) and [ADR 0383](../adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md): read-only inspection seams on `ExperimentWorkspace` / `WebExporter`, Avalonia-free `ExperimentReviewWorkspaceModel` in `Atlantis.Editor.Model`, Avalonia `ExperimentReviewWindow` studio shell in `Atlantis.Editor`, and headless + UI verification tests (`ER-01`–`ER-08`).

## Milestones / Task Breakdown

1. **M1 — Read-Only Authoring Inspection Seams (`R1`):**
   - Add `ListCandidates()` and `ListLedgerEntries()` to `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs`.
   - Add `WebSnapshotInspection` record and in-memory `WebExporter.InspectWorkspaceSnapshot(...)` in `src/csharp/Atlantis.WebExport.Authoring/`.

2. **M2 — Headless `ExperimentReviewWorkspaceModel` & Protection Overlay Projection (`R2, R4`):**
   - Wire `<ProjectReference>` to `Atlantis.Experiment.Authoring` and `Atlantis.WebExport.Authoring` in `src/editor_app/Atlantis.Editor.Model/Atlantis.Editor.Model.csproj`, update `src/editor_app/CMakeLists.txt` target dependencies/inputs, and update `"type": "Project"` entries in `src/editor_app/**/packages.lock.json` (zero NuGet packages added).
   - Implement `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewModels.cs` and `ExperimentReviewWorkspaceModel.cs` (strictly Avalonia-free).

3. **M3 — Avalonia Experiment Review Studio UI & MainWindow Integration (`R3, R4`):**
   - Implement `src/editor_app/Atlantis.Editor/ExperimentReview/`: `ExperimentReviewTheme.cs`, `ExperimentProtectionMapPanel.cs`, `ExperimentReviewInspectorPanel.cs`, and `ExperimentReviewWindow.cs`.
   - Wire menu (`MainWindow.Menus.cs`), command palette (`MainWindow.CommandPalette.cs`), studio opener (`MainWindow.ProjectWorkflow.cs`), and direct launch flag `--experiment-review [workspace-dir]` (`Program.cs`).

4. **M4 — Headless & UI Verification Suite (`ER-01`–`ER-08`) (`R1–R4`):**
   - Add `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs` and register it in `Program.cs` (both in default `--repo` run and standalone `--experiment-review` flag).

5. **M5 — Full Verification, Docs Sync & Review-Ready PR (`R1–R4`):**
   - Execute verification checklist below, confirm zero unintended repo/C++ diffs, update `docs/specs/README.md`, and open review-ready PR linking Spec 0349, Plan 0349, and ADR 0383.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0349-p1b-editor-experiment-review-panel.md`
  - `docs/plans/0349-p1b-editor-experiment-review-panel.md`
  - `docs/adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md`
  - `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewModels.cs`
  - `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewTheme.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentProtectionMapPanel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewInspectorPanel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewWindow.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs`
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExportModels.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExporter.cs`
  - `src/editor_app/CMakeLists.txt`
  - `src/editor_app/Atlantis.Editor.Model/Atlantis.Editor.Model.csproj`
  - `src/editor_app/Atlantis.Editor.Model/packages.lock.json`
  - `src/editor_app/Atlantis.Editor/packages.lock.json`
  - `src/editor_app/Atlantis.Editor/MainWindow.Menus.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.CommandPalette.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`
  - `src/editor_app/Atlantis.Editor/Program.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/packages.lock.json`

## Sequencing & Dependencies

`M1` (read-only seams) → `M2` (headless model + lockfiles) → `M3` (Avalonia studio + MainWindow wiring) → `M4` (`ER-01`–`ER-08` tests) → `M5` (full verification & PR).

## Verification Checklist

- [ ] Governance & package policies (`R4`): `tests/csharp/check_csharp_rules.cmake`, `cmake/check_editor_app_packages.cmake` (default `src/editor_app` + negative test `src/editor_app/tests/check_policy_negative.cmake`) pass 100%.
- [ ] Build (`R1–R4`): Release builds of `Atlantis.Experiment.Authoring`, `Atlantis.WebExport.Authoring`, `Atlantis.Editor.Model`, `Atlantis.Editor`, and `Atlantis.Editor.Tests` succeed with 0 warnings, 0 errors.
- [ ] Experiment Review suite (`R1–R3`): `Atlantis.Editor.Tests --experiment-review` passes `ER-01`–`ER-08` (including `TidefrontOracle` verify → accept, human override staleness, `EX_ROLLBACK_CONFLICT`, Web bundle/intent round-trip, and Avalonia UI panel construction).
- [ ] Existing regressions (`R4`): `Atlantis.Editor.Tests --repo` (incl. `EditorArchitectureGuardChecks`), `Atlantis.WebExport.Tests`, `Atlantis.Experiment.Tests`, and `Atlantis.Mcp.Tests --experiment-mcp` pass 100%.
- [ ] Performance gate & scope isolation: `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`; zero C++, shader, `Atlantis.Engine`, `NuGet.config`, or `official_30_rounds.json` changes.
- [ ] Docs hygiene: `git diff --check`, LF CI check, and relative Markdown link check pass with 0 broken links.

## Rollback Plan

Revert the PR cleanly; all new functionality is additive inside `src/editor_app/` plus three read-only inspection helpers on authoring libraries, with zero persistent schema or runtime changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: no native GPU/shader/render-graph changes, so native image-regression goldens and Vulkan Validation Layers are unaffected (N/A with explicit justification).
