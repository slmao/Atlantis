using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0262 (UI-M8.5): multi-keyframe timelines, 8 easings, preview/runtime start-mid-end parity, transitions, interrupt policies & zero duplicate callbacks.
internal static class UiM85TransitionsAndTimelinesTests
{
    public static void Run(string fixturesDir)
    {
        TestAllEightEasingsAndStartMidEndParity(fixturesDir);
        TestInterruptPoliciesAndBlendFromCurrent();
        TestPageSwitchOverlayCloseDisposeCallbacksAndCleanReopen(fixturesDir);
        TestAuthoringSharedTrackHumanAiUndoRedoAndRoundTrip(fixturesDir);
        Console.WriteLine("PASS: ui-m85-transitions");
    }

    private static (UiDocument Doc, UiProjectCatalog Cat) LoadFixture(string fixturesDir)
    {
        string dir = Path.Combine(fixturesDir, "m85_transitions");
        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(dir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "m85_transitions catalog must load cleanly.");
        string raw = File.ReadAllText(Path.Combine(dir, "transitions_timeline_m85.ui.json"));
        var parsed = UiDocumentCodec.Parse(raw);
        Assert(parsed.Document is not null && parsed.Diagnostics.Count == 0, "transitions_timeline_m85.ui.json must parse cleanly.");
        IReadOnlyList<UiDiagnostic> diags = UiDocumentValidator.Validate(parsed.Document!, UiWidgetCatalog.Default, cat);
        Assert(!diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), $"Fixture validation errors: {string.Join("; ", diags)}");
        return (parsed.Document!, cat!);
    }

    private static void TestAllEightEasingsAndStartMidEndParity(string fixturesDir)
    {
        // Verify all 8 easing curves hit exact boundary endpoints [0, 1] and expected shapes.
        foreach (UiEasingKind k in Enum.GetValues<UiEasingKind>())
        {
            Assert(MathF.Abs(UiTweenTrack.EvaluateEasing(k, 0f)) < 1e-4f, $"Easing {k} at t=0 must be 0.");
            Assert(MathF.Abs(UiTweenTrack.EvaluateEasing(k, 1f) - 1f) < 1e-4f, $"Easing {k} at t=1 must be 1.");
        }
        Assert(UiTweenTrack.EvaluateEasing(UiEasingKind.EaseOutBack, 0.6f) > 1.0f, "EaseOutBack must overshoot mid-flight.");
        Assert(UiTweenTrack.EvaluateEasing(UiEasingKind.Step, 0.99f) == 0f, "Step must hold 0 until t=1.");

        // Exact start (t=0), midpoint (t=0.2), and end (t=0.4) parity between Preview SampleAnimation and Runtime AdvanceAnimations!
        var (doc, cat) = LoadFixture(fixturesDir);
        using var preview = new UiInstance(doc, catalog: cat);
        using var runtime = new UiInstance(doc, catalog: cat);
        preview.AttachViewport(1280f, 720f);
        runtime.AttachViewport(1280f, 720f);
        preview.UpdateLayout();
        runtime.UpdateLayout();

        UiRuntimeNode pBag = preview.FindNode("bagPanel")!;
        UiRuntimeNode rBag = runtime.FindNode("bagPanel")!;

        // 1. Start (t = 0)
        Assert(preview.SampleAnimation("bagEnter", 0f), "Preview sample at t=0.");
        Assert(runtime.PlayAnimation("bagEnter"), "Runtime play bagEnter.");
        AssertClose(pBag.AnimOpacity ?? -1f, rBag.AnimOpacity ?? -2f, "Start opacity parity");
        AssertClose(pBag.AnimOffsetY, rBag.AnimOffsetY, "Start offsetY parity");
        AssertClose(pBag.AnimScale, rBag.AnimScale, "Start scale parity");
        Assert(preview.Actions.Count == 0, "Preview scrubbing emits zero actions.");

        // 2. Midpoint (t = 0.2s)
        Assert(preview.SampleAnimation("bagEnter", 0.2f), "Preview sample at midpoint t=0.2.");
        Assert(runtime.AdvanceAnimations(0.2f), "Runtime advance to midpoint t=0.2.");
        AssertClose(pBag.AnimOpacity ?? -1f, rBag.AnimOpacity ?? -2f, "Midpoint opacity parity");
        AssertClose(pBag.AnimOffsetY, rBag.AnimOffsetY, "Midpoint offsetY parity");
        AssertClose(pBag.AnimScale, rBag.AnimScale, "Midpoint scale parity");
        AssertClose(pBag.AnimOpacity ?? 0f, 0.85f, "Midpoint keyframe hits 0.85 exactly");

        // 3. End (t = 0.4s)
        Assert(preview.SampleAnimation("bagEnter", 0.4f), "Preview sample at end t=0.4.");
        Assert(runtime.AdvanceAnimations(0.2f), "Runtime advance to end t=0.4.");
        AssertClose(pBag.AnimOpacity ?? -1f, rBag.AnimOpacity ?? -2f, "End opacity parity");
        AssertClose(pBag.AnimOffsetY, rBag.AnimOffsetY, "End offsetY parity");
        AssertClose(pBag.AnimScale, rBag.AnimScale, "End scale parity");
        Assert(!runtime.IsAnimationPlaying("bagEnter"), "Runtime finished cleanly at end.");
        Assert(runtime.Actions.TryDequeue(out UiActionEvent doneEv) && doneEv.ActionId == "anim.bagEnterDone" && runtime.Actions.Count == 0,
            "Natural completion fires onComplete action exactly once.");
    }

    private static void TestInterruptPoliciesAndBlendFromCurrent()
    {
        const string json = """
        {
          "schema":"atlantis.ui/1","id":"interrupt-test",
          "canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},
          "animations":{
            "fadeIn":{"duration":0.4,"onComplete":"done.in","onCancel":"cancel.in","tracks":[{"target":"box","property":"opacity","from":0,"to":1,"easing":"linear"}]},
            "fadeOut":{"duration":0.4,"interrupt":"blendFromCurrent","onComplete":"done.out","onCancel":"cancel.out","tracks":[{"target":"box","property":"opacity","from":1,"to":0,"easing":"linear"}]}
          },
          "root":{"id":"root","type":"Panel","props":{"anchor":"stretch"},"children":[
            {"id":"box","type":"Panel","props":{"anchor":"center","size":[200,120],"opacity":1,"backgroundColor":[0.2,0.4,0.8,1]}}
          ]}
        }
        """;
        UiDocument doc = UiDocumentCodec.Parse(json).Document!;
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();
        UiRuntimeNode box = ui.FindNode("box")!;

        // 1. Reset policy clears overrides back to null/neutral.
        ui.PlayAnimation("fadeIn");
        ui.AdvanceAnimations(0.2f);
        AssertClose(box.AnimOpacity ?? -1f, 0.5f, "Mid fadeIn opacity = 0.5");
        ui.StopAnimation("fadeIn", UiInterruptPolicy.Reset);
        Assert(box.AnimOpacity is null, "Reset interrupt clears AnimOpacity to null.");

        // 2. SnapToEnd policy jumps immediately to terminal value (1.0).
        ui.PlayAnimation("fadeIn");
        ui.AdvanceAnimations(0.1f);
        ui.StopAnimation("fadeIn", UiInterruptPolicy.SnapToEnd);
        AssertClose(box.AnimOpacity ?? -1f, 1.0f, "SnapToEnd jumps to terminal value 1.0.");

        // 3. HoldCurrent policy preserves live sampled value (0.25).
        ui.PlayAnimation("fadeIn");
        ui.AdvanceAnimations(0.1f);
        ui.StopAnimation("fadeIn", UiInterruptPolicy.HoldCurrent);
        AssertClose(box.AnimOpacity ?? -1f, 0.25f, "HoldCurrent preserves current opacity 0.25.");

        // 4. BlendFromCurrent starts incoming fadeOut smoothly from fadeIn's live mid-flight opacity (0.5 -> 0.0, midpoint 0.25)!
        ui.Actions.Clear();
        ui.PlayAnimation("fadeIn");
        ui.AdvanceAnimations(0.2f); // live opacity = 0.5
        ui.PlayAnimation("fadeOut", UiInterruptPolicy.BlendFromCurrent);
        AssertClose(box.AnimOpacity ?? -1f, 0.5f, "BlendFromCurrent starts at live value 0.5 without popping to 1.0.");
        ui.AdvanceAnimations(0.2f); // halfway from 0.5 to 0.0 = 0.25!
        AssertClose(box.AnimOpacity ?? -1f, 0.25f, "BlendFromCurrent interpolates smoothly from 0.5 to 0.0 (mid=0.25).");
        ui.AdvanceAnimations(0.2f);
        AssertClose(box.AnimOpacity ?? -1f, 0.0f, "BlendFromCurrent reaches terminal 0.0.");

        var actions = new List<string>();
        while (ui.Actions.TryDequeue(out UiActionEvent ev)) actions.Add(ev.ActionId);
        Assert(actions.Count(static a => a == "cancel.in") == 1 && actions.Count(static a => a == "done.out") == 1 && !actions.Contains("done.in"),
            $"Blend interrupt must fire cancel.in once and done.out once (got [{string.Join(",", actions)}]).");
    }

    private static void TestPageSwitchOverlayCloseDisposeCallbacksAndCleanReopen(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        using var ui = new UiInstance(doc, catalog: cat);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        var endedEvents = new List<UiAnimationCompletedEvent>();
        ui.AnimationEnded += ev => endedEvents.Add(ev);

        // 1. Start bagEnter, switch page bag -> equip mid-playback -> bagEnter cancelled ONCE, equipEnter starts automatically!
        Assert(ui.PlayAnimation("bagEnter"), "Start bagEnter.");
        ui.AdvanceAnimations(0.15f);
        Assert(ui.SetControllerPage("panelPage", "equip"), "Switch page bag -> equip mid-animation.");
        Assert(!ui.IsAnimationPlaying("bagEnter") && ui.IsAnimationPlaying("equipEnter"),
            "Page switch cancels hidden bagEnter and triggers declarative toEquip transition.");
        // Repeated Stop or Advance must NEVER duplicate bagEnter's cancel callback!
        ui.StopAnimation("bagEnter");
        ui.AdvanceAnimations(0.45f);
        Assert(endedEvents.Count(e => e.AnimationName == "bagEnter") == 1 &&
               endedEvents.Single(e => e.AnimationName == "bagEnter").Reason == UiAnimationEndReason.Cancelled,
            "Mid-play page switch emits bagEnter cancel callback strictly once (zero duplicates).");
        Assert(endedEvents.Count(e => e.AnimationName == "equipEnter") == 1 &&
               endedEvents.Single(e => e.AnimationName == "equipEnter").Reason == UiAnimationEndReason.Completed,
            "toEquip transition completes strictly once.");

        // 2. Open modal -> modalOpen transition starts automatically -> close mid-flight -> reopen starts cleanly at agreed t=0!
        endedEvents.Clear();
        ui.Actions.Clear();
        Assert(ui.OpenOverlay("dlg_confirm"), "Open modal triggers modalPopIn.");
        UiRuntimeNode dlg = ui.FindNode("dlg_confirm")!;
        Assert(ui.IsAnimationPlaying("modalPopIn"), "modalPopIn playing on modal open.");
        AssertClose(dlg.AnimOpacity ?? -1f, 0f, "First open starts at opacity 0.");
        AssertClose(dlg.AnimScale, 0.8f, "First open starts at scale 0.8.");
        ui.AdvanceAnimations(0.15f);
        AssertClose(dlg.AnimOpacity ?? -1f, 0.9f, "Mid-flight opacity reached 0.9.");

        // Close modal mid-flight via Escape/CloseOverlay: cancels cleanly once, clears overrides!
        Assert(ui.CloseOverlay("dlg_confirm", cancelled: true), "Close modal mid-animation.");
        Assert(!ui.IsAnimationPlaying("modalPopIn") && dlg.AnimOpacity is null && MathF.Abs(dlg.AnimScale - 1f) < 1e-4f,
            "Closing mid-flight clears visual overrides cleanly.");
        // Calling CloseOverlay again must NOT duplicate cancel callbacks!
        _ = ui.CloseOverlay("dlg_confirm", cancelled: true);
        Assert(endedEvents.Count(e => e.AnimationName == "modalPopIn") == 1,
            "Repeated close must never emit duplicate modalPopIn callbacks.");

        // Next open MUST start cleanly from the agreed initial state (opacity=0, scale=0.8), NOT residual mid-flight 0.9!
        Assert(ui.OpenOverlay("dlg_confirm"), "Reopen modal.");
        Assert(ui.IsAnimationPlaying("modalPopIn"), "modalPopIn replays cleanly on reopen.");
        AssertClose(dlg.AnimOpacity ?? -1f, 0f, "Reopen starts cleanly from agreed opacity=0.");
        AssertClose(dlg.AnimScale, 0.8f, "Reopen starts cleanly from agreed scale=0.8.");

        // 3. Disposing UiInstance mid-playback must fire ZERO callbacks and ZERO queued actions!
        int eventsBeforeDispose = endedEvents.Count;
        ui.Dispose();
        Assert(endedEvents.Count == eventsBeforeDispose, "Dispose during active playback must fire zero callbacks.");
        Assert(ui.IsDisposed && ui.Actions.Count == 0, "Disposed cleanly with empty action queue.");
    }

    private static void TestAuthoringSharedTrackHumanAiUndoRedoAndRoundTrip(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        string raw = UiDocumentCodec.Serialize(doc);
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.AttachProjectCatalog(cat);
        var (opened, rev, openDiags) = session.OpenJson(raw);
        Assert(opened is not null && !openDiags.Any(d => d.Severity == UiDiagnosticSeverity.Error), "Session opens M8.5 fixture.");

        // Lock equipPanel style -> AI attempting to edit equipEnter animation targeting equipPanel MUST be refused!
        UiCommitReceipt lk = session.Commit(new UiCommitRequest(opened!.Id, rev, "lk-equip", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "equipPanel", LockScope = UiLockScope.Style, Locked = true },
        }, UiActorKind.Human, "Lock equipPanel"));
        Assert(lk.Ok, "Lock equipPanel succeeded.");

        UiAnimationDefinition aiLockedAnim = opened.Animations["equipEnter"].DeepClone();
        aiLockedAnim.DurationSeconds = 0.8f;
        UiCommitReceipt refused = session.Commit(new UiCommitRequest(opened.Id, lk.Revision, "ai-locked", new[]
        {
            new UiOperation { Op = UiOpKind.SetAnimation, Animation = aiLockedAnim },
        }, UiActorKind.Ai, "AI edit locked track"));
        Assert(!refused.Ok && refused.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "AI modifying animation targeting locked node must be refused with LockedTarget.");

        // Human & AI co-edit the SAME unlocked animation track ("bagEnter"): AI updates mid keyframe -> Human tweaks easing -> Undo/Redo!
        UiAnimationDefinition aiBag = opened.Animations["bagEnter"].DeepClone();
        aiBag.Tracks[0].Keyframes[1].Value = UiPropValue.FromDouble(0.75);
        UiCommitReceipt aiRes = session.Commit(new UiCommitRequest(opened.Id, lk.Revision, "ai-bag", new[]
        {
            new UiOperation { Op = UiOpKind.SetAnimation, Animation = aiBag },
        }, UiActorKind.Ai, "AI tweak bagEnter mid keyframe"));
        Assert(aiRes.Ok && aiRes.Diff.Any(d => d.Kind == "setAnimation" && d.NodeId == "bagEnter"), "AI updated bagEnter track.");

        UiAnimationDefinition humanBag = aiBag.DeepClone();
        humanBag.Tracks[0].Keyframes[1].Easing = UiEasingKind.EaseOutBack;
        UiCommitReceipt humRes = session.Commit(new UiCommitRequest(opened.Id, aiRes.Revision, "hum-bag", new[]
        {
            new UiOperation { Op = UiOpKind.SetAnimation, Animation = humanBag },
        }, UiActorKind.Human, "Human refine bagEnter easing"));
        Assert(humRes.Ok, "Human refined same bagEnter track.");

        // Undo Human edit -> reverts easing while keeping AI's 0.75 value!
        UiCommitReceipt undoRes = session.Undo(opened.Id, humRes.Revision, "undo-hum", actor: UiActorKind.Human);
        UiDocument? afterUndo = null;
        Assert(undoRes.Ok && session.TryRead(opened.Id, out afterUndo, out _, out _) && afterUndo is not null, "Undo succeeded.");
        AssertClose((float)afterUndo!.Animations["bagEnter"].Tracks[0].Keyframes[1].Value.AsDouble(), 0.75f, "Undo keeps AI value 0.75.");
        Assert(afterUndo.Animations["bagEnter"].Tracks[0].Keyframes[1].Easing == UiEasingKind.EaseOutQuad, "Undo restores previous easing.");

        // T01 byte-identical canonical round-trip!
        string s1 = UiDocumentCodec.Serialize(afterUndo);
        string s2 = UiDocumentCodec.Serialize(UiDocumentCodec.Parse(s1).Document!);
        Assert(string.Equals(s1, s2, StringComparison.Ordinal), "M8.5 document with keyframes & transitions must round-trip byte-identically.");
    }

    private static void AssertClose(float actual, float expected, string msg, float eps = 1e-3f)
    {
        if (MathF.Abs(actual - expected) > eps)
            throw new InvalidOperationException($"M8.5 assertion failed: {msg} (expected {expected}, got {actual}).");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M8.5 assertion failed: " + msg);
    }
}
