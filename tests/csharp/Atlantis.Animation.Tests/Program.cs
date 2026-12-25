using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Animation.Authoring;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.Animation.Tests;

internal static class Program
{
    private static readonly AssetGuid TestScene = AssetGuid.Parse("27100000-0000-4000-8000-000000000001");

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: Atlantis.Animation.Tests <anim-a0-clock-events|anim-a0-authoring|all>");
            return 2;
        }

        string? cliDll = null;
        for (int i = 1; i < args.Length - 1; ++i)
            if (args[i] == "--cli-dll") cliDll = args[i + 1];

        try
        {
            switch (args[0])
            {
                case "anim-a0-clock-events":
                    RunClockEventsSuite();
                    break;
                case "anim-a0-authoring":
                    RunAuthoringSuite();
                    break;
                case "anim-a1-library":
                    RunA1LibrarySuite();
                    break;
                case "anim-a2-clip-events":
                    RunA2ClipEventsSuite();
                    break;
                case "anim-a3-controller-pipeline":
                    RunA3ControllerPipelineSuite(cliDll);
                    break;
                case "anim-a4-continuous-locomotion":
                    RunA4ContinuousLocomotionSuite(cliDll);
                    break;
                case "anim-a5-layers-slots-sockets":
                    RunA5LayersSlotsSocketsSuite(cliDll);
                    break;
                case "anim-a6-release-acceptance":
                    RunA6ReleaseAcceptanceSuite(cliDll);
                    break;
                case "anim-v11-b2":
                    RunV11Batch2ClipIdSuite();
                    break;
                case "anim-v11-b3":
                    RunV11Batch3VerificationAndPublishSuite(cliDll);
                    break;
                case "anim-v11-b4":
                    RunV11Batch4CoAuthoringSuite();
                    break;
                case "anim-v11-b6":
                    RunV11Batch6PublishParityAndIsolationSuite(cliDll);
                    break;
                case "all":
                    RunClockEventsSuite();
                    RunAuthoringSuite();
                    RunA1LibrarySuite();
                    RunA2ClipEventsSuite();
                    RunA3ControllerPipelineSuite(cliDll);
                    RunA4ContinuousLocomotionSuite(cliDll);
                    RunA5LayersSlotsSocketsSuite(cliDll);
                    RunA6ReleaseAcceptanceSuite(cliDll);
                    RunV11Batch2ClipIdSuite();
                    RunV11Batch3VerificationAndPublishSuite(cliDll);
                    RunV11Batch4CoAuthoringSuite();
                    RunV11Batch6PublishParityAndIsolationSuite(cliDll);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown suite '{args[0]}'.");
                    return 2;
            }
            Console.WriteLine($"[PASS] {args[0]}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] {args[0]}: {ex}");
            return 1;
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    // -------------------------------------------------------------------------
    // Suite 1: Spec 0271 A0 R1-R6 (binding, multi-loop, exit time, single-step, deactivation, blend speed, trace)
    // -------------------------------------------------------------------------
    private static void RunClockEventsSuite()
    {
        TestClipBindingDiagnosticsAndLateArrival();
        TestMultiLoopEventsAndStableOrder();
        TestExitTimeLoopBoundaries();
        TestSingleStepMultiHostAndManualMixDiagnostic();
        TestDeactivation60TickFreezeParity();
        TestHeadlessBlendPrevSpeedAndAmbiguity();
        TestOptInDecisionTraceAndZeroAllocWhenDisabled();
        TestR01NonLoopingBlend1DShortTargetAndInterruptSnapshot();
        TestR02DynamicHandoverDetachAndLateClips();
        TestN04SwappedJointOrderMaskAndSocketRemapping();
    }

    private static void TestClipBindingDiagnosticsAndLateArrival()
    {
        var gb = new AnimationGraphBuilder();
        AnimationStateId stDup = gb.AddState("Dup", "Walk", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.5f, 1) }, isDefault: true);
        AnimationStateId stMiss = gb.AddState("Miss", "NoSuchClip", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.5f, 2) });
        AnimationGraph graph = gb.Build();

        // Duplicate clip names and missing clip must emit diagnostics and dispatch 0 fake events.
        EntityGuid e1 = EntityGuid.Parse("27100001-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(e1, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e1, new AnimationClipInfo("Walk", 1.0f, true, 2u));
        anims.RegisterClip(e1, new AnimationClipInfo("Walk", 2.5f, true, 2u));

        var host = new AnimatorHost();
        int observedEvents = 0;
        var mod = new DelegateModule(
            onStart: ctx => host.Attach(e1, graph),
            onFixed: (ctx, dt) =>
            {
                host.Step(ctx, dt);
                observedEvents += ctx.Events.Read<AnimationEvent>().Length;
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.25f, 10, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(observedEvents == 0, $"Ambiguous/missing clips must not emit fake events, got {observedEvents}");
        Assert(host.TryGetBindingStatus(e1, stDup.Index, out var dupSt) && dupSt == AnimationClipBindingStatus.Ambiguous, $"Expected Ambiguous, got {dupSt}");
        Assert(host.TryGetBindingStatus(e1, stMiss.Index, out var missSt) && missSt == AnimationClipBindingStatus.Missing, $"Expected Missing, got {missSt}");
        AnimDiagCheck(host.BindingDiagnostics, AnimationClipBindingStatus.Ambiguous, expectedMatches: 2);
        AnimDiagCheck(host.BindingDiagnostics, AnimationClipBindingStatus.Missing, expectedMatches: 0);

        // Late async clip arrival: 0 clips for ticks 0..4 (no fake events), then register on tick 5 -> binds cleanly.
        var gbLate = new AnimationGraphBuilder();
        gbLate.AddState("Idle", "Idle", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.0f, 77), new AnimationTimelineEventDef(0.5f, 78) }, isDefault: true);
        AnimationGraph lateGraph = gbLate.Build();

        EntityGuid eLate = EntityGuid.Parse("27100001-0000-4000-8000-000000000002");
        var worldLate = new HeadlessWorldView();
        worldLate.SeedEntity(eLate, TransformData.Identity, active: true);
        var animsLate = new HeadlessAnimationView();
        var hostLate = new AnimatorHost();
        var lateEvents = new List<(ulong Tick, int Id)>();

        var lateMod = new DelegateModule(
            onStart: ctx => hostLate.Attach(eLate, lateGraph),
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 5UL)
                    animsLate.RegisterClip(eLate, new AnimationClipInfo("Idle", 1.0f, true, 2u));
                hostLate.Step(ctx, dt);
                foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>())
                    lateEvents.Add((ctx.TickCount, ev.EventId));
            });

        ReplayRunner.RunHeadless(lateMod, worldLate, new InputReplay(TestScene, 0.5f, 8, Array.Empty<InputReplayEvent>()), animations: animsLate);
        Assert(hostLate.TryGetBindingStatus(eLate, 0, out var lateSt) && lateSt == AnimationClipBindingStatus.Bound, "Late clip did not bind");
        Assert(lateEvents.All(x => x.Tick >= 5UL) && lateEvents.Count >= 2, $"Expected events only after tick 5, got {lateEvents.Count}");
    }

    private static void AnimDiagCheck(IReadOnlyList<AnimationBindingDiagnostic> diags, AnimationClipBindingStatus status, int expectedMatches)
    {
        AnimationBindingDiagnostic? found = diags.FirstOrDefault(d => d.Status == status);
        Assert(found is not null && found.MatchCount == expectedMatches, $"Missing binding diagnostic {status} (matches={expectedMatches})");
        if (status == AnimationClipBindingStatus.Ambiguous)
            Assert(found!.CandidateDurations is { Count: 2 }, "Ambiguous diagnostic must report candidate durations");
    }

    private static void TestMultiLoopEventsAndStableOrder()
    {
        // 1s loop, events at 0.25 and 0.75: start at 0.9s, advance 2.4s -> exactly 5 events [1,2,1,2,1], 3 completed loops, t=0.3s.
        var gb = new AnimationGraphBuilder();
        gb.AddState("Loop", "Loop", loop: true, speed: 1.0f, events: new[]
        {
            new AnimationTimelineEventDef(0.25f, 1),
            new AnimationTimelineEventDef(0.75f, 2),
        }, isDefault: true);
        AnimationGraph graph = gb.Build();

        EntityGuid e = EntityGuid.Parse("27100002-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Loop", 1.0f, true, 2u));

        var host = new AnimatorHost();
        var firedAfter09 = new List<int>();
        var mod = new DelegateModule(
            onStart: ctx => host.Attach(e, graph),
            onFixed: (ctx, _) =>
            {
                if (ctx.TickCount == 0UL)
                {
                    host.Step(ctx, 0.9f); // advance from 0.0 -> 0.9 (fires 1, 2)
                }
                else if (ctx.TickCount == 1UL)
                {
                    host.Step(ctx, 2.4f); // advance from 0.9 -> 3.3 (must fire 5 times: 1, 2, 1, 2, 1)
                    foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>()) firedAfter09.Add(ev.EventId);
                }
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.1f, 2, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(firedAfter09.SequenceEqual(new[] { 1, 2, 1, 2, 1 }),
            $"Expected 5 multi-loop events [1,2,1,2,1], got [{string.Join(",", firedAfter09)}]");
        Assert(host.TryGetStateProgress(e, out AnimatorSnapshot snap, out int loops), "TryGetStateProgress failed");
        Assert(loops == 3 && MathF.Abs(snap.StateTimeSeconds - 0.3f) < 1e-4f,
            $"Expected loops=3 and time=0.3, got loops={loops} time={snap.StateTimeSeconds}");

        // Stable simultaneous event ordering: 3 events at exact same NormalizedTime preserve definition order.
        var gbStable = new AnimationGraphBuilder();
        gbStable.AddState("Sim", "Sim", loop: false, speed: 1.0f, events: new[]
        {
            new AnimationTimelineEventDef(0.5f, 101),
            new AnimationTimelineEventDef(0.5f, 102),
            new AnimationTimelineEventDef(0.5f, 103),
        }, isDefault: true);
        AnimationGraph stableGraph = gbStable.Build();
        Assert(stableGraph.States[0].Events.Select(static x => x.EventId).SequenceEqual(new[] { 101, 102, 103 }),
            "Simultaneous timeline events did not preserve definition order");
    }

    private static void TestExitTimeLoopBoundaries()
    {
        // Case 1: ExitTime == 1.0 on a looping state exits cleanly once one full loop completes.
        var gb = new AnimationGraphBuilder();
        AnimationStateId stLoop = gb.AddState("Loop", "Loop", loop: true, speed: 1.0f, isDefault: true);
        AnimationStateId stDone = gb.AddState("Done", "Done", loop: false, speed: 1.0f);
        gb.AddTransition(stLoop, stDone, hasExitTime: true, exitTimeNormalized: 1.0f);
        AnimationGraph graph = gb.Build();

        EntityGuid e = EntityGuid.Parse("27100003-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Loop", 1.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Done", 1.0f, true, 2u));

        var host = new AnimatorHost();
        ulong exitTick = ulong.MaxValue;
        var mod = new DelegateModule(
            onStart: ctx => host.Attach(e, graph),
            onFixed: (ctx, dt) =>
            {
                host.Step(ctx, dt);
                foreach (AnimationStateChangedEvent sc in ctx.Events.Read<AnimationStateChangedEvent>())
                    if (sc.ToStateIndex == stDone.Index) exitTick = ctx.TickCount;
            });

        // dt = 0.3s: t = 0.3 (tick 0), 0.6 (tick 1), 0.9 (tick 2), 1.2->wrap loop=1 (tick 3), exit evaluated on tick 4!
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.3f, 6, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(exitTick == 4UL, $"ExitTime=1.0 looping state should exit at tick 4 after wrap, got tick {exitTick}");

        // Case 2: Near-1 threshold (0.95) crossed via wrap in a single step (0.8 -> 1.05) must still exit.
        var gbNear = new AnimationGraphBuilder();
        AnimationStateId sA = gbNear.AddState("A", "Loop", loop: true, speed: 1.0f, isDefault: true);
        AnimationStateId sB = gbNear.AddState("B", "Done", loop: false, speed: 1.0f);
        gbNear.AddTransition(sA, sB, hasExitTime: true, exitTimeNormalized: 0.95f);
        AnimationGraph nearGraph = gbNear.Build();

        var hostNear = new AnimatorHost();
        bool nearExited = false;
        var nearMod = new DelegateModule(
            onStart: ctx => hostNear.Attach(e, nearGraph),
            onFixed: (ctx, dt) =>
            {
                hostNear.Step(ctx, dt);
                if (hostNear.TryGetState(e, out var snap) && snap.StateIndex == sB.Index) nearExited = true;
            });
        // dt = 0.27s: 0.27, 0.54, 0.81, 1.08 (wraps over 0.95 -> phase 0.08, loop=1), next tick exits!
        ReplayRunner.RunHeadless(nearMod, world, new InputReplay(TestScene, 0.27f, 6, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(nearExited, "Near-1 ExitTime (0.95) missed when single step wrapped past 1.0");
    }

    private static void TestSingleStepMultiHostAndManualMixDiagnostic()
    {
        var gb = new AnimationGraphBuilder();
        gb.AddState("Idle", "Idle", loop: true, speed: 1.0f, isDefault: true);
        AnimationGraph graph = gb.Build();

        EntityGuid eHost1 = EntityGuid.Parse("27100004-0000-4000-8000-000000000001");
        EntityGuid eHost2 = EntityGuid.Parse("27100004-0000-4000-8000-000000000002");
        EntityGuid eDirect = EntityGuid.Parse("27100004-0000-4000-8000-000000000003");

        var world = new HeadlessWorldView();
        world.SeedEntity(eHost1, TransformData.Identity, active: true);
        world.SeedEntity(eHost2, TransformData.Identity, active: true);
        world.SeedEntity(eDirect, TransformData.Identity, active: true);

        var anims = new HeadlessAnimationView();
        anims.RegisterClip(eHost1, new AnimationClipInfo("Idle", 10.0f, true, 2u));
        anims.RegisterClip(eHost2, new AnimationClipInfo("Idle", 10.0f, true, 2u));
        anims.RegisterClip(eDirect, new AnimationClipInfo("Idle", 10.0f, false, 0u));

        var host1 = new AnimatorHost();
        var host2 = new AnimatorHost();
        var mod = new MultiHostAndManualMixModule(host1, host2, graph, eHost1, eHost2, eDirect);
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.1f, 10, Array.Empty<InputReplayEvent>()), animations: anims);

        // 10 ticks * 0.1s = 1.0s on ALL three entities despite 2 AddAnimators(stepAnimationView: true) + manual Step()!
        Assert(mod.DuplicateAutoStepCount == 1, $"Expected DuplicateAutoStepRegistrations == 1, got {mod.DuplicateAutoStepCount}");
        Assert(anims.DuplicateStepCount == 10, $"Expected 10 suppressed manual duplicate steps, got {anims.DuplicateStepCount}");
        Assert(anims.LastStepDiagnostic is { Kind: AnimationStepDiagnosticKind.DuplicateStepInTick }, "Missing DuplicateStepInTick diagnostic");
        Assert(MathF.Abs(anims.GetState(eHost1).TimeSeconds - 1.0f) < 1e-4f, $"Host1 time drifted: {anims.GetState(eHost1).TimeSeconds}");
        Assert(MathF.Abs(anims.GetState(eHost2).TimeSeconds - 1.0f) < 1e-4f, $"Host2 time drifted: {anims.GetState(eHost2).TimeSeconds}");
        Assert(MathF.Abs(anims.GetState(eDirect).TimeSeconds - 1.0f) < 1e-4f, $"Direct time drifted: {anims.GetState(eDirect).TimeSeconds}");
    }

    private static void TestDeactivation60TickFreezeParity()
    {
        var gb = new AnimationGraphBuilder();
        gb.AddState("Run", "Run", loop: true, speed: 1.0f, isDefault: true);
        AnimationGraph graph = gb.Build();

        EntityGuid e = EntityGuid.Parse("27100005-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Run", 10.0f, true, 2u));

        var host = new AnimatorHost();
        float logicAtPause = -1f, viewAtPause = -1f;
        float logicAfter60 = -1f, viewAfter60 = -1f;

        var mod = new DelegateModule(
            onStart: ctx => host.Attach(e, graph),
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 10UL)
                {
                    host.TryGetState(e, out var s);
                    logicAtPause = s.StateTimeSeconds;
                    viewAtPause = ctx.Animations.GetState(e).TimeSeconds;
                    ctx.Commands.SetActive(e, false);
                }
                else if (ctx.TickCount == 71UL)
                {
                    host.TryGetState(e, out var s);
                    logicAfter60 = s.StateTimeSeconds;
                    viewAfter60 = ctx.Animations.GetState(e).TimeSeconds;
                    ctx.Commands.SetActive(e, true);
                }
                host.Step(ctx, dt);
                ctx.Animations.Step(dt);
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.1f, 75, Array.Empty<InputReplayEvent>()), animations: anims);
        // Deactivation flushes after tick 10, so ticks 11..70 (60 ticks) stay frozen at 1.1s on both AnimatorHost and HeadlessAnimationView!
        Assert(MathF.Abs(logicAfter60 - (logicAtPause + 0.1f)) < 1e-4f, $"Logic time drifted during 60 inactive ticks: {logicAtPause} -> {logicAfter60}");
        Assert(MathF.Abs(viewAfter60 - (viewAtPause + 0.1f)) < 1e-4f, $"View time drifted during 60 inactive ticks: {viewAtPause} -> {viewAfter60}");
        host.TryGetState(e, out var finalSnap);
        Assert(MathF.Abs(finalSnap.StateTimeSeconds - anims.GetState(e).TimeSeconds) < 1e-4f,
            $"Resumed logic ({finalSnap.StateTimeSeconds}) != view ({anims.GetState(e).TimeSeconds})");
    }

    private static void TestHeadlessBlendPrevSpeedAndAmbiguity()
    {
        EntityGuid e = EntityGuid.Parse("27100006-0000-4000-8000-000000000001");
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("A", 10.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("B", 10.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Dup", 1.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Dup", 2.0f, true, 2u));

        bool threwAmbiguous = false;
        try { anims.Play(e, "Dup"); }
        catch (InvalidOperationException) { threwAmbiguous = true; }
        Assert(threwAmbiguous, "HeadlessAnimationView.Play must reject ambiguous duplicate clip names");

        anims.Play(e, "A", loop: true, speed: 0.5f, blendDurationSeconds: 0.0f);
        anims.Step(2.0f); // A.time = 1.0s
        anims.Play(e, "B", loop: true, speed: 2.0f, blendDurationSeconds: 1.0f);
        anims.Step(0.5f); // B.time = 1.0s, A.prevTime must be 1.0 + 0.5 * 0.5 = 1.25s (not 2.0s)
        Assert(anims.GetState(e).TimeSeconds is > 0.999f and < 1.001f, "Target clip B time mismatch");
    }

    private static void TestOptInDecisionTraceAndZeroAllocWhenDisabled()
    {
        var gb = new AnimationGraphBuilder();
        AnimationParamId pSpeed = gb.AddFloat("Speed", 0.0f);
        AnimationParamId pHit = gb.AddTrigger("Hit");
        AnimationStateId stIdle = gb.AddState("Idle", "Idle", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.5f, 10) }, isDefault: true);
        AnimationStateId stMove = gb.AddState("Move", "Move", loop: true, speed: 1.0f);
        AnimationStateId stHit = gb.AddState("Hit", "Hit", loop: false, speed: 1.0f);
        gb.AddAnyStateTransition(stHit, blendDurationSeconds: 0.04f, priority: -10, canTransitionToSelf: false,
            AnimationCondition.Triggered(pHit));
        gb.AddTransition(stIdle, stMove, blendDurationSeconds: 0.12f, priority: 0,
            conditions: AnimationCondition.Greater(pSpeed, 0.10f));
        AnimationGraph graph = gb.Build();

        EntityGuid hero = EntityGuid.Parse("27100007-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(hero, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(hero, new AnimationClipInfo("Idle", 1.0f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Move", 1.0f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Hit", 0.5f, true, 2u));

        var recorder = new AnimatorTraceRecorder(capacity: 300);
        var host = new AnimatorHost { TraceRecorder = recorder };
        var mod = new DelegateModule(
            onStart: ctx => host.Attach(hero, graph),
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 1UL) host.SetFloat(hero, pSpeed, 0.08f); // fails > 0.10
                if (ctx.TickCount == 2UL) { host.SetFloat(hero, pSpeed, 0.50f); host.SetTrigger(hero, pHit); } // Hit preempts Move
                host.Step(ctx, dt);
                ctx.Animations.Step(dt);
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.25f, 4, Array.Empty<InputReplayEvent>()), animations: anims);
        AnimatorTickTraceEntry[] entries = recorder.Snapshot();
        Assert(entries.Length == 4, $"Expected 4 trace entries, got {entries.Length}");

        // Tick 1: Speed = 0.08 fails Idle->Move condition (> 0.10).
        AnimationCandidateEval moveFail = entries[1].Candidates.Single(c => c.ToStateIndex == stMove.Index);
        Assert(moveFail.RejectReason == AnimationTransitionRejectReason.ConditionFailed, $"Expected ConditionFailed, got {moveFail.RejectReason}");
        Assert(MathF.Abs(moveFail.Conditions[0].ActualFloat - 0.08f) < 1e-5f && !moveFail.Conditions[0].Passed, "Condition actual float mismatch");

        // Tick 2: AnyState->Hit wins, Idle->Move is marked PreemptedByHigherPriority.
        Assert(entries[2].Transitioned && entries[2].ToStateIndex == stHit.Index, "Expected Hit transition on tick 2");
        AnimationCandidateEval movePreempt = entries[2].Candidates.Single(c => c.ToStateIndex == stMove.Index);
        Assert(movePreempt.RejectReason == AnimationTransitionRejectReason.PreemptedByHigherPriority,
            $"Expected PreemptedByHigherPriority, got {movePreempt.RejectReason}");

        // With TraceRecorder = null, steady state allocates strictly 0 B/tick.
        host.TraceRecorder = null;
        var hostZero = new AnimatorHost();
        long steadyAlloc = -1L;
        var zeroMod = new DelegateModule(
            onStart: ctx => hostZero.Attach(hero, graph),
            onFixed: (ctx, dt) =>
            {
                long b0 = ctx.TickCount >= 5UL ? GC.GetAllocatedBytesForCurrentThread() : 0L;
                hostZero.Step(ctx, dt);
                ctx.Animations.Step(dt);
                if (ctx.TickCount >= 5UL) steadyAlloc = Math.Max(steadyAlloc, GC.GetAllocatedBytesForCurrentThread() - b0);
            });
        ReplayRunner.RunHeadless(zeroMod, world, new InputReplay(TestScene, 0.1f, 20, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(steadyAlloc == 0L, $"Expected 0 B/tick with trace disabled, got {steadyAlloc} B");
    }

    // -------------------------------------------------------------------------
    // Suite 2: Spec 0271 A0 R7 (Atlantis.Animation.Authoring co-authoring core)
    // -------------------------------------------------------------------------
    private static void RunAuthoringSuite()
    {
        TestTransitionPreviewCommitRetryConflictAndSelectiveUndo();
        TestDependencyBlockedUndoLocksScopeAndDiskSave();
        TestInputScriptRoundTripAndEngineParity();
    }

    private static AnimationControllerDocument MakeSoldierController() => new()
    {
        DocumentId = "soldier.controller",
        Revision = 42UL,
        DefaultStateId = "state_idle",
        Parameters =
        {
            new AnimParameterDoc { Id = "param_speed", Name = "Speed", Kind = AnimParamKind.Float, Unit = "m/s", DefaultFloat = 0.0f },
            new AnimParameterDoc { Id = "param_grounded", Name = "Grounded", Kind = AnimParamKind.Bool, DefaultBool = true },
            new AnimParameterDoc { Id = "param_hit", Name = "Hit", Kind = AnimParamKind.Trigger },
        },
        States =
        {
            new AnimStateDoc { Id = "state_idle", Name = "Idle", ClipRef = "clip_idle", Loop = true, Speed = 1.0f },
            new AnimStateDoc
            {
                Id = "state_walk", Name = "Walk", ClipRef = "clip_walk", Loop = true, Speed = 1.0f,
                Events = { new AnimStateEventDoc { Id = "ev_foot_l", NormalizedTime = 0.25f, EventId = 100, Payload = 1, TrackName = "Footsteps" } },
            },
        },
        Transitions =
        {
            new AnimTransitionDoc
            {
                Id = "edge_idle_move",
                FromStateId = "state_idle",
                ToStateId = "state_walk",
                BlendDurationSeconds = 0.12f,
                Priority = 0,
                Conditions = { new AnimConditionDoc { ParamId = "param_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 0.10f } },
            },
        },
        Layout =
        {
            new AnimNodeLayout { StateId = "state_idle", X = 0.0f, Y = 0.0f },
            new AnimNodeLayout { StateId = "state_walk", X = 220.0f, Y = 0.0f },
        },
    };

    private static void TestTransitionPreviewCommitRetryConflictAndSelectiveUndo()
    {
        var session = new AnimationAuthoringSession();
        AnimationControllerDocument initial = MakeSoldierController();
        string baseHash = initial.ComputeSemanticHash();
        session.Open(initial);

        // Moving node layout preserves semantic hash verbatim.
        AnimCommitResult layoutMove = session.Commit(new AnimCommitRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 42UL, RequestId = "layout-1", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetNodeLayout("state_walk", 480.0f, 120.0f) },
        });
        Assert(layoutMove.Ok && layoutMove.Revision == 43UL && layoutMove.SemanticHash == baseHash, "Layout change must not alter semantic hash");

        // AI preview of edge_idle_move.blendDurationSeconds: 0.12 -> 0.08 within narrowed scope leaves rev untouched.
        var scope = new AnimScope { TransitionIds = new[] { "edge_idle_move" }, Fields = new[] { "blendDurationSeconds" } };
        AnimOperation fadeOp = AnimOperation.SetTransitionField("edge_idle_move", "blendDurationSeconds", "0.08", expectedValue: "0.12");

        AnimPreviewResult preview = session.PreviewDiff(new AnimPreviewRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 43UL, RequestId = "start-fade-preview-01",
            Actor = AnimActorKind.Ai, Scope = scope, Operations = new[] { fadeOp },
        });
        Assert(preview.Ok && preview.CurrentRevision == 43UL && preview.Diffs.Count == 1, "PreviewDiff failed");
        Assert(preview.Diffs[0].OldValue == "0.12" && preview.Diffs[0].NewValue == "0.08", "Preview diff mismatch");
        Assert(session.Read("soldier.controller")!.Revision == 43UL, "Preview must not mutate document revision");

        // AI commit with idempotent requestId.
        AnimCommitRequest commitReq = new()
        {
            DocumentId = "soldier.controller", ExpectedRevision = 43UL, RequestId = "start-fade-commit-01",
            Actor = AnimActorKind.Ai, Summary = "Shorten start fade to 80 ms", Scope = scope, Operations = new[] { fadeOp },
        };
        AnimCommitResult committed = session.Commit(commitReq);
        Assert(committed.Ok && !committed.Replayed && committed.Revision == 44UL, "Commit failed");

        // Retry identical requestId -> returns cached receipt without bumping revision.
        AnimCommitResult replayed = session.Commit(commitReq);
        Assert(replayed.Ok && replayed.Replayed && replayed.Revision == 44UL, "Idempotent retry failed");

        // Reuse same requestId with modified payload -> RequestIdConflict.
        AnimCommitResult conflictId = session.Commit(new AnimCommitRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 44UL, RequestId = "start-fade-commit-01",
            Actor = AnimActorKind.Ai, Scope = scope,
            Operations = new[] { AnimOperation.SetTransitionField("edge_idle_move", "blendDurationSeconds", "0.05") },
        });
        Assert(!conflictId.Ok && conflictId.Diagnostics[0].Code == AnimErrorCode.RequestIdConflict, "Expected RequestIdConflict");

        // Human edits an unrelated footstep marker -> rev 45.
        AnimCommitResult humanFoot = session.Commit(new AnimCommitRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 44UL, RequestId = "human-foot-01",
            Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetStateEventField("state_walk", "ev_foot_l", "normalizedTime", "0.30", expectedValue: "0.25") },
        });
        Assert(humanFoot.Ok && humanFoot.Revision == 45UL, "Human footstep edit failed");

        // Stale AI commit against rev 43 returns StaleRevision with changed paths.
        AnimCommitResult stale = session.Commit(new AnimCommitRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 43UL, RequestId = "stale-01",
            Actor = AnimActorKind.Ai, Scope = scope, Operations = new[] { fadeOp },
        });
        Assert(!stale.Ok && stale.Diagnostics[0].Code == AnimErrorCode.StaleRevision && stale.ChangedSinceExpected.Count > 0,
            "Expected StaleRevision with changed paths");

        // Selective Undo of AI rev 44 restores blendDurationSeconds=0.12 while PRESERVING human footstep at 0.30!
        AnimCommitResult undoAi = session.Undo(new AnimUndoRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 45UL, RequestId = "undo-ai-01",
            Actor = AnimActorKind.Human, ActorFilter = AnimActorKind.Ai,
        });
        Assert(undoAi.Ok && undoAi.Revision == 46UL, $"Selective AI undo failed: {undoAi.Diagnostics.FirstOrDefault()?.Message}");
        AnimationControllerDocument afterUndo = session.Read("soldier.controller")!;
        Assert(MathF.Abs(afterUndo.Transitions[0].BlendDurationSeconds - 0.12f) < 1e-5f, "AI transition edit was not reverted");
        Assert(MathF.Abs(afterUndo.States[1].Events[0].NormalizedTime - 0.30f) < 1e-5f, "Independent human footstep edit was lost on AI undo");

        // Redo restores AI blendDurationSeconds=0.08 while still keeping human footstep=0.30.
        AnimCommitResult redoAi = session.Redo(new AnimUndoRequest
        {
            DocumentId = "soldier.controller", ExpectedRevision = 46UL, RequestId = "redo-ai-01",
            Actor = AnimActorKind.Human, ActorFilter = AnimActorKind.Ai,
        });
        Assert(redoAi.Ok && redoAi.Revision == 47UL, "Redo failed");
        AnimationControllerDocument afterRedo = session.Read("soldier.controller")!;
        Assert(MathF.Abs(afterRedo.Transitions[0].BlendDurationSeconds - 0.08f) < 1e-5f &&
               MathF.Abs(afterRedo.States[1].Events[0].NormalizedTime - 0.30f) < 1e-5f, "Redo state mismatch");
    }

    private static void TestDependencyBlockedUndoLocksScopeAndDiskSave()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"atlantis_anim_a0_{Environment.ProcessId}.anim.json");
        try
        {
            var session = new AnimationAuthoringSession();
            AnimationControllerDocument doc = MakeSoldierController();
            doc.Locks.Add(new AnimLockEntry
            {
                TargetKind = AnimLockTargetKind.EventTrack, TargetId = "state_walk", TrackName = "Footsteps",
                Owner = "Animator", Reason = "Hand-tuned footsteps",
            });
            session.Open(doc);

            // AI cannot edit locked Footsteps track; batch fails atomically (0 partial writes).
            AnimCommitResult lockedFail = session.Commit(new AnimCommitRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 42UL, RequestId = "ai-locked-01",
                Actor = AnimActorKind.Ai,
                Operations = new[]
                {
                    AnimOperation.SetTransitionField("edge_idle_move", "blendDurationSeconds", "0.09"),
                    AnimOperation.SetStateEventField("state_walk", "ev_foot_l", "normalizedTime", "0.40"),
                },
            });
            Assert(!lockedFail.Ok && lockedFail.Diagnostics[0].Code == AnimErrorCode.TargetLocked, "Expected TargetLocked");
            Assert(MathF.Abs(session.Read("soldier.controller")!.Transitions[0].BlendDurationSeconds - 0.12f) < 1e-5f,
                "Failed batch must be atomic with 0 partial writes");

            // Host policy ceiling cannot be widened by caller scope.
            session.Policy = new AnimSessionPolicy
            {
                Mode = AnimPolicyMode.ScopedAutoApply,
                AllowedScope = new AnimScope { TransitionIds = new[] { "edge_idle_move" }, Fields = new[] { "blendDurationSeconds" } },
            };
            AnimCommitResult scopeFail = session.Commit(new AnimCommitRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 42UL, RequestId = "ai-scope-01",
                Actor = AnimActorKind.Ai,
                Scope = new AnimScope { StateIds = new[] { "state_idle" }, Fields = new[] { "speed" } },
                Operations = new[] { AnimOperation.SetStateField("state_idle", "speed", "2.0") },
            });
            Assert(!scopeFail.Ok && scopeFail.Diagnostics[0].Code == AnimErrorCode.ScopeDenied, "Expected ScopeDenied");

            // ProposeOnly mode allows PreviewDiff but rejects AI Commit.
            session.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ProposeOnly };
            AnimCommitResult proposeDeny = session.Commit(new AnimCommitRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 42UL, RequestId = "ai-propose-01",
                Actor = AnimActorKind.Ai,
                Operations = new[] { AnimOperation.SetTransitionField("edge_idle_move", "blendDurationSeconds", "0.10") },
            });
            Assert(!proposeDeny.Ok && proposeDeny.Diagnostics[0].Code == AnimErrorCode.ScopeDenied, "ProposeOnly must deny AI commit");

            // Dependency-blocked undo: AI creates state_run, Human links transition edge_walk_run -> state_run.
            session.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply };
            AnimCommitResult aiAddState = session.Commit(new AnimCommitRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 42UL, RequestId = "ai-add-run",
                Actor = AnimActorKind.Ai,
                Operations = new[] { AnimOperation.AddState(new AnimStateDoc { Id = "state_run", Name = "Run", ClipRef = "clip_run" }) },
            });
            Assert(aiAddState.Ok && aiAddState.Revision == 43UL, "AI AddState failed");

            AnimCommitResult humanLink = session.Commit(new AnimCommitRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 43UL, RequestId = "human-link-run",
                Actor = AnimActorKind.Human,
                Operations = new[]
                {
                    AnimOperation.AddTransition(new AnimTransitionDoc
                    {
                        Id = "edge_walk_run", FromStateId = "state_walk", ToStateId = "state_run",
                        BlendDurationSeconds = 0.15f,
                    }),
                },
            });
            Assert(humanLink.Ok && humanLink.Revision == 44UL, "Human AddTransition failed");

            AnimCommitResult blockedUndo = session.Undo(new AnimUndoRequest
            {
                DocumentId = "soldier.controller", ExpectedRevision = 44UL, RequestId = "undo-ai-blocked",
                Actor = AnimActorKind.Human, ActorFilter = AnimActorKind.Ai,
            });
            Assert(!blockedUndo.Ok && blockedUndo.Diagnostics[0].Code == AnimErrorCode.UndoDependencyBlocked,
                $"Expected UndoDependencyBlocked, got {blockedUndo.Diagnostics.FirstOrDefault()?.Code}");

            // Atomic Save + external disk modification detection + round-trip reload.
            AnimSaveResult saved = session.Save("soldier.controller", tmpFile);
            Assert(saved.Ok && File.Exists(tmpFile), "Save failed");

            File.AppendAllText(tmpFile, "\n ", new UTF8Encoding(false));
            AnimSaveResult extFail = session.Save("soldier.controller");
            Assert(!extFail.Ok && extFail.Diagnostics[0].Code == AnimErrorCode.DiskModifiedExternally,
                "Expected DiskModifiedExternally");

            AnimSaveResult forced = session.Save("soldier.controller", forceOverwrite: true);
            Assert(forced.Ok, "Forced overwrite save failed");
            var reloadSession = new AnimationAuthoringSession();
            AnimationControllerDocument reloaded = reloadSession.OpenFile(tmpFile);
            Assert(reloaded.ComputeSemanticHash() == session.Read("soldier.controller")!.ComputeSemanticHash(),
                "Reloaded document semantic hash mismatch");
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    private static void TestInputScriptRoundTripAndEngineParity()
    {
        var script = new AnimationInputScript
        {
            ScriptId = "soldier_start_walk",
            FixedDeltaSeconds = 0.1f,
            TickCount = 6,
            InitialFloats = { ["Speed"] = 0.0f },
            InitialBools = { ["Grounded"] = true },
            Events =
            {
                new AnimInputEvent { Tick = 1, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 0.08f },
                new AnimInputEvent { Tick = 2, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 1.50f },
            },
        };
        Assert(script.Validate().Count == 0, "Valid input script reported diagnostics");
        AnimationInputScript roundTripped = AnimationInputScript.Deserialize(script.Serialize());
        Assert(roundTripped.Events.Count == 2 && roundTripped.TickCount == 6UL, "InputScript round-trip mismatch");

        // Compile AnimationControllerDocument -> AnimationGraph and execute script through AnimatorHost + TraceRecorder.
        AnimationControllerDocument doc = MakeSoldierController();
        AnimationGraph graph = CompileToRuntimeGraph(doc);
        EntityGuid soldier = EntityGuid.Parse("27100008-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(soldier, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(soldier, new AnimationClipInfo("clip_idle", 1.0f, true, 2u));
        anims.RegisterClip(soldier, new AnimationClipInfo("clip_walk", 1.0f, true, 2u));

        var recorder = new AnimatorTraceRecorder();
        var host = new AnimatorHost { TraceRecorder = recorder };
        var mod = new DelegateModule(
            onStart: ctx => host.Attach(soldier, graph),
            onFixed: (ctx, dt) =>
            {
                foreach (AnimInputEvent ev in roundTripped.Events)
                {
                    if (ev.Tick != ctx.TickCount) continue;
                    if (ev.Action == AnimInputActionKind.SetFloat) host.SetFloat(soldier, ev.TargetName, ev.FloatValue);
                }
                host.Step(ctx, dt);
                ctx.Animations.Step(dt);
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, roundTripped.FixedDeltaSeconds, roundTripped.TickCount, Array.Empty<InputReplayEvent>()), animations: anims);
        AnimatorTickTraceEntry[] trace = recorder.Snapshot();
        Assert(!trace[1].Transitioned && trace[2].Transitioned && trace[2].ToStateIndex == 1,
            "Compiled authoring document did not transition to Walk on tick 2 as scripted");
        Assert(trace[4].EmittedEvents.Any(e => e.EventId == 100 && e.Payload == 1),
            "Walk footstep event (0.25 normalized -> 0.25s, crossed on tick 4) did not fire");
    }

    private static AnimationGraph CompileToRuntimeGraph(AnimationControllerDocument doc)
    {
        var gb = new AnimationGraphBuilder();
        var paramIds = new Dictionary<string, AnimationParamId>(StringComparer.Ordinal);
        foreach (AnimParameterDoc p in doc.Parameters)
        {
            paramIds[p.Id] = p.Kind switch
            {
                AnimParamKind.Bool => gb.AddBool(p.Name, p.DefaultBool),
                AnimParamKind.Int => gb.AddInt(p.Name, p.DefaultInt),
                AnimParamKind.Float => gb.AddFloat(p.Name, p.DefaultFloat),
                AnimParamKind.Trigger => gb.AddTrigger(p.Name),
                _ => throw new InvalidOperationException(),
            };
        }

        var stateIds = new Dictionary<string, AnimationStateId>(StringComparer.Ordinal);
        foreach (AnimStateDoc s in doc.States)
        {
            AnimationTimelineEventDef[] evs = s.Events
                .Select(static e => new AnimationTimelineEventDef(e.NormalizedTime, e.EventId, e.Payload))
                .ToArray();
            stateIds[s.Id] = gb.AddState(s.Name, s.ClipRef, s.Loop, s.Speed, evs,
                isDefault: string.Equals(s.Id, doc.DefaultStateId, StringComparison.Ordinal));
        }

        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            AnimationCondition[] conds = t.Conditions
                .Select(c => new AnimationCondition(paramIds[c.ParamId], (AnimationConditionOp)c.Op, c.ThresholdFloat, c.ThresholdInt))
                .ToArray();
            if (t.IsAnyState)
                gb.AddAnyStateTransition(stateIds[t.ToStateId], t.BlendDurationSeconds, t.Priority, t.CanTransitionToSelf, conds);
            else
                gb.AddTransition(stateIds[t.FromStateId], stateIds[t.ToStateId], t.BlendDurationSeconds, t.HasExitTime,
                    t.ExitTimeNormalized, t.Priority, t.CanTransitionToSelf, conds);
        }
        return gb.Build();
    }

    private sealed class DelegateModule : IGameModule
    {
        private readonly Action<IGameContext> _onStart;
        private readonly Action<IGameContext, float> _onFixed;
        public DelegateModule(Action<IGameContext> onStart, Action<IGameContext, float> onFixed)
        {
            _onStart = onStart;
            _onFixed = onFixed;
        }
        public void OnStart(IGameContext context) => _onStart(context);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => _onFixed(context, fixedDeltaTime);
        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class MultiHostAndManualMixModule : SystemGameModule
    {
        private readonly AnimatorHost _host1;
        private readonly AnimatorHost _host2;
        private readonly AnimationGraph _graph;
        private readonly EntityGuid _e1;
        private readonly EntityGuid _e2;
        private readonly EntityGuid _eDirect;
        public int DuplicateAutoStepCount { get; private set; }

        public MultiHostAndManualMixModule(
            AnimatorHost host1, AnimatorHost host2, AnimationGraph graph, EntityGuid e1, EntityGuid e2, EntityGuid eDirect)
        {
            _host1 = host1;
            _host2 = host2;
            _graph = graph;
            _e1 = e1;
            _e2 = e2;
            _eDirect = eDirect;
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.AddAnimators(_host1, order: 0, stepAnimationView: true);
            scheduler.AddAnimators(_host2, order: 0, stepAnimationView: true);
            scheduler.Add(new ManualStepper());
            DuplicateAutoStepCount = scheduler.DuplicateAutoStepRegistrations;
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            _host1.Attach(_e1, _graph);
            _host2.Attach(_e2, _graph);
            context.Animations.Play(_eDirect, "Idle", loop: true, speed: 1.0f);
        }

        private sealed class ManualStepper : IGameSystem
        {
            public string Name => "ManualStepper";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public int Order => 50;
            public void OnTick(IGameContext context, float deltaTime) => context.Animations.Step(deltaTime);
        }
    }

    // -------------------------------------------------------------------------
    // Suite 3: Spec 0273 A1 R1/R5/R6 (skeleton signatures, library manifest, legacy adapter, queries & reimport repair)
    // -------------------------------------------------------------------------
    private static void RunA1LibrarySuite()
    {
        TestSkeletonSignatureAndRemap();
        TestLibraryJsonAndReadOnlyLegacyView();
        TestCompatibleClipsAndDependencyQueries();
        TestReimportDiffAndExplicitRemapRepair();
    }

    private static SkeletonDescriptorDoc MakeHeroSkeleton(bool reverseOrder = false)
    {
        var hips = new SkeletonBoneDoc
        {
            Name = "Hips",
            ParentIndex = -1,
            BindTranslation = new[] { 0.0f, 1.0f, 0.0f },
            BindRotation = new[] { 0.0f, 0.0f, 0.0f, 1.0f },
            BindScale = new[] { 1.0f, 1.0f, 1.0f },
        };
        var spine = new SkeletonBoneDoc
        {
            Name = "Spine",
            ParentIndex = reverseOrder ? 1 : 0,
            BindTranslation = new[] { 0.0f, 0.5f, 0.0f },
            BindRotation = new[] { 0.0f, 0.70710678f, 0.0f, 0.70710678f },
            BindScale = new[] { 1.0f, 1.0f, 1.0f },
        };
        return AnimationLibraryDocument.BuildSkeletonDescriptor(
            reverseOrder ? "hero_rev" : "hero",
            reverseOrder ? new[] { spine, hips } : new[] { hips, spine });
    }

    private static void TestSkeletonSignatureAndRemap()
    {
        SkeletonDescriptorDoc a = MakeHeroSkeleton(reverseOrder: false);
        SkeletonDescriptorDoc b = MakeHeroSkeleton(reverseOrder: true);
        SkeletonDescriptorDoc neg = a.Clone();
        neg.Bones[1].BindRotation = new[] { 0.0f, -0.70710678f, 0.0f, -0.70710678f };
        string negSig = AnimationLibraryDocument.ComputeSkeletonSignature(neg.Bones);

        Assert(a.Signature.StartsWith("skel_", StringComparison.Ordinal) && a.Signature.Length == 21, $"Bad signature '{a.Signature}'");
        Assert(string.Equals(a.Signature, "skel_f89754c5f158a6c7", StringComparison.Ordinal), $"C++/C# parity mismatch: got '{a.Signature}'");
        Assert(string.Equals(a.Signature, b.Signature, StringComparison.Ordinal), "Reordered bones must yield identical skeleton signature");
        Assert(string.Equals(a.Signature, negSig, StringComparison.Ordinal), "Quaternion sign flip must yield identical skeleton signature");

        SkeletonRemapResult ok = AnimationLibraryDocument.ComputeSkeletonRemap(b, a);
        Assert(ok.Compatible && ok.SourceToTarget.SequenceEqual(new[] { 1, 0 }), "Expected valid remap [1, 0]");

        SkeletonDescriptorDoc badBind = a.Clone();
        badBind.Bones[1].BindTranslation = new[] { 0.0f, 0.9f, 0.0f };
        SkeletonRemapResult bad = AnimationLibraryDocument.ComputeSkeletonRemap(badBind, a);
        Assert(!bad.Compatible && bad.Diagnostics.Any(d => d.Status == SkeletonRemapStatus.BindPoseMismatch && d.BonePath == "Hips/Spine"),
            "Bind pose mismatch must report Hips/Spine");

        string cid = AnimationLibraryDocument.MintPersistentClipId("0047eeee-0000-4000-8000-000000000001", "Idle");
        Assert(string.Equals(cid, "clip_a0367517fc58f343", StringComparison.Ordinal), $"C++/C# ClipId parity mismatch: got '{cid}'");
    }

    private static void TestLibraryJsonAndReadOnlyLegacyView()
    {
        SkeletonDescriptorDoc skel = MakeHeroSkeleton();
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = skel,
            Parts = { new AnimationLibraryPartDoc { MeshAssetGuid = "mesh-1", BaseName = "hero_mesh_0_0", PaletteShareGroup = 0, Compatible = true, JointRemap = { 0, 1 } } },
            Clips = { new AnimationLibraryClipDoc { ClipId = AnimationLibraryDocument.MintPersistentClipId("src-hero", "Idle"), SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.25f, SkeletonSignature = skel.Signature, SourceClipIndex = 0 } },
        };
        AnimationLibraryDocument roundTrip = AnimationLibraryDocument.Deserialize(lib.Serialize());
        Assert(roundTrip.SchemaVersion == AnimationLibraryDocument.CurrentSchemaVersion, "Schema mismatch");
        Assert(roundTrip.Skeleton.Signature == skel.Signature, "Signature mismatch");
        Assert(roundTrip.Clips.Count == 1 && roundTrip.Clips[0].ClipId == lib.Clips[0].ClipId, "Clip round-trip mismatch");

        // Legacy adapter builds read-only view in memory without touching filesystem.
        string tempDir = Path.Combine(Path.GetTempPath(), "atlantis_a1_legacy_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            AnimationLibraryDocument legacy = AnimationLibraryDocument.BuildReadOnlyLegacyView(
                Path.Combine(tempDir, "old_hero.gltf"),
                skel,
                new[] { ("Idle", 1.0f, 2u, "skinned"), ("Walk", 0.8f, 2u, "skinned") });
            Assert(legacy.IsReadOnlyLegacyView, "Legacy view must be marked read-only");
            Assert(legacy.Clips.Count == 2 && legacy.Clips[0].SkeletonSignature == skel.Signature, "Legacy clips missing");
            Assert(Directory.GetFiles(tempDir).Length == 0, "Legacy adapter must never write files to disk");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestCompatibleClipsAndDependencyQueries()
    {
        SkeletonDescriptorDoc heroSkel = MakeHeroSkeleton();
        var otherBones = new[] { new SkeletonBoneDoc { Name = "QuadrupedRoot", ParentIndex = -1 } };
        SkeletonDescriptorDoc otherSkel = AnimationLibraryDocument.BuildSkeletonDescriptor("dog", otherBones);

        var heroLib = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = heroSkel,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = heroSkel.Signature, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 1.0f, SkeletonSignature = heroSkel.Signature, SourceClipIndex = 1 },
            },
        };
        var dogLib = new AnimationLibraryDocument
        {
            SourceGuid = "src-dog",
            Skeleton = otherSkel,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_bark", SourceKey = "Bark", Name = "Bark", DurationSeconds = 0.5f, SkeletonSignature = otherSkel.Signature, SourceClipIndex = 0 },
            },
        };

        CompatibleClipQueryResult q = AnimationLibraryService.QueryCompatibleClips(new[] { heroLib, dogLib }, heroSkel.Signature);
        Assert(q.CompatibleClips.Count == 2, $"Expected 2 compatible clips, got {q.CompatibleClips.Count}");
        Assert(q.IncompatibilityDiagnostics.Count == 1 && q.IncompatibilityDiagnostics[0].ObjectId == "clip_bark", "Expected incompatible diagnostic for clip_bark");

        var ctrl = new AnimationControllerDocument
        {
            DocumentId = "hero.animctrl",
            SkeletonSignature = heroSkel.Signature,
            DefaultStateId = "st_idle",
            States =
            {
                new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = "clip_idle", ClipRef = "Idle" },
                new AnimStateDoc { Id = "st_walk", Name = "Walk", ClipId = "clip_missing", ClipRef = "Walk" },
            },
        };
        CharacterDependencyReport blocked = AnimationLibraryService.QueryCharacterDependencies(ctrl, new[] { heroLib, dogLib }, "Hero");
        Assert(!blocked.CanPublish && blocked.Blockers.Count == 1 && blocked.Blockers[0].ObjectId == "st_walk", "Missing ClipId must block publish");

        // Repair via AnimationAuthoringSession SetStateField("clipId") with undo/redo support.
        var session = new AnimationAuthoringSession();
        session.Open(ctrl);
        AnimCommitResult fix = session.Commit(new AnimCommitRequest
        {
            DocumentId = "hero.animctrl",
            ExpectedRevision = 1UL,
            RequestId = "fix-clip-id",
            Operations = new[] { AnimOperation.SetStateField("st_walk", "clipId", "clip_walk", expectedValue: "clip_missing") },
        });
        Assert(fix.Ok, "Expected SetStateField(clipId) commit to succeed");
        CharacterDependencyReport repaired = AnimationLibraryService.QueryCharacterDependencies(session.Read("hero.animctrl")!, new[] { heroLib, dogLib }, "Hero");
        Assert(repaired.CanPublish && repaired.ResolvedStates.Count == 2, "Repaired controller must be publishable");
    }

    private static void TestReimportDiffAndExplicitRemapRepair()
    {
        SkeletonDescriptorDoc skel = MakeHeroSkeleton();
        var prev = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_idle_1", SourceKey = "Idle", Name = "Idle", SkeletonSignature = skel.Signature, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { ClipId = "clip_walk_2", SourceKey = "Walk", Name = "Walk", SkeletonSignature = skel.Signature, SourceClipIndex = 1 },
            },
        };

        // Reorder preserves ClipId without blocking publish.
        var reordered = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { SourceKey = "Walk", Name = "Walk", SkeletonSignature = skel.Signature, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { SourceKey = "Idle", Name = "Idle", SkeletonSignature = skel.Signature, SourceClipIndex = 1 },
            },
        };
        ReimportApplyResult reorderRes = AnimationLibraryService.ApplyReimportMapping(prev, reordered);
        Assert(reorderRes.CanPublish, "Reorder should not block publish");
        Assert(reorderRes.UpdatedLibrary.Clips[0].ClipId == "clip_walk_2" && reorderRes.UpdatedLibrary.Clips[1].ClipId == "clip_idle_1",
            "ClipIds must survive reorder");

        // Renamed clip blocks publish until explicit manual mapping repairs it.
        var renamed = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { SourceKey = "Idle", Name = "Idle", SkeletonSignature = skel.Signature, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { SourceKey = "Walk_v2", Name = "Walk_v2", SkeletonSignature = skel.Signature, SourceClipIndex = 1 },
            },
        };
        ReimportDiffReport blocked = AnimationLibraryService.ComputeReimportDiff(prev, renamed);
        Assert(blocked.BlocksPublish && blocked.Entries.Any(e => e.Status == ClipReimportStatus.Missing && e.ClipId == "clip_walk_2"),
            "Renamed clip must report Missing and block publish");

        ReimportApplyResult repaired = AnimationLibraryService.ApplyReimportMapping(
            prev, renamed, new Dictionary<string, string> { ["clip_walk_2"] = "Walk_v2" });
        Assert(repaired.CanPublish, "Explicit manual remap must unblock publish");
        Assert(repaired.UpdatedLibrary.Clips[1].ClipId == "clip_walk_2", "Manual remap must preserve ClipId");

        // Duplicate clip names with changed sourceKeys trigger Ambiguous (never guessed by array order).
        var dup = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { SourceKey = "Take0", Name = "Idle", SkeletonSignature = skel.Signature, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { SourceKey = "Take1", Name = "Idle", SkeletonSignature = skel.Signature, SourceClipIndex = 1 },
            },
        };
        ReimportDiffReport ambDiff = AnimationLibraryService.ComputeReimportDiff(prev, dup);
        Assert(ambDiff.BlocksPublish && ambDiff.Entries.Any(e => e.Status == ClipReimportStatus.Ambiguous),
            "Duplicate clip names must flag Ambiguous");
    }

    // -------------------------------------------------------------------------
    // Suite 4: Spec 0276 A2 R2/R3 (clip metadata, slices, locks, reimport preservation, Human/Agent parity, last-good)
    // -------------------------------------------------------------------------
    private static void RunA2ClipEventsSuite()
    {
        TestClipMetadataSaveReopenAndDiagnostics();
        TestHumanAndAgentParityAndLockedTracks();
        TestClipMetadataReimportPreservationAndLastGood();
    }

    private static void TestClipMetadataSaveReopenAndDiagnostics()
    {
        var doc = new AnimationClipMetadataDocument
        {
            DocumentId = "walk.clipmeta",
            ClipId = "clip_a0367517fc58f343",
            SourceGuid = "src-hero",
            ClipName = "Walk",
            SourceDurationSeconds = 1.0f,
            PreviewFps = 30.0f,
            LoopDefault = true,
            LoopSeamDeltaTranslation = 0.05f,
            Slices = { new AnimClipSliceDoc { Id = "sl_stride", Name = "Stride", StartSeconds = 0.1f, EndSeconds = 0.9f, Loop = true } },
            Events =
            {
                new AnimClipEventDoc { Id = "ev_l", TrackName = "footsteps", TimeSeconds = 0.25f, EventId = 10, Name = "FootL" },
                new AnimClipEventDoc { Id = "ev_l_dup", TrackName = "footsteps", TimeSeconds = 0.25f, EventId = 10, Name = "FootLDup" },
            },
        };

        AnimClipValidationReport rep = AnimationClipMetadataDocument.Validate(doc);
        Assert(rep.IsValid, "Duplicate event and loop seam should be advisory warnings, not blocking errors");
        Assert(rep.Warnings.Any(w => w.Field == "duplicateEvent"), "Expected duplicateEvent warning");
        Assert(rep.Warnings.Any(w => w.Field == "loopSeam"), "Expected loopSeam warning");

        string readout = AnimationClipMetadataDocument.FormatTimeReadout(0.5f, 0.0f, 1.0f, 30.0f);
        Assert(readout.Contains("0.500s", StringComparison.Ordinal) && readout.Contains("f15 @ 30fps", StringComparison.Ordinal),
            $"Unexpected readout '{readout}'");

        // Save -> reopen -> save byte-identical parity.
        string tempDir = Path.Combine(Path.GetTempPath(), "atlantis_a2_meta_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "walk.clipmeta.json");
            var s1 = new AnimationClipMetadataSession();
            s1.Open(doc);
            Assert(s1.Save("walk.clipmeta", filePath).Ok, "Initial save failed");
            byte[] b1 = File.ReadAllBytes(filePath);

            var s2 = new AnimationClipMetadataSession();
            AnimationClipMetadataDocument reopened = s2.OpenFile(filePath);
            Assert(reopened.ComputeSemanticHash() == doc.ComputeSemanticHash(), "Semantic hash changed after reopen");
            Assert(s2.Save(reopened.DocumentId).Ok, "Re-save failed");
            byte[] b2 = File.ReadAllBytes(filePath);
            Assert(b1.AsSpan().SequenceEqual(b2), "Save -> reopen -> save must be byte-identical");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestHumanAndAgentParityAndLockedTracks()
    {
        var baseDoc = new AnimationClipMetadataDocument
        {
            DocumentId = "run.clipmeta",
            ClipId = "clip_run",
            ClipName = "Run",
            SourceDurationSeconds = 1.0f,
            PreviewFps = 30.0f,
            LoopDefault = true,
        };

        // Human and AI Agent independently author the exact same footstep events -> identical preview frame & sequence!
        var humanSession = new AnimationClipMetadataSession();
        humanSession.Open(baseDoc);
        var aiSession = new AnimationClipMetadataSession();
        aiSession.Open(baseDoc);

        AnimClipOperation[] ops =
        {
            AnimClipOperation.AddEvent(new AnimClipEventDoc { Id = "ev1", TrackName = "footsteps", TimeSeconds = 0.25f, EventId = 1, Name = "FootL" }),
            AnimClipOperation.AddEvent(new AnimClipEventDoc { Id = "ev2", TrackName = "footsteps", TimeSeconds = 0.75f, EventId = 2, Name = "FootR" }),
        };
        Assert(humanSession.Commit(new AnimClipCommitRequest { DocumentId = "run.clipmeta", ExpectedRevision = 1UL, RequestId = "h1", Actor = AnimActorKind.Human, Operations = ops }).Ok, "Human commit failed");
        Assert(aiSession.Commit(new AnimClipCommitRequest { DocumentId = "run.clipmeta", ExpectedRevision = 1UL, RequestId = "a1", Actor = AnimActorKind.Ai, Operations = ops }).Ok, "AI commit failed");

        AnimationClipMetadataDocument hDoc = humanSession.Read("run.clipmeta")!;
        AnimationClipMetadataDocument aDoc = aiSession.Read("run.clipmeta")!;
        Assert(hDoc.ComputeSemanticHash() == aDoc.ComputeSemanticHash(), "Human and Agent semantic hashes must match");

        AnimClipPreviewFrame hFrame = AnimationClipMetadataSession.EvaluatePreviewFrame(hDoc, 0.80f, previousTimeSeconds: 0.10f);
        AnimClipPreviewFrame aFrame = AnimationClipMetadataSession.EvaluatePreviewFrame(aDoc, 0.80f, previousTimeSeconds: 0.10f);
        Assert(MathF.Abs(hFrame.Seconds - aFrame.Seconds) < 1e-6f && hFrame.FrameIndex == aFrame.FrameIndex, "Preview timestamps must match");
        Assert(hFrame.StepEvents.Select(static e => e.EventId).SequenceEqual(new[] { 1, 2 }) &&
               aFrame.StepEvents.Select(static e => e.EventId).SequenceEqual(new[] { 1, 2 }),
            "Human and Agent preview event sequences must match identically");

        // Human locks "footsteps" track -> AI batch edits to "footsteps" must be rejected atomically with TargetLocked!
        Assert(humanSession.Commit(new AnimClipCommitRequest
        {
            DocumentId = "run.clipmeta",
            ExpectedRevision = 2UL,
            RequestId = "h-lock",
            Actor = AnimActorKind.Human,
            Operations = new[] { AnimClipOperation.SetLock(new AnimClipLockEntry { TargetKind = AnimClipLockTargetKind.EventTrack, TargetId = "footsteps", TrackName = "footsteps", Reason = "Hand-tuned footsteps" }) },
        }).Ok, "Human track lock failed");

        AnimCommitResult aiBlocked = humanSession.Commit(new AnimClipCommitRequest
        {
            DocumentId = "run.clipmeta",
            ExpectedRevision = 3UL,
            RequestId = "ai-overwrite",
            Actor = AnimActorKind.Ai,
            Operations = new[]
            {
                AnimClipOperation.AddEvent(new AnimClipEventDoc { Id = "ev_vfx", TrackName = "vfx", TimeSeconds = 0.5f, EventId = 99 }),
                AnimClipOperation.MoveEvent("ev1", 0.30f),
            },
        });
        Assert(!aiBlocked.Ok && aiBlocked.Diagnostics.Any(d => d.Code == AnimErrorCode.TargetLocked), "AI must be blocked on locked footsteps track");
        Assert(humanSession.Read("run.clipmeta")!.Events.Count == 2, "Failed AI batch must be atomic (ev_vfx rolled back)");

        // AI CAN still author unlocked "vfx" track cleanly.
        AnimCommitResult aiUnlocked = humanSession.Commit(new AnimClipCommitRequest
        {
            DocumentId = "run.clipmeta",
            ExpectedRevision = 3UL,
            RequestId = "ai-vfx",
            Actor = AnimActorKind.Ai,
            Operations = new[] { AnimClipOperation.AddEvent(new AnimClipEventDoc { Id = "ev_vfx", TrackName = "vfx", TimeSeconds = 0.5f, EventId = 99 }) },
        });
        Assert(aiUnlocked.Ok && humanSession.Read("run.clipmeta")!.Events.Count == 3, "AI should succeed on unlocked track");
    }

    private static void TestClipMetadataReimportPreservationAndLastGood()
    {
        var meta = new AnimationClipMetadataDocument
        {
            DocumentId = "walk.clipmeta",
            ClipId = "clip_walk_stable",
            SourceGuid = "src-hero",
            ClipName = "Walk",
            SourceDurationSeconds = 1.2f,
            PreviewFps = 30.0f,
            Slices = { new AnimClipSliceDoc { Id = "s1", Name = "Main", StartSeconds = 0.0f, EndSeconds = 1.1f } },
            Events =
            {
                new AnimClipEventDoc { Id = "e1", TrackName = "footsteps", TimeSeconds = 0.3f, EventId = 1 },
                new AnimClipEventDoc { Id = "e2", TrackName = "footsteps", TimeSeconds = 1.05f, EventId = 2 },
            },
            Locks = { new AnimClipLockEntry { TargetKind = AnimClipLockTargetKind.EventTrack, TargetId = "footsteps", TrackName = "footsteps" } },
        };

        // Reimport swaps clip order and keeps duration >= 1.2s -> preserves all markers & locks with 0 blockers!
        var reorderedLib = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_other", Name = "Idle", DurationSeconds = 2.0f, SourceClipIndex = 0 },
                new AnimationLibraryClipDoc { ClipId = "clip_walk_stable", Name = "Walk_Renamed", DurationSeconds = 1.5f, SourceClipIndex = 1 },
            },
        };
        ClipMetadataReimportResult okReimport = AnimationClipMetadataDocument.ReconcileClipMetadataWithLibrary(meta, reorderedLib);
        Assert(okReimport.ClipFound && !okReimport.BlocksPublish, "Reordered compatible reimport must preserve markers cleanly");
        Assert(okReimport.UpdatedMetadata.Events.Count == 2 && okReimport.UpdatedMetadata.Locks.Count == 1 && okReimport.UpdatedMetadata.ClipName == "Walk_Renamed",
            "Reimport must preserve events and locks");

        // Reimport shrinks duration to 0.8s -> preserves e2/s1 (never deletes!) and blocks publish with diagnostics!
        var shrunkLib = new AnimationLibraryDocument
        {
            SourceGuid = "src-hero",
            Clips = { new AnimationLibraryClipDoc { ClipId = "clip_walk_stable", Name = "Walk", DurationSeconds = 0.8f, SourceClipIndex = 0 } },
        };
        ClipMetadataReimportResult shrunk = AnimationClipMetadataDocument.ReconcileClipMetadataWithLibrary(meta, shrunkLib);
        Assert(shrunk.ClipFound && shrunk.BlocksPublish && shrunk.UpdatedMetadata.Events.Count == 2,
            "Shrunk reimport must preserve markers while flagging out-of-bounds blockers");
        Assert(shrunk.Diagnostics.Any(d => d.ObjectId == "e2") && shrunk.Diagnostics.Any(d => d.ObjectId == "s1"),
            "Out-of-bounds event and slice must be diagnosed by ID");

        // Invalid draft must NEVER corrupt LastGoodDocument!
        var sess = new AnimationClipMetadataSession();
        sess.Open(meta);
        ulong goodRev = sess.GetLastGoodRevision("walk.clipmeta");
        Assert(goodRev == 1UL && sess.ReadLastGood("walk.clipmeta") is not null, "Initial valid doc must populate LastGood");
        AnimCommitResult badDraft = sess.Commit(new AnimClipCommitRequest
        {
            DocumentId = "walk.clipmeta",
            ExpectedRevision = 1UL,
            RequestId = "bad-draft",
            AllowInvalidDraft = true,
            Operations = new[] { AnimClipOperation.AddEvent(new AnimClipEventDoc { Id = "ev_oob", TrackName = "fx", TimeSeconds = 9.9f, EventId = 7 }) },
        });
        Assert(badDraft.Ok && !sess.TryApplyPublish("walk.clipmeta", out _), "Invalid draft must fail Apply/Publish");
        Assert(sess.GetLastGoodRevision("walk.clipmeta") == goodRev && sess.ReadLastGood("walk.clipmeta")!.Events.Count == 2,
            "Invalid draft must not overwrite LastGoodDocument");
    }

    // -------------------------------------------------------------------------
    // Suite 5: Spec 0277 A3 R1-R3 (compiler, override map, binding, package, Engine loader, simulator parity, CLI)
    // -------------------------------------------------------------------------
    private static void RunA3ControllerPipelineSuite(string? cliDll)
    {
        TestLocomotionTemplatePackageAndMultiEntityRuntime();
        TestOverrideMapSameSkeletonAndShortClipExitTime();
        TestBindingDiagnosticsAndCompilerWarnings();
        TestSimulatorVsAnimatorHostParity();
        if (!string.IsNullOrWhiteSpace(cliDll))
            TestAnimationCliStandaloneAndLoopback(cliDll);
    }

    private static AnimationLibraryDocument MakeA3Library() => new()
    {
        SourceGuid = "src-hero-a3",
        Skeleton = new SkeletonDescriptorDoc { SkeletonId = "hero", Signature = "humanoid_v1" },
        Clips =
        {
            new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
            new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
            new AnimationLibraryClipDoc { ClipId = "clip_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1", LoopDefault = true },
            new AnimationLibraryClipDoc { ClipId = "clip_atk_long", SourceKey = "AttackLong", Name = "AttackLong", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1", LoopDefault = false },
            new AnimationLibraryClipDoc { ClipId = "clip_atk_fast", SourceKey = "AttackFast", Name = "AttackFast", DurationSeconds = 0.4f, SkeletonSignature = "humanoid_v1", LoopDefault = false },
            new AnimationLibraryClipDoc { ClipId = "clip_alien", SourceKey = "AlienRun", Name = "AlienRun", DurationSeconds = 0.6f, SkeletonSignature = "quadruped_v1", LoopDefault = true },
        },
    };

    private static void TestLocomotionTemplatePackageAndMultiEntityRuntime()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate(
            "hero_locomotion", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

        EntityGuid e1 = EntityGuid.Parse("27700001-0000-4000-8000-000000000001");
        EntityGuid e2 = EntityGuid.Parse("27700001-0000-4000-8000-000000000002");
        var bindings = new[]
        {
            new AnimatorBindingDocument
            {
                BindingId = "bind_e1", EntityGuid = e1.ToString(), ControllerId = "hero_locomotion",
                SkeletonSignature = "humanoid_v1", PartEntityGuids = { e1.ToString() },
            },
            new AnimatorBindingDocument
            {
                BindingId = "bind_e2", EntityGuid = e2.ToString(), ControllerId = "hero_locomotion",
                SkeletonSignature = "humanoid_v1", PartEntityGuids = { e2.ToString() },
                DefaultFloatOverrides = { ["Speed"] = 3.5f },
            },
        };

        string pkgDir = Path.Combine(Path.GetTempPath(), "atlantis_a3_pkg_" + Guid.NewGuid().ToString("N"));
        try
        {
            AnimationPackageBuildResult pkg = AnimationControllerCompiler.BuildPackage(
                pkgDir, new[] { ctrl }, new[] { lib }, bindings: bindings);
            Assert(pkg.Ok && pkg.Manifest is not null && File.Exists(pkg.ManifestPath), "Standalone package build must succeed");
            Assert(pkg.Manifest!.Controllers.Count == 1 && pkg.Manifest.Bindings.Count == 2, "Package manifest counts mismatch");

            // Load purely via Atlantis.Engine.AnimationGraphLoader (zero Authoring dependency!).
            LoadedAnimationPackageBinding b1 = AnimationGraphLoader.LoadPackageBinding(pkgDir, e1.ToString());
            LoadedAnimationPackageBinding b2 = AnimationGraphLoader.LoadPackageBinding(pkgDir, e2.ToString());
            Assert(b1.Graph.States.Count == 3 && b2.Graph.States.Count == 3, "Loaded graphs must have 3 locomotion states");

            var world = new HeadlessWorldView();
            world.SeedEntity(e1, TransformData.Identity, active: true);
            world.SeedEntity(e2, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            foreach (EntityGuid ent in new[] { e1, e2 })
            {
                anims.RegisterClip(ent, new AnimationClipInfo("Idle", 1.0f, true, 2u));
                anims.RegisterClip(ent, new AnimationClipInfo("Walk", 0.8f, true, 2u));
                anims.RegisterClip(ent, new AnimationClipInfo("Run", 0.5f, true, 2u));
            }

            var host = new AnimatorHost();
            var e1States = new List<string>();
            var e2States = new List<string>();
            var mod = new DelegateModule(
                onStart: _ =>
                {
                    b1.AttachAndApplyDefaults(host, e1);
                    b2.AttachAndApplyDefaults(host, e2);
                },
                onFixed: (ctx, dt) =>
                {
                    if (ctx.TickCount == 5UL) host.SetFloat(e1, "Speed", 1.5f);
                    if (ctx.TickCount == 10UL) host.SetFloat(e1, "Speed", 4.0f);
                    host.Step(ctx, dt);
                    host.TryGetState(e1, out AnimatorSnapshot s1);
                    host.TryGetState(e2, out AnimatorSnapshot s2);
                    e1States.Add(b1.Graph.States[s1.StateIndex].Name);
                    e2States.Add(b2.Graph.States[s2.StateIndex].Name);
                });

            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 1.0f / 60.0f, 15, Array.Empty<InputReplayEvent>()), animations: anims);
            // e1 stays Idle for ticks 0..4, enters Walk on tick 5, enters Run on tick 10.
            Assert(e1States[0] == "Idle" && e1States[4] == "Idle" && e1States[5] == "Walk" && e1States[10] == "Run",
                $"Unexpected e1 locomotion progression: {string.Join(",", e1States)}");
            // e2 had DefaultFloatOverrides Speed=3.5 -> independently transitions Idle(0) -> Walk(1) -> Run(2) while e1 is still Idle!
            Assert(e2States[0] == "Idle" && e2States[1] == "Walk" && e2States[2] == "Run" && e1States[2] == "Idle",
                $"Multi-entity isolation failed: e1={string.Join(",", e1States.Take(4))} e2={string.Join(",", e2States.Take(4))}");
        }
        finally
        {
            if (Directory.Exists(pkgDir)) Directory.Delete(pkgDir, recursive: true);
        }
    }

    private static void TestOverrideMapSameSkeletonAndShortClipExitTime()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        var ctrl = new AnimationControllerDocument
        {
            DocumentId = "combat_ctrl",
            SkeletonSignature = "humanoid_v1",
            DefaultStateId = "st_attack",
            States =
            {
                new AnimStateDoc { Id = "st_attack", Name = "Attack", ClipId = "clip_atk_long", ClipRef = "AttackLong", Loop = false, Speed = 1.0f },
                new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = "clip_idle", ClipRef = "Idle", Loop = true, Speed = 1.0f },
            },
            Transitions =
            {
                new AnimTransitionDoc
                {
                    Id = "tr_done", FromStateId = "st_attack", ToStateId = "st_idle",
                    HasExitTime = true, ExitTimeNormalized = 0.8f, BlendDurationSeconds = 0.05f,
                },
            },
        };

        var fastOverride = new AnimatorOverrideMapDocument
        {
            OverrideId = "fast_dagger",
            BaseControllerId = "combat_ctrl",
            SkeletonSignature = "humanoid_v1",
            Entries = { new AnimClipOverrideEntry { StateId = "st_attack", TargetClipId = "clip_atk_fast", TargetClipRef = "AttackFast" } },
        };

        AnimationCompileResult ovCompiled = AnimationControllerCompiler.Compile(ctrl, new[] { lib }, fastOverride);
        Assert(ovCompiled.Ok && ovCompiled.Compiled!.States[0].ClipName == "AttackFast", "Override map must swap AttackLong -> AttackFast");

        var script = new AnimationInputScript { ScriptId = "ov_exit", FixedDeltaSeconds = 0.1f, TickCount = 12UL };
        AnimSimResult baseSim = AnimationControllerSimulator.Simulate(ctrl, script, libraries: new[] { lib });
        AnimSimResult ovSim = AnimationControllerSimulator.Simulate(ctrl, script, libraries: new[] { lib }, overrideMap: fastOverride);
        Assert(baseSim.Ok && ovSim.Ok, "Base and overridden simulations must succeed");

        ulong baseExitTick = baseSim.Ticks.First(static t => t.ActiveStateId == "st_idle").Tick;
        ulong ovExitTick = ovSim.Ticks.First(static t => t.ActiveStateId == "st_idle").Tick;
        Assert(ovExitTick < baseExitTick && ovExitTick == 4UL && baseExitTick == 8UL,
            $"Short overridden clip (0.4s) must hit normalized ExitTime 0.8 earlier than base (1.0s): ov={ovExitTick}, base={baseExitTick}");

        // Cross-skeleton override must be refused.
        var badOverride = new AnimatorOverrideMapDocument
        {
            OverrideId = "alien_bad", BaseControllerId = "combat_ctrl", SkeletonSignature = "quadruped_v1",
            Entries = { new AnimClipOverrideEntry { StateId = "st_attack", TargetClipId = "clip_alien", TargetClipRef = "AlienRun" } },
        };
        AnimationCompileResult badRes = AnimationControllerCompiler.Compile(ctrl, new[] { lib }, badOverride);
        Assert(!badRes.Ok && badRes.Errors.Any(e => e.Field == "skeletonSignature"), "Cross-skeleton override must be rejected");
    }

    private static void TestBindingDiagnosticsAndCompilerWarnings()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        var ctrl = new AnimationControllerDocument
        {
            DocumentId = "warn_ctrl",
            SkeletonSignature = "humanoid_v1",
            DefaultStateId = "st_a",
            Parameters = { new AnimParameterDoc { Id = "p_go", Name = "Go", Kind = AnimParamKind.Bool } },
            States =
            {
                new AnimStateDoc { Id = "st_a", Name = "A", ClipId = "clip_idle", ClipRef = "Idle" },
                new AnimStateDoc { Id = "st_b", Name = "B", ClipId = "clip_walk", ClipRef = "Walk" },
                new AnimStateDoc { Id = "st_dead", Name = "Orphan", ClipId = "clip_run", ClipRef = "Run" },
            },
            Transitions =
            {
                new AnimTransitionDoc { Id = "tr_uncond", FromStateId = "st_a", ToStateId = "st_b", Priority = 1 },
                new AnimTransitionDoc { Id = "tr_shadowed", FromStateId = "st_a", ToStateId = "st_b", Priority = 2, Conditions = { new AnimConditionDoc { ParamId = "p_go", Op = AnimConditionOp.IsTrue } } },
            },
        };

        AnimationCompileResult res = AnimationControllerCompiler.Compile(ctrl, new[] { lib });
        Assert(res.Ok, "Unreachable and shadowed warnings must be advisory");
        Assert(res.Warnings.Any(w => w.ObjectId == "st_dead" && w.Field == "unreachable"), "Expected unreachable state warning");
        Assert(res.Warnings.Any(w => w.ObjectId == "tr_shadowed" && w.Field == "shadowed"), "Expected shadowed transition warning");

        // Binding errors pinpoint exact EntityGuid + field.
        string badEnt = "27700099-0000-4000-8000-000000000099";
        var badBinding = new AnimatorBindingDocument
        {
            BindingId = "b_bad",
            EntityGuid = badEnt,
            ControllerId = "warn_ctrl",
            SkeletonSignature = "quadruped_v1",
            DefaultFloatOverrides = { ["Go"] = 1.0f },
        };
        IReadOnlyList<AnimDiagnostic> bDiags = AnimationControllerCompiler.ValidateBinding(badBinding, ctrl, new[] { lib });
        Assert(bDiags.Any(d => d.ObjectId == badEnt && d.Field == "partEntityGuids"), "Missing partEntityGuids must pinpoint EntityGuid");
        Assert(bDiags.Any(d => d.ObjectId == badEnt && d.Field == "skeletonSignature"), "Mismatched skeleton must pinpoint EntityGuid");
        Assert(bDiags.Any(d => d.ObjectId == badEnt && d.Field == "defaultFloatOverrides.Go"), "Type-mismatched override must pinpoint EntityGuid + field");
    }

    private static void TestSimulatorVsAnimatorHostParity()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate(
            "parity_ctrl", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        ctrl.Parameters.Add(new AnimParameterDoc { Id = "p_hit", Name = "Hit", Kind = AnimParamKind.Trigger });
        ctrl.States.Add(new AnimStateDoc { Id = "st_hit", Name = "Hit", ClipId = "clip_atk_fast", ClipRef = "AttackFast", Loop = false, Speed = 1.0f });
        ctrl.Transitions.Add(new AnimTransitionDoc
        {
            Id = "tr_any_hit", FromStateId = AnimTransitionDoc.AnyStateId, ToStateId = "st_hit", Priority = 0,
            Conditions = { new AnimConditionDoc { ParamId = "p_hit", Op = AnimConditionOp.Triggered } },
        });
        ctrl.Transitions.Add(new AnimTransitionDoc
        {
            Id = "tr_hit_done", FromStateId = "st_hit", ToStateId = "st_idle", HasExitTime = true, ExitTimeNormalized = 1.0f,
        });

        var clipMeta = new AnimationClipMetadataDocument
        {
            DocumentId = "walk.clipmeta", ClipId = "clip_walk", ClipName = "Walk", SourceDurationSeconds = 0.8f,
            Events = { new AnimClipEventDoc { Id = "ev_step", TrackName = "footsteps", TimeSeconds = 0.4f, EventId = 77, Payload = 3 } },
        };

        var script = new AnimationInputScript
        {
            ScriptId = "parity_script",
            FixedDeltaSeconds = 0.1f,
            TickCount = 20UL,
            Events =
            {
                new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 1.5f },
                new AnimInputEvent { Tick = 9UL, Action = AnimInputActionKind.SetTrigger, TargetName = "Hit" },
                new AnimInputEvent { Tick = 11UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 0.0f },
            },
        };

        AnimationCompileResult compiled = AnimationControllerCompiler.Compile(ctrl, new[] { lib }, clipMetadata: new[] { clipMeta });
        Assert(compiled.Ok && compiled.Compiled is not null, "Parity controller must compile");
        AnimSimResult sim = AnimationControllerSimulator.Simulate(ctrl, script, libraries: new[] { lib }, clipMetadata: new[] { clipMeta });
        Assert(sim.Ok && sim.Ticks.Count == 20, "Simulator must produce 20 ticks");

        // Run identical graph & inputs on Atlantis.Engine.AnimatorHost.
        AnimationGraph graph = AnimationGraphLoader.LoadCompiledJson(compiled.Compiled!.Serialize());
        EntityGuid e = EntityGuid.Parse("27700005-0000-4000-8000-000000000005");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Idle", 1.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Walk", 0.8f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Run", 0.5f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("AttackFast", 0.4f, false, 2u));

        var host = new AnimatorHost();
        var recorder = new AnimatorTraceRecorder(capacity: 64, entityFilter: e);
        host.TraceRecorder = recorder;
        int evCursor = 0;
        var mod = new DelegateModule(
            onStart: _ => host.Attach(e, graph),
            onFixed: (ctx, dt) =>
            {
                while (evCursor < script.Events.Count && script.Events[evCursor].Tick == ctx.TickCount)
                {
                    AnimInputEvent ev = script.Events[evCursor++];
                    if (ev.Action == AnimInputActionKind.SetFloat) host.SetFloat(e, ev.TargetName, ev.FloatValue);
                    else if (ev.Action == AnimInputActionKind.SetTrigger) host.SetTrigger(e, ev.TargetName);
                }
                host.Step(ctx, dt);
            });

        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.1f, 20, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(recorder.Count == 20, "Host trace must contain 20 entries");

        int totalClipEvents = 0;
        for (int i = 0; i < 20; ++i)
        {
            AnimSimTickSnapshot s = sim.Ticks[i];
            AnimatorTickTraceEntry h = recorder[i];
            string hostStateName = graph.States[h.ToStateIndex].Name;
            Assert(s.ActiveStateName == hostStateName, $"Tick {i} state mismatch: sim={s.ActiveStateName} host={hostStateName}");
            Assert(MathF.Abs(s.NormalizedTime - h.NormalizedTime) < 1e-4f, $"Tick {i} normTime mismatch: sim={s.NormalizedTime} host={h.NormalizedTime}");
            Assert(s.FiredEvents.Select(static x => x.EventId).SequenceEqual(h.EmittedEvents.Select(static x => x.EventId)),
                $"Tick {i} events mismatch");
            totalClipEvents += s.FiredEvents.Count;
        }
        Assert(totalClipEvents >= 1, "Merged A2 clip footstep event (77) must fire identically in simulator and runtime host");
    }

    private static void TestAnimationCliStandaloneAndLoopback(string cliDll)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_a3_cli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            AnimationLibraryDocument lib = MakeA3Library();
            AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate(
                "cli_ctrl", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

            string libPath = Path.Combine(tmpDir, "hero.animlib.json");
            string ctrlPath = Path.Combine(tmpDir, "cli_ctrl.animcontroller.json");
            string compiledPath = Path.Combine(tmpDir, "out", "cli_ctrl.animcompiled.json");
            string pkgOutDir = Path.Combine(tmpDir, "pkg");
            string scriptPath = Path.Combine(tmpDir, "sim.script.json");

            File.WriteAllText(libPath, lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(ctrlPath, ctrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(scriptPath, new AnimationInputScript
            {
                ScriptId = "cli_sim", FixedDeltaSeconds = 0.1f, TickCount = 6UL,
                Events = { new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 2.0f } },
            }.Serialize(), new UTF8Encoding(false));

            var (rcVal, outVal) = RunCli(cliDll, "validate", ctrlPath, "--library", libPath);
            Assert(rcVal == 0 && outVal.Contains("\"ok\":true", StringComparison.Ordinal), $"CLI validate failed: {outVal}");

            var (rcComp, outComp) = RunCli(cliDll, "compile", ctrlPath, "--library", libPath, "--out", compiledPath);
            Assert(rcComp == 0 && File.Exists(compiledPath), $"CLI compile failed: {outComp}");

            var (rcPkg, outPkg) = RunCli(cliDll, "package", "--dir", tmpDir, "--out", pkgOutDir);
            Assert(rcPkg == 0 && File.Exists(Path.Combine(pkgOutDir, "anim_package.manifest.json")), $"CLI package failed: {outPkg}");

            var (rcSim, outSim) = RunCli(cliDll, "simulate", ctrlPath, "--library", libPath, "--script", scriptPath);
            Assert(rcSim == 0 && outSim.Contains("\"Walk\"", StringComparison.Ordinal), $"CLI simulate failed: {outSim}");

            // Loopback --session attach against live AnimationAuthoringServer!
            var session = new AnimationAuthoringSession();
            session.Open(ctrl, ctrlPath);
            string sessionFile = Path.Combine(tmpDir, "anim-session.json");
            using var server = new AnimationAuthoringServer(session, tmpDir, sessionFile) { LibrariesProvider = () => new[] { lib } };

            var (rcDesc, outDesc) = RunCli(cliDll, "describe", "--session", sessionFile);
            Assert(rcDesc == 0 && outDesc.Contains("cli_ctrl", StringComparison.Ordinal), $"CLI loopback describe failed: {outDesc}");

            string opsPath = Path.Combine(tmpDir, "ops.json");
            File.WriteAllText(opsPath, JsonSerializer.Serialize(new[]
            {
                AnimOperation.SetTransitionField("tr_idle_walk", "blendDurationSeconds", "0.22"),
            }, AnimationControllerDocument.JsonOptions), new UTF8Encoding(false));

            var (rcCommit, outCommit) = RunCli(cliDll, "commit", "--session", sessionFile, "--doc", "cli_ctrl", "--expected", "1", "--request-id", "cli-r1", "--ops", opsPath);
            Assert(rcCommit == 0 && outCommit.Contains("\"revision\":2", StringComparison.Ordinal), $"CLI loopback commit failed: {outCommit}");
            Assert(MathF.Abs(session.Read("cli_ctrl")!.Transitions[0].BlendDurationSeconds - 0.22f) < 1e-4f, "CLI loopback commit must mutate live session");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static (int ExitCode, string Stdout) RunCli(string cliDll, params string[] cliArgs)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        using Process proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        if (proc.ExitCode != 0 && string.IsNullOrEmpty(stdout)) stdout = stderr;
        return (proc.ExitCode, stdout);
    }

    // -------------------------------------------------------------------------
    // Suite 6: Spec 0279 A4 R1-R3 (1D BlendTree Move, shared gait phase, master-track footsteps, pose submission, A/B compare)
    // -------------------------------------------------------------------------
    private static void RunA4ContinuousLocomotionSuite(string? cliDll)
    {
        TestContinuousMoveTemplateHysteresisAndFootsteps();
        TestDominantChildEventsCrossfadeAndAbiGuard();
        TestBlend1DSimulatorVsHostParityAndABCompare(cliDll);
        TestBlend1DAuthoringValidationAndSelectiveUndo();
    }

    private static void TestContinuousMoveTemplateHysteresisAndFootsteps()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            "hero_move_1d", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

        string pkgDir = Path.Combine(Path.GetTempPath(), "atlantis_a4_pkg_" + Guid.NewGuid().ToString("N"));
        try
        {
            AnimationPackageBuildResult pkg = AnimationControllerCompiler.BuildPackage(pkgDir, new[] { ctrl }, new[] { lib });
            Assert(pkg.Ok, "Continuous locomotion package build must succeed");
            AnimationGraph graph = AnimationGraphLoader.LoadPackageController(pkgDir, "hero_move_1d");
            Assert(graph.HasBlend1D && graph.States.Count == 2, "Loaded graph must expose Blend1D Move state");

            EntityGuid hero = EntityGuid.Parse("27800001-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(hero, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(hero, new AnimationClipInfo("Idle", 1.0f, true, 2u));
            anims.RegisterClip(hero, new AnimationClipInfo("Walk", 0.8f, true, 2u));
            anims.RegisterClip(hero, new AnimationClipInfo("Run", 0.5f, true, 2u));

            var host = new AnimatorHost();
            var footsteps = new List<(ulong Tick, int EventId)>();
            float[] weightsAt3 = new float[2];
            AnimationPoseCommand cmdAt3 = default;
            string stateAt008FromIdle = string.Empty;
            string stateAt008FromMove = string.Empty;
            string stateAt002 = string.Empty;

            var mod = new DelegateModule(
                onStart: _ => host.Attach(hero, graph),
                onFixed: (ctx, dt) =>
                {
                    // Hysteresis test: 0.08 from Idle stays Idle; 3.0 enters Move at 50/50 Walk/Run; 0.08 stays Move; 0.02 returns Idle.
                    if (ctx.TickCount == 1UL) host.SetFloat(hero, "Speed", 0.08f);
                    else if (ctx.TickCount == 3UL) host.SetFloat(hero, "Speed", 3.0f);
                    else if (ctx.TickCount == 25UL) host.SetFloat(hero, "Speed", 0.08f);
                    else if (ctx.TickCount == 28UL) host.SetFloat(hero, "Speed", 0.02f);

                    host.Step(ctx, dt);
                    host.TryGetState(hero, out AnimatorSnapshot snap);
                    string stName = graph.States[snap.StateIndex].Name;
                    if (ctx.TickCount == 2UL) stateAt008FromIdle = stName;
                    if (ctx.TickCount == 15UL)
                    {
                        Assert(host.TryGetBlend1DWeights(hero, weightsAt3, out int cc) && cc == 2, "Move must report 2 Blend1D weights");
                        Assert(anims.TryGetLastPoseCommand(hero, out cmdAt3), "Pose command must be submitted for Move");
                    }
                    if (ctx.TickCount == 26UL) stateAt008FromMove = stName;
                    if (ctx.TickCount == 29UL) stateAt002 = stName;

                    foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>())
                        footsteps.Add((ctx.TickCount, ev.EventId));
                });

            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 32, Array.Empty<InputReplayEvent>()), animations: anims);

            Assert(stateAt008FromIdle == "Idle", $"Low-speed hysteresis failed from Idle: got {stateAt008FromIdle}");
            Assert(stateAt008FromMove == "Move", $"Low-speed hysteresis failed from Move: got {stateAt008FromMove}");
            Assert(stateAt002 == "Idle", $"Speed=0.02 must return to Idle: got {stateAt002}");

            // At Speed=3.0 (midpoint of 1.5 and 4.5), Walk and Run weights are exactly 0.5 / 0.5 and ForceDynamicPath is true!
            Assert(MathF.Abs(weightsAt3[0] - 0.5f) < 1e-4f && MathF.Abs(weightsAt3[1] - 0.5f) < 1e-4f,
                $"Expected 0.5/0.5 weights at Speed=3.0, got {weightsAt3[0]}/{weightsAt3[1]}");
            Assert(cmdAt3.SampleCount == 2 && cmdAt3.ForceDynamicPath &&
                   MathF.Abs(cmdAt3.Sample0.Weight - 0.5f) < 1e-4f && MathF.Abs(cmdAt3.Sample1.Weight - 0.5f) < 1e-4f,
                $"Expected 2-sample dynamic pose command at 50/50 blend, got count={cmdAt3.SampleCount}");
            // Shared phase alignment: Walk(0.8s) and Run(0.5s) sample times share identical normalized phase!
            float walkNorm = cmdAt3.Sample0.TimeSeconds / 0.8f;
            float runNorm = cmdAt3.Sample1.TimeSeconds / 0.5f;
            Assert(MathF.Abs(walkNorm - runNorm) < 1e-4f, $"Shared gait phase desynced: walk={walkNorm}, run={runNorm}");

            // Single footstep per stride (alternating 1, 2, 1, 2, never two footsteps on the same tick).
            Assert(footsteps.Count >= 2, $"Expected >= 2 footsteps across Move cycles, got {footsteps.Count}");
            for (int i = 1; i < footsteps.Count; ++i)
                Assert(footsteps[i].Tick != footsteps[i - 1].Tick && footsteps[i].EventId != footsteps[i - 1].EventId,
                    "Duplicate footstep emitted during 50/50 Walk/Run blend!");
        }
        finally
        {
            if (Directory.Exists(pkgDir)) Directory.Delete(pkgDir, recursive: true);
        }
    }

    private static void TestDominantChildEventsCrossfadeAndAbiGuard()
    {
        var gb = new AnimationGraphBuilder();
        AnimationParamId pSpeed = gb.AddFloat("Speed", 0.0f);
        AnimationStateId stIdle = gb.AddState("Idle", "Idle", loop: true, isDefault: true);
        AnimationStateId stMove = gb.AddBlend1DState(
            "Move", pSpeed,
            new[]
            {
                new AnimationBlend1DChild("Walk", 1.5f, Events: new[] { new AnimationTimelineEventDef(0.5f, 10) }),
                new AnimationBlend1DChild("Run", 4.5f, Events: new[] { new AnimationTimelineEventDef(0.5f, 20) }),
            },
            loop: true, speed: 1.0f, syncNormalizedPhase: true,
            eventSource: AnimationEventSourceMode.DominantChildOnly);
        gb.AddTransition(stIdle, stMove, blendDurationSeconds: 0.2f, conditions: AnimationCondition.Greater(pSpeed, 0.1f));
        AnimationGraph graph = gb.Build();

        EntityGuid e = EntityGuid.Parse("27800002-0000-4000-8000-000000000002");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Idle", 1.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Walk", 0.8f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Run", 0.5f, true, 2u));

        // 1. Legacy host (C ABI < 1.14 / SupportsPoseSubmission == false) fails fast with clear version error!
        anims.SupportsPoseSubmission = false;
        var hostLegacy = new AnimatorHost();
        bool caughtAbi = false;
        try
        {
            var modBad = new DelegateModule(onStart: _ => hostLegacy.Attach(e, graph), onFixed: (ctx, dt) => hostLegacy.Step(ctx, dt));
            ReplayRunner.RunHeadless(modBad, world, new InputReplay(TestScene, 0.05f, 2, Array.Empty<InputReplayEvent>()), animations: anims);
        }
        catch (NotSupportedException ex) when (ex.Message.Contains("1.14", StringComparison.Ordinal))
        {
            caughtAbi = true;
        }
        Assert(caughtAbi, "Blend1D graph must fail fast on hosts lacking C ABI >= 1.14");

        // 2. With C ABI >= 1.14, Idle -> Move(Speed=3.5) crossfade emits 3 blended samples summing to 1.0, and DominantChildOnly fires ONLY Run(20)!
        anims.SupportsPoseSubmission = true;
        var host = new AnimatorHost();
        AnimationPoseCommand crossfadeCmd = default;
        var firedIds = new List<int>();
        var mod = new DelegateModule(
            onStart: _ => host.Attach(e, graph),
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 1UL) host.SetFloat(e, pSpeed, 3.5f); // Run weight = (3.5-1.5)/3 = 0.667 > Walk 0.333
                host.Step(ctx, dt);
                if (ctx.TickCount == 2UL) anims.TryGetLastPoseCommand(e, out crossfadeCmd);
                foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>()) firedIds.Add(ev.EventId);
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 16, Array.Empty<InputReplayEvent>()), animations: anims);

        float weightSum = 0.0f;
        for (int i = 0; i < crossfadeCmd.SampleCount; ++i) weightSum += crossfadeCmd.GetSample(i).Weight;
        Assert(crossfadeCmd.SampleCount == 3 && MathF.Abs(weightSum - 1.0f) < 1e-4f,
            $"Idle->Move crossfade must submit 3 samples summing to 1.0, got count={crossfadeCmd.SampleCount} sum={weightSum}");
        Assert(firedIds.Count >= 1 && firedIds.All(static id => id == 20),
            $"DominantChildOnly at Speed=3.5 must emit only Run(20), got [{string.Join(",", firedIds)}]");
    }

    private static void TestBlend1DSimulatorVsHostParityAndABCompare(string? cliDll)
    {
        AnimationLibraryDocument lib = MakeA3Library();
        AnimationControllerDocument docA = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            "ab_move", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

        var script = new AnimationInputScript
        {
            ScriptId = "speed_ramp",
            FixedDeltaSeconds = 0.05f,
            TickCount = 30UL,
            Events =
            {
                new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 1.5f },
                new AnimInputEvent { Tick = 10UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 3.0f },
                new AnimInputEvent { Tick = 20UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 4.5f },
            },
        };

        AnimationCompileResult comp = AnimationControllerCompiler.Compile(docA, new[] { lib });
        Assert(comp.Ok && comp.Compiled is not null, "Continuous Move controller must compile");
        AnimSimResult sim = AnimationControllerSimulator.Simulate(docA, script, libraries: new[] { lib });
        Assert(sim.Ok && sim.Ticks.Count == 30, "Simulator must produce 30 ticks");

        // Compare tick-by-tick against Atlantis.Engine.AnimatorHost!
        AnimationGraph graph = AnimationGraphLoader.LoadCompiledJson(comp.Compiled!.Serialize());
        EntityGuid e = EntityGuid.Parse("27800003-0000-4000-8000-000000000003");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Idle", 1.0f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Walk", 0.8f, true, 2u));
        anims.RegisterClip(e, new AnimationClipInfo("Run", 0.5f, true, 2u));

        var host = new AnimatorHost();
        var rec = new AnimatorTraceRecorder(capacity: 64, entityFilter: e);
        host.TraceRecorder = rec;
        int cur = 0;
        var mod = new DelegateModule(
            onStart: _ => host.Attach(e, graph),
            onFixed: (ctx, dt) =>
            {
                while (cur < script.Events.Count && script.Events[cur].Tick == ctx.TickCount)
                {
                    AnimInputEvent ev = script.Events[cur++];
                    if (ev.Action == AnimInputActionKind.SetFloat) host.SetFloat(e, ev.TargetName, ev.FloatValue);
                }
                host.Step(ctx, dt);
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 30, Array.Empty<InputReplayEvent>()), animations: anims);
        Assert(rec.Count == 30, "Host trace must contain 30 ticks");
        for (int i = 0; i < 30; ++i)
        {
            AnimSimTickSnapshot s = sim.Ticks[i];
            AnimatorTickTraceEntry h = rec[i];
            Assert(s.ActiveStateName == graph.States[h.ToStateIndex].Name, $"Tick {i} state mismatch");
            Assert(MathF.Abs(s.NormalizedTime - h.NormalizedTime) < 1e-4f, $"Tick {i} phase mismatch: sim={s.NormalizedTime} host={h.NormalizedTime}");
            Assert(s.FiredEvents.Select(static x => x.EventId).SequenceEqual(h.EmittedEvents.Select(static x => x.EventId)), $"Tick {i} events mismatch");
        }

        // A/B compare: shift Run threshold from 4.5 -> 3.5 -> verify deterministic weight/phase diffs & 0 duplicate events!
        AnimationControllerDocument docB = docA.Clone();
        docB.States[1].BlendChildren[1].Threshold = 3.5f;
        AnimSimCompareReport cmp = AnimationControllerSimulator.Compare(docA, docB, script, libraries: new[] { lib });
        Assert(cmp.Ok && cmp.TotalTicks == 30 && cmp.MaxWeightDelta > 0.2f && cmp.TickDiffs.Count > 0,
            $"A/B compare must detect weight/phase diffs (maxWeight={cmp.MaxWeightDelta}, diffs={cmp.TickDiffs.Count})");
        Assert(cmp.DuplicateEventTicksA.Count == 0 && cmp.DuplicateEventTicksB.Count == 0, "Zero duplicate footstep ticks expected");

        if (!string.IsNullOrWhiteSpace(cliDll))
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_a4_cli_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string pathA = Path.Combine(tmpDir, "a.animcontroller.json");
                string pathB = Path.Combine(tmpDir, "b.animcontroller.json");
                string libPath = Path.Combine(tmpDir, "lib.animlib.json");
                string scrPath = Path.Combine(tmpDir, "ramp.script.json");
                File.WriteAllText(pathA, docA.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(pathB, docB.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(libPath, lib.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(scrPath, script.Serialize(), new UTF8Encoding(false));

                var (rc, stdout) = RunCli(cliDll, "compare", pathA, pathB, "--script", scrPath, "--library", libPath);
                Assert(rc == 0 && stdout.Contains("\"ok\":true", StringComparison.Ordinal) && stdout.Contains("\"maxWeightDelta\":", StringComparison.Ordinal),
                    $"CLI compare failed: {stdout}");
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
        }
    }

    private static void TestBlend1DAuthoringValidationAndSelectiveUndo()
    {
        AnimationLibraryDocument lib = MakeA3Library();
        AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            "author_1d", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

        var session = new AnimationAuthoringSession();
        session.Open(ctrl);

        // Duplicate threshold must be rejected atomically!
        AnimCommitResult dupRes = session.Commit(new AnimCommitRequest
        {
            DocumentId = "author_1d", ExpectedRevision = 1UL, RequestId = "dup-thr", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetBlendChildField("st_move", "bc_run", "threshold", "1.5") },
        });
        Assert(!dupRes.Ok && dupRes.Diagnostics.Any(d => d.Field.Contains("threshold", StringComparison.Ordinal)),
            "Duplicate Blend1D threshold must be rejected");

        // AI updates Run threshold 4.5 -> 3.8; Human adjusts unrelated transition; selective undo of AI preserves Human edit!
        AnimCommitResult aiTune = session.Commit(new AnimCommitRequest
        {
            DocumentId = "author_1d", ExpectedRevision = 1UL, RequestId = "ai-thr", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetBlendChildField("st_move", "bc_run", "threshold", "3.8") },
        });
        Assert(aiTune.Ok && aiTune.Revision == 2UL, "AI threshold edit must succeed");
        AnimCommitResult humanEdit = session.Commit(new AnimCommitRequest
        {
            DocumentId = "author_1d", ExpectedRevision = 2UL, RequestId = "h-blend", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetTransitionField("tr_idle_move", "blendDurationSeconds", "0.18") },
        });
        Assert(humanEdit.Ok && humanEdit.Revision == 3UL, "Human transition edit must succeed");
        AnimCommitResult undoAi = session.Undo(new AnimUndoRequest
        {
            DocumentId = "author_1d", ExpectedRevision = 3UL, RequestId = "u-ai", TargetRevision = 2UL,
        });
        Assert(undoAi.Ok, "Selective undo of AI Blend1D edit must succeed");
        AnimationControllerDocument after = session.Read("author_1d")!;
        Assert(MathF.Abs(after.States[1].BlendChildren[1].Threshold - 4.5f) < 1e-4f, "AI threshold change reverted to 4.5");
        Assert(MathF.Abs(after.Transitions[0].BlendDurationSeconds - 0.18f) < 1e-4f, "Human transition edit preserved");
    }

    // -------------------------------------------------------------------------
    // Suite 7: Spec 0282 A5 (UpperBody mask, one-shot slot, preemption, Hit cancel, sockets, audit & CLI)
    // -------------------------------------------------------------------------
    private static void RunA5LayersSlotsSocketsSuite(string? cliDll)
    {
        TestA5RunWhileWavingAndLowerBodyContinuity();
        TestA5OverlayPreemptionCancelAndHitNeverMisFiresCompleted();
        TestA5AbiVersionGuardAndCompiledRoundTrip();
        TestA5AuthoringLocksAuditCompareAndCli(cliDll);
    }

    private static AnimationLibraryDocument MakeA5Library()
    {
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "28000000-0000-4000-8000-000000000001",
            Skeleton = new SkeletonDescriptorDoc
            {
                SkeletonId = "skel_hero", Signature = "humanoid_v1",
                Bones =
                {
                    new SkeletonBoneDoc { Name = "Hips", Path = "Hips", ParentIndex = -1, BindTranslation = new[] { 0f, 1.0f, 0f } },
                    new SkeletonBoneDoc { Name = "LeftLeg", Path = "Hips/LeftLeg", ParentIndex = 0, BindTranslation = new[] { -0.2f, -0.5f, 0f } },
                    new SkeletonBoneDoc { Name = "Spine", Path = "Hips/Spine", ParentIndex = 0, BindTranslation = new[] { 0f, 0.4f, 0f } },
                    new SkeletonBoneDoc { Name = "RightArm", Path = "Hips/Spine/RightArm", ParentIndex = 2, BindTranslation = new[] { 0.3f, 0.2f, 0f } },
                    new SkeletonBoneDoc { Name = "RightHand", Path = "Hips/Spine/RightArm/RightHand", ParentIndex = 3, BindTranslation = new[] { 0.5f, 0f, 0f } },
                },
            },
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_hit", Name = "Hit", DurationSeconds = 0.4f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_wave", Name = "Wave", DurationSeconds = 0.6f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_reload", Name = "Reload", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
            },
        };
        return lib;
    }

    private static (HeadlessWorldView World, HeadlessAnimationView Anims, EntityGuid Hero, EntityGuid Prop, AnimationGraph Graph, AnimatorHost Host) SetupA5Runtime()
    {
        var hero = EntityGuid.Parse("28000000-0000-4000-8000-000000000101");
        var prop = EntityGuid.Parse("28000000-0000-4000-8000-000000000102");
        var world = new HeadlessWorldView();
        world.SeedEntity(hero, new TransformData(new Vector3(2.0f, 0.0f, 0.0f), Vector3.Zero, Vector3.One), active: true);
        world.SeedEntity(prop, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(hero, new AnimationClipInfo("Idle", 1.0f, true, 5u));
        anims.RegisterClip(hero, new AnimationClipInfo("Walk", 0.8f, true, 5u));
        anims.RegisterClip(hero, new AnimationClipInfo("Run", 0.5f, true, 5u));
        anims.RegisterClip(hero, new AnimationClipInfo("Hit", 0.4f, true, 5u));
        anims.RegisterClip(hero, new AnimationClipInfo("Wave", 0.6f, true, 5u));
        anims.RegisterClip(hero, new AnimationClipInfo("Reload", 0.8f, true, 5u));
        anims.RegisterJoints(hero, new[]
        {
            new AnimationJointInfo("Hips", -1),
            new AnimationJointInfo("LeftLeg", 0),
            new AnimationJointInfo("Spine", 0),
            new AnimationJointInfo("RightArm", 2),
            new AnimationJointInfo("RightHand", 3),
        });

        AnimationLibraryDocument lib = MakeA5Library();
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            "hero_a5", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2], lib.Clips[3]);
        AnimationCompileResult comp = AnimationControllerCompiler.Compile(doc, new[] { lib });
        Assert(comp.Ok && comp.Compiled is not null, "A5 full V1 template must compile cleanly");
        AnimationGraph graph = AnimationGraphLoader.LoadCompiledJson(comp.Compiled!.Serialize());
        var host = new AnimatorHost();
        return (world, anims, hero, prop, graph, host);
    }

    private static void TestA5RunWhileWavingAndLowerBodyContinuity()
    {
        var (world, anims, hero, prop, graph, host) = SetupA5Runtime();
        var completed = new List<AnimationOverlayEndedEvent>();
        var ended = new List<AnimationOverlayEndedEvent>();
        host.OnOverlayCompleted += e => completed.Add(e);
        host.OnOverlayEnded += e => ended.Add(e);

        ulong waveSerial = 0UL;
        float expectedPhaseNext = 0.0f;
        float duringWavePhase = 0.0f;
        AnimationLayeredPoseCommand cmdDuringWave = default;
        bool hasCmdDuringWave = false;
        AnimationSocketPose sockPose = default;
        bool hasSockPose = false;

        var mod = new DelegateModule(
            onStart: _ =>
            {
                host.Attach(hero, graph);
                host.SetFloat(hero, "Speed", 3.0f);
            },
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 4UL)
                {
                    Assert(host.TryGetState(hero, out AnimatorSnapshot beforeWave), "Hero state before wave");
                    expectedPhaseNext = AnimationBlend1DMath.Wrap01(beforeWave.NormalizedTime + dt / 0.65f);
                    Assert(host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Wave", BlendInSeconds: 0.1f, BlendOutSeconds: 0.1f, Priority: 5), out waveSerial, out _),
                        "TryPlayOverlaySlot(Wave) must succeed");
                }
                host.Step(ctx, dt);
                if (ctx.TickCount == 4UL)
                {
                    Assert(host.TryGetState(hero, out AnimatorSnapshot duringWave), "Hero state during wave");
                    duringWavePhase = duringWave.NormalizedTime;
                    hasCmdDuringWave = anims.TryGetLastLayeredPoseCommand(hero, out cmdDuringWave);
                    hasSockPose = anims.TryGetSocketPose(hero, "RightHandSocket", out sockPose);
                    anims.AttachEntityToSocket(hero, "RightHandSocket", prop);
                }
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 18, Array.Empty<InputReplayEvent>()), animations: anims);

        Assert(waveSerial > 0UL, "PlaySerial must be assigned");
        Assert(MathF.Abs(duringWavePhase - expectedPhaseNext) < 1e-4f, "Base locomotion gait phase must not reset when overlay starts");
        Assert(hasCmdDuringWave && cmdDuringWave.BaseSampleCount == 2 && cmdDuringWave.OverlaySampleCount == 1 &&
               cmdDuringWave.OverlayMaskId != 0u && cmdDuringWave.OverlayWeight > 0.4f,
            "Layered pose command must include 2 base samples + 1 masked overlay sample");
        Assert(anims.TryGetBoneMask(cmdDuringWave.OverlayMaskId, out float[] weights) && weights.Length == 5, "Bone mask must be registered on view");
        Assert(weights[0] == 0.0f && weights[1] == 0.0f && weights[2] == 1.0f && weights[3] == 1.0f && weights[4] == 1.0f,
            "UpperBody mask must zero Hips/LeftLeg and enable Spine/RightArm/RightHand");
        Assert(hasSockPose && sockPose.Valid, "RightHandSocket must be registered automatically from graph");
        Assert(anims.TryGetAttachedHostSocket(prop, out EntityGuid h, out string sn) && h == hero && sn == "RightHandSocket",
            "Prop must attach to RightHandSocket");
        Assert(completed.Count == 1 && completed[0].PlaySerial == waveSerial && completed[0].Reason == AnimationSlotCompletionReason.Completed,
            "Natural overlay end must emit OnOverlayCompleted once with matching PlaySerial");
        Assert(ended.Count == 1 && ended[0].Reason == AnimationSlotCompletionReason.Completed, "OnOverlayEnded matches natural completion");
    }

    private static void TestA5OverlayPreemptionCancelAndHitNeverMisFiresCompleted()
    {
        var (world, anims, hero, _, graph, host) = SetupA5Runtime();
        int completedCount = 0;
        var ended = new List<AnimationOverlayEndedEvent>();
        host.OnOverlayCompleted += _ => completedCount++;
        host.OnOverlayEnded += e => ended.Add(e);

        ulong s1 = 0UL, s2 = 0UL, s3 = 0UL;
        var mod = new DelegateModule(
            onStart: _ =>
            {
                host.Attach(hero, graph);
                host.SetFloat(hero, "Speed", 4.5f);
            },
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 1UL)
                {
                    Assert(host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Wave", Priority: 5), out s1, out _), "Start Wave prio 5");
                    Assert(!host.CanPlayOverlaySlot(hero, 2, out string? lowReject) && !string.IsNullOrEmpty(lowReject), "CanPlayOverlaySlot rejects lower priority");
                    Assert(!host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Reload", Priority: 2), out _, out _), "Lower priority slot rejected");
                }
                else if (ctx.TickCount == 2UL)
                {
                    Assert(host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Reload", Priority: 10), out s2, out _), "Higher priority preempts");
                    Assert(s2 > s1, "New PlaySerial must be strictly greater");
                }
                else if (ctx.TickCount == 3UL)
                {
                    host.SetTrigger(hero, "Hit");
                }
                else if (ctx.TickCount == 4UL)
                {
                    Assert(!host.CanPlayOverlaySlot(hero, 99, out string? hitReject) && hitReject!.Contains("Hit", StringComparison.Ordinal),
                        "While in CancelsOverlay state Hit, CanPlayOverlaySlot must refuse new overlays");
                }
                else if (ctx.TickCount == 16UL)
                {
                    Assert(host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Wave", BlendInSeconds: 0.0f, Priority: 1), out s3, out _),
                        "Overlay allowed again after leaving Hit");
                }
                else if (ctx.TickCount == 17UL)
                {
                    Assert(host.CancelOverlaySlot(hero, blendOutSeconds: 0.10f), "Manual CancelOverlaySlot succeeds");
                }
                host.Step(ctx, dt);
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 24, Array.Empty<InputReplayEvent>()), animations: anims);

        Assert(completedCount == 0, "Preempted, Hit-cancelled, and manually cancelled slots must NEVER emit Completed");
        Assert(ended.Any(e => e.PlaySerial == s1 && e.Reason == AnimationSlotCompletionReason.PreemptedByHigherPriority),
            "Preempted slot must report PreemptedByHigherPriority");
        Assert(ended.Any(e => e.PlaySerial == s2 && e.Reason == AnimationSlotCompletionReason.CancelledByFullBodyState),
            "Hit must emit CancelledByFullBodyState");
        Assert(ended.Any(e => e.PlaySerial == s3 && e.Reason == AnimationSlotCompletionReason.CancelledByRequest),
            "Manual cancel must report CancelledByRequest");
        Assert(host.TryGetOverlayStatus(hero, out AnimationOverlayStatus st) && !st.Active && st.LastCompletionReason == AnimationSlotCompletionReason.CancelledByRequest,
            "TryGetOverlayStatus exposes exact LastCompletionReason");
    }

    private static void TestA5AbiVersionGuardAndCompiledRoundTrip()
    {
        var (world, anims, hero, _, graph, host) = SetupA5Runtime();
        Assert(graph.HasLayeredFeatures && graph.BoneMasks.Count == 1 && graph.Sockets.Count == 1 && graph.OverlaySlot is not null,
            "Compiled JSON round-trip preserves BoneMasks, Sockets, and OverlaySlot");
        Assert(graph.States.Any(static s => s.Name == "Hit" && s.CancelsOverlay), "Compiled JSON preserves CancelsOverlay on Hit");

        anims.SupportsLayeredPoses = false;
        bool threw = false;
        try
        {
            var mod = new DelegateModule(onStart: _ => host.Attach(hero, graph), onFixed: (ctx, dt) => host.Step(ctx, dt));
            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 2, Array.Empty<InputReplayEvent>()), animations: anims);
        }
        catch (NotSupportedException ex) { threw = ex.Message.Contains("1.16", StringComparison.Ordinal); }
        Assert(threw, "Layered graph on C ABI < 1.16 host must fail fast with 1.16 version diagnostic");
    }

    private static void TestA5AuthoringLocksAuditCompareAndCli(string? cliDll)
    {
        AnimationLibraryDocument lib = MakeA5Library();
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            "a5_audit", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2], lib.Clips[3]);

        // Authoring lock protects bone mask from AI overwrite, while Human can edit & undo cleanly.
        var session = new AnimationAuthoringSession();
        session.Open(doc);
        AnimCommitResult lockRes = session.Commit(new AnimCommitRequest
        {
            DocumentId = "a5_audit", ExpectedRevision = 1UL, RequestId = "lock-mask", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.BoneMask, TargetId = "mask_upper_body", Owner = "Human", Reason = "Hand-painted" }) },
        });
        Assert(lockRes.Ok, "Human locks mask_upper_body");

        AnimCommitResult aiBlocked = session.Commit(new AnimCommitRequest
        {
            DocumentId = "a5_audit", ExpectedRevision = 2UL, RequestId = "ai-mask", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.RemoveBoneMask("mask_upper_body") },
        });
        Assert(!aiBlocked.Ok && aiBlocked.Diagnostics[0].Code == AnimErrorCode.TargetLocked, "AI blocked from mutating Human-locked BoneMask");

        // Run simulator audit over Run + Wave + Hit interrupt script: proves 0 out-of-mask delta, socket trajectory & exact interrupt reason!
        var script = new AnimationInputScript
        {
            ScriptId = "a5_run_wave_hit", FixedDeltaSeconds = 0.05f, TickCount = 24UL,
            InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 4.5f },
            Events =
            {
                new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave", BlendInSeconds = 0.05f, BlendOutSeconds = 0.05f, Priority = 5 },
                new AnimInputEvent { Tick = 6UL, Action = AnimInputActionKind.SetTrigger, TargetName = "Hit" },
            },
        };
        // Without clip track data, audit must return NotMeasured (never fake 0.0 delta or sine lift).
        AnimSimLayerAuditReport unmeasured = AnimationControllerSimulator.AuditLayerAndSockets(doc, script, lib.Skeleton, null, new[] { lib });
        Assert(unmeasured.Ok && unmeasured.PoseAuditStatus == AnimPoseAuditStatus.NotMeasured && unmeasured.OutOfMaskMaxDelta is null,
            "Layer audit without pose evaluator must report NotMeasured instead of fake 0.0");
        Assert(unmeasured.SocketSamples.Count == 24 &&
               unmeasured.SocketSamples.All(s => s.PoseStatus == AnimPoseAuditStatus.NotMeasured && MathF.Abs(s.WorldPosition[1] - 1.6f) < 1e-4f),
            "Unmeasured socket samples must use pure bind FK without synthetic sine lift");

        // With real clip tracks (including a LeftLeg channel in Wave that the UpperBody mask must reject):
        AnimationAssetPoseEvaluator poseEval = MakeA5PoseEvaluator();
        AnimSimLayerAuditReport audit = AnimationControllerSimulator.AuditLayerAndSockets(
            doc, script, lib.Skeleton, null, new[] { lib }, poseEvaluator: poseEval);
        Assert(audit.Ok && audit.PoseAuditStatus == AnimPoseAuditStatus.Measured && audit.MeasuredTickCount == 24 &&
               audit.InMaskBoneCount == 3 && audit.OutOfMaskBoneCount == 2 && audit.OutOfMaskMaxDelta == 0.0f,
            "Layer audit proves 3 upper-body bones masked, 2 lower-body bones untouched (0.0 measured local-TRS delta)");
        Assert(audit.OverlayCompletedCount == 0 && audit.OverlayInterruptedCount == 1 &&
               audit.OverlayEndedEvents.Single().Reason == "CancelledByFullBodyState",
            "Layer audit records exact CancelledByFullBodyState interrupt without Completed");
        Assert(audit.SocketSamples.Count == 24 &&
               audit.SocketSamples.All(static s => s.PoseStatus == AnimPoseAuditStatus.Measured) &&
               audit.SocketSamples.Any(s => s.WorldPosition[1] > 1.70f),
            "Measured FK socket trajectory tracks real RightHandSocket wave lift");

        // Compare doc (Hit CancelsOverlay=true) vs candidate (Hit CancelsOverlay=false) -> detects overlay interruption diff!
        AnimationControllerDocument cand = doc.Clone();
        cand.States.Single(static s => s.Id == "st_hit").CancelsOverlay = false;
        AnimSimCompareReport cmp = AnimationControllerSimulator.Compare(doc, cand, script, null, new[] { lib });
        Assert(cmp.Ok && cmp.OverlayInterruptionDiffCount >= 1 && cmp.OverlayWeightMaxDelta > 0.5f,
            "A/B Compare detects overlay interruption and weight difference between versions");

        if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_a5_cli_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmpDir);
            try
            {
                string docAPath = Path.Combine(tmpDir, "a.animcontroller.json");
                string docBPath = Path.Combine(tmpDir, "b.animcontroller.json");
                string libPath = Path.Combine(tmpDir, "hero.animlib.json");
                string scriptPath = Path.Combine(tmpDir, "script.json");
                File.WriteAllText(docAPath, doc.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(docBPath, cand.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(libPath, lib.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(scriptPath, script.Serialize(), new UTF8Encoding(false));

                var (rc, stdout) = RunCli(cliDll, "compare", docAPath, docBPath, "--script", scriptPath, "--library", libPath);
                Assert(rc == 0, $"CLI A5 compare failed rc={rc}: {stdout}");
                using JsonDocument jdoc = JsonDocument.Parse(stdout);
                Assert(jdoc.RootElement.GetProperty("ok").GetBoolean() &&
                       jdoc.RootElement.GetProperty("overlayInterruptionDiffCount").GetInt32() >= 1,
                    "CLI compare reports overlayInterruptionDiffCount >= 1");
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Suite 8: Spec 0285 A6 Release Acceptance Matrix (Playtest 300-tick ring, 0 B/tick steady-state,
    // full V1 ramp/wave/hit determinism, Human vs Agent equivalence & concurrency, windowless clean-room
    // batch verification + source-free runtime package, and RuinsAdventure visual + single-writer gate).
    // -------------------------------------------------------------------------
    private static void RunA6ReleaseAcceptanceSuite(string? cliDll)
    {
        TestA6PlaytestRingBufferConditionExplainAndZeroAlloc();
        TestA6FullV1SpeedRampWaveHitDeterminism();
        TestA6HumanVsAgentEquivalenceAndConcurrencyMatrix();
        TestA6WindowlessBatchVerifyAndSourceFreePackage(cliDll);
        TestA6RuinsAdventureVisualAndSingleWriterGate();
        TestB02PackagingCollisionsAndIdentityGuards();
        TestB01BatchVerifyParityAndGuards(cliDll);
        TestB03RealPoseSocketAuditNotMeasuredAndFaultInjection(cliDll);
        TestC01UnifiedAuthorizationAndScopeNarrowing();
        TestC02NestedSubtreeUndoProtection();
        TestC03LifoRedoAndTransitionOrderPreservation();
        TestSpec0300UnifiedProjectIndexAndEventReplay(cliDll);
    }

    private static void TestA6PlaytestRingBufferConditionExplainAndZeroAlloc()
    {
        var (world, anims, hero, _, graph, host) = SetupA5Runtime();
        var recorder = new AnimatorTraceRecorder(capacity: AnimatorTraceRecorder.DefaultCapacity, entityFilter: hero);
        host.TraceRecorder = recorder;

        // Run 360 ticks -> 300-tick ring wraps cleanly (oldest tick == 61, newest == 360); keep Speed=0.05 so tr_idle_move misses!
        var playtestTrace = new PlaytestTrace();
        var mod = new DelegateModule(
            onStart: _ =>
            {
                host.Attach(hero, graph);
                host.SetFloat(hero, "Speed", 0.05f);
            },
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 200UL) host.SetFloat(hero, "Speed", 3.0f);
                if (ctx.TickCount == 210UL) host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest("Wave", Priority: 5), out _, out _);
                host.Step(ctx, dt);
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 360, Array.Empty<InputReplayEvent>()), animations: anims);

        Assert(recorder.Count == 300 && recorder[0].Tick == 60UL && recorder[299].Tick == 359UL,
            $"300-tick ring buffer wrap mismatch: count={recorder.Count}, first={recorder[0].Tick}, last={recorder[299].Tick}");

        // Missed-edge condition explanation at tick 100 (Speed=0.05 vs threshold 0.1).
        IReadOnlyList<AnimationEdgeExplanation> edgesAt100 = recorder.ExplainTransitionAtTick(graph, tick: 100UL);
        Assert(edgesAt100.Any(e => e.ToStateName == "Move" && e.RejectReason == "ConditionFailed" &&
                                   e.Conditions.Any(c => c.ParamName == "Speed" && !c.Passed && c.Actual == "0.05")),
            "ExplainTransitionAtTick must explain Speed=0.05 failing Idle->Move");

        // Export versioned atlantis.anim_playtest_diag/1 JSON & round-trip cleanly + PlaytestTrace summary correlation.
        anims.TryGetSocketPose(hero, "RightHandSocket", out AnimationSocketPose sp);
        var sockets = new Dictionary<string, AnimationSocketPose>(StringComparer.Ordinal) { ["RightHandSocket"] = sp };
        AnimationPlaytestDiagnosticReport report = recorder.ExportDiagnosticReport(graph, "hero_a5", "1.16", sockets);
        string json = report.ToJson();
        AnimationPlaytestDiagnosticReport parsed = AnimationPlaytestDiagnosticReport.FromJson(json);
        Assert(parsed.Schema == AnimationPlaytestDiagnosticReport.SchemaId && parsed.RecordedTicks == 300 &&
               parsed.Sockets.Count == 1 && parsed.Ticks.Any(static t => t.OverlayActive && t.OverlayClipName == "Wave"),
            "atlantis.anim_playtest_diag/1 JSON round-trip must preserve 300 ticks, overlay status, and sockets");

        recorder.EmitPlaytestTraceSummary(playtestTrace, graph, "hero_a5");
        Assert(playtestTrace.Entries.Any(static e => e.Name == "anim.transition") &&
               playtestTrace.Entries.Any(static e => e.Name == "anim.playtest.ticks" && Math.Abs(e.Value - 300.0) < 1e-6),
            "EmitPlaytestTraceSummary must correlate transitions and metrics into PlaytestTrace");

        // Steady-state 0 B/tick managed allocation verification across 64 mixed animators when TraceRecorder == null!
        var benchWorld = new HeadlessWorldView();
        var benchAnims = new HeadlessAnimationView();
        var benchHost = new AnimatorHost(); // TraceRecorder == null
        var ents = new EntityGuid[64];
        for (int i = 0; i < ents.Length; ++i)
        {
            ents[i] = EntityGuid.Parse($"28300000-0000-4000-8000-{i + 1:000000000000}");
            benchWorld.SeedEntity(ents[i], TransformData.Identity, active: true);
            benchAnims.RegisterClip(ents[i], new AnimationClipInfo("Idle", 1.0f, true, 5u));
            benchAnims.RegisterClip(ents[i], new AnimationClipInfo("Walk", 0.8f, true, 5u));
            benchAnims.RegisterClip(ents[i], new AnimationClipInfo("Run", 0.5f, true, 5u));
            benchAnims.RegisterClip(ents[i], new AnimationClipInfo("Hit", 0.4f, true, 5u));
            benchAnims.RegisterJoints(ents[i], new[]
            {
                new AnimationJointInfo("Hips", -1), new AnimationJointInfo("LeftLeg", 0),
                new AnimationJointInfo("Spine", 0), new AnimationJointInfo("RightArm", 2), new AnimationJointInfo("RightHand", 3),
            });
        }
        long steadyBytes = -1;
        var benchMod = new DelegateModule(
            onStart: _ =>
            {
                for (int i = 0; i < ents.Length; ++i)
                {
                    benchHost.Attach(ents[i], graph);
                    // Start all 64 in Move briefly to size EventBus capacity for 64 entities during warm-up, then mix speeds.
                    benchHost.SetFloat(ents[i], "Speed", 4.5f);
                }
            },
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 15UL)
                {
                    for (int i = 0; i < ents.Length; ++i) benchHost.SetFloat(ents[i], "Speed", (i % 4) * 1.5f);
                }
                if (ctx.TickCount < 30UL)
                {
                    benchHost.Step(ctx, dt);
                    return;
                }
                long before = GC.GetAllocatedBytesForCurrentThread();
                benchHost.Step(ctx, dt);
                long delta = GC.GetAllocatedBytesForCurrentThread() - before;
                if (steadyBytes < 0 || delta > steadyBytes) steadyBytes = delta;
            });
        ReplayRunner.RunHeadless(benchMod, benchWorld, new InputReplay(TestScene, 0.05f, 130, Array.Empty<InputReplayEvent>()), animations: benchAnims);
        Assert(steadyBytes == 0L, $"Steady-state AnimatorHost.Step with 64 mixed animators must allocate 0 B/tick when debug off, got {steadyBytes} B");
    }

    private static void TestA6FullV1SpeedRampWaveHitDeterminism()
    {
        // Canonical Section 5.2 replay: Speed 0 -> 1.5 -> 3.0 -> 4.5 -> Wave overlay -> Hit interrupt -> Speed 0.
        AnimationLibraryDocument lib = MakeA5Library();
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            "hero_v1_det", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2], lib.Clips[3]);
        var script = new AnimationInputScript
        {
            ScriptId = "v1_canonical_ramp", FixedDeltaSeconds = 0.05f, TickCount = 48UL,
            InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 0.0f },
            Events =
            {
                new AnimInputEvent { Tick = 4UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 1.5f },
                new AnimInputEvent { Tick = 10UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 3.0f },
                new AnimInputEvent { Tick = 16UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 4.5f },
                new AnimInputEvent { Tick = 20UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave", BlendInSeconds = 0.05f, BlendOutSeconds = 0.05f, Priority = 5 },
                new AnimInputEvent { Tick = 25UL, Action = AnimInputActionKind.SetTrigger, TargetName = "Hit" },
                new AnimInputEvent { Tick = 36UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 0.0f },
            },
        };
        AnimSimResult sim = AnimationControllerSimulator.Simulate(doc, script, null, new[] { lib });
        Assert(sim.Ok && sim.Ticks.Count == 48, "Canonical V1 replay simulation must succeed");

        var (world, anims, hero, _, graph, host) = SetupA5Runtime();
        var hostStates = new List<(string State, float Norm, float OverlayW)>();
        var mod = new DelegateModule(
            onStart: _ => host.Attach(hero, graph),
            onFixed: (ctx, dt) =>
            {
                ulong t = ctx.TickCount; // 0-based matching AnimationInputScript
                foreach (AnimInputEvent ev in script.Events)
                {
                    if (ev.Tick != t) continue;
                    if (ev.Action == AnimInputActionKind.SetFloat) host.SetFloat(hero, ev.TargetName, ev.FloatValue);
                    else if (ev.Action == AnimInputActionKind.SetTrigger) host.SetTrigger(hero, ev.TargetName);
                    else if (ev.Action == AnimInputActionKind.PlaySlot)
                        host.TryPlayOverlaySlot(hero, new AnimationOverlayPlayRequest(ev.TargetName, ev.BlendInSeconds, ev.BlendOutSeconds, ev.Priority), out _, out _);
                }
                host.Step(ctx, dt);
                host.TryGetState(hero, out AnimatorSnapshot snap);
                host.TryGetOverlayStatus(hero, out AnimationOverlayStatus ov);
                hostStates.Add((graph.States[snap.StateIndex].Name, snap.NormalizedTime, ov.Weight));
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 48, Array.Empty<InputReplayEvent>()), animations: anims);

        float maxNormDelta = 0.0f;
        for (int i = 0; i < 48; ++i)
        {
            Assert(hostStates[i].State == sim.Ticks[i].ActiveStateName,
                $"Tick {i} state mismatch: host={hostStates[i].State}, sim={sim.Ticks[i].ActiveStateName}");
            float nd = MathF.Abs(hostStates[i].Norm - sim.Ticks[i].NormalizedTime);
            if (nd > maxNormDelta) maxNormDelta = nd;
        }
        Assert(maxNormDelta <= 1e-4f, $"Headless vs Simulator normalized time drift exceeded 1e-4: {maxNormDelta}");
        Assert(sim.Ticks[2].ActiveStateName == "Idle" && sim.Ticks[18].ActiveStateName == "Move" &&
               sim.Ticks[26].ActiveStateName == "Hit" && sim.Ticks[47].ActiveStateName == "Idle",
            "Canonical sequence must visit Idle -> Move -> Wave -> Hit -> Idle");
    }

    private static void TestA6HumanVsAgentEquivalenceAndConcurrencyMatrix()
    {
        AnimationLibraryDocument lib = MakeA5Library();
        AnimationControllerDocument baseDoc = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            "equiv_ctrl", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);

        var ops = new[]
        {
            AnimOperation.AddParameter(new AnimParameterDoc { Id = "p_hit", Name = "Hit", Kind = AnimParamKind.Trigger }),
            AnimOperation.AddState(new AnimStateDoc { Id = "st_hit", Name = "Hit", ClipId = "clip_hit", ClipRef = "Hit", Loop = false, CancelsOverlay = true }),
            AnimOperation.AddTransition(new AnimTransitionDoc
            {
                Id = "tr_any_hit", FromStateId = AnimTransitionDoc.AnyStateId, ToStateId = "st_hit", BlendDurationSeconds = 0.06f, Priority = 1,
                Conditions = { new AnimConditionDoc { ParamId = "p_hit", Op = AnimConditionOp.Triggered } },
            }),
            AnimOperation.SetBoneMask(new AnimBoneMaskDoc { Id = "m_ub", Name = "UpperBody", RootBone = "Spine", DefaultWeight = 1.0f }),
        };

        // Human session commits directly; Agent session commits over loopback TCP!
        var humanSession = new AnimationAuthoringSession { Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply } };
        humanSession.Open(baseDoc.Clone());
        Assert(humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 1UL, RequestId = "h-build", Actor = AnimActorKind.Human, Operations = ops,
        }).Ok, "Human direct build must succeed");

        var agentSession = new AnimationAuthoringSession { Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply } };
        agentSession.Open(baseDoc.Clone());
        using var server = new AnimationAuthoringServer(agentSession);
        using var client = new AnimationAuthoringClient(server.Discovery);
        string agentResp = client.CallRaw("anim.commit", w =>
        {
            w.WriteString("document", "equiv_ctrl");
            w.WriteNumber("expectedRevision", 1UL);
            w.WriteString("requestId", "a-build");
            w.WriteString("actor", "Ai");
            w.WritePropertyName("operations");
            JsonSerializer.Serialize(w, ops, AnimationControllerDocument.JsonOptions);
        });
        Assert(agentResp.Contains("\"ok\":true", StringComparison.Ordinal), "Agent loopback build must succeed");

        // Compare normalized SemanticHash (ignoring layout/actor/history) and simulated output!
        Assert(humanSession.Read("equiv_ctrl")!.ComputeSemanticHash() == agentSession.Read("equiv_ctrl")!.ComputeSemanticHash(),
            "Human GUI and Agent Tool builds must produce identical SemanticHash");

        // Concurrency & undo matrix on humanSession:
        // 1. Stale revision refused.
        AnimCommitResult stale = humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 1UL, RequestId = "stale-1", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetStateField("st_hit", "speed", "1.2") },
        });
        Assert(!stale.Ok && stale.Diagnostics.Any(d => d.Code == AnimErrorCode.StaleRevision), "Stale revision must return StaleRevision");

        // 2. Idempotent retry returns cached receipt; same requestId with different payload is refused!
        AnimCommitResult retrySame = humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 1UL, RequestId = "h-build", Actor = AnimActorKind.Human, Operations = ops,
        });
        Assert(retrySame.Ok && retrySame.Revision == 2UL, "Identical requestId retry must be idempotent");
        AnimCommitResult retryDiff = humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 2UL, RequestId = "h-build", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetStateField("st_hit", "speed", "2.0") },
        });
        Assert(!retryDiff.Ok && retryDiff.Diagnostics.Any(d => d.Code == AnimErrorCode.RequestIdConflict),
            "Reused requestId with modified payload must return RequestIdConflict");

        // 3. Dependent-node undo refusal: AI adds st_wave -> Human adds transition to st_wave -> undoing AI's rev blocked with dependency!
        Assert(humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 2UL, RequestId = "ai-add-st", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.AddState(new AnimStateDoc { Id = "st_wave_tmp", Name = "WaveTmp", ClipId = "clip_wave", ClipRef = "Wave" }) },
        }).Ok, "AI adds st_wave_tmp at r3");
        Assert(humanSession.Commit(new AnimCommitRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 3UL, RequestId = "h-edge-dep", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.AddTransition(new AnimTransitionDoc { Id = "tr_dep", FromStateId = "st_idle", ToStateId = "st_wave_tmp" }) },
        }).Ok, "Human adds dependent edge tr_dep at r4");
        AnimCommitResult blockedUndo = humanSession.Undo(new AnimUndoRequest
        {
            DocumentId = "equiv_ctrl", ExpectedRevision = 4UL, RequestId = "u-dep", TargetRevision = 3UL,
        });
        Assert(!blockedUndo.Ok && blockedUndo.Diagnostics.Any(d => d.Code is AnimErrorCode.UndoDependencyBlocked or AnimErrorCode.UndoConflict),
            "Undoing a state that a later Human transition depends on must fail with UndoDependencyBlocked");

        // 4. External disk modification detection on save.
        string tmpFile = Path.Combine(Path.GetTempPath(), "atlantis_a6_extmod_" + Guid.NewGuid().ToString("N")[..8] + ".animcontroller.json");
        try
        {
            Assert(humanSession.Save("equiv_ctrl", tmpFile).Ok, "Initial atomic save succeeds");
            File.AppendAllText(tmpFile, "\n ", new UTF8Encoding(false));
            AnimSaveResult extSave = humanSession.Save("equiv_ctrl", tmpFile, forceOverwrite: false);
            Assert(!extSave.Ok && extSave.Diagnostics.Any(d => d.Code == AnimErrorCode.DiskModifiedExternally),
                "Save must detect external disk modification when forceOverwrite=false");
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    private static void TestA6WindowlessBatchVerifyAndSourceFreePackage(string? cliDll)
    {
        string workDir = Path.Combine(Path.GetTempPath(), "atlantis_a6_clean_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Path.Combine(workDir, "src");
        string pkgDir = Path.Combine(workDir, "pkg");
        string reportPath = Path.Combine(workDir, "report.json");
        string scriptPath = Path.Combine(workDir, "verify_script.json");
        Directory.CreateDirectory(srcDir);

        try
        {
            AnimationLibraryDocument lib = MakeA5Library();
            AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
                "clean_hero", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2], lib.Clips[3]);
            EntityGuid e1 = EntityGuid.Parse("28300001-0000-4000-8000-000000000001");
            EntityGuid e2 = EntityGuid.Parse("28300001-0000-4000-8000-000000000002");
            var ov = new AnimatorOverrideMapDocument
            {
                OverrideId = "ov_soldier_b", BaseControllerId = "clean_hero", SkeletonSignature = "humanoid_v1",
                Entries = { new AnimClipOverrideEntry { StateId = "st_hit", SourceClipId = "clip_hit", TargetClipId = "clip_reload", TargetClipRef = "Reload" } },
            };
            var b1 = new AnimatorBindingDocument { BindingId = "bind_1", EntityGuid = e1.ToString(), ControllerId = "clean_hero", SkeletonSignature = "humanoid_v1", PartEntityGuids = { e1.ToString() } };
            var b2 = new AnimatorBindingDocument { BindingId = "bind_2", EntityGuid = e2.ToString(), ControllerId = "clean_hero", OverrideMapId = "ov_soldier_b", SkeletonSignature = "humanoid_v1", PartEntityGuids = { e2.ToString() } };
            var script = new AnimationInputScript
            {
                ScriptId = "clean_verify", FixedDeltaSeconds = 0.05f, TickCount = 26UL,
                InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 3.0f },
                Events =
                {
                    new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave" },
                    new AnimInputEvent { Tick = 6UL, Action = AnimInputActionKind.SetTrigger, TargetName = "Hit" },
                },
            };

            File.WriteAllText(Path.Combine(srcDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(srcDir, "hero.aanim"), AnimationAssetPoseEvaluator.EncodeAanim(MakeA5ClipTracks()));
            File.WriteAllText(Path.Combine(srcDir, "clean_hero.animcontroller.json"), ctrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srcDir, "ov_b.animoverride.json"), ov.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srcDir, "b1.animbinding.json"), b1.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srcDir, "b2.animbinding.json"), b2.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(scriptPath, script.Serialize(), new UTF8Encoding(false));

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rc, stdout) = RunCli(cliDll, "batch-verify", "--dir", srcDir, "--script", scriptPath,
                    "--out-package", pkgDir, "--out-report", reportPath, "--expect-final", "Move");
                Assert(rc == 0, $"CLI batch-verify failed rc={rc}: {stdout}");
                Assert(File.Exists(reportPath), "CLI batch-verify must write structured report file");
                AnimVerificationReport okRep = AnimVerificationReport.Deserialize(File.ReadAllText(reportPath, Encoding.UTF8));
                Assert(okRep.Ok && okRep.Characters.Count == 2 &&
                       okRep.Characters.All(static c => c.Ok && c.PackageReplayed && c.PoseAuditStatus == AnimPoseAuditStatus.Measured && c.OutOfMaskMaxDelta == 0.0f),
                    "CLI batch-verify report must verify both characters via Engine package replay and real pose audit");

                // Deliberate failure produces non-zero exit code + structured JumpTarget for Editor!
                var (failRc, failOut) = RunCli(cliDll, "batch-verify", "--dir", srcDir, "--script", scriptPath, "--expect-final", "Idle");
                Assert(failRc == 2, $"Failing CLI batch-verify must return exit code 2, got {failRc}");
                AnimVerificationReport failRep = AnimVerificationReport.Deserialize(failOut);
                Assert(!failRep.Ok && failRep.JumpTargets.Count == 2 && failRep.JumpTargets[0].Tick == 25UL,
                    "Failing CLI batch-verify must emit exact jump targets");
            }
            else
            {
                AnimVerificationReport rep = AnimationBatchVerifier.RunOnDirectory(srcDir, script,
                    new AnimBatchVerifyOptions(OutputPackageDirectory: pkgDir, ExpectedFinalState: "Move"));
                Assert(rep.Ok && rep.Characters.Count == 2 &&
                       rep.Characters.All(static c => c.PoseAuditStatus == AnimPoseAuditStatus.Measured && c.OutOfMaskMaxDelta == 0.0f),
                    "BatchVerifier must verify both characters with measured pose audit");
            }

            // Delete ALL authoring source files -> standalone runtime package runs purely via Atlantis.Engine.AnimationGraphLoader!
            Directory.Delete(srcDir, recursive: true);
            Assert(!Directory.Exists(srcDir), "Source authoring directory deleted");

            LoadedAnimationPackageBinding lb1 = AnimationGraphLoader.LoadPackageBinding(pkgDir, e1.ToString());
            LoadedAnimationPackageBinding lb2 = AnimationGraphLoader.LoadPackageBinding(pkgDir, e2.ToString());
            Assert(lb1.Graph.HasLayeredFeatures && lb2.Graph.HasLayeredFeatures,
                "Source-free standalone runtime package must load layered controllers via Atlantis.Engine alone");
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    private static string? FindRuinsAdventureAnimationPackageDir()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "examples", "csharp", "RuinsAdventure", "assets", "animations");
                if (File.Exists(Path.Combine(candidate, "anim_package.manifest.json"))) return candidate;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static void TestA6RuinsAdventureVisualAndSingleWriterGate()
    {
        // Load the real committed RuinsAdventure standalone animation package (Spec 0289 R5 / T01).
        string pkgDir = FindRuinsAdventureAnimationPackageDir()
            ?? throw new DirectoryNotFoundException("Could not locate examples/csharp/RuinsAdventure/assets/animations/anim_package.manifest.json");
        LoadedAnimationPackageBinding binding = AnimationGraphLoader.LoadPackageBinding(pkgDir, "ruins_hero_visual");
        AnimationGraph heroGraph = binding.Graph;
        Assert(binding.EntityGuid == EntityGuid.Parse("21600000-0000-4000-8000-000000000108"),
            $"Expected RuinsAdventure PlayerEntity rig root GUID, got {binding.EntityGuid}");
        Assert(binding.ControllerId == "ruins_hero" && heroGraph.HasBlend1D && heroGraph.HasLayeredFeatures,
            "RuinsAdventure package must expose ruins_hero with Blend1D locomotion and UpperBody layered features");

        EntityGuid heroVisual = binding.EntityGuid;
        EntityGuid rigidGate = EntityGuid.Parse("21600000-0000-4000-8000-000000000107");
        var world = new HeadlessWorldView();
        world.SeedEntity(heroVisual, TransformData.Identity, active: true);
        world.SeedEntity(rigidGate, TransformData.Identity, active: true);
        const string heroSrc = "21600000-0000-4000-8000-000000000011";
        var anims = new HeadlessAnimationView();
        anims.RegisterJoints(heroVisual, new[]
        {
            new AnimationJointInfo("Hips", -1),
            new AnimationJointInfo("Spine", 0),
            new AnimationJointInfo("RightHand", 1),
        });
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Idle", 1.0f, true, 3u, "clip_99d97d288bd3625c", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Walk", 0.8f, true, 3u, "clip_2c83071bee896a3d", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Run", 0.5f, true, 3u, "clip_4b6a9fbff999e881", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Jump", 0.5f, true, 3u, "clip_f9e80902f3f3ebbe", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Land", 0.25f, true, 3u, "clip_bdc26d8032855a91", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Celebrate", 0.5f, true, 3u, "clip_753b94ae842d1b29", heroSrc));
        anims.RegisterClip(rigidGate, new AnimationClipInfo("DoorOpen", 1.0f, false, 0u));

        var host = new AnimatorHost();
        var visited = new List<string>();
        bool gateStarted = false;
        bool celebrateStarted = false;
        var mod = new DelegateModule(
            onStart: _ => binding.AttachAndApplyDefaults(host),
            onFixed: (ctx, dt) =>
            {
                if (ctx.TickCount == 2UL) host.SetFloat(heroVisual, "Speed", 3.0f);
                else if (ctx.TickCount == 6UL) host.SetBool(heroVisual, "Grounded", false);
                else if (ctx.TickCount == 12UL) { host.SetBool(heroVisual, "Grounded", true); host.SetFloat(heroVisual, "Speed", 0.0f); }
                if (ctx.TickCount == 10UL && !gateStarted)
                {
                    gateStarted = true;
                    ctx.Animations.Play(rigidGate, "DoorOpen", loop: false, speed: 1.0f);
                    celebrateStarted = host.TryPlayOverlaySlot(heroVisual, new AnimationOverlayPlayRequest("Celebrate"), out _, out _);
                }
                host.Step(ctx, dt);
                ctx.Animations.Step(dt);
                host.TryGetState(heroVisual, out AnimatorSnapshot snap);
                string sn = heroGraph.States[snap.StateIndex].Name;
                if (visited.Count == 0 || visited[^1] != sn) visited.Add(sn);
            });
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 22, Array.Empty<InputReplayEvent>()), animations: anims);

        Assert(visited.SequenceEqual(new[] { "Idle", "Move", "Jump", "Land", "Idle" }),
            $"RuinsAdventure character visual sequence mismatch: {string.Join("->", visited)}");
        Assert(celebrateStarted && anims.TryGetSocketDesc(heroVisual, "RightHandSocket", out AnimationSocketDesc sock) && sock.JointIndex == 2u,
            "RuinsAdventure hero package must trigger Celebrate overlay and resolve RightHandSocket to joint 2");
        AnimationState gateSt = anims.GetState(rigidGate);
        Assert(gateSt.TimeSeconds > 0.5f && gateSt.DurationSeconds == 1.0f,
            "Single-writer rigid gate clip advances cleanly alongside skinned character visual controller");
    }

    private static List<AnimClipTrackData> MakeA5ClipTracks()
    {
        float sin45 = MathF.Sin(MathF.PI * 0.125f);
        float cos45 = MathF.Cos(MathF.PI * 0.125f);
        return new List<AnimClipTrackData>
        {
            new()
            {
                ClipId = "clip_idle", ClipName = "Idle", DurationSeconds = 1.0f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 0, TargetBoneName = "Hips", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.5f, 1.0f }, Values = new[] { 0f, 1.0f, 0f, 0f, 1.02f, 0f, 0f, 1.0f, 0f } },
                },
            },
            new()
            {
                ClipId = "clip_walk", ClipName = "Walk", DurationSeconds = 0.8f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 1, TargetBoneName = "LeftLeg", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.4f, 0.8f }, Values = new[] { -0.2f, -0.5f, 0f, -0.2f, -0.4f, 0.2f, -0.2f, -0.5f, 0f } },
                },
            },
            new()
            {
                ClipId = "clip_run", ClipName = "Run", DurationSeconds = 0.5f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 1, TargetBoneName = "LeftLeg", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.25f, 0.5f }, Values = new[] { -0.2f, -0.5f, 0f, -0.2f, -0.35f, 0.35f, -0.2f, -0.5f, 0f } },
                },
            },
            new()
            {
                ClipId = "clip_hit", ClipName = "Hit", DurationSeconds = 0.4f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 2, TargetBoneName = "Spine", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.2f, 0.4f }, Values = new[] { 0f, 0.4f, 0f, 0f, 0.35f, -0.1f, 0f, 0.4f, 0f } },
                },
            },
            new()
            {
                // Wave rotates RightArm +45 deg around Z (lifting RightHand via FK) AND intentionally moves LeftLeg in raw clip so UpperBody mask isolation is genuinely tested!
                ClipId = "clip_wave", ClipName = "Wave", DurationSeconds = 0.6f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 3, TargetBoneName = "RightArm", Property = AnimTrackProperty.Rotation, Times = new[] { 0f, 0.15f, 0.45f, 0.6f }, Values = new[] { 0f, 0f, 0f, 1f, 0f, 0f, sin45, cos45, 0f, 0f, sin45, cos45, 0f, 0f, 0f, 1f } },
                    new AnimClipChannelData { TargetJointIndex = 1, TargetBoneName = "LeftLeg", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.3f, 0.6f }, Values = new[] { -0.2f, -0.5f, 0f, -0.2f, 0.9f, 0f, -0.2f, -0.5f, 0f } },
                },
            },
            new()
            {
                ClipId = "clip_reload", ClipName = "Reload", DurationSeconds = 0.8f,
                Channels =
                {
                    new AnimClipChannelData { TargetJointIndex = 4, TargetBoneName = "RightHand", Property = AnimTrackProperty.Translation, Times = new[] { 0f, 0.4f, 0.8f }, Values = new[] { 0.5f, 0f, 0f, 0.3f, 0.2f, 0.2f, 0.5f, 0f, 0f } },
                },
            },
        };
    }

    private static AnimationAssetPoseEvaluator MakeA5PoseEvaluator()
    {
        var eval = new AnimationAssetPoseEvaluator();
        foreach (AnimClipTrackData track in MakeA5ClipTracks()) eval.AddClip(track);
        return eval;
    }

    // Batch 1 Regression (B02): punctuation, case, and '__' separator collisions allocate independent order-invariant paths & verify identity.
    private static void TestB02PackagingCollisionsAndIdentityGuards()
    {
        AnimationLibraryDocument lib = MakeA5Library();
        AnimationControllerDocument MakeSingleState(string docId, string stateName, string clipId, string clipRef) => new()
        {
            DocumentId = docId, SkeletonSignature = "humanoid_v1", DefaultStateId = "st_main",
            States = { new AnimStateDoc { Id = "st_main", Name = stateName, ClipId = clipId, ClipRef = clipRef, Loop = true } },
        };

        // 1. Punctuation collision: hero.run (Walk) vs hero_run (Run) + order independence.
        AnimationControllerDocument cDot = MakeSingleState("hero.run", "Walk", "clip_walk", "Walk");
        AnimationControllerDocument cUnder = MakeSingleState("hero_run", "Run", "clip_run", "Run");
        // 2. Case collision: Hero (Idle) vs hero (Hit)
        AnimationControllerDocument cUpper = MakeSingleState("Hero", "Idle", "clip_idle", "Idle");
        AnimationControllerDocument cLower = MakeSingleState("hero", "Hit", "clip_hit", "Hit");
        // 3. Separator collision: controller "a__b" (Walk) vs controller "a" + override "b" (Run)
        AnimationControllerDocument cSep = MakeSingleState("a__b", "Walk", "clip_walk", "Walk");
        AnimationControllerDocument cBaseA = MakeSingleState("a", "Main", "clip_idle", "Idle");
        var ovB = new AnimatorOverrideMapDocument
        {
            OverrideId = "b", BaseControllerId = "a", SkeletonSignature = "humanoid_v1",
            Entries = { new AnimClipOverrideEntry { StateId = "st_main", TargetClipId = "clip_run", TargetClipRef = "Run" } },
        };

        var bDot = new AnimatorBindingDocument { BindingId = "b_dot", EntityGuid = "28510000-0000-4000-8000-000000000001", ControllerId = "hero.run", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000001" } };
        var bUnder = new AnimatorBindingDocument { BindingId = "b_under", EntityGuid = "28510000-0000-4000-8000-000000000002", ControllerId = "hero_run", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000002" } };
        var bUpper = new AnimatorBindingDocument { BindingId = "b_upper", EntityGuid = "28510000-0000-4000-8000-000000000003", ControllerId = "Hero", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000003" } };
        var bLower = new AnimatorBindingDocument { BindingId = "b_lower", EntityGuid = "28510000-0000-4000-8000-000000000004", ControllerId = "hero", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000004" } };
        var bSep = new AnimatorBindingDocument { BindingId = "b_sep", EntityGuid = "28510000-0000-4000-8000-000000000005", ControllerId = "a__b", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000005" } };
        var bBaseOv = new AnimatorBindingDocument { BindingId = "b_base_ov", EntityGuid = "28510000-0000-4000-8000-000000000006", ControllerId = "a", OverrideMapId = "b", SkeletonSignature = "humanoid_v1", PartEntityGuids = { "28510000-0000-4000-8000-000000000006" } };

        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_b02_" + Guid.NewGuid().ToString("N")[..8]);
        string pkg1 = Path.Combine(tmpDir, "pkg1");
        string pkg2 = Path.Combine(tmpDir, "pkg2");
        try
        {
            var allCtrls = new[] { cDot, cUnder, cUpper, cLower, cSep, cBaseA };
            var allBindings = new[] { bDot, bUnder, bUpper, bLower, bSep, bBaseOv };
            AnimationPackageBuildResult res1 = AnimationControllerCompiler.BuildPackage(pkg1, allCtrls, new[] { lib }, new[] { ovB }, allBindings);
            Assert(res1.Ok && res1.Manifest is not null && res1.Manifest.Controllers.Count == 7 && res1.Manifest.Bindings.Count == 6,
                "B02: all colliding logical (ControllerId, OverrideId) targets must compile without dropping any entry");

            // Every artifact path must be case-insensitively unique!
            var uniquePaths = new HashSet<string>(res1.Manifest!.Controllers.Select(static c => c.ArtifactRelativePath), StringComparer.OrdinalIgnoreCase);
            Assert(uniquePaths.Count == 7, "B02: all packaged artifact paths must be case-insensitively unique");

            // Order independence: reversed input order produces the exact same path per logical key!
            AnimationPackageBuildResult res2 = AnimationControllerCompiler.BuildPackage(pkg2, allCtrls.Reverse().ToArray(), new[] { lib }, new[] { ovB }, allBindings.Reverse().ToArray());
            Assert(res2.Ok && res2.Manifest is not null, "B02: reversed input order build must succeed");
            foreach (PackagedControllerEntry e1 in res1.Manifest.Controllers)
            {
                PackagedControllerEntry e2 = res2.Manifest!.Controllers.Single(c => c.ControllerId == e1.ControllerId && c.OverrideId == e1.OverrideId);
                Assert(e1.ArtifactRelativePath == e2.ArtifactRelativePath, $"B02: artifact path must be order-independent for ({e1.ControllerId}, {e1.OverrideId})");
            }

            // Runtime loader verifies each binding loads its exact own clip!
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_dot").Graph.States[0].ClipName == "Walk", "B02: hero.run must load Walk");
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_under").Graph.States[0].ClipName == "Run", "B02: hero_run must load Run");
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_upper").Graph.States[0].ClipName == "Idle", "B02: Hero must load Idle");
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_lower").Graph.States[0].ClipName == "Hit", "B02: hero must load Hit");
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_sep").Graph.States[0].ClipName == "Walk", "B02: a__b must load Walk");
            Assert(AnimationGraphLoader.LoadPackageBinding(pkg1, "b_base_ov").Graph.States[0].ClipName == "Run", "B02: (a, b) must load Run");

            // Duplicate IDs return clean DuplicateId diagnostics instead of throwing.
            AnimationPackageBuildResult dupRes = AnimationControllerCompiler.BuildPackage(
                Path.Combine(tmpDir, "pkg_dup"), new[] { cDot, cDot }, new[] { lib }, new[] { ovB, ovB }, new[] { bDot, bDot });
            Assert(!dupRes.Ok && dupRes.Errors.Count(d => d.Code == AnimErrorCode.DuplicateId) == 3,
                "B02: duplicate controller/override/binding IDs must report AnimErrorCode.DuplicateId");

            // Tampered compiled artifact identity must be rejected by AnimationGraphLoader!
            PackagedControllerEntry underEntry = res1.Manifest.Controllers.Single(c => c.ControllerId == "hero_run");
            string underFull = Path.Combine(pkg1, underEntry.ArtifactRelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(underFull, File.ReadAllText(underFull, Encoding.UTF8).Replace("\"controllerId\": \"hero_run\"", "\"controllerId\": \"hero.run\""), new UTF8Encoding(false));
            bool loadCtrlThrew = false, loadBindThrew = false;
            try { AnimationGraphLoader.LoadPackageController(pkg1, "hero_run"); } catch (InvalidDataException) { loadCtrlThrew = true; }
            try { AnimationGraphLoader.LoadPackageBinding(pkg1, "b_under"); } catch (InvalidDataException) { loadBindThrew = true; }
            Assert(loadCtrlThrew && loadBindThrew, "B02: AnimationGraphLoader must throw InvalidDataException on compiled artifact identity mismatch");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // Batch 1 Regression (B01): empty dir fails, binding default overrides match Engine, clipMetadata dual-track duplicates caught, replay divergence caught.
    private static void TestB01BatchVerifyParityAndGuards(string? cliDll)
    {
        AnimationLibraryDocument lib = MakeA5Library();
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_b01_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var scriptNoSpeed = new AnimationInputScript
            {
                ScriptId = "b01_nospeed", FixedDeltaSeconds = 0.05f, TickCount = 12UL,
                InitialBools = { ["Grounded"] = true },
            };
            string scriptPath = Path.Combine(tmpDir, "script.json");
            File.WriteAllText(scriptPath, scriptNoSpeed.Serialize(), new UTF8Encoding(false));

            // 1. Empty directory MUST fail (exit code 2 in CLI, Ok == false in API).
            string emptyDir = Path.Combine(tmpDir, "empty");
            Directory.CreateDirectory(emptyDir);
            AnimVerificationReport emptyRep = AnimationBatchVerifier.RunOnDirectory(emptyDir, scriptNoSpeed);
            Assert(!emptyRep.Ok && emptyRep.Characters.Count == 0 && emptyRep.Diagnostics.Any(d => d.Code == AnimErrorCode.DocumentNotFound),
                "B01: empty directory verification must fail with DocumentNotFound");
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rcEmpty, outEmpty) = RunCli(cliDll, "batch-verify", "--dir", emptyDir, "--script", scriptPath, "--expect-final", "Idle");
                Assert(rcEmpty == 2 && !AnimVerificationReport.Deserialize(outEmpty).Ok, "B01: CLI batch-verify on empty dir must return exit code 2");
            }

            // 2. Binding default float override Speed=3.5 transitions Idle->Walk->Run identically in batch-verify and Engine replay.
            string bindDir = Path.Combine(tmpDir, "bind_override");
            string bindPkg = Path.Combine(tmpDir, "bind_pkg");
            Directory.CreateDirectory(bindDir);
            AnimationControllerDocument loco = AnimationControllerCompiler.CreateLocomotionTemplate(
                "b01_loco", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
            var bindingSpeed = new AnimatorBindingDocument
            {
                BindingId = "bind_runner", EntityGuid = "28520000-0000-4000-8000-000000000001",
                ControllerId = "b01_loco", SkeletonSignature = "humanoid_v1",
                PartEntityGuids = { "28520000-0000-4000-8000-000000000001" },
                DefaultFloatOverrides = { ["Speed"] = 3.5f },
            };
            File.WriteAllText(Path.Combine(bindDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(bindDir, "b01_loco.animcontroller.json"), loco.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(bindDir, "bind_runner.animbinding.json"), bindingSpeed.Serialize(), new UTF8Encoding(false));

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rcWrong, outWrong) = RunCli(cliDll, "batch-verify", "--dir", bindDir, "--script", scriptPath, "--expect-final", "Idle");
                Assert(rcWrong == 2, $"B01: binding override Speed=3.5 expecting Idle must fail (exit 2), got {rcWrong}: {outWrong}");
                AnimVerificationReport repWrong = AnimVerificationReport.Deserialize(outWrong);
                Assert(!repWrong.Ok && repWrong.Characters.Single().FinalStateName == "Run" && repWrong.Characters.Single().PackageReplayed,
                    "B01: binding override Speed=3.5 must report actual final state Run from replayed package");

                var (rcOk, outOk) = RunCli(cliDll, "batch-verify", "--dir", bindDir, "--script", scriptPath, "--out-package", bindPkg, "--expect-final", "Run");
                Assert(rcOk == 0 && AnimVerificationReport.Deserialize(outOk).Ok, $"B01: binding override expecting Run must pass: {outOk}");
            }

            // 3. Dual-track duplicate event 42 at 0.25s (state event + clipMetadata event) MUST fail batch-verify at tick 4!
            string dupDir = Path.Combine(tmpDir, "dup_event");
            Directory.CreateDirectory(dupDir);
            AnimationControllerDocument dupCtrl = AnimationControllerCompiler.CreateLocomotionTemplate(
                "b01_dup", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
            dupCtrl.States[0].Events.Add(new AnimStateEventDoc { Id = "ev_state_42", NormalizedTime = 0.25f, EventId = 42, Payload = 1 });
            var clipMeta = new AnimationClipMetadataDocument
            {
                ClipId = "clip_idle", SourceDurationSeconds = 1.0f,
                Events = { new AnimClipEventDoc { Id = "ev_clip_42", TimeSeconds = 0.25f, EventId = 42, Payload = 2 } },
            };
            var dupBind = new AnimatorBindingDocument
            {
                BindingId = "bind_dup", EntityGuid = "28520000-0000-4000-8000-000000000002",
                ControllerId = "b01_dup", SkeletonSignature = "humanoid_v1",
                PartEntityGuids = { "28520000-0000-4000-8000-000000000002" },
            };
            File.WriteAllText(Path.Combine(dupDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupDir, "b01_dup.animcontroller.json"), dupCtrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupDir, "clip_idle.animclip.json"), clipMeta.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupDir, "bind_dup.animbinding.json"), dupBind.Serialize(), new UTF8Encoding(false));

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rcDup, outDup) = RunCli(cliDll, "batch-verify", "--dir", dupDir, "--script", scriptPath, "--expect-final", "Idle");
                Assert(rcDup == 2, $"B01: dual-track duplicate event 42 must fail CLI batch-verify (exit 2), got {rcDup}: {outDup}");
                AnimVerificationReport repDup = AnimVerificationReport.Deserialize(outDup);
                Assert(!repDup.Ok && repDup.Characters.Single().DuplicateEventCount >= 1 && repDup.JumpTargets.Any(j => j.Tick == 4UL),
                    "B01: dual-track duplicate event 42 must be caught on tick 4");
            }

            // 4. Injected replay divergence fails with exact tick and JumpTarget.
            AnimSimResult baselineSim = AnimationControllerSimulator.Simulate(loco, scriptNoSpeed, null, new[] { lib }, binding: bindingSpeed);
            var divergingRunner = new StubDivergingReplayRunner(baselineSim, divergeTick: 3UL, fakeState: "DivergedState");
            AnimVerificationReport divRep = AnimationBatchVerifier.Run(
                new[] { loco }, new[] { lib }, scriptNoSpeed, bindings: new[] { bindingSpeed },
                options: new AnimBatchVerifyOptions(ExpectedFinalState: "Run", PackageReplayRunner: divergingRunner, RequirePackageReplay: true));
            Assert(!divRep.Ok && divRep.Diagnostics.Any(d => d.Field == "packageReplay.state" && d.Tick == 3UL) &&
                   divRep.JumpTargets.Any(j => j.Tick == 3UL),
                "B01: package replay divergence must fail with exact tick 3 diagnostic and JumpTarget");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // Batch 1 Regression (B03): NotMeasured blocks release, real .aanim FK audit measures 0 delta, fault injection reports exact bone/tick/delta, multi-skeleton matches signature.
    private static void TestB03RealPoseSocketAuditNotMeasuredAndFaultInjection(string? cliDll)
    {
        AnimationLibraryDocument humanoidLib = MakeA5Library();
        var quadrupedLib = new AnimationLibraryDocument
        {
            SourceGuid = "28530000-0000-4000-8000-000000000099",
            Skeleton = new SkeletonDescriptorDoc
            {
                SkeletonId = "skel_quad", Signature = "quadruped_v1",
                Bones = { new SkeletonBoneDoc { Name = "Pelvis", Path = "Pelvis", ParentIndex = -1, BindTranslation = new[] { 0f, 0.8f, 0f } } },
            },
        };
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            "b03_hero", "humanoid_v1", humanoidLib.Clips[0], humanoidLib.Clips[1], humanoidLib.Clips[2], humanoidLib.Clips[3]);
        var binding = new AnimatorBindingDocument
        {
            BindingId = "b03_bind", EntityGuid = "28530000-0000-4000-8000-000000000001",
            ControllerId = "b03_hero", SkeletonSignature = "humanoid_v1",
            PartEntityGuids = { "28530000-0000-4000-8000-000000000001" },
        };
        var script = new AnimationInputScript
        {
            ScriptId = "b03_audit", FixedDeltaSeconds = 0.05f, TickCount = 12UL,
            InitialBools = { ["Grounded"] = true }, InitialFloats = { ["Speed"] = 4.5f },
            Events = { new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave", BlendInSeconds = 0.0f, Priority = 5 } },
        };

        // 1. Missing pose assets -> NotMeasured blocks release (both API and CLI).
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_b03_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string scriptPath = Path.Combine(tmpDir, "script.json");
            File.WriteAllText(scriptPath, script.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tmpDir, "quad.animlib.json"), quadrupedLib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tmpDir, "hero.animlib.json"), humanoidLib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tmpDir, "b03_hero.animcontroller.json"), doc.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tmpDir, "b03_bind.animbinding.json"), binding.Serialize(), new UTF8Encoding(false));

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rcNoPose, outNoPose) = RunCli(cliDll, "batch-verify", "--dir", tmpDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcNoPose == 2, $"B03: missing pose tracks must fail CLI batch-verify (exit 2), got {rcNoPose}: {outNoPose}");
                AnimVerificationReport repNoPose = AnimVerificationReport.Deserialize(outNoPose);
                Assert(!repNoPose.Ok && repNoPose.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.NotMeasured &&
                       repNoPose.Characters.Single().OutOfMaskMaxDelta is null,
                    "B03: missing pose tracks must report NotMeasured and null delta");
            }

            // 2. Multi-skeleton resolution: quadrupedLib listed FIRST must NOT be picked for humanoid_v1 character!
            AnimationAssetPoseEvaluator realEval = MakeA5PoseEvaluator();
            AnimVerificationReport multiSkelRep = AnimationBatchVerifier.Run(
                new[] { doc }, new[] { quadrupedLib, humanoidLib }, script, bindings: new[] { binding },
                options: new AnimBatchVerifyOptions(ExpectedFinalState: "Move", PoseEvaluator: realEval));
            Assert(multiSkelRep.Ok && multiSkelRep.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.Measured &&
                   multiSkelRep.Characters.Single().OutOfMaskMaxDelta == 0.0f,
                "B03: multi-skeleton verifier must match character SkeletonSignature (not libraries[0])");

            // Missing matching skeleton merges audit diagnostics and fails character!
            AnimVerificationReport missingSkelRep = AnimationBatchVerifier.Run(
                new[] { doc }, new[] { quadrupedLib }, script, bindings: new[] { binding },
                options: new AnimBatchVerifyOptions(RequireZeroOutOfMaskDelta: false, PoseEvaluator: realEval));
            Assert(!missingSkelRep.Ok && missingSkelRep.Diagnostics.Count > 0,
                "B03: missing matching skeleton must merge diagnostics and fail character");

            // 3. Fault injection: 1-bone out-of-mask leak on LeftLeg at tick 4 must fail with exact bone, tick, and delta!
            var leakyEval = new FaultInjectingPoseEvaluator(realEval, faultTick: 4UL, leakBoneIndex: 1, leakDy: 0.075f);
            AnimSimLayerAuditReport leakyAudit = AnimationControllerSimulator.AuditLayerAndSockets(
                doc, script, humanoidLib.Skeleton, null, new[] { humanoidLib }, binding: binding, poseEvaluator: leakyEval);
            Assert(leakyAudit.PoseAuditStatus == AnimPoseAuditStatus.Measured &&
                   leakyAudit.WorstOutOfMaskBone == "LeftLeg" && leakyAudit.WorstOutOfMaskTick == 4UL &&
                   leakyAudit.OutOfMaskMaxDelta is >= 0.074f,
                $"B03: fault-injected leak must report LeftLeg @ tick 4 >= 0.075, got {leakyAudit.WorstOutOfMaskBone}@{leakyAudit.WorstOutOfMaskTick}={leakyAudit.OutOfMaskMaxDelta}");

            AnimVerificationReport leakyBatch = AnimationBatchVerifier.Run(
                new[] { doc }, new[] { humanoidLib }, script, bindings: new[] { binding },
                options: new AnimBatchVerifyOptions(ExpectedFinalState: "Move",
                    PoseEvaluator: new FaultInjectingPoseEvaluator(realEval, faultTick: 4UL, leakBoneIndex: 1, leakDy: 0.075f)));
            Assert(!leakyBatch.Ok && leakyBatch.Characters.Single().WorstOutOfMaskBone == "LeftLeg" &&
                   leakyBatch.Characters.Single().WorstOutOfMaskTick == 4UL &&
                   leakyBatch.JumpTargets.Any(j => j.Tick == 4UL),
                "B03: batch verifier must fail on fault-injected out-of-mask bone leak with exact jump target");

            // 4. Write real .aanim into dir -> CLI batch-verify auto-discovers it and PASSES with Measured + PackageReplayed!
            File.WriteAllBytes(Path.Combine(tmpDir, "hero.aanim"), AnimationAssetPoseEvaluator.EncodeAanim(MakeA5ClipTracks()));
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rcOk, outOk) = RunCli(cliDll, "batch-verify", "--dir", tmpDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcOk == 0, $"B03: CLI batch-verify with real .aanim must succeed, got {rcOk}: {outOk}");
                AnimVerificationReport repOk = AnimVerificationReport.Deserialize(outOk);
                Assert(repOk.Ok && repOk.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.Measured &&
                       repOk.Characters.Single().OutOfMaskMaxDelta == 0.0f && repOk.Characters.Single().PackageReplayed,
                    "B03: CLI batch-verify with real .aanim must report Measured 0.0 delta and PackageReplayed");
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private sealed class StubDivergingReplayRunner : IAnimPackageReplayRunner
    {
        private readonly AnimSimResult _baseline;
        private readonly ulong _divergeTick;
        private readonly string _fakeState;
        public StubDivergingReplayRunner(AnimSimResult baseline, ulong divergeTick, string fakeState)
        {
            _baseline = baseline;
            _divergeTick = divergeTick;
            _fakeState = fakeState;
        }

        public AnimPackageReplayResult Replay(
            string packageDirectory, string characterId, string entityGuid, string controllerId, string? overrideMapId,
            bool hasBinding, AnimationInputScript script, IReadOnlyList<AnimationLibraryDocument> libraries)
        {
            var ticks = new List<AnimPackageReplayTick>(_baseline.Ticks.Count);
            foreach (AnimSimTickSnapshot s in _baseline.Ticks)
            {
                ticks.Add(new AnimPackageReplayTick(
                    s.Tick,
                    s.Tick == _divergeTick ? _fakeState : s.ActiveStateName,
                    s.NormalizedTime,
                    s.FiredEvents.Select(static e => e.EventId).ToArray(),
                    s.OverlaySlot?.Active ?? false,
                    s.OverlaySlot?.Weight ?? 0.0f,
                    s.OverlaySlot?.LastReason ?? "None"));
            }
            return new AnimPackageReplayResult { Ticks = ticks };
        }
    }

    private sealed class FaultInjectingPoseEvaluator : IAnimPoseEvaluator
    {
        private readonly IAnimPoseEvaluator _inner;
        private readonly ulong _faultTick;
        private readonly int _leakBoneIndex;
        private readonly float _leakDy;
        private ulong _callTick;

        public FaultInjectingPoseEvaluator(IAnimPoseEvaluator inner, ulong faultTick, int leakBoneIndex, float leakDy)
        {
            _inner = inner;
            _faultTick = faultTick;
            _leakBoneIndex = leakBoneIndex;
            _leakDy = leakDy;
        }

        public bool TryEvaluateTick(
            SkeletonDescriptorDoc skeleton, IReadOnlyList<AnimPoseEvalSample> baseSamples, AnimPoseEvalSample? overlaySample,
            float[]? overlayMaskWeights, float overlayWeight, out AnimEvaluatedPose basePose, out AnimEvaluatedPose finalPose, out string? failureReason)
        {
            ulong cur = _callTick++;
            if (!_inner.TryEvaluateTick(skeleton, baseSamples, overlaySample, overlayMaskWeights, overlayWeight, out basePose, out finalPose, out failureReason))
                return false;
            if (cur == _faultTick && _leakBoneIndex >= 0 && _leakBoneIndex < finalPose.LocalPoses.Length)
            {
                var leaked = (AnimJointTrs[])finalPose.LocalPoses.Clone();
                leaked[_leakBoneIndex] = leaked[_leakBoneIndex] with { Ty = leaked[_leakBoneIndex].Ty + _leakDy };
                finalPose = new AnimEvaluatedPose
                {
                    LocalPoses = leaked,
                    GlobalMatrices = AnimPoseMath.ComputeGlobalBoneMatrices(skeleton, leaked),
                };
            }
            return true;
        }
    }

    // Batch 2 Regression (C01): unified policy/lock/scope/actor authorization on Commit, Undo, Redo, and AnimScope.Intersect.
    private static void TestC01UnifiedAuthorizationAndScopeNarrowing()
    {
        // 1. ReadOnly mode blocks AI Commit, Undo, AND Redo with zero mutation to revision, document, or history.
        var roSession = new AnimationAuthoringSession { Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ReadOnly } };
        AnimationControllerDocument doc = MakeSoldierController();
        roSession.Open(doc);
        AnimCommitResult hEdit = roSession.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 42UL, RequestId = "h-speed-2", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetStateField("state_walk", "speed", "2.0") },
        });
        Assert(hEdit.Ok && hEdit.Revision == 43UL, "C01: Human commit succeeds in ReadOnly AI mode");
        int histBefore = roSession.GetHistory(doc.DocumentId).Count;
        string hashBefore = roSession.Read(doc.DocumentId)!.ComputeSemanticHash();

        AnimCommitResult aiCommit = roSession.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "ai-ro-commit", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetStateField("state_walk", "speed", "3.0") },
        });
        AnimCommitResult aiUndo = roSession.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "ai-ro-undo", Actor = AnimActorKind.Ai,
        });
        Assert(!aiCommit.Ok && aiCommit.Diagnostics[0].Code == AnimErrorCode.ScopeDenied, "C01: ReadOnly blocks AI Commit");
        Assert(!aiUndo.Ok && aiUndo.Diagnostics[0].Code == AnimErrorCode.ScopeDenied, "C01: ReadOnly blocks AI Undo");
        Assert(roSession.Read(doc.DocumentId)!.Revision == 43UL &&
               MathF.Abs(roSession.Read(doc.DocumentId)!.States[1].Speed - 2.0f) < 1e-5f &&
               roSession.Read(doc.DocumentId)!.ComputeSemanticHash() == hashBefore &&
               roSession.GetHistory(doc.DocumentId).Count == histBefore,
            "C01: Denied AI Undo must leave revision, content, and history completely untouched");

        // 2. ScopedAutoApply still forbids AI from undoing a Human commit by default (AllowAiUndoHumanCommits = false).
        roSession.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply };
        AnimCommitResult aiUndoHuman = roSession.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "ai-undo-human", Actor = AnimActorKind.Ai,
        });
        Assert(!aiUndoHuman.Ok && aiUndoHuman.Diagnostics[0].Code == AnimErrorCode.ScopeDenied &&
               roSession.Read(doc.DocumentId)!.Revision == 43UL,
            "C01: AI cannot undo Human transaction by default");

        // 3. AnimScope.Intersect MUST NEVER widen host ceiling when caller specifies an unmentioned aspect!
        var hostTransitionOnly = new AnimScope { TransitionIds = new[] { "edge_idle_move" } };
        var reqStateOnly = new AnimScope { StateIds = new[] { "state_idle" } };
        AnimScope intersected = AnimScope.Intersect(hostTransitionOnly, reqStateOnly);
        Assert(!intersected.Allows("state", "state_idle", "speed") &&
               !intersected.Allows("transition", "edge_idle_move", "blendDurationSeconds") &&
               !intersected.Allows("document", doc.DocumentId, "defaultStateId"),
            "C01: Intersect of disjoint aspect scopes must deny everything, never widen host ceiling");

        roSession.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply, AllowedScope = hostTransitionOnly };
        AnimCommitResult widenAttempt = roSession.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "ai-widen", Actor = AnimActorKind.Ai,
            Scope = reqStateOnly,
            Operations = new[] { AnimOperation.SetStateField("state_idle", "speed", "2.5") },
        });
        Assert(!widenAttempt.Ok && widenAttempt.Diagnostics[0].Code == AnimErrorCode.ScopeDenied &&
               roSession.Read(doc.DocumentId)!.Revision == 43UL,
            "C01: Caller request scope cannot widen host TransitionIds-only ceiling to allow State edits");

        // 4. Post-commit lock blocks AI Undo/Redo of AI's own prior commit!
        roSession.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply };
        AnimCommitResult aiOwn = roSession.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "ai-own-edit", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.SetStateField("state_idle", "speed", "1.4") },
        });
        Assert(aiOwn.Ok && aiOwn.Revision == 44UL, "C01: AI edits unlocked state_idle");
        AnimCommitResult hLock = roSession.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 44UL, RequestId = "h-lock-idle", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.State, TargetId = "state_idle", Owner = "Human" }) },
        });
        Assert(hLock.Ok && hLock.Revision == 45UL, "C01: Human locks state_idle");
        AnimCommitResult aiUndoLocked = roSession.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 45UL, RequestId = "ai-undo-locked", Actor = AnimActorKind.Ai, TargetRevision = 44UL,
        });
        Assert(!aiUndoLocked.Ok && aiUndoLocked.Diagnostics[0].Code == AnimErrorCode.TargetLocked &&
               roSession.Read(doc.DocumentId)!.Revision == 45UL &&
               MathF.Abs(roSession.Read(doc.DocumentId)!.States[0].Speed - 1.4f) < 1e-5f,
            "C01: AI Undo must respect live Human locks and leave state untouched");

        // 5. Loopback server also rejects AI Undo under ProposeOnly mode.
        roSession.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ProposeOnly };
        using var server = new AnimationAuthoringServer(roSession);
        using var client = new AnimationAuthoringClient(server.Discovery);
        string lbResp = client.CallRaw("anim.undo", w =>
        {
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("expectedRevision", 45UL);
            w.WriteString("requestId", "lb-ai-undo");
            w.WriteString("actor", "Ai");
        });
        Assert(lbResp.Contains("\"ok\":false", StringComparison.Ordinal) && lbResp.Contains("ScopeDenied", StringComparison.Ordinal) &&
               roSession.Read(doc.DocumentId)!.Revision == 45UL,
            "C01: Loopback anim.undo must enforce ProposeOnly policy for AI");
    }

    // Batch 2 Regression (C02): targeted undo protects nested events, blend children, and transitions under created states.
    private static void TestC02NestedSubtreeUndoProtection()
    {
        var session = new AnimationAuthoringSession { Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply } };
        AnimationControllerDocument doc = MakeSoldierController();
        session.Open(doc);

        // 1. Exact C02 repro: AI adds state S containing event e; Human changes e.payload -> 7; Human undoes AI's rev -> MUST FAIL!
        var stateWithEvent = new AnimStateDoc
        {
            Id = "state_attack", Name = "Attack", ClipRef = "clip_attack",
            Events = { new AnimStateEventDoc { Id = "ev_hit", NormalizedTime = 0.4f, EventId = 9, Payload = 1, TrackName = "combat" } },
        };
        AnimCommitResult aiAdd = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 42UL, RequestId = "c02-ai-add", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.AddState(stateWithEvent) },
        });
        Assert(aiAdd.Ok && aiAdd.Revision == 43UL, "C02: AI adds state_attack with nested ev_hit");

        AnimCommitResult humanEditEv = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "c02-h-ev", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetStateEventField("state_attack", "ev_hit", "payload", "7") },
        });
        Assert(humanEditEv.Ok && humanEditEv.Revision == 44UL, "C02: Human updates nested ev_hit.payload to 7");

        AnimCommitResult undoBlocked = session.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 44UL, RequestId = "c02-undo-ai", Actor = AnimActorKind.Human, TargetRevision = 43UL,
        });
        Assert(!undoBlocked.Ok && undoBlocked.Diagnostics[0].Code == AnimErrorCode.UndoDependencyBlocked &&
               undoBlocked.Diagnostics[0].ObjectId == "ev_hit" &&
               undoBlocked.Diagnostics[0].Actual!.Contains("44", StringComparison.Ordinal),
            $"C02: Undoing AddState after nested event edit must fail with UndoDependencyBlocked naming ev_hit & rev 44, got {undoBlocked.Diagnostics.FirstOrDefault()}");
        AnimationControllerDocument afterBlocked = session.Read(doc.DocumentId)!;
        Assert(afterBlocked.Revision == 44UL &&
               afterBlocked.States.Any(static s => s.Id == "state_attack") &&
               afterBlocked.States.Single(static s => s.Id == "state_attack").Events.Single(static e => e.Id == "ev_hit").Payload == 7,
            "C02: Blocked undo must preserve state_attack and Human's ev_hit.payload=7");

        // 2. Nested Blend1D child protection: AI adds Blend1D state; Human edits child threshold -> undo AI rev blocked!
        var blendState = new AnimStateDoc
        {
            Id = "state_strafe", Name = "Strafe", MotionKind = AnimMotionKind.Blend1D, BlendParameterId = "param_speed",
            BlendChildren =
            {
                new AnimBlend1DChildDoc { Id = "bc_l", ClipRef = "clip_walk", Threshold = -1.0f },
                new AnimBlend1DChildDoc { Id = "bc_r", ClipRef = "clip_walk", Threshold = 1.0f },
            },
        };
        AnimCommitResult aiAddBlend = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 44UL, RequestId = "c02-ai-blend", Actor = AnimActorKind.Ai,
            Operations = new[] { AnimOperation.AddState(blendState) },
        });
        Assert(aiAddBlend.Ok && aiAddBlend.Revision == 45UL, "C02: AI adds Blend1D state_strafe");
        AnimCommitResult hEditChild = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 45UL, RequestId = "c02-h-bc", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetBlendChildField("state_strafe", "bc_r", "threshold", "2.5") },
        });
        Assert(hEditChild.Ok && hEditChild.Revision == 46UL, "C02: Human edits nested blend child bc_r.threshold");
        AnimCommitResult undoBlendBlocked = session.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 46UL, RequestId = "c02-undo-blend", Actor = AnimActorKind.Human, TargetRevision = 45UL,
        });
        Assert(!undoBlendBlocked.Ok && undoBlendBlocked.Diagnostics[0].Code == AnimErrorCode.UndoDependencyBlocked &&
               undoBlendBlocked.Diagnostics[0].ObjectId == "bc_r",
            "C02: Undoing AddState after nested blend child edit must fail with UndoDependencyBlocked");

        // 3. Unrelated node edit must STILL allow selective undo of an independent AI state!
        AnimCommitResult aiIndep = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 46UL, RequestId = "c02-ai-indep", Actor = AnimActorKind.Ai,
            Operations = new[]
            {
                AnimOperation.AddState(new AnimStateDoc
                {
                    Id = "state_taunt", Name = "Taunt", ClipRef = "clip_idle",
                    Events = { new AnimStateEventDoc { Id = "ev_taunt_fx", NormalizedTime = 0.5f, EventId = 99 } },
                }),
            },
        });
        Assert(aiIndep.Ok && aiIndep.Revision == 47UL, "C02: AI adds unrelated state_taunt");
        AnimCommitResult hUnrelated = session.Commit(new AnimCommitRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 47UL, RequestId = "c02-h-unrel", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.SetStateEventField("state_walk", "ev_foot_l", "payload", "33") },
        });
        Assert(hUnrelated.Ok && hUnrelated.Revision == 48UL, "C02: Human edits ev_foot_l on state_walk (different parent)");
        AnimCommitResult undoIndep = session.Undo(new AnimUndoRequest
        {
            DocumentId = doc.DocumentId, ExpectedRevision = 48UL, RequestId = "c02-undo-indep", Actor = AnimActorKind.Human, TargetRevision = 47UL,
        });
        Assert(undoIndep.Ok && undoIndep.Revision == 49UL &&
               !session.Read(doc.DocumentId)!.States.Any(static s => s.Id == "state_taunt") &&
               session.Read(doc.DocumentId)!.States.Single(static s => s.Id == "state_walk").Events.Single(static e => e.Id == "ev_foot_l").Payload == 33,
            "C02: Selective undo of unrelated state_taunt must succeed without losing Human's state_walk/ev_foot_l edit");
    }

    // Batch 2 Regression (C03): strict LIFO redo order (1->2->3->undo->undo->redo=2->redo=3) & equal-priority transition order preservation.
    private static void TestC03LifoRedoAndTransitionOrderPreservation()
    {
        // 1. LIFO Redo: speed 1 -> 2 -> 3, Undo x2 -> 1, Redo #1 -> 2, Redo #2 -> 3, Undo x2 -> 1!
        var session = new AnimationAuthoringSession();
        AnimationControllerDocument doc = MakeSoldierController();
        session.Open(doc);

        Assert(session.Commit(new AnimCommitRequest { DocumentId = doc.DocumentId, ExpectedRevision = 42UL, RequestId = "sp-2", Actor = AnimActorKind.Human, Operations = new[] { AnimOperation.SetStateField("state_walk", "speed", "2.0") } }).Ok, "C03: speed -> 2");
        Assert(session.Commit(new AnimCommitRequest { DocumentId = doc.DocumentId, ExpectedRevision = 43UL, RequestId = "sp-3", Actor = AnimActorKind.Human, Operations = new[] { AnimOperation.SetStateField("state_walk", "speed", "3.0") } }).Ok, "C03: speed -> 3");

        AnimCommitResult u1 = session.Undo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 44UL, RequestId = "u1" });
        Assert(u1.Ok && MathF.Abs(session.Read(doc.DocumentId)!.States[1].Speed - 2.0f) < 1e-5f, "C03: Undo #1 -> 2.0");
        AnimCommitResult u2 = session.Undo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 45UL, RequestId = "u2" });
        Assert(u2.Ok && MathF.Abs(session.Read(doc.DocumentId)!.States[1].Speed - 1.0f) < 1e-5f, "C03: Undo #2 -> 1.0");

        AnimCommitResult r1 = session.Redo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 46UL, RequestId = "r1" });
        Assert(r1.Ok && MathF.Abs(session.Read(doc.DocumentId)!.States[1].Speed - 2.0f) < 1e-5f,
            $"C03: Redo #1 must restore 2.0 (LIFO), got {session.Read(doc.DocumentId)!.States[1].Speed}");
        AnimCommitResult r2 = session.Redo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 47UL, RequestId = "r2" });
        Assert(r2.Ok && MathF.Abs(session.Read(doc.DocumentId)!.States[1].Speed - 3.0f) < 1e-5f,
            $"C03: Redo #2 must restore 3.0 cleanly without UndoConflict, got ok={r2.Ok}, speed={session.Read(doc.DocumentId)!.States[1].Speed}");

        AnimCommitResult u3 = session.Undo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 48UL, RequestId = "u3" });
        AnimCommitResult u4 = session.Undo(new AnimUndoRequest { DocumentId = doc.DocumentId, ExpectedRevision = 49UL, RequestId = "u4" });
        Assert(u3.Ok && u4.Ok && MathF.Abs(session.Read(doc.DocumentId)!.States[1].Speed - 1.0f) < 1e-5f,
            "C03: Undo after Redo must unwind cleanly in LIFO order back to 1.0");

        // 2. Equal-priority transition order preservation on RemoveTransition + Undo:
        AnimationLibraryDocument lib = MakeA5Library();
        var tieDoc = new AnimationControllerDocument
        {
            DocumentId = "c03_tie", SkeletonSignature = "humanoid_v1", DefaultStateId = "st_idle",
            Parameters = { new AnimParameterDoc { Id = "p_speed", Name = "Speed", Kind = AnimParamKind.Float, DefaultFloat = 0.0f } },
            States =
            {
                new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = "clip_idle", ClipRef = "Idle", Loop = true },
                new AnimStateDoc { Id = "st_walk", Name = "Walk", ClipId = "clip_walk", ClipRef = "Walk", Loop = true },
                new AnimStateDoc { Id = "st_run", Name = "Run", ClipId = "clip_run", ClipRef = "Run", Loop = true },
            },
            Transitions =
            {
                new AnimTransitionDoc { Id = "tr_first_walk", FromStateId = "st_idle", ToStateId = "st_walk", Priority = 10, Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 1.0f } } },
                new AnimTransitionDoc { Id = "tr_second_run", FromStateId = "st_idle", ToStateId = "st_run", Priority = 10, Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 1.0f } } },
            },
        };
        var script = new AnimationInputScript
        {
            ScriptId = "c03_tie_script", FixedDeltaSeconds = 0.05f, TickCount = 8UL,
            InitialFloats = { ["Speed"] = 3.0f },
        };
        string origHash = tieDoc.ComputeSemanticHash();
        AnimSimResult origSim = AnimationControllerSimulator.Simulate(tieDoc, script, null, new[] { lib });
        Assert(origSim.Ok && origSim.Ticks[^1].ActiveStateName == "Walk", "C03: First equal-priority edge tr_first_walk wins initially");

        var tieSession = new AnimationAuthoringSession();
        tieSession.Open(tieDoc);
        Assert(tieSession.Commit(new AnimCommitRequest
        {
            DocumentId = "c03_tie", ExpectedRevision = 1UL, RequestId = "rm-first", Actor = AnimActorKind.Human,
            Operations = new[] { AnimOperation.RemoveTransition("tr_first_walk") },
        }).Ok, "C03: Remove first equal-priority transition");
        AnimSimResult removedSim = AnimationControllerSimulator.Simulate(tieSession.Read("c03_tie")!, script, null, new[] { lib });
        Assert(removedSim.Ticks[^1].ActiveStateName == "Run", "C03: After removing tr_first_walk, tr_second_run wins");

        Assert(tieSession.Undo(new AnimUndoRequest
        {
            DocumentId = "c03_tie", ExpectedRevision = 2UL, RequestId = "undo-rm-first", Actor = AnimActorKind.Human,
        }).Ok, "C03: Undo RemoveTransition succeeds");
        AnimationControllerDocument restored = tieSession.Read("c03_tie")!;
        Assert(restored.Transitions[0].Id == "tr_first_walk" && restored.Transitions[1].Id == "tr_second_run",
            "C03: Undo must restore removed transition to its original order before tr_second_run");
        Assert(restored.ComputeSemanticHash() == origHash, "C03: SemanticHash must match original after Undo");
        AnimSimResult restoredSim = AnimationControllerSimulator.Simulate(restored, script, null, new[] { lib });
        Assert(restoredSim.Ticks.Select(static t => t.ActiveStateName).SequenceEqual(origSim.Ticks.Select(static t => t.ActiveStateName)),
            "C03: Tick-by-tick trajectory must match original (Walk) after Undo");
    }

    // Batch 3 Regression (R01): non-looping Blend1D clamp, short-target crossfade completion, and A->B->C snapshot.
    private static void TestR01NonLoopingBlend1DShortTargetAndInterruptSnapshot()
    {
        const float dt = 0.1f;

        // 1. Non-looping Blend1D clamps children to end frame instead of wrapping to 0s (AnimatorHost & Simulator parity).
        {
            var gb = new AnimationGraphBuilder();
            AnimationParamId pBlend = gb.AddFloat("Blend", 0.5f);
            gb.AddBlend1DState("OneShotBlend", pBlend, new[]
            {
                new AnimationBlend1DChild("Low", 0.0f, TimeScale: 1.0f, PhaseOffset: 0.0f),
                new AnimationBlend1DChild("High", 1.0f, TimeScale: 1.0f, PhaseOffset: 0.0f),
            }, loop: false, speed: 1.0f, syncNormalizedPhase: true, isDefault: true);
            AnimationGraph graph = gb.Build();

            EntityGuid e = EntityGuid.Parse("30100001-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(e, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(e, new AnimationClipInfo("Low", 1.0f, true, 2u));
            anims.RegisterClip(e, new AnimationClipInfo("High", 1.0f, true, 2u));

            var host = new AnimatorHost();
            var mod = new DelegateModule(
                onStart: _ => host.Attach(e, graph),
                onFixed: (ctx, stepDt) => host.Step(ctx, stepDt));
            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, dt, 12, Array.Empty<InputReplayEvent>()), animations: anims);

            Assert(host.TryGetState(e, out AnimatorSnapshot snap), "R01: Blend1D snapshot available");
            Assert(MathF.Abs(snap.NormalizedTime - 1.0f) < 1e-4f && !snap.IsPlaying,
                $"R01: Non-looping Blend1D must finish at norm=1, got norm={snap.NormalizedTime}, playing={snap.IsPlaying}");
            Assert(anims.TryGetLastPoseCommand(e, out AnimationPoseCommand pose) && pose.SampleCount == 2,
                "R01: Non-looping Blend1D must emit 2 child pose samples");
            Assert(MathF.Abs(pose.Sample0.TimeSeconds - 1.0f) < 1e-4f && MathF.Abs(pose.Sample1.TimeSeconds - 1.0f) < 1e-4f,
                $"R01: Non-looping Blend1D children must clamp to end frame 1.0s (not wrap to 0), got ({pose.Sample0.TimeSeconds}, {pose.Sample1.TimeSeconds})");

            // Authoring Simulator must also clamp both child sample times to 1.0s.
            var lib = new AnimationLibraryDocument
            {
                Skeleton = new SkeletonDescriptorDoc { SkeletonId = "skel_r01", Signature = "skel_r01" },
                Clips =
                {
                    new AnimationLibraryClipDoc { ClipId = "c_low", Name = "Low", DurationSeconds = 1.0f, SkeletonSignature = "skel_r01" },
                    new AnimationLibraryClipDoc { ClipId = "c_high", Name = "High", DurationSeconds = 1.0f, SkeletonSignature = "skel_r01" },
                },
            };
            var doc = new AnimationControllerDocument
            {
                DocumentId = "ctrl_r01_b1d", SkeletonSignature = "skel_r01", DefaultStateId = "st_b1d",
                Parameters = { new AnimParameterDoc { Id = "p_blend", Name = "Blend", Kind = AnimParamKind.Float, DefaultFloat = 0.5f } },
                States =
                {
                    new AnimStateDoc
                    {
                        Id = "st_b1d", Name = "OneShotBlend", MotionKind = AnimMotionKind.Blend1D,
                        BlendParameterId = "p_blend", Loop = false, SyncNormalizedPhase = true,
                        BlendChildren =
                        {
                            new AnimBlend1DChildDoc { Id = "ch0", ClipId = "c_low", ClipRef = "Low", Threshold = 0.0f },
                            new AnimBlend1DChildDoc { Id = "ch1", ClipId = "c_high", ClipRef = "High", Threshold = 1.0f },
                        },
                    },
                },
            };
            var script = new AnimationInputScript { ScriptId = "r01_b1d", FixedDeltaSeconds = dt, TickCount = 12UL };
            AnimSimResult sim = AnimationControllerSimulator.Simulate(doc, script, null, new[] { lib });
            Assert(sim.Ok && sim.Ticks[^1].BlendWeights is { Count: 2 } bw &&
                   MathF.Abs(bw[0].SampleTimeSeconds - 1.0f) < 1e-4f &&
                   MathF.Abs(bw[1].SampleTimeSeconds - 1.0f) < 1e-4f,
                "R01: Simulator must also clamp non-looping Blend1D children to end frame 1.0s");
        }

        // 2. Short non-looping target B (0.1s) during 0.5s crossfade completes to 100% B and fires end event once.
        {
            var gb = new AnimationGraphBuilder();
            gb.AddState("A", "ClipA", loop: true, speed: 1.0f, isDefault: true);
            AnimationStateId stB = gb.AddState("B", "ClipB", loop: false, speed: 1.0f,
                events: new[] { new AnimationTimelineEventDef(1.0f, 77) });
            AnimationGraph graph = gb.Build();

            EntityGuid e = EntityGuid.Parse("30100002-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(e, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(e, new AnimationClipInfo("ClipA", 1.0f, true, 2u));
            anims.RegisterClip(e, new AnimationClipInfo("ClipB", 0.1f, true, 2u));

            var host = new AnimatorHost();
            int endEvents = 0;
            AnimationPoseCommand pTick1 = default, pTick2 = default, pTick11 = default;
            int endEventsAfterTick1 = -1;
            var mod = new DelegateModule(
                onStart: _ =>
                {
                    host.Attach(e, graph);
                    host.SetForceDynamicPath(e, true);
                },
                onFixed: (ctx, stepDt) =>
                {
                    if (ctx.TickCount == 1UL) host.ForceState(e, stB, blendDurationSeconds: 0.5f);
                    host.Step(ctx, stepDt);
                    foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>())
                        if (ev.EventId == 77) endEvents++;
                    if (ctx.TickCount == 1UL)
                    {
                        anims.TryGetLastPoseCommand(e, out pTick1);
                        endEventsAfterTick1 = endEvents;
                    }
                    else if (ctx.TickCount == 2UL)
                    {
                        anims.TryGetLastPoseCommand(e, out pTick2);
                    }
                    else if (ctx.TickCount == 11UL)
                    {
                        anims.TryGetLastPoseCommand(e, out pTick11);
                    }
                });
            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, dt, 12, Array.Empty<InputReplayEvent>()), animations: anims);

            Assert(pTick1.SampleCount == 2 &&
                   MathF.Abs(pTick1.Sample0.Weight - 0.8f) < 1e-4f && MathF.Abs(pTick1.Sample1.Weight - 0.2f) < 1e-4f,
                $"R01: Tick 1 expected A=0.8/B=0.2, got count={pTick1.SampleCount} w=({pTick1.Sample0.Weight},{pTick1.Sample1.Weight})");
            Assert(endEventsAfterTick1 == 1, $"R01: End event should fire once on tick 1, got {endEventsAfterTick1}");

            Assert(pTick2.SampleCount == 2 &&
                   MathF.Abs(pTick2.Sample0.Weight - 0.6f) < 1e-4f && MathF.Abs(pTick2.Sample1.Weight - 0.4f) < 1e-4f &&
                   MathF.Abs(pTick2.Sample1.TimeSeconds - 0.1f) < 1e-4f,
                $"R01: Tick 2 crossfade must continue to A=0.6/B=0.4 @ 0.1s, got count={pTick2.SampleCount} w=({pTick2.Sample0.Weight},{pTick2.Sample1.Weight})");

            Assert(pTick11.SampleCount == 1 && pTick11.Sample0.ClipIndex == 1u &&
                   MathF.Abs(pTick11.Sample0.Weight - 1.0f) < 1e-4f && MathF.Abs(pTick11.Sample0.TimeSeconds - 0.1f) < 1e-4f,
                $"R01: Tick 11 must finish at 100% B @ 0.1s, got count={pTick11.SampleCount} clip={pTick11.Sample0.ClipIndex} w={pTick11.Sample0.Weight}");
            Assert(endEvents == 1, $"R01: End event must fire exactly once across 12 ticks, got {endEvents}");
        }

        // 3. A -> B -> C mid-blend interrupt preserves frozen A+B snapshot smoothly instead of popping A out.
        {
            var gb = new AnimationGraphBuilder();
            gb.AddState("A", "ClipA", loop: true, speed: 1.0f, isDefault: true);
            AnimationStateId stB = gb.AddState("B", "ClipB", loop: true, speed: 1.0f);
            AnimationStateId stC = gb.AddState("C", "ClipC", loop: true, speed: 1.0f);
            AnimationGraph graph = gb.Build();

            EntityGuid e = EntityGuid.Parse("30100003-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(e, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(e, new AnimationClipInfo("ClipA", 1.0f, true, 2u));
            anims.RegisterClip(e, new AnimationClipInfo("ClipB", 1.0f, true, 2u));
            anims.RegisterClip(e, new AnimationClipInfo("ClipC", 1.0f, true, 2u));

            var host = new AnimatorHost();
            AnimationPoseCommand pAB = default, pABC = default, pFinal = default;
            var mod = new DelegateModule(
                onStart: _ =>
                {
                    host.Attach(e, graph);
                    host.SetForceDynamicPath(e, true);
                },
                onFixed: (ctx, stepDt) =>
                {
                    if (ctx.TickCount == 1UL) host.ForceState(e, stB, blendDurationSeconds: 0.5f);
                    else if (ctx.TickCount == 2UL) host.ForceState(e, stC, blendDurationSeconds: 0.5f);
                    host.Step(ctx, stepDt);
                    if (ctx.TickCount == 1UL) anims.TryGetLastPoseCommand(e, out pAB);
                    else if (ctx.TickCount == 2UL) anims.TryGetLastPoseCommand(e, out pABC);
                    else if (ctx.TickCount == 7UL) anims.TryGetLastPoseCommand(e, out pFinal);
                });
            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, dt, 8, Array.Empty<InputReplayEvent>()), animations: anims);

            Assert(pAB.SampleCount == 2 && pAB.Sample0.ClipIndex == 0u && MathF.Abs(pAB.Sample0.Weight - 0.8f) < 1e-4f &&
                   pAB.Sample1.ClipIndex == 1u && MathF.Abs(pAB.Sample1.Weight - 0.2f) < 1e-4f,
                "R01: Tick 1 pre-interrupt must be A=0.8, B=0.2");
            Assert(pABC.SampleCount == 3 &&
                   pABC.Sample0.ClipIndex == 0u && MathF.Abs(pABC.Sample0.Weight - 0.64f) < 1e-4f &&
                   pABC.Sample1.ClipIndex == 1u && MathF.Abs(pABC.Sample1.Weight - 0.16f) < 1e-4f &&
                   pABC.Sample2.ClipIndex == 2u && MathF.Abs(pABC.Sample2.Weight - 0.20f) < 1e-4f,
                $"R01: Expected A=0.64, B=0.16, C=0.20, got count={pABC.SampleCount} ({pABC.Sample0.ClipIndex}:{pABC.Sample0.Weight}, {pABC.Sample1.ClipIndex}:{pABC.Sample1.Weight}, {pABC.Sample2.ClipIndex}:{pABC.Sample2.Weight})");
            Assert(pFinal.SampleCount == 1 && pFinal.Sample0.ClipIndex == 2u && MathF.Abs(pFinal.Sample0.Weight - 1.0f) < 1e-4f,
                "R01: Interrupt blend must converge cleanly to pure C 100%");
        }
    }

    // Batch 3 Regression (R02): dynamic path release + phase handover, Detach/re-Attach, and late/replaced clip rebinding.
    private static void TestR02DynamicHandoverDetachAndLateClips()
    {
        const float dt = 0.1f;

        // 1. ForceDynamicPath true -> false releases pose control and hands phase smoothly to normal playback.
        {
            var gb = new AnimationGraphBuilder();
            gb.AddState("Idle", "ClipA", loop: true, speed: 1.0f, isDefault: true);
            AnimationGraph graph = gb.Build();

            EntityGuid e = EntityGuid.Parse("30200001-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(e, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(e, new AnimationClipInfo("ClipA", 2.0f, true, 2u));

            var host = new AnimatorHost();
            AnimationState afterDynTick = default, afterHandover12 = default, afterReattach = default;
            AnimationPoseCommand releaseCmd = default;
            // ReplayRunner steps anims AFTER OnFixedUpdate on each tick.
            // Ticks 0..11 (12 ticks): tick 0 dynamic (0.1s), ticks 1..11 direct playback -> total 1.2s!
            ReplayRunner.RunHeadless(
                new DelegateModule(
                    onStart: _ =>
                    {
                        host.Attach(e, graph);
                        host.SetForceDynamicPath(e, true);
                    },
                    onFixed: (ctx, stepDt) =>
                    {
                        if (ctx.TickCount == 1UL) host.SetForceDynamicPath(e, false);
                        host.Step(ctx, stepDt);
                        ctx.Animations.Step(stepDt);
                        if (ctx.TickCount == 0UL) afterDynTick = anims.GetState(e);
                        else if (ctx.TickCount == 1UL) anims.TryGetLastPoseCommand(e, out releaseCmd);
                    }),
                world, new InputReplay(TestScene, dt, 12, Array.Empty<InputReplayEvent>()), animations: anims);
            afterHandover12 = anims.GetState(e);

            Assert(MathF.Abs(afterDynTick.TimeSeconds - 0.1f) < 1e-4f, "R02: Tick 0 pose-driven at 0.1s");
            Assert(releaseCmd.SampleCount == 0, "R02: Turning off ForceDynamicPath must emit 0-sample pose release command");
            Assert(afterHandover12.Playing && MathF.Abs(afterHandover12.TimeSeconds - 1.2f) < 1e-3f,
                $"R02: Direct playback must advance cleanly to 1.2s after release, got playing={afterHandover12.Playing} t={afterHandover12.TimeSeconds}");

            // Detach while pose-driven + re-Attach plain graph must flush release before Play() without throwing.
            var host2 = new AnimatorHost();
            var anims2 = new HeadlessAnimationView();
            anims2.RegisterClip(e, new AnimationClipInfo("ClipA", 2.0f, true, 2u));
            ReplayRunner.RunHeadless(
                new DelegateModule(
                    onStart: _ =>
                    {
                        host2.Attach(e, graph);
                        host2.SetForceDynamicPath(e, true);
                    },
                    onFixed: (ctx, stepDt) =>
                    {
                        if (ctx.TickCount == 1UL)
                        {
                            Assert(host2.Detach(e), "R02: Detach succeeds");
                            host2.Attach(e, graph);
                        }
                        host2.Step(ctx, stepDt);
                        ctx.Animations.Step(stepDt);
                    }),
                world, new InputReplay(TestScene, dt, 3, Array.Empty<InputReplayEvent>()), animations: anims2);
            afterReattach = anims2.GetState(e);
            Assert(afterReattach.Playing && MathF.Abs(afterReattach.TimeSeconds - 0.2f) < 1e-3f,
                $"R02: Re-attached plain graph after pose-driven Detach must play cleanly to 0.2s, got t={afterReattach.TimeSeconds}");

            // Detach leaving AnimatorHost empty (Count == 0) must still flush 0-sample release on Step().
            var host3 = new AnimatorHost();
            var anims3 = new HeadlessAnimationView();
            anims3.RegisterClip(e, new AnimationClipInfo("ClipA", 2.0f, true, 2u));
            ReplayRunner.RunHeadless(
                new DelegateModule(
                    onStart: _ =>
                    {
                        host3.Attach(e, graph);
                        host3.SetForceDynamicPath(e, true);
                    },
                    onFixed: (ctx, stepDt) =>
                    {
                        if (ctx.TickCount == 1UL) Assert(host3.Detach(e) && host3.Count == 0, "R02: Detach empties host");
                        host3.Step(ctx, stepDt);
                        ctx.Animations.Step(stepDt);
                    }),
                world, new InputReplay(TestScene, dt, 2, Array.Empty<InputReplayEvent>()), animations: anims3);
            anims3.Play(e, "ClipA", loop: true, speed: 1.0f, blendDurationSeconds: 0.0f); // Throws if still pose-driven!
            Assert(anims3.GetState(e).Playing, "R02: Direct Play succeeds after empty-host Detach flush");
        }

        // 2. Partial late-arriving clips (A, B initial -> C registered later) and same-count clip replacement.
        {
            var gb = new AnimationGraphBuilder();
            gb.AddState("A", "ClipA", loop: true, speed: 1.0f, isDefault: true);
            gb.AddState("B", "ClipB", loop: true, speed: 1.0f);
            AnimationStateId stC = gb.AddState("C", "ClipC", loop: true, speed: 1.0f);
            AnimationGraph graph = gb.Build();

            EntityGuid e = EntityGuid.Parse("30200002-0000-4000-8000-000000000001");
            var world = new HeadlessWorldView();
            world.SeedEntity(e, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            anims.RegisterClip(e, new AnimationClipInfo("ClipA", 1.0f, true, 2u));
            anims.RegisterClip(e, new AnimationClipInfo("ClipB", 1.0f, true, 2u));

            var host = new AnimatorHost();
            AnimationClipBindingStatus stCBefore = default, stCAfter = default;
            AnimatorSnapshot snapBeforeC = default, snapAfterC = default, snapReplacedC = default;
            AnimationPoseCommand poseC = default;
            var mod = new DelegateModule(
                onStart: _ =>
                {
                    host.Attach(e, graph);
                    host.SetForceDynamicPath(e, true);
                },
                onFixed: (ctx, stepDt) =>
                {
                    if (ctx.TickCount == 1UL) host.ForceState(e, stC);
                    else if (ctx.TickCount == 2UL) anims.RegisterClip(e, new AnimationClipInfo("ClipC", 1.5f, true, 2u));
                    else if (ctx.TickCount == 4UL) anims.ReplaceClip(e, 2u, new AnimationClipInfo("ClipC", 3.0f, true, 2u));

                    host.Step(ctx, stepDt);

                    if (ctx.TickCount == 0UL) host.TryGetBindingStatus(e, stC.Index, out stCBefore);
                    else if (ctx.TickCount == 1UL) host.TryGetState(e, out snapBeforeC);
                    else if (ctx.TickCount == 3UL)
                    {
                        host.TryGetBindingStatus(e, stC.Index, out stCAfter);
                        host.TryGetState(e, out snapAfterC);
                        anims.TryGetLastPoseCommand(e, out poseC);
                    }
                    else if (ctx.TickCount == 4UL) host.TryGetState(e, out snapReplacedC);
                });
            ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, dt, 5, Array.Empty<InputReplayEvent>()), animations: anims);

            Assert(stCBefore == AnimationClipBindingStatus.Missing, "R02: C starts Missing when only A and B are registered");
            Assert(snapBeforeC.StateIndex == stC.Index && !snapBeforeC.IsPlaying,
                "R02: Unbound state C does not pretend to play before clip arrives");
            Assert(stCAfter == AnimationClipBindingStatus.Bound, "R02: Late-arriving clip C must rebind cleanly");
            Assert(snapAfterC.StateIndex == stC.Index && snapAfterC.IsPlaying &&
                   MathF.Abs(snapAfterC.ClipDurationSeconds - 1.5f) < 1e-4f,
                $"R02: State C must start playing at duration 1.5s once registered, got playing={snapAfterC.IsPlaying} dur={snapAfterC.ClipDurationSeconds}");
            Assert(poseC.Sample0.ClipIndex == 2u, $"R02: Pose submission must switch to late clip C (idx 2), got {poseC.Sample0.ClipIndex}");
            Assert(MathF.Abs(snapReplacedC.ClipDurationSeconds - 3.0f) < 1e-4f,
                $"R02: Same-count clip replacement must rebind duration to 3.0s, got {snapReplacedC.ClipDurationSeconds}");
        }
    }

    // Batch 3 Regression (N04): swapped runtime joint array order remaps bone mask and sockets by bone name.
    private static void TestN04SwappedJointOrderMaskAndSocketRemapping()
    {
        // Compile against skeleton [Hips=0, Hand=1, Foot=2].
        var skelCompile = new SkeletonDescriptorDoc
        {
            SkeletonId = "n04_skel",
            Signature = "skel_n04_shared",
            Bones =
            {
                new SkeletonBoneDoc { Name = "Hips", Path = "Hips", ParentIndex = -1 },
                new SkeletonBoneDoc { Name = "Hand", Path = "Hips/Hand", ParentIndex = 0 },
                new SkeletonBoneDoc { Name = "Foot", Path = "Hips/Foot", ParentIndex = 0 },
            },
        };
        var lib = new AnimationLibraryDocument
        {
            Skeleton = skelCompile,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "c_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = skelCompile.Signature },
                new AnimationLibraryClipDoc { ClipId = "c_wave", Name = "Wave", DurationSeconds = 0.5f, SkeletonSignature = skelCompile.Signature },
            },
        };
        var doc = new AnimationControllerDocument
        {
            DocumentId = "ctrl_n04", SkeletonSignature = skelCompile.Signature, DefaultStateId = "st_idle",
            States = { new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = "c_idle", ClipRef = "Idle", Loop = true } },
            BoneMasks =
            {
                new AnimBoneMaskDoc
                {
                    Id = "mask_upper", Name = "UpperBody", RootBone = "Hand", IncludeSubtree = false,
                    DefaultWeight = 1.0f, BoneWeightOverrides = { ["Hand"] = 0.75f },
                },
            },
            Sockets =
            {
                new AnimBoneSocketDoc { Id = "sock_hand", Name = "RightHandSocket", BoneName = "Hand", LocalPosition = new[] { 0.1f, 0.2f, 0.3f } },
            },
            OverlaySlot = new AnimOverlaySlotDoc { Name = "UpperBody", MaskId = "mask_upper" },
        };

        AnimationCompileResult comp = AnimationControllerCompiler.Compile(doc, new[] { lib });
        Assert(comp.Ok && comp.Compiled is not null, "N04: Compile succeeds");
        Assert(comp.Compiled!.Sockets[0].JointIndex == 1 &&
               comp.Compiled.BoneMasks[0].JointWeights.SequenceEqual(new[] { 0.0f, 0.75f, 0.0f }),
            "N04: Precompiled artifact has compile-time order [Hips=0, Hand=1, Foot=2]");

        // Runtime loads compiled JSON and attaches to an entity with swapped joint array [Hips=0, Foot=1, Hand=2].
        AnimationGraph graph = AnimationGraphLoader.LoadCompiledJson(comp.Compiled.Serialize());
        EntityGuid e = EntityGuid.Parse("30400001-0000-4000-8000-000000000001");
        var world = new HeadlessWorldView();
        world.SeedEntity(e, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(e, new AnimationClipInfo("Idle", 1.0f, true, 3u));
        anims.RegisterClip(e, new AnimationClipInfo("Wave", 0.5f, true, 3u));
        anims.RegisterJoints(e, new[]
        {
            new AnimationJointInfo("Hips", -1),
            new AnimationJointInfo("Foot", 0),
            new AnimationJointInfo("Hand", 0),
        });

        var host = new AnimatorHost();
        var mod = new DelegateModule(
            onStart: _ => host.Attach(e, graph),
            onFixed: (ctx, stepDt) => host.Step(ctx, stepDt));
        ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 1, Array.Empty<InputReplayEvent>()), animations: anims);

        Assert(anims.TryGetSocketDesc(e, "RightHandSocket", out AnimationSocketDesc sockDesc) && sockDesc.JointIndex == 2u,
            $"N04: Socket must remap to live runtime Hand joint index 2 (not stale Foot index 1), got {sockDesc.JointIndex}");
        Assert(anims.TryGetBoneMask(1u, out float[] maskWeights) && maskWeights.Length == 3 &&
               MathF.Abs(maskWeights[0] - 0.0f) < 1e-5f &&
               MathF.Abs(maskWeights[1] - 0.0f) < 1e-5f &&
               MathF.Abs(maskWeights[2] - 0.75f) < 1e-5f,
            $"N04: Bone mask must remap to live runtime Hand index 2 with painted override 0.75 (Foot=0), got [{string.Join(", ", maskWeights ?? Array.Empty<float>())}]");
    }

    // Spec 0300 (V1.1 Batch 1): shared AnimationProjectIndex, cookedDir discovery, .clipmeta.json/.animclip.json parity & conflict blocking.
    private static void TestSpec0300UnifiedProjectIndexAndEventReplay(string? cliDll)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_anim_0300_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            const string srcGuid = "55000001-0000-4000-8000-000000000300";
            const string entityStr = "66000001-0000-4000-8000-000000000300";
            var lib = new AnimationLibraryDocument { SourceGuid = srcGuid };
            foreach (string name in new[] { "Idle", "Walk", "Run" })
                lib.Clips.Add(new AnimationLibraryClipDoc { ClipId = "clip_" + name, Name = name, DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" });
            AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate("hero_299", "humanoid_v1", lib.Clips[0], lib.Clips[1], lib.Clips[2]);
            var binding = new AnimatorBindingDocument
            {
                BindingId = "hero1", EntityGuid = entityStr, ControllerId = ctrl.DocumentId,
                SkeletonSignature = ctrl.SkeletonSignature, PartEntityGuids = { entityStr },
            };
            var script = new AnimationInputScript { ScriptId = "footstep_299", FixedDeltaSeconds = 0.05f, TickCount = 12UL };
            var stepEv = new AnimClipEventDoc { Id = "ev_first", Name = "Step", TimeSeconds = 0.25f, TrackName = "footsteps", EventId = 42 };
            var idleMeta = new AnimationClipMetadataDocument
            {
                SourceGuid = srcGuid, DocumentId = "clip_Idle.clipmeta", ClipId = "clip_Idle",
                ClipName = "Idle", SourceDurationSeconds = 1.0f, Events = { stepEv },
            };

            // 1. discover-cooked: manifest cookedDir discovered; unrelated .atlantis/cache & exported package dirs ignored.
            string cookedProj = Path.Combine(tmp, "cooked_proj");
            Directory.CreateDirectory(cookedProj);
            File.WriteAllText(Path.Combine(cookedProj, "atlantis.project.json"), "{\"cookedDir\":\".atlantis/cooked\"}", new UTF8Encoding(false));
            string cookedImportDir = Path.Combine(cookedProj, ".atlantis", "cooked", "imports", "hero", "import");
            Directory.CreateDirectory(cookedImportDir);
            File.WriteAllText(Path.Combine(cookedImportDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            string junkCache = Path.Combine(cookedProj, ".atlantis", "cache");
            Directory.CreateDirectory(junkCache);
            File.WriteAllText(Path.Combine(junkCache, "stale.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            string stalePkg = Path.Combine(cookedProj, "exported_pkg");
            Directory.CreateDirectory(stalePkg);
            File.WriteAllText(Path.Combine(stalePkg, "anim_package.json"), "{}", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(stalePkg, "stale.animcontroller.json"), ctrl.Serialize(), new UTF8Encoding(false));

            AnimationProjectSnapshot cookedSnap = AnimationProjectIndex.Load(cookedProj);
            Assert(!cookedSnap.HasBlockingErrors && cookedSnap.Libraries.Count == 1 && cookedSnap.Libraries[0].Document.Clips.Count == 3,
                $"0300 discover-cooked: expected 1 library (3 clips) from cookedDir only, got libs={cookedSnap.Libraries.Count}");
            Assert(cookedSnap.Controllers.Count == 0, "0300 discover-cooked: emitted anim_package directory must be ignored");

            // 2. event-clipmeta & event-animclip: both suffixes produce identical batch-verify + AnimationGraphLoader replay (42@4).
            string scriptFile = Path.Combine(tmp, "script.json");
            File.WriteAllText(scriptFile, script.Serialize(), new UTF8Encoding(false));
            foreach (string ext in new[] { "clipmeta", "animclip" })
            {
                string caseDir = Path.Combine(tmp, "case_" + ext);
                string pkgOut = Path.Combine(tmp, "pkg_" + ext);
                Directory.CreateDirectory(caseDir);
                File.WriteAllText(Path.Combine(caseDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(caseDir, "hero.animcontroller.json"), ctrl.Serialize(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(caseDir, "hero.animbinding.json"), binding.Serialize(), new UTF8Encoding(false));
                string metaPath = Path.Combine(caseDir, $"idle.{ext}.json");
                File.WriteAllText(metaPath, idleMeta.Serialize(), new UTF8Encoding(false));

                AnimVerificationReport rep = AnimationBatchVerifier.RunOnDirectory(
                    caseDir, script, new AnimBatchVerifyOptions(OutputPackageDirectory: pkgOut, ExpectedFinalState: "Idle"));
                int simEvents = rep.RecordedTicks.Sum(static t => t.FiredEventCount);
                Assert(rep.Ok && simEvents == 1, $"0300 event-{ext}: RunOnDirectory expected Ok=true & 1 event, got ok={rep.Ok} events={simEvents}");
                if (ext == "animclip")
                {
                    Assert(rep.Diagnostics.Any(static d => d.Field == "clipMetadata.legacyExtension"), "0300 event-animclip: legacy suffix must emit migration warning");
                    Assert(File.Exists(metaPath), "0300 event-animclip: loading must never auto-rename/delete legacy file");
                }

                if (!string.IsNullOrWhiteSpace(cliDll))
                {
                    string cliPkg = Path.Combine(tmp, "cli_pkg_" + ext);
                    string cliRep = Path.Combine(tmp, "cli_rep_" + ext + ".json");
                    var (rc, stdout) = RunCli(cliDll, "batch-verify", "--dir", caseDir, "--script", scriptFile, "--out-package", cliPkg, "--out-report", cliRep, "--expect-final", "Idle");
                    Assert(rc == 0 && File.Exists(cliRep), $"0300 CLI batch-verify ({ext}) failed: rc={rc} {stdout}");
                    AnimVerificationReport cliBatch = AnimVerificationReport.Deserialize(File.ReadAllText(cliRep, Encoding.UTF8));
                    Assert(cliBatch.Ok && cliBatch.RecordedTicks.Sum(static t => t.FiredEventCount) == 1, $"0300 CLI batch-verify ({ext}) missed clip event");
                    pkgOut = cliPkg;
                }

                // Runtime AnimationGraphLoader package replay asserts exact event 42 at tick 4!
                LoadedAnimationPackageBinding loaded = AnimationGraphLoader.LoadPackageBinding(pkgOut, entityStr);
                var host = new AnimatorHost();
                var world = new HeadlessWorldView();
                var view = new HeadlessAnimationView();
                var eGuid = EntityGuid.Parse(entityStr);
                world.SeedEntity(eGuid, TransformData.Identity, active: true);
                foreach (AnimationLibraryClipDoc c in lib.Clips) view.RegisterClip(eGuid, new AnimationClipInfo(c.Name, c.DurationSeconds, true, 2u));
                var fired = new List<string>();
                var mod = new DelegateModule(
                    onStart: _ => loaded.AttachAndApplyDefaults(host),
                    onFixed: (ctx, dt) =>
                    {
                        host.Step(ctx, dt);
                        foreach (AnimationEvent ev in ctx.Events.Read<AnimationEvent>()) fired.Add($"{ev.EventId}@{ctx.TickCount}");
                    });
                ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 12, Array.Empty<InputReplayEvent>()), animations: view);
                Assert(fired.SequenceEqual(new[] { "42@4" }), $"0300 event-{ext}: runtime package replay expected [42@4], got [{string.Join(", ", fired)}]");
            }

            // 3. Identical duplicate (.clipmeta.json + .animclip.json): loads once with warning and zero disk mutation.
            string dupOkDir = Path.Combine(tmp, "dup_identical");
            Directory.CreateDirectory(dupOkDir);
            File.WriteAllText(Path.Combine(dupOkDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupOkDir, "idle.clipmeta.json"), idleMeta.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupOkDir, "idle.animclip.json"), idleMeta.Serialize(), new UTF8Encoding(false));
            AnimationProjectSnapshot dupOkSnap = AnimationProjectIndex.Load(dupOkDir);
            Assert(!dupOkSnap.HasBlockingErrors && dupOkSnap.ClipMetadata.Count == 1 &&
                   dupOkSnap.Warnings.Any(static w => w.Field == "clipMetadata.duplicateIdentical"),
                "0300: identical sibling .clipmeta.json/.animclip.json must deduplicate with warning");

            // 4. Conflicting duplicate (.clipmeta.json vs .animclip.json): blocks index, verifier, and CLI package/batch-verify!
            string dupBadDir = Path.Combine(tmp, "dup_conflict");
            Directory.CreateDirectory(dupBadDir);
            File.WriteAllText(Path.Combine(dupBadDir, "hero.animlib.json"), lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupBadDir, "hero.animcontroller.json"), ctrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupBadDir, "hero.animbinding.json"), binding.Serialize(), new UTF8Encoding(false));
            string pathA = Path.Combine(dupBadDir, "idle.clipmeta.json");
            string pathB = Path.Combine(dupBadDir, "idle.animclip.json");
            File.WriteAllText(pathA, idleMeta.Serialize(), new UTF8Encoding(false));
            AnimationClipMetadataDocument divergent = idleMeta.Clone();
            divergent.Events[0].TimeSeconds = 0.60f;
            File.WriteAllText(pathB, divergent.Serialize(), new UTF8Encoding(false));

            AnimationProjectSnapshot conflictSnap = AnimationProjectIndex.Load(dupBadDir);
            Assert(conflictSnap.HasBlockingErrors && conflictSnap.Errors.Any(e => e.Field == "clipMetadata.conflict" && e.Message.Contains("idle.clipmeta.json") && e.Message.Contains("idle.animclip.json")),
                "0300: conflicting .clipmeta.json vs .animclip.json must produce blocking error listing both paths");
            AnimVerificationReport conflictRep = AnimationBatchVerifier.RunOnDirectory(dupBadDir, script);
            Assert(!conflictRep.Ok && conflictRep.Diagnostics.Any(static d => d.Field == "clipMetadata.conflict"),
                "0300: RunOnDirectory must fail when clip metadata files conflict");
            if (!string.IsNullOrWhiteSpace(cliDll))
            {
                var (rcPkg, outPkg) = RunCli(cliDll, "package", "--dir", dupBadDir, "--out", Path.Combine(tmp, "bad_pkg"));
                Assert(rcPkg == 2 && outPkg.Contains("clipMetadata.conflict", StringComparison.Ordinal),
                    $"0300: CLI package must refuse conflicting clip metadata with exit 2, got rc={rcPkg} {outPkg}");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Suite 9: Spec 0303 / ADR 0338 (Animation V1.1 Batch 2: end-to-end SourceGuid+ClipId, two-walks, socket remap, diagnostics)
    // -------------------------------------------------------------------------
    private static void RunV11Batch2ClipIdSuite()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_anim_v11_b2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            SkeletonDescriptorDoc skel = AnimationLibraryDocument.BuildSkeletonDescriptor("char_skel", new[]
            {
                new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0f, 1f, 0f } },
                new SkeletonBoneDoc { Name = "Hand", ParentIndex = 0, BindTranslation = new[] { 0.5f, 0.2f, 0f } },
                new SkeletonBoneDoc { Name = "Foot", ParentIndex = 0, BindTranslation = new[] { 0f, -0.9f, 0f } },
            });

            static AnimationLibraryDocument MakeWalkLib(string srcGuid, string clipId, float duration, string artifactPath, SkeletonDescriptorDoc sk) => new()
            {
                SourceGuid = srcGuid,
                Skeleton = sk,
                Clips = new List<AnimationLibraryClipDoc>
                {
                    new()
                    {
                        ClipId = clipId,
                        SourceKey = "Walk",
                        Name = "Walk",
                        DurationSeconds = duration,
                        SkeletonSignature = sk.Signature,
                        ChannelCount = 1u,
                        TargetKind = "skinned",
                        SourceClipIndex = 0u,
                        ArtifactPath = artifactPath,
                    },
                },
            };

            static byte[] EncodeWalkAanim(float duration, float endX) => AnimationAssetPoseEvaluator.EncodeAanim(new[]
            {
                new AnimClipTrackData
                {
                    ClipName = "Walk",
                    DurationSeconds = duration,
                    Channels = new List<AnimClipChannelData>
                    {
                        new()
                        {
                            TargetJointIndex = 1,
                            TargetBoneName = "Hand",
                            Property = AnimTrackProperty.Translation,
                            Interpolation = AnimTrackInterpolation.Linear,
                            Times = new[] { 0f, duration },
                            Values = new[] { 0f, 0f, 0f, endX, 0f, 0f },
                        },
                    },
                },
            });

            // 1. two-walks invariant under swapped directory names and clip registration orders across PoseEvaluator, Compiler, Loader, and AnimatorHost.
            const string srcA = "0303aaaa-0000-4000-8000-000000000001";
            const string srcB = "0303bbbb-0000-4000-8000-000000000002";
            const string clipAId = "clip_actor_a_walk";
            const string clipBId = "clip_actor_b_walk";

            foreach (bool swapOrder in new[] { false, true })
            {
                string caseDir = Path.Combine(tmp, swapOrder ? "two_walks_swapped" : "two_walks_normal");
                string dirA = Path.Combine(caseDir, swapOrder ? "z_actor_a" : "a_actor_a");
                string dirB = Path.Combine(caseDir, swapOrder ? "a_actor_b" : "z_actor_b");
                Directory.CreateDirectory(dirA);
                Directory.CreateDirectory(dirB);

                AnimationLibraryDocument libA = MakeWalkLib(srcA, clipAId, 1.0f, "actor_a.amesh.aanim", skel);
                AnimationLibraryDocument libB = MakeWalkLib(srcB, clipBId, 2.0f, "actor_b.amesh.aanim", skel);
                File.WriteAllText(Path.Combine(dirA, "actor_a.animlib.json"), libA.Serialize(), new UTF8Encoding(false));
                File.WriteAllBytes(Path.Combine(dirA, "actor_a.amesh.aanim"), EncodeWalkAanim(1.0f, 1.0f));
                File.WriteAllText(Path.Combine(dirB, "actor_b.animlib.json"), libB.Serialize(), new UTF8Encoding(false));
                File.WriteAllBytes(Path.Combine(dirB, "actor_b.amesh.aanim"), EncodeWalkAanim(2.0f, 5.0f));

                AnimationProjectSnapshot snap = AnimationProjectIndex.Load(caseDir);
                Assert(!snap.HasBlockingErrors && snap.Libraries.Count == 2 && snap.AanimFiles.Count == 2,
                    $"0303 two-walks (swap={swapOrder}): expected 2 libs and 2 aanims");

                AnimationAssetPoseEvaluator? idxEval = AnimationProjectIndex.CreatePoseEvaluator(snap);
                AnimationAssetPoseEvaluator? dirEval = AnimationAssetPoseEvaluator.FromDirectory(caseDir, snap.Libraries.Select(static l => l.Document).ToList());
                Assert(idxEval is not null && dirEval is not null, $"0303 two-walks (swap={swapOrder}): evaluator returned null");
                foreach (AnimationAssetPoseEvaluator eval in new[] { idxEval!, dirEval! })
                {
                    Assert(eval.ClipCount == 2, $"0303 two-walks (swap={swapOrder}): expected ClipCount==2, got {eval.ClipCount}");
                    Assert(eval.TryGetClip(clipAId, "Walk", out AnimClipTrackData? trA, srcA) && trA is not null && MathF.Abs(trA.DurationSeconds - 1.0f) < 1e-4f,
                        "0303 two-walks: Actor A Walk must resolve to 1.0s");
                    Assert(eval.TryGetClip(clipBId, "Walk", out AnimClipTrackData? trB, srcB) && trB is not null && MathF.Abs(trB.DurationSeconds - 2.0f) < 1e-4f,
                        "0303 two-walks: Actor B Walk must resolve to 2.0s");
                    Assert(!eval.TryGetClip(string.Empty, "Walk", out _),
                        "0303 two-walks: ambiguous name-only 'Walk' lookup must fail");
                    Assert(!eval.TryGetClip(clipAId, "Walk", out _, srcB),
                        "0303 two-walks: mismatched SourceGuid lookup must fail");
                }

                // Compile Actor A and Actor B controllers, serialize -> AnimationGraphLoader -> AnimatorHost.
                AnimationControllerDocument MakeCtrl(string docId, string cid) => new()
                {
                    DocumentId = docId,
                    SkeletonSignature = skel.Signature,
                    DefaultStateId = "st_walk",
                    States = new List<AnimStateDoc>
                    {
                        new() { Id = "st_walk", Name = "Walk", ClipId = cid, ClipRef = "Walk", Loop = true, Speed = 1.0f },
                    },
                };

                var allLibs = swapOrder ? new[] { libB, libA } : new[] { libA, libB };
                AnimationCompileResult compA = AnimationControllerCompiler.Compile(MakeCtrl("ctrl_a", clipAId), allLibs);
                AnimationCompileResult compB = AnimationControllerCompiler.Compile(MakeCtrl("ctrl_b", clipBId), allLibs);
                Assert(compA.Ok && compA.Compiled is not null && compB.Ok && compB.Compiled is not null, "0303 compile A/B failed");
                Assert(compA.Compiled!.States[0].SourceGuid == srcA && compA.Compiled.ClipBindings.Count == 1 &&
                       compA.Compiled.ClipBindings[0].ArtifactPath == "actor_a.amesh.aanim",
                    "0303 compiled A must carry SourceGuid and ClipBindings");
                Assert(compB.Compiled!.States[0].SourceGuid == srcB && compB.Compiled.ClipBindings.Count == 1 &&
                       compB.Compiled.ClipBindings[0].ArtifactPath == "actor_b.amesh.aanim",
                    "0303 compiled B must carry SourceGuid and ClipBindings");

                AnimationGraph graphA = AnimationGraphLoader.LoadCompiledJson(compA.Compiled.Serialize());
                AnimationGraph graphB = AnimationGraphLoader.LoadCompiledJson(compB.Compiled.Serialize());
                Assert(graphA.States[0].ClipId == clipAId && graphA.States[0].SourceGuid == srcA, "0303 loader dropped A identity");
                Assert(graphB.States[0].ClipId == clipBId && graphB.States[0].SourceGuid == srcB, "0303 loader dropped B identity");

                // Runtime AnimatorHost disambiguates same-name clips on a shared clip table regardless of clip registration order.
                var entA = EntityGuid.Parse("03030000-0000-4000-8000-000000000101");
                var entB = EntityGuid.Parse("03030000-0000-4000-8000-000000000102");
                var world = new HeadlessWorldView();
                world.SeedEntity(entA, TransformData.Identity, active: true);
                world.SeedEntity(entB, TransformData.Identity, active: true);
                var anims = new HeadlessAnimationView();
                var infoA = new AnimationClipInfo("Walk", 1.0f, true, 3u, clipAId, srcA);
                var infoB = new AnimationClipInfo("Walk", 2.0f, true, 3u, clipBId, srcB);
                foreach (EntityGuid e in new[] { entA, entB })
                {
                    if (swapOrder) { anims.RegisterClip(e, infoB); anims.RegisterClip(e, infoA); }
                    else { anims.RegisterClip(e, infoA); anims.RegisterClip(e, infoB); }
                }

                var host = new AnimatorHost();
                host.Attach(entA, graphA);
                host.Attach(entB, graphB);

                long steadyAllocBytes = 0;
                var mod = new DelegateModule(onStart: _ => { }, onFixed: (ctx, dt) =>
                {
                    if (ctx.TickCount == 5UL) steadyAllocBytes = GC.GetAllocatedBytesForCurrentThread();
                    host.Step(ctx, dt);
                    if (ctx.TickCount == 15UL) steadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - steadyAllocBytes;
                });
                ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 20, Array.Empty<InputReplayEvent>()), animations: anims);

                Assert(host.TryGetState(entA, out AnimatorSnapshot snapA) && MathF.Abs(snapA.ClipDurationSeconds - 1.0f) < 1e-4f,
                    $"0303 runtime A (swap={swapOrder}): expected 1.0s clip, got {snapA.ClipDurationSeconds}");
                Assert(host.TryGetState(entB, out AnimatorSnapshot snapB) && MathF.Abs(snapB.ClipDurationSeconds - 2.0f) < 1e-4f,
                    $"0303 runtime B (swap={swapOrder}): expected 2.0s clip, got {snapB.ClipDurationSeconds}");
                Assert(anims.GetState(entA).ClipIndex == (swapOrder ? 1u : 0u), "0303 runtime A played wrong clip index");
                Assert(anims.GetState(entB).ClipIndex == (swapOrder ? 0u : 1u), "0303 runtime B played wrong clip index");
                Assert(steadyAllocBytes == 0L, $"0303 runtime steady-state AnimatorHost.Step must allocate 0 B/tick, got {steadyAllocBytes}");
            }

            // 2. Ambiguous name-only graph fails cleanly, wrong-source ClipId fails Missing, and legacy v1.11-v1.20 host falls back cleanly.
            {
                var entAmb = EntityGuid.Parse("03030000-0000-4000-8000-000000000201");
                var entWrong = EntityGuid.Parse("03030000-0000-4000-8000-000000000202");
                var entLegacy = EntityGuid.Parse("03030000-0000-4000-8000-000000000203");
                var world = new HeadlessWorldView();
                foreach (EntityGuid e in new[] { entAmb, entWrong, entLegacy }) world.SeedEntity(e, TransformData.Identity, active: true);
                var anims = new HeadlessAnimationView();
                anims.RegisterClip(entAmb, new AnimationClipInfo("Walk", 1.0f, true, 3u, clipAId, srcA));
                anims.RegisterClip(entAmb, new AnimationClipInfo("Walk", 2.0f, true, 3u, clipBId, srcB));
                anims.RegisterClip(entWrong, new AnimationClipInfo("Walk", 2.0f, true, 3u, clipBId, srcB));
                anims.RegisterClip(entLegacy, new AnimationClipInfo("Walk", 1.0f, true, 3u)); // Empty ClipId/SourceGuid (v1.11-v1.20 host)

                var legacyNameGraph = new AnimationGraphBuilder();
                legacyNameGraph.AddState("Walk", "Walk", isDefault: true);
                var idGraphA = new AnimationGraphBuilder();
                idGraphA.AddState("Walk", "Walk", isDefault: true, clipId: clipAId, sourceGuid: srcA);

                var host = new AnimatorHost();
                host.Attach(entAmb, legacyNameGraph.Build());
                host.Attach(entWrong, idGraphA.Build());
                host.Attach(entLegacy, idGraphA.Build());
                var mod = new DelegateModule(onStart: _ => { }, onFixed: (ctx, dt) => host.Step(ctx, dt));
                ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 2, Array.Empty<InputReplayEvent>()), animations: anims);

                Assert(host.TryGetBindingStatus(entAmb, 0, out AnimationClipBindingStatus ambSt) && ambSt == AnimationClipBindingStatus.Ambiguous,
                    $"0303 ambiguous name-only graph must report Ambiguous, got {ambSt}");
                Assert(host.TryGetBindingStatus(entWrong, 0, out AnimationClipBindingStatus wrongSt) && wrongSt == AnimationClipBindingStatus.Missing,
                    $"0303 mismatched (SourceGuid, ClipId) on ID-bearing host must report Missing, got {wrongSt}");
                Assert(host.TryGetBindingStatus(entLegacy, 0, out AnimationClipBindingStatus legSt) && legSt == AnimationClipBindingStatus.Bound,
                    $"0303 legacy v1.11-v1.20 host fallback must report Bound, got {legSt}");
            }

            // 3. Reordered Hand/Foot bone socket parity on AnimatorHost.
            {
                var sockCtrl = new AnimationControllerDocument
                {
                    DocumentId = "ctrl_sockets",
                    SkeletonSignature = skel.Signature,
                    DefaultStateId = "st_walk",
                    States = { new AnimStateDoc { Id = "st_walk", Name = "Walk", ClipId = clipAId, ClipRef = "Walk" } },
                    Sockets =
                    {
                        new AnimBoneSocketDoc { Id = "sk_hand", Name = "HandSocket", BoneName = "Hand" },
                        new AnimBoneSocketDoc { Id = "sk_foot", Name = "FootSocket", BoneName = "Foot" },
                    },
                };
                AnimationCompileResult sockComp = AnimationControllerCompiler.Compile(sockCtrl, new[] { MakeWalkLib(srcA, clipAId, 1.0f, "a.aanim", skel) });
                Assert(sockComp.Ok && sockComp.Compiled is not null, "0303 socket compile failed");
                Assert(sockComp.Compiled!.Sockets[0].JointIndex == 1 && sockComp.Compiled.Sockets[1].JointIndex == 2,
                    "0303 compile-time socket joint indices should be Hand=1, Foot=2");

                AnimationGraph sockGraph = AnimationGraphLoader.LoadCompiledJson(sockComp.Compiled.Serialize());
                var ent = EntityGuid.Parse("03030000-0000-4000-8000-000000000303");
                var world = new HeadlessWorldView();
                world.SeedEntity(ent, TransformData.Identity, active: true);
                var anims = new HeadlessAnimationView();
                anims.RegisterClip(ent, new AnimationClipInfo("Walk", 1.0f, true, 3u, clipAId, srcA));
                // Swap Hand and Foot in runtime skeleton: 0=Hips, 1=Foot, 2=Hand.
                anims.RegisterJoints(ent, new[]
                {
                    new AnimationJointInfo("Hips", -1),
                    new AnimationJointInfo("Foot", 0),
                    new AnimationJointInfo("Hand", 0),
                });

                var host = new AnimatorHost();
                host.Attach(ent, sockGraph);
                var mod = new DelegateModule(onStart: _ => { }, onFixed: (ctx, dt) => host.Step(ctx, dt));
                ReplayRunner.RunHeadless(mod, world, new InputReplay(TestScene, 0.05f, 2, Array.Empty<InputReplayEvent>()), animations: anims);
                Assert(anims.TryGetSocketDesc(ent, "HandSocket", out AnimationSocketDesc handDesc) && handDesc.JointIndex == 2u,
                    $"0303 reordered HandSocket must remap to joint 2, got {handDesc.JointIndex}");
                Assert(anims.TryGetSocketDesc(ent, "FootSocket", out AnimationSocketDesc footDesc) && footDesc.JointIndex == 1u,
                    $"0303 reordered FootSocket must remap to joint 1, got {footDesc.JointIndex}");
            }

            // 4. Compiler diagnostics: rigid clip on skinned controller, 0-channel skinned clip, and multi-driver PartEntityGuid conflict.
            {
                var badLib = new AnimationLibraryDocument
                {
                    SourceGuid = srcA,
                    Skeleton = skel,
                    Clips =
                    {
                        new AnimationLibraryClipDoc
                        {
                            ClipId = "clip_rigid", SourceKey = "Spin", Name = "Spin", DurationSeconds = 1.0f,
                            SkeletonSignature = skel.Signature, ChannelCount = 1u, TargetKind = "rigid", ArtifactPath = "spin.aanim",
                        },
                        new AnimationLibraryClipDoc
                        {
                            ClipId = "clip_empty", SourceKey = "Empty", Name = "Empty", DurationSeconds = 1.0f,
                            SkeletonSignature = skel.Signature, ChannelCount = 0u, TargetKind = "skinned", ArtifactPath = "empty.aanim",
                        },
                    },
                };
                var badCtrl = new AnimationControllerDocument
                {
                    DocumentId = "ctrl_bad",
                    SkeletonSignature = skel.Signature,
                    DefaultStateId = "st_rigid",
                    States =
                    {
                        new AnimStateDoc { Id = "st_rigid", Name = "Rigid", ClipId = "clip_rigid", ClipRef = "Spin" },
                        new AnimStateDoc { Id = "st_empty", Name = "Empty", ClipId = "clip_empty", ClipRef = "Empty" },
                    },
                };
                AnimationCompileResult badRes = AnimationControllerCompiler.Compile(badCtrl, new[] { badLib });
                Assert(!badRes.Ok && badRes.Errors.Any(static e => e.Field == "targetKind") && badRes.Errors.Any(static e => e.Field == "channelCount"),
                    "0303 compiler must diagnose both rigid targetKind on skinned controller and 0-channel clip");

                var okLib = MakeWalkLib(srcA, clipAId, 1.0f, "actor_a.amesh.aanim", skel);
                var okCtrl = new AnimationControllerDocument
                {
                    DocumentId = "ctrl_ok",
                    SkeletonSignature = skel.Signature,
                    DefaultStateId = "st_walk",
                    States = { new AnimStateDoc { Id = "st_walk", Name = "Walk", ClipId = clipAId, ClipRef = "Walk" } },
                };
                const string sharedPart = "03030000-0000-4000-8000-000000009999";
                var b1 = new AnimatorBindingDocument
                {
                    BindingId = "bind_1", EntityGuid = "03030000-0000-4000-8000-000000000401",
                    ControllerId = "ctrl_ok", SkeletonSignature = skel.Signature,
                    PartEntityGuids = { sharedPart },
                };
                var b2 = new AnimatorBindingDocument
                {
                    BindingId = "bind_2", EntityGuid = "03030000-0000-4000-8000-000000000402",
                    ControllerId = "ctrl_ok", SkeletonSignature = skel.Signature,
                    PartEntityGuids = { sharedPart },
                };
                AnimationPackageBuildResult pkgConflict = AnimationControllerCompiler.BuildPackage(
                    Path.Combine(tmp, "conflict_pkg"), new[] { okCtrl }, new[] { okLib }, bindings: new[] { b1, b2 });
                Assert(!pkgConflict.Ok && pkgConflict.Errors.Any(static e => e.Field == "partEntityGuids"),
                    "0303 BuildPackage must reject duplicate multi-driver ownership of the same PartEntityGuid");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Spec 0305 (Animation V1.1 Batch 3): Four-tier verification evidence, release-check,
    // --allow-unmeasured-pose vs measured leak separation, unsupported script action errors,
    // and isolated published package replay after deleting source project directory.
    // -------------------------------------------------------------------------
    private static void RunV11Batch3VerificationAndPublishSuite(string? cliDll)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_anim_0305_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var utf8 = new UTF8Encoding(false);
        try
        {
            AnimationLibraryDocument humanoidLib = MakeA5Library();
            AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
                "hero_b3", humanoidLib.Skeleton.Signature,
                humanoidLib.Clips[0], humanoidLib.Clips[1], humanoidLib.Clips[2], humanoidLib.Clips[3]);
            var binding = new AnimatorBindingDocument
            {
                BindingId = "hero_b3_bind",
                EntityGuid = "30400000-0000-4000-8000-000000000001",
                ControllerId = ctrl.DocumentId,
                SkeletonSignature = humanoidLib.Skeleton.Signature,
                PartEntityGuids = { "30400000-0000-4000-8000-000000000010" },
            };
            var script = new AnimationInputScript
            {
                ScriptId = "b3_release_script",
                FixedDeltaSeconds = 0.05f,
                TickCount = 14UL,
                InitialBools = { ["Grounded"] = true },
                Events =
                {
                    new AnimInputEvent { Tick = 1UL, Action = AnimInputActionKind.SetFloat, TargetName = "Speed", FloatValue = 2.0f },
                    new AnimInputEvent { Tick = 3UL, Action = AnimInputActionKind.PlaySlot, TargetName = "Wave", BlendInSeconds = 0.05f, BlendOutSeconds = 0.05f, Priority = 1 },
                },
            };

            string projDir = Path.Combine(tmp, "project");
            Directory.CreateDirectory(projDir);
            string libPath = Path.Combine(projDir, "hero.animlib.json");
            string ctrlPath = Path.Combine(projDir, "hero_b3.animcontroller.json");
            string bindPath = Path.Combine(projDir, "hero_b3.animbinding.json");
            string aanimPath = Path.Combine(projDir, "hero.aanim");
            string scriptPath = Path.Combine(tmp, "b3_script.json");

            byte[] aanimBytes = AnimationAssetPoseEvaluator.EncodeAanim(MakeA5ClipTracks());
            File.WriteAllText(libPath, humanoidLib.Serialize(), utf8);
            File.WriteAllText(ctrlPath, ctrl.Serialize(), utf8);
            File.WriteAllText(bindPath, binding.Serialize(), utf8);
            File.WriteAllBytes(aanimPath, aanimBytes);
            File.WriteAllText(scriptPath, script.Serialize(), utf8);

            // 1. Orthogonal --allow-unmeasured-pose vs RequireZeroOutOfMaskDelta:
            //    AllowUnmeasuredPose=true must NEVER waive a measured out-of-mask bone leak!
            AnimationAssetPoseEvaluator realEval = MakeA5PoseEvaluator();
            AnimVerificationReport unmeasuredOk = AnimationBatchVerifier.Run(
                new[] { ctrl }, new[] { humanoidLib }, script, bindings: new[] { binding },
                options: new AnimBatchVerifyOptions(ExpectedFinalState: "Move", AllowUnmeasuredPose: true, RequireZeroOutOfMaskDelta: true));
            Assert(unmeasuredOk.Ok && unmeasuredOk.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.NotMeasured,
                "0305: AllowUnmeasuredPose=true must allow NotMeasured when no pose evaluator is provided");

            AnimVerificationReport leakyStillFails = AnimationBatchVerifier.Run(
                new[] { ctrl }, new[] { humanoidLib }, script, bindings: new[] { binding },
                options: new AnimBatchVerifyOptions(
                    ExpectedFinalState: "Move",
                    AllowUnmeasuredPose: true,
                    RequireZeroOutOfMaskDelta: true,
                    PoseEvaluator: new FaultInjectingPoseEvaluator(realEval, faultTick: 4UL, leakBoneIndex: 1, leakDy: 0.05f)));
            Assert(!leakyStillFails.Ok &&
                   leakyStillFails.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.Measured &&
                   leakyStillFails.Characters.Single().WorstOutOfMaskBone == "LeftLeg" &&
                   leakyStillFails.Characters.Single().WorstOutOfMaskTick == 4UL,
                "0305: AllowUnmeasuredPose=true must STILL fail when pose IS measured and out-of-mask delta > 0");

            // 2. Unsupported script actions (SetActive and unknown enum) are diagnosed explicitly, never silently dropped.
            var setActiveScript = new AnimationInputScript
            {
                ScriptId = "b3_unsupported_setactive",
                FixedDeltaSeconds = 0.05f,
                TickCount = 6UL,
                Events = { new AnimInputEvent { Tick = 2UL, Action = AnimInputActionKind.SetActive, BoolValue = false } },
            };
            AnimSimResult setActiveSim = AnimationControllerSimulator.Simulate(ctrl, setActiveScript, libraries: new[] { humanoidLib });
            Assert(!setActiveSim.Ok && setActiveSim.Diagnostics.Any(static d => d.Field == "script.action" && d.Tick == 2UL),
                "0305: Simulator must fail with structured script.action diagnostic on SetActive");

            var unknownActionScript = new AnimationInputScript
            {
                ScriptId = "b3_unsupported_enum",
                FixedDeltaSeconds = 0.05f,
                TickCount = 4UL,
                Events = { new AnimInputEvent { Tick = 1UL, Action = (AnimInputActionKind)99, TargetName = "x" } },
            };
            AnimSimResult unknownSim = AnimationControllerSimulator.Simulate(ctrl, unknownActionScript, libraries: new[] { humanoidLib });
            Assert(!unknownSim.Ok && unknownSim.Diagnostics.Any(static d => d.Field == "script.action" && d.Tick == 1UL),
                "0305: Simulator must fail with structured script.action diagnostic on unknown enum action");

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                string badScriptPath = Path.Combine(tmp, "bad_action_script.json");
                File.WriteAllText(badScriptPath, setActiveScript.Serialize(), utf8);
                var (rcBadAct, outBadAct) = RunCli(cliDll, "batch-verify", "--dir", projDir, "--script", badScriptPath, "--allow-unmeasured-pose");
                Assert(rcBadAct == 2, $"0305: CLI batch-verify must reject SetActive script action (exit 2), got {rcBadAct}: {outBadAct}");
                AnimVerificationReport badActRep = AnimVerificationReport.Deserialize(outBadAct);
                Assert(!badActRep.Ok && badActRep.Diagnostics.Any(static d => d.Field == "script.action"),
                    "0305: CLI batch-verify report must surface script.action diagnostic");

                // 3. Full release-check passes with IsolatedPublish tier + deterministic anim_dependencies.json.
                string emittedPkg = Path.Combine(tmp, "emitted_pkg");
                string relReportPath = Path.Combine(tmp, "release_report.json");
                var (rcRel, outRel) = RunCli(cliDll, "release-check", "--dir", projDir, "--script", scriptPath,
                    "--out-package", emittedPkg, "--out-report", relReportPath, "--expect-final", "Move");
                Assert(rcRel == 0 && File.Exists(relReportPath), $"0305: CLI release-check failed rc={rcRel}: {outRel}");
                AnimVerificationReport relRep = AnimVerificationReport.Deserialize(outRel);
                Assert(relRep.Ok &&
                       relRep.RequestedTier == AnimVerificationTier.IsolatedPublish &&
                       relRep.AchievedTier == AnimVerificationTier.IsolatedPublish &&
                       relRep.ReleaseCheckPassed &&
                       !string.IsNullOrEmpty(relRep.DependencyDigest) &&
                       relRep.ScriptId == "b3_release_script" &&
                       relRep.Characters.Single().PoseAuditStatus == AnimPoseAuditStatus.Measured &&
                       !relRep.Characters.Single().SyntheticClipFallbackUsed &&
                       !string.IsNullOrEmpty(relRep.Characters.Single().ControllerSemanticHash),
                    "0305: release-check must achieve IsolatedPublish tier with measured pose, provenance, and zero synthetic fallback");

                string depsPath = Path.Combine(emittedPkg, AnimDependencyManifest.DefaultFileName);
                Assert(File.Exists(depsPath), "0305: BuildPackage must emit anim_dependencies.json beside anim_package.manifest.json");
                AnimDependencyManifest deps = AnimDependencyManifest.Deserialize(File.ReadAllText(depsPath, utf8));
                Assert(deps.DependencyDigest == deps.ComputeDigest() && deps.DependencyDigest == relRep.DependencyDigest &&
                       deps.RequiredClips.Count >= 5,
                    "0305: anim_dependencies.json digest and required clip entries must match release report");

                // 4. Missing-dependency failure matrix vs pure LogicSimulation pass:
                //    4a. Delete .aanim -> release-check fails with exact objectId + suggestion, while --tier logic passes!
                File.Delete(aanimPath);
                var (rcNoAanim, outNoAanim) = RunCli(cliDll, "release-check", "--dir", projDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcNoAanim == 2, $"0305: deleting .aanim must fail release-check (exit 2), got {rcNoAanim}");
                AnimVerificationReport repNoAanim = AnimVerificationReport.Deserialize(outNoAanim);
                Assert(!repNoAanim.Ok && !repNoAanim.ReleaseCheckPassed &&
                       repNoAanim.Diagnostics.Any(static d => d.Field == "aanimTracks" && !string.IsNullOrEmpty(d.ObjectId) && !string.IsNullOrEmpty(d.Suggestion)),
                    "0305: deleting .aanim must emit objectId + remediation suggestion");

                var (rcLogicNoAanim, outLogicNoAanim) = RunCli(cliDll, "batch-verify", "--dir", projDir, "--script", scriptPath,
                    "--tier", "logic", "--expect-final", "Move");
                Assert(rcLogicNoAanim == 0, $"0305: pure --tier logic must still pass without .aanim, got {rcLogicNoAanim}: {outLogicNoAanim}");
                Assert(AnimVerificationReport.Deserialize(outLogicNoAanim).AchievedTier == AnimVerificationTier.LogicSimulation,
                    "0305: --tier logic must report AchievedTier=LogicSimulation");

                //    Also verify --allow-unmeasured-pose allows missing .aanim in non-release batch-verify.
                var (rcAllowUnm, _) = RunCli(cliDll, "batch-verify", "--dir", projDir, "--script", scriptPath, "--expect-final", "Move", "--allow-unmeasured-pose");
                Assert(rcAllowUnm == 0, "0305: batch-verify --allow-unmeasured-pose must pass when .aanim is absent");

                //    4b. Delete .animlib.json -> release-check fails with libraries diagnostic; --tier logic still passes!
                File.WriteAllBytes(aanimPath, aanimBytes);
                File.Delete(libPath);
                var (rcNoLib, outNoLib) = RunCli(cliDll, "release-check", "--dir", projDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcNoLib == 2, $"0305: deleting .animlib.json must fail release-check (exit 2), got {rcNoLib}");
                Assert(AnimVerificationReport.Deserialize(outNoLib).Diagnostics.Any(static d => d.Field == "libraries" && !string.IsNullOrEmpty(d.Suggestion)),
                    "0305: deleting .animlib.json must diagnose missing libraries with suggestion");
                var (rcLogicNoLib, _) = RunCli(cliDll, "batch-verify", "--dir", projDir, "--script", scriptPath, "--tier", "logic", "--expect-final", "Move");
                Assert(rcLogicNoLib == 0, "0305: pure --tier logic must still pass without .animlib.json");

                //    4c. Delete .animbinding.json -> release-check fails with bindings diagnostic; --tier logic still passes!
                File.WriteAllText(libPath, humanoidLib.Serialize(), utf8);
                File.Delete(bindPath);
                var (rcNoBind, outNoBind) = RunCli(cliDll, "release-check", "--dir", projDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcNoBind == 2, $"0305: deleting .animbinding.json must fail release-check (exit 2), got {rcNoBind}");
                Assert(AnimVerificationReport.Deserialize(outNoBind).Diagnostics.Any(static d => d.Field == "bindings" && !string.IsNullOrEmpty(d.Suggestion)),
                    "0305: deleting .animbinding.json must diagnose missing bindings with suggestion");
                var (rcLogicNoBind, _) = RunCli(cliDll, "batch-verify", "--dir", projDir, "--script", scriptPath, "--tier", "logic", "--expect-final", "Move");
                Assert(rcLogicNoBind == 0, "0305: pure --tier logic must still pass without .animbinding.json");

                //    4d. Break bone mask rootBone -> release-check fails with exact mask_upper_body objectId + suggestion!
                File.WriteAllText(bindPath, binding.Serialize(), utf8);
                AnimationControllerDocument brokenMaskCtrl = ctrl.Clone();
                brokenMaskCtrl.BoneMasks[0].RootBone = "MissingSpineBone";
                File.WriteAllText(ctrlPath, brokenMaskCtrl.Serialize(), utf8);
                var (rcBadMask, outBadMask) = RunCli(cliDll, "release-check", "--dir", projDir, "--script", scriptPath, "--expect-final", "Move");
                Assert(rcBadMask == 2, $"0305: broken bone mask must fail release-check (exit 2), got {rcBadMask}");
                Assert(AnimVerificationReport.Deserialize(outBadMask).Diagnostics.Any(static d => d.ObjectId == "mask_upper_body" && !string.IsNullOrEmpty(d.Suggestion)),
                    "0305: broken bone mask must report exact mask_upper_body objectId and suggestion");

                // 5. Isolated published package survives copying outside AND deleting the entire source project directory!
                string isolatedPkg = Path.Combine(tmp, "isolated_published_pkg");
                CopyDirectoryRecursive(emittedPkg, isolatedPkg);
                Directory.Delete(projDir, recursive: true);
                Directory.Delete(emittedPkg, recursive: true);
                Assert(!Directory.Exists(projDir), "0305: source project directory deleted before isolated replay");

                var (rcIso, outIso) = RunCli(cliDll, "release-check", "--isolated-package", isolatedPkg,
                    "--script", scriptPath, "--expect-final", "Move");
                Assert(rcIso == 0, $"0305: isolated package release-check failed after deleting source project: rc={rcIso} {outIso}");
                AnimVerificationReport isoRep = AnimVerificationReport.Deserialize(outIso);
                Assert(isoRep.Ok &&
                       isoRep.RequestedTier == AnimVerificationTier.IsolatedPublish &&
                       isoRep.AchievedTier == AnimVerificationTier.IsolatedPublish &&
                       isoRep.ReleaseCheckPassed &&
                       !isoRep.Characters.Single().SyntheticClipFallbackUsed,
                    "0305: isolated package release-check must achieve IsolatedPublish without source project directory");

                LoadedAnimationPackageBinding loadedIso = AnimationGraphLoader.LoadPackageBinding(isolatedPkg, binding.BindingId);
                Assert(loadedIso.ControllerId == ctrl.DocumentId && loadedIso.Graph.States.Count == ctrl.States.Count,
                    "0305: pure Atlantis.Engine AnimationGraphLoader must load isolated package without source project");

                // Tampering with anim_dependencies.json digest fails isolated release-check!
                string isoDepsPath = Path.Combine(isolatedPkg, AnimDependencyManifest.DefaultFileName);
                File.WriteAllText(isoDepsPath, File.ReadAllText(isoDepsPath, utf8).Replace(deps.DependencyDigest, new string('0', 64)), utf8);
                var (rcTamper, outTamper) = RunCli(cliDll, "release-check", "--isolated-package", isolatedPkg, "--script", scriptPath);
                Assert(rcTamper == 2 && !AnimVerificationReport.Deserialize(outTamper).Ok,
                    "0305: tampered anim_dependencies.json digest must fail isolated release-check");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Spec 0308 / ADR 0342 (V1.1 Batch 4): AssetDocumentSession, loopback parity,
    // clip-metadata-aware anim.compare stateFirstEntryDiffs & stageForReview.
    // -------------------------------------------------------------------------
    private static void RunV11Batch4CoAuthoringSuite()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_anim_b4_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var utf8 = new UTF8Encoding(false);

            // 1. AnimationAssetDocumentSession: binding & override single-writer, policy, selective undo, atomic save.
            var assetSession = new AnimationAssetDocumentSession
            {
                Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ProposeOnly, AllowAiDiskSave = false, AllowAiUndoHumanCommits = false },
            };
            string bindPath = Path.Combine(tmp, "hero.animbinding.json");
            var binding = new AnimatorBindingDocument
            {
                BindingId = "hero_bind",
                EntityGuid = "11111111-2222-4333-8444-555555550308",
                ControllerId = "ctrl_old",
                SkeletonSignature = "humanoid_v1",
            };
            File.WriteAllText(bindPath, binding.Serialize(), utf8);
            assetSession.OpenBindingFile(bindPath);

            AnimPreviewResult bindPrev = assetSession.PreviewDiff(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 1UL, Actor = AnimActorKind.Human,
                Operations = new[] { AnimAssetOperation.SetControllerId("ctrl_hero") },
            });
            Assert(bindPrev.Ok && bindPrev.Diffs.Count == 1 && assetSession.GetRevision(AnimAssetDocKind.Binding, "hero_bind") == 1UL,
                "0308: asset PreviewDiff returns diff without mutating revision");

            AnimCommitResult bindC1 = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 1UL, RequestId = "b-c1",
                Actor = AnimActorKind.Human, Summary = "bind hero",
                Operations = new[] { AnimAssetOperation.SetControllerId("ctrl_hero") },
            });
            Assert(bindC1.Ok && bindC1.Revision == 2UL && !bindC1.Replayed && assetSession.ReadBinding("hero_bind")!.ControllerId == "ctrl_hero",
                "0308: Human binding commit advances to rev 2");

            AnimCommitResult bindReplay = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 1UL, RequestId = "b-c1",
                Actor = AnimActorKind.Human, Summary = "bind hero",
                Operations = new[] { AnimAssetOperation.SetControllerId("ctrl_hero") },
            });
            Assert(bindReplay.Ok && bindReplay.Replayed && bindReplay.Revision == 2UL, "0308: asset commit idempotent replay");

            AnimCommitResult bindStale = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 1UL, RequestId = "b-stale",
                Actor = AnimActorKind.Human, Operations = new[] { AnimAssetOperation.SetControllerId("ctrl_other") },
            });
            Assert(!bindStale.Ok && bindStale.Diagnostics.Any(static d => d.Code == AnimErrorCode.StaleRevision),
                "0308: asset commit rejects stale revision");

            AnimCommitResult aiProposeDenied = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 2UL, RequestId = "b-ai-deny",
                Actor = AnimActorKind.Ai, Operations = new[] { AnimAssetOperation.SetOverrideMapId("ov_boss") },
            });
            Assert(!aiProposeDenied.Ok && aiProposeDenied.Diagnostics.Any(static d => d.Code == AnimErrorCode.ScopeDenied),
                "0308: ProposeOnly blocks AI commit on binding");

            assetSession.Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply, AllowAiDiskSave = false, AllowAiUndoHumanCommits = false };
            AnimCommitResult aiBindCommit = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 2UL, RequestId = "b-ai-ok",
                Actor = AnimActorKind.Ai, Summary = "set override",
                Operations = new[] { AnimAssetOperation.SetOverrideMapId("ov_boss") },
            });
            Assert(aiBindCommit.Ok && aiBindCommit.Revision == 3UL && assetSession.ReadBinding("hero_bind")!.OverrideMapId == "ov_boss",
                "0308: ScopedAutoApply allows AI commit on binding");

            AnimCommitResult aiUndoHumanDenied = assetSession.Undo(new AnimAssetUndoRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 3UL, RequestId = "b-ai-u-human",
                Actor = AnimActorKind.Ai, TargetRevision = 2UL,
            });
            Assert(!aiUndoHumanDenied.Ok && aiUndoHumanDenied.Diagnostics.Any(static d => d.Code == AnimErrorCode.ScopeDenied),
                "0308: AI cannot undo Human binding commit when AllowAiUndoHumanCommits=false");

            AnimCommitResult aiUndoOwn = assetSession.Undo(new AnimAssetUndoRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 3UL, RequestId = "b-ai-u-own",
                Actor = AnimActorKind.Ai, TargetRevision = 3UL,
            });
            Assert(aiUndoOwn.Ok && aiUndoOwn.Revision == 4UL && assetSession.ReadBinding("hero_bind")!.OverrideMapId == string.Empty &&
                   assetSession.ReadBinding("hero_bind")!.ControllerId == "ctrl_hero",
                "0308: AI selective undo reverts AI binding edit while preserving Human edit");

            AnimCommitResult aiRedo = assetSession.Redo(new AnimAssetUndoRequest
            {
                DocumentId = "hero_bind", Kind = AnimAssetDocKind.Binding, ExpectedRevision = 4UL, RequestId = "b-ai-redo",
                Actor = AnimActorKind.Ai, TargetRevision = 3UL,
            });
            Assert(aiRedo.Ok && aiRedo.Revision == 5UL && assetSession.ReadBinding("hero_bind")!.OverrideMapId == "ov_boss",
                "0308: asset Redo restores undone commit");

            AnimSaveResult aiSaveDenied = assetSession.Save(AnimAssetDocKind.Binding, "hero_bind", actor: AnimActorKind.Ai);
            Assert(!aiSaveDenied.Ok && aiSaveDenied.Diagnostics.Any(static d => d.Code == AnimErrorCode.ScopeDenied),
                "0308: AI disk save denied on asset session when AllowAiDiskSave=false");
            AnimSaveResult humanSave = assetSession.Save(AnimAssetDocKind.Binding, "hero_bind", actor: AnimActorKind.Human);
            Assert(humanSave.Ok && humanSave.SavedRevision == 5UL, "0308: Human atomic binding save succeeds");
            File.WriteAllText(bindPath, File.ReadAllText(bindPath, utf8) + " ", utf8);
            AnimSaveResult extConflict = assetSession.Save(AnimAssetDocKind.Binding, "hero_bind", actor: AnimActorKind.Human);
            Assert(!extConflict.Ok && extConflict.Diagnostics.Any(static d => d.Code == AnimErrorCode.DiskModifiedExternally),
                "0308: asset save detects DiskModifiedExternally");
            Assert(assetSession.Save(AnimAssetDocKind.Binding, "hero_bind", forceOverwrite: true, actor: AnimActorKind.Human).Ok,
                "0308: asset save forceOverwrite succeeds");

            var ovDoc = new AnimatorOverrideMapDocument
            {
                OverrideId = "ov_boss", BaseControllerId = "ctrl_hero", SkeletonSignature = "humanoid_v1",
            };
            assetSession.OpenOverride(ovDoc, Path.Combine(tmp, "boss.animoverride.json"));
            AnimCommitResult ovC1 = assetSession.Commit(new AnimAssetCommitRequest
            {
                DocumentId = "ov_boss", Kind = AnimAssetDocKind.Override, ExpectedRevision = 1UL, RequestId = "ov-c1",
                Actor = AnimActorKind.Human,
                Operations = new[] { AnimAssetOperation.UpsertOverrideEntry(new AnimClipOverrideEntry { StateId = "st_walk", TargetClipId = "clip_run", TargetClipRef = "Run" }) },
            });
            Assert(ovC1.Ok && assetSession.ReadOverride("ov_boss")!.Entries.Count == 1, "0308: override upsert commits cleanly");

            // 2. Enriched anim.describe, documentKind routing, clip-metadata-aware anim.compare & stageForReview over loopback.
            var skel = AnimationLibraryDocument.BuildSkeletonDescriptor("hero", new[]
            {
                new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0f, 1f, 0f } },
                new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0f, 0.3f, 0f } },
                new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 1, BindTranslation = new[] { 0.4f, 0.1f, 0f } },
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
                "ctrl_hero", skel.Signature, lib.Clips[0], lib.Clips[1], lib.Clips[2]);

            var ctrlSession = new AnimationAuthoringSession
            {
                Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply, AllowAiDiskSave = false, AllowAiUndoHumanCommits = false },
            };
            ctrlSession.Open(ctrl);

            var clipSession = new AnimationClipMetadataSession();
            var walkMeta = new AnimationClipMetadataDocument
            {
                SourceGuid = lib.SourceGuid,
                DocumentId = "clip_walk.clipmeta",
                ClipId = "clip_walk",
                ClipName = "Walk",
                SourceDurationSeconds = 0.8f,
                Events = { new AnimClipEventDoc { Id = "ev_step_l", Name = "FootL", TrackName = "footsteps", TimeSeconds = 0.2f, EventId = 11 } },
            };
            clipSession.Open(walkMeta);
            Assert(clipSession.Commit(new AnimClipCommitRequest
            {
                DocumentId = "clip_walk.clipmeta", ExpectedRevision = 1UL, RequestId = "lock-foot", Actor = AnimActorKind.Human,
                Operations = new[] { AnimClipOperation.SetLock(new AnimClipLockEntry { TargetKind = AnimClipLockTargetKind.EventTrack, TargetId = "footsteps", TrackName = "footsteps", Owner = "Human", Reason = "Locked" }) },
            }).Ok, "0308: Human locks footsteps track on Walk clip metadata");

            AnimStagedProposalHandoff? receivedHandoff = null;
            string sessionFile = Path.Combine(tmp, "b4-session.json");
            using var server = new AnimationAuthoringServer(ctrlSession, tmp, sessionFile)
            {
                LibrariesProvider = () => new[] { lib },
                ClipSession = clipSession,
                AssetSession = assetSession,
                ProposalStaged = h => receivedHandoff = h,
            };
            using var client = new AnimationAuthoringClient(server.Discovery);
            string CallLoopback(string method, string paramsJson) => client.CallRaw(method, w =>
            {
                using JsonDocument pd = JsonDocument.Parse(paramsJson);
                foreach (JsonProperty prop in pd.RootElement.EnumerateObject()) prop.WriteTo(w);
            });

            using (JsonDocument desc = JsonDocument.Parse(CallLoopback("anim.describe", "{}")))
            {
                JsonElement r = desc.RootElement;
                Assert(r.GetProperty("ok").GetBoolean(), "0308: anim.describe succeeds");
                Assert(r.GetProperty("documentKinds").GetArrayLength() == 4, "0308: anim.describe exposes 4 documentKinds");
                Assert(r.GetProperty("operationKinds").GetArrayLength() == Enum.GetValues<AnimOperationKind>().Length,
                    "0308: anim.describe exposes exact closed controller operationKinds");
                JsonElement firstLib = r.GetProperty("libraries")[0];
                Assert(firstLib.GetProperty("clips").GetArrayLength() == 3 &&
                       firstLib.GetProperty("clips")[1].GetProperty("clipId").GetString() == "clip_walk" &&
                       firstLib.GetProperty("bones").GetArrayLength() == 3,
                    "0308: anim.describe exposes library clips and skeleton bones");
                Assert(r.GetProperty("clipMetadata").GetArrayLength() == 1 &&
                       r.GetProperty("bindings").GetArrayLength() == 1 &&
                       r.GetProperty("overrides").GetArrayLength() == 1,
                    "0308: anim.describe exposes clipMetadata, bindings, and overrides");
            }

            // Locked footsteps track rejects AI clip commit via loopback server.
            using (JsonDocument lockedClip = JsonDocument.Parse(CallLoopback("anim.commit",
                """{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":2,"requestId":"ai-foot-bad","actor":"Ai","operations":[{"kind":"addEvent","event":{"id":"ev_bad","name":"Bad","trackName":"footsteps","timeSeconds":0.4,"eventId":99}}]}""")))
            {
                Assert(!lockedClip.RootElement.GetProperty("ok").GetBoolean() &&
                       lockedClip.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "TargetLocked",
                    "0308: AI clip commit on Human-locked footsteps track rejected with TargetLocked");
            }

            // Unlocked track succeeds on clip metadata via loopback server, then undoes cleanly.
            using (JsonDocument okClip = JsonDocument.Parse(CallLoopback("anim.commit",
                """{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":2,"requestId":"ai-vfx-ok","actor":"Ai","operations":[{"kind":"addEvent","event":{"id":"ev_vfx","name":"Dust","trackName":"vfx","timeSeconds":0.4,"eventId":22}}]}""")))
            {
                Assert(okClip.RootElement.GetProperty("ok").GetBoolean() && okClip.RootElement.GetProperty("revision").GetUInt64() == 3UL,
                    "0308: AI clip commit on unlocked vfx track succeeds");
            }
            using (JsonDocument undoClip = JsonDocument.Parse(CallLoopback("anim.undo",
                """{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":3,"requestId":"ai-vfx-undo","actor":"Ai"}""")))
            {
                Assert(undoClip.RootElement.GetProperty("ok").GetBoolean() &&
                       clipSession.Read("clip_walk.clipmeta")!.Events.Count == 1,
                    "0308: AI clip undo reverts unlocked vfx event");
            }

            // anim.compare uses ClipMetadataProvider/ClipSession events, computes stateFirstEntryDiffs, and stages proposal without mutating live revision.
            string compareReq = """
                {
                  "document": "ctrl_hero",
                  "actor": "Ai",
                  "stageForReview": true,
                  "summary": "Lower Walk->Run threshold to 2.8",
                  "operations": [
                    {
                      "kind": "setTransitionField",
                      "targetId": "tr_walk_run",
                      "field": "conditions",
                      "value": "[{\"paramId\":\"p_speed\",\"op\":\"GreaterOrEqual\",\"thresholdFloat\":2.8}]"
                    }
                  ],
                  "script": {
                    "schema": "atlantis.anim_input_script/1",
                    "scriptId": "ramp_b4",
                    "fixedDeltaSeconds": 0.05,
                    "tickCount": 20,
                    "initialBools": { "Grounded": true },
                    "initialFloats": { "Speed": 1.5 },
                    "events": [
                      { "tick": 5, "action": "setFloat", "targetName": "Speed", "floatValue": 2.9 },
                      { "tick": 14, "action": "setFloat", "targetName": "Speed", "floatValue": 3.5 }
                    ]
                  }
                }
                """;
            using (JsonDocument cmpDoc = JsonDocument.Parse(CallLoopback("anim.compare", compareReq)))
            {
                JsonElement r = cmpDoc.RootElement;
                Assert(r.GetProperty("ok").GetBoolean() &&
                       r.GetProperty("stagedForReview").GetBoolean() &&
                       !string.IsNullOrEmpty(r.GetProperty("proposalId").GetString()) &&
                       r.GetProperty("totalEventsA").GetInt32() > 0 &&
                       r.GetProperty("duplicateEventTicksB").GetArrayLength() == 0,
                    "0308: anim.compare evaluates Walk footsteps events and stages proposal");
                JsonElement runDiff = r.GetProperty("stateFirstEntryDiffs").EnumerateArray()
                    .First(static e => e.GetProperty("stateName").GetString() == "Run");
                Assert(runDiff.GetProperty("deltaTicks").GetInt64() < 0L,
                    $"0308: Run must enter earlier in B, got deltaTicks={runDiff.GetProperty("deltaTicks").GetInt64()}");
                Assert(receivedHandoff is not null && receivedHandoff.ExpectedRevision == 1UL &&
                       ctrlSession.Read("ctrl_hero")!.Revision == 1UL,
                    "0308: stageForReview fires ProposalStaged without advancing live revision");
            }

            // Locking tr_walk_run blocks AI stageForReview on that locked transition!
            Assert(ctrlSession.Commit(new AnimCommitRequest
            {
                DocumentId = "ctrl_hero", ExpectedRevision = 1UL, RequestId = "lock-edge", Actor = AnimActorKind.Human,
                Operations = new[] { AnimOperation.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.Transition, TargetId = "tr_walk_run", Owner = "Human" }) },
            }).Ok, "0308: Human locks tr_walk_run");
            receivedHandoff = null;
            using (JsonDocument lockedStage = JsonDocument.Parse(CallLoopback("anim.compare", compareReq)))
            {
                bool stagedFlag = lockedStage.RootElement.TryGetProperty("stagedForReview", out JsonElement sf) && sf.GetBoolean();
                Assert(!lockedStage.RootElement.GetProperty("ok").GetBoolean() &&
                       !stagedFlag &&
                       lockedStage.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "TargetLocked" &&
                       receivedHandoff is null,
                    "0308: stageForReview respects TargetLocked and does not stage locked mutation");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // Spec 0315 R2/R4/R5: --cooked-dir staged publish indexing, dual-character Walk (0.8s vs 1.6s) isolation,
    // and missing-dependency release-check failure localization.
    private static void RunV11Batch6PublishParityAndIsolationSuite(string? cliDll)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atlantis_anim_b6_" + Guid.NewGuid().ToString("N")[..10]);
        string projDir = Path.Combine(tmp, "proj");
        string assetsAnim = Path.Combine(projDir, "assets", "animations");
        string stagedCooked = Path.Combine(tmp, "staging", "cooked");
        string pkgOut = Path.Combine(tmp, "isolated_pkg");
        Directory.CreateDirectory(assetsAnim);
        Directory.CreateDirectory(Path.Combine(stagedCooked, "imports", "hero", "import"));
        Directory.CreateDirectory(Path.Combine(stagedCooked, "imports", "guardian", "import"));
        try
        {
            File.WriteAllText(Path.Combine(projDir, "atlantis.project.json"),
                "{\"schemaVersion\":1,\"name\":\"B6Demo\",\"assetsRoot\":\"assets\",\"cookedDir\":\".atlantis/cooked\"}",
                new UTF8Encoding(false));

            const string heroGuid = "21600000-0000-4000-8000-000000000011";
            const string guardGuid = "21600000-0000-4000-8000-000000000012";
            var heroLib = new AnimationLibraryDocument
            {
                SourceGuid = heroGuid,
                Skeleton = new SkeletonDescriptorDoc
                {
                    SkeletonId = "hero_skel", Signature = "skel_hero_b6",
                    Bones = new List<SkeletonBoneDoc> { new() { Name = "Hips", Path = "Hips", ParentIndex = -1 } },
                },
                Clips = new List<AnimationLibraryClipDoc>
                {
                    new() { ClipId = "clip_hero_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, ChannelCount = 1u, SkeletonSignature = "skel_hero_b6", ArtifactPath = "hero.aanim" },
                },
            };
            var guardLib = new AnimationLibraryDocument
            {
                SourceGuid = guardGuid,
                Skeleton = new SkeletonDescriptorDoc
                {
                    SkeletonId = "guard_skel", Signature = "skel_guard_b6",
                    Bones = new List<SkeletonBoneDoc> { new() { Name = "Hips", Path = "Hips", ParentIndex = -1 } },
                },
                Clips = new List<AnimationLibraryClipDoc>
                {
                    new() { ClipId = "clip_guard_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 1.6f, ChannelCount = 1u, SkeletonSignature = "skel_guard_b6", ArtifactPath = "guard.aanim" },
                },
            };
            File.WriteAllText(Path.Combine(stagedCooked, "imports", "hero", "import", "hero.animlib.json"), heroLib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(stagedCooked, "imports", "guardian", "import", "guardian.animlib.json"), guardLib.Serialize(), new UTF8Encoding(false));

            var heroCtrl = new AnimationControllerDocument
            {
                DocumentId = "hero_ctrl", SkeletonSignature = "skel_hero_b6", DefaultStateId = "st_walk",
                States = new List<AnimStateDoc> { new() { Id = "st_walk", Name = "Walk", ClipId = "clip_hero_walk", ClipRef = "Walk", Loop = true } },
            };
            var guardCtrl = new AnimationControllerDocument
            {
                DocumentId = "guard_ctrl", SkeletonSignature = "skel_guard_b6", DefaultStateId = "st_walk",
                States = new List<AnimStateDoc> { new() { Id = "st_walk", Name = "Walk", ClipId = "clip_guard_walk", ClipRef = "Walk", Loop = true } },
            };
            var heroBind = new AnimatorBindingDocument
            {
                BindingId = "hero_bind", EntityGuid = "21600000-0000-4000-8000-000000000108",
                PartEntityGuids = new List<string> { "21600000-0000-4000-8000-00000000010b" },
                ControllerId = "hero_ctrl", SkeletonSignature = "skel_hero_b6",
            };
            var guardBind = new AnimatorBindingDocument
            {
                BindingId = "guard_bind", EntityGuid = "21600000-0000-4000-8000-00000000010d",
                PartEntityGuids = new List<string> { "21600000-0000-4000-8000-00000000010d" },
                ControllerId = "guard_ctrl", SkeletonSignature = "skel_guard_b6",
            };
            File.WriteAllText(Path.Combine(assetsAnim, "hero.animcontroller.json"), heroCtrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(assetsAnim, "guard.animcontroller.json"), guardCtrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(assetsAnim, "hero.animbinding.json"), heroBind.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(assetsAnim, "guard.animbinding.json"), guardBind.Serialize(), new UTF8Encoding(false));

            // Without CookedDirOverride, .atlantis/cooked is absent -> 0 libraries found.
            AnimationProjectSnapshot withoutOverride = AnimationProjectIndex.Load(projDir);
            Assert(withoutOverride.Libraries.Count == 0, "0315: clean checkout without .atlantis/cooked finds 0 libraries");

            // With CookedDirOverride pointing at external staging/cooked -> discovers both libraries cleanly.
            AnimationProjectSnapshot withOverride = AnimationProjectIndex.Load(
                projDir, new AnimationProjectIndexOptions { CookedDirOverride = stagedCooked });
            Assert(!withOverride.HasBlockingErrors && withOverride.Libraries.Count == 2 && withOverride.Controllers.Count == 2,
                $"0315: CookedDirOverride must index staged libraries, got libs={withOverride.Libraries.Count}");

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (valRc, valOut) = RunCli(cliDll, "validate", "--dir", projDir, "--cooked-dir", stagedCooked);
                Assert(valRc == 0 && valOut.Contains("\"libraryCount\":2", StringComparison.Ordinal),
                    $"0315: CLI validate --cooked-dir must pass with 2 libraries: rc={valRc} out={valOut}");

                var (pkgRc, pkgOutJson) = RunCli(cliDll, "package", "--dir", projDir, "--cooked-dir", stagedCooked, "--out", pkgOut);
                Assert(pkgRc == 0 && pkgOutJson.Contains("\"compiledControllerCount\":2", StringComparison.Ordinal),
                    $"0315: CLI package --cooked-dir must compile both controllers: rc={pkgRc} out={pkgOutJson}");

                // Verify Hero Walk (0.8s, heroGuid) and Guardian Walk (1.6s, guardGuid) stayed isolated in compiled package.
                string heroCompiledJson = File.ReadAllText(Path.Combine(pkgOut, "compiled", "hero_ctrl.animcompiled.json"), Encoding.UTF8);
                string guardCompiledJson = File.ReadAllText(Path.Combine(pkgOut, "compiled", "guard_ctrl.animcompiled.json"), Encoding.UTF8);
                Assert(heroCompiledJson.Contains(heroGuid, StringComparison.Ordinal) && heroCompiledJson.Contains("clip_hero_walk", StringComparison.Ordinal) &&
                       !heroCompiledJson.Contains("clip_guard_walk", StringComparison.Ordinal),
                    "0315: Hero compiled controller must bind only heroGuid + clip_hero_walk");
                Assert(guardCompiledJson.Contains(guardGuid, StringComparison.Ordinal) && guardCompiledJson.Contains("clip_guard_walk", StringComparison.Ordinal) &&
                       !guardCompiledJson.Contains("clip_hero_walk", StringComparison.Ordinal),
                    "0315: Guardian compiled controller must bind only guardGuid + clip_guard_walk");

                // Isolated release-check passes with project root deleted!
                Directory.Delete(projDir, recursive: true);
                var (isoRc, isoOut) = RunCli(cliDll, "release-check", "--isolated-package", pkgOut);
                Assert(isoRc == 0 && isoOut.Contains("\"releaseCheckPassed\": true", StringComparison.Ordinal),
                    $"0315: isolated release-check must pass after deleting source project: rc={isoRc} out={isoOut}");

                // Failure-report localization: removing one compiled controller fails isolated release-check with actionable diagnostic.
                File.Delete(Path.Combine(pkgOut, "compiled", "guard_ctrl.animcompiled.json"));
                var (failRc, failOut) = RunCli(cliDll, "release-check", "--isolated-package", pkgOut);
                Assert(failRc == 2 && failOut.Contains("\"ok\": false", StringComparison.Ordinal) &&
                       failOut.Contains("guard_ctrl", StringComparison.Ordinal),
                    $"0315: missing dependency must fail isolated release-check with diagnostic naming guard_ctrl: rc={failRc} out={failOut}");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }
}
