# Plan 0269: UI M10-R Batch A — Draft Identity, Shared-Template Safety, Separated Authorization & Port Selection

- **Spec:** [Spec 0269](../specs/0269-ui-m10r-batch-a-draft-template-and-auth-safety.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-22 (joint Spec 0269 + ADR 0306 + Plan 0269 sign-off)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement and verify [Spec 0269](../specs/0269-ui-m10r-batch-a-draft-template-and-auth-safety.md) and [ADR 0306](../adr/0306-ui-document-identity-undoable-theme-and-separated-auth.md) (`M10-R1` + `M10-R2`: `P0-01`–`P0-04`, `P1-01`, `P1-02`) in `Atlantis.Ui.Authoring`, `Atlantis.Editor.Model`, and `Atlantis.Editor` with zero changes to `Atlantis.Ui.Core`, native C++, C ABI, NuGet packages, or the closed 9-tool `ui.*` MCP tier.

## Milestones / Task Breakdown

1. **Authoring Core Contracts (R1, R3, R4, R5):**
   - Add `UiOpKind.SetTheme` + `UiOperation.Theme` in `UiOperations.cs` and wire `ApplyOnCopy` (inverse op, diff, scope/lock checks) + `UiAuthoringProtocol` serialization.
   - Add `AuthorizedDocumentPath` to `UiSessionPolicy` (`UiLocksAndScope.cs`) and enforce canonical path checks in `UiAuthoringSession` (`Commit`, `Undo`, `Redo`, `Save`).
   - Wrap file I/O in `UiAuthoringSession.Save` with temp cleanup and recoverable diagnostics; add `HasOpenDocumentIdAtDifferentPath` helper.
   - Add `UiAuthoringServer.DocumentSaved` event fired outside `_writerLock` in `DispatchLine`; add `UiBindingCandidateResolver.cs` and project its candidate list in `ui.describe`.
2. **Editor Model Identity, Auth, Extraction, Import & Lifecycle (R1–R5):**
   - Enforce project-switch dirty guard and same-ID different-path conflict detection in `UiEditorWorkspaceModel.OpenFileInternal` + add `InspectOpenFileImpact` and `DiscardAllOpenDocuments`; revoke AI auth on identity changes.
   - Add `SetAiDiskSaveAllowed(bool)` (no scope recomputation) and subscribe to `UiAuthoringServer.DocumentSaved` for revision-accurate dirty-badge sync.
   - Upgrade `ExtractSelectionToComponent`: project-wide `SuggestUniqueComponentId`, collision guard + affected-instance check + `SharedTemplateWritesAuthorized` gate, full file+catalog rollback, and automatic `def.Parameters`/`def.Events` exposure (preserving `labelKey`/`textKey`/`click` on instances).
   - Upgrade `ImportAssetFile`: atomic minimal `ui_catalog.json` creation + catalog validation + full rollback when importing into a new project without a catalog.
   - Route `SetDocumentTheme` through `UiOpKind.SetTheme`; fix `EndPlaytest` to restore active tab and valid per-document selection; switch `GetRequiredBindingCandidates` to `UiBindingCandidateResolver`.
3. **Editor UI Dialogs, Auth Flyout & Ambiguous Port Picker (R1–R5):**
   - Update `UiEditorWindow.ShowChoiceDialogAsync` with explicit safe `cancelChoiceId` (`"keep"` for external conflict, `"cancel"` for close/switch), add dirty-project-switch and same-ID conflict prompts, call `DiscardAllOpenDocuments` on close discard, and wire `saveCheck` to `SetAiDiskSaveAllowed`.
   - Update `UiHierarchyPalettePanel` binding picker so ambiguous multi-candidate ports start unselected (`SelectedIndex = -1`) and disable `Insert` until chosen; use `SuggestUniqueComponentId` for `+C`.
4. **Tests & Verification:**
   - Add focused unit, Editor model/headless-UI, and stdio MCP tests covering every acceptance criterion in `P0-01`–`P0-04`, `P1-01`, `P1-02`.
   - Run full UI CTest suite + Avalonia `--ui-smoke`; record spec/ADR/plan registry links and open PR.

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Ui.Authoring/UiOperations.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiLocksAndScope.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiAuthoringSession.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiAuthoringProtocol.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiAuthoringServer.cs`
- `src/csharp/Atlantis.Ui.Authoring/UiBindingCandidateResolver.cs` *(new)*
- `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`
- `tests/csharp/Atlantis.Ui.Tests/UiM10RBatchATests.cs` *(new)*
- `tests/csharp/Atlantis.Ui.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
- `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
- `docs/specs/README.md`, `docs/adr/README.md`

## Sequencing & Dependencies

Step 1 (`Atlantis.Ui.Authoring`) lands first so `UiOpKind.SetTheme`, `AuthorizedDocumentPath`, `DocumentSaved`, and `UiBindingCandidateResolver` are available to Step 2 (`Atlantis.Editor.Model`), which in turn backs Step 3 (`Atlantis.Editor` UI) and Step 4 (tests).

## Verification Checklist

- [x] `Atlantis.Ui.Tests`: `SetTheme` 1-Undo/Redo, `AuthorizedDocumentPath` rejection on same-ID copy, `Save` `IOException` recovery without draft loss, `DocumentSaved` loopback event, `UiBindingCandidateResolver` ambiguity rules.
- [x] `Atlantis.Editor.Tests`: `P0-01` conflict-close keep + dirty project switch + same-ID copy zero auth; `P0-02` unique `+C` extraction + collision refusal + rollback; `P0-03` save-toggle preserves `race/timer` scope + `ui.save` clears/keeps dirty accurately; `P0-04` multi-port picker unselected & Insert disabled until chosen; `P1-01` theme 1-Undo + Playtest doc/selection restore + DiscardAll; `P1-02` new-project `.afont` catalog init/rollback + two extracted buttons with distinct `labelKey`/locale/click/undo.
- [x] `Atlantis.Mcp.Tests`: stdio MCP `AuthorizedDocumentPath`, `ui.save` event sync, 9-tool count assertion.
- [x] Focused CTest gate (`csharp: rules`, `csharp: ui-*`, `editor_app:`, `mcp: ui`) & Avalonia `--ui-smoke` (`exit=0`).
- [x] Zero NuGet, zero `Atlantis.Ui.Core`/C++/C ABI modifications.

## Rollback Plan

Revert the Batch A merge commit; all changes are additive/isolated inside `Atlantis.Ui.Authoring` and `Atlantis.Editor*` with no asset format or C ABI migration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the checklist above.
