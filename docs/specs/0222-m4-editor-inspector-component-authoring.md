# Spec 0222: Editor Inspector Gameplay Component Authoring, Undo & Atomic Sidecar Save (M4-4)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0222](../plans/0222-m4-editor-inspector-component-authoring.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md), [ADR 0263](../adr/0263-editor-gameplay-component-sidecar-editing-and-undo.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-4** (visual Gameplay Component authoring in the `--project` Editor Inspector) strictly inside `src/editor_app/` (`Atlantis.Editor.Model` + `Atlantis.Editor`) with **zero C++, C ABI, protocol, `Atlantis.Engine`, shader, or NuGet/lock-file changes**:
1. **Built-In + Zero-Load PE Schema Merge (`R1`):** Merge the built-in `Atlantis.Engine.BoxCollider` (32B) and `Atlantis.Engine.TriggerBox` (36B) layouts with the zero-load PE `Atlantis.GameplaySchema` reader in `Atlantis.Editor.Model`, keeping `Atlantis.Editor.Model` strictly pure-BCL + `Atlantis.Gameplay` only (zero `Assembly.Load`, zero `Atlantis.Engine` reference).
2. **Strict `atlantis.scene_components/1` Sidecar Model & Atomic Save (`R2`):** Resolve `<project>/gameplay/scenes/<active-scene-guid>.components.json` for the open project scene, parse/validate all persisted v1 field kinds (`GSC001`–`GSC005`), preserve malformed or future-schema files read-only (never silently overwriting), and save canonical UTF-8 JSON (byte-identical to `Atlantis.Engine.SceneComponents`) atomically via `.tmp` + `Flush(true)` + replace.
3. **Interleaved Undo/Redo, Dirty Tracking & Safe Leave/Playtest (`R3`):** Provide per-scene `GameplayComponentsSession` (`Add`, `Remove`, `SetField`, `RemoveOrphans`, `MaxDepth = 128` Undo/Redo) coordinated chronologically with native `EditHistory` via `CombinedUndoRouter`, unified `Ctrl+S` / dirty indicators / `AskToLeave` save-or-discard confirmation, and non-auto-save preservation across isolated Playtest.
4. **Inspector Gameplay Components UI (`R4`):** Append a collapsible **"Gameplay Components"** section to the selected single entity's Inspector in `--project` mode with searchable `+ Add Gameplay Component`, `Remove`, typed field editors (including `CheckBox` flags for built-in physics components, multi-axis vector editors, searchable scene `EntityGuid` picker with jump-to-entity, `AssetGuid` input), and inline `GSC002`/`GSC005` diagnostics.

## Problem & Goals

- Today (`Spec 0210` + `Spec 0218` + `Spec 0221`), level authors in `--project` mode can only view a read-only Gameplay Schema summary and must hand-edit `gameplay/scenes/<scene-guid>.components.json` in an external text editor to tune `CheckpointConfig`, `BoxCollider`, or `TriggerBox` values.
- **Goals:** Let a level author attach, edit, undo/redo, validate, and atomically save gameplay components directly inside the Editor Inspector — closing and reopening the Editor (or launching Playtest / `atlantis_project check`) observes the exact persisted values with zero `GameLogic` recompilation.

## Non-Goals

- No Prefab component override inheritance, multi-entity batch editing of gameplay components, or live Viewport wireframe gizmos for `BoxCollider`/`TriggerBox` (separate follow-up specs).
- No changes to `atlantis.remote/1`, C++ Runtime/Authoring/Tools, `src/csharp/` (`Atlantis.Gameplay`, `Atlantis.Engine`, `Atlantis.Engine.Generators`, `Atlantis.ComponentsCli`), `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or `src/editor_app/` NuGet lock files.

## Requirements

- **R1 — Contract-Only Built-In + PE Schema Resolution (`Atlantis.Editor.Model`):**
  - `StandaloneProjectManifest` adds `TryResolveSceneGuidForSource(string? sourcePath)` (reading `assets/asset_catalog.txt` `type=scene` entries with fallback to `EntrySceneGuid`) and `ResolveSceneComponentsPath(AssetGuid sceneGuid)`.
  - `GameplaySchemaInspectorModel` exposes contract-matched built-in schemas (`Atlantis.Engine.BoxCollider` 32B, `Atlantis.Engine.TriggerBox` 36B) and `MergeWithBuiltIns(GameplaySchemaSnapshot)` so built-in physics components are always authorable even when `GameLogic.dll` declares zero user `[AtlantisComponent]` structs.
  - Persisted-field eligibility excludes `Struct` kind (v1 runtime-only nested structs), matching Spec 0218.
  - Cross-assembly conformance tests verify built-in descriptors match `Atlantis.Engine.BuiltInComponents` field-for-field and `TypeId`-for-`TypeId`.

- **R2 — Strict `atlantis.scene_components/1` Document, Validation & Atomic Save:**
  - `GameplayComponentsDocument` parses and canonically formats `atlantis.scene_components/1` (2-space indent, LF, trailing newline, entities sorted by canonical GUID, components sorted by full type name, fields sorted by name Ordinal, shortest round-trip invariant floats with `-0` normalized to `0`), matching `Atlantis.Engine.SceneComponents` byte-for-byte.
  - Missing sidecar file opens as a clean empty mutable document (no file created unless components are added and saved).
  - Malformed JSON, duplicate keys, unknown root properties, or unsupported schema versions (`!= "atlantis.scene_components/1"`) open in **Read-Only Error Mode** displaying the diagnostic and refusing save/overwrite so user data is never destroyed.
  - Validates all v1 field kinds (`Int8..UInt64`, `Float32`, `Float64`, `Vector2/3/4`, `Quaternion`, `EntityGuid`, `AssetGuid`), non-negative `LocalHalfExtents` and binary `0/1` flags on built-in physics components (`GSC005`), and `EntityGuid` membership in live scene entities (`GSC002`).
  - Atomic save writes `.tmp`, calls `Flush(flushToDisk: true)`, and atomically replaces the target file only when validation reports zero errors.

- **R3 — Editing Session, Interleaved Undo/Redo & Document Lifecycle Integration:**
  - `GameplayComponentsSession` supports `AddComponent` (with valid deterministic defaults: e.g. `BoxCollider` `HalfExtents=[0.5,0.5,0.5], LayerMask=1, InheritScale=1, InheritRotation=1, Enabled=1`; `TriggerBox` `HalfExtents=[0.5,0.5,0.5], LayerMask=2, TagId=0, Enabled=1`; `Quaternion=[0,0,0,1]`; numeric `0`), `RemoveComponent`, `SetField`, `RemoveOrphanEntities`, bounded Undo/Redo (`MaxDepth = 128`), and `IsDirty` tracking against the last saved/loaded snapshot.
  - `CombinedUndoRouter` interleaves native `EditHistory` edits and local `GameplayComponentsSession` edits chronologically so `Ctrl+Z` / `Ctrl+Y` and toolbar Undo/Redo act on the most recent edit with descriptive labels.
  - Entity rename in native Hierarchy preserves `EntityGuid` seamlessly; native entity destruction flags orphaned sidecar entries with `GSC002` and offers explicit orphan cleanup.
  - `Ctrl+S` / Save button enables when either native scene OR gameplay components are dirty; saving commits both (aborting sidecar write with inline diagnostics if invalid) and refreshes `atlantis_project check --json` asynchronously.
  - `AskToLeave` (window close, Reopen, scene switch) prompts to Save/Discard when gameplay components are dirty; isolated Playtest preserves ADR 0251 D3 (never auto-saves; keeps unsaved component edits & undo stack intact across Play/Stop).

- **R4 — Inspector Gameplay Components UI (`Atlantis.Editor`):**
  - Rendered inside the selected single entity's Inspector (below native components) in `--project` mode only; non-project `--scene` sessions are untouched.
  - Shows collapsible cards per attached gameplay component with `Remove`, typed inputs (`TextBox` for scalars, `CheckBox` for built-in physics `0/1` flags, compact `X/Y/Z(/W)` inputs for vectors/quaternions, searchable scene `EntityGuid` ComboBox picker with Copy GUID and Jump-to-Entity, `AssetGuid` input), inline `GSC002`/`GSC005` error text, and searchable `+ Add Gameplay Component` flyout.
  - Strictly satisfies `EditorArchitectureGuardChecks` (`Atlantis.Editor.Model` zero Avalonia refs; every `MainWindow*.cs` and `Panes/*.cs` `<= 1,500` lines).

## Design

```mermaid
flowchart LR
    PE["GameLogic.dll (PE Metadata)"] --> SM["GameplaySchemaInspectorModel + BuiltInComponents"]
    JSON["gameplay/scenes/<guid>.components.json"] --> DOC["GameplayComponentsDocument (Strict JSON + GSC001-GSC005)"]
    SM --> SESS["GameplayComponentsSession (Add/Edit/Remove + Undo/Redo)"]
    DOC --> SESS
    SESS <--> ROUTER["CombinedUndoRouter <-> Native EditHistory"]
    SESS --> UI["GameplayComponentsInspectorControl (Avalonia)"]
    SESS -->|"Atomic .tmp + Flush + Replace"| JSON
    JSON -->|"Post-save check"| CLI["atlantis_project check (Atlantis.ComponentsCli)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0263](../adr/0263-editor-gameplay-component-sidecar-editing-and-undo.md) (contract-only pure-BCL sidecar authoring model in `Atlantis.Editor.Model`, chronological `CombinedUndoRouter` coordinating local sidecar undo with remote `EditHistory`, and unified Save/Leave lifecycle without touching `atlantis.remote/1` or `Atlantis.Engine`).

## Alternatives Considered

- **Add `Atlantis.Engine` as a ProjectReference of `Atlantis.Editor.Model`:** Rejected — violates ADR 0251 D2 by pulling `unsafe`/P/Invoke runtime-host bindings into the out-of-process remote Editor model library.
- **Route gameplay component edits through `atlantis.remote/1` / C++ `AuthoringSession`:** Rejected — native C++ Authoring has no knowledge of C# `[AtlantisComponent]` schemas (ADR 0259 D1); keeping sidecar authoring managed avoids protocol and C++ churn while sharing the exact `atlantis.scene_components/1` contract verified by `atlantis_project check`.
- **Maintain a separate Undo/Redo toolbar strictly for gameplay components:** Rejected — confusing UX when a level author adjusts a platform Transform and its `BoxCollider` back-to-back; `CombinedUndoRouter` makes `Ctrl+Z`/`Ctrl+Y` seamless across both lanes.

## Verification Plan

1. **Headless Model, Conformance & Architecture Tests (`ctest -L editor_app`, `editor_app: camera convention`):** Verify byte-for-byte canonical JSON parity against `RuinsAdventure`'s committed sidecar, cross-assembly built-in schema parity against `Atlantis.Engine.dll`, all v1 field kinds, `Add`/`Remove`/`SetField`/`Undo`/`Redo`, `CombinedUndoRouter` interleaving, read-only malformed/future-schema protection, `GSC002`/`GSC005` save refusal, orphan cleanup, `EditorArchitectureGuardChecks` (line limits & zero Avalonia in Model), and `editor_app: package policy`.
2. **End-to-End `RuinsAdventure` Editor Authoring Round-Trip (`Atlantis.Editor.Tests`):** Modify Checkpoint B `RespawnOffset.Y` and `CrystalPlaza` `BoxCollider` via `GameplayComponentsSession` on a temporary copy of `RuinsAdventure`, save atomically, reopen to confirm persistence, and run `atlantis_project check --json` (invoking `Atlantis.ComponentsCli`) asserting exit `0` and `0` issues.
3. **Existing Editor Smoke & Integration Regression + Gate Check:** Run full `ctest -L editor_app` (including GPU smoke & integration tests, `VVL_HITS=0`) and verify `atlantis_runtime --gate --applies` reports `applies:false`.
