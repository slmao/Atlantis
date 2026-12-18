# Spec 0210: Editor `--project` Manifest Workflow, Zero-Load Gameplay Schema Inspector, Broken-Reference Issues Navigation, and Isolated Standalone Playtest (M2B-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0210](../plans/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md) (Accepted), [ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md) (Accepted), [ADR-0137](../adr/0137-csharp-model-port-held-by-vectors.md) (Accepted), [ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md) (Accepted), [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md) (Accepted), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md) (Accepted), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) (Accepted), [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md) (Accepted), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver the second and capstone **M2B (Project Content Tools)** slice (**M2B-2**) inside `Atlantis Editor App` (`src/editor_app/`) on top of Spec 0209 (M2B-1), completing M2B's exit gate (*"Reimporting a ruin glTF keeps references valid; exiting Playtest cleanly restores edit state; deleting a referenced asset pinpoints impacted nodes"*):

1. **Zero-CMake `--project <dir>` Workflow (`R1`):** Launch `Atlantis.Editor --project <dir>` directly against any standalone `atlantis.project.json` v1 project, auto-resolving sibling SDK binaries (`atlantis_runtime.exe`, `atlantis_project.exe`), auto-cooking missing catalogs via `atlantis_project build` (zero CMake), and binding live authoring on the existing dynamic-catalog Runtime path.
2. **Zero-Load Static Gameplay Schema Inspector (`R2`):** Add a pure-BCL `PEReader`/`MetadataReader` Gameplay Schema model in `Atlantis.Editor.Model` and a right-pane **Gameplay Schema** view displaying compiled `[AtlantisComponent]` layouts from `GameLogic.dll`'s PE `AssemblyMetadata("Atlantis.GameplaySchema")` without ever calling `Assembly.Load` or locking DLLs on Windows.
3. **Editor Broken-Reference, Deletion-Impact & glTF Reimport Panel (`R3`):** Surface `atlantis_project check [--impact] --json` (`atlantis.project_diagnostics/1`) and `atlantis_project import-gltf [--reimport] --json` (`atlantis.import_gltf/1`) in the Editor, allowing one-click selection and reveal of impacted scene nodes (`EntityGuid`) directly in the Hierarchy and Inspector.
4. **Isolated Standalone Project Playtest with Verified Edit-State Restoration (`R4`):** In `--project` mode, route **Play / Stop** to launch the standalone C# game as an isolated child process (`atlantis_project run`), pause the Edit Runtime while Playtest runs, capture script `file:line` diagnostics on crash/exit, terminate the full child process tree on Stop/Shutdown, and verify + restore the pre-Playtest Edit state (scene source SHA-256, authoring document revision, selection, Edit camera pose, Gizmo settings, and Runtime transport state).

## Motivation / Problem Statement

1. **Opening Standalone Projects Still Requires 6 Manual Flags:** Spec 0194 enabled `--catalog`/`--scene-guid`/`--catalog-source`/`--assets-root` on `Atlantis.Editor`, and Spec 0206/0209 shipped standalone `atlantis.project.json` projects and CMake-free glTF cooking, yet opening a standalone project in the Editor still requires manually cooking first and passing 6 explicit paths.
2. **Static Gameplay Component Schemas Are Invisible in Edit Mode:** Spec 0209 embedded `atlantis.gameplay_schema/1` in PE `AssemblyMetadata`, but developers cannot yet inspect their compiled `[AtlantisComponent]` structs and field offsets inside the Editor without violating ADR 0243 D2.3's zero-user-DLL-load rule.
3. **Broken-Reference & glTF Reimport Diagnostics Live Only in CLI:** Spec 0209's `atlantis_project check` and `import-gltf --reimport` pinpoint exact broken nodes in JSON/CLI, but Editor users need an integrated UI panel that runs checks off the UI thread and clicks straight to the impacted node in the Scene Hierarchy.
4. **Standalone C# Playtest Is Not Wired Into Editor Play / Stop:** Existing Editor Playtest drives a walkaround camera over `atlantis_runtime.exe` (which stays pure C++ per ADR 0243). Standalone C# games run in their own managed host process (`Launcher` + `Atlantis.Engine` + `GameLogic`) and must be launched in process isolation, killed cleanly on Stop, and guaranteed never to corrupt or lose Edit-mode state.

## Goals

- Allow launching `Atlantis.Editor --project <dir-or-manifest>` with zero CMake and zero manual `--catalog`/`--scene-guid`/`--catalog-source`/`--assets-root` flags (auto-resolving `<sdk>/bin/atlantis_runtime.exe` and `<sdk>/bin/atlantis_project.exe` in staged SDK layouts).
- Keep `Atlantis.Editor.Model` strictly Avalonia-free, zero-NuGet, and dependent on `Atlantis.Gameplay` only (never referencing `Atlantis.Engine` or loading native `atlantis_runtime_capi` into the Editor process).
- Inspect `GameLogic.dll` PE `AssemblyMetadata("Atlantis.GameplaySchema")` with zero `Assembly.Load` and zero Windows file locks (`FileShare.ReadWrite | FileShare.Delete`), so rebuilding `GameLogic` while the Editor is open never fails with file-lock errors.
- Surface `atlantis.project_diagnostics/1` broken references, deletion-impact queries, and `atlantis_project import-gltf [--reimport]` directly in the Editor, with click-to-select jumping straight to the impacted `EntityGuid` in the Hierarchy and Inspector.
- Launch standalone C# Playtest as an isolated child process tree in `--project` mode, leaving non-project Editor Playtest (`--scene`) 100% unchanged, and prove byte-identical scene source preservation + Edit camera / selection / gizmo / document-revision restoration on Stop.
- Leave all native C++ engine, runtime, renderer, RHI, world, connection, remote, CLI, authoring, and asset tools 100% untouched.

## Non-Goals

- Does **not** modify any C++ target (`src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, `src/tools/`), `atlantis.remote/1`, or `Atlantis.Engine`.
- Does **not** add any NuGet package (`src/editor_app/allowed_packages.txt`, `Directory.Packages.props`, and all `packages.lock.json` remain unchanged).
- Does **not** load user `GameLogic.dll` into the Editor process or edit custom C# component values in `.scene.txt` (scene-serialized gameplay component editing / Prefab gameplay authoring belongs to M3).
- Does **not** embed the standalone Playtest window inside `NativeControlHost` (Playtest opens its own isolated top-level window per ADR 0243 D2.3 so a Playtest crash or GPU fault never destabilizes the Editor shell).
- Does **not** change existing `WorkspaceTab` layout persistence (`Inspector`, `Assets`, `SavedScenes`) or existing non-project Playtest behavior.

## Requirements

### Functional

- **R1 — Standalone Project Manifest Loading & `--project` CLI (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - Add `StandaloneProjectModel.cs` in `Atlantis.Editor.Model` (pure BCL, zero Avalonia):
    - Parse and validate `atlantis.project.json` (`schemaVersion == 1`, non-empty `name`, `engineVersion`, `entryScene`, canonical non-nil `entrySceneGuid`, safe relative `assetsRoot`/`catalogSource`/`cookedDir` rejecting `..` and rooted paths, optional `gameplay.{launcherProject, logicProject, logicAssembly}`).
    - Resolve absolute paths for `AssetsRootPath`, `CatalogSourcePath`, `CookedDirPath`, `CookedCatalogPath`, `EntryScenePath`, and candidate built `GameLogic.dll` (`ResolveGameplayLogicAssemblyPath()` checking standard `bin/Debug/net10.0` and `bin/Release/net10.0` outputs, picking newest existing file).
    - Resolve `RuntimePath` (`--runtime` → `ATLANTIS_RUNTIME` → `<editorDir>/../bin/atlantis_runtime.exe`) and `ProjectCliPath` (`--project-cli` → `<editorDir>/../bin/atlantis_project.exe` → `<runtimeDir>/atlantis_project.exe` → dev build tree fallback).
  - Update `Program.ParseArgs` and `EditorOptions` to accept `--project <dir-or-manifest>` and optional `--project-cli <exe>`:
    - Reject mutually exclusive flags (`--scene`, `--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root`, `--asset-build-profile`, `--asset-generation`, `--saved-scene-checkout`, `--saved-scene-cmake`, `--attach`, `--smoke`, `--measure-*`).
    - Populate `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, `AssetsRoot`, `ProjectRoot`, `ProjectManifest`, and `ProjectCliPath` directly from the validated manifest.
  - On startup in `--project` mode, if `CookedCatalogPath` does not yet exist on disk, run `atlantis_project build --project <dir>` asynchronously before launching `atlantis_runtime.exe` (never invoking CMake), displaying progress and exact diagnostics on failure.

- **R2 — Zero-Load Static Gameplay Schema Inspector (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - Add `GameplaySchemaInspectorModel.cs` in `Atlantis.Editor.Model` (pure BCL `PEReader` + `MetadataReader`, zero `Assembly.Load`, zero `unsafe`, `FileShare.ReadWrite | FileShare.Delete`):
    - Reads `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]` per ADR 0250 and parses `atlantis.gameplay_schema/1` into immutable `GameplaySchemaSnapshot` (`Status`, `AssemblyPath`, `AssemblyTimestampUtc`, `Components`, `Diagnostic`).
    - Supports case-insensitive component/field search filtering and deterministic clipboard summary formatting.
  - Add `GameplaySchemaPanel.cs` and wire it cleanly inside `BuildInspectorModes()` (`MainWindow.PostProcessing.cs` + `MainWindow.ProjectWorkflow.cs`):
    - Visible/toggleable when `--project` is active (mutually exclusive with Post Processing mode; leaves `_assetTabs` indices and `WorkspaceLayout` untouched).
    - Displays target `GameLogic.dll` path, build timestamp, `"Zero-load PE inspection"` indicator, search filter, component cards (`name`, `typeId`, `sizeBytes`, `alignmentBytes`, typed fields with `offsetBytes`/`sizeBytes`/`alignmentBytes`), **Refresh**, and **Build Project** actions.
    - Auto-refreshes after `Build Project` or Playtest build completion without ever locking `GameLogic.dll`.

- **R3 — Editor Broken-Reference, Deletion-Impact & glTF Reimport Panel (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - Add `ProjectDiagnosticsModel.cs` in `Atlantis.Editor.Model` parsing `atlantis.project_diagnostics/1` (`MissingSources`, `BrokenReferences`, `ImpactQuery`, `ImpactedNodes`) and `atlantis.import_gltf/1` (`RootGuid`, `Slug`, `Reimport`, `KeptGuids`, `AddedGuids`, `RemovedGuids`), plus node-navigation eligibility checks matching `NodeGuid` against the currently open scene hierarchy.
  - Add `ProjectWorkflowRunner.cs` executing `atlantis_project build`, `check [--impact <query>] --json`, and `import-gltf <file.gltf> [--name <slug>] [--reimport] --json` off the UI thread with structured exit codes, JSON payloads, and raw stderr capture.
  - Add `ProjectIssuesPanel.cs` and wire it in `MainWindow.ProjectWorkflow.cs` + `MainWindow.Menus.cs` (active only in `--project` mode):
    - **Check Project** button and automatic initial check when opening a `--project` session.
    - **Check Impact** query box (`guid` or relative path, resolving `gltf_import` roots transitively via `atlantis_project check --impact`).
    - **Import glTF… / Reimport glTF…** workflow running `atlantis_project import-gltf` (file picker + optional slug + reimport toggle), displaying `rootGuid`, `keptGuids`, `addedGuids`, `removedGuids`, and immediately re-running project checks.
    - **Missing Sources** & **Broken References** / **Impacted Nodes** list where selecting an impacted scene node row and clicking **Select Node** (or double-clicking the row) clears hiding hierarchy filters if needed and selects + reveals the exact `EntityGuid` in the Scene Hierarchy and Inspector (or displays an explicit notice if the node belongs to a different `.scene.txt` file).

- **R4 — Isolated Standalone Project Playtest & Verified Edit-State Restoration (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - Add `ProjectPlaytestModel.cs` in `Atlantis.Editor.Model`:
    - `EditStateSnapshot`: captures pre-Playtest `DocumentRevision`, `DocumentDirty`, `EntrySceneSha256`, `SelectedNodes`, `PrimarySelection`, `EditorCameraPose`, `GizmoMode`, `GizmoSpace`, `GizmoSnap`, and `TransportWasRunning`.
    - `VerifyEditStateRestoration(EditStateSnapshot before, EditStatePostCheck after)` returning immutable `PlaytestRestoreReceipt` (`ChildExitCode`, `WasStoppedByUser`, `SceneSourceUnchanged`, `DocumentRevisionUnchanged`, `SelectionRestored`, `CameraRestored`, `GizmoRestored`, `ScriptDiagnostics`, `Summary`).
    - `ExtractScriptDiagnostics(string output)` parsing Spec 0205 C# unhandled exception `file:line` frames for concise display.
  - Route `MainWindow.Playtest.cs` (`TogglePlaytest`, `RequestPlaytestStop`, `PlaytestActive`) when `--project` is active (leaving non-project `--scene` Playtest 100% unchanged):
    - Integrates with `EditorOperation.Playtest` in `EditorOperationCoordinator` to lock scene-mutating Edit operations while Playtest runs.
    - Never auto-saves or mutates unsaved authoring edits on disk; pauses the Edit Runtime while Playtest runs.
    - Launches `atlantis_project run --project <dir>` as a tracked isolated OS child process (`ProjectWorkflowRunner`), capturing stdout/stderr asynchronously.
    - On **Stop** (or window exit / Editor `Shutdown()`), terminates the entire child process tree cleanly (`CloseMainWindow()` with brief grace timeout, then `Kill(entireProcessTree: true)`), guaranteeing zero orphan game processes.
    - Restores `EditorCameraPose`, `SelectedNodes`, `GizmoMode/Space/Snap`, and Edit Runtime transport state, runs `VerifyEditStateRestoration(...)`, logs `PlaytestRestoreReceipt`, refreshes the Gameplay Schema view, and surfaces any C# `file:line` script diagnostics cleanly without crashing the Editor.

### Non-functional

- **Architecture Guardrails (`EditorArchitectureGuardTests`):**
  - `Atlantis.Editor.Model` keeps **zero** Avalonia references and **zero** NuGet packages, referencing only `Atlantis.Gameplay`.
  - Every `MainWindow*.cs` and `Panes/*.cs` file stays `<= 1,500` lines; every `Session/*.cs` file stays `<= 1,600` lines.
  - `editor_app: package policy` and `editor_app: package policy refuses unpinned, unlisted and unlocked packages` remain 100% green.
- **Zero User-DLL Load & Zero File Lock:** Verified by automated test reading a freshly built `GameLogic.dll` with `[AtlantisComponent]` metadata, asserting `AppDomain.CurrentDomain.GetAssemblies()` does NOT load that DLL and immediate `File.Delete(dllPath)` succeeds on Windows.
- **Zero Native Runtime / Renderer Edits:** `src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, and `src/tools/` remain completely untouched.

## Proposed Design

```mermaid
flowchart TD
    CLI["Atlantis.Editor --project &lt;dir&gt;"] --> MAN["StandaloneProjectModel (atlantis.project.json v1)"]
    MAN -->|"--catalog / --scene-guid / --catalog-source / --assets-root"| RT["atlantis_runtime.exe (Edit Mode via atlantis.remote/1)"]
    MAN -->|"GameLogic.dll (BCL PEReader, Zero Assembly.Load)"| GS["GameplaySchemaInspectorModel -> GameplaySchemaPanel"]
    MAN -->|"atlantis_project check [--impact] / import-gltf --json"| DIAG["ProjectDiagnosticsModel -> ProjectIssuesPanel"]
    DIAG -->|"Click broken/impacted node"| HIER["Hierarchy + Inspector (Select & Reveal EntityGuid)"]
    MAN -->|"Play: EditStateSnapshot -> Pause Edit Runtime"| RUN["ProjectWorkflowRunner: atlantis_project run (Isolated Child Tree)"]
    RUN -->|"Stop / Crash / Exit: Kill Tree -> VerifyEditStateRestoration"| REST["PlaytestRestoreReceipt (Scene SHA-256, Revision, Camera, Selection, Gizmo)"]
```

## Architectural Impact

**Yes — establishes the Editor App standalone `--project` orchestration boundary, contract-only zero-load PE schema consumption without coupling `Atlantis.Editor` to `Atlantis.Engine`, and isolated child-process standalone Playtest with explicit Edit-state snapshot/restoration verification.** Recorded in [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md).

## Alternatives Considered

- **Add a `<ProjectReference>` from `Atlantis.Editor.Model` to `Atlantis.Engine` to call `Atlantis.Engine.GameplaySchemaReader`:** Rejected. `Atlantis.Engine` is the in-process C ABI gameplay host assembly containing `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` and native P/Invokes to `atlantis_runtime_capi.dll` (ADR 0246). Keeping `Atlantis.Editor.Model` dependent solely on `Atlantis.Gameplay` preserves ADR-0125's strict separation between out-of-process Editor tooling and in-process gameplay execution, avoids touching `packages.lock.json` and CMake target graphs, and validates the PE metadata wire contract (`ADR 0250`) independently via shared conformance tests.
- **Embed the standalone Playtest game window inside `NativeControlHost`:** Rejected per ADR 0243 D2.3. Running standalone C# Playtest as a top-level isolated child process guarantees that user script crashes, infinite loops, or Vulkan faults cannot hang or tear down the Editor UI thread or corrupt the Edit Runtime window.
- **Run `atlantis_gltf_importer` or `project_diagnostics` logic directly in C# inside the Editor:** Rejected per ADR 0250. Delegating to `atlantis_project check --json` and `atlantis_project import-gltf --json` guarantees 100% parity between CLI, AI agents, and the Editor over a single authoritative C++ implementation in `Atlantis::ProjectModel` / `Atlantis::ProjectCli`.

## Testing & Verification Plan

1. **Editor Package Policy & Architecture Guards (`ctest -L editor_app`):**
   - `editor_app: package policy` and `editor_app: package policy refuses unpinned, unlisted and unlocked packages` pass 100%.
   - `editor_app: camera convention` (which executes `EditorArchitectureGuardChecks` + `DynamicCatalogCliChecks` + `PlaytestNavigationChecks` + new `ProjectWorkflowChecks`) passes 100%, verifying:
     - `Atlantis.Editor.Model` has zero Avalonia references and every `MainWindow*.cs` file is `<= 1,500` lines.
     - `StandaloneProjectManifest` parsing, safe relative path guards, sibling tool resolution, and `--project` CLI mutual-exclusion rules.
     - `GameplaySchemaInspectorModel` zero-load PE inspection against a real compiled `[AtlantisComponent]` assembly built by `Atlantis.Engine.Generators`, asserting exact schema parity, zero `AppDomain.CurrentDomain.GetAssemblies()` load, and immediate Windows `File.Delete` with zero file lock.
     - `ProjectDiagnosticsModel` parsing of `atlantis.project_diagnostics/1` and `atlantis.import_gltf/1` plus node-navigation resolution.
     - `ProjectPlaytestModel` `EditStateSnapshot` verification (pass on matching SHA-256/revision/camera/selection/gizmo, explicit failure detection on tampered scene hash or changed revision, and C# `file:line` script diagnostic extraction).
2. **Existing Editor GPU Integration & Smoke Tests (`ctest -L editor_app`):**
   - `editor_app: headless smoke against atlantis_runtime --listen` passes with VVL clean.
   - `editor_app: integration on the default scene` passes with VVL clean (confirming zero regression to existing non-project editing & Playtest).
3. **Relocated SDK M2B Capstone E2E (`Atlantis.Editor.Tests --project-workflow-0210-e2e`):**
   - Against a relocated copy of `atlantis-sdk-win-x64` (`%TEMP%\atlantis_reloc_sdk_0210`) with a freshly created standalone project:
     1. Parse `--project <dir>` via `Program.ParseArgs` confirming automatic resolution of staged `atlantis_runtime.exe`, `atlantis_project.exe`, `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, and `AssetsRoot`.
     2. Import `ruin_v1.gltf` via `ProjectWorkflowRunner.RunImportGltfAsync`, add scene node `node_id=4` referencing the imported mesh GUID, and build via `ProjectWorkflowRunner.RunBuildAsync`.
     3. Inspect compiled `GameLogic.dll` via `GameplaySchemaInspectorModel.ReadFromAssemblyPe` confirming zero `Assembly.Load` and zero file lock.
     4. Launch Edit-mode `atlantis_runtime.exe` from the resolved `--project` `RuntimeLaunch`, connect over `atlantis.remote/1`, make an in-memory Edit state (select node `4`, set camera pose, apply an unsaved node rename), and capture `EditStateSnapshot`.
     5. Launch isolated standalone Playtest via `ProjectWorkflowRunner` (`atlantis_project run --max-frames 5`), verify isolated child exit, and run `VerifyEditStateRestoration` asserting **byte-identical `EntrySceneSha256`**, **unchanged `DocumentRevision`**, and restored camera/selection/gizmo with **zero VVL errors**.
     6. Reimport `ruin_v2.gltf` (`--reimport`), asserting identical `rootGuid` and `keptGuids` containing the referenced mesh GUID.
     7. Delete `content/ruin_pillar/ruin_v1.gltf`, run `ProjectWorkflowRunner.RunCheckAsync`, assert `ok == false` and exact broken-reference `NodeGuid` matches node `4` in the live Hierarchy!
4. **Performance Gate:** Run `git diff --name-only origin/main...HEAD | atlantis_runtime --gate --applies` (expected `{"applies":false,"matched":[]}` because zero native runtime/renderer/shader/world paths are touched).

## Risks & Open Questions

- **Window Focus / GPU Contention During Standalone Playtest:** Pausing the Edit Runtime while the isolated Playtest process runs minimizes GPU contention on single-GPU machines; Edit Runtime resumes automatically upon Playtest exit/Stop.
- **Unbuilt `GameLogic.dll` on Initial Project Open:** If a developer opens a brand-new project before running `build`, `MainWindow.ProjectWorkflow` runs `atlantis_project build` once (when cooked catalog is missing) and falls back gracefully with an explicit `"Build Project to inspect Gameplay Schema"` notice if `GameLogic.dll` is absent.

## Out of Scope / Future Work

- **M3 (`Ruins Adventure` Complete Sample):** Merge M2A + M2B; add glTF skeletal skinning & scene animations, audio, HUD/menus, save/load, level switching, and scene-serialized custom gameplay component overrides.
- **M4 (Open-Source External Developer Validation):** Independent timed-racing game built solely from public SDKs and docs.
