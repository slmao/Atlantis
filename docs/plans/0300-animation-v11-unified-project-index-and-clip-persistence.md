# Plan 0300: Animation V1.1 Batch 1 — Unified Project Index & Clip Persistence

- **Spec:** [Spec 0300](../specs/0300-animation-v11-unified-project-index-and-clip-persistence.md)
- **ADR:** [ADR 0335](../adr/0335-unified-animation-project-index-and-clipmeta-canonical-policy.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-24 (approved Spec 0300 + ADR 0335 + Plan 0300 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement `AnimationProjectIndex` in `Atlantis.Animation.Authoring`, unify Studio / CLI / Verifier / MCP project discovery and `.clipmeta.json` + `.animclip.json` conflict handling, and complete Clip disk reopen, `Apply` vs `Save` / `Save As`, and cross-document dirty guards in `Atlantis.Editor`.

## Tasks & Sequencing

1. **M1 — Shared `AnimationProjectIndex` (`Atlantis.Animation.Authoring`):**
   - Add `AnimationProjectIndex.cs` with manifest-aware scoped discovery (`atlantis.project.json` `assetsRoot` & `cookedDir`, skipping `bin`/`obj`/`build`/`.git`/undeclared `.atlantis`/exported `anim_package.json` dirs), canonical `.clipmeta.json` + legacy `.animclip.json` resolution keyed by `(SourceGuid, ClipId)`, semantic duplicate deduplication vs blocking conflict diagnostics, and optional in-memory overlays.
   - Update `AnimationVerificationReport.cs` (`AnimationBatchVerifier.RunDirectory`) to load via `AnimationProjectIndex.Load` and fail verification when blocking index errors exist.
2. **M2 — CLI & MCP Unification (`Atlantis.Animation.Cli`, `Atlantis.Mcp`):**
   - Update `Atlantis.Animation.Cli/Program.cs` (`DiscoverDirectory` + `package`/`batch-verify` blocking error handling) to use `AnimationProjectIndex.Load`.
   - Update `Atlantis.Mcp/AnimToolRegistry.cs` (`LocalDirectoryAnimMcpBackend`) to use `AnimationProjectIndex.Load`.
3. **M3 — Editor Model & Studio Persistence (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Update `AnimationEditorWorkspaceModel.cs` to load via `AnimationProjectIndex.Load`, map all project clip metadata paths by `(SourceGuid, ClipId)` / `ClipId`, restore existing disk files in `OpenFromLibraryClip`, add `SaveOrSaveAs` / `LastSaveResult` / `HasAnyUnsavedChanges` / `GetDirtyTabs()` / `ClipApplied` event, and pass discovered `.aanim` paths to `AnimationAssetPoseEvaluator`.
   - Update `AnimationControllerWorkspaceModel.cs` to load via `AnimationProjectIndex.Load` (including `cookedDir` and `.clipmeta.json` + `.animclip.json`) and surface index diagnostics.
   - Update `AnimationEditorWindow.cs` (distinct Clip `Apply` / `Save` / `Save As`, `Ctrl+S` save, `ClipApplied -> Controller` in-session sync, unified cross-document dirty dialog for close/template) and `Program.cs` (`--anim` legacy `.animclip.json` accept).
4. **M4 — Tests & Verification:**
   - Add regression tests in `tests/csharp/Atlantis.Animation.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`, and `src/mcp/tests/Atlantis.Mcp.Tests/AnimMcpTests.cs` covering `event-clipmeta`, `event-animclip`, `discover-cooked`, `reopen-second`, identical vs conflicting duplicate clip metadata, Clip `Apply` vs `SaveOrSaveAs` cancel/external-modification, and cross-document dirty guards.
   - Build Release out-of-tree (`--artifacts-path build/csharp_extra`) and run all Animation, Editor, MCP, smoke, and policy checks.

## Files Touched

- `src/csharp/Atlantis.Animation.Authoring/AnimationProjectIndex.cs` (new)
- `src/csharp/Atlantis.Animation.Authoring/AnimationVerificationReport.cs`
- `src/csharp/Atlantis.Animation.Cli/Program.cs`
- `src/mcp/Atlantis.Mcp/AnimToolRegistry.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/Program.cs`
- `tests/csharp/Atlantis.Animation.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- `src/mcp/tests/Atlantis.Mcp.Tests/AnimMcpTests.cs`
- `docs/specs/0300-animation-v11-unified-project-index-and-clip-persistence.md`, `docs/adr/0335-unified-animation-project-index-and-clipmeta-canonical-policy.md`, `docs/plans/0300-animation-v11-unified-project-index-and-clip-persistence.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Release out-of-tree build (`Atlantis.Animation.Tests`, `Atlantis.Animation.Cli`, `Atlantis.Editor`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests` via `--artifacts-path build/csharp_extra`) passed with 0 warnings, 0 errors, and 0 stray `bin`/`obj` folders.
- [x] `Atlantis.Animation.Tests all --cli-dll ...` passed (`[PASS] all`), including `event-clipmeta`, `event-animclip` + `AnimationGraphLoader` headless replay (`42@4`), `discover-cooked`, and identical vs conflicting `.clipmeta.json`/`.animclip.json` checks (CLI `package` exit `2`).
- [x] `Atlantis.Editor.Tests --repo` passed `1855/1855` checks (`0` failed), including `reopen-second`, `discover-cooked`, `event-animclip`, Clip `Apply` vs `SaveOrSaveAs` (cancel + `DiskModifiedExternally`), `ClipApplied` controller sync, and multi-tab dirty detection.
- [x] `Atlantis.Mcp.Tests --anim-mcp` passed `23/23` checks (`0` failed), verifying `--anim-dir` discovery under declared `cookedDir`.
- [x] `Atlantis.Editor.exe --anim-smoke` (exit `0`), `editor_app: package policy` + negative checks, `csharp: rules` (`158` pure-managed files), and `git diff --check` passed cleanly.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++/shader/C ABI/Engine/NuGet changes. See [definition-of-done.md](../process/definition-of-done.md).
