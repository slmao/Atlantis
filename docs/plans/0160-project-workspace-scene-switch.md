# Plan 0160 — Project Workspace and Same-Window Scene Switching V1

- **Spec:** [Spec 0160](../specs/0160-project-workspace-scene-switch.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approved Spec 0160, this Plan, J1–J4 and ADR-0202 at `239dbdd7` in [PR #483](https://github.com/slmao/Atlantis/pull/483#issuecomment-7279332017). Maintainer merge `9850f60c` authorized S2–S4.

## Objective

Deliver the trusted Saved Scenes workspace and a reversible preparation step
before committing a same-window switch. Preserve the existing independent
Open workflow and reuse the verified saved-slot build pipeline.

## Milestones and dependencies

1. **S1 — Joint review.** Decide J1–J4 and accept ADR-0202. After maintainer
   merge, implement on the latest main.
2. **S2 — Verify native admission and reuse.** Exercise the staged native
   host with the real Windows Runtime, the same-window input handoff and
   teardown. Factor receipt verification so it can check one retained proof
   through the existing workspace lease. Confirm the directory pin and cleanup
   interaction. If staging or fencing the attempt fails, preserve the logs and
   stop dependent work pending a design decision.
3. **S3 — Workspace and leave flow.** Add Open Here and result feedback.
   Bind each intent to the selected scene and current session, reuse the
   0112 review and settlement, and connect promotion, cancellation, stale
   result retirement and Recent. Keep the existing independent route.
4. **S4 — Verify and submit.** Run the focused checks and Windows workflow
   below. Link evidence and any limitations in a review-ready implementation
   PR. Report milestones under one joint authorization. Maintainer reviews
   and merges.

## Expected files and modules

| Area | Scope |
| --- | --- |
| `src/editor_app/Atlantis.Editor/SavedSceneWorkspace.cs`, `SavedSceneBuildReceipt.cs`, new `SavedSceneWorkspaceReuse.cs`, `Atlantis.Editor.Model/SavedSceneAttempts.cs` | Existing receipt and source verification, window-local proofs and pins, shared slot checks under its current lease. Keep the file grammar and cleanup protocol. |
| `src/editor_app/Atlantis.Editor/RuntimeProcess.cs`, `ViewportHost.cs`, `ViewportWindow.cs`, `EditorSession.cs` | Own staging, readiness, bounded process teardown and native input handoff in the Editor. Keep the existing child mode and shared SDK. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, new `MainWindow.SceneSwitch.cs`, `MainWindow.Menus.cs`, `DocumentLeaveWindow.cs`, `Atlantis.Editor.Model/DocumentLeave.cs` | Same-window control, guarded leave intent, session publication and recovery routing. |
| Existing `MainWindow.{Alignment,AssetThumbnails,HierarchyNavigation,Marquee,NamedSelections,PostProcessing,ProjectAssets,RenderLooks,SceneEnvironment,SelectionHistory,Visibility}.cs`, `{BistroReferenceWindow,ViewBookmarkWindow,SceneStatisticsWindow,MaterialDiagnosticWindow}.cs` | Only session retirement and stale completion guards where an existing operation could outlive its Worker. |
| `src/editor_app/tests/Atlantis.Editor.Tests/`, Spec/Plan 0160, ADR-0202, `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/images/0160-project-workspace-scene-switch/` | Targeted checks, native evidence and as-built scope. |

Engine, CMake, shared SDK, protocol and asset paths are outside this Plan.

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Workspace and receipt reuse | Approve the existing trusted Saved Scenes workspace and two complete window-local proofs with the existing single durable slot. Keep Build explicit and leave independent Open available. |
| J2 — Staged session | Approve ADR-0202's staging, source witness and ownership boundary. Make real native staging, input and cleanup pin checks the S2 prerequisite. Refuse unverifiable candidates. |
| J3 — Leave and persistence | Reuse 0112 and 0122. Accept the pre-teardown external-write interval, separate Save and switch results, and reset document-local state on success. A real source change requires a new explicit Build. |
| J4 — Acceptance and authorization | Approve the Windows 100% sequence below. After joint approval and maintainer merge, authorize S2–S4, in-scope fixes, applicable verification and a review-ready implementation PR. |

## Verification checklist

- [ ] **Build evidence and workspace (R1–R2).** Cover simultaneous valid A/B
  receipts in the window and the single durable receipt after restart, a third
  admission, same-target invalidation including failed Build, external slot
  supersession, wrong checkout or managed root, and changes to the scene,
  registration, covered assets, executable and sidecars. Verify explicit
  Build only, no starts on selection, independent Open, and no Recent update
  on same-window failure. From another Editor, verify cleanup performs zero
  deletions for a pinned attempt and may list the inactive attempt after
  release if it otherwise qualifies.
- [ ] **Native staging prerequisite (R4).** On Windows 100%, launch a real
  saved-slot candidate while the old embedded Runtime is still active.
  Prove nonzero extent, expected process and parent, first-frame session
  receipt, editable document and promotion without reparenting the Runtime
  child. Demonstrate ordinary picking after promotion and after a refused
  or canceled stage, no stale input, no orphaned candidate and retirement
  of the old process. Keep Vulkan Validation Layers active.
- [ ] **Settlement and stale completions (R3–R4).** Exercise a current draft,
  dirty document, pending Apply, Save refusal and unknown Save receipt,
  an external original-document change during startup, target source or
  token mismatch, wrong process or child, late readiness after cancellation,
  and close during startup. Check that the original state persists until
  commit, no new Apply is sent, late events cannot reach the next session
  and the staged document occurrence survives promotion. Verify that 0159
  selection proofs and recovery remain scoped to the new session.
- [ ] **Editable A/B, native recording (R1–R4).** On Windows 100% prepare
  two distinct saved hand-authored units in one trusted checkout with the
  default receipt directory. Explicitly build both in the same Editor
  and retain both proofs. Identify each by GUID and source.
  - Open A, commit an edit without saving and leave an Inspector draft.
    Start switching to B and Cancel. Check the original Editor HWND,
    Runtime PID, source token, draft text/focus/caret, document data,
    selection and Undo history. Open B with Switch Without Saving and
    return to A. Choose Decide Later if 0122 offers an independent recovery
    copy. Confirm the saved A value and the same top-level Editor HWND.
  - With A still open, use the test harness to fail a real owned candidate
    after it starts and before promotion. Confirm the reason and log.
    Continue editing A and verify that Undo works. No new Recent entry
    or implicit Build may result from the failure.
  - Commit a different A value, choose Save and Switch to B, and confirm
    A's official saved bytes. Select A and show the stale build reason.
    Run exactly one explicit Build and Open Here. Confirm A's readback
    matches the saved source, and B's document remains distinct.
  - Record native screenshots or video of the round trip, Cancel, failure
    with A usable, and the rebuild reason and restored A. Log the Editor
    HWND, per-hop Runtime PID/session, scene GUID and monotonic time from
    Open Here to editable view. Annotate prompt and Build time separately.
    Count actual CMake configure and build process invocations by phase,
    excluding the two setup Builds from the zero-new-build check. The
    unchanged round trip must add zero to both counts. The explicit rebuild
    path must add one to each. Timing describes Editor workflow.
- [ ] **Release verification.** Build the Windows Editor and run applicable
  Editor, Saved Scenes, cleanup and authoring lifecycle checks. Exercise
  Vulkan validation during native startup and retirement. Record the final
  diff's performance applicability and run any selected gate. Explain other
  gates based on the changed inputs. Report revision, hardware and evidence
  reuse in the implementation PR.

## Rollback and completion

Revert the workspace and staged session path together. Saved Scenes uses the
same durable receipt and independent Editor. Window-local evidence and pins
end with the process. Follow the [Definition of Done](../process/definition-of-done.md)
for the implementation PR. No implementation runs before S1.
