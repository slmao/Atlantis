# Plan 0353: P2-A — Automated AI Playtest Critique, Anomaly Localization & Closed-Loop Candidate Triage

- **Spec:** [Spec 0353](../specs/0353-p2a-automated-ai-playtest-and-triage.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-29) alongside Spec 0353 and ADR 0387, authorizing implementation through verification and review-ready PR

## Objective

Implement P2-A per [Spec 0353](../specs/0353-p2a-automated-ai-playtest-and-triage.md) and [ADR 0387](../adr/0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md): declarative `atlantis.playtest_spec/1` & `atlantis.playtest_triage/1` engine, deterministic schedule/spatial/runtime-trace anomaly localization, bounded policy-safe `ProposeAutoRepairCandidate`, additive CLI & MCP verbs (10 → 12 tools), Avalonia `ExperimentReviewWindow` triage integration, and Tier 1 CTest `csharp: playtest-triage` (`PT-01`–`PT-08`).

## Milestones / Task Breakdown

1. **M1 — Playtest Spec/Triage Models, Evaluator & Trace Ingestion (`R1, R2`):**
   - Add `PlaytestModels.cs` and `PlaytestTriageEngine.cs` under `src/csharp/Atlantis.Experiment.Authoring/` (strict JSON codec for `atlantis.playtest_spec/1`, schedule/spatial/protection evaluators, `atlantis.playtest_trace/1` failed-assertion ingestion, deterministic `playtest_triage.json` persistence).
   - Exclude `"playtest_triage.json"` from `WorkspaceIO.MetadataFileNames` in `WorkspaceModels.cs` so triage persistence never invalidates snapshot digests or frozen templates.

2. **M2 — Bounded Auto-Repair & Workspace Seams (`R2, R3`):**
   - Implement deterministic bounded schedule redistribution + writable-entity bounds/clearance repair synthesis in `PlaytestTriageEngine.cs` (strictly respecting `EditableWindow` and `WritableEntities`, returning `EX_REPAIR_INFEASIBLE` when over-constrained).
   - Expose `EvaluatePlaytest(...)` and `ProposeAutoRepairCandidate(...)` on `ExperimentWorkspace.cs` (propose-only via `ProposeCombinedPatch`, never modifying source candidate or active versions).

3. **M3 — Additive CLI, MCP (10 → 12 Tools) & Editor Triage UI (`R4`):**
   - Add `playtest` and `auto-repair` commands to `src/csharp/Atlantis.Experiment.Cli/Program.cs`.
   - Add `experiment.playtest` and `experiment.auto_repair` (propose-only) to `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs` (closed 12-tool surface, zero NuGet/lockfile churn).
   - Integrate `SelectedPlaytestTriage`, `RunPlaytest`, `RunAutoRepair`, and `HasAnomaly` overlay markers into `ExperimentReviewModels.cs`, `ExperimentReviewWorkspaceModel.cs`, `ExperimentProtectionMapPanel.cs`, `ExperimentReviewInspectorPanel.cs`, and `ExperimentReviewWindow.cs`.

4. **M4 — Tier 1 `csharp: playtest-triage` Suite (`PT-01`–`PT-08`) (`R5`):**
   - Create `tests/csharp/Atlantis.Playtest.Tests/` (`PT-01`–`PT-07`) and wire `csharp: playtest-triage` (`LABELS csharp`) in `tests/csharp/CMakeLists.txt` and `tests/csharp/check_csharp_rules.cmake`.
   - Update `src/mcp/tests/Atlantis.Mcp.Tests/ExperimentMcpTests.cs` (10 → 12 tools + `experiment.playtest` / `experiment.auto_repair` checks) and `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs` (`PT-08` triage + anomaly overlay + one-click auto-repair).

5. **M5 — Full Verification, Docs Sync & Review-Ready PR (`R1–R5`):**
   - Execute full verification checklist below, confirm zero unintended repo/C++ diffs, update `docs/specs/README.md`, and open review-ready PR linking Spec 0353, Plan 0353, and ADR 0387.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0353-p2a-automated-ai-playtest-and-triage.md`
  - `docs/plans/0353-p2a-automated-ai-playtest-and-triage.md`
  - `docs/adr/0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md`
  - `src/csharp/Atlantis.Experiment.Authoring/PlaytestModels.cs`
  - `src/csharp/Atlantis.Experiment.Authoring/PlaytestTriageEngine.cs`
  - `tests/csharp/Atlantis.Playtest.Tests/Atlantis.Playtest.Tests.csproj`
  - `tests/csharp/Atlantis.Playtest.Tests/Program.cs`
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/Atlantis.Experiment.Authoring/WorkspaceModels.cs`
  - `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/ExperimentMcpTests.cs`
  - `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewModels.cs`
  - `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentProtectionMapPanel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewInspectorPanel.cs`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewWindow.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs`
  - `tests/csharp/CMakeLists.txt`
  - `tests/csharp/check_csharp_rules.cmake`

## Sequencing & Dependencies

`M1` (playtest models & evaluator) → `M2` (bounded auto-repair & workspace seams) → `M3` (CLI, MCP 12-tool & Editor UI) → `M4` (`PT-01`–`PT-08` tests) → `M5` (full verification & PR).

## Verification Checklist

- [x] Governance & package policies: `tests/csharp/check_csharp_rules.cmake`, `cmake/check_editor_app_packages.cmake` (Editor + MCP) pass 100%.
- [x] Build: Release builds of `Atlantis.Experiment.Authoring`, `Atlantis.WebExport.Authoring`, `Atlantis.Experiment.Cli`, `Atlantis.Playtest.Tests`, `Atlantis.Rules.Tests`, `Atlantis.WebExport.Tests`, `Atlantis.Experiment.Tests`, `TidefrontOracle`, `Atlantis.Mcp`, `Atlantis.Mcp.Tests`, `Atlantis.Editor.Model`, `Atlantis.Editor`, and `Atlantis.Editor.Tests` succeed with 0 warnings, 0 errors (incl. empty `NUGET_PACKAGES` check for pure-managed projects).
- [x] Tier 1 `csharp: playtest-triage`: `Atlantis.Playtest.Tests` passes `PT-01`–`PT-07` in `< 3s` (`1.55s`, 53/53 checks).
- [x] Editor + Avalonia smoke: `Atlantis.Editor.Tests --repo` passes `ER-01`–`ER-07` + `RC-08` + `PT-08` + `EditorArchitectureGuardChecks` (2188/2188 checks); live `--experiment-review-smoke` exits 0.
- [x] MCP & regressions: `Atlantis.Mcp.Tests --experiment-mcp` (12 tools, 30/30) + M3 (2836/2836), `Atlantis.Rules.Tests` (25/25), `Atlantis.WebExport.Tests` (50/50), `Atlantis.Experiment.Tests`, `TidefrontOracle headless`, and `self_test.py --fast-ci` (`12.91s < 15s`) pass 100%.
- [x] Performance gate & scope isolation: `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`; zero C++, shader, `cmake/`, `Atlantis.Engine`, `NuGet.config`, or `official_30_rounds.json` changes.
- [x] Docs hygiene: `git diff --check`, LF check, and relative Markdown link check on Spec/Plan/ADR 0353/0387 pass with 0 broken links.

## Rollback Plan

Revert the PR cleanly; all playtest triage schemas, artifacts, CLI/MCP verbs, and UI controls are additive with zero runtime engine or existing workspace compatibility impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero native C++, shader, `cmake/`, or render-graph changes, so image-regression goldens, VVL native rebuilds, and performance gate are N/A (verified by `--gate --applies`).
