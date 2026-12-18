# Spec 0210: Editor `--project` Workflow, Zero-Load Gameplay Schema, Broken-Reference Navigation, and Isolated Playtest (M2B-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0210](../plans/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md), [ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md), [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Complete **M2B (Project Content Tools)** inside `Atlantis Editor App` (`src/editor_app/`) on top of Spec 0209 (M2B-1), with zero C++ or NuGet changes:
1. **`--project <dir>` launch (`R1`):** Open `atlantis.project.json` v1 projects directly with auto-resolved SDK tools and CMake-free auto-cook.
2. **Zero-load Gameplay Schema Inspector (`R2`):** Read `GameLogic.dll` PE `AssemblyMetadata("Atlantis.GameplaySchema")` via BCL `PEReader`/`MetadataReader` with zero `Assembly.Load` and zero file lock.
3. **Broken-reference, impact & glTF reimport panel (`R3`):** Surface `atlantis_project check [--impact]` and `import-gltf [--reimport]` in the Editor with click-to-select node navigation.
4. **Isolated standalone Playtest (`R4`):** Run standalone C# gameplay in a killed-on-Stop child process tree and verify full Edit-state restoration.

## Problem & Goals

- Opening standalone projects currently requires manual cooking and 6 CLI flags (`--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root`, `--runtime`, etc.).
- Spec 0209's PE `Atlantis.GameplaySchema`, `check [--impact]`, and `import-gltf [--reimport]` are CLI-only and not yet surfaced in the Editor.
- Standalone C# games must run in process isolation from Edit mode (ADR 0243 D2.3) and cleanly restore Edit state on exit/Stop.

**Goals:** Meet M2B's exit gate (*reimporting glTF keeps references valid; exiting Playtest restores edit state; deleting a referenced asset pinpoints impacted nodes*) while keeping `Atlantis.Editor.Model` Avalonia-free, zero-NuGet, and dependent on `Atlantis.Gameplay` alone.

## Non-Goals

- No edits to C++ modules (`src/runtime/`, `src/renderer/`, `src/rhi/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, `src/tools/`), `src/csharp/`, `atlantis.remote/1`, or `src/editor_app/` NuGet lock files.
- No `Assembly.Load` of user DLLs, no scene-serialized C# component editing (M3), no embedded Playtest viewport (`NativeControlHost`), and no changes to `WorkspaceTab` layout or non-project `--scene` Playtest.

## Requirements

- **R1 — `--project` Manifest & CLI (`StandaloneProjectModel`, `Program.cs`):**
  - Parse/validate `atlantis.project.json` v1 (`schemaVersion == 1`, non-nil `entrySceneGuid`, safe relative paths without `..` or roots) and resolve `CookedCatalogPath`, `CatalogSourcePath`, `AssetsRootPath`, `EntryScenePath`, and newest built `GameLogic.dll`.
  - Add `--project <dir-or-manifest>` and optional `--project-cli <exe>` to `Program.ParseArgs` / `EditorOptions` (mutually exclusive with `--scene`, `--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root`, `--asset-build-profile`, `--saved-scene-*`, `--attach`, `--smoke`, `--measure-*`).
  - Auto-resolve sibling `<sdk>/bin/atlantis_runtime.exe` and `atlantis_project.exe`; if cooked catalog is missing on startup, run `atlantis_project build` off the UI thread before starting `atlantis_runtime.exe` via existing Spec 0194 dynamic-catalog flags.
- **R2 — Zero-Load Gameplay Schema Inspector (`GameplaySchemaInspectorModel`, `GameplaySchemaPanel`):**
  - Read `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]` (`atlantis.gameplay_schema/1`) via pure-BCL `PEReader`/`MetadataReader` with `FileShare.ReadWrite | FileShare.Delete` (zero `Assembly.Load`, zero `unsafe`, zero DLL lock).
  - Host `GameplaySchemaPanel` inside `BuildInspectorModes()` when `--project` is active (mutually exclusive with Post Processing; `_assetTabs` untouched) with search filter, component/field offset cards, **Refresh**, and **Build Project** actions.
- **R3 — Project Issues & glTF Reimport Panel (`ProjectDiagnosticsModel`, `ProjectWorkflowRunner`, `ProjectIssuesPanel`):**
  - Execute `atlantis_project check [--impact <query>] --json` (`atlantis.project_diagnostics/1`) and `import-gltf <file.gltf> [--name <slug>] [--reimport] --json` (`atlantis.import_gltf/1`) off the UI thread.
  - Display missing sources, broken references, transitive deletion-impact hits, and glTF `rootGuid`/`keptGuids`/`addedGuids`/`removedGuids`; clicking **Select Node** (or double-clicking a scene-node issue) clears hiding filters and selects + reveals the exact `EntityGuid` in Hierarchy and Inspector (or reports when the node belongs to another scene file).
- **R4 — Isolated Standalone Playtest & Edit-State Restoration (`ProjectPlaytestModel`, `ProjectWorkflowRunner`, `MainWindow.Playtest/ProjectWorkflow`):**
  - In `--project` mode only, route **Play / Stop** under `EditorOperation.Playtest` (non-project `--scene` Playtest unchanged).
  - Capture `EditStateSnapshot` (`DocumentRevision`, `DocumentDirty`, `EntrySceneSha256`, selection, Edit camera pose, Gizmo mode/space/snap, Runtime transport state), pause Edit Runtime, and never auto-save unsaved edits to disk.
  - Launch `atlantis_project run --project <dir>` as a tracked child process tree, capture stdout/stderr (extracting C# `file:line` diagnostics on crash/failure), and terminate the entire process tree (`Kill(entireProcessTree: true)`) on Stop, exit, or Editor `Shutdown()`.
  - Restore camera/selection/gizmo/transport state and emit `PlaytestRestoreReceipt` verifying unchanged `EntrySceneSha256` and `DocumentRevision`.
- **Guardrails:** `Atlantis.Editor.Model` keeps zero Avalonia/NuGet references; every `MainWindow*.cs` and `Panes/*.cs` stays `<= 1,500` lines; `editor_app: package policy` stays green.

## Design

```mermaid
flowchart TD
    CLI["Atlantis.Editor --project &lt;dir&gt;"] --> MAN["StandaloneProjectModel"]
    MAN -->|"Spec 0194 dynamic catalog"| RT["atlantis_runtime.exe (Edit)"]
    MAN -->|"BCL PEReader (zero load)"| GS["GameplaySchemaPanel"]
    MAN -->|"atlantis_project check / import-gltf"| ISS["ProjectIssuesPanel -> Select EntityGuid"]
    MAN -->|"EditStateSnapshot -> Pause Edit"| PLAY["atlantis_project run (Child Tree)"]
    PLAY -->|"Stop / Exit -> Kill Tree"| REST["PlaytestRestoreReceipt"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md) (out-of-process `--project` orchestration, contract-only PE schema reader without referencing `Atlantis.Engine`, and isolated child-process Playtest with verified Edit-state restoration).

## Alternatives Considered

- **Reference `Atlantis.Engine` from `Atlantis.Editor.Model`:** Rejected; couples the pure-remote Editor to the `unsafe`/P/Invoke C ABI host assembly and churns `packages.lock.json`.
- **Embed standalone Playtest in `NativeControlHost`:** Rejected (ADR 0243 D2.3); top-level child isolation prevents user-script crashes/GPU faults from destabilizing the Editor.
- **Re-implement scene reference scanning in C#:** Rejected (ADR 0250); delegating to `atlantis_project check --json` keeps one C++ source of truth.

## Verification Plan

1. **`ctest -L editor_app` (Policy, Guards & Regression):** `package policy` (+ negative), `camera convention` (`EditorArchitectureGuardChecks` + `ProjectWorkflowChecks`, including zero-`Assembly.Load` & immediate Windows `File.Delete` check on a real `Atlantis.Engine.Generators` DLL), `headless smoke`, and `integration on the default scene` (`VVL_HITS=0`).
2. **Relocated SDK E2E (`Atlantis.Editor.Tests --project-workflow-0210-e2e`):** Relocated `atlantis-sdk-win-x64` -> `--project` resolution -> `import-gltf` v1 -> scene ref -> live Edit session & unsaved Edit state -> isolated Playtest launch/stop + verified `PlaytestRestoreReceipt` -> `import-gltf --reimport` v2 (stable GUIDs) -> delete glTF -> `check --json` pinpoints exact live Hierarchy `EntityGuid` (`VVL_HITS=0`).
3. **Performance Gate:** `atlantis_runtime --gate --applies` (expected `{"applies":false,"matched":[]}`).
