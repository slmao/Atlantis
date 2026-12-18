# ADR 0251: Editor `--project` Orchestration, Contract-Only Zero-Load PE Schema, and Isolated Standalone Playtest

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md) integrates standalone project workflows, static gameplay schema inspection, broken-reference navigation, and C# Playtest into `Atlantis Editor App` while preserving three boundaries: out-of-process `atlantis.remote/1` isolation ([ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)), zero user-DLL loading in Edit mode ([ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.3, [ADR 0250](0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md)), and one authoritative C++ cook/diagnostics CLI ([ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0250](0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md)).

## Decision

1. **Delegate Project Build, glTF Reimport & Diagnostics to `atlantis_project.exe`:** `Atlantis.Editor --project <dir>` parses `atlantis.project.json` v1 in `Atlantis.Editor.Model`, launches Edit-mode `atlantis_runtime.exe` via existing Spec 0194 dynamic-catalog flags, and delegates build/check/import-gltf to `atlantis_project.exe` off the UI thread (zero C++ or protocol edits).
2. **Contract-Only PE Schema Reader in `Atlantis.Editor.Model`:** Keep `Atlantis.Editor.Model` dependent on `Atlantis.Gameplay` alone (no `Atlantis.Engine` reference, no NuGet, no lock-file changes). Read `AssemblyMetadata("Atlantis.GameplaySchema")` (`atlantis.gameplay_schema/1`) via BCL `PEReader`/`MetadataReader` with `FileShare.ReadWrite | FileShare.Delete`, verified by cross-assembly tests against `Atlantis.Engine.Generators`.
3. **Isolated Child-Process Playtest with Verified Edit-State Restoration:** In `--project` mode, **Play / Stop** captures `EditStateSnapshot`, pauses Edit Runtime, never auto-saves unsaved edits, runs `atlantis_project run` in a tracked top-level child process tree, kills the full tree on Stop/exit/shutdown, surfaces C# `file:line` diagnostics, restores camera/selection/gizmo/transport state, and emits `PlaytestRestoreReceipt`. Non-project `--scene` Playtest is unchanged.

## Consequences

- **Positive:** Preserves clean separation between out-of-process Editor tooling and `Atlantis.Engine` P/Invoke hosting; reuses one authoritative C++ reference analyzer; isolates Editor stability and Edit state from user-script crashes or DLL locks.
- **Trade-offs:** Standalone Playtest uses its own top-level OS window rather than `NativeControlHost`; `Atlantis.Editor.Model` maintains a small (~120-line) BCL parser for the frozen `atlantis.gameplay_schema/1` PE contract (guarded by generator-output conformance tests).

## Alternatives Considered

- **Reference `Atlantis.Engine` from `Atlantis.Editor.Model`:** Rejected — pulls the `unsafe`/P/Invoke C ABI host assembly into the pure-remote Editor library and churns lock files.
- **Duplicate scene reference scanning in C#:** Rejected — risks drift from `Atlantis::AssetSystem` (ADR 0250).
- **Auto-save unsaved scenes before Playtest:** Rejected — violates document safety and clean Edit-state restoration.
