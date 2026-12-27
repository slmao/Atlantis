using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using Atlantis.Engine;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;
using PhysicsPlayground.GameLogic;

namespace Atlantis.Engine.Tests;

// T2 layout parity, T3 fixed-step scheduling/lifecycle, T4 Live vs zero-GPU replay parity, and T5 1,000-box stress tests (Spec 0344).
internal static class Physics3DTests
{
    internal static void TestLayoutAndScheduling(Dictionary<string, string> opts)
    {
        // 1. C# unmanaged struct size & field offset parity against C ABI v1.34 (Spec 0344 R3).
        Physics3DMath.VerifyNativeLayoutParity();

        // 2. ADR-0050 Euler <-> Quaternion matrix equivalence across general and gimbal-lock angles.
        Vector3[] testEulers =
        {
            Vector3.Zero,
            new(0.4f, -1.1f, 0.7f),
            new(-0.8f, 2.3f, -1.7f),
            new(MathF.PI * 0.5f, 0.9f, 0.0f),
            new(-MathF.PI * 0.5f, -0.6f, 0.0f),
        };
        foreach (Vector3 e in testEulers)
        {
            Quaternion q = Physics3DMath.Adr0050EulerToQuaternion(e);
            Vector3 back = Physics3DMath.QuaternionToAdr0050Euler(q);
            Quaternion qBack = Physics3DMath.Adr0050EulerToQuaternion(back);
            Vector3 sample = new(0.3f, -0.7f, 1.1f);
            Vector3 v1 = Vector3.Transform(sample, q);
            Vector3 v2 = Vector3.Transform(sample, qBack);
            Assert(Vector3.Distance(v1, v2) < 1e-4f,
                $"Euler<->Quat mismatch for {e}: v1={v1}, v2={v2}, back={back}");
        }

        // 3. DisabledPhysics3DView refuses use on legacy non-physics modules.
        Assert(!DisabledPhysics3DView.Instance.IsEnabled, "DisabledPhysics3DView must report IsEnabled=false");
        bool threwDisabled = false;
        try { _ = DisabledPhysics3DView.Instance.CreateBox(BoxBodyCreateDesc.CreateDynamic(Vector3.Zero, new(0.5f))); }
        catch (InvalidOperationException ex) { threwDisabled = ex.Message.Contains("IPhysics3DModule"); }
        Assert(threwDisabled, "DisabledPhysics3DView.CreateBox must throw actionable diagnostic");

        // 4. T3a: Plain IGameModule + IPhysics3DPostStep ordering & OnUpdate non-stepping.
        var plainMod = new PlainSchedulingModule();
        var plainReplay = new InputReplay(PhysicsPlaygroundModule.SceneGuid, 1.0f / 60.0f, 30, Array.Empty<InputReplayEvent>());
        var plainWorld = new HeadlessWorldView();
        plainWorld.SetTransform(PlainSchedulingModule.BoxEntity, new TransformData(new Vector3(0, 5, 0), Vector3.Zero, Vector3.One));
        ulong plainTicks = ReplayRunner.RunHeadless(plainMod, plainWorld, plainReplay);
        Assert(plainTicks == 30, $"expected 30 plain ticks, got {plainTicks}");
        Assert(plainMod.FixedTicks == 30 && plainMod.PostPhysicsTicks == 30 && plainMod.UpdateTicks == 30,
            $"plain module phase counts mismatch: fixed={plainMod.FixedTicks} post={plainMod.PostPhysicsTicks} upd={plainMod.UpdateTicks}");
        Assert(plainMod.FinalStepCount == 30, $"expected 30 native physics steps, got {plainMod.FinalStepCount}");
        Assert(plainMod.SawPostPhysicsDropOnTick1, "OnPostPhysics must see updated post-step Y < 5.0 on tick 1");
        Assert(plainMod.SawPostImpulseEffectOnNextTick, "Impulse queued in OnPostPhysics must take effect on next tick");
        Assert(plainMod.UpdateNeverChangedStepCount, "OnUpdate must never advance Physics3D step count");

        // 5. T3b: SystemGameModule (Profiler OFF and Profiler ON) steps strictly once between FixedSimulation and FixedPostPhysics.
        foreach (bool enableProfiler in new[] { false, true })
        {
            var sysMod = new ScheduledPhysicsModule();
            if (enableProfiler) sysMod.Profiler = new GameplayProfiler();
            var sysReplay = new InputReplay(PhysicsPlaygroundModule.SceneGuid, 1.0f / 60.0f, 20, Array.Empty<InputReplayEvent>());
            var sysWorld = new HeadlessWorldView();
            sysWorld.SetTransform(ScheduledPhysicsModule.BoxEntity, new TransformData(new Vector3(0, 5, 0), Vector3.Zero, Vector3.One));
            ReplayRunner.RunHeadless(sysMod, sysWorld, sysReplay);
            Assert(sysMod.PreTicks == 20 && sysMod.SimTicks == 20 && sysMod.PostTicks == 20,
                $"SystemGameModule (profiler={enableProfiler}) phase count mismatch");
            Assert(sysMod.FinalStepCount == 20,
                $"SystemGameModule (profiler={enableProfiler}) expected exactly 20 steps (no double step), got {sysMod.FinalStepCount}");
            Assert(sysMod.AllPostStepsSawCurrentTickStep,
                $"SystemGameModule (profiler={enableProfiler}) FixedPostPhysics must observe current tick's physics step");
        }

        // 6. T3c: Pause/Resume, Scene Switch + Rollback, and zero-alloc steady state.
        var lifecycleMod = new LifecyclePhysicsModule();
        var lifecycleReplay = new InputReplay(PhysicsPlaygroundModule.SceneGuid, 1.0f / 60.0f, 25, Array.Empty<InputReplayEvent>());
        var lifecycleEvents = new List<(ulong Tick, HostLifecycleEvent Event)>
        {
            (5, HostLifecycleEvent.Pause),
            (10, HostLifecycleEvent.Resume),
        };
        var lcWorld = new HeadlessWorldView();
        bool rejectFirstSwap = true;
        ReplayRunner.RunHeadless(
            lifecycleMod,
            lcWorld,
            lifecycleReplay,
            lifecycleEvents: lifecycleEvents,
            sceneSwapHook: _ =>
            {
                if (rejectFirstSwap)
                {
                    rejectFirstSwap = false;
                    return false; // force rollback on first swap attempt
                }
                return true;
            });
        // Ticks 5..9 paused (5 paused ticks skipped) -> 20 active ticks.
        Assert(lifecycleMod.TotalFixedTicks == 20, $"expected 20 unpaused ticks, got {lifecycleMod.TotalFixedTicks}");
        Assert(lifecycleMod.SceneLoadedCount == 1, $"expected 1 committed scene load after 1 rollback, got {lifecycleMod.SceneLoadedCount}");
        Assert(lifecycleMod.OldWorldSurvivedRollback, "Old physics world must remain intact after failed scene swap");
        Assert(lifecycleMod.NewWorldResetStepCount, "Committed scene swap must start a fresh physics world at step 0");

        // 7. FixedStepLoop 0/1/4 step count parity driving native physics cleanly.
        var loop = new FixedStepLoop(1.0f / 60.0f, maxFrameDelta: 0.25, maxFixedStepsPerFrame: 4);
        Assert(loop.Advance(0.005) == 0, "expected 0 fixed steps for 5 ms frame");
        Assert(loop.Advance(0.015) == 1, "expected 1 fixed step for accumulated 20 ms");
        Assert(loop.Advance(0.080) == 4, "expected 4 fixed steps for 80 ms frame (clamped at 4)");

        // 8. Steady-state zero-alloc check on active Physics3D ticks after warmup.
        var allocMod = new ZeroAllocPhysicsModule();
        var allocReplay = new InputReplay(PhysicsPlaygroundModule.SceneGuid, 1.0f / 60.0f, 160, Array.Empty<InputReplayEvent>());
        var allocWorld = new HeadlessWorldView();
        allocWorld.SetTransform(ZeroAllocPhysicsModule.BoxEntity, new TransformData(new Vector3(0, 8, 0), Vector3.Zero, Vector3.One));
        ReplayRunner.RunHeadless(allocMod, allocWorld, allocReplay);
        Assert(allocMod.SteadyWindowAllocatedBytes == 0,
            $"expected 0 B/tick steady-state managed allocation in Physics3D loop, got {allocMod.SteadyWindowAllocatedBytes} B over 100 ticks");

        Console.WriteLine("[physics3d] T2 layout + T3 scheduling/lifecycle/zero-alloc passed.");
    }

    internal static void TestPlaygroundHeadless(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string replayPath = Path.Combine(sampleDir, "replays", "stack_impulse.atlantis-replay.jsonl");
        InputReplay replay = InputReplay.Load(replayPath);
        InputActionMap actions = PhysicsPlaygroundModule.CreateDefaultInputActions();

        // T4: 3 independent zero-GPU ReplayRunner runs must match identically across all 600 ticks.
        var runs = new PhysicsPlaygroundModule[3];
        for (int r = 0; r < 3; ++r)
        {
            var world = CreatePlaygroundMockWorld();
            var mod = new PhysicsPlaygroundModule(recordPerTickSnapshots: true);
            ulong ticks = ReplayRunner.RunHeadless(mod, world, replay, out FrameTimingSummary timing, actions);
            Assert(ticks == replay.TickCount, $"run {r}: expected {replay.TickCount} ticks, got {ticks}");
            Assert(mod.PostPhysicsTicks == replay.TickCount, $"run {r}: expected {replay.TickCount} post-physics ticks");
            Assert(mod.ImpulsesFired == 2, $"run {r}: expected 2 striker impulses from replay, got {mod.ImpulsesFired}");
            Assert(timing.BoundaryCrossings > 0, $"run {r}: expected native physics boundary crossings");
            runs[r] = mod;
        }

        CompareAllTickSnapshots("zero-GPU run0", runs[0].RecordedSnapshots!, "zero-GPU run1", runs[1].RecordedSnapshots!);
        CompareAllTickSnapshots("zero-GPU run0", runs[0].RecordedSnapshots!, "zero-GPU run2", runs[2].RecordedSnapshots!);

        // Verify real 3D rigid-body dynamics happened: striker moved forward & disrupted stack, all values finite.
        Physics3DBodyState[] finalStates = runs[0].RecordedSnapshots![^1].Bodies;
        bool stackDisplaced = false;
        int sleepingCount = 0;
        for (int i = 0; i < finalStates.Length; ++i)
        {
            Physics3DBodyState st = finalStates[i];
            AssertFinite(st.Position, $"body[{i}].Position");
            AssertFinite(st.LinearVelocity, $"body[{i}].LinearVelocity");
            AssertFinite(st.AngularVelocity, $"body[{i}].AngularVelocity");
            Assert(st.Position.Y >= 0.35f, $"body[{i}] fell through static floor: y={st.Position.Y}");
            if (i < 4 && (MathF.Abs(st.Position.X) > 0.25f || MathF.Abs(st.Position.Z) > 0.25f))
                stackDisplaced = true;
            if ((st.Flags & Physics3DBodyStateFlags.IsSleeping) != 0) sleepingCount++;
        }
        Assert(finalStates[4].Position.X > -3.5f,
            $"striker box should have been propelled rightward by impulses, final x={finalStates[4].Position.X}");
        Assert(stackDisplaced, "box stack should have been displaced by striker impact");
        Assert(sleepingCount >= 1, $"expected settled bodies to enter sleep by tick 600, sleeping={sleepingCount}");

        // Zero-P/Invoke & zero-pointer IL audit on PhysicsPlaygroundModule.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                   BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (MethodInfo m in typeof(PhysicsPlaygroundModule).GetMethods(flags))
        {
            Assert((m.Attributes & MethodAttributes.PinvokeImpl) == 0, $"PinvokeImpl forbidden in PhysicsPlaygroundModule.{m.Name}");
            Assert(!m.ReturnType.IsPointer, $"Pointer return forbidden in PhysicsPlaygroundModule.{m.Name}");
            foreach (ParameterInfo p in m.GetParameters())
                Assert(!p.ParameterType.IsPointer, $"Pointer parameter forbidden in PhysicsPlaygroundModule.{m.Name}({p.Name})");
        }

        Console.WriteLine(
            $"[physics3d] T4 zero-GPU 3x600-tick replay parity passed (impulses={runs[0].ImpulsesFired}, sleeping={sleepingCount}/5, strikerX={finalStates[4].Position.X:F3}).");
    }

    internal static void TestPlaygroundLive(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string cookerExe = opts["--cooker"];
        string replayPath = Path.Combine(sampleDir, "replays", "stack_impulse.atlantis-replay.jsonl");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_physics3d_live_{Environment.ProcessId}");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        Directory.CreateDirectory(cookedDir);
        try
        {
            string assetsRoot = Path.Combine(sampleDir, "assets");
            string catalogSource = Path.Combine(assetsRoot, "asset_catalog.txt");
            RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "box.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "ground.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "stack_playground.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "mesh\tassets\tmeshes/box.mesh.txt\nmesh\tassets\tmeshes/ground.mesh.txt\nscene\tassets\tscenes/stack_playground.scene.txt\n",
                new UTF8Encoding(false));
            string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
            Array.Sort(frags, StringComparer.Ordinal);
            File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
            RunTool(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            var liveMod = new PhysicsPlaygroundModule(recordPerTickSnapshots: true);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "PhysicsPlayground Live T4",
                CatalogPath = cookedCatalog,
                SceneGuid = PhysicsPlaygroundModule.SceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                Headless = true,
                HeadlessWidth = 320u,
                HeadlessHeight = 180u,
                InputActions = PhysicsPlaygroundModule.CreateDefaultInputActions(),
                PlaybackReplayPath = replayPath,
                TimingReportPath = timingPath,
            };

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live PhysicsPlayground failed rc={rc}: {err}");
                Assert(timing.FixedTicks == 600, $"expected 600 live fixed ticks, got {timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0 && timing.NativeFrameMs > 0.0, "expected valid live timing attribution");
            }

            InputReplay replay = InputReplay.Load(replayPath);
            var headlessMod = new PhysicsPlaygroundModule(recordPerTickSnapshots: true);
            ReplayRunner.RunHeadless(headlessMod, CreatePlaygroundMockWorld(), replay, PhysicsPlaygroundModule.CreateDefaultInputActions());

            CompareAllTickSnapshots("Live Vulkan", liveMod.RecordedSnapshots!, "zero-GPU ReplayRunner", headlessMod.RecordedSnapshots!);
            Assert(File.Exists(timingPath), "timing json missing");
            Console.WriteLine("[physics3d] T4 Live Vulkan vs zero-GPU 600-tick state parity passed (0 divergences).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static void TestStress1000Boxes(Dictionary<string, string> opts)
    {
        const int warmupTicks = 10;
        const int fallTicks = 180;
        const int settleTicks = 240;
        const int totalTicks = warmupTicks + fallTicks + settleTicks;

        var mod = new Stress1000Module(warmupTicks, fallTicks, settleTicks);
        var replay = new InputReplay(PhysicsPlaygroundModule.SceneGuid, 1.0f / 60.0f, totalTicks, Array.Empty<InputReplayEvent>());
        var world = new HeadlessWorldView();
        for (int i = 0; i < Stress1000Module.DynamicCount; ++i)
        {
            world.SetTransform(Stress1000Module.MakeEntityGuid(i), TransformData.Identity);
        }

        ulong ticks = ReplayRunner.RunHeadless(mod, world, replay, out FrameTimingSummary timing);
        Assert(ticks == totalTicks, $"expected {totalTicks} stress ticks, got {ticks}");
        Assert(mod.FinalStats.LiveBodies == Stress1000Module.DynamicCount + 1,
            $"expected {Stress1000Module.DynamicCount + 1} live bodies, got {mod.FinalStats.LiveBodies}");
        Assert(mod.FinalStats.StepCount == totalTicks,
            $"expected {totalTicks} native steps, got {mod.FinalStats.StepCount}");
        Assert(mod.NonFiniteCount == 0, $"detected {mod.NonFiniteCount} non-finite body state(s)");
        Assert(mod.SteadyAllocBytes == 0,
            $"expected 0 B/tick steady-state managed allocation during T5 window, got {mod.SteadyAllocBytes} B");

        Console.WriteLine(FormattableString.Invariant(
            $"[physics3d] T5 1000-box stress passed: live={mod.FinalStats.LiveBodies}, active(warmup={mod.WarmupEndActive}, fallEnd={mod.FallEndActive}, settleEnd={mod.FinalStats.ActiveDynamicBodies}), fall p50/p95/p99={Percentile(mod.FallTickMs, 0.50):F3}/{Percentile(mod.FallTickMs, 0.95):F3}/{Percentile(mod.FallTickMs, 0.99):F3} ms, settle p50/p95/p99={Percentile(mod.SettleTickMs, 0.50):F3}/{Percentile(mod.SettleTickMs, 0.95):F3}/{Percentile(mod.SettleTickMs, 0.99):F3} ms, tempAlloc={mod.FinalStats.TempAllocatorBytes / (1024 * 1024)} MiB, crossings={timing.BoundaryCrossings}, steadyAlloc={mod.SteadyAllocBytes} B."));
    }

    private static HeadlessWorldView CreatePlaygroundMockWorld()
    {
        var w = new HeadlessWorldView();
        w.SetTransform(PhysicsPlaygroundModule.GroundEntity, new TransformData(new Vector3(0.0f, -0.5f, 0.0f), Vector3.Zero, Vector3.One));
        for (int i = 0; i < PhysicsPlaygroundModule.DynamicEntities.Length; ++i)
            w.SetTransform(PhysicsPlaygroundModule.DynamicEntities[i], TransformData.Identity);
        return w;
    }

    private static void CompareAllTickSnapshots(
        string labelA, IReadOnlyList<PlaygroundTickSnapshot> a,
        string labelB, IReadOnlyList<PlaygroundTickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"snapshot count mismatch: {labelA}={a.Count}, {labelB}={b.Count}");
        for (int t = 0; t < a.Count; ++t)
        {
            Assert(a[t].Tick == b[t].Tick, $"tick index mismatch at {t}: {a[t].Tick} vs {b[t].Tick}");
            Physics3DBodyState[] ba = a[t].Bodies;
            Physics3DBodyState[] bb = b[t].Bodies;
            Assert(ba.Length == bb.Length, $"body count mismatch at tick {a[t].Tick}");
            for (int i = 0; i < ba.Length; ++i)
            {
                if (ba[i].Entity != bb[i].Entity ||
                    ba[i].Position != bb[i].Position ||
                    ba[i].Rotation != bb[i].Rotation ||
                    ba[i].LinearVelocity != bb[i].LinearVelocity ||
                    ba[i].AngularVelocity != bb[i].AngularVelocity ||
                    ba[i].Flags != bb[i].Flags)
                {
                    throw new InvalidOperationException(
                        $"Physics3D replay diverged between {labelA} and {labelB} at tick={a[t].Tick}, entity={ba[i].Entity.Guid}: " +
                        $"pos={ba[i].Position} vs {bb[i].Position}, rot={ba[i].Rotation} vs {bb[i].Rotation}, " +
                        $"vel={ba[i].LinearVelocity} vs {bb[i].LinearVelocity}, flags={ba[i].Flags} vs {bb[i].Flags}");
                }
            }
        }
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0.0;
        var sorted = new List<double>(values);
        sorted.Sort();
        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static void AssertFinite(Vector3 v, string label) =>
        Assert(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), $"Non-finite {label}: {v}");

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static void RunTool(string exePath, string arguments)
    {
        var psi = new ProcessStartInfo(exePath, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Tool failed (exit {proc.ExitCode}): {exePath} {arguments}\n{stdout}\n{stderr}");
    }

    private sealed class PlainSchedulingModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        public static readonly EntityGuid BoxEntity = EntityGuid.Parse("34400000-0000-4000-8000-000000000201");
        private Physics3DBodyHandle _box;
        public int FixedTicks { get; private set; }
        public int PostPhysicsTicks { get; private set; }
        public int UpdateTicks { get; private set; }
        public ulong FinalStepCount { get; private set; }
        public bool SawPostPhysicsDropOnTick1 { get; private set; }
        public bool SawPostImpulseEffectOnNextTick { get; private set; }
        public bool UpdateNeverChangedStepCount { get; private set; } = true;
        private ulong _stepCountAtPost;

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 16, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 1024 * 1024 };

        public void OnStart(IGameContext context)
        {
            var desc = BoxBodyCreateDesc.CreateDynamic(new Vector3(0, 5, 0), new Vector3(0.5f), 1.0f, context.World.GetRef(BoxEntity));
            _box = context.Physics3D.CreateBox(in desc);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => FixedTicks++;

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            PostPhysicsTicks++;
            _stepCountAtPost = context.Physics3D.GetStats().StepCount;
            if (context.Physics3D.TryGetBodyState(_box, out Physics3DBodyState st))
            {
                if (PostPhysicsTicks == 1 && st.Position.Y < 5.0f) SawPostPhysicsDropOnTick1 = true;
                if (PostPhysicsTicks == 5)
                {
                    context.Physics3D.AddImpulse(_box, new Vector3(6.0f, 0.0f, 0.0f));
                }
                else if (PostPhysicsTicks == 6 && st.LinearVelocity.X > 4.0f)
                {
                    SawPostImpulseEffectOnNextTick = true;
                }
            }
            FinalStepCount = _stepCountAtPost;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            UpdateTicks++;
            if (context.Physics3D.GetStats().StepCount != _stepCountAtPost)
                UpdateNeverChangedStepCount = false;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class ScheduledPhysicsModule : SystemGameModule, IPhysics3DModule
    {
        public static readonly EntityGuid BoxEntity = EntityGuid.Parse("34400000-0000-4000-8000-000000000202");
        private Physics3DBodyHandle _box;
        public int PreTicks { get; private set; }
        public int SimTicks { get; private set; }
        public int PostTicks { get; private set; }
        public ulong FinalStepCount { get; private set; }
        public bool AllPostStepsSawCurrentTickStep { get; private set; } = true;

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 16, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 1024 * 1024 };

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new PhaseProbeSystem("Pre", SystemPhase.FixedPrePhysics, (ctx, _) => PreTicks++));
            scheduler.Add(new PhaseProbeSystem("Sim", SystemPhase.FixedSimulation, (ctx, _) => SimTicks++));
            scheduler.Add(new PhaseProbeSystem("Post", SystemPhase.FixedPostPhysics, (ctx, _) =>
            {
                PostTicks++;
                ulong steps = ctx.Physics3D.GetStats().StepCount;
                if (steps != (ulong)PostTicks || !ctx.Physics3D.TryGetBodyState(_box, out Physics3DBodyState st) || st.Position.Y >= 5.0f)
                    AllPostStepsSawCurrentTickStep = false;
                FinalStepCount = steps;
            }));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            var desc = BoxBodyCreateDesc.CreateDynamic(new Vector3(0, 5, 0), new Vector3(0.5f), 1.0f, context.World.GetRef(BoxEntity));
            _box = context.Physics3D.CreateBox(in desc);
        }

        private sealed class PhaseProbeSystem : IGameSystem
        {
            private readonly Action<IGameContext, float> _action;
            public PhaseProbeSystem(string name, SystemPhase phase, Action<IGameContext, float> action)
            {
                Name = name;
                Phase = phase;
                _action = action;
            }
            public string Name { get; }
            public SystemPhase Phase { get; }
            public void OnTick(IGameContext context, float deltaTime) => _action(context, deltaTime);
        }
    }

    private sealed class LifecyclePhysicsModule : IGameModule, IPhysics3DModule
    {
        private Physics3DBodyHandle _box;
        public int TotalFixedTicks { get; private set; }
        public int SceneLoadedCount { get; private set; }
        public bool OldWorldSurvivedRollback { get; private set; }
        public bool NewWorldResetStepCount { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 16, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 1024 * 1024 };

        public void OnStart(IGameContext context)
        {
            var desc = BoxBodyCreateDesc.CreateDynamic(new Vector3(0, 5, 0), new Vector3(0.5f), 1.0f);
            _box = context.Physics3D.CreateBox(in desc);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            TotalFixedTicks++;
            if (TotalFixedTicks == 3)
            {
                // First transition attempt will be rejected by sceneSwapHook.
                context.Scenes.ReloadCurrentScene();
            }
            else if (TotalFixedTicks == 4)
            {
                OldWorldSurvivedRollback = context.Physics3D.TryGetBodyState(_box, out _) &&
                                           context.Physics3D.GetStats().StepCount == 2;
            }
            else if (TotalFixedTicks == 10)
            {
                context.Scenes.ReloadCurrentScene();
            }
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            SceneLoadedCount++;
            NewWorldResetStepCount = context.Physics3D.GetStats().StepCount == 0 &&
                                     !context.Physics3D.TryGetBodyState(_box, out _);
            var desc = BoxBodyCreateDesc.CreateDynamic(new Vector3(0, 3, 0), new Vector3(0.5f), 1.0f);
            _box = context.Physics3D.CreateBox(in desc);
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class ZeroAllocPhysicsModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        public static readonly EntityGuid BoxEntity = EntityGuid.Parse("34400000-0000-4000-8000-000000000203");
        private Physics3DBodyHandle _box;
        private int _tick;
        private long _allocStart;
        public long SteadyWindowAllocatedBytes { get; private set; } = -1;

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 16, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 1024 * 1024 };

        public void OnStart(IGameContext context)
        {
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0, -0.5f, 0), new Vector3(10, 0.5f, 10));
            context.Physics3D.CreateBox(in floor);
            var box = BoxBodyCreateDesc.CreateDynamic(new Vector3(0, 8, 0), new Vector3(0.5f), 1.0f, context.World.GetRef(BoxEntity));
            _box = context.Physics3D.CreateBox(in box);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 30) _allocStart = GC.GetAllocatedBytesForCurrentThread();
            if (_tick % 20 == 0) context.Physics3D.AddImpulse(_box, new Vector3(0.0f, 3.0f, 0.0f));
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            if (_tick == 130) SteadyWindowAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _allocStart;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class Stress1000Module : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        public const int DynamicCount = 1000;
        private readonly int _warmupTicks;
        private readonly int _fallTicks;
        private readonly int _settleTicks;
        private readonly Physics3DBodyHandle[] _handles = new Physics3DBodyHandle[DynamicCount];
        private int _tick;
        private long _tickStart;
        private long _steadyAllocStart;
        private static readonly double s_ticksToMs = 1000.0 / Stopwatch.Frequency;

        public Stress1000Module(int warmupTicks, int fallTicks, int settleTicks)
        {
            _warmupTicks = warmupTicks;
            _fallTicks = fallTicks;
            _settleTicks = settleTicks;
            FallTickMs = new List<double>(fallTicks);
            SettleTickMs = new List<double>(settleTicks);
        }

        public List<double> FallTickMs { get; }
        public List<double> SettleTickMs { get; }
        public uint WarmupEndActive { get; private set; }
        public uint FallEndActive { get; private set; }
        public Physics3DWorldStats FinalStats { get; private set; }
        public int NonFiniteCount { get; private set; }
        public long SteadyAllocBytes { get; private set; }

        public static EntityGuid MakeEntityGuid(int index) =>
            EntityGuid.Parse($"34400000-0000-4000-8000-{index + 1:x12}");

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            Gravity = new Vector3(0.0f, -9.81f, 0.0f),
            MaxBodies = 2048u,
            MaxBodyPairs = 32768u,
            MaxContactConstraints = 32768u,
            TempAllocatorBytes = 16u * 1024u * 1024u,
        };

        public void OnStart(IGameContext context)
        {
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0.0f, -0.5f, 0.0f), new Vector3(40.0f, 0.5f, 40.0f));
            context.Physics3D.CreateBox(in floor);

            // 10 x 10 columns, 10 boxes high (1,000 dynamic boxes).
            int idx = 0;
            for (int y = 0; y < 10; ++y)
            {
                for (int x = 0; x < 10; ++x)
                {
                    for (int z = 0; z < 10; ++z)
                    {
                        var pos = new Vector3((x - 4.5f) * 1.4f, 0.55f + y * 1.05f, (z - 4.5f) * 1.4f);
                        var desc = BoxBodyCreateDesc.CreateDynamic(
                            pos, new Vector3(0.5f, 0.5f, 0.5f), 1.0f, context.World.GetRef(MakeEntityGuid(idx)));
                        _handles[idx++] = context.Physics3D.CreateBox(in desc);
                    }
                }
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == _warmupTicks + 1)
            {
                _steadyAllocStart = GC.GetAllocatedBytesForCurrentThread();
            }
            _tickStart = Stopwatch.GetTimestamp();
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            double elapsedMs = (Stopwatch.GetTimestamp() - _tickStart) * s_ticksToMs;
            ReadOnlySpan<Physics3DBodyState> changed = context.Physics3D.LastChangedBodies;
            for (int i = 0; i < changed.Length; ++i)
            {
                Vector3 p = changed[i].Position;
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) NonFiniteCount++;
            }

            if (_tick == _warmupTicks)
            {
                WarmupEndActive = context.Physics3D.GetStats().ActiveDynamicBodies;
            }
            else if (_tick > _warmupTicks && _tick <= _warmupTicks + _fallTicks)
            {
                FallTickMs.Add(elapsedMs);
                if (_tick == _warmupTicks + _fallTicks)
                {
                    SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _steadyAllocStart;
                    FallEndActive = context.Physics3D.GetStats().ActiveDynamicBodies;
                }
            }
            else if (_tick > _warmupTicks + _fallTicks)
            {
                SettleTickMs.Add(elapsedMs);
            }

            if (_tick == _warmupTicks + _fallTicks + _settleTicks)
            {
                FinalStats = context.Physics3D.GetStats();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }
}
