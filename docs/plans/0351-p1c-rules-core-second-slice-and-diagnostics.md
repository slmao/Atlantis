# Plan 0351: P1-C — Shared `Atlantis.Rules.Core`, Second Vertical Slice (`SignalOutpost`) & Authoring Diagnostics

- **Spec:** [Spec 0351](../specs/0351-p1c-rules-core-second-slice-and-diagnostics.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-29) alongside Spec 0351 and ADR 0385, authorizing implementation through verification and review-ready PR

## Objective

Implement P1-C per [Spec 0351](../specs/0351-p1c-rules-core-second-slice-and-diagnostics.md) and [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md): extract runtime-safe `Atlantis.Rules.Core`, wire SDK distribution parity, generalize `ExperimentWorkspace` / `WebExporter` / `ExperimentReviewWorkspaceModel` to multi-game discovery and window-driven diffs, add M5-identified pulse/breather & stale-base rebase diagnostics across CLI/MCP/Editor, add second vertical slice `examples/csharp/SignalOutpost/`, and register Tier 1 CTest `csharp: rules-core` (`RC-01`–`RC-08`).

## Milestones / Task Breakdown

1. **M1 — `Atlantis.Rules.Core` Runtime-Safe Library & SDK Staging (`R1`):**
   - Create `src/csharp/Atlantis.Rules.Core/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, referencing `Atlantis.Gameplay` only): `RuleModels.cs`, `RuleDocumentCodec.cs`, `RuleScheduleAnalyzer.cs`.
   - Register `atlantis_csharp_rules_core` in `src/csharp/CMakeLists.txt`; stage `Atlantis.Rules.Core.dll` beside `Atlantis.Ui.Core.dll` in `cmake/templates/Atlantis.Sdk.props.in`, `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `cmake/stage_linux_sdk.cmake`.

2. **M2 — Multi-Game Generalization & Diagnostics Seams (`R2, R3`):**
   - Reference `Atlantis.Rules.Core` in `Atlantis.Experiment.Authoring`; delegate `WavePatchValidator` parsing/serialization to `RuleDocumentCodec` (100% `Tidefront` backward compatible).
   - Generalize `ExperimentWorkspace.Init` to discover project layout from `atlantis.project.json` + sidecar paths; add `DiagnoseWorkspace(sinceVersion?, candidateId?)` and enriched `EX_STALE_BASE_VERSION` rebase summaries.
   - Remove hardcoded `wave_3` / `[2400, 3600)` from `WebExporter.BuildDiffOverlay` using `prot.EditableWindow`; expose schedule/rebase diagnostics in `ExperimentReviewWorkspaceModel` and `ExperimentReviewInspectorPanel`.

3. **M3 — Additive CLI (`diagnose`), MCP (`experiment.diagnose`, 9 → 10) & Lockfile Sync (`R3`):**
   - Add `diagnose` verb to `Atlantis.Experiment.Cli/Program.cs`.
   - Add read-only `experiment.diagnose` to `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs` (9 → 10 tools) and update `"type": "Project"` lockfile entries in `src/mcp/**` and `src/editor_app/**` (zero new NuGet packages) plus CMake target dependencies.

4. **M4 — Second Vertical Slice (`examples/csharp/SignalOutpost/`) & Tier 1 `RC-01`–`RC-08` Suite (`R4, R5`):**
   - Create `examples/csharp/SignalOutpost/` (project manifest, mesh/scene/components, `atlantis.rules.protection/1`, `atlantis.rules.schedule/1`, and `GameLogic` referencing `Atlantis.Rules.Core` directly).
   - Create `tests/csharp/Atlantis.Rules.Tests/` (`RC-01`–`RC-07`) wired as `csharp: rules-core` (`LABELS csharp`) in `tests/csharp/CMakeLists.txt` and `check_csharp_rules.cmake`; add `RC-08` (`SignalOutpost` + diagnostics) to `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs` and 10-tool assertions to `src/mcp/tests/Atlantis.Mcp.Tests/ExperimentMcpTests.cs`.

5. **M5 — Full Verification, Docs Sync & Review-Ready PR (`R1–R5`):**
   - Execute full verification checklist below, confirm zero unintended repo/C++ diffs, update `docs/specs/README.md`, and open review-ready PR linking Spec 0351, Plan 0351, and ADR 0385.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0351-p1c-rules-core-second-slice-and-diagnostics.md`
  - `docs/plans/0351-p1c-rules-core-second-slice-and-diagnostics.md`
  - `docs/adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md`
  - `src/csharp/Atlantis.Rules.Core/Atlantis.Rules.Core.csproj`
  - `src/csharp/Atlantis.Rules.Core/RuleModels.cs`
  - `src/csharp/Atlantis.Rules.Core/RuleDocumentCodec.cs`
  - `src/csharp/Atlantis.Rules.Core/RuleScheduleAnalyzer.cs`
  - `examples/csharp/SignalOutpost/atlantis.project.json`
  - `examples/csharp/SignalOutpost/assets/asset_catalog.txt`
  - `examples/csharp/SignalOutpost/assets/meshes/pillar.mesh.txt`
  - `examples/csharp/SignalOutpost/assets/scenes/outpost_level.scene.txt`
  - `examples/csharp/SignalOutpost/gameplay/scenes/35100000-0000-4000-8000-000000000001.components.json`
  - `examples/csharp/SignalOutpost/gameplay/protection/baseline.protection.json`
  - `examples/csharp/SignalOutpost/gameplay/schedules/baseline.schedule.json`
  - `examples/csharp/SignalOutpost/src/GameLogic/GameLogic.csproj`
  - `examples/csharp/SignalOutpost/src/GameLogic/SignalOutpostSimulation.cs`
  - `tests/csharp/Atlantis.Rules.Tests/Atlantis.Rules.Tests.csproj`
  - `tests/csharp/Atlantis.Rules.Tests/Program.cs`
- **Modified:**
  - `docs/specs/README.md`
  - `cmake/templates/Atlantis.Sdk.props.in`
  - `cmake/AtlantisDistribution.cmake`
  - `cmake/stage_windows_sdk.cmake`
  - `cmake/stage_linux_sdk.cmake`
  - `src/csharp/CMakeLists.txt`
  - `src/csharp/Atlantis.Experiment.Authoring/Atlantis.Experiment.Authoring.csproj`
  - `src/csharp/Atlantis.Experiment.Authoring/WorkspaceModels.cs`
  - `src/csharp/Atlantis.Experiment.Authoring/WavePatchValidator.cs`
  - `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExporter.cs`
  - `src/mcp/CMakeLists.txt`
  - `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs`
  - `src/mcp/Atlantis.Mcp/packages.lock.json`
  - `src/mcp/tests/Atlantis.Mcp.Tests/ExperimentMcpTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/packages.lock.json`
  - `src/editor_app/CMakeLists.txt`
  - `src/editor_app/Atlantis.Editor.Model/ExperimentReview/ExperimentReviewWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor.Model/packages.lock.json`
  - `src/editor_app/Atlantis.Editor/ExperimentReview/ExperimentReviewInspectorPanel.cs`
  - `src/editor_app/Atlantis.Editor/packages.lock.json`
  - `src/editor_app/tests/Atlantis.Editor.Tests/ExperimentReviewTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/packages.lock.json`
  - `tests/csharp/CMakeLists.txt`
  - `tests/csharp/check_csharp_rules.cmake`

## Sequencing & Dependencies

`M1` (`Atlantis.Rules.Core` + SDK staging) → `M2` (multi-game workspace/exporter/editor diagnostics) → `M3` (CLI + MCP 10-tool + lockfiles) → `M4` (`SignalOutpost` + `RC-01`–`RC-08`) → `M5` (full verification & PR).

## Verification Checklist

- [ ] Governance & package policies (`R1, R3`): `tests/csharp/check_csharp_rules.cmake`, `cmake/check_editor_app_packages.cmake` (both `src/editor_app` and `src/mcp` + negative tests) pass 100%.
- [ ] Build (`R1–R5`): Release builds of `Atlantis.Rules.Core`, `Atlantis.Experiment.Authoring`, `Atlantis.WebExport.Authoring`, `Atlantis.Experiment.Cli`, `Atlantis.Rules.Tests`, `Atlantis.WebExport.Tests`, `Atlantis.Experiment.Tests`, `TidefrontOracle`, `Atlantis.Mcp`, `Atlantis.Mcp.Tests`, `Atlantis.Editor.Model`, `Atlantis.Editor`, `Atlantis.Editor.Tests` succeed with 0 warnings, 0 errors.
- [ ] Tier 1 `csharp: rules-core` (`R1–R5`): `Atlantis.Rules.Tests` passes `RC-01`–`RC-07` in `< 3s`.
- [ ] Editor + Multi-game (`R3, R4`): `Atlantis.Editor.Tests --repo` passes `ER-01`–`ER-07` + `RC-08` (`SignalOutpost` + pulse/rebase diagnostics) + `EditorArchitectureGuardChecks`.
- [ ] MCP & P0/P1 regressions: `Atlantis.Mcp.Tests --experiment-mcp` (10 tools) + M3, `Atlantis.Experiment.Tests`, `Atlantis.WebExport.Tests`, `TidefrontOracle headless`, and `python benchmarks/p0c_tidefront/harness/self_test.py --fast-ci` (`< 15s`) pass 100%.
- [ ] Performance gate & scope isolation: `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`; zero C++, shader, `Atlantis.Engine`, `NuGet.config`, or `official_30_rounds.json` changes.
- [ ] Docs hygiene: `git diff --check`, LF CI check, and relative Markdown link check pass with 0 broken links.

## Rollback Plan

Revert the PR cleanly; all new libraries, schemas, sample files, and diagnostic verbs are additive and leave `Tidefront` data formats and runtime engine binaries unchanged.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero native C++, shader, or render-graph changes, so native image-regression goldens and Vulkan Validation Layers are unaffected (N/A with explicit justification).
