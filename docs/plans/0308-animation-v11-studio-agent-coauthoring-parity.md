# Plan 0308: Animation V1.1 Batch 4 — Studio + Agent Co-Authoring Parity, Staged Review & Explicit Preview Sources

- **Spec:** [Spec 0308](../specs/0308-animation-v11-studio-agent-coauthoring-parity.md)
- **ADR:** [ADR 0342](../adr/0342-unified-animation-coauthoring-review-and-preview-source-separation.md)
- **Status:** Approved
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Author:** AI Agent (directed by slmao)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver Human–Agent co-authoring parity over the shared single-writer session (enriched `anim.describe` & `anim.compare`, unified Clip/Binding/Override transactions, `stageForReview` side-by-side Review with selective undo), complete Studio editing controls, and strict `AnimPreviewSourceKind` separation eliminating silent showcase fallback on real projects.

## Tasks & Sequencing

1. **M1 — Unified Binding/Override Session, Enriched `Compare` & `AnimationAuthoringServer` Parity (`Atlantis.Animation.Authoring`):**
   - Add `AnimationAssetDocumentSession.cs` for versioned `AnimatorBindingDocument` & `AnimatorOverrideMapDocument` (`expectedRevision`, `requestId`, `AnimPolicyMode`, `AllowAiDiskSave`, `PreviewDiff`, selective `Undo`/`Redo`, atomic `Save`).
   - Extend `AnimSimCompareReport` in `AnimationControllerSimulator.cs` with `StateFirstEntryDiffs` (`AnimStateFirstEntryDiff`) and `TotalEventsA`/`TotalEventsB`.
   - Upgrade `AnimationAuthoringServer.cs`: enrich `anim.describe` (clips, bones, `operationKinds`, policy/scope, clip/binding/override summaries), add `ClipMetadataProvider` + `ClipSession` + `AssetSession` + `ProposalStaged` callback, route optional `documentKind` across `read`/`previewDiff`/`commit`/`undo`/`redo`/`save`, and emit `stateFirstEntryDiffs` + optional `stageForReview` on `anim.compare`.
2. **M2 — Closed 11-Tool `Atlantis.Mcp` Parity (`Atlantis.Mcp`):**
   - Wire `ClipMetadata` & `AnimationAssetDocumentSession` into `LocalDirectoryAnimMcpBackend`, and add optional `documentKind` / `stageForReview` schema properties in `AnimToolRegistry.cs` while keeping the tool count strictly at 11.
3. **M3 — Studio Editing, Review Workbench & Explicit `AnimPreviewSourceKind` (`Atlantis.Editor.Model` & `Atlantis.Editor`):**
   - Add `AnimPreviewSourceKind`, `MissingAssetPrompts`, `AnimStagedProposal`, `StageProposal` / `AcceptStagedProposal` / `RejectStagedProposal` / `UndoAiTransaction`, binding management, and full parameter/transition/mask/socket/overlay editing helpers across `AnimationEditorWorkspaceModel.cs` and `AnimationControllerWorkspaceModel.cs`.
   - Update `Program.cs` (`--anim-demo` flag; never auto-fallback to `BootstrapShowcaseWorkspace` or `ShowcasePoseEvaluator` when a real path is opened).
   - Wire Review banner/card, `PreviewSourceKind` badge, missing-asset prompts, and complete controller editing controls in `AnimationEditorWindow.cs`.
4. **M4 — Tests & Full Verification:**
   - Add C# tests in `tests/csharp/Atlantis.Animation.Tests/Program.cs` (`anim-v11-b4`: enriched `anim.describe`, unified clip/binding/override transactions, `stateFirstEntryDiffs`, `stageForReview`).
   - Update/add MCP tests in `tests/csharp/Atlantis.Mcp.Tests/` (verifying 11-tool count, `documentKind`, `stageForReview`, and clip-metadata-aware `anim.compare`).
   - Add Editor tests in `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs` (full Human–Agent acceptance script: locked `footsteps`, `3.0 -> 2.8` compare/stage/accept, concurrent socket edit, selective AI undo preserving socket & footsteps, save/reopen parity with CLI, stale proposal conflict, and explicit `AnimPreviewSourceKind` / `--anim-demo` rules).
   - Run all C# Release out-of-tree builds (`-warnaserror`), `Atlantis.Animation.Tests all`, `Atlantis.Mcp.Tests`, `Atlantis.Editor.Tests --repo`, `csharp: rules`, `editor_app: package policy`, and `git diff --check`.

## Files Touched

- `src/csharp/Atlantis.Animation.Authoring/AnimationAssetDocumentSession.cs` (new)
- `src/csharp/Atlantis.Animation.Authoring/AnimationAuthoringSession.cs` (routine: `conditions` field in `SetTransitionFieldCore` for atomic transition threshold edits without adding new op kinds)
- `src/csharp/Atlantis.Animation.Authoring/AnimationClipMetadataSession.cs` (routine: `ListDocumentIds()` + `AiPolicyMode` / `allowAiUndoHuman` guard on `Undo`/`Redo`)
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerSimulator.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationAuthoringServer.cs`
- `src/mcp/Atlantis.Mcp/AnimToolRegistry.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/Program.cs`
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs`
- `tests/csharp/Atlantis.Animation.Tests/Program.cs`
- `src/mcp/tests/Atlantis.Mcp.Tests/AnimMcpTests.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- `docs/specs/0308-animation-v11-studio-agent-coauthoring-parity.md`, `docs/adr/0342-unified-animation-coauthoring-review-and-preview-source-separation.md`, `docs/plans/0308-animation-v11-studio-agent-coauthoring-parity.md`, `docs/specs/README.md`

## Verification Checklist

- [x] C# Release out-of-tree build (`Atlantis.Animation.Cli`, `Atlantis.Animation.Tests`, `Atlantis.Mcp`, `Atlantis.Mcp.Tests`, `Atlantis.Editor`, `Atlantis.Editor.Tests`) succeeds with 0 warnings, 0 errors, and 0 stray `bin`/`obj`.
- [x] `Atlantis.Animation.Tests all --cli-dll ...` passes cleanly (including `anim-v11-b4`).
- [x] `Atlantis.Mcp.Tests` (`--anim-mcp` + core `--repo`) passes cleanly (verifying closed 11-tool `anim.*` tier).
- [x] `Atlantis.Editor.Tests --repo` passes cleanly (including Human–Agent acceptance script & `AnimPreviewSourceKind` / `--anim-demo` checks).
- [x] `csharp: rules`, `editor_app: package policy` (+ negative cases), and `git diff --check` pass cleanly.

## Rollback & Definition of Done

Revert the PR commit(s); C++ native engine, `.askin`/`.aanim` v1 formats, C ABI `v1.21`, Vulkan shaders, `Atlantis.Engine` dependencies, and NuGet packages are untouched. See [definition-of-done.md](../process/definition-of-done.md).
