using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using Atlantis.Engine;
using Atlantis.Gameplay;
using BlankProject.GameLogic;

namespace Atlantis.Engine.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: Atlantis.Engine.Tests <fixed-step|game-module|live-clean|live-exception> [--catalog ...] [--scene-guid ...] [--shader-manifest ...] [--env ...] [--env-meta ...]");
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
                case "live-clean":
                    TestLiveHostCleanRun(opts);
                    break;
                case "live-exception":
                    TestLiveHostExceptionTeardown(opts);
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
        // Pure-managed GameLogic movement and Escape exit check via mock IGameContext.
        var world = new MockWorld();
        world.Entities[GameModule.CubeEntity] = TransformData.Identity;
        var input = new MockInput();
        var ctx = new MockContext(world, input);
        var module = new GameModule();

        module.OnStart(ctx);
        input.DownKeys.Add(KeyCode.D);
        input.DownKeys.Add(KeyCode.W);
        module.OnFixedTick(ctx, 1.0f / 60.0f);

        TransformData moved = world.Entities[GameModule.CubeEntity];
        Assert(moved.Position.X > 0.03f, $"expected +X movement with D held, got {moved.Position.X}");
        Assert(moved.Position.Z < -0.03f, $"expected -Z movement with W held, got {moved.Position.Z}");
        Assert(moved.EulerAnglesRadians.Y > 0.005f, "expected gentle idle yaw advance");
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

    private static void TestLiveHostCleanRun(Dictionary<string, string> opts)
    {
        string catalog = opts["--catalog"];
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        string shaderManifest = opts["--shader-manifest"];
        string env = opts["--env"];
        string envMeta = opts["--env-meta"];

        // 1. Invalid options must return exit code 2 without creating a runtime.
        using (var err = new StringWriter())
        {
            int badRc = GameHost.Run(new CountingModule(), new GameHostOptions(), err);
            Assert(badRc == GameHost.ExitInitOrConfigError, $"expected exit 2 on invalid options, got {badRc}");
        }

        // 2. Clean short Vulkan run verifying OnStart -> OnFixedTick -> Transform update -> OnShutdown -> exit 0.
        var cleanModule = new CountingModule();
        var cleanOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis Engine Clean Test",
            CatalogPath = catalog,
            SceneGuid = sceneGuid,
            ShaderManifestPath = shaderManifest,
            DefaultEnvironmentPath = env,
            DefaultEnvironmentMetaPath = envMeta,
            EnableValidationLayers = true,
            MaxFrames = 4,
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(cleanModule, cleanOpts, err);
            Assert(rc == GameHost.ExitOk, $"clean run failed rc={rc}: {err}");
        }
        Assert(cleanModule.Started, "OnStart did not run");
        Assert(cleanModule.Ticks >= 1, $"expected >= 1 OnFixedTick, got {cleanModule.Ticks}");
        Assert(cleanModule.ShutdownCalled, "OnShutdown did not run");
        Assert(cleanModule.ObservedMovedX > 1.0f, $"expected cube transform update to persist, got {cleanModule.ObservedMovedX}");
    }

    private static void TestLiveHostExceptionTeardown(Dictionary<string, string> opts)
    {
        string catalog = opts["--catalog"];
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        string shaderManifest = opts["--shader-manifest"];
        string env = opts["--env"];
        string envMeta = opts["--env-meta"];

        // Uncaught C# exception in OnFixedTick must report file + line number, run OnShutdown, tear down Vulkan cleanly, and return exit 1.
        var throwingModule = new ThrowingModule();
        var throwOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis Engine Exception Test",
            CatalogPath = catalog,
            SceneGuid = sceneGuid,
            ShaderManifestPath = shaderManifest,
            DefaultEnvironmentPath = env,
            DefaultEnvironmentMetaPath = envMeta,
            EnableValidationLayers = true,
            MaxFrames = 4,
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(throwingModule, throwOpts, err);
            string diag = err.ToString();
            Assert(rc == GameHost.ExitGameplayError, $"expected exit 1 on uncaught exception, got {rc}");
            Assert(throwingModule.ShutdownCalled, "OnShutdown must still run after OnFixedTick exception");
            Assert(diag.Contains("IntentionalTickBoom", StringComparison.Ordinal), $"missing exception message in: {diag}");
            Assert(diag.Contains("Program.cs:line ", StringComparison.Ordinal),
                $"expected exact file:line C# stack trace in diagnostic output, got:\n{diag}");
        }
    }

    private sealed class CountingModule : IGameModule
    {
        private static readonly EntityGuid Node2 = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
        public bool Started;
        public int Ticks;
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

        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class ThrowingModule : IGameModule
    {
        public bool ShutdownCalled;
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => throw new InvalidOperationException("IntentionalTickBoom");
        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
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
        public bool IsKeyDown(KeyCode key) => DownKeys.Contains(key);
        public bool WasKeyPressed(KeyCode key) => PressedKeys.Contains(key);
        public bool WasKeyReleased(KeyCode key) => ReleasedKeys.Contains(key);
        public Vector2 PointerPosition => Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
    }

    private sealed class MockContext : IGameContext
    {
        public MockContext(IWorldView world, IInputState input) { World = world; Input = input; }
        public IWorldView World { get; }
        public IInputState Input { get; }
        public ulong TickCount { get; set; }
        public double ElapsedFixedTime => TickCount / 60.0;
        public bool ExitRequested { get; private set; }
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }
}
