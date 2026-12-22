using System;
using System.IO;
using System.Linq;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;

namespace Atlantis.Editor.Tests;

// Headless Spec 0276 A2 Editor Model verification: Clip preview transport, 1-drag=1-undo, stale response discard,
// save/reopen byte-identical parity, reimport preservation, and invalid-draft last-good protection.
public static partial class Program
{
    private static void AnimationEditorChecks()
    {
        var ws = new AnimationEditorWorkspaceModel(sessionId: 99UL);
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = AnimationLibraryDocument.BuildSkeletonDescriptor("hero", new[]
            {
                new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1 },
                new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0.0f, 1.0f, 0.0f } },
            }),
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 1.0f, SkeletonSignature = "skel_test", LoopDefault = true },
            },
        };
        ws.AddOrReplaceLibrary(lib);
        AnimationClipMetadataDocument opened = ws.OpenFromLibraryClip(lib, lib.Clips[0], previewFps: 30.0f);
        Check(ws.Document is not null && ws.Revision == 1UL && ws.LastGoodRevision == 1UL, "anim-a2: open clip metadata starts valid at r1");

        // Add slice & event, verify transport scrubbing + readout (zero gameplay side effects).
        Check(ws.AddSlice(new AnimClipSliceDoc { Id = "sl1", Name = "Loop", StartSeconds = 0.2f, EndSeconds = 0.8f, Loop = true }).Ok, "anim-a2: add non-destructive slice");
        Check(ws.AddEvent(new AnimClipEventDoc { Id = "ev_step", TrackName = "footsteps", TimeSeconds = 0.5f, EventId = 1, Name = "Step" }).Ok, "anim-a2: add event");

        ws.SelectSlice("sl1");
        ws.ScrubToNormalized(0.5f); // midpoint of [0.2, 0.8] = 0.5s
        Check(ws.CurrentFrame is not null && MathF.Abs(ws.CurrentFrame.Seconds - 0.5f) < 1e-4f, "anim-a2: scrub normalized inside slice");
        Check(ws.CurrentFrame!.HighlightedEvents.Any(static e => e.Id == "ev_step"), "anim-a2: scrubbing highlights event near playhead");
        Check(ws.CurrentFrame.Readout.Contains("f15 @ 30fps", StringComparison.Ordinal), "anim-a2: readout includes seconds, normalized, and frame@fps");

        ws.StepFrame(1);
        Check(ws.CurrentFrame!.FrameIndex == 16, "anim-a2: StepFrame(+1) advances exactly 1 preview frame");

        // Out-of-process envelope stale response filtering.
        AnimPreviewSampleEnvelope env1 = ws.IssuePreviewSampleRequest()!;
        AnimPreviewSampleEnvelope env2 = ws.IssuePreviewSampleRequest()!;
        Check(ws.AcceptPreviewSampleResponse(new AnimPreviewSampleResponse(99UL, env2.DocumentRevision, env2.RequestSeq, 0.533f, new[] { new[] { 0f, 0f, 0f } }, new[] { -1 })),
            "anim-a2: newer preview response accepted");
        Check(!ws.AcceptPreviewSampleResponse(new AnimPreviewSampleResponse(99UL, env1.DocumentRevision, env1.RequestSeq, 0.500f, new[] { new[] { 9f, 9f, 9f } }, new[] { -1 })),
            "anim-a2: stale out-of-order response discarded");
        Check(ws.DiscardedStaleResponseCount == 1 && MathF.Abs(ws.LatestJointPositions[0][0]) < 1e-5f,
            "anim-a2: stale discard preserves latest joint pose");

        // 1-gesture event drag commits exactly 1 undo transaction.
        ulong revBeforeDrag = ws.Revision;
        int undoBeforeDrag = ws.UndoDepth;
        Check(ws.BeginEventDrag("ev_step"), "anim-a2: begin event drag");
        ws.UpdateEventDrag(0.55f);
        ws.UpdateEventDrag(0.62f);
        ws.UpdateEventDrag(0.70f);
        Check(ws.Revision == revBeforeDrag && ws.UndoDepth == undoBeforeDrag, "anim-a2: drag updates do not bump revision");
        AnimCommitResult? dragCommit = ws.CommitEventDrag();
        Check(dragCommit is { Ok: true } && ws.Revision == revBeforeDrag + 1UL && ws.UndoDepth == undoBeforeDrag + 1,
            "anim-a2: full event drag commits exactly 1 transaction");
        Check(MathF.Abs(ws.Document!.Events[0].TimeSeconds - 0.70f) < 1e-4f, "anim-a2: moved event updated to 0.70s");

        // Undo reverts entire drag in 1 step; Redo re-applies.
        Check(ws.Undo().Ok && MathF.Abs(ws.Document!.Events[0].TimeSeconds - 0.50f) < 1e-4f, "anim-a2: single undo restores pre-drag time");
        Check(ws.Redo().Ok && MathF.Abs(ws.Document!.Events[0].TimeSeconds - 0.70f) < 1e-4f, "anim-a2: single redo restores dragged time");

        // Invalid draft does NOT corrupt LastGoodDocument!
        ulong lastGoodRev = ws.LastGoodRevision;
        Check(ws.AddEvent(new AnimClipEventDoc { Id = "ev_bad", TrackName = "fx", TimeSeconds = 5.0f, EventId = 9 }, allowInvalidDraft: true).Ok,
            "anim-a2: allow invalid draft edit");
        Check(!ws.Validation.IsValid && !ws.TryApplyPublish(out _), "anim-a2: invalid draft fails Apply/Publish");
        Check(ws.LastGoodRevision == lastGoodRev && ws.LastGoodDocument is not null && ws.LastGoodDocument.Events.Count == 1,
            "anim-a2: invalid draft leaves LastGoodDocument intact");
        Check(ws.Undo().Ok && ws.Validation.IsValid, "anim-a2: undoing invalid draft restores validity");

        // Save -> reopen -> save byte-identical parity.
        string tempDir = Path.Combine(Path.GetTempPath(), "atlantis_editor_a2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "walk.clipmeta.json");
            AnimSaveResult sv1 = ws.Save(filePath);
            Check(sv1.Ok && !ws.HasUnsavedChanges, "anim-a2: save clears dirty flag");
            byte[] b1 = File.ReadAllBytes(filePath);

            var ws2 = new AnimationEditorWorkspaceModel();
            ws2.OpenClipMetadataFile(filePath);
            Check(ws2.Save().Ok, "anim-a2: reopen and re-save succeeds");
            Check(b1.AsSpan().SequenceEqual(File.ReadAllBytes(filePath)), "anim-a2: save/reopen byte-identical");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
