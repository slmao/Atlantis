# Plan 0298 鈥?VFX V1-R1 (Batch A) Implementation & Verification Plan

- **Status:** Draft
- **Spec:** [Spec 0298](../specs/0298-vfx-v1r1-asset-safety-and-coauthoring.md)
- **ADR:** [ADR 0333](../adr/0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md)
- **Branch:** `feat/0297-vfx-v1r1-asset-safety-and-coauthoring`

## Ordered Task Breakdown

1. **Governance & Red-Test Baseline:**
   - Author Spec 0298, Plan 0298, ADR 0333, and register row `0298` in `docs/specs/README.md`.
   - Add the `vfx-review` regression suite (9 Batch A scenarios from `Atlantis_VFX_Regression_695e979.patch`) to `tests/csharp/Atlantis.Vfx.Tests/Program.cs` and register `csharp: vfx-review` in `tests/csharp/CMakeLists.txt`; run to confirm reproduction before edits.
2. **Document Model & Lossless Gradient Stops (`src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`):**
   - Add `VfxGradientStop`, `VfxEmitterModel.ColorStops` (`[JsonIgnore(Condition = WhenWritingNull)]`), `BuildColorLutFromStops`, and `ExtractAdaptiveColorStops` (peak-preserving for legacy LUT-only assets).
3. **Session Identity, Safe Save, Typed Selective Undo, Synchronized Lock & Undo/Redo State (`src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`):**
   - Add session-owned `_syncRoot` locking across all public methods.
   - Implement non-destructive `OpenDocument`/`OpenFile`/`CreateFromTemplate`/`ActivateDocument`/`ReloadFile`/`ResetFromTemplate` and dirty-state tracking.
   - Harden `Save` against `FileAlreadyExists`, `FileDeletedExternally`, and confirmed-overwrite SHA mismatch using exclusive create (`FileMode.CreateNew`) when no baseline exists.
   - Upgrade `VfxFieldChange` with typed array/text/stop payloads and atomic expansion (`lifeTicks` -> `lifeTicksMin`+`lifeTicksMax`, `count`+`capacity`, min/max siblings); execute `SelectiveUndo` on a validated candidate copy with rollback.
   - Replace snapshot stacks with `UndoFrame(DocumentSnapshot, HistoryUndoneSnapshot)` and preserve AI lock metadata across Undo/Redo.
   - Enforce `VfxActorKind` and `Policy.AllowAiDraftWrites` consistently across all write, create, lock, and history operations.
4. **Loopback Server, CLI & MCP (`VfxAuthoringServer.cs`, `Atlantis.Vfx.Cli/Program.cs`, `Atlantis.Mcp/VfxToolRegistry.cs`):**
   - Enforce `VfxActorKind.Agent` on `vfx.create` and `vfx.history` mutations; return structured errors for duplicate IDs / policy refusals; fire `SessionMutated` outside locks.
   - Fix `vfx.preview` signed `maxTick` validation, explicit `includeCandidate` tri-state handling, and safe keyframe/emitter trajectory comparison.
   - Disambiguate duplicate-ID files in `LocalDirectoryVfxMcpBackend` and CLI `--dir` opening.
5. **Editor Model & Avalonia Window (`VfxEditorWorkspaceModel.cs`, `VfxEditorWindow.cs`):**
   - Make `LoadTemplate` activate already-open drafts non-destructively; add `CreateVariantFromTemplate`, `ResetActiveFromTemplate`, `ActivateDocument`, `OpenFile`, `SaveActive`, `IsActiveDocumentDirty`, `CommitColorStops`, and `GetEditableColorStops`.
   - Update `VfxEditorWindow` to use `GetEditableColorStops` / `CommitColorStops` losslessly and avoid destructive reset without confirmation.
6. **Tests & Full Managed Verification:**
   - Expand `Atlantis.Vfx.Tests`, `Atlantis.Editor.Tests/VfxEditorTests.cs`, and `Atlantis.Mcp.Tests/VfxMcpTests.cs` for all R1鈥揜7 acceptance criteria.
   - Run Debug & Release builds/tests for `Atlantis.Vfx.Tests`, `Atlantis.Vfx.Cli` (`release-audit`), `Atlantis.Editor`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, `check_editor_app_packages.cmake`, and `check_csharp_rules.cmake`.

## Verification Checklist Mapping

| Requirement | Automated Tests |
| --- | --- |
| R1 (Identity & A鈫払鈫扐) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-session-guards`), `VfxEditorTests`, `VfxMcpTests` |
| R2 (Safe Atomic Save) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-session-guards`), `VfxEditorTests` |
| R3 (Typed Selective Undo) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-selective-undo`) |
| R4 (Unified Policy & Sync Lock) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-session-guards`), `VfxMcpTests` |
| R5 (Redo Tx State & Lock Preservation) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-selective-undo`), `VfxEditorTests` |
| R6 (Safe Short `vfx.preview`) | `Atlantis.Vfx.Tests` (`vfx-review`, `vfx-loopback-cli`), `VfxMcpTests` |
| R7 (Lossless Multi-Stop Gradients) | `Atlantis.Vfx.Tests` (`vfx-selective-undo`), `VfxEditorTests` |
