using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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

        AnimationControllerEditorChecks();
    }

    // Spec 0277 A3 R4: Controller Graph Editor workspace, 1-drag=1-undo layout invariance, live sim, and Agent<->Human handoff.
    private static void AnimationControllerEditorChecks()
    {
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "src-editor-a3",
            Skeleton = new SkeletonDescriptorDoc { SkeletonId = "hero", Signature = "humanoid_v1" },
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "clip_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "clip_jump", SourceKey = "Jump", Name = "Jump", DurationSeconds = 0.6f, SkeletonSignature = "humanoid_v1", LoopDefault = false },
            },
        };

        using var ws = new AnimationControllerWorkspaceModel(new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply });
        ws.AddOrReplaceLibrary(lib);
        ws.GenerateLocomotionTemplate("hero_ctrl", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        Check(ws.Document is not null && ws.LastCompile.Ok && ws.Revision == 1UL, "anim-a3: locomotion template opens and compiles cleanly");

        // 1-drag = 1-undo node drag leaves SemanticHash strictly invariant.
        string hashBeforeDrag = ws.SemanticHash;
        var (origX, origY) = ws.GetNodePosition("st_walk");
        Check(ws.BeginNodeDrag("st_walk"), "anim-a3: begin node drag");
        ws.UpdateNodeDrag(400f, 210f);
        ws.UpdateNodeDrag(430f, 245f);
        Check(ws.Revision == 1UL, "anim-a3: drag preview does not bump revision");
        AnimCommitResult? dragRes = ws.CommitNodeDrag();
        Check(dragRes is { Ok: true } && ws.Revision == 2UL, "anim-a3: full drag commits single transaction");
        Check(ws.SemanticHash == hashBeforeDrag, "anim-a3: layout-only drag keeps SemanticHash invariant");
        Check(ws.Undo().Ok && MathF.Abs(ws.GetNodePosition("st_walk").X - origX) < 1e-4f, "anim-a3: single undo restores node position");
        Check(ws.Redo().Ok && MathF.Abs(ws.GetNodePosition("st_walk").X - 430f) < 1e-4f, "anim-a3: single redo restores dragged position");

        // AddStateFromClip auto-places ONLY new node without disturbing hand-placed coordinates!
        Check(ws.AddStateFromClip(lib.Clips[3], "Jump", loop: false).Ok, "anim-a3: AddStateFromClip adds Jump");
        Check(MathF.Abs(ws.GetNodePosition("st_walk").X - 430f) < 1e-4f, "anim-a3: adding new state preserves existing hand-placed node layout");

        // Exact transition ordering: AnyState first, then Priority ascending, then definition index.
        Check(ws.AddParameter(new AnimParameterDoc { Id = "p_jump", Name = "Jump", Kind = AnimParamKind.Trigger }).Ok, "anim-a3: add Jump trigger");
        Check(ws.AddTransition(new AnimTransitionDoc
        {
            Id = "tr_any_jump", FromStateId = AnimTransitionDoc.AnyStateId, ToStateId = "st_jump", Priority = 50,
            Conditions = { new AnimConditionDoc { ParamId = "p_jump", Op = AnimConditionOp.Triggered } },
        }).Ok, "anim-a3: add AnyState Jump transition");
        var orderedIdle = ws.GetOrderedTransitions("st_idle");
        Check(orderedIdle.Count == 2 && orderedIdle[0].Transition.Id == "tr_any_jump" && orderedIdle[0].IsAnyState && orderedIdle[1].Transition.Id == "tr_idle_walk",
            "anim-a3: GetOrderedTransitions matches exact runtime order (AnyState before Priority)");

        // Live parameter simulation in graph view: Idle -> Walk -> Run -> Jump.
        ws.ResetSimulation();
        ws.StepSimulation(0.1f);
        Check(ws.ActiveSimStateId == "st_idle", "anim-a3: sim starts in Idle");
        ws.SetSimFloat("Speed", 1.5f);
        ws.StepSimulation(0.1f);
        Check(ws.ActiveSimStateId == "st_walk", "anim-a3: sim transitions Idle -> Walk");
        ws.SetSimFloat("Speed", 3.5f);
        ws.StepSimulation(0.1f);
        Check(ws.ActiveSimStateId == "st_run", "anim-a3: sim transitions Walk -> Run");
        ws.FireSimTrigger("Jump");
        ws.StepSimulation(0.1f);
        Check(ws.ActiveSimStateId == "st_jump", "anim-a3: sim AnyState Jump overrides Run");

        // Bidirectional Human <-> Agent loopback co-authoring handoff!
        AnimationAuthoringServer server = ws.StartLoopbackServer();
        using var agentClient = new AnimationAuthoringClient(server.Discovery);

        // Human locks st_idle in Editor.
        Check(ws.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.State, TargetId = "st_idle", Owner = "Human", Reason = "Locked by animator" }).Ok,
            "anim-a3: Human locks st_idle");
        ulong revAfterHumanLock = ws.Revision;

        // Human -> Agent handoff: Agent reads live draft, blocked on locked st_idle, succeeds on unlocked edge.
        string blockedRaw = agentClient.CallRaw("anim.commit", w =>
        {
            w.WriteString("document", "hero_ctrl");
            w.WriteNumber("expectedRevision", revAfterHumanLock);
            w.WriteString("requestId", "ag-blocked");
            w.WriteString("actor", "Ai");
            w.WritePropertyName("operations");
            JsonSerializer.Serialize(w, new[] { AnimOperation.SetStateField("st_idle", "speed", "2.0") }, AnimationControllerDocument.JsonOptions);
        });
        Check(blockedRaw.Contains("TargetLocked", StringComparison.Ordinal), "anim-a3: Agent blocked on Human-locked state over loopback");

        string agentRaw = agentClient.CallRaw("anim.commit", w =>
        {
            w.WriteString("document", "hero_ctrl");
            w.WriteNumber("expectedRevision", revAfterHumanLock);
            w.WriteString("requestId", "ag-tune");
            w.WriteString("actor", "Ai");
            w.WriteString("summary", "Agent tunes walk->run blend");
            w.WritePropertyName("operations");
            JsonSerializer.Serialize(w, new[] { AnimOperation.SetTransitionField("tr_walk_run", "blendDurationSeconds", "0.21") }, AnimationControllerDocument.JsonOptions);
        });
        Check(agentRaw.Contains("\"ok\":true", StringComparison.Ordinal), "anim-a3: Agent commits unlocked edge over loopback");
        ulong agentRev = ws.Revision;
        Check(agentRev == revAfterHumanLock + 1UL && MathF.Abs(ws.Document!.Transitions.Single(static t => t.Id == "tr_walk_run").BlendDurationSeconds - 0.21f) < 1e-4f,
            "anim-a3: Editor workspace live-syncs Agent commit");

        // Agent -> Human handoff: Human tweaks layout of st_run, then selectively undoes Agent's rev while preserving Human's layout edit!
        Check(ws.BeginNodeDrag("st_run"), "anim-a3: Human drags st_run after Agent commit");
        ws.UpdateNodeDrag(700f, 180f);
        Check(ws.CommitNodeDrag() is { Ok: true }, "anim-a3: Human commits st_run drag");
        Check(ws.Undo(targetRevision: agentRev).Ok, "anim-a3: Human selectively undoes Agent rev without losing Human layout edit");
        Check(MathF.Abs(ws.Document!.Transitions.Single(static t => t.Id == "tr_walk_run").BlendDurationSeconds - 0.12f) < 1e-4f,
            "anim-a3: selective undo reverted Agent's blendDurationSeconds");
        Check(MathF.Abs(ws.GetNodePosition("st_run").X - 700f) < 1e-4f,
            "anim-a3: selective undo preserved Human's st_run layout position");

        // Spec 0279 A4 R4: Move Blend1D threshold axis, non-mutating live weight preview, and A/B comparison.
        using var moveWs = new AnimationControllerWorkspaceModel();
        moveWs.AddOrReplaceLibrary(lib);
        moveWs.GenerateContinuousLocomotionTemplate("move_editor", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        Check(moveWs.Document is not null && moveWs.LastCompile.Ok, "anim-a4: continuous Move template compiles in Editor");

        ulong revBeforePreview = moveWs.Revision;
        AnimBlend1DPreviewSnapshot? p3 = moveWs.PreviewBlend1DAtValue("st_move", 3.0f, previewPhase: 0.5f);
        Check(p3 is not null && p3.Children.Count == 2 &&
              MathF.Abs(p3.Children[0].Weight - 0.5f) < 1e-4f && MathF.Abs(p3.Children[1].Weight - 0.5f) < 1e-4f,
            "anim-a4: Blend1D preview computes 0.5/0.5 weights at Speed=3.0");
        Check(moveWs.Revision == revBeforePreview && MathF.Abs(moveWs.Document!.Parameters[0].DefaultFloat) < 1e-5f,
            "anim-a4: Blend1D preview slider never mutates default parameter or revision");

        // Threshold edit + undo + A/B compare.
        AnimationControllerDocument baseline = moveWs.Document!.Clone();
        Check(moveWs.SetBlend1DChildThreshold("st_move", "bc_run", 3.5f).Ok, "anim-a4: edit Run threshold");
        AnimSimCompareReport ab = moveWs.RunABCompare(baseline, new AnimationInputScript
        {
            ScriptId = "ed_ab", FixedDeltaSeconds = 0.05f, TickCount = 20UL,
            InitialFloats = { ["Speed"] = 3.0f },
        });
        Check(ab.Ok && ab.MaxWeightDelta > 0.2f && ab.DuplicateEventTicksA.Count == 0, "anim-a4: Editor A/B compare detects threshold weight diff with 0 duplicate footsteps");
        Check(moveWs.Undo().Ok && MathF.Abs(moveWs.Document!.States[1].BlendChildren[1].Threshold - 4.5f) < 1e-4f, "anim-a4: undo restores original threshold");

        // Spec 0282 A5 R4: Skeleton tree mask painting, socket world preview, live slot play/cancel, and layer audit.
        var skelLib = lib.Clone();
        skelLib.Skeleton = new SkeletonDescriptorDoc
        {
            SkeletonId = "skel_ed", Signature = "humanoid_v1",
            Bones =
            {
                new SkeletonBoneDoc { Name = "Hips", Path = "Hips", ParentIndex = -1, BindTranslation = new[] { 0f, 1.0f, 0f } },
                new SkeletonBoneDoc { Name = "LeftLeg", Path = "Hips/LeftLeg", ParentIndex = 0, BindTranslation = new[] { -0.2f, -0.5f, 0f } },
                new SkeletonBoneDoc { Name = "Spine", Path = "Hips/Spine", ParentIndex = 0, BindTranslation = new[] { 0f, 0.4f, 0f } },
                new SkeletonBoneDoc { Name = "RightHand", Path = "Hips/Spine/RightHand", ParentIndex = 2, BindTranslation = new[] { 0.5f, 0.1f, 0f } },
            },
        };
        skelLib.Clips.Add(new AnimationLibraryClipDoc { ClipId = "clip_hit", Name = "Hit", DurationSeconds = 0.4f, SkeletonSignature = "humanoid_v1" });
        skelLib.Clips.Add(new AnimationLibraryClipDoc { ClipId = "clip_wave", Name = "Wave", DurationSeconds = 0.6f, SkeletonSignature = "humanoid_v1" });

        using var a5Ws = new AnimationControllerWorkspaceModel();
        a5Ws.AddOrReplaceLibrary(skelLib);
        a5Ws.GenerateFullV1LocomotionTemplate("v1_full", "humanoid_v1", skelLib.Clips[0], skelLib.Clips[1], skelLib.Clips[2], skelLib.Clips[3]);
        Check(a5Ws.LastCompile.Ok, "anim-a5: full V1 locomotion + mask + socket template compiles cleanly");

        IReadOnlyList<AnimMaskBoneWeightRow> rows = a5Ws.GetResolvedMaskBoneRows("mask_upper_body");
        Check(rows.Count == 4 && rows[0].Weight == 0.0f && rows[1].Weight == 0.0f && rows[2].Weight == 1.0f && rows[3].Weight == 1.0f,
            "anim-a5: skeleton mask rows resolve Spine subtree=1, Hips/LeftLeg=0");

        // Paint LeftLeg override -> undo restores 0.0!
        Check(a5Ws.ToggleBoneMaskWeight("mask_upper_body", "LeftLeg", 0.5f).Ok, "anim-a5: paint bone mask weight");
        Check(MathF.Abs(a5Ws.GetResolvedMaskBoneRows("mask_upper_body")[1].Weight - 0.5f) < 1e-4f, "anim-a5: painted weight reflected immediately");
        Check(a5Ws.Undo().Ok && a5Ws.GetResolvedMaskBoneRows("mask_upper_body")[1].Weight == 0.0f, "anim-a5: 1-Undo restores painted bone weight");

        // Socket world preview: Hips(0,1,0) + Spine(0,0.4,0) + RightHand(0.5,0.1,0) + local(0,0,0.1) = (0.5, 1.5, 0.1).
        AnimSocketPreviewPose? sp = a5Ws.PreviewSocketPose("sock_right_hand", entityX: 1.0f);
        Check(sp is not null && MathF.Abs(sp.WorldPosition[0] - 1.5f) < 1e-4f && MathF.Abs(sp.WorldPosition[1] - 1.5f) < 1e-4f && MathF.Abs(sp.WorldPosition[2] - 0.1f) < 1e-4f,
            "anim-a5: PreviewSocketPose computes exact FK world position");

        // Verify PreviewSocketPose honors bone BindRotation (90 deg around Z on Spine rotates RightHand(0.5,0.1,0) -> (-0.1,0.5,0)).
        AnimationLibraryDocument rotLib = skelLib.Clone();
        rotLib.Skeleton.Bones[2].BindRotation = new[] { 0f, 0f, MathF.Sin(MathF.PI * 0.25f), MathF.Cos(MathF.PI * 0.25f) };
        using (var rotWs = new AnimationControllerWorkspaceModel())
        {
            rotWs.AddOrReplaceLibrary(rotLib);
            rotWs.GenerateFullV1LocomotionTemplate("v1_rot", "humanoid_v1", rotLib.Clips[0], rotLib.Clips[1], rotLib.Clips[2], rotLib.Clips[3]);
            AnimSocketPreviewPose? rsp = rotWs.PreviewSocketPose("sock_right_hand", entityX: 1.0f);
            // Entity(1,0,0) + Hips(0,1,0) + Spine(0,0.4,0) + RotZ90(0.5,0.1,0)=(-0.1,0.5,0) + RotZ90(0,0,0.1)=(0,0,0.1) => (0.9, 1.9, 0.1)
            Check(rsp is not null && MathF.Abs(rsp.WorldPosition[0] - 0.9f) < 1e-4f && MathF.Abs(rsp.WorldPosition[1] - 1.9f) < 1e-4f && MathF.Abs(rsp.WorldPosition[2] - 0.1f) < 1e-4f,
                "anim-a5: PreviewSocketPose applies full 4x4 pre-IBM FK bone rotation");
        }

        // Attach real clip tracks to verify Measured out-of-mask audit and NotMeasured fail-closed behavior.
        var edPoseEval = new AnimationAssetPoseEvaluator();
        foreach (AnimationLibraryClipDoc c in skelLib.Clips)
        {
            var track = new AnimClipTrackData { ClipId = c.ClipId, ClipName = c.Name, DurationSeconds = c.DurationSeconds };
            if (c.Name == "Wave")
            {
                track.Channels.Add(new AnimClipChannelData
                {
                    TargetBoneName = "RightHand", Property = AnimTrackProperty.Translation,
                    Times = new[] { 0f, 0.3f, 0.6f }, Values = new[] { 0.5f, 0.1f, 0f, 0.5f, 0.4f, 0f, 0.5f, 0.1f, 0f },
                });
                track.Channels.Add(new AnimClipChannelData
                {
                    TargetBoneName = "LeftLeg", Property = AnimTrackProperty.Translation,
                    Times = new[] { 0f, 0.6f }, Values = new[] { -0.2f, -0.5f, 0f, -0.2f, -0.2f, 0f },
                });
            }
            edPoseEval.AddClip(track);
        }

        // Without pose evaluator, audit reports NotMeasured (never fakes 0.0 delta).
        var edAuditScript = new AnimationInputScript
        {
            ScriptId = "ed_a5", FixedDeltaSeconds = 0.05f, TickCount = 15UL,
            InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 3.0f },
            Events = { new AnimInputEvent { Tick = 1UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave" },
                       new AnimInputEvent { Tick = 4UL, Action = AnimInputActionKind.SetTrigger, TargetName = "Hit" } },
        };
        AnimSimLayerAuditReport unmeasuredAudit = a5Ws.RunLayerAndSocketAudit(edAuditScript);
        Check(unmeasuredAudit.PoseAuditStatus == AnimPoseAuditStatus.NotMeasured && unmeasuredAudit.OutOfMaskMaxDelta is null,
            "anim-a5: Editor layer audit without clip tracks reports NotMeasured instead of fake 0.0");

        a5Ws.SetPoseEvaluator(edPoseEval);

        // Live simulator slot trigger & cancel.
        a5Ws.SetSimFloat("Speed", 3.0f);
        a5Ws.StepSimulation(0.05f);
        Check(a5Ws.TriggerSimOverlaySlot("Wave") && a5Ws.SimOverlayStatus is { Active: true, ClipName: "Wave" }, "anim-a5: Editor triggers live Wave overlay slot");
        a5Ws.StepSimulation(0.05f);
        Check(a5Ws.CancelSimOverlaySlot() && a5Ws.SimOverlayStatus is { Active: false, LastReason: "CancelledByRequest" }, "anim-a5: Editor cancels slot with CancelledByRequest");

        AnimSimLayerAuditReport audit = a5Ws.RunLayerAndSocketAudit(edAuditScript);
        Check(audit.Ok && audit.PoseAuditStatus == AnimPoseAuditStatus.Measured && audit.OutOfMaskMaxDelta == 0.0f &&
              audit.OverlayInterruptedCount == 1 && audit.OverlayCompletedCount == 0,
            "anim-a5: Editor layer audit confirms 0 out-of-mask delta and exact Hit interruption");

        // Spec 0285 A6 R3: strict read-only PlaytestObserve mode, condition explanation, report jump & preview session recovery.
        a5Ws.SelectState("st_move");
        a5Ws.SavedCameraState = "cam_orbit_12";
        ulong revBeforePlaytest = a5Ws.Revision;

        // Build a verification report where Speed=0.05 fails to leave Idle (expecting Move fails and emits JumpTarget).
        AnimVerificationReport failReport = AnimationBatchVerifier.Run(
            new[] { a5Ws.Document! },
            new[] { skelLib },
            new AnimationInputScript
            {
                ScriptId = "ed_a6_miss", FixedDeltaSeconds = 0.05f, TickCount = 6UL,
                InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 0.05f },
            },
            options: new AnimBatchVerifyOptions(ExpectedFinalState: "Move", PoseEvaluator: edPoseEval));
        Check(!failReport.Ok && failReport.JumpTargets.Count == 1 && failReport.RecordedTicks.Count == 6,
            "anim-a6: batch verification captures failing final-state jump target and recorded ticks");

        Check(a5Ws.EnterPlaytestObservationJson(failReport.Serialize(), "cam_playtest"),
            "anim-a6: enter PlaytestObserve mode from serialized report");
        Check(a5Ws.Mode == AnimationEditorMode.PlaytestObserve, "anim-a6: workspace mode is PlaytestObserve");

        // Read-only guard (E02): draft mutations, Undo, Redo, drags, and template replacement must ALL be refused in PlaytestObserve!
        AnimCommitResult roEdit = a5Ws.ToggleBoneMaskWeight("mask_upper_body", "LeftLeg", 1.0f);
        Check(!roEdit.Ok && roEdit.Diagnostics.Any(d => d.Code == AnimErrorCode.ScopeDenied) && a5Ws.Revision == revBeforePlaytest,
            "anim-a6: PlaytestObserve strictly refuses authoring mutations");
        AnimCommitResult roUndo = a5Ws.Undo();
        Check(!roUndo.Ok && roUndo.Diagnostics.Any(d => d.Code == AnimErrorCode.ScopeDenied) && a5Ws.Revision == revBeforePlaytest &&
              a5Ws.Mode == AnimationEditorMode.PlaytestObserve,
            "anim-e02: PlaytestObserve strictly refuses Undo without mutating revision or mode");
        AnimCommitResult roRedo = a5Ws.Redo();
        Check(!roRedo.Ok && roRedo.Diagnostics.Any(d => d.Code == AnimErrorCode.ScopeDenied) && a5Ws.Revision == revBeforePlaytest,
            "anim-e02: PlaytestObserve strictly refuses Redo");
        Check(!a5Ws.BeginNodeDrag("st_move"), "anim-e02: PlaytestObserve refuses BeginNodeDrag");
        string docIdBeforeReplace = a5Ws.DocumentId!;
        a5Ws.GenerateLocomotionTemplate("blocked_tpl", "humanoid_v1", skelLib.Clips[0], skelLib.Clips[1], skelLib.Clips[2]);
        Check(a5Ws.DocumentId == docIdBeforeReplace && a5Ws.Revision == revBeforePlaytest &&
              a5Ws.LastCommitResult is { Ok: false } && a5Ws.LastCommitResult.Diagnostics.Any(d => d.Code == AnimErrorCode.ScopeDenied),
            "anim-e02: PlaytestObserve refuses template replacement");

        // Immutable observed snapshot (E02): concurrent session commit does not mutate ObservedDocument/ObservedRevision and flags staleness.
        Check(a5Ws.ObservedRevision == revBeforePlaytest && !a5Ws.ObservedSnapshotStale && a5Ws.ObservedDocument is not null,
            "anim-e02: PlaytestObserve pins immutable ObservedRevision and ObservedDocument");
        string obsHash = a5Ws.ObservedSemanticHash;
        AnimCommitResult concurrentCommit = a5Ws.Session.Commit(new AnimCommitRequest
        {
            DocumentId = docIdBeforeReplace, ExpectedRevision = revBeforePlaytest, RequestId = "e02-concurrent", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetStateField("st_idle", "speed", "1.25") },
        });
        Check(concurrentCommit.Ok, "anim-e02: concurrent session commit advances live revision");
        a5Ws.SyncFromSession();
        Check(a5Ws.ObservedRevision == revBeforePlaytest && a5Ws.ObservedSemanticHash == obsHash &&
              a5Ws.ObservedSnapshotStale && a5Ws.Revision == revBeforePlaytest + 1UL,
            "anim-e02: concurrent co-authoring keeps ObservedDocument immutable and sets ObservedSnapshotStale");

        // Jump from report target directly to failing transition + tick and inspect missed-edge explanation!
        Check(a5Ws.JumpToReportTarget(failReport.JumpTargets[0]), "anim-a6: JumpToReportTarget locates failing edge and tick");
        Check(a5Ws.CurrentPlaytestTick is { Tick: 5UL }, "anim-a6: playhead jumped to exact failure tick");
        AnimSimEdgeEval? missed = a5Ws.ExplainTransitionAtCurrentTick("tr_idle_move");
        Check(missed is { Won: false, Reason: "ConditionFailed" } && missed.ActualValues.Contains("Speed", StringComparison.Ordinal),
            "anim-a6: ExplainTransitionAtCurrentTick reports exact actual vs expected Speed failure");

        // Exiting PlaytestObserve restores original selection and camera state!
        a5Ws.ExitPlaytestObservation();
        Check(a5Ws.Mode == AnimationEditorMode.Edit && a5Ws.SelectedStateId == "st_move" && a5Ws.SavedCameraState == "cam_orbit_12" &&
              a5Ws.ObservedRevision is null,
            "anim-a6: ExitPlaytestObservation restores pre-playtest selection and camera state");

        // E01: Template first-save Save-As, visible save diagnostics, unique template IDs, dirty-draft cancel guard, and reopen parity!
        string e01TmpPath = Path.Combine(Path.GetTempPath(), $"atlantis_e01_{Guid.NewGuid():N}.animcontroller.json");
        try
        {
            using var e01Ws = new AnimationControllerWorkspaceModel();
            e01Ws.AddOrReplaceLibrary(skelLib);
            e01Ws.GenerateLocomotionTemplate("locomotion_ctrl", "humanoid_v1", skelLib.Clips[0], skelLib.Clips[1], skelLib.Clips[2]);
            Check(e01Ws.BeginNodeDrag("st_idle"), "anim-e01: begin drag on new template");
            e01Ws.UpdateNodeDrag(721f, 481f);
            AnimCommitResult? e01DragRes = e01Ws.CommitNodeDrag();
            Check(e01DragRes is { Ok: true } && e01Ws.HasUnsavedChanges, "anim-e01: dragged template is dirty at rev 2");

            // Direct Save without path fails visibly and exposes LastSaveResult diagnostics.
            AnimSaveResult noPathSave = e01Ws.Save();
            Check(!noPathSave.Ok && e01Ws.LastSaveResult is { Ok: false } &&
                  e01Ws.LastSaveResult.Diagnostics.Any(d => d.Code == AnimErrorCode.IoError),
                "anim-e01: unsaved template Save without path exposes visible IoError diagnostic");

            // Cancel dirty-draft replacement preserves draft, revision, layout (721, 481), and undo history!
            bool cancelled = e01Ws.TryExecuteWithDirtyGuard(
                () => AnimDirtyDraftAction.Cancel, null,
                () => e01Ws.GenerateLocomotionTemplate("locomotion_ctrl", "humanoid_v1", skelLib.Clips[0], skelLib.Clips[1], skelLib.Clips[2]),
                out _);
            var (px, py) = e01Ws.GetNodePosition("st_idle");
            Check(!cancelled && e01Ws.DocumentId == "locomotion_ctrl" && e01Ws.Revision == 2UL &&
                  MathF.Abs(px - 721f) < 1e-3f && MathF.Abs(py - 481f) < 1e-3f,
                "anim-e01: cancelling dirty replacement preserves draft, revision, and dragged node position");

            // Save-As succeeds, clears dirty flag, and reopening in a new session preserves SemanticHash & layout!
            AnimSaveResult savedAs = e01Ws.SaveOrSaveAs(() => e01TmpPath);
            Check(savedAs.Ok && !e01Ws.HasUnsavedChanges && e01Ws.FilePath == e01TmpPath,
                "anim-e01: SaveOrSaveAs saves unsaved template to chosen path and clears dirty flag");
            string savedHash = e01Ws.SemanticHash;

            using var reopenWs = new AnimationControllerWorkspaceModel();
            reopenWs.AddOrReplaceLibrary(skelLib);
            reopenWs.OpenControllerFile(e01TmpPath);
            var (rx, ry) = reopenWs.GetNodePosition("st_idle");
            Check(reopenWs.SemanticHash == savedHash && MathF.Abs(rx - 721f) < 1e-3f && MathF.Abs(ry - 481f) < 1e-3f,
                "anim-e01: reopening saved controller in fresh session preserves SemanticHash and layout");

            // Generating same template name a second time allocates unique ID without overwriting original session entry!
            AnimationControllerDocument secondTpl = e01Ws.GenerateLocomotionTemplate(
                "locomotion_ctrl", "humanoid_v1", skelLib.Clips[0], skelLib.Clips[1], skelLib.Clips[2]);
            Check(secondTpl.DocumentId == "locomotion_ctrl_2" && e01Ws.Session.Read("locomotion_ctrl") is { Revision: 2UL },
                "anim-e01: second template creation allocates unique ID without clobbering original document in session");
            Check(e01Ws.SwitchToDocument("locomotion_ctrl") && e01Ws.Undo().Ok,
                "anim-e01: switching back to original document retains full undo history");
        }
        finally
        {
            if (File.Exists(e01TmpPath)) File.Delete(e01TmpPath);
        }

        // Preview crash recovery bumps PreviewSessionId and preserves unsaved draft edits!
        ulong prevSession = a5Ws.PreviewSessionId;
        Check(a5Ws.ToggleBoneMaskWeight("mask_upper_body", "LeftLeg", 0.25f).Ok, "anim-a6: make unsaved edit before recovery");
        ulong revAfterEdit = a5Ws.Revision;
        ulong nextSession = a5Ws.RecoverPreviewSession();
        Check(nextSession == prevSession + 1UL && a5Ws.Revision == revAfterEdit && a5Ws.LastCompile.Ok,
            "anim-a6: RecoverPreviewSession rebuilds preview session without losing unsaved edits");

        AnimationEditorE03Checks();
    }

    // Spec 0289 R1-R2 (E03): real project clip discovery, live .aanim pose+socket scrub, and CLI report import -> PlaytestObserve.
    private static void AnimationEditorE03Checks()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_editor_e03_" + Guid.NewGuid().ToString("N"));
        string animDir = Path.Combine(tmpDir, "assets", "animations");
        Directory.CreateDirectory(animDir);
        try
        {
            var lib = new AnimationLibraryDocument
            {
                SourceGuid = "src-e03-hero",
                Skeleton = AnimationLibraryDocument.BuildSkeletonDescriptor("hero_e03", new[]
                {
                    new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0.0f, 1.0f, 0.0f } },
                    new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0.0f, 0.4f, 0.0f } },
                    new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 1, BindTranslation = new[] { 0.5f, 0.0f, 0.0f } },
                }),
            };
            lib.Clips.Add(new AnimationLibraryClipDoc
            {
                ClipId = "clip_swing", SourceKey = "Swing", Name = "Swing",
                DurationSeconds = 1.0f, SkeletonSignature = lib.Skeleton.Signature, LoopDefault = true,
            });
            lib.Clips.Add(new AnimationLibraryClipDoc
            {
                ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle",
                DurationSeconds = 1.0f, SkeletonSignature = lib.Skeleton.Signature, LoopDefault = true,
            });
            File.WriteAllText(Path.Combine(animDir, "hero.animlib.json"), lib.Serialize());

            // Real .aanim binary clip moving RightHand local X from 0.5 -> 1.5 over [0, 1]s.
            byte[] aanim = AnimationAssetPoseEvaluator.EncodeAanim(new[]
            {
                new AnimClipTrackData
                {
                    ClipId = "clip_swing", ClipName = "Swing", DurationSeconds = 1.0f,
                    Channels =
                    {
                        new AnimClipChannelData
                        {
                            TargetJointIndex = 2, TargetBoneName = "RightHand",
                            Property = AnimTrackProperty.Translation,
                            Times = new[] { 0.0f, 1.0f },
                            Values = new[] { 0.5f, 0.0f, 0.0f, 1.5f, 0.0f, 0.0f },
                        },
                    },
                },
            });
            File.WriteAllBytes(Path.Combine(animDir, "hero.aanim"), aanim);

            var ctrlDoc = new AnimationControllerDocument
            {
                DocumentId = "e03_hero_ctrl",
                SkeletonSignature = lib.Skeleton.Signature,
                DefaultStateId = "st_idle",
                Parameters = { new AnimParameterDoc { Id = "p_speed", Name = "Speed", Kind = AnimParamKind.Float, DefaultFloat = 0.0f } },
                States =
                {
                    new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = "clip_idle", ClipRef = "Idle", Loop = true },
                    new AnimStateDoc { Id = "st_swing", Name = "Swing", ClipId = "clip_swing", ClipRef = "Swing", Loop = true },
                },
                Transitions =
                {
                    new AnimTransitionDoc
                    {
                        Id = "tr_idle_swing", FromStateId = "st_idle", ToStateId = "st_swing", BlendDurationSeconds = 0.1f,
                        Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 10.0f } },
                    },
                },
                Sockets =
                {
                    new AnimBoneSocketDoc
                    {
                        Id = "sock_hand", Name = "RightHandSocket", BoneName = "RightHand",
                        LocalPosition = new[] { 0.25f, 0.0f, 0.0f }, PreviewPropName = "Sword",
                    },
                },
            };
            File.WriteAllText(Path.Combine(animDir, "hero.animcontroller.json"), ctrlDoc.Serialize());

            using var ctrlWs = new AnimationControllerWorkspaceModel();
            var clipWs = new AnimationEditorWorkspaceModel(sessionId: 303UL);
            int ctrlLoaded = ctrlWs.LoadProjectDirectory(tmpDir);
            int clipLoaded = clipWs.LoadProjectAssets(tmpDir);
            clipWs.PreviewSocketsProvider = () => (IReadOnlyList<AnimBoneSocketDoc>?)ctrlWs.Document?.Sockets ?? Array.Empty<AnimBoneSocketDoc>();

            Check(ctrlLoaded >= 1 && ctrlWs.Document?.DocumentId == "e03_hero_ctrl", "anim-e03: project discovery opens controller");
            Check(clipLoaded >= 1 && clipWs.Document?.ClipId == "clip_swing", "anim-e03: project discovery opens real project clip (not placeholder)");

            // 1. Live scrub updates RightHand joint + attached Sword socket prop together; BindPose snaps both back.
            clipWs.ScrubToSeconds(0.0f);
            Check(clipWs.LastIssuedPreviewSeq > 0UL && clipWs.LastAcceptedPreviewSeq == clipWs.LastIssuedPreviewSeq,
                "anim-e03: scrub dispatches and accepts live preview sample");
            Check(clipWs.LatestJointPositions.Count == 3 && MathF.Abs(clipWs.LatestJointPositions[2][0] - 0.5f) < 1e-3f,
                "anim-e03: t=0 RightHand joint at X=0.5");
            Check(clipWs.LatestSocketPoses.Count == 1 && clipWs.LatestSocketPoses[0].PreviewPropName == "Sword" &&
                  MathF.Abs(clipWs.LatestSocketPoses[0].WorldPosition[0] - 0.75f) < 1e-3f,
                "anim-e03: t=0 Sword socket prop at X=0.75");

            clipWs.ScrubToSeconds(0.5f);
            Check(MathF.Abs(clipWs.LatestJointPositions[2][0] - 1.0f) < 1e-3f &&
                  MathF.Abs(clipWs.LatestSocketPoses[0].WorldPosition[0] - 1.25f) < 1e-3f,
                "anim-e03: t=0.5 RightHand (1.0) and Sword socket prop (1.25) move together");

            clipWs.ScrubToSeconds(1.0f);
            Check(MathF.Abs(clipWs.LatestJointPositions[2][0] - 1.5f) < 1e-3f &&
                  MathF.Abs(clipWs.LatestSocketPoses[0].WorldPosition[0] - 1.75f) < 1e-3f,
                "anim-e03: t=1.0 RightHand (1.5) and Sword socket prop (1.75) reach end pose");

            clipWs.SetShowBindPose(true);
            Check(MathF.Abs(clipWs.LatestJointPositions[2][0] - 0.5f) < 1e-3f &&
                  MathF.Abs(clipWs.LatestSocketPoses[0].WorldPosition[0] - 0.75f) < 1e-3f,
                "anim-e03: SetShowBindPose(true) snaps both joint and socket prop back to bind pose");

            // 2. Import failing CLI verification report JSON -> PlaytestObserve auto-jump -> explain edge -> Exit restores state & draft.
            var failScript = new AnimationInputScript
            {
                ScriptId = "e03_fail_script", FixedDeltaSeconds = 0.05f, TickCount = 10UL,
                InitialFloats = { ["Speed"] = 3.0f }, // fails Speed > 10.0
            };
            AnimVerificationReport report = AnimationBatchVerifier.Run(
                new[] { ctrlWs.Document! }, ctrlWs.Libraries, failScript,
                options: new AnimBatchVerifyOptions(ExpectedFinalState: "Swing"));
            Check(!report.Ok && report.JumpTargets.Count > 0 && report.RecordedTicks.Count > 0,
                "anim-e03: verifier produces failing report with jump targets and ticks");

            string reportPath = Path.Combine(tmpDir, "verify_report.json");
            File.WriteAllText(reportPath, report.Serialize());

            ctrlWs.SelectState("st_swing");
            ctrlWs.SavedCameraState = "cam_pre_debug";
            ulong revBefore = ctrlWs.Revision;
            string hashBefore = ctrlWs.SemanticHash;
            Check(ctrlWs.ImportVerificationReportFile(reportPath, cameraState: "cam_playtest"),
                "anim-e03: ImportVerificationReportFile enters PlaytestObserve");
            Check(ctrlWs.Mode == AnimationEditorMode.PlaytestObserve && ctrlWs.ActiveReport is { Ok: false } &&
                  ctrlWs.SavedCameraState == "cam_playtest",
                "anim-e03: active report loaded in read-only PlaytestObserve");
            Check(!string.IsNullOrEmpty(ctrlWs.SelectedPlaytestEntity) && ctrlWs.CurrentPlaytestTick is not null,
                "anim-e03: auto-selected failing character and tick from jump target");
            Check(ctrlWs.SelectedStateId == "st_idle" && ctrlWs.LastJumpTarget is not null,
                "anim-e03: auto-jumped to failing state");
            AnimSimEdgeEval? edgeExplain = ctrlWs.ExplainTransitionAtCurrentTick("tr_idle_swing");
            Check(edgeExplain is { ConditionsMet: false, Reason: "ConditionFailed" },
                "anim-e03: ExplainTransitionAtCurrentTick surfaces ConditionFailed on failing transition");
            Check(!ctrlWs.SetStateField("st_idle", "speed", "2.0").Ok,
                "anim-e03: PlaytestObserve blocks draft mutation");

            ctrlWs.ScrubPlaytestTick(0);
            Check(ctrlWs.PlaytestCursorIndex == 0, "anim-e03: playtest tick scrub moves cursor");

            ctrlWs.ExitPlaytestObservation();
            Check(ctrlWs.Mode == AnimationEditorMode.Edit && ctrlWs.ActiveReport is null &&
                  ctrlWs.SelectedStateId == "st_swing" && ctrlWs.SavedCameraState == "cam_pre_debug" &&
                  ctrlWs.Revision == revBefore && ctrlWs.SemanticHash == hashBefore,
                "anim-e03: ExitPlaytestObservation restores selection/camera and preserves draft revision/hash");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }

        AnimationStudioRedesignChecks();
    }

    // Spec 0297 R1/R6: additive Studio Animation Editor headless state, Controller live FK PiP preview & --anim CLI parsing.
    private static void AnimationStudioRedesignChecks()
    {
        var clipWs = new AnimationEditorWorkspaceModel();
        clipWs.OpenClipMetadata(new AnimationClipMetadataDocument
        {
            DocumentId = "studio_test.clipmeta",
            ClipId = "clip_walk",
            ClipName = "Walk",
            SourceDurationSeconds = 1.0f,
            PreviewFps = 30.0f,
        });

        Check(clipWs.ShowSockets, "anim-0297: ShowSockets defaults to true");
        clipWs.SetShowSockets(false);
        Check(!clipWs.ShowSockets, "anim-0297: SetShowSockets toggles socket overlay");

        clipWs.SetClipSearchFilter("  walk ");
        Check(clipWs.ClipSearchFilter == "walk", "anim-0297: SetClipSearchFilter trims query");

        Check(clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_1", TrackName = "footsteps", TimeSeconds = 0.25f, EventId = 1, Name = "FootL" }).Ok,
            "anim-0297: AddEvent succeeds and selects new event");
        Check(clipWs.SelectedEventId == "ev_1", "anim-0297: SelectedEventId tracks added event");

        ulong revBeforeEdit = clipWs.Revision;
        int undoBeforeEdit = clipWs.UndoDepth;
        Check(clipWs.SetEventField("ev_1", "name", "FootLeft").Ok, "anim-0297: SetEventField commits cleanly");
        Check(clipWs.Revision == revBeforeEdit + 1UL && clipWs.UndoDepth == undoBeforeEdit + 1 &&
              clipWs.Document!.Events[0].Name == "FootLeft",
            "anim-0297: SetEventField updates event in 1 undoable transaction");
        Check(clipWs.Undo().Ok && clipWs.Document!.Events[0].Name == "FootL",
            "anim-0297: single Undo reverts SetEventField");

        clipWs.SelectEvent(null);
        Check(clipWs.SelectedEventId is null, "anim-0297: SelectEvent(null) clears selection");

        // Controller EvaluateLivePosePreview returns FK joints & socket world pose without Avalonia.
        using var ctrlWs = new AnimationControllerWorkspaceModel();
        var skel = AnimationLibraryDocument.BuildSkeletonDescriptor("hero", new[]
        {
            new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0.0f, 1.0f, 0.0f } },
            new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 0, BindTranslation = new[] { 0.5f, 0.2f, 0.0f } },
        });
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "src_0297",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "c_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = skel.Signature, LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "c_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = skel.Signature, LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "c_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = skel.Signature, LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "c_hit", SourceKey = "Hit", Name = "Hit", DurationSeconds = 0.6f, SkeletonSignature = skel.Signature, LoopDefault = false },
            },
        };
        ctrlWs.AddOrReplaceLibrary(lib);
        ctrlWs.GenerateFullV1LocomotionTemplate("ctrl_0297", skel.Signature, lib.Clips[0], lib.Clips[1], lib.Clips[2], lib.Clips[3], "Hips", "RightHand");
        AnimLivePosePreview? pip = ctrlWs.EvaluateLivePosePreview();
        Check(pip is not null && pip.JointPositions.Count == 2 && pip.JointParents.Count == 2 && pip.SocketPoses.Count >= 1,
            "anim-0297: EvaluateLivePosePreview returns FK joints, parents, and socket poses");

        // Standalone CLI parsing for --anim, --anim-tab, --anim-smoke.
        Atlantis.Editor.Program.ParsedArgs parsedAnim = Atlantis.Editor.Program.ParseArgs(new[] { "--anim", "--anim-tab", "controller" });
        Check(parsedAnim.Error is null && parsedAnim.AnimMode && !parsedAnim.AnimSmoke &&
              parsedAnim.AnimInitialTab == AnimationWorkspaceTab.Controller,
            "anim-0297: ParseArgs handles --anim --anim-tab controller");

        Atlantis.Editor.Program.ParsedArgs parsedSmoke = Atlantis.Editor.Program.ParseArgs(new[] { "--anim-smoke" });
        Check(parsedSmoke.Error is null && parsedSmoke.AnimMode && parsedSmoke.AnimSmoke,
            "anim-0297: ParseArgs handles --anim-smoke");

        AnimationProjectIndexAndClipSaveChecks();
    }

    // Spec 0300 (V1.1 Batch 1): reopen-second, discover-cooked, .clipmeta/.animclip local verify parity,
    // Clip Apply->Controller sync, SaveOrSaveAs cancel/external-edit guard, and multi-tab dirty tracking.
    private static void AnimationProjectIndexAndClipSaveChecks()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_editor_0300_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            const string srcGuid = "55000001-0000-4000-8000-000000000300";
            var lib = new AnimationLibraryDocument { SourceGuid = srcGuid };
            foreach (string name in new[] { "Idle", "Walk", "Run" })
                lib.Clips.Add(new AnimationLibraryClipDoc { ClipId = "clip_" + name, Name = name, DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" });
            AnimClipEventDoc MakeStep() => new() { Id = "ev_step", Name = "Step", TimeSeconds = 0.25f, TrackName = "footsteps", EventId = 42 };

            // 1. reopen-second + Apply vs SaveOrSaveAs cancel + DiskModifiedExternally + multi-tab dirty tracking.
            string projDir = Path.Combine(tmp, "edit_proj");
            Directory.CreateDirectory(projDir);
            File.WriteAllText(Path.Combine(projDir, "hero.animlib.json"), lib.Serialize());

            var ws = new AnimationEditorWorkspaceModel();
            ws.LoadProjectAssets(projDir);
            Check(ws.HasAnyUnsavedChanges, "anim-0300: new unsaved clip draft marks workspace dirty");

            // Cancel Save-As leaves draft dirty and surfaces IoError.
            AnimSaveResult cancelSave = ws.SaveOrSaveAs(() => null);
            Check(!cancelSave.Ok && ws.HasUnsavedChanges && ws.LastSaveResult is { Ok: false },
                "anim-0300: cancelled Clip Save-As preserves dirty state and records LastSaveResult");

            string idlePath = Path.Combine(projDir, "idle.clipmeta.json");
            Check(ws.SaveOrSaveAs(() => idlePath).Ok && !ws.HasUnsavedChanges,
                "anim-0300: SaveOrSaveAs writes .clipmeta.json and clears dirty");

            // Apply pushes event to in-session Controller preview without writing disk!
            using var ctrlWs = new AnimationControllerWorkspaceModel();
            ctrlWs.AddOrReplaceLibrary(lib);
            ctrlWs.GenerateLocomotionTemplate("hero_299", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
            ws.ClipApplied += applied => ctrlWs.AddOrReplaceClipMetadata(applied);

            Check(ws.AddEvent(MakeStep()).Ok, "anim-0300: add footstep event in memory");
            Check(ws.TryApplyPublish(out _) && ws.HasUnsavedChanges, "anim-0300: Clip Apply updates LastGood while keeping draft dirty");
            Check(AnimationClipMetadataDocument.Deserialize(File.ReadAllText(idlePath)).Events.Count == 0,
                "anim-0300: Clip Apply does not silently overwrite disk");
            var script = new AnimationInputScript { ScriptId = "footstep", FixedDeltaSeconds = 0.05f, TickCount = 12UL };
            AnimVerificationReport? appliedRep = ctrlWs.RunLocalVerification(script);
            Check(appliedRep is not null && appliedRep.RecordedTicks.Sum(static t => t.FiredEventCount) == 1,
                "anim-0300: ClipApplied syncs applied event into in-session Controller local verification");
            ctrlWs.ExitPlaytestObservation();

            // External disk modification guard on Clip Save.
            File.WriteAllText(idlePath, File.ReadAllText(idlePath) + " ");
            AnimSaveResult extConflict = ws.Save();
            Check(!extConflict.Ok && extConflict.Diagnostics.Any(static d => d.Code == AnimErrorCode.DiskModifiedExternally),
                "anim-0300: external disk modification blocks Clip Save with DiskModifiedExternally");
            Check(ws.Save(forceOverwrite: true).Ok && !ws.HasUnsavedChanges,
                "anim-0300: forceOverwrite saves Clip event cleanly to disk");

            // Save second clip (Walk) with 1 event, reopen in fresh workspace, select Walk via OpenFromLibraryClip!
            var walkMeta = new AnimationClipMetadataDocument
            {
                SourceGuid = srcGuid, DocumentId = "clip_Walk.clipmeta", ClipId = "clip_Walk",
                ClipName = "Walk", SourceDurationSeconds = 1.0f, Events = { MakeStep() },
            };
            File.WriteAllText(Path.Combine(projDir, "walk.clipmeta.json"), walkMeta.Serialize());

            var reopened = new AnimationEditorWorkspaceModel();
            reopened.LoadProjectAssets(projDir);
            AnimationClipMetadataDocument walkLoaded = reopened.OpenFromLibraryClip(lib, lib.Clips[1]);
            Check(walkLoaded.Events.Count == 1 && walkLoaded.Events[0].EventId == 42,
                "anim-0300 reopen-second: selecting second library clip restores saved disk events");

            // Multi-tab dirty tracking detects dirty background tab when switching active tab.
            Check(reopened.AddEvent(new AnimClipEventDoc { Id = "ev_2", Name = "Step2", TimeSeconds = 0.6f, TrackName = "footsteps", EventId = 43 }).Ok,
                "anim-0300: edit Walk tab makes Walk dirty");
            _ = reopened.OpenFromLibraryClip(lib, lib.Clips[0]); // switch active back to clean Idle
            Check(!reopened.HasUnsavedChanges && reopened.HasAnyUnsavedChanges && reopened.GetDirtyTabs().Count == 1 &&
                  reopened.GetDirtyTabs()[0].ClipId == "clip_Walk",
                "anim-0300: HasAnyUnsavedChanges & GetDirtyTabs detect dirty background clip tabs");

            // 2. discover-cooked: atlantis.project.json cookedDir (.atlantis/cooked) discovered by both Clip & Controller models.
            string cookedProj = Path.Combine(tmp, "cooked_proj");
            Directory.CreateDirectory(cookedProj);
            File.WriteAllText(Path.Combine(cookedProj, "atlantis.project.json"), "{\"cookedDir\":\".atlantis/cooked\"}");
            string importDir = Path.Combine(cookedProj, ".atlantis", "cooked", "imports", "hero", "import");
            Directory.CreateDirectory(importDir);
            File.WriteAllText(Path.Combine(importDir, "hero.animlib.json"), lib.Serialize());

            var cookedClipWs = new AnimationEditorWorkspaceModel();
            int discoveredClips = cookedClipWs.LoadProjectAssets(cookedProj);
            Check(discoveredClips == 3, "anim-0300 discover-cooked: Clip workspace discovers 3 clips under declared cookedDir");

            using var cookedCtrlWs = new AnimationControllerWorkspaceModel();
            cookedCtrlWs.LoadProjectDirectory(cookedProj);
            Check(cookedCtrlWs.Libraries.Count == 1 && cookedCtrlWs.Libraries[0].Clips.Count == 3,
                "anim-0300 discover-cooked: Controller workspace discovers library under declared cookedDir");

            // 3. event-animclip: Controller workspace local verification also loads legacy .animclip.json cleanly.
            string legacyDir = Path.Combine(tmp, "legacy_animclip");
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "hero.animlib.json"), lib.Serialize());
            File.WriteAllText(Path.Combine(legacyDir, "hero.animcontroller.json"), ctrlWs.Document!.Serialize());
            File.WriteAllText(Path.Combine(legacyDir, "idle.animclip.json"), File.ReadAllText(idlePath));

            using var legacyCtrlWs = new AnimationControllerWorkspaceModel();
            legacyCtrlWs.LoadProjectDirectory(legacyDir);
            AnimVerificationReport? legacyRep = legacyCtrlWs.RunLocalVerification(script);
            Check(legacyRep is not null && legacyRep.RecordedTicks.Sum(static t => t.FiredEventCount) == 1,
                "anim-0300 event-animclip: Controller local verification fires saved event from legacy .animclip.json");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }

        AnimationV11Batch3DebugProvenanceChecks();
    }

    // Spec 0305 R4 (V1.1 Batch 3): matched vs DocumentMismatch / VersionMismatch / DependencyMismatch report import.
    private static void AnimationV11Batch3DebugProvenanceChecks()
    {
        const string srcGuid = "55000001-0000-4000-8000-000000000305";
        var lib = new AnimationLibraryDocument { SourceGuid = srcGuid };
        lib.Skeleton.Signature = "humanoid_v1";
        lib.Skeleton.Bones.Add(new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1 });
        foreach (string name in new[] { "Idle", "Walk", "Run" })
        {
            lib.Clips.Add(new AnimationLibraryClipDoc
            {
                ClipId = "clip_" + name, Name = name, DurationSeconds = 1.0f,
                SkeletonSignature = "humanoid_v1", ChannelCount = 1u, TargetKind = "skinned",
            });
        }
        var clipMeta = new AnimationClipMetadataDocument
        {
            SourceGuid = srcGuid, DocumentId = "clip_Idle.clipmeta", ClipId = "clip_Idle",
            ClipName = "Idle", SourceDurationSeconds = 1.0f,
            Events = { new AnimClipEventDoc { Id = "ev_1", Name = "Step", TimeSeconds = 0.25f, TrackName = "footsteps", EventId = 7 } },
        };

        using var ws = new AnimationControllerWorkspaceModel();
        ws.AddOrReplaceLibrary(lib);
        ws.AddOrReplaceClipMetadata(clipMeta);
        ws.GenerateLocomotionTemplate("ctrl_b3_hero", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        ws.SelectState("st_run");

        var failScript = new AnimationInputScript
        {
            ScriptId = "b3_editor_fail", FixedDeltaSeconds = 0.05f, TickCount = 8UL,
            InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 0.01f },
        };
        AnimVerificationReport report = AnimationBatchVerifier.Run(
            new[] { ws.Document! }, ws.Libraries, failScript, clipMetadata: new[] { clipMeta },
            options: new AnimBatchVerifyOptions(ExpectedFinalState: "Run"));
        Check(!report.Ok && report.JumpTargets.Count > 0 && !string.IsNullOrEmpty(report.Characters[0].ControllerSemanticHash) &&
              !string.IsNullOrEmpty(report.Characters[0].DependencyDigest),
            "anim-0305: report includes ControllerSemanticHash and DependencyDigest provenance");

        // 1. Exact match -> auto-jumps to failing state st_idle without historical fallback.
        Check(ws.ImportVerificationReport(report), "anim-0305: matched report import enters PlaytestObserve");
        Check(ws.ReportMatchStatus == AnimDebugReportMatchStatus.Matched && !ws.IsHistoricalReadOnlyReport &&
              ws.ObservedDocument is not null && ws.SelectedStateId == "st_idle" && ws.LastJumpTarget is not null,
            "anim-0305: matched report binds ObservedDocument and jumps to failing state");
        ws.ExitPlaytestObservation();
        Check(ws.SelectedStateId == "st_run", "anim-0305: exit restores prior state selection");

        // 2. VersionMismatch -> edit controller semantics, re-import stale report -> historical read-only without mis-highlighting!
        Check(ws.SetStateField("st_idle", "speed", "1.5").Ok, "anim-0305: mutate open controller semantics");
        ws.SelectState("st_run");
        Check(ws.ImportVerificationReport(report), "anim-0305: stale report still opens in PlaytestObserve");
        Check(ws.ReportMatchStatus == AnimDebugReportMatchStatus.VersionMismatch &&
              ws.IsHistoricalReadOnlyReport &&
              ws.ObservedDocument is null &&
              !string.IsNullOrEmpty(ws.ReportMismatchSummary) &&
              ws.SelectedStateId == "st_run" &&
              ws.LastJumpTarget is null,
            "anim-0305: VersionMismatch opens read-only historical view and refuses to mis-highlight live graph");
        Check(!ws.JumpToReportTarget(report.JumpTargets[0]), "anim-0305: JumpToReportTarget blocked on historical mismatched report");
        _ = ws.ScrubPlaytestTick(2);
        Check(ws.PlaytestCursorIndex == 2 && ws.SelectedStateId == "st_run",
            "anim-0305: scrubbing historical report moves tick cursor without altering live graph selection");
        ws.ExitPlaytestObservation();

        // 3. DependencyMismatch -> matching controller semantics, changed clip metadata -> historical read-only!
        Check(ws.SetStateField("st_idle", "speed", "1.0").Ok, "anim-0305: restore controller speed to original semantics");
        AnimationClipMetadataDocument changedMeta = clipMeta.Clone();
        changedMeta.Events.Add(new AnimClipEventDoc { Id = "ev_2", Name = "Step2", TimeSeconds = 0.75f, TrackName = "footsteps", EventId = 8 });
        ws.AddOrReplaceClipMetadata(changedMeta);
        ws.SelectState("st_run");
        Check(ws.ImportVerificationReport(report), "anim-0305: dependency-mismatched report enters PlaytestObserve");
        Check(ws.ReportMatchStatus == AnimDebugReportMatchStatus.DependencyMismatch &&
              ws.IsHistoricalReadOnlyReport && ws.SelectedStateId == "st_run",
            "anim-0305: DependencyMismatch opens historical read-only mode without mis-highlighting live graph");
        ws.ExitPlaytestObservation();

        // 4. DocumentMismatch -> different open controller document -> historical read-only!
        ws.GenerateLocomotionTemplate("ctrl_b3_boss", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        ws.SelectState("st_walk");
        Check(ws.ImportVerificationReport(report), "anim-0305: different-document report enters PlaytestObserve");
        Check(ws.ReportMatchStatus == AnimDebugReportMatchStatus.DocumentMismatch &&
              ws.IsHistoricalReadOnlyReport && ws.SelectedStateId == "st_walk",
            "anim-0305: DocumentMismatch opens historical read-only mode without mis-highlighting live graph");
        ws.ExitPlaytestObservation();

        // 5. RunLocalVerification honors configurable tickCount and populates provenance cleanly.
        AnimVerificationReport? localRep = ws.RunLocalVerification(tickCount: 12UL);
        Check(localRep is not null && localRep.Ok && localRep.RecordedTicks.Count == 12 &&
              ws.ReportMatchStatus == AnimDebugReportMatchStatus.Matched && !ws.IsHistoricalReadOnlyReport,
            "anim-0305: RunLocalVerification honors tickCount override and matches provenance");
        ws.ExitPlaytestObservation();

        AnimationV11Batch4CoAuthoringAndPreviewSourceChecks();
    }

    // Spec 0308 / ADR 0342 (V1.1 Batch 4): end-to-end Human-Agent co-authoring acceptance script,
    // staged review conflict handling, Studio editing parity, and explicit AnimPreviewSourceKind separation.
    private static void AnimationV11Batch4CoAuthoringAndPreviewSourceChecks()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_editor_0308_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var utf8 = new System.Text.UTF8Encoding(false);

            // 1. CLI --anim-demo parsing and explicit AnimPreviewSourceKind separation (zero silent showcase fallback).
            Atlantis.Editor.Program.ParsedArgs parsedDemo = Atlantis.Editor.Program.ParseArgs(new[] { "--anim-demo" });
            Check(parsedDemo.Error is null && parsedDemo.AnimMode && parsedDemo.AnimDemo,
                "anim-0308: ParseArgs handles --anim-demo");

            string emptyRealDir = Path.Combine(tmp, "empty_real");
            Directory.CreateDirectory(emptyRealDir);
            var emptyClipWs = new AnimationEditorWorkspaceModel();
            using var emptyCtrlWs = new AnimationControllerWorkspaceModel();
            Atlantis.Editor.AnimEditorApplication.ConfigureWorkspaces(
                emptyClipWs, emptyCtrlWs, emptyRealDir, AnimationWorkspaceTab.Clip, explicitDemo: false);
            Check(emptyClipWs.PreviewSourceKind == AnimPreviewSourceKind.None &&
                  emptyCtrlWs.PreviewSourceKind == AnimPreviewSourceKind.None &&
                  emptyClipWs.PoseEvaluator is null &&
                  emptyClipWs.MissingAssetPrompts.Count > 0 &&
                  emptyCtrlWs.MissingAssetPrompts.Count > 0,
                "anim-0308: opening empty real project never falls back to DemoShowcase and surfaces missing-asset prompts");

            var demoClipWs = new AnimationEditorWorkspaceModel();
            using var demoCtrlWs = new AnimationControllerWorkspaceModel();
            Atlantis.Editor.AnimEditorApplication.ConfigureWorkspaces(
                demoClipWs, demoCtrlWs, path: null, AnimationWorkspaceTab.Controller, explicitDemo: true);
            Check(demoClipWs.PreviewSourceKind == AnimPreviewSourceKind.DemoShowcase &&
                  demoCtrlWs.PreviewSourceKind == AnimPreviewSourceKind.DemoShowcase &&
                  demoClipWs.PoseEvaluator is not null,
                "anim-0308: explicitDemo mode explicitly reports DemoShowcase preview source");

            // 2. Full Human-Agent end-to-end co-authoring acceptance script on a real project directory.
            string projDir = Path.Combine(tmp, "coauthor_proj");
            Directory.CreateDirectory(projDir);
            var skel = AnimationLibraryDocument.BuildSkeletonDescriptor("hero", new[]
            {
                new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0.0f, 1.0f, 0.0f } },
                new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0.0f, 0.3f, 0.0f } },
                new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 1, BindTranslation = new[] { 0.4f, 0.1f, 0.0f } },
            });
            var lib = new AnimationLibraryDocument
            {
                SourceGuid = "55000001-0000-4000-8000-000000000308",
                Skeleton = skel,
                Clips =
                {
                    new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = skel.Signature, LoopDefault = true },
                    new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = skel.Signature, LoopDefault = true },
                    new AnimationLibraryClipDoc { ClipId = "clip_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = skel.Signature, LoopDefault = true },
                },
            };
            AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate(
                "ctrl_coauthor", skel.Signature, lib.Clips[0], lib.Clips[1], lib.Clips[2]);
            ctrl.Sockets.Add(new AnimBoneSocketDoc
            {
                Id = "sock_hand", Name = "RightHandSocket", BoneName = "RightHand",
                LocalPosition = new[] { 0.0f, 0.0f, 0.05f }, LocalRotationXyzw = new[] { 0f, 0f, 0f, 1f }, LocalScale = new[] { 1f, 1f, 1f },
            });
            var walkMeta = new AnimationClipMetadataDocument
            {
                SourceGuid = lib.SourceGuid,
                DocumentId = "clip_walk.clipmeta",
                ClipId = "clip_walk",
                ClipName = "Walk",
                SourceDurationSeconds = 0.8f,
                Events = { new AnimClipEventDoc { Id = "ev_step", Name = "FootL", TrackName = "footsteps", TimeSeconds = 0.2f, EventId = 11 } },
            };
            var binding = new AnimatorBindingDocument
            {
                BindingId = "hero_bind",
                EntityGuid = "11111111-2222-4333-8444-555555550308",
                ControllerId = "ctrl_coauthor",
                SkeletonSignature = skel.Signature,
            };
            File.WriteAllText(Path.Combine(projDir, "hero.animlib.json"), lib.Serialize(), utf8);
            File.WriteAllText(Path.Combine(projDir, "ctrl_coauthor.animcontroller.json"), ctrl.Serialize(), utf8);
            File.WriteAllText(Path.Combine(projDir, "walk.clipmeta.json"), walkMeta.Serialize(), utf8);
            File.WriteAllText(Path.Combine(projDir, "hero.animbinding.json"), binding.Serialize(), utf8);

            var clipWs = new AnimationEditorWorkspaceModel();
            using var ctrlWs = new AnimationControllerWorkspaceModel(
                new AnimSessionPolicy { Mode = AnimPolicyMode.ProposeOnly, AllowAiDiskSave = false, AllowAiUndoHumanCommits = false });
            Atlantis.Editor.AnimEditorApplication.ConfigureWorkspaces(
                clipWs, ctrlWs, projDir, AnimationWorkspaceTab.Controller, explicitDemo: false);

            Check(clipWs.PreviewSourceKind == AnimPreviewSourceKind.BindPose &&
                  ctrlWs.PreviewSourceKind == AnimPreviewSourceKind.BindPose &&
                  ctrlWs.Bindings.Count == 1 && ctrlWs.ActiveBindingId == "hero_bind",
                "anim-0308: real project without .aanim shows explicit BindPose preview source and loads binding");

            // Studio helpers: create BoneMask, paint weight, create Socket, edit Binding.
            Check(ctrlWs.CreateBoneMask("UpperBody", "Spine").Ok && ctrlWs.Document!.BoneMasks.Count == 1,
                "anim-0308: CreateBoneMask commits cleanly");
            Check(ctrlWs.SetBoneMaskWeight(ctrlWs.Document!.BoneMasks[0].Id, "RightHand", 0.75f).Ok,
                "anim-0308: SetBoneMaskWeight paints bone override");
            Check(ctrlWs.CreateSocket("LeftProp", "Hips", new[] { 0.1f, 0.2f, 0.3f }).Ok && ctrlWs.Document!.Sockets.Count == 2,
                "anim-0308: CreateSocket commits cleanly");
            Check(ctrlWs.SelectBinding("hero_bind") && ctrlWs.SetBindingController("hero_bind", "ctrl_coauthor").Ok,
                "anim-0308: SelectBinding & SetBindingController commit through AssetSession");

            // Human locks footsteps track on Walk clip metadata and applies to Controller workspace.
            Check(clipWs.SetTrackLocked("footsteps", true).Ok && clipWs.TryApplyPublish(out _),
                "anim-0308: Human locks footsteps track and applies to controller session");

            // Start loopback server sharing both ClipSession and AssetSession.
            string sessionFile = Path.Combine(tmp, "studio-session.json");
            AnimationAuthoringServer srv = ctrlWs.StartLoopbackServer(projDir, sessionFile, clipSession: clipWs.Session);
            using var agent = new AnimationAuthoringClient(srv.Discovery);
            string AgentCall(string method, string paramsJson) => agent.CallRaw(method, w =>
            {
                using JsonDocument pd = JsonDocument.Parse(paramsJson);
                foreach (JsonProperty prop in pd.RootElement.EnumerateObject()) prop.WriteTo(w);
            });

            // Agent inspects workspace and proposes Walk->Run threshold 3.0 -> 2.8 via anim.compare(stageForReview=true).
            using (JsonDocument desc = JsonDocument.Parse(AgentCall("anim.describe", "{}")))
            {
                Check(desc.RootElement.GetProperty("ok").GetBoolean() &&
                      desc.RootElement.GetProperty("libraries")[0].GetProperty("clips").GetArrayLength() == 3 &&
                      desc.RootElement.GetProperty("clipMetadata").GetArrayLength() == 1 &&
                      desc.RootElement.GetProperty("bindings").GetArrayLength() == 1,
                    "anim-0308: Agent anim.describe discovers clips, clipMetadata, and bindings from Studio");
            }

            var rampScript = new AnimationInputScript
            {
                ScriptId = "coauthor_ramp",
                FixedDeltaSeconds = 0.05f,
                TickCount = 20UL,
                InitialBools = { ["Grounded"] = true },
                InitialFloats = { ["Speed"] = 1.5f },
                Events =
                {
                    new AnimInputEvent { Tick = 5UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 2.9f },
                    new AnimInputEvent { Tick = 14UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 3.5f },
                },
            };
            string stageReq = $$$"""
                {
                  "document": "ctrl_coauthor",
                  "actor": "Ai",
                  "stageForReview": true,
                  "summary": "Tune Walk->Run threshold 3.0 -> 2.8",
                  "operations": [
                    {
                      "kind": "setTransitionField",
                      "targetId": "tr_walk_run",
                      "field": "conditions",
                      "value": "[{\"paramId\":\"p_speed\",\"op\":\"GreaterOrEqual\",\"thresholdFloat\":2.8}]"
                    }
                  ],
                  "script": {{{rampScript.Serialize()}}}
                }
                """;
            using (JsonDocument cmp = JsonDocument.Parse(AgentCall("anim.compare", stageReq)))
            {
                Check(cmp.RootElement.GetProperty("ok").GetBoolean() && cmp.RootElement.GetProperty("stagedForReview").GetBoolean(),
                    "anim-0308: Agent stages Walk->Run proposal under ProposeOnly");
            }

            Check(ctrlWs.StagedProposal is not null && !ctrlWs.StagedProposal.IsStale &&
                  ctrlWs.StagedProposal.CompareReport is not null &&
                  ctrlWs.StagedProposal.CompareReport.StateFirstEntryDiffs.Any(static d => d.StateName == "Run" && d.DeltaTicks < 0L) &&
                  ctrlWs.StagedProposal.CompareReport.DuplicateEventTicksB.Count == 0,
                "anim-0308: Studio StagedProposal surfaces earlier Run entry and zero duplicate footsteps");

            // Agent disk save is denied under AllowAiDiskSave=false.
            using (JsonDocument saveDeny = JsonDocument.Parse(AgentCall("anim.save", """{"document":"ctrl_coauthor","actor":"Ai"}""")))
            {
                Check(!saveDeny.RootElement.GetProperty("ok").GetBoolean() &&
                      saveDeny.RootElement.GetProperty("error").GetString() == "ScopeDenied",
                    "anim-0308: Agent disk save denied by policy");
            }

            // Human accepts staged proposal -> Walk->Run threshold becomes 2.8 with Actor=Ai recorded for selective undo.
            AnimCommitResult accepted = ctrlWs.AcceptStagedProposal();
            Check(accepted.Ok && ctrlWs.StagedProposal is null && ctrlWs.LastAiCommitRevision == accepted.Revision &&
                  MathF.Abs(ctrlWs.Document!.Transitions.Single(static t => t.Id == "tr_walk_run").Conditions[0].ThresholdFloat - 2.8f) < 1e-4f,
                "anim-0308: Human accepts staged proposal under ProposeOnly and records LastAiCommitRevision");

            // Even under ScopedAutoApply, Agent cannot mutate Human-locked footsteps track on Walk clip metadata.
            ctrlWs.Session.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply, AllowAiDiskSave = false, AllowAiUndoHumanCommits = false };
            using (JsonDocument clipLockRes = JsonDocument.Parse(AgentCall("anim.commit",
                $$$"""{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":{{{clipWs.Revision}}},"requestId":"ai-foot-deny","actor":"Ai","operations":[{"kind":"addEvent","event":{"id":"ev_bad","name":"Bad","trackName":"footsteps","timeSeconds":0.4,"eventId":99}}]}""")))
            {
                Check(!clipLockRes.RootElement.GetProperty("ok").GetBoolean() &&
                      clipLockRes.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "TargetLocked",
                    "anim-0308: Agent blocked from mutating Human-locked footsteps track with TargetLocked");
            }

            // Human concurrently edits RightHandSocket LocalPosition, then selectively undoes ONLY the AI transaction!
            AnimBoneSocketDoc movedSocket = ctrlWs.Document!.Sockets.Single(static s => s.Id == "sock_hand").Clone();
            movedSocket.LocalPosition = new[] { 0.0f, 0.0f, 0.25f };
            Check(ctrlWs.SetSocket(movedSocket).Ok, "anim-0308: Human edits RightHandSocket concurrently");

            AnimCommitResult undoAi = ctrlWs.UndoAiTransaction();
            Check(undoAi.Ok &&
                  MathF.Abs(ctrlWs.Document!.Transitions.Single(static t => t.Id == "tr_walk_run").Conditions[0].ThresholdFloat - 3.0f) < 1e-4f &&
                  MathF.Abs(ctrlWs.Document!.Sockets.Single(static s => s.Id == "sock_hand").LocalPosition[2] - 0.25f) < 1e-4f &&
                  clipWs.Document!.Events.Count == 1 && clipWs.Document!.Locks.Any(static l => l.TrackName == "footsteps"),
                "anim-0308: UndoAiTransaction reverts AI threshold to 3.0 while preserving Human RightHandSocket edit and locked footsteps");

            // 3. Stale proposal conflict detection & rejection.
            using (JsonDocument cmp2 = JsonDocument.Parse(AgentCall("anim.compare", stageReq)))
                Check(cmp2.RootElement.GetProperty("stagedForReview").GetBoolean(), "anim-0308: second proposal staged");
            Check(ctrlWs.SetStateField("st_idle", "speed", "1.1").Ok, "anim-0308: Human advances controller revision");
            Check(ctrlWs.StagedProposal is { IsStale: true }, "anim-0308: advancing revision marks StagedProposal stale");
            AnimCommitResult staleAccept = ctrlWs.AcceptStagedProposal();
            Check(!staleAccept.Ok && staleAccept.Diagnostics.Any(static d => d.Code == AnimErrorCode.StaleRevision),
                "anim-0308: AcceptStagedProposal blocks stale proposal with StaleRevision");
            ctrlWs.RejectStagedProposal();
            Check(ctrlWs.StagedProposal is null, "anim-0308: RejectStagedProposal clears stale proposal");

            // 4. Human applies 2.8 threshold, saves atomically, reopens fresh workspace, and verifies CLI/Editor parity!
            Check(ctrlWs.SetTransitionConditions("tr_walk_run", new[] { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.GreaterOrEqual, ThresholdFloat = 2.8f } }).Ok,
                "anim-0308: SetTransitionConditions applies 2.8 threshold");
            Check(ctrlWs.Save().Ok && clipWs.Save().Ok, "anim-0308: Human atomic save succeeds for controller and clip metadata");

            using var reopenedCtrl = new AnimationControllerWorkspaceModel();
            reopenedCtrl.LoadProjectDirectory(projDir);
            AnimVerificationReport? studioRep = reopenedCtrl.RunLocalVerification(rampScript, expectedFinalState: "Run");
            AnimVerificationReport batchRep = AnimationBatchVerifier.RunOnDirectory(
                projDir, rampScript, new AnimBatchVerifyOptions(ExpectedFinalState: "Run", AllowUnmeasuredPose: true));
            Check(studioRep is not null && studioRep.Ok && batchRep.Ok &&
                  studioRep.RecordedTicks.Select(static t => t.ActiveStateName).SequenceEqual(batchRep.RecordedTicks.Select(static t => t.ActiveStateName)) &&
                  studioRep.RecordedTicks.Sum(static t => t.FiredEventCount) == batchRep.RecordedTicks.Sum(static t => t.FiredEventCount),
                "anim-0308: reopened Studio RunLocalVerification matches AnimationBatchVerifier.RunOnDirectory state and event trajectories");
            reopenedCtrl.ExitPlaytestObservation();

            // Spec 0311 R4: Studio Debug Animation Runtime Telemetry local fallback + live snapshot round-trip.
            AnimRuntimePerfSnapshot localTelemetry = reopenedCtrl.RuntimeTelemetry;
            Check(!localTelemetry.IsLiveRuntime && localTelemetry.ActiveRoots == 1u &&
                  localTelemetry.RegisteredSockets == (uint)reopenedCtrl.Document!.Sockets.Count,
                "anim-0311: RuntimeTelemetry reports local root and socket counts when detached");
            var liveSnap = new AnimRuntimePerfSnapshot(
                ActiveRoots: 64u, FramePoseEvaluations: 64u, FramePoseCacheHits: 64u,
                RegisteredSockets: 64u, ActiveSocketAttachments: 64u, SocketOrderRebuilds: 1u,
                SharedPaletteParts: 832u, PaletteCapacityBytes: 12288UL, SteadyAllocBytes: 0L, IsLiveRuntime: true);
            reopenedCtrl.UpdateRuntimeTelemetry(liveSnap);
            Check(reopenedCtrl.RuntimeTelemetry == liveSnap && reopenedCtrl.RuntimeTelemetry.IsLiveRuntime,
                "anim-0311: UpdateRuntimeTelemetry surfaces live runtime telemetry snapshot");

            // Spec 0315 R5: Studio Debug report failure localization jumps to offending state & tick on mismatch.
            AnimVerificationReport? failingRep = reopenedCtrl.RunLocalVerification(rampScript, expectedFinalState: "NonExistentState");
            Check(failingRep is not null && !failingRep.Ok && failingRep.JumpTargets.Count > 0,
                "anim-0315: Studio RunLocalVerification produces failing report with jump targets on state mismatch");
            if (failingRep is not null)
            {
                Check(reopenedCtrl.ActiveReport is { Ok: false } &&
                      reopenedCtrl.ReportJumpTargets.Count > 0 &&
                      reopenedCtrl.JumpToReportTarget(reopenedCtrl.ReportJumpTargets[0]),
                    "anim-0315: Studio Debug JumpToReportTarget navigates cleanly to failing report diagnostic");
                reopenedCtrl.ExitPlaytestObservation();
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }
}
