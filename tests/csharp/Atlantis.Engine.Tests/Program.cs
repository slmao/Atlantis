using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using BlankProject.GameLogic;

namespace Atlantis.Engine.Tests;

internal static class Program
{
    private static readonly EntityGuid[] ShowcaseBatchGuids =
    {
        EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42"),
        EntityGuid.Parse("d4727d10-a3f2-4a31-a7c1-1038edfcda2a"),
        EntityGuid.Parse("844a8520-eb3b-421b-bc90-59c35315b8b3"),
        EntityGuid.Parse("19979950-9982-4da7-897a-3b2e43c13cfd"),
        EntityGuid.Parse("874649ec-0eec-48b3-aeba-5bea7494b7db"),
    };

    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine(
                "usage: Atlantis.Engine.Tests <fixed-step|game-module|actions-replay|live-clean|live-exception|live-update-exception|live-batch-record|live-replay-verify> [--catalog ...] [--scene-guid ...] [--shader-manifest ...] [--env ...] [--env-meta ...]");
            return 2;
        }

        string suite = args[0];
        var opts = ParseOptions(args);
        try
        {
            switch (suite)
            {
                case "fixed-step":
                    TestFixedStepLoop();
                    break;
                case "game-module":
                    TestTemplateGameModuleAndMetadata();
                    break;
                case "actions-replay":
                    TestActionsAndHeadlessReplay();
                    break;
                case "live-clean":
                    TestLiveHostCleanRun(opts);
                    break;
                case "live-exception":
                    TestLiveHostExceptionTeardown(opts);
                    break;
                case "live-update-exception":
                    TestLiveHostUpdateExceptionTeardown(opts);
                    break;
                case "live-batch-record":
                    TestLiveBatchRecordAndTiming(opts);
                    break;
                case "live-replay-verify":
                    TestLiveReplayEquivalence(opts);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown test suite: {suite}");
                    return 2;
            }
            Console.WriteLine($"Atlantis.Engine.Tests [{suite}]: PASS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Atlantis.Engine.Tests [{suite}]: FAIL\n{ex}");
            return 1;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2) map[args[i]] = args[i + 1];
        return map;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static void TestFixedStepLoop()
    {
        bool threw = false;
        try { _ = new FixedStepLoop(0.0f); } catch (ArgumentOutOfRangeException) { threw = true; }
        Assert(threw, "FixedStepLoop must reject non-positive fixedDeltaTime");

        var loop = new FixedStepLoop(fixedDeltaTime: 1.0f / 60.0f, maxFrameDelta: 0.25, maxFixedStepsPerFrame: 4);
        Assert(loop.Advance(-0.1) == 0, "negative dt produces 0 steps");
        Assert(loop.Advance(double.NaN) == 0, "NaN dt produces 0 steps");
        Assert(loop.Advance(0.01) == 0, "10ms < 16.67ms produces 0 steps");
        int steps = loop.Advance(0.01);
        Assert(steps == 1, $"20ms total produces 1 step, got {steps}");
        loop.RecordCompletedTick();
        Assert(loop.TickCount == 1, "TickCount increments on RecordCompletedTick");

        // Spiral-of-death cap: huge wall delta clamps and caps at MaxFixedStepsPerFrame (4).
        int capped = loop.Advance(5.0);
        Assert(capped == 4, $"huge dt must cap at 4 steps, got {capped}");
        Assert(loop.Accumulator == 0.0, "accumulator resets after hitting MaxFixedStepsPerFrame cap");
    }

    private static void TestTemplateGameModuleAndMetadata()
    {
        // Pure-managed GameLogic movement via InputActionMap, OnUpdate, and Escape exit check.
        var world = new MockWorld();
        world.Entities[GameModule.CubeEntity] = TransformData.Identity;
        var input = new MockInput();
        var ctx = new MockContext(world, input, GameModule.CreateDefaultInputActions());
        var module = new GameModule();

        module.OnStart(ctx);
        input.DownKeys.Add(KeyCode.D);
        input.DownKeys.Add(KeyCode.W);
        module.OnFixedTick(ctx, 1.0f / 60.0f);
        module.OnUpdate(ctx, 1.0f / 60.0f);

        TransformData moved = world.Entities[GameModule.CubeEntity];
        Assert(moved.Position.X > 0.03f, $"expected +X movement with D held, got {moved.Position.X}");
        Assert(moved.Position.Z < -0.03f, $"expected -Z movement with W held, got {moved.Position.Z}");
        Assert(moved.EulerAnglesRadians.Y > 0.005f, "expected gentle idle yaw advance");
        Assert(module.UpdateCount == 1, $"expected UpdateCount == 1, got {module.UpdateCount}");
        Assert(!ctx.ExitRequested, "exit should not be requested yet");

        input.PressedKeys.Add(KeyCode.Escape);
        module.OnFixedTick(ctx, 1.0f / 60.0f);
        Assert(ctx.ExitRequested, "Escape press must call RequestExit()");
        module.OnShutdown(ctx);

        // Mechanical ADR 0243/0246 metadata check: GameModule's assembly must have zero P/Invoke or pointers.
        Assembly gameAsm = typeof(GameModule).Assembly;
        foreach (Type type in gameAsm.GetTypes())
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                       BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (MethodInfo method in type.GetMethods(flags))
            {
                Assert((method.Attributes & MethodAttributes.PinvokeImpl) == 0,
                    $"PinvokeImpl forbidden in {type.FullName}.{method.Name}");
                Assert(!method.ReturnType.IsPointer,
                    $"Pointer return type forbidden in {type.FullName}.{method.Name}");
                foreach (ParameterInfo p in method.GetParameters())
                {
                    Assert(!p.ParameterType.IsPointer,
                        $"Pointer parameter forbidden in {type.FullName}.{method.Name}({p.Name})");
                }
            }
        }
    }

    private static void TestActionsAndHeadlessReplay()
    {
        // 1. InputActionMap digital, pointer, 1D/2D axis clamping, and JSON v1 round-trip.
        InputActionMap map = new InputActionMap()
            .BindAction("Jump", KeyCode.Space)
            .BindPointerAction("Fire", PointerButton.Left)
            .BindAxis1D("Throttle", KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W);

        string json = map.ToJson();
        InputActionMap roundTripped = InputActionMap.FromJson(json);

        var input = new MockInput();
        IInputActions actions = roundTripped.CreateEvaluator(input);
        Assert(!actions.IsActionPressed("Jump"), "Jump starts released");
        Assert(!actions.IsActionPressed("Fire"), "Fire starts released");
        Assert(actions.ReadAxis1D("Throttle") == 0.0f, "Throttle starts 0");

        input.DownKeys.Add(KeyCode.Space);
        input.PressedKeys.Add(KeyCode.Space);
        input.PointerButtons = PointerButton.Left;
        input.DownKeys.Add(KeyCode.W);
        input.DownKeys.Add(KeyCode.D);

        Assert(actions.IsActionPressed("Jump"), "Jump should be pressed");
        Assert(actions.WasActionJustPressed("Jump"), "Jump just pressed");
        Assert(actions.IsActionPressed("Fire"), "Fire pointer action pressed");
        Assert(actions.ReadAxis1D("Throttle") == 1.0f, "W gives Throttle +1");

        Vector2 diag = actions.ReadAxis2D("Move");
        Assert(MathF.Abs(diag.Length() - 1.0f) < 1e-5f, $"diagonal 2D axis must normalize to unit length, got {diag}");
        Assert(diag.X > 0.7f && diag.Y > 0.7f, $"expected (+0.707, +0.707), got {diag}");

        input.DownKeys.Add(KeyCode.S);
        Assert(actions.ReadAxis1D("Throttle") == 0.0f, "W + S cancel to 0");

        bool badSchemaThrew = false;
        try { _ = InputActionMap.FromJson("{\"schemaVersion\":99}"); } catch (FormatException) { badSchemaThrew = true; }
        Assert(badSchemaThrew, "unsupported input_actions.json schemaVersion must throw");

        // 2. Sparse atlantis.input_replay/1 recording, JSONL round-trip, and zero-allocation steady-state check.
        AssetGuid sceneGuid = AssetGuid.Parse("20300000-0000-4000-8000-000000000002");
        var writer = new InputReplayWriter(sceneGuid, 1.0f / 60.0f);
        for (ulong t = 0; t < 20; ++t)
        {
            InputSnapshot snap = t switch
            {
                0 => InputSnapshot.WithKeys(new[] { KeyCode.D }, pressed: new[] { KeyCode.D }),
                < 5 => InputSnapshot.WithKeys(new[] { KeyCode.D }),
                5 => InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.W }, pressed: new[] { KeyCode.W }),
                < 10 => InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.W }),
                10 => InputSnapshot.WithKeys(new[] { KeyCode.W }, released: new[] { KeyCode.D }),
                < 15 => InputSnapshot.WithKeys(new[] { KeyCode.W }),
                15 => InputSnapshot.WithKeys(Array.Empty<KeyCode>(), released: new[] { KeyCode.W }),
                _ => InputSnapshot.Empty,
            };
            writer.RecordTick(t, in snap);
        }

        // Steady-state recording with unchanged input must allocate 0 bytes.
        InputSnapshot steadySnap = InputSnapshot.Empty;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (ulong t = 20; t < 120; ++t) writer.RecordTick(t, in steadySnap);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocAfter - allocBefore == 0,
            $"steady-state InputReplayWriter.RecordTick allocated {allocAfter - allocBefore} bytes");

        InputReplay built = writer.Build();
        Assert(built.TickCount == 120, $"expected 120 ticks, got {built.TickCount}");
        Assert(built.Events.Count == 4, $"sparse replay should emit only 4 transition events, got {built.Events.Count}");

        InputReplay parsed = InputReplay.Parse(built.ToJsonLines());
        Assert(parsed.SceneGuid == sceneGuid, "SceneGuid round-trip");
        Assert(parsed.TickCount == 120, "TickCount round-trip");
        Assert(parsed.Events.Count == 4, "Events count round-trip");

        // 3. Headless ReplayRunner determinism: two independent runs produce bit-identical transforms.
        var worldA = new MockWorld();
        var worldB = new MockWorld();
        worldA.Entities[GameModule.CubeEntity] = TransformData.Identity;
        worldB.Entities[GameModule.CubeEntity] = TransformData.Identity;

        var modA = new GameModule();
        var modB = new GameModule();
        ulong ticksA = ReplayRunner.RunHeadless(modA, worldA, parsed, GameModule.CreateDefaultInputActions());
        ulong ticksB = ReplayRunner.RunHeadless(modB, worldB, parsed, GameModule.CreateDefaultInputActions());

        Assert(ticksA == 120 && ticksB == 120, $"expected 120 headless ticks, got {ticksA} / {ticksB}");
        Assert(modA.UpdateCount == 120 && modB.UpdateCount == 120, "headless OnUpdate count must match ticks");
        TransformData trA = worldA.Entities[GameModule.CubeEntity];
        TransformData trB = worldB.Entities[GameModule.CubeEntity];
        Assert(trA == trB, $"headless replay runs diverged: {trA} vs {trB}");
        Assert(trA.Position.X > 0.4f && trA.Position.Z < -0.4f, $"expected movement in replay, got {trA.Position}");
    }

    private static void TestLiveHostCleanRun(Dictionary<string, string> opts)
    {
        // 1. Invalid options and mutually exclusive replay options must return exit code 2 without creating a runtime.
        using (var err = new StringWriter())
        {
            int badRc = GameHost.Run(new CountingModule(), new GameHostOptions(), err);
            Assert(badRc == GameHost.ExitInitOrConfigError, $"expected exit 2 on invalid options, got {badRc}");
        }
        using (var err = new StringWriter())
        {
            var conflictOpts = BuildLiveOptions(opts, "Conflict", 2);
            conflictOpts.RecordReplayPath = "a.jsonl";
            conflictOpts.PlaybackReplayPath = "b.jsonl";
            int conflictRc = GameHost.Run(new CountingModule(), conflictOpts, err);
            Assert(conflictRc == GameHost.ExitInitOrConfigError,
                $"expected exit 2 on mutually exclusive replay paths, got {conflictRc}");
        }

        // 2. Clean short Vulkan run verifying OnStart -> OnFixedTick -> OnUpdate -> Transform update -> OnShutdown -> exit 0.
        var cleanModule = new CountingModule();
        var cleanOpts = BuildLiveOptions(opts, "Atlantis Engine Clean Test", 4);
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(cleanModule, cleanOpts, out FrameTimingSummary timing, err);
            Assert(rc == GameHost.ExitOk, $"clean run failed rc={rc}: {err}");
            Assert(timing.Frames == 4, $"expected 4 frames in timing, got {timing.Frames}");
            Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings");
            Assert(timing.NativeFrameMs > 0.0, "expected >0 native frame ms");
        }
        Assert(cleanModule.Started, "OnStart did not run");
        Assert(cleanModule.Ticks >= 1, $"expected >= 1 OnFixedTick, got {cleanModule.Ticks}");
        Assert(cleanModule.Updates == 4, $"expected 4 OnUpdate calls, got {cleanModule.Updates}");
        Assert(cleanModule.LastAlpha >= 0.0f && cleanModule.LastAlpha < 1.0f,
            $"InterpolationAlpha out of [0, 1): {cleanModule.LastAlpha}");
        Assert(cleanModule.ShutdownCalled, "OnShutdown did not run");
        Assert(cleanModule.ObservedMovedX > 1.0f, $"expected cube transform update to persist, got {cleanModule.ObservedMovedX}");
    }

    private static void TestLiveHostExceptionTeardown(Dictionary<string, string> opts)
    {
        var throwingModule = new ThrowingModule();
        var throwOpts = BuildLiveOptions(opts, "Atlantis Engine Exception Test", 4);
        using var err = new StringWriter();
        int rc = GameHost.Run(throwingModule, throwOpts, err);
        string diag = err.ToString();
        Assert(rc == GameHost.ExitGameplayError, $"expected exit 1 on uncaught exception, got {rc}");
        Assert(throwingModule.ShutdownCalled, "OnShutdown must still run after OnFixedTick exception");
        Assert(diag.Contains("IntentionalTickBoom", StringComparison.Ordinal), $"missing exception message in: {diag}");
        Assert(diag.Contains("Program.cs:line ", StringComparison.Ordinal),
            $"expected exact file:line C# stack trace in diagnostic output, got:\n{diag}");
    }

    private static void TestLiveHostUpdateExceptionTeardown(Dictionary<string, string> opts)
    {
        // Spec 0207 R2: Uncaught C# exception in OnUpdate must report file:line, run OnShutdown, tear down Vulkan cleanly, exit 1.
        var throwingModule = new ThrowingUpdateModule();
        var throwOpts = BuildLiveOptions(opts, "Atlantis Engine Update Exception Test", 4);
        using var err = new StringWriter();
        int rc = GameHost.Run(throwingModule, throwOpts, err);
        string diag = err.ToString();
        Assert(rc == GameHost.ExitGameplayError, $"expected exit 1 on OnUpdate exception, got {rc}");
        Assert(throwingModule.ShutdownCalled, "OnShutdown must still run after OnUpdate exception");
        Assert(diag.Contains("IntentionalUpdateBoom", StringComparison.Ordinal), $"missing exception message in: {diag}");
        Assert(diag.Contains("Program.cs:line ", StringComparison.Ordinal),
            $"expected exact file:line C# stack trace in diagnostic output, got:\n{diag}");
    }

    private static void TestLiveBatchRecordAndTiming(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_eng_batch_{Environment.ProcessId}");
        Directory.CreateDirectory(tmpDir);
        string replayPath = Path.Combine(tmpDir, "recorded.atlantis-replay.jsonl");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        try
        {
            var module = new BatchAndRecordModule();
            var liveOpts = BuildLiveOptions(opts, "Atlantis Engine Batch Record Test", 4);
            liveOpts.RecordReplayPath = replayPath;
            liveOpts.TimingReportPath = timingPath;

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(module, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live batch record run failed rc={rc}: {err}");
                Assert(timing.Frames == 4, $"expected 4 frames, got {timing.Frames}");
                Assert(timing.FixedTicks >= 4 || timing.FixedTicks >= 1, $"expected fixed ticks >= 1, got {timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings");
                Assert(timing.ManagedTickMs >= 0.0 && timing.ManagedUpdateMs >= 0.0, "managed ms must be non-negative");
                Assert(timing.NativeFrameMs > 0.0, $"expected NativeFrameMs > 0, got {timing.NativeFrameMs}");
            }

            Assert(module.ZeroAllocVerified, $"expected 0 steady-state bytes for batched GetTransforms/SetTransforms, got {module.SteadyBatchAllocBytes}");
            Assert(module.BatchVerified, "batched 5-entity transform update did not persist across frames");
            Assert(File.Exists(replayPath), "recorded replay file missing");
            Assert(File.Exists(timingPath), "timing json file missing");

            // Validate recorded atlantis.input_replay/1 and prove headless ReplayRunner reproduces exact live end state.
            InputReplay recorded = InputReplay.Load(replayPath);
            Assert(recorded.TickCount == module.TicksRun, $"recorded ticks {recorded.TickCount} != live ticks {module.TicksRun}");

            var headlessWorld = new MockWorld();
            for (int i = 0; i < ShowcaseBatchGuids.Length; ++i)
                headlessWorld.Entities[ShowcaseBatchGuids[i]] = module.InitialTransforms[i];
            var replayMod = new BatchAndRecordModule();
            ulong replayTicks = ReplayRunner.RunHeadless(replayMod, headlessWorld, recorded);
            Assert(replayTicks == module.TicksRun, "headless replay tick count mismatch");
            for (int i = 0; i < ShowcaseBatchGuids.Length; ++i)
            {
                Assert(headlessWorld.Entities[ShowcaseBatchGuids[i]] == module.FinalTransforms[i],
                    $"recorded replay entity {i} diverged: {headlessWorld.Entities[ShowcaseBatchGuids[i]]} vs {module.FinalTransforms[i]}");
            }

            // Validate atlantis.game_timing/1 JSON schema.
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(timingPath));
            JsonElement root = doc.RootElement;
            Assert(root.GetProperty("schema").GetString() == FrameTimingSummary.SchemaId, "bad timing schema");
            Assert(root.GetProperty("frames").GetUInt64() == 4, "bad timing frames");
            Assert(root.GetProperty("boundaryCrossings").GetInt64() > 0, "bad boundaryCrossings");
            Assert(root.GetProperty("nativeFrameMs").GetDouble() > 0.0, "bad nativeFrameMs");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestLiveReplayEquivalence(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_eng_replay_{Environment.ProcessId}");
        Directory.CreateDirectory(tmpDir);
        string replayPath = Path.Combine(tmpDir, "deterministic.atlantis-replay.jsonl");
        string timingPath = Path.Combine(tmpDir, "replay_timing.json");
        try
        {
            AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
            var writer = new InputReplayWriter(sceneGuid, 1.0f / 60.0f);
            for (ulong t = 0; t < 6; ++t)
            {
                InputSnapshot snap = t < 3
                    ? InputSnapshot.WithKeys(new[] { KeyCode.D }, pressed: t == 0 ? new[] { KeyCode.D } : Array.Empty<KeyCode>())
                    : InputSnapshot.WithKeys(new[] { KeyCode.W }, pressed: t == 3 ? new[] { KeyCode.W } : Array.Empty<KeyCode>(),
                                             released: t == 3 ? new[] { KeyCode.D } : Array.Empty<KeyCode>());
                writer.RecordTick(t, in snap);
            }
            InputReplay replay = writer.Build();
            replay.Save(replayPath);

            InputActionMap actions = new InputActionMap()
                .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W);

            var liveMod = new DeterministicMoveModule();
            var liveOpts = BuildLiveOptions(opts, "Atlantis Engine Replay Equivalence Test", maxFrames: null);
            liveOpts.InputActions = actions;
            liveOpts.PlaybackReplayPath = replayPath;
            liveOpts.TimingReportPath = timingPath;

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live replay failed rc={rc}: {err}");
                Assert(timing.Frames == 6, $"expected exact 6 playback frames, got {timing.Frames}");
                Assert(timing.FixedTicks == 6, $"expected exact 6 playback ticks, got {timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings during playback");
                Assert(timing.NativeFrameMs > 0.0, "expected >0 native frame ms during playback");
            }
            Assert(liveMod.TicksRun == 6 && liveMod.UpdatesRun == 6,
                $"expected 6 ticks / 6 updates, got {liveMod.TicksRun} / {liveMod.UpdatesRun}");
            Assert(liveMod.AllAlphasZero, "InterpolationAlpha must be 0.0f during deterministic playback");
            Assert(File.Exists(timingPath), "replay timing json missing");

            // Headless ReplayRunner over the identical initial transform must match live Vulkan bit-for-bit.
            var headlessWorld = new MockWorld();
            headlessWorld.Entities[ShowcaseBatchGuids[0]] = liveMod.InitialTransform;
            var headlessMod = new DeterministicMoveModule();
            ulong headlessTicks = ReplayRunner.RunHeadless(headlessMod, headlessWorld, replay, actions);
            Assert(headlessTicks == 6, $"expected 6 headless ticks, got {headlessTicks}");
            TransformData liveEnd = liveMod.FinalTransform;
            TransformData headlessEnd = headlessWorld.Entities[ShowcaseBatchGuids[0]];
            Assert(liveEnd == headlessEnd, $"live Vulkan replay diverged from headless replay: live={liveEnd}, headless={headlessEnd}");
            Assert(liveEnd.Position.X > liveMod.InitialTransform.Position.X + 0.1f, "D hold must move +X");
            Assert(liveEnd.Position.Z < liveMod.InitialTransform.Position.Z - 0.1f, "W hold must move -Z");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static GameHostOptions BuildLiveOptions(Dictionary<string, string> opts, string appName, int? maxFrames) =>
        new()
        {
            ApplicationName = appName,
            CatalogPath = opts["--catalog"],
            SceneGuid = AssetGuid.Parse(opts["--scene-guid"]),
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            MaxFrames = maxFrames,
        };

    private sealed class CountingModule : IGameModule
    {
        private static readonly EntityGuid Node2 = ShowcaseBatchGuids[0];
        public bool Started;
        public int Ticks;
        public int Updates;
        public float LastAlpha = -1.0f;
        public bool ShutdownCalled;
        public float ObservedMovedX;

        public void OnStart(IGameContext context)
        {
            Started = true;
            Assert(context.World.Exists(Node2), "expected node 2 to exist in integrated_showcase_demo");
            TransformData tr = context.World.GetTransform(Node2);
            context.World.SetTransform(Node2, tr with { Position = new Vector3(1.5f, tr.Position.Y, tr.Position.Z) });
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            Ticks++;
            TransformData tr = context.World.GetTransform(Node2);
            ObservedMovedX = tr.Position.X;
            context.World.SetTransform(Node2, tr with { Position = tr.Position + new Vector3(0.1f, 0.0f, 0.0f) });
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            Updates++;
            LastAlpha = context.InterpolationAlpha;
        }

        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class ThrowingModule : IGameModule
    {
        public bool ShutdownCalled;
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => throw new InvalidOperationException("IntentionalTickBoom");
        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class ThrowingUpdateModule : IGameModule
    {
        public bool ShutdownCalled;
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnUpdate(IGameContext context, float deltaTime) => throw new InvalidOperationException("IntentionalUpdateBoom");
        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class BatchAndRecordModule : IGameModule
    {
        private readonly TransformData[] _buf = new TransformData[ShowcaseBatchGuids.Length];
        public readonly TransformData[] InitialTransforms = new TransformData[ShowcaseBatchGuids.Length];
        public readonly TransformData[] FinalTransforms = new TransformData[ShowcaseBatchGuids.Length];
        public ulong TicksRun;
        public bool ZeroAllocVerified;
        public long SteadyBatchAllocBytes = -1;
        public bool BatchVerified;

        public void OnStart(IGameContext context)
        {
            context.World.GetTransforms(ShowcaseBatchGuids, InitialTransforms);
            // Warm up scratch buffers once in OnStart so OnFixedTick measures steady-state 0-byte calls.
            context.World.GetTransforms(ShowcaseBatchGuids, _buf);
            context.World.SetTransforms(ShowcaseBatchGuids, _buf);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (TicksRun == 0)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10; ++i)
                {
                    context.World.GetTransforms(ShowcaseBatchGuids, _buf);
                    context.World.SetTransforms(ShowcaseBatchGuids, _buf);
                }
                SteadyBatchAllocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                ZeroAllocVerified = SteadyBatchAllocBytes == 0;
            }

            context.World.GetTransforms(ShowcaseBatchGuids, _buf);
            for (int i = 0; i < _buf.Length; ++i)
            {
                _buf[i] = _buf[i] with { Position = _buf[i].Position + new Vector3(0.05f * (i + 1), 0.0f, 0.0f) };
            }
            context.World.SetTransforms(ShowcaseBatchGuids, _buf);
            Array.Copy(_buf, FinalTransforms, _buf.Length);
            TicksRun++;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            if (TicksRun > 0)
            {
                context.World.GetTransforms(ShowcaseBatchGuids, _buf);
                BatchVerified = true;
                for (int i = 0; i < _buf.Length; ++i)
                {
                    if (_buf[i] != FinalTransforms[i]) BatchVerified = false;
                }
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class DeterministicMoveModule : IGameModule
    {
        private static readonly EntityGuid Target = ShowcaseBatchGuids[0];
        public TransformData InitialTransform;
        public TransformData FinalTransform;
        public ulong TicksRun;
        public ulong UpdatesRun;
        public bool AllAlphasZero = true;

        public void OnStart(IGameContext context)
        {
            InitialTransform = context.World.GetTransform(Target);
            FinalTransform = InitialTransform;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            Vector2 axis = context.Actions.ReadAxis2D("Move");
            TransformData tr = context.World.GetTransform(Target);
            Vector3 nextPos = tr.Position + new Vector3(axis.X, 0.0f, -axis.Y) * (3.0f * fixedDeltaTime);
            FinalTransform = tr with { Position = nextPos };
            context.World.SetTransform(Target, FinalTransform);
            TicksRun++;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            UpdatesRun++;
            if (context.InterpolationAlpha != 0.0f) AllAlphasZero = false;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class MockWorld : IWorldView
    {
        public Dictionary<EntityGuid, TransformData> Entities { get; } = new();
        public bool Exists(EntityGuid entity) => Entities.ContainsKey(entity);
        public TransformData GetTransform(EntityGuid entity) => Entities[entity];
        public void SetTransform(EntityGuid entity, TransformData transform) => Entities[entity] = transform;
    }

    private sealed class MockInput : IInputState
    {
        public HashSet<KeyCode> DownKeys { get; } = new();
        public HashSet<KeyCode> PressedKeys { get; } = new();
        public HashSet<KeyCode> ReleasedKeys { get; } = new();
        public PointerButton PointerButtons { get; set; }
        public bool IsKeyDown(KeyCode key) => DownKeys.Contains(key);
        public bool WasKeyPressed(KeyCode key) => PressedKeys.Contains(key);
        public bool WasKeyReleased(KeyCode key) => ReleasedKeys.Contains(key);
        public Vector2 PointerPosition => Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => (PointerButtons & button) != 0;
        public bool IsWindowFocused => true;
    }

    private sealed class MockContext : IGameContext
    {
        public MockContext(IWorldView world, IInputState input, InputActionMap? actions = null)
        {
            World = world;
            Input = input;
            Actions = (actions ?? new InputActionMap()).CreateEvaluator(input);
        }
        public IWorldView World { get; }
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public ulong TickCount { get; set; }
        public double ElapsedFixedTime => TickCount / 60.0;
        public float InterpolationAlpha => 0.0f;
        public bool ExitRequested { get; private set; }
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }
}
