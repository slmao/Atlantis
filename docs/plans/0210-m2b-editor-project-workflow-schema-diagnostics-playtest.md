# Plan 0210: Editor `--project` Workflow, Zero-Load Gameplay Schema, Broken-Reference Navigation, and Isolated Playtest (M2B-2)

- **Spec:** [Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0210 R1–R4 inside `src/editor_app/` with zero native C++ or NuGet changes, completing the Milestone M2B exit gate.

## Milestones

1. **M1 — Pure UI-Free Models (`Atlantis.Editor.Model`, R1–R4):**
   - `StandaloneProjectModel.cs`: `atlantis.project.json` v1 parser, path validation, `GameLogic.dll` & sibling SDK binary locator.
   - `GameplaySchemaInspectorModel.cs`: pure-BCL `PEReader`/`MetadataReader` zero-load reader (`atlantis.gameplay_schema/1`), filter, summary formatter.
   - `ProjectDiagnosticsModel.cs`: `atlantis.project_diagnostics/1` & `atlantis.import_gltf/1` parsers + Hierarchy node-navigation checks.
   - `ProjectPlaytestModel.cs`: `EditStateSnapshot`, `PlaytestRestoreReceipt`, restoration verifier, and C# `file:line` diagnostic extractor.
2. **M2 — `--project` CLI & Process Runner (`Atlantis.Editor`, R1, R3, R4):**
   - `Program.cs`: parse `--project` and `--project-cli`, enforce mutual exclusion, auto-populate `EditorOptions`.
   - `ProjectWorkflowRunner.cs`: off-UI-thread `atlantis_project build`, `check [--impact] --json`, `import-gltf [--reimport] --json`, and isolated `atlantis_project run` child-tree controller.
3. **M3 — Panels & `MainWindow` Wiring (`Atlantis.Editor`, R2–R4):**
   - `GameplaySchemaPanel.cs` hosted in `BuildInspectorModes()` (`MainWindow.PostProcessing.cs`).
   - `ProjectIssuesPanel.cs` for check, impact query, glTF import/reimport, and click-to-select `EntityGuid`.
   - `MainWindow.ProjectWorkflow.cs` + minimal hooks in `MainWindow.cs`, `MainWindow.Playtest.cs`, `MainWindow.Menus.cs` (startup auto-cook, Project menu, isolated Playtest Start/Stop + `EditStateSnapshot` restore, `Shutdown()` cleanup).
4. **M4 — Tests, Relocated SDK E2E, Gate Check & Docs:**
   - `ProjectWorkflowTests.cs` + `Program.cs` registration (unit tests + `--project-workflow-0210-e2e`).
   - Run `ctest -L editor_app`, relocated SDK E2E with VVL clean, `atlantis_runtime --gate --applies`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/editor_app/Atlantis.Editor.Model/StandaloneProjectModel.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/ProjectDiagnosticsModel.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/ProjectPlaytestModel.cs` (new)
- `src/editor_app/Atlantis.Editor/Program.cs` (modified)
- `src/editor_app/Atlantis.Editor/ProjectWorkflowRunner.cs` (new)
- `src/editor_app/Atlantis.Editor/GameplaySchemaPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/ProjectIssuesPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs` (new)
- `src/editor_app/Atlantis.Editor/MainWindow.cs` (modified — minimal hooks)
- `src/editor_app/Atlantis.Editor/MainWindow.Playtest.cs` (modified — minimal hook)
- `src/editor_app/Atlantis.Editor/MainWindow.PostProcessing.cs` (modified — minimal hook)
- `src/editor_app/Atlantis.Editor/MainWindow.Menus.cs` (modified — minimal hook)
- `src/editor_app/tests/Atlantis.Editor.Tests/ProjectWorkflowTests.cs` (new)
- `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero edits to any C++ module, `src/csharp/`, `allowed_packages.txt`, `Directory.Packages.props`, or `packages.lock.json`.

## Verification Checklist

- [ ] `ctest -L editor_app -R "package policy|camera convention"` passes 100% (policy, zero Avalonia in `Model`, `MainWindow*.cs <= 1,500` lines, zero-`Assembly.Load` & zero-lock PE schema test on real `Atlantis.Engine.Generators` output).
- [ ] `ctest -L editor_app -R "headless smoke|integration on the default scene"` passes 100% (`VVL_HITS=0`).
- [ ] Relocated SDK `--project-workflow-0210-e2e` passes 100% (`--project` resolution, glTF import/reimport stable GUIDs, zero-load schema read, isolated Playtest + verified `PlaytestRestoreReceipt`, deleted-asset node pinpointing, `VVL_HITS=0`).
- [ ] `atlantis_runtime --gate --applies` checked (expected `{"applies":false,"matched":[]}`).

## Rollback & Definition of Done

Revert the implementation commit; all `--project` surfaces are additive inside `src/editor_app/`. See [definition-of-done.md](../process/definition-of-done.md).
