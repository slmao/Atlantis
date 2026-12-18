# ADR 0251: Editor `--project` Manifest Orchestration, Contract-Only Zero-Load PE Schema Inspection, and Isolated Standalone Playtest

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Milestone M2B-2 ([Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)) brings standalone `atlantis.project.json` workflows, static `atlantis.gameplay_schema/1` inspection, broken-reference & deletion-impact diagnostics, and isolated C# Playtest into `Atlantis Editor App` (`src/editor_app/`). Three architectural boundaries intersect here:

1. **Out-of-process Editor isolation ([ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)):** `Atlantis.Editor` communicates with `atlantis_runtime.exe` exclusively over `atlantis.remote/1` (`Atlantis.Gameplay`) and never links native engine code or hosts the in-process C ABI (`atlantis_runtime_capi`).
2. **Zero user-assembly loading in Edit mode ([ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.3, [ADR 0250](0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md)):** The Editor must display `[AtlantisComponent]` schemas from compiled `GameLogic.dll` assemblies without ever calling `Assembly.Load` or locking DLLs on Windows, and must execute standalone C# gameplay only in an isolated child process killed cleanly on Stop.
3. **Single authoritative C++ asset/diagnostic pipeline ([ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0250](0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md)):** Cooking, glTF import/reimport, and reference-graph diagnostics live in `Atlantis::ProjectModel` and `atlantis_project.exe` with zero CMake.

## Decision

1. **Editor `--project <dir>` Orchestration Over Existing Dynamic Catalog & `atlantis_project.exe`:**
   - `Atlantis.Editor --project <dir>` parses `atlantis.project.json` v1 in pure-BCL `Atlantis.Editor.Model`, auto-resolves sibling SDK binaries (`atlantis_runtime.exe`, `atlantis_project.exe`), delegates all project build, glTF import/reimport (`atlantis.import_gltf/1`), and reference/impact diagnostics (`atlantis.project_diagnostics/1`) to `atlantis_project.exe` off the UI thread, and launches Edit-mode `atlantis_runtime.exe` through the existing Spec 0194 dynamic-catalog authoring flags (`--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root`). Zero new native RPCs or C++ edits are added.

2. **Contract-Only Zero-Load PE Schema Reader in `Atlantis.Editor.Model` (No `Atlantis.Engine` Reference):**
   - `Atlantis.Editor.Model` continues referencing `Atlantis.Gameplay` alone (zero Avalonia, zero NuGet, zero reference to `Atlantis.Engine`).
   - It reads the versioned PE contract defined by ADR 0250 (`[assembly: AssemblyMetadata("Atlantis.GameplaySchema", "<atlantis.gameplay_schema/1>")]`) via pure-BCL `PEReader`/`MetadataReader` opened with `FileShare.ReadWrite | FileShare.Delete`, verified by cross-assembly tests against real `Atlantis.Engine.Generators` output.

3. **Isolated Child-Process Standalone Playtest with Verified `EditStateSnapshot` Restoration:**
   - In `--project` mode, Editor **Play / Stop** participates in `EditorOperation.Playtest`, captures an immutable `EditStateSnapshot` (`DocumentRevision`, `DocumentDirty`, `EntrySceneSha256`, selection, Edit camera pose, Gizmo state, Runtime transport state), pauses the Edit Runtime, and launches `atlantis_project run --project <dir>` as a tracked top-level OS child process without mutating unsaved edits on disk.
   - On Stop, natural exit, crash, or Editor shutdown, the Editor terminates the entire child process tree (`Kill(entireProcessTree: true)`), surfaces captured C# `file:line` script diagnostics, restores camera/selection/gizmo/transport state, and emits a verified `PlaytestRestoreReceipt` confirming scene-source and document-revision integrity. Non-project `--scene` Playtest remains completely unchanged.

## Consequences

### Positive

- Preserves clean module isolation: `Atlantis.Editor` never references `Atlantis.Engine` or loads user `GameLogic.dll` or `atlantis_runtime_capi.dll`, and zero NuGet packages or lock-file changes are needed.
- Keeps one authoritative implementation for glTF reimport and broken-reference analysis (`atlantis_project`), ensuring identical diagnostics across CLI, Editor, and Phase 02 AI agents.
- Guarantees that user gameplay bugs, infinite loops, or crashes during Playtest cannot crash the Editor, lock DLLs, or corrupt Edit-mode state.

### Negative / Trade-offs

- Standalone Playtest opens in its own top-level OS window rather than embedded inside the Editor Viewport pane (intentional trade-off for hard crash/GPU isolation per ADR 0243 D2.3).
- `GameplaySchemaInspectorModel` maintains a small pure-BCL parser (~120 lines) for the frozen `atlantis.gameplay_schema/1` PE metadata contract; conformance tests against real `Atlantis.Engine.Generators` output prevent any schema drift.

## Alternatives Considered

- **Reference `Atlantis.Engine.csproj` from `Atlantis.Editor.Model`:** Rejected; couples the out-of-process Editor library to the native-P/Invoke gameplay host assembly (`AllowUnsafeBlocks=true`, `atlantis_runtime_capi` interop) and adds cross-subsystem build/lock-file coupling for a ~120-line pure-BCL metadata reader.
- **Re-implement scene/material reference scanning in C# inside `Atlantis.Editor.Model`:** Rejected; violates ADR 0250's single-source-of-truth decision and risks parser drift from `Atlantis::AssetSystem`.
- **Auto-save unsaved Edit-mode scene changes to disk before Playtest:** Rejected; silently writing unsaved work violates Editor document safety and breaks clean Edit-state restoration guarantees.
