# ADR 0306: UI Canonical Document Identity, Undoable Theme Operations, and Separated Disk-Save Authorization

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-22 (joint Spec 0269 + ADR 0306 + Plan 0269 sign-off)
- **Related Spec:** [Spec 0269](../specs/0269-ui-m10r-batch-a-draft-template-and-auth-safety.md)

## Context

The M10-R review (`ae29bfe`) identified architectural gaps in `Atlantis.Ui.Authoring` and `Atlantis.Editor.Model`:
1. Open UI documents and AI authorization were keyed solely by `DocumentId`, allowing a same-ID file at a different path to overwrite an open tab and inherit AI write/save authorization.
2. Document theme changes (`SetDocumentTheme`) mutated `Document.Theme` directly outside `UiUndoHistory`, so Undo skipped the theme change and reverted an earlier node edit instead.
3. Toggling `Allow AI Disk Save` re-evaluated `AiScopeCeiling` from the current Editor selection, coupling disk-save permission to scope selection; meanwhile, `UiAuthoringServer.HandleSave` gave no notification back to the Editor tab to synchronize dirty state.
4. Component binding candidate resolution lived only in `Atlantis.Editor.Model`, allowing divergence between UI picker rules and MCP metadata.

## Decision

1. **Canonical Document Identity & Path-Bound AI Authorization:** Identify open editor documents by `(ProjectRoot, CanonicalBackingPath, DocumentId)`. Extend `UiSessionPolicy` with additive `string? AuthorizedDocumentPath = null` enforced alongside `AuthorizedDocumentId` and `AuthorizedProjectRoot`. Any identity change (reload, project switch, same-ID conflict replacement) revokes AI authorization immediately.
2. **Unified Transactional Theme Op (`UiOpKind.SetTheme`):** Add `UiOpKind.SetTheme` (`UiOperation.Theme`) to the single-writer transaction pipeline (`ApplyOnCopy`) with full inverse generation and history recording so theme edits share the exact same OCC, lock/scope, and 1-Undo guarantees as node operations.
3. **Strict Decoupling of Save Permission & Loopback Save Events:** Separate `SetAiDiskSaveAllowed(bool)` from `SetAiAuthorization(...)` so toggling disk save never recomputes `AiScopeCeiling`. Emit `UiAuthoringServer.DocumentSaved(documentId, revision, path, sha256)` outside `_writerLock` so Editor tabs clear `HasUnsavedChanges` only when `Revision == savedRevision`.
4. **Shared Binding Candidate Resolution (`UiBindingCandidateResolver`):** Place required-binding candidate resolution (compatible ports, kind, sample value, declared/unique default) in `Atlantis.Ui.Authoring` so Editor pickers and MCP `ui.describe` enforce identical ambiguity rules (multi-candidate ports without a declared default require explicit selection).

## Consequences

### Positive

- Eliminates silent draft overwrite, cross-file AI authorization leakage, accidental scope widening on save toggle, and theme-undo inconsistency without touching `Atlantis.Ui.Core`, native C++/Vulkan/C ABI, NuGet packages, or the closed 9-tool `ui.*` MCP count.
- Keeps Editor and MCP strictly aligned on binding ambiguity and save receipts.

### Negative / Trade-offs

- Adds one new `UiOpKind` enum value (`SetTheme`), one optional property on `UiSessionPolicy` (`AuthorizedDocumentPath`), and one server event (`DocumentSaved`), all strictly additive and backward compatible.

## Alternatives Considered

- **Key `UiAuthoringSession._docs` by full file path instead of `DocumentId`:** Rejected for wire compatibility with existing `atlantis.ui_authoring/1` requests (`"document": "<docId>"`). Checking canonical path on open/conflict and binding `AuthorizedDocumentPath` closes the identity hole without breaking the wire schema.
- **Maintain a separate Editor-side theme undo entry in `CombinedUndoRouter`:** Rejected; splits document history across two stores and breaks MCP/loopback undo consistency.
