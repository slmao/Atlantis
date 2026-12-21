# Spec 0269: UI M10-R Batch A — Draft Identity, Shared-Template Safety, Separated Authorization & Port Selection

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0269](../plans/0269-ui-m10r-batch-a-draft-template-and-auth-safety.md)
- **Approval:** slmao, 2026-12-22 (joint Spec 0269 + ADR 0306 + Plan 0269 sign-off)
- **Related ADR(s):** [ADR 0306](../adr/0306-ui-document-identity-undoable-theme-and-separated-auth.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Closes **M10-R1** and **M10-R2** from the `ae29bfe` M10-R review (`P0-01`–`P0-04`, `P1-01`, `P1-02`): enforces canonical document identity & safe draft retention across disk conflicts, project switches, and same-ID copies; prevents component extraction (`+C`) from overwriting existing templates while exposing instance parameters and transactional rollback; decouples AI disk-save authorization from scope selection and syncs loopback `ui.save` dirty state back to the Editor; requires explicit selection for ambiguous component binding ports via one shared resolver; routes theme changes through unified Undo, fixes per-document Playtest restoration, wraps save I/O errors as recoverable diagnostics, and initializes/validates `ui_catalog.json` transactionally for new-project asset imports.

## Motivation / Problem Statement

The `ae29bfe` M10-R audit surfaced four P0 and two P1 authoring defects in `Atlantis.Ui.Authoring` and `Atlantis.Editor`:
1. **`P0-01`:** Closing the external-disk-change dialog defaults to its last button (`reload`), silently discarding in-memory drafts; switching projects closes dirty tabs without prompting; opening a same-ID file at another path overwrites the open tab and inherits its AI authorization.
2. **`P0-02`:** Extracting two components from default-named nodes (`n000001`) writes the same `N000001.ui_component.json`, silently overwriting the earlier template.
3. **`P0-03`:** Toggling `Allow AI Disk Save` re-reads the current `SelectedNodeId` and widens `AiScopeCeiling`; successful loopback `ui.save` does not clear the Editor tab's dirty badge.
4. **`P0-04`:** Multi-candidate binding pickers pre-select index `0` (`race.bestLine`), silently binding the wrong port on click.
5. **`P1-01`:** `SetDocumentTheme` bypasses undo history; `EndPlaytest` restores selection onto the wrong tab after switching pages; `Discard All` leaves stale tabs; saving to an invalid path throws an unhandled `IOException`.
6. **`P1-02`:** Importing `.afont` in a project without `ui_catalog.json` copies files without registering/validating them; extracted button components expose no parameters (`labelKey` fails with `Unknown parameter`).

## Goals

- Eliminate silent draft loss and cross-file authorization inheritance (`P0-01`).
- Make component extraction collision-free, parameter-exposing, and rollbackable (`P0-02`, `P1-02`).
- Keep AI scope, disk-save permission, and save-state synchronization strictly decoupled (`P0-03`).
- Require explicit choice on ambiguous binding ports via a shared Authoring/Editor/MCP candidate resolver (`P0-04`).
- Unify theme undo, per-document Playtest restore, clean close-discard, recoverable save diagnostics, and new-project font import registration (`P1-01`, `P1-02`).

## Non-Goals

- Runtime/Core fixes (`M10-R3`/`R4`), Editor multi-select UI / `ui.describe` part context / MCP review staging (`M10-R5`), or benchmark/Vulkan/package evidence (`M10-R6`) — tracked in Batches B and C.
- Changes to `Atlantis.Ui.Core`, native C++/Vulkan/C ABI, NuGet packages, or the closed 9-tool `ui.*` MCP count.

## Requirements

### Functional

- **R1 (`P0-01` Canonical Identity & Draft Retention):**
  - Open documents track `(ProjectRoot, CanonicalBackingPath, DocumentId)`.
  - `ShowChoiceDialogAsync` defaults on window-close/cancel to an explicit safe `cancelChoiceId` (e.g. `"keep"` for external-change prompts, `"cancel"` for close/save prompts), never `choices[^1]`. Only explicit `"reload"` replaces memory state.
  - Project switches with dirty tabs refuse silently clearing drafts (`OpenFile` returns an unsaved-draft conflict unless caller explicitly resolves Save/Discard; UI prompts per dirty document and cancels cleanly without loss).
  - Opening a file with an already-open `doc.Id` at a different canonical path reports a conflict instead of silently clobbering the open tab or inheriting AI authorization; identity changes (reload, project switch, same-ID replacement) revoke AI authorization.
  - `UiSessionPolicy` adds `string? AuthorizedDocumentPath = null` validated inside `IsDocumentAuthorizedForAi` against the target document's canonical backing path.
- **R2 (`P0-02` + `P1-02` Safe Component Extraction & Transactional Import):**
  - `SuggestUniqueComponentId` allocates a project-wide unique component ID/file checking both loaded catalog entries and `components/*.ui_component.json` on disk.
  - Explicit overwrite/upgrade of an existing component ID/version requires `allowOverwriteExistingTemplate: true` AND `SharedTemplateWritesAuthorized`, lists affected open/project instances, and refuses with 0 disk/doc changes otherwise.
  - Template write, `ui_catalog.json` update, catalog reload, and instance replacement run under one rollback guard (zero leftover files on failure; 1 Undo restores the original subtree).
  - Extracted components populate `def.Parameters` (exposing widget localization/content/layout params such as `labelKey`/`label`/`textKey`/`text`/`source` + authored props) and `def.Events` (preserving click/input events) so multiple instances of one extracted button can use distinct localization keys, switch locale, trigger actions, and undo independently.
  - `ImportAssetFile` in a directory without `ui_catalog.json` atomically creates and validates a minimal `ui_catalog.json` (rolling back both copied files and the created catalog on any validation/I/O error).
- **R3 (`P0-03` Separated Disk-Save Flag & Save-State Sync):**
  - `UiEditorWorkspaceModel.SetAiDiskSaveAllowed(bool allow)` mutates only `Policy.AllowAiDiskSave` without recomputing `AiScopeCeiling`, `AuthorizedDocumentId`, `AuthorizedDocumentPath`, `AuthorizedProjectRoot`, or `AllowedOperations`.
  - `UiAuthoringServer` raises `DocumentSaved(documentId, savedRevision, path, sha256)` outside `_writerLock` whenever `ui.save` succeeds.
  - `UiEditorWorkspaceModel` handles `DocumentSaved` on the UI thread, updating that tab's `LastSavedRevision`/`BackingPath` so `HasUnsavedChanges` clears iff `Revision == savedRevision` and stays dirty if newer edits arrived.
- **R4 (`P0-04` Shared Ambiguous Binding Port Resolver & Picker):**
  - `UiBindingCandidateResolver` in `Atlantis.Ui.Authoring` resolves required component bindings (`BindingPort`, `Semantic`, `CompatiblePorts` with kind/sample/purpose, `DeclaredDefaultPort`, `UniqueDefaultPort`) shared by Editor and MCP (`ui.describe`).
  - In `UiHierarchyPalettePanel`, any port with `CompatiblePorts.Count > 1` and `UniqueDefaultPort is null` starts unselected (`SelectedIndex = -1`) and disables `Insert` until explicitly chosen; Cancel creates 0 nodes and 0 history.
- **R5 (`P1-01` Undoable Theme, Per-Doc Playtest Restore, Safe Close & Recoverable Save):**
  - Add `UiOpKind.SetTheme` (with `UiOperation.Theme`) executed transactionally in `UiAuthoringSession` with inverse op and history record; `UiEditorWorkspaceModel.SetDocumentTheme` commits via `UiOpKind.SetTheme` so 1 Undo reverts only the theme.
  - `EndPlaytest` restores the snapshot's active document tab (if still open) and validates `SelectedNodeId` belongs to the active document.
  - Window `Discard All` explicitly discards/closes open workspace documents and revokes AI auth before closing.
  - `UiAuthoringSession.Save` catches `IOException` / `UnauthorizedAccessException` / `ArgumentException`, cleans up temp files, and returns a failed `UiSaveResult` with a recoverable diagnostic while preserving draft and history.

### Non-functional

- **Performance:** Zero changes to runtime hot path (`Atlantis.Ui.Core` untouched; Release `0 B/frame` preserved).
- **Memory:** Authoring-only; temp files cleaned up on save/import/extract rollback.
- **Portability:** Pure managed `.NET 10`, zero new NuGet packages, zero C++/Vulkan/C ABI changes.
- **Safety:** Closed 9-tool `ui.*` MCP tier unchanged; preview-only defaults preserved.

## Proposed Design

1. **`Atlantis.Ui.Authoring`:**
   - `UiOperations.cs`: add `UiOpKind.SetTheme` and `string? Theme` on `UiOperation`.
   - `UiLocksAndScope.cs`: add `string? AuthorizedDocumentPath = null` to `UiSessionPolicy` and enforce it in `IsDocumentAuthorizedForAi`.
   - `UiAuthoringSession.cs`: handle `UiOpKind.SetTheme` in `ApplyOnCopy` (with inverse + lock/scope checks); catch file I/O errors in `Save` into structured `UiSaveResult`; check `AuthorizedDocumentPath` on AI commit/undo/redo/save; add `HasOpenDocumentIdAtDifferentPath` helper.
   - `UiAuthoringServer.cs`: emit `DocumentSaved` event outside `_writerLock` on successful `HandleSave`; expose shared binding candidate metadata in `ui.describe`.
   - `UiBindingCandidateResolver.cs`: new shared pure-managed resolver for required component binding candidates (kind, sample, purpose, unique default).
2. **`Atlantis.Editor.Model`:**
   - `UiEditorWorkspaceModel.cs`: add `OpenFileImpact` / conflict & dirty-project-switch guards, `SetAiDiskSaveAllowed`, `DocumentSaved` subscription, `DiscardAllOpenDocuments`, unique-named rollbackable `ExtractSelectionToComponent` with parameter/event inference and shared-template collision checks, new-project `ui_catalog.json` bootstrap/rollback in `ImportAssetFile`, `UiOpKind.SetTheme` commit in `SetDocumentTheme`, and per-document `EndPlaytest` restore.
3. **`Atlantis.Editor`:**
   - `UiEditorWindow.cs`: explicit `cancelChoiceId` in `ShowChoiceDialogAsync`, `"keep"` default for external disk conflict, per-dirty-tab prompt on project switch, same-ID conflict prompt, `SetAiDiskSaveAllowed` in auth flyout, explicit `DiscardAllOpenDocuments` on window close discard.
   - `UiHierarchyPalettePanel.cs`: unselected initial state + disabled `Insert` button on ambiguous multi-candidate ports; use `SuggestUniqueComponentId` for `+C`.

## Architectural Impact

**Yes** — extends `Atlantis.Ui.Authoring` public APIs (`UiOpKind.SetTheme`, `UiSessionPolicy.AuthorizedDocumentPath`, `UiAuthoringServer.DocumentSaved`, `UiBindingCandidateResolver`) and `Atlantis.Editor.Model` workspace identity/authorization/extraction contracts. Recorded in [ADR 0306](../adr/0306-ui-document-identity-undoable-theme-and-separated-auth.md). Zero changes to `Atlantis.Ui.Core`, native C++/Vulkan/C ABI, NuGet allow-list, or the 9-tool `ui.*` MCP surface.

## Alternatives Considered

- **Allow `SetDocumentTheme` to stay non-transactional with a separate Editor theme-undo stack:** Rejected; splits undo history out of `UiAuthoringSession` and breaks single-writer revision/MCP parity.
- **Auto-rename silently on explicit duplicate `ExtractSelectionToComponent(componentId)`:** Rejected; automatic unique naming belongs to the `+C` default suggestion (`SuggestUniqueComponentId`), whereas explicit collisions on an existing template ID must fail safely unless explicitly authorized as a shared-template overwrite.

## Testing & Verification Plan

- **`Atlantis.Ui.Tests`:** Unit tests for `UiOpKind.SetTheme` commit/undo/redo, `AuthorizedDocumentPath` enforcement on same-ID copies, `Save` `IOException` recovery without draft loss, `DocumentSaved` loopback event, and `UiBindingCandidateResolver`.
- **`Atlantis.Editor.Tests`:** Repro & regression tests for `P0-01` (conflict dialog close defaults to keep, dirty project switch cancel/save, same-ID copy zero inherited auth), `P0-02` (two `+C` extractions produce distinct files, collision refusal & rollback), `P0-03` (selection change + disk-save toggle preserves `race/timer` scope; loopback `ui.save` clears dirty badge or keeps dirty after newer edit), `P0-04` (ambiguous picker blocks insert until chosen), `P1-01` (theme undo preserves button, Playtest restores active doc/selection, DiscardAll clears tabs), and `P1-02` (new-project `.afont` import initializes/rolls back catalog; two extracted button instances use different `labelKey`s, switch locale, click, and undo).
- **`Atlantis.Mcp.Tests`:** Real stdio MCP verification of `AuthorizedDocumentPath` isolation, `ui.save` callback sync, and closed 9-tool count.
- **Regression Gate:** Focused UI CTest suite (`csharp: rules`, `csharp: ui-*`, `editor_app:`, `mcp: ui`) + Avalonia `--ui-smoke`.

## Risks & Open Questions

- **Risk:** Existing tests calling `OpenFile` across projects with dirty drafts without expecting a prompt could fail if default behavior changes unexpectedly. **Mitigation:** Keep explicit `allowDiscardDirtyOnProjectSwitch` parameter (default `false` in UI flow, checked cleanly in tests) and inspect all existing `OpenFile` callers during implementation.

## Out of Scope / Future Work

- Batch B (`M10-R3` + `M10-R4`: narrow-screen hit/drop, GameLogic filter/confirm guards, breakpoint modal/controller recovery, templated `UiVirtualGrid`, RPG CJK font rebake, scroll allocations, cold-start focus & input-source tagging).
- Batch C (`M10-R5` + `M10-R6`: Editor window Ctrl/Shift multi-select, `ui.describe` component part context, MCP preview-to-Review staging, real baseline-checked benchmark, cross-frame Vulkan screenshots & 3 standalone packages).
- Native C++ Platform / C ABI v1.13 XInput gamepad & Win32 IME capture (separate follow-up Spec).
