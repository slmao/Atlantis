# Plan 0222: Editor Inspector Gameplay Component Authoring, Undo & Atomic Sidecar Save (M4-4)

- **Spec:** [Spec 0222](../specs/0222-m4-editor-inspector-component-authoring.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0222 R1–R4 (M4-4) strictly inside `src/editor_app/`: built-in + PE gameplay schema merge, pure-BCL `atlantis.scene_components/1` document/validation/atomic-save model, per-scene editing session with chronological `CombinedUndoRouter`, and the `--project` Inspector **"Gameplay Components"** UI with full `Add`/`Remove`/field-edit/Entity-picker/Undo/Save/Leave/Playtest integration.

## Milestones

1. **M1 — Schema Merge, Scene-GUID Resolution & Sidecar Document Model (`R1`, `R2`):**
   - Extend `src/editor_app/Atlantis.Editor.Model/StandaloneProjectModel.cs` with `TryResolveSceneGuidForSource` and `ResolveSceneComponentsPath`.
   - Extend `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs` with contract-matched built-in physics schemas (`BoxCollider`, `TriggerBox`), `MergeWithBuiltIns`, and persistable-field eligibility.
   - Add `src/editor_app/Atlantis.Editor.Model/GameplayComponentsDocument.cs` implementing strict `atlantis.scene_components/1` parsing, canonical UTF-8 JSON formatting, `GSC001`–`GSC005` validation, read-only malformed/future-schema preservation, and atomic `.tmp` + `Flush(true)` + replace save.
2. **M2 — Editing Session & Interleaved Undo Coordinator (`R3`):**
   - Add `src/editor_app/Atlantis.Editor.Model/GameplayComponentsSession.cs` implementing `AddComponent` (valid defaults), `RemoveComponent`, `SetField`, `RemoveOrphanEntities`, local Undo/Redo (`MaxDepth = 128`), `IsDirty`, and `CombinedUndoRouter` interleaving native `EditHistory` with sidecar undo/redo.
3. **M3 — Inspector UI & MainWindow Lifecycle Integration (`R3`, `R4`):**
   - Add `src/editor_app/Atlantis.Editor/GameplayComponentsInspectorControl.cs` rendering collapsible component cards, typed scalar/flag/vector/EntityGuid-picker/AssetGuid editors, inline diagnostics, read-only banner, and searchable `+ Add Gameplay Component` flyout.
   - Add `src/editor_app/Atlantis.Editor/MainWindow.GameplayComponents.cs` and wire minimal hooks into `MainWindow.Inspector.cs`, `MainWindow.DocumentLifecycle.cs`, `MainWindow.Menus.cs`, `MainWindow.ProjectWorkflow.cs`, `MainWindow.Viewport.cs`, and `MainWindow.cs` (every file strictly `<= 1,500` lines).
4. **M4 — Verification Suites & Doc Sync:**
   - Add `src/editor_app/tests/Atlantis.Editor.Tests/GameplayComponentsAuthoringTests.cs` and hook it into `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` (covering canonical/schema conformance, all v1 field kinds, Undo/Redo & `CombinedUndoRouter`, negative/read-only safety, and `RuinsAdventure` copy save -> reopen -> `atlantis_project check` E2E).
   - Run full `ctest -L editor_app`, verify `VVL_HITS=0` and `atlantis_runtime --gate --applies` (`applies:false`), and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/editor_app/Atlantis.Editor.Model/StandaloneProjectModel.cs` (modified)
- `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs` (modified)
- `src/editor_app/Atlantis.Editor.Model/GameplayComponentsDocument.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/GameplayComponentsSession.cs` (new)
- `src/editor_app/Atlantis.Editor/GameplayComponentsInspectorControl.cs` (new)
- `src/editor_app/Atlantis.Editor/MainWindow.GameplayComponents.cs` (new)
- `src/editor_app/Atlantis.Editor/{MainWindow.cs,MainWindow.Inspector.cs,MainWindow.DocumentLifecycle.cs,MainWindow.Menus.cs,MainWindow.ProjectWorkflow.cs,MainWindow.Viewport.cs}` (modified — minimal delegation hooks)
- `src/editor_app/tests/Atlantis.Editor.Tests/GameplayComponentsAuthoringTests.cs` (new)
- `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to C++ source (`src/core/`, `src/platform/`, `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/runtime/`, `src/editor/`, `src/tools/`), `src/csharp/`, `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or any NuGet/lock file. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L editor_app` passes 100%, including `editor_app: package policy`, `editor_app: camera convention` (new `GameplayComponentsAuthoringTests`, cross-assembly schema/canonical conformance, `EditorArchitectureGuardChecks`), `editor_app: headless smoke`, and `editor_app: integration on the default scene` (`VVL_HITS=0`).
- [ ] `RuinsAdventure` temporary-copy round-trip passes (`GameplayComponentsSession` edit -> atomic save -> reopen persistence -> `atlantis_project check --json` exit `0`).
- [ ] `atlantis_runtime --gate --applies` confirms `applies:false` (zero native C++ runtime/rendering files touched).

## Rollback & Definition of Done

Revert the implementation PR commit; all changes are self-contained inside `src/editor_app/` with zero C++, C ABI, protocol, or `src/csharp/` modifications. See [definition-of-done.md](../process/definition-of-done.md).
