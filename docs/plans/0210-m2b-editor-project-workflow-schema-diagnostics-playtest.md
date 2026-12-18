# Plan 0210: Editor `--project` Manifest Workflow, Zero-Load Gameplay Schema Inspector, Broken-Reference Issues Navigation, and Isolated Standalone Playtest (M2B-2)

- **Spec:** [Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0210 R1–R4 (M2B-2) in `Atlantis Editor App` (`src/editor_app/`): zero-CMake `--project <dir>` launch & manifest resolution, pure-BCL zero-load PE `GameplaySchema` Inspector panel, offline broken-reference / deletion-impact / glTF reimport UI with click-to-select node navigation, and isolated standalone Playtest launch/stop with verified Edit-state restoration — completing the Milestone M2B exit gate with zero native C++ or NuGet changes.

## Milestones / Task Breakdown

1. **M1 — Pure UI-Free Project, Schema, Diagnostics, and Playtest Models (`Atlantis.Editor.Model`, R1–R4):**
   - Add `StandaloneProjectModel.cs` (`atlantis.project.json` v1 parsing, safe relative path validation, `CookedCatalogPath` / `GameLogic.dll` resolution, sibling SDK `atlantis_runtime.exe` & `atlantis_project.exe` locator).
   - Add `GameplaySchemaInspectorModel.cs` (pure-BCL `PEReader` + `MetadataReader` zero-load reader for `AssemblyMetadata("Atlantis.GameplaySchema")` + `atlantis.gameplay_schema/1` JSON parser, search filter, summary formatter).
   - Add `ProjectDiagnosticsModel.cs` (`atlantis.project_diagnostics/1` & `atlantis.import_gltf/1` parsers and Hierarchy node-navigation eligibility helpers).
   - Add `ProjectPlaytestModel.cs` (`EditStateSnapshot`, `PlaytestRestoreReceipt`, `VerifyEditStateRestoration`, and C# `file:line` script diagnostic extractor).
2. **M2 — Editor `--project` CLI & Off-UI-Thread `ProjectWorkflowRunner` (`Atlantis.Editor`, R1, R3, R4):**
   - Extend `Program.cs` (`ParseArgs`, `Usage`) and `EditorOptions` (`MainWindow.cs`) with `--project <dir-or-manifest>` and `--project-cli <exe>`, mutual-exclusion checks, and automatic population of `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, `AssetsRoot`, `RuntimePath`, and `ProjectCliPath`.
   - Add `ProjectWorkflowRunner.cs` executing `atlantis_project build`, `check [--impact] --json`, `import-gltf [--name] [--reimport] --json`, and isolated standalone Playtest `atlantis_project run` child process lifecycle with full process-tree termination on Stop/Shutdown and live stdout/stderr capture.
3. **M3 — Inspector Gameplay Schema Panel, Project Issues Panel, and Isolated Playtest Shell Wiring (`Atlantis.Editor`, R2–R4):**
   - Add `GameplaySchemaPanel.cs` and host it cleanly inside `BuildInspectorModes()` (`MainWindow.PostProcessing.cs`) when `--project` is active (mutually exclusive with Post Processing mode, leaving `_assetTabs` & `WorkspaceLayout` untouched).
   - Add `ProjectIssuesPanel.cs` (Check Project, Deletion Impact query, Import/Reimport glTF, Missing Sources & Broken References list with click-to-select `EntityGuid`, Copy Diagnostics).
   - Add `MainWindow.ProjectWorkflow.cs` and minimal hooks in `MainWindow.cs`, `MainWindow.Playtest.cs`, and `MainWindow.Menus.cs` (startup auto-cook if needed, Project menu actions, bottom issues drawer + Hierarchy node reveal, isolated standalone Playtest Start/Stop integrated with `EditorOperation.Playtest` and verified `EditStateSnapshot` restoration).
4. **M4 — Tests, Relocated SDK M2B Capstone E2E, Gate Check, and Docs:**
   - Add `src/editor_app/tests/Atlantis.Editor.Tests/ProjectWorkflowTests.cs` and register it in `Program.cs` (covering `StandaloneProjectModel`, `--project` CLI rules, zero-load PE `GameplaySchemaInspectorModel` against real compiled `Atlantis.Engine.Generators` output with zero `AppDomain` load & immediate `File.Delete`, `ProjectDiagnosticsModel`, `ProjectPlaytestModel`, plus `--project-workflow-0210-e2e`).
   - Run `ctest -L editor_app` (`package policy`, negative policy, `camera convention` + `EditorArchitectureGuardChecks`, headless smoke, default scene integration) with Vulkan Validation Layers clean.
   - Run relocated SDK M2B capstone E2E (`--project-workflow-0210-e2e` against relocated `atlantis-sdk-win-x64`) verifying glTF import -> live Edit session -> isolated Playtest & Edit-state restoration -> glTF reimport preserving GUIDs -> delete referenced asset & pinpoint exact impacted Hierarchy node (`VVL_HITS=0`).
   - Run `atlantis_runtime --gate --applies` and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files / Modules Touched (expected)

- `src/editor_app/Atlantis.Editor.Model/StandaloneProjectModel.cs` (new — `atlantis.project.json` v1 parser & sibling SDK tool locator)
- `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs` (new — pure-BCL zero-load PE `AssemblyMetadata("Atlantis.GameplaySchema")` reader & model)
- `src/editor_app/Atlantis.Editor.Model/ProjectDiagnosticsModel.cs` (new — `atlantis.project_diagnostics/1` & `atlantis.import_gltf/1` models)
- `src/editor_app/Atlantis.Editor.Model/ProjectPlaytestModel.cs` (new — `EditStateSnapshot`, `PlaytestRestoreReceipt`, restoration verification, and script diagnostic extraction)
- `src/editor_app/Atlantis.Editor/Program.cs` (modified — `--project` & `--project-cli` CLI parsing and auto-resolution)
- `src/editor_app/Atlantis.Editor/ProjectWorkflowRunner.cs` (new — async `atlantis_project` runner & isolated Playtest process-tree controller)
- `src/editor_app/Atlantis.Editor/GameplaySchemaPanel.cs` (new — Inspector right-pane static Gameplay Schema UI)
- `src/editor_app/Atlantis.Editor/ProjectIssuesPanel.cs` (new — bottom-dock broken-reference, deletion-impact, and glTF import/reimport panel)
- `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs` (new — `MainWindow` partial coordinating `--project` workflow, node selection reveal, and standalone Playtest restoration)
- `src/editor_app/Atlantis.Editor/MainWindow.cs` (modified — minimal `EditorOptions` fields, wiring hook, and `Shutdown()` child cleanup)
- `src/editor_app/Atlantis.Editor/MainWindow.Playtest.cs` (modified — minimal hook routing `--project` Play/Stop to isolated standalone Playtest)
- `src/editor_app/Atlantis.Editor/MainWindow.PostProcessing.cs` (modified — minimal hook hosting `GameplaySchemaPanel` in `BuildInspectorModes()`)
- `src/editor_app/Atlantis.Editor/MainWindow.Menus.cs` (modified — minimal hook adding `Project` menu actions in `--project` mode)
- `src/editor_app/tests/Atlantis.Editor.Tests/ProjectWorkflowTests.cs` (new — unit tests + `--project-workflow-0210-e2e` relocated SDK harness)
- `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` (modified — register `ProjectWorkflowChecks` and `--project-workflow-0210-e2e`)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to any native C++ module (`src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, `src/tools/`), `src/csharp/`, `src/editor_app/allowed_packages.txt`, `Directory.Packages.props`, or any `packages.lock.json`.

## Sequencing & Dependencies

1. M1 pure UI-free models land first with zero Avalonia dependency.
2. M2 `--project` CLI and `ProjectWorkflowRunner` build on M1.
3. M3 Avalonia panels and `MainWindow` hooks wire M1 + M2 while preserving all `EditorArchitectureGuardTests` line limits (`<= 1,500` lines per `MainWindow*.cs`).
4. M4 tests, relocated SDK E2E, VVL scan, gate check, and docs complete M2B.

## Verification Checklist

- [ ] Editor package policy & architecture guards: `ctest -L editor_app -R "package policy|camera convention"` passes 100%, confirming zero new NuGet packages, zero Avalonia references in `Atlantis.Editor.Model`, every `MainWindow*.cs` `<= 1,500` lines, and all `ProjectWorkflowChecks` passing (including zero-`Assembly.Load` & zero-file-lock PE schema verification against real `Atlantis.Engine.Generators` output).
- [ ] Existing Editor live Vulkan regression checks: `ctest -L editor_app -R "headless smoke|integration on the default scene"` passes 100% with Vulkan Validation Layers clean (`VVL_HITS=0`).
- [ ] Relocated SDK M2B capstone E2E (`--project-workflow-0210-e2e`): Passes 100% against a relocated `atlantis-sdk-win-x64` verifying `--project` resolution, glTF import/reimport stable GUID preservation, zero-load PE schema read, isolated standalone Playtest launch/stop with verified `EditStateSnapshot` restoration (`EntrySceneSha256`, `DocumentRevision`, camera, selection, gizmo), and deleted-asset broken-reference pinpointing of the exact live Hierarchy `EntityGuid` (`VVL_HITS=0`).
- [ ] Performance gate: Run `atlantis_runtime --gate --applies` (expected `{"applies":false,"matched":[]}`; run clean Release `--gate --json` if matched).

## Rollback Plan

Revert the implementation PR commit; all new models, panels, and `--project` workflow paths are strictly additive inside `src/editor_app/`, and existing `--scene` / `--catalog` Editor flows plus all native C++ targets remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed checks must pass before opening the implementation PR.
