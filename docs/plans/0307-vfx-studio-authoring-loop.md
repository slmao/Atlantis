# Plan 0307: Atlantis VFX Studio Complete Authoring Loop

- **Spec:** [Spec 0307](../specs/0307-vfx-studio-authoring-loop.md)
- **ADR:** [ADR 0341](../adr/0341-vfx-structural-emitter-transactions-and-studio-persistence.md) (`Accepted`)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-25 (approved Spec 0307 + Plan 0307 + ADR 0341 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Complete the interactive VFX Studio authoring loop across `Atlantis.Vfx.Authoring`, `Atlantis.Editor.Model`, and `Atlantis.Editor/VfxEditor` so artists can create, structurally modify, tune, and safely save/reopen `.vfx.json` assets end-to-end with full Undo/Redo, DAG integrity, SHA-bound overwrite safety, and multi-tab unsaved-close protection.

## Tasks & Sequencing

1. **M1 — Authoring Session Fields, Preset Factory & Structural Emitter Transactions (`Atlantis.Vfx.Authoring`):**
   - Add `renderMode` (`0..3`) and `blendMode` (`0..1`) descriptors to `VfxModuleRegistry.cs` and wire them into `VfxAuthoringSession.ReadFieldValue` / `TryApplyFieldSet` (defaulting `MeshShape = Cube` when switching `renderMode` to `Mesh` from `None`).
   - Add `VfxEmitterModel.CreatePreset(string presetKind, string emitterId)` in `VfxDocument.cs` for `Billboard`, `Stretched`, `Ribbon`, `Mesh`, and `GpuCompute`.
   - Implement `CommitAddEmitter`, `CommitDuplicateEmitter`, and `CommitRemoveEmitter` on `VfxAuthoringSession.cs` with copy-before-commit validation, `LastEmitterProtected`, `SubEmitterDependency` DAG guard, `TargetEmitterIndex` fixup, linear Undo/Redo support, and explicit `StructuralSelectiveUndoUnsupported` guard in `SelectiveUndo`.
2. **M2 — Headless Workspace Helpers (`Atlantis.Editor.Model`):**
   - Extend `VfxEditorWorkspaceModel.cs` with `ActiveDocumentPath`, `GetDirtyDocumentIds()`, `SaveDocumentById(...)`, `AddEmitterFromPreset(...)`, `DuplicateSelectedEmitter()`, `RemoveSelectedEmitter()`, `CommitRenderMode(...)`, `CommitBlendMode(...)`, and `CommitSimulationTier(...)`, keeping `Atlantis.Editor.Model` 100% Avalonia-free and logging mutations to `ProtocolLog`.
3. **M3 — Studio UI File Persistence, Emitter Lifecycle, Full Module Inspector & Direct Gradient Drag (`Atlantis.Editor`):**
   - Update `VfxEditorTheme.cs` with compact `IconCopy` / `IconTrash` vector icons.
   - Update `VfxEditorWindow.cs`: add `Open…` (`Ctrl+O`), `Save` (`Ctrl+S`), `Save As…` controls + `StorageProvider` dialogs + SHA-bound overwrite confirmation modal + multi-tab `Window.Closing` dirty-draft guard (`Save All` / `Discard` / `Cancel`, honoring `suppressClosePrompt`); add `+ Billboard / + Stretched / + Ribbon / + 3D Mesh / + GPU` chips and `Duplicate` / `Delete` actions in the Left Dock.
   - Update `VfxInspectorPanel.cs`: add `RENDERING & SIMULATION TIER` card (`RenderMode` / `BlendMode` / `SimulationTier`), expand `SPAWN & TIMING` (`Rate / s`, `Emit Duration`, `Life Min/Max`, `Base Size`) and `MOTION, FORCES & SHADING` (`Speed Max`, `Gravity Y`, `Drag`), and upgrade the gradient canvas with direct horizontal stop dragging + click-to-insert.
   - Extend `--vfx-smoke` in `Program.cs` to exercise add/duplicate/remove emitter and mode switching cleanly.
4. **M4 — Automated Tests, Smoke & Visual Screenshot Verification:**
   - Add unit tests in `tests/csharp/Atlantis.Vfx.Tests/Program.cs` and `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`.
   - Run Release out-of-tree build (`--artifacts-path build/csharp_extra -warnaserror -nr:false`), `Atlantis.Vfx.Tests`, `Atlantis.Editor.Tests --repo`, `--vfx-smoke`, `--anim-smoke`, `--ui-smoke`, and capture/inspect live Avalonia desktop screenshots (`Author` Properties, `Author` Curves & Color, `Compare A/B`).

## Files Touched

- `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxModuleRegistry.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorTheme.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxInspectorPanel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/Program.cs`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`
- `docs/specs/0307-vfx-studio-authoring-loop.md`, `docs/plans/0307-vfx-studio-authoring-loop.md`, `docs/adr/0341-vfx-structural-emitter-transactions-and-studio-persistence.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Release out-of-tree build (`Atlantis.Vfx.Tests`, `Atlantis.Vfx.Cli`, `Atlantis.Editor`, `Atlantis.Editor.Tests` via `--artifacts-path build/csharp_extra -warnaserror -nr:false`) succeeded with 0 warnings, 0 errors, and 0 stray `bin`/`obj` folders.
- [x] `Atlantis.Vfx.Tests` passed 100% across all 5 suites (`vfx-codec-sim` 90/90, `vfx-session-guards` 30/30, `vfx-review` 75/75, `vfx-selective-undo` 11/11, `vfx-loopback-cli` 23/23 — 229/229 total), including all Spec 0307 structural emitter, `renderMode`/`blendMode`, DAG guard, and selective-undo boundary tests.
- [x] `Atlantis.Editor.Tests --repo` passed all `1881/1881` checks (`0` failed), including all `vfx-0307` round-trip persistence and emitter authoring checks, `editor_app: package policy`, and `csharp: rules`.
- [x] `Atlantis.Editor.exe --vfx-smoke`, `--anim-smoke`, and `--ui-smoke` all exited `0`.
- [x] Live Avalonia desktop screenshots (`1436×919`) visually verified `Open/Save/Save As`, `+ Emitter` palette, Duplicate/Delete header buttons, `RENDERING & SIMULATION TIER` card, expanded Spawn/Motion sliders, and `Compare A/B` with zero overlap or clipping.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++, shader, C ABI, `.avfx`, runtime, or NuGet package changes. See [definition-of-done.md](../process/definition-of-done.md).
