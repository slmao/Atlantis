# Spec 0307: Atlantis VFX Studio Complete Authoring Loop (File Persistence, Structural Emitter Lifecycle & Full Module Editing)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Approval:** slmao, 2026-12-25 (joint sign-off authorizing Spec 0307 + Plan 0307 + ADR 0341 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0307](../plans/0307-vfx-studio-authoring-loop.md)
- **Related ADR(s):** [ADR 0341](../adr/0341-vfx-structural-emitter-transactions-and-studio-persistence.md) (`Accepted`, extends [ADR 0333](../adr/0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Complete the end-to-end interactive VFX authoring loop in Atlantis VFX Editor (`Spec 0304`) so artists can create, edit, and persist production `.vfx.json` assets entirely from the Studio UI without hand-editing JSON: native file **Open / Save / Save As** with SHA-bound overwrite conflict prompts and multi-tab **unsaved-changes close protection**, transactional **emitter Add / Duplicate / Remove** with sub-emitter DAG protection and linear Undo/Redo, **RenderMode / BlendMode / SimulationTier** switching, full **Spawn / Timing / Velocity / Gravity / Drag / Size** module controls, and direct horizontal stop dragging on the lossless RGBA gradient bar.

## Problem

While [Spec 0304](0304-vfx-editor-studio-visual-redesign.md) unified the VFX Editor's Studio layout and visual language, three authoring gaps remain before an artist can complete the full `Edit → Switch → Reopen → AI Propose → Human Edit → Selective Undo → Save & Reopen` workflow (highlighted in `Atlantis_VFX_V1_Review_695e979.md` §下半程 #1):

1. **Missing UI file persistence & close guard:** `VfxAuthoringSession` supports safe atomic `OpenFile` and `Save` (with `FileAlreadyExists` / `FileChanged` / `FileDeletedExternally` SHA checks from Spec 0298), but `VfxEditorWindow` has no `Open…`, `Save (Ctrl+S)`, `Save As…`, conflict confirmation dialog, or multi-tab dirty-close prompt.
2. **No structural emitter authoring:** Artists cannot add (`Billboard` / `Stretched` / `Ribbon` / `3D Mesh` / `GPU Compute`), duplicate, or remove emitters through `VfxAuthoringSession` or the Studio UI, nor switch an emitter's `RenderMode`, `BlendMode`, or `SimulationTier` interactively.
3. **Partial module parameter exposure & indirect gradient editing:** Core parameters already supported by `VfxAuthoringSession` (`ratePerSecond`, `emitDurationTicks`, `lifeTicksMin`, `sizeMin`/`sizeMax`, `speedMax`, `gravityY`, `drag`) are not exposed in `VfxInspectorPanel`, and gradient stop markers on the color bar require slider scrubbing rather than direct pointer dragging.

## Goals & Non-Goals

- **Goals:**
  - Expose canonical `renderMode` and `blendMode` fields in `VfxModuleRegistry` + `VfxAuthoringSession`, and add atomic, validated, undoable structural emitter transactions (`CommitAddEmitter`, `CommitDuplicateEmitter`, `CommitRemoveEmitter`) with sub-emitter DAG protection (`SubEmitterDependency`) and last-emitter protection (`LastEmitterProtected`).
  - Wire complete non-destructive file workflow (`Open…`, `Save`, `Save As…`, `Ctrl+O` / `Ctrl+S`, SHA-bound overwrite confirmation dialog on `FileAlreadyExists` / `FileChanged` / `FileDeletedExternally`, and `Window.Closing` dirty-draft confirmation across all open tabs) into `VfxEditorWorkspaceModel` and `VfxEditorWindow`.
  - Add quick-add preset chips (`+ Billboard`, `+ Stretched`, `+ Ribbon`, `+ 3D Mesh`, `+ GPU`) plus `Duplicate` / `Delete` controls in the Left Dock Emitter Hierarchy.
  - Expand `VfxInspectorPanel` with a `RENDERING & SIMULATION TIER` card (`RenderMode`, `BlendMode`, `SimulationTier`), full Spawn/Timing/Velocity/Gravity/Drag/Size controls, and direct horizontal drag + click-to-add stop manipulation on the lossless RGBA gradient bar.
  - Preserve 100% compatibility with existing `.vfx.json` schema, `.avfx v5` binary format, C++ runtime/shaders/C ABI, MCP loopback protocol, NuGet policy (`allowed_packages.txt` untouched), and all existing `Atlantis.Vfx.Tests` + `Atlantis.Editor.Tests`.
- **Non-Goals:**
  - No changes to C++ native engine, Vulkan shaders, C ABI, `.avfx` binary header/version, `Atlantis.Mcp`, or project `cook`/`publish` build pipelines (tracked for a separate follow-up spec).
  - No free-form node-graph editor or multi-emitter sub-emitter rule wiring dialog in this milestone.

## Requirements

1. **R1 (Canonical Render/Blend Fields & Preset Emitter Factory — `Atlantis.Vfx.Authoring`):**
   - Register `renderMode` (`0=Billboard, 1=StretchedBillboard, 2=Ribbon, 3=Mesh`) and `blendMode` (`0=PremultipliedAlpha, 1=Additive`) in `VfxModuleRegistry` (`output.sprite` module) and handle them in `VfxAuthoringSession.ReadFieldValue` / `TryApplyFieldSet` (with full OCC, Undo/Redo, AI-lock check, and typed Selective Undo). When switching `renderMode` to `Mesh` while `MeshShape == None`, automatically set `MeshShape = Cube` inside the candidate copy before validation.
   - Add `VfxEmitterModel.CreatePreset(string presetKind, string emitterId)` producing compiler-clean, simulation-ready emitters for `"Billboard"`, `"Stretched"`, `"Ribbon"`, `"Mesh"`, and `"GpuCompute"`.

2. **R2 (Transactional Structural Emitter Operations — `Atlantis.Vfx.Authoring`):**
   - Add `CommitAddEmitter`, `CommitDuplicateEmitter`, and `CommitRemoveEmitter` on `VfxAuthoringSession` following the same lock, `requestId`, `expectedRevision`, `VfxActorKind` policy, `IsReadOnly`, and `VfxBinaryCompiler.Validate` copy-before-commit contract as `CommitSizeCurveEdit`:
     - `CommitAddEmitter`: rejects duplicate/blank ID (`DuplicateEmitterId` / `InvalidEmitterId`), validates candidate, records `emitter.add` history transaction, pushes `UndoFrame`, increments revision, clears redo & stale proposal.
     - `CommitDuplicateEmitter`: clones source emitter with a unique ID, sets `AiLocked = false` on the duplicate, validates candidate, pushes `UndoFrame`, increments revision.
     - `CommitRemoveEmitter`: rejects when `Emitters.Count <= 1` (`LastEmitterProtected`), rejects when `actor == Agent && emitter.AiLocked` (`ScopeDenied`), rejects when any other emitter's `SubEmitters` references this emitter by `TargetEmitterId` or `TargetEmitterIndex` (`SubEmitterDependency`), adjusts remaining `TargetEmitterIndex` indices cleanly on the candidate copy, validates candidate, pushes `UndoFrame`, increments revision.
     - Linear `UndoLast` / `Redo` restores structural emitter add/duplicate/remove transactions atomically. Attempting `SelectiveUndo` on a structural transaction (`emitter.add` / `emitter.remove`) returns explicit `StructuralSelectiveUndoUnsupported` without mutating document state (per [ADR 0341](../adr/0341-vfx-structural-emitter-transactions-and-studio-persistence.md)).

3. **R3 (Workspace Model Authoring & Persistence Helpers — `Atlantis.Editor.Model`):**
   - Expose `ActiveDocumentPath`, `GetDirtyDocumentIds()`, `SaveDocumentById(string documentId, string? targetPath, bool forceOverwrite, string? expectedTargetSha256)`, `AddEmitterFromPreset(string presetKind)`, `DuplicateSelectedEmitter()`, `RemoveSelectedEmitter()`, `CommitRenderMode(string, VfxRenderKind)`, `CommitBlendMode(string, VfxBlendKind)`, and `CommitSimulationTier(string, VfxSimulationTierKind)` on `VfxEditorWorkspaceModel` (100% Avalonia-free), logging all mutations to `ProtocolLog` and updating `SelectedEmitterId` cleanly after add/duplicate/remove.

4. **R4 (Studio File Open / Save / Save As, Overwrite Confirmation & Unsaved Close Guard — `Atlantis.Editor`):**
   - Add `Open…` (`Ctrl+O`), `Save` (`Ctrl+S`), and `Save As…` actions in `VfxEditorWindow` (laid out cleanly with zero toolbar clipping at `1420×880`).
   - `Open…` uses Avalonia `StorageProvider.OpenFilePickerAsync` (`*.vfx.json`) and calls `_model.OpenFile(path)`.
   - `Save` writes directly to `ActiveDocumentPath` when bound, or invokes `SaveFilePickerAsync` (`<docId>.vfx.json`) when unbound; `Save As…` always prompts for a target path.
   - When `SaveActive` / `SaveDocumentById` returns `FileAlreadyExists`, `FileChanged`, or `FileDeletedExternally`, present a Studio confirmation dialog offering `Overwrite` (re-invoking with `forceOverwrite: true, expectedTargetSha256: res.DiskSha256`) or `Cancel`, preserving the in-memory draft on cancel or concurrent re-change.
   - Hook `Window.Closing`: if `!_suppressClosePrompt` and `_model.GetDirtyDocumentIds().Count > 0`, cancel close and present a Studio modal (`Save All` / `Discard` / `Cancel`). Standalone `--vfx-smoke` sets `suppressClosePrompt: true` so automated smoke tests exit cleanly.

5. **R5 (Emitter Palette, Full Module Inspector & Direct Gradient Stop Dragging — `Atlantis.Editor`):**
   - Left Dock: add the 5 compact preset add chips (`+ Billboard`, `+ Stretched`, `+ Ribbon`, `+ 3D Mesh`, `+ GPU`) above the emitter tree, plus `Duplicate` and `Delete` actions for the selected emitter in the `EMITTERS & SUB-DAG` header.
   - Right Inspector `Properties`: add `RENDERING & SIMULATION TIER` card (`RenderMode`, `BlendMode`, `SimulationTier` dropdowns); expand `SPAWN & TIMING (60 HZ)` with `Rate / s`, `Emit Duration (ticks, 0=Burst)`, `Life Min`, `Life Max`, and `Base Size`; expand `MOTION, FORCES & SHADING` with `Speed Max`, `Gravity Y`, and `Drag`.
   - Right Inspector `Curves & Color`: support smooth horizontal pointer dragging of gradient stop markers directly on the gradient canvas (updating stop position live without rebuilding controls mid-drag and committing via `CommitColorStops` on release or via `Apply`), plus clicking empty bar space to insert a new stop (up to 8).

## Architectural Impact

**Yes (minor additive public API on `Atlantis.Vfx.Authoring`)** — adds structural emitter transactions (`CommitAddEmitter` / `CommitDuplicateEmitter` / `CommitRemoveEmitter`), canonical `renderMode` / `blendMode` registry fields, and explicit `StructuralSelectiveUndoUnsupported` boundary on `VfxAuthoringSession`. Recorded in [ADR 0341](../adr/0341-vfx-structural-emitter-transactions-and-studio-persistence.md) (extends ADR 0333). Zero C++, Vulkan, shader, C ABI, `.avfx`, MCP wire, or NuGet changes.

## Verification Plan

1. `Atlantis.Vfx.Tests`: unit checks for `renderMode`/`blendMode` edits & selective undo, `VfxEmitterModel.CreatePreset` (all 5 presets compile & simulate cleanly), `CommitAddEmitter` / `CommitDuplicateEmitter` / `CommitRemoveEmitter` + Undo/Redo, `LastEmitterProtected`, `SubEmitterDependency` rejection, and `StructuralSelectiveUndoUnsupported` guard.
2. `Atlantis.Editor.Tests --repo`: `vfx-0307` checks covering `ActiveDocumentPath`, `GetDirtyDocumentIds`, full `Edit → Switch → AI Propose → Accept → Human Edit → Selective Undo → Save → Reopen` round-trip verification, `AddEmitterFromPreset` / `DuplicateSelectedEmitter` / `RemoveSelectedEmitter`, `CommitRenderMode` / `CommitBlendMode` / `CommitSimulationTier` (including CPU→GPU sub-emitter rejection), plus all pre-existing `VfxEditorTests` and `package policy` / `csharp: rules`.
3. Release out-of-tree build (`--artifacts-path build/csharp_extra -warnaserror -nr:false`), standalone `--vfx-smoke` (exercising add/duplicate/remove/mode switch + zero prompt hang), `--anim-smoke`, `--ui-smoke`, and live Avalonia desktop screenshot verification (`1436×919`) confirming zero toolbar/panel overlap or clipping.
