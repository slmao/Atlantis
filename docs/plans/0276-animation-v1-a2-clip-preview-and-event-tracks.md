# Plan 0276 — Animation V1 A2: Clip Preview, Absolute-Time Sampling & Multi-Track Event Authoring

- **Spec:** [Spec 0276](../specs/0276-animation-v1-a2-clip-preview-and-event-tracks.md)
- **ADR:** [ADR 0313](../adr/0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A2)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver Animation V1 Milestone A2 across `Atlantis::AssetSystem`, `Atlantis::RuntimeHost`, `Atlantis.Animation.Authoring`, `Atlantis.Editor.Model`, and `Atlantis.Editor`: isolated absolute-time clip preview sampling, root trajectory & loop-seam diagnostics, versioned `atlantis.anim_clip_meta/1` slices/events/locks with reimport preservation, co-authoring session parity, headless Editor workspace model, and Avalonia Clip Preview & Event Timeline UI.

## Milestones / Task Breakdown

1. **M1 — C++ Preview Sampling, Root Trajectory, Loop Seam & Isolation (`R1`):**
   - Extend `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}` with `sampleClipRootTrajectory` and `measureClipLoopSeam`.
   - Extend `src/runtime/{include/atlantis/runtime/animation_host.h,src/animation_host.cpp}` with isolated `previewOverrides_`, `sampleClipPreview`, `clearClipPreview`, `clearAllClipPreviews`, `(sessionId, documentRevision, requestSeq)` stale-request rejection, multi-part rig palette sharing in preview, and clean restoration of gameplay/bind pose.
2. **M2 — C# Clip Metadata Document, Session & Reimport Preservation (`R2`, `R3`):**
   - Add `AnimationClipMetadataDocument.cs` (`atlantis.anim_clip_meta/1`, slices, multi-track events, locks, validation, time/frame helpers, `ReconcileClipMetadataWithLibrary`) in `src/csharp/Atlantis.Animation.Authoring/`.
   - Add `AnimationClipMetadataSession.cs` (single-writer `PreviewDiff`/`Commit`/`Undo`/`Redo`/`Save`, human track lock refusal for AI, last-good snapshot protection, deterministic `EvaluatePreviewFrame`).
3. **M3 — Headless Editor Workspace Model (`R4`):**
   - Reference `Atlantis.Animation.Authoring` from `Atlantis.Editor.Model.csproj` (update lock files & `src/editor_app/CMakeLists.txt`, zero NuGet).
   - Add `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationEditorWorkspaceModel.cs` (multi-tab documents, transport/scrubbing, stale response filtering, 1-drag = 1-undo event gesture, last-good publish protection).
4. **M4 — Avalonia Clip Preview & Event Timeline Window (`R5`):**
   - Add `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs` and wire `Window -> Animation Editor` in `MainWindow.Menus.cs` and `MainWindow.ProjectWorkflow.cs`.
5. **M5 — Verification & Gates (`R1`–`R5`):**
   - Add tests in `tests/asset_system/animation_artifact_tests.cpp`, `tests/runtime/animation_host_tests.cpp`, `tests/runtime/animation_capture_correctness_gpu_tests.cpp`, `tests/csharp/Atlantis.Animation.Tests/Program.cs` (`anim-a2-clip-events`), and `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`.
   - Build & run C++ unit/GPU (`VVL=0`), C# full suite + `csharp: rules`, and `editor_app` package policy + model/architecture guard tests.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}` | `sampleClipRootTrajectory`, `measureClipLoopSeam` | R1 |
| `src/runtime/{include/atlantis/runtime/animation_host.h,src/animation_host.cpp}` | Isolated `sampleClipPreview` / `clearClipPreview`, stale seq guard, bind-pose & skeleton joint query | R1 |
| `src/csharp/Atlantis.Animation.Authoring/{AnimationClipMetadataDocument.cs,AnimationClipMetadataSession.cs}` | `atlantis.anim_clip_meta/1`, validation, reimport preservation, co-authoring session, lock enforcement, `EvaluatePreviewFrame` | R2, R3 |
| `src/editor_app/{CMakeLists.txt,Atlantis.Editor.Model/*,Atlantis.Editor/*}` | Project ref + lock files, `AnimationEditorWorkspaceModel`, `AnimationEditorWindow`, `MainWindow` menu wiring | R4, R5 |
| `tests/{asset_system,runtime,csharp}/*`, `src/editor_app/tests/Atlantis.Editor.Tests/*` | C++ CPU/GPU (`VVL=0`), C# `anim-a2-clip-events`, and Editor model/guard tests | R1–R5 |
| `docs/{specs,plans,adr}/0276*`, `0313*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Verification Checklist

- [x] `R1`: Root trajectory & loop-seam math verified in `atlantis_asset_system_tests` (`668/668` test cases, `23,498` assertions); isolated preview scrubbing (zero gameplay clock mutation, stale request rejection, multi-part GPU palette & clean restore) verified in `atlantis_runtime_tests` (`67/67`, `1,313` assertions) and `ctest Runtime GPU Animation` (`13/13`, `VVL=0`).
- [x] `R2`: `atlantis.anim_clip_meta/1` save/reopen byte-identical parity, slice/event bounds & duplicate/loop-seam diagnostics, and reimport preservation (preserving markers/locks across clip reorder; flagging out-of-bounds without silent deletion) pass in `csharp: anim-a2-clip-events`.
- [x] `R3`: Human + Agent add identical events and observe identical `EvaluatePreviewFrame` timestamps & event sequences; human-locked tracks block AI batch overwrite (`TargetLocked`); invalid drafts do not corrupt `LastGoodDocument`.
- [x] `R4`/`R5`: `AnimationEditorWorkspaceModel` transport, 1-drag = 1-undo, stale response discard, last-good protection, and `EditorArchitectureGuardTests` / `editor_app: package policy` pass (`ctest -L editor_app -LE gpu`: `3/3`).
- [x] Regression: `atlantis_asset_system_tests` (`668/668`), `atlantis_runtime_tests` (`67/67`), `atlantis_vulkan_backend_gpu_tests [skinning]` (`3/3`, `VVL=0`), `ctest Runtime GPU Animation` (`13/13`, `VVL=0`), `ctest -L editor_app -LE gpu` (`3/3`), `ctest -L csharp -LE gpu` (`61/61`, incl. `csharp: rules`, `anim-a0-*`, `anim-a1-library`, `anim-a2-clip-events`), and `17/19` `ctest -L csharp -L gpu` (incl. `live-animation` & `live-anim-sm-async-assets`, `VVL=0`) pass. Disclosed base/env notes: `ruins-adventure-live` and `timed-racing-live` fail identically in the UI Title/input layer due to a pre-existing base change in `b0da0aec` (PR #685, untouched by this branch; their `-headless` counterparts pass); `--gate --applies` matched `src/runtime/{include/atlantis/runtime/animation_host.h,src/animation_host.cpp}` (`applies:true`) and is unrun in this build (`ATLANTIS_PROFILING=OFF`, untracked `content/bistro` absent).

## Rollback Plan

Revert the PR commit(s): `.askin` v1, `.aanim` v1, C ABI v1.13, shaders, and existing gameplay/editor workflows remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
