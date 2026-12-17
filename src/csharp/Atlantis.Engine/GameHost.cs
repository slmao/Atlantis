using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed local game host driving deterministic FixedTick and guaranteed Vulkan teardown (Spec 0205 R3-R4).
public static class GameHost
{
    public const int ExitOk = 0;
    public const int ExitGameplayError = 1;
    public const int ExitInitOrConfigError = 2;

    public static int Run(IGameModule module, GameHostOptions options, TextWriter? errorWriter = null)
    {
        TextWriter err = errorWriter ?? Console.Error;
        if (module is null)
        {
            err.WriteLine("[Atlantis.GameHost] module must not be null.");
            return ExitInitOrConfigError;
        }
        if (options is null || string.IsNullOrWhiteSpace(options.CatalogPath) || options.SceneGuid.IsNil)
        {
            err.WriteLine("[Atlantis.GameHost] options.CatalogPath and non-nil options.SceneGuid are required.");
            return ExitInitOrConfigError;
        }

        FixedStepLoop loop;
        try
        {
            loop = new FixedStepLoop(options.FixedDeltaTime, options.MaxFrameDelta, options.MaxFixedStepsPerFrame);
        }
        catch (Exception ex)
        {
            err.WriteLine($"[Atlantis.GameHost] Invalid host options: {ex.Message}");
            return ExitInitOrConfigError;
        }

        try
        {
            var abi = NativeRuntimeBridge.GetAbiVersion(options.SdkRoot);
            if (abi.Major != NativeMethods.ExpectedAbiMajor || abi.Minor < NativeMethods.ExpectedAbiMinor)
            {
                err.WriteLine(
                    $"[Atlantis.GameHost] ABI mismatch: native {abi.Major}.{abi.Minor}.{abi.Patch}, expected {NativeMethods.ExpectedAbiMajor}.{NativeMethods.ExpectedAbiMinor}+.");
                return ExitInitOrConfigError;
            }
        }
        catch (Exception ex)
        {
            err.WriteLine($"[Atlantis.GameHost] Failed to load atlantis_runtime_capi: {ex.Message}");
            return ExitInitOrConfigError;
        }

        var (bridge, createError) = NativeRuntimeBridge.Create(options);
        if (bridge is null)
        {
            err.WriteLine($"[Atlantis.GameHost] {createError}");
            return ExitInitOrConfigError;
        }

        var input = new LiveInputState();
        var world = new LiveWorldView(bridge);
        var context = new LiveGameContext(bridge, world, input, loop);
        int exitCode = ExitOk;
        bool started = false;
        bool inShutdown = false;

        try
        {
            started = true;
            ExecutePhase("OnStart", () =>
            {
                input.Update(bridge.PollInput(consumeEdges: false));
                module.OnStart(context);
                bridge.ApplyWorldCommands();
            }, err, ref exitCode);

            var clock = Stopwatch.StartNew();
            double previousSeconds = clock.Elapsed.TotalSeconds;
            int framesRun = 0;

            while (exitCode == ExitOk && !context.ExitRequested && bridge.ShouldContinue)
            {
                if (options.MaxFrames.HasValue && framesRun >= options.MaxFrames.Value)
                {
                    bridge.RequestClose();
                    break;
                }

                double nowSeconds = clock.Elapsed.TotalSeconds;
                double deltaSeconds = nowSeconds - previousSeconds;
                previousSeconds = nowSeconds;

                int steps = loop.Advance(deltaSeconds);
                if (framesRun == 0 && steps == 0)
                {
                    // Guarantee at least one initial tick on frame 0 so deterministic short runs execute OnFixedTick.
                    steps = 1;
                }

                for (int step = 0; step < steps && exitCode == ExitOk && !context.ExitRequested; ++step)
                {
                    int currentStep = step;
                    ExecutePhase("OnFixedTick", () =>
                    {
                        input.Update(bridge.PollInput(consumeEdges: currentStep == 0));
                        module.OnFixedTick(context, loop.FixedDeltaTime);
                        loop.RecordCompletedTick();
                        bridge.ApplyWorldCommands();
                    }, err, ref exitCode);
                }

                if (exitCode != ExitOk || context.ExitRequested)
                {
                    bridge.RequestClose();
                    break;
                }

                if (!bridge.ShouldContinue) break;
                bridge.RunFrame();
                framesRun++;
            }
        }
        finally
        {
            if (started && !inShutdown)
            {
                inShutdown = true;
                try
                {
                    module.OnShutdown(context);
                }
                catch (Exception ex)
                {
                    ReportException("OnShutdown", ex, err);
                    if (exitCode == ExitOk) exitCode = ExitGameplayError;
                }
            }
            // Unconditional native shutdown + destroy ensures Vulkan Validation Layers stay leak-free.
            bridge.Dispose();
        }

        return exitCode;
    }

    private static void ExecutePhase(string phase, Action action, TextWriter err, ref int exitCode)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ReportException(phase, ex, err);
            exitCode = ExitGameplayError;
        }
    }

    private static void ReportException(string phase, Exception ex, TextWriter err)
    {
        string formatted = $"[Atlantis.GameHost] Unhandled exception in {phase}: {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}";
        err.WriteLine(formatted);
        NativeRuntimeBridge.Log(NativeLogLevel.Error, formatted);
    }

    private sealed class LiveWorldView : IWorldView
    {
        private readonly NativeRuntimeBridge _bridge;
        public LiveWorldView(NativeRuntimeBridge bridge) => _bridge = bridge;
        public bool Exists(EntityGuid entity) => _bridge.EntityExists(entity);
        public TransformData GetTransform(EntityGuid entity) => _bridge.GetTransform(entity);
        public void SetTransform(EntityGuid entity, TransformData transform) => _bridge.SetTransform(entity, transform);
    }

    private sealed class LiveInputState : IInputState
    {
        private NativeInputSnapshot _snap;

        public void Update(NativeInputSnapshot snap) => _snap = snap;

        public bool IsKeyDown(KeyCode key) => HasBit(_snap.KeysDown0, _snap.KeysDown1, key);
        public bool WasKeyPressed(KeyCode key) => HasBit(_snap.KeysPressed0, _snap.KeysPressed1, key);
        public bool WasKeyReleased(KeyCode key) => HasBit(_snap.KeysReleased0, _snap.KeysReleased1, key);
        public Vector2 PointerPosition => new(_snap.PointerX, _snap.PointerY);
        public Vector2 PointerDelta => new(_snap.PointerDx, _snap.PointerDy);
        public Vector2 WheelDelta => new(_snap.WheelDx, _snap.WheelDy);
        public bool IsPointerDown(PointerButton button) => ((PointerButton)_snap.PointerButtons & button) != 0;
        public bool IsWindowFocused => _snap.WindowFocused != 0;

        private static bool HasBit(ulong low, ulong high, KeyCode key)
        {
            int idx = (int)key;
            if ((uint)idx >= 128u) return false;
            return idx < 64 ? (low & (1UL << idx)) != 0 : (high & (1UL << (idx - 64))) != 0;
        }
    }

    private sealed class LiveGameContext : IGameContext
    {
        private readonly NativeRuntimeBridge _bridge;
        private readonly FixedStepLoop _loop;

        public LiveGameContext(NativeRuntimeBridge bridge, IWorldView world, IInputState input, FixedStepLoop loop)
        {
            _bridge = bridge;
            World = world;
            Input = input;
            _loop = loop;
        }

        public bool ExitRequested { get; private set; }
        public IWorldView World { get; }
        public IInputState Input { get; }
        public ulong TickCount => _loop.TickCount;
        public double ElapsedFixedTime => _loop.ElapsedFixedTime;

        public void RequestExit()
        {
            ExitRequested = true;
            _bridge.RequestClose();
        }

        public void LogInfo(string message) => NativeRuntimeBridge.Log(NativeLogLevel.Info, message);
        public void LogError(string message) => NativeRuntimeBridge.Log(NativeLogLevel.Error, message);
    }
}
