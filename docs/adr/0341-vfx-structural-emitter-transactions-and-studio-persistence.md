# ADR 0341: VFX Structural Emitter Transactions & Studio Persistence Contract

- **Status:** Accepted
- **Date:** 2026-12-25
- **Related Spec:** [Spec 0307](../specs/0307-vfx-studio-authoring-loop.md)
- **Related Plan:** [Plan 0307](../plans/0307-vfx-studio-authoring-loop.md)
- **Extends:** [ADR 0333](0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md)

## Context

[ADR 0333](0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md) established single-writer document identity, typed per-field selective undo, and exclusive-create / SHA-checked save safety on `VfxAuthoringSession`. To enable full interactive VFX authoring in `VfxEditorWindow` (creating/duplicating/removing emitters, switching `RenderMode`/`BlendMode`/`SimulationTier`, and persisting files via native dialogs with dirty-close protection), `VfxAuthoringSession` needs structural emitter transactions whose undo semantics and sub-emitter DAG invariants must remain unambiguous.

## Decision

1. **Copy-Before-Commit Structural Emitter Transactions (`CommitAddEmitter`, `CommitDuplicateEmitter`, `CommitRemoveEmitter`):**
   - Structural emitter mutations execute inside `VfxAuthoringSession._syncRoot` against a cloned `VfxEffectDocument`, pass `VfxBinaryCompiler.Validate` before committing, push a full `UndoFrame`, increment revision, clear redo and stale proposals, and record a history entry (`emitter.add` / `emitter.remove`).
   - `CommitRemoveEmitter` enforces two hard invariants:
     - `LastEmitterProtected`: a VFX document must keep at least one emitter.
     - `SubEmitterDependency`: an emitter referenced by any surviving emitter's `SubEmitters` (by `TargetEmitterId` or `TargetEmitterIndex`) cannot be removed until its incoming trigger references are removed first, preventing dangling DAG indices. Surviving `TargetEmitterIndex` references pointing after the removed slot are decremented atomically on the candidate copy.
2. **Linear Undo for Structural Changes vs. Typed Selective Undo for Property Changes:**
   - Linear `UndoLast` / `Redo` restores structural emitter add/duplicate/remove transactions atomically via `UndoFrame` document snapshots.
   - `SelectiveUndo` remains scoped to non-structural per-field transactions (per ADR 0333); invoking `SelectiveUndo` on a transaction containing `emitter.add` or `emitter.remove` returns explicit `StructuralSelectiveUndoUnsupported` without mutating state.
3. **Canonical `renderMode` & `blendMode` Registry Fields:**
   - `renderMode` (`0..3`) and `blendMode` (`0..1`) join `VfxModuleRegistry` and `VfxAuthoringSession.TryApplyFieldSet` so they inherit OCC, AI-lock scope enforcement, Undo/Redo, and Selective Undo automatically. Switching `renderMode` to `Mesh` when `MeshShape == None` defaults `MeshShape` to `Cube` on the candidate copy so compilation always succeeds cleanly.
4. **SHA-Bound Overwrite Prompt & Multi-Tab Unsaved Close Guard in Studio UI:**
   - `VfxEditorWindow` routes `Open…`, `Save`, and `Save As…` through `VfxEditorWorkspaceModel` → `VfxAuthoringSession.OpenFile` / `Save`. On `FileAlreadyExists`, `FileChanged`, or `FileDeletedExternally`, user confirmation re-submits `Save` with `forceOverwrite: true` and `expectedTargetSha256` from the conflict result, preserving TOCTOU protection against concurrent disk writes. Closing the window while any open tab is dirty prompts `Save All` / `Discard` / `Cancel` (bypassed only when `suppressClosePrompt` is set for automated smoke runs).

## Consequences

- **Positive:** Artists can author complete `.vfx.json` assets from scratch inside Atlantis VFX Editor with zero raw JSON editing, while preserving every safety invariant from ADR 0333 and ADR 0337.
- **Trade-off:** Structural emitter additions/removals use linear Undo/Redo rather than out-of-order Selective Undo; this avoids ambiguous re-indexing of emitter arrays and sub-emitter references after subsequent edits.
- **No external blast radius:** Zero C++, Vulkan, shader, C ABI, `.avfx` binary, MCP wire, or NuGet changes.

## Alternatives Considered

- **Auto-cascade deletion of incoming sub-emitter rules on `CommitRemoveEmitter`:** Rejected because silently stripping trigger edges on another (possibly AI-locked) emitter violates explicit scope boundaries; refusing with `SubEmitterDependency` makes dependencies visible and safe.
- **Supporting out-of-order Selective Undo on `emitter.remove`:** Rejected because re-inserting a deleted emitter after later edits/re-additions introduces ID collisions and index drift; linear Undo already provides exact snapshot rollback.
