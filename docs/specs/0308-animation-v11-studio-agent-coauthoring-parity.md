# Spec 0308: Animation V1.1 Batch 4 — Studio + Agent Co-Authoring Parity, Staged Review & Explicit Preview Sources

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related Plan(s):** [Plan 0308](../plans/0308-animation-v11-studio-agent-coauthoring-parity.md)
- **Related ADR(s):** [ADR 0342](../adr/0342-unified-animation-coauthoring-review-and-preview-source-separation.md) (Accepted; extends ADR 0313, ADR 0314, ADR 0319, ADR 0335, ADR 0338, ADR 0339)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Bring Human editing in Animation Studio and Agent editing over CLI/MCP onto full parity over the same single-writer session without expanding the closed 11-tool `anim.*` MCP tier or 23 controller `AnimOperationKind`s: enrich `anim.describe` and `anim.compare` (including state-entry tick deltas and `stageForReview`), extend unified optimistic-revision / policy / selective-undo transactions to Clip Metadata, Bindings, and Override Maps, wire complete Studio editing & side-by-side AI Review controls (Accept / Reject / Selective Undo), and strictly separate real project preview modes (`RealTrack`, `BindPose`, `RuntimePreview`) from explicit `--anim-demo` showcase fallback.

## Goals & Non-Goals

- **Goals:**
  - Enrich `anim.describe` on `AnimationAuthoringServer` additively with per-library clip records (`clipId`, `sourceGuid`, `name`, `durationSeconds`, `skeletonSignature`, `targetKind`, `artifactPath`), skeleton bone names, legal operation schema (`operationKinds`), effective `allowedScope` & locks, and project clip-metadata / binding / override summaries.
  - Extend `AnimationAuthoringServer` and the closed 11-tool `anim.*` MCP tier additively via optional `documentKind` (`controller` | `clip` | `binding` | `override`, defaulting to `controller`) so Clip Metadata, Bindings, and Override Maps share the exact same `expectedRevision`, `requestId`, `AnimPolicyMode`, `AllowAiDiskSave`, `previewDiff`, atomic `save`, and selective `undo`/`redo` guards.
  - Enrich `anim.compare` with clip-metadata awareness, `stateFirstEntryDiffs` (exact tick lead/lag for entering states such as `Run`), event/duplicate-event summaries, and opt-in `stageForReview` staging into Studio's Review panel (zero new MCP tools).
  - Add complete Studio controller editing + side-by-side AI Proposal Review (`StageProposal`, `AcceptStagedProposal`, `RejectStagedProposal`, `UndoAiTransaction`, conflict detection on concurrent human edits) in `AnimationControllerWorkspaceModel` and `AnimationEditorWindow`.
  - Introduce explicit `AnimPreviewSourceKind` (`None`, `DemoShowcase`, `BindPose`, `RealTrack`, `RuntimePreview`): opening a real project directory (`--anim <dir>`) never silently falls back to `BootstrapShowcaseWorkspace` or synthetic demo pose math; missing assets surface actionable prompts, while showcase data loads only with explicit `--anim-demo` or empty launch.
- **Non-Goals:**
  - Zero changes to C++ native runtime, `.askin`/`.aanim` v1 formats, C ABI `v1.21`, Vulkan shaders, `Atlantis.Engine` dependencies, NuGet packages (`allowed_packages.txt` untouched), or the 11-tool `anim.*` MCP tool count.
  - Native pose-cache/socket unification (Batch 5) and real skinned `RuinsAdventure` art/sample integration (Batch 6) remain in their own Specs.

## Requirements

1. **R1 (Rich Co-Authoring `anim.describe`, Unified Asset Transactions & Clip-Aware `anim.compare`):**
   - `anim.describe` emits `libraries[].clips[]` (with `clipId`, `sourceGuid`, `name`, `durationSeconds`, `skeletonSignature`, `targetKind`, `artifactPath`), `libraries[].bones[]`, `operationKinds[]`, `allowedScope`, `locks`, and project `clipMetadata[]` / `bindings[]` / `overrides[]` summaries.
   - Add `AnimationAssetDocumentSession` (pure managed in `Atlantis.Animation.Authoring`) managing `AnimatorBindingDocument` and `AnimatorOverrideMapDocument` with the same `expectedRevision`, idempotent `requestId`, `AnimPolicyMode`, `AllowAiDiskSave`, `PreviewDiff`, selective `Undo`/`Redo`, and atomic `Save` rules as controllers and clip metadata.
   - `AnimationAuthoringServer` optionally hosts `AnimationClipMetadataSession` and `AnimationAssetDocumentSession`, routing `documentKind: "clip" | "binding" | "override"` across existing `anim.read` / `anim.previewDiff` / `anim.commit` / `anim.undo` / `anim.redo` / `anim.save` wire methods while keeping `"controller"` as the default.
   - `AnimationControllerSimulator.Compare` and `anim.compare` compute `StateFirstEntryDiffs` (`StateName`, `TickA`, `TickB`, `DeltaTicks`), `TotalEventsA` / `TotalEventsB`, pass `ClipMetadataProvider` through `AnimationAuthoringServer` & `LocalDirectoryAnimMcpBackend`, and support optional `stageForReview: true` forwarding candidate proposals to a host review callback.
2. **R2 (Studio Editing Parity & Side-by-Side AI Proposal Review):**
   - Add `AnimStagedProposal` (`ProposalId`, `DocumentId`, `ExpectedRevision`, `Actor`, `Summary`, `Operations`, `Diffs`, `CompareReport`, `IsStale`, `ConflictSummary`) and `StageProposal` / `AcceptStagedProposal` / `RejectStagedProposal` / `UndoAiTransaction` to `AnimationControllerWorkspaceModel`.
   - Expose full controller editing actions in `AnimationControllerWorkspaceModel` and wire interactive controls into `AnimationEditorWindow`: parameter add/remove/edit, transition condition/priority/blend/exit-time editing, bone mask creation & continuous weight sliders, socket creation & local translation/rotation editing, real library clip selection for states & overlay slots, binding selection/switching, and side-by-side AI Proposal Review (showing diffs, tick delta, duplicate-event status, conflict warning, Accept / Reject / Selective Undo).
3. **R3 (Explicit Preview Source Separation — No Silent Showcase Fallback on Real Projects):**
   - Define `AnimPreviewSourceKind` (`None`, `DemoShowcase`, `BindPose`, `RealTrack`, `RuntimePreview`) and `MissingAssetPrompts` on `AnimationEditorWorkspaceModel` and `AnimationControllerWorkspaceModel`.
   - Update `AnimEditorApplication` (`src/editor_app/Atlantis.Editor/Program.cs`) and `ParseArgs`:
     - Add `--anim-demo` flag for explicit showcase loading.
     - Opening a real path (`--anim <dir_or_file>`) never calls `BootstrapShowcaseWorkspace` and never substitutes `ShowcasePoseEvaluator`; missing libraries, `.aanim` tracks, controllers, or bindings populate `MissingAssetPrompts` and set `PreviewSourceKind` accurately (`RealTrack` / `BindPose` / `None`).
     - Keep `--anim` with no path and `--anim-smoke` working with `PreviewSourceKind = DemoShowcase`.
     - Display `PreviewSourceKind` badge and missing-asset prompts clearly in `AnimationEditorWindow` while keeping GPU-less headless editing and verification functional.
4. **R4 (Human–Agent End-to-End Acceptance Coverage):**
   - Verify the complete roadmap acceptance script: Human locks `footsteps` track -> Agent inspects via `anim.describe`, compares & stages `Walk -> Run` threshold `3.0 -> 2.8` via `anim.compare` (`stageForReview: true`) showing exact earlier `Run` entry tick and 0 duplicate footsteps -> Human accepts (or Agent commits within allowed scope; locked track & unauthorized disk save refused) -> Human concurrently edits `RightHandSocket` -> Human selectively undoes Agent's threshold transaction -> threshold reverts to `3.0` while Human socket edit and locked `footsteps` track are preserved -> save, reopen, and verify Studio & CLI produce identical trajectories.

## Architectural Impact

**Yes** — extends the single-writer co-authoring server protocol additively with `documentKind` routing for Clip/Binding/Override documents and `stageForReview` review handoff (keeping the closed 11-tool `anim.*` MCP tier unchanged), and introduces `AnimPreviewSourceKind` to prevent silent demo fallback on real projects; recorded in [ADR 0342](../adr/0342-unified-animation-coauthoring-review-and-preview-source-separation.md). Zero native C++, shader, C ABI, `Atlantis.Engine`, or NuGet changes.

## Verification Plan

1. **C# Authoring / Server / MCP Tests (`Atlantis.Animation.Tests` & `Atlantis.Mcp.Tests`):**
   - `anim.describe` returns clip IDs, source GUIDs, durations, skeleton bones, `operationKinds`, policy/scope, and clip/binding/override summaries.
   - `AnimationAssetDocumentSession` + server `documentKind: "clip" | "binding" | "override"` enforce `expectedRevision`, `requestId` idempotency, `AnimPolicyMode`, `AllowAiDiskSave`, and selective undo/redo.
   - `anim.compare` reports exact `StateFirstEntryDiffs` (earlier `Run` tick), clip-metadata events, and `stageForReview` staging while keeping the MCP tool count strictly at 11.
2. **Editor Model & Window Tests (`Atlantis.Editor.Tests`):**
   - Complete Human–Agent acceptance script (lock `footsteps` -> Agent `3.0 -> 2.8` proposal & compare -> accept -> Human socket edit -> selective Undo of Agent tx -> socket & footsteps preserved -> save/reopen parity with CLI).
   - Real project directory missing `.aanim` or controller sets `PreviewSourceKind` (`BindPose`/`None`) and `MissingAssetPrompts` without loading `ShowcasePoseEvaluator`; `--anim-demo` explicitly sets `DemoShowcase`.
   - Concurrent Human edit after staging marks `StagedProposal.IsStale = true` and blocks stale accept until re-proposed.
3. **Policy & Regression Checks:** `Atlantis.Animation.Tests all`, `Atlantis.Mcp.Tests`, `Atlantis.Editor.Tests --repo`, `csharp: rules`, `editor_app: package policy`, `git diff --check`.
