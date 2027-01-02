using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed local game host driving deterministic FixedTick, render-rate OnUpdate, actions, replay, timing, and guaranteed Vulkan teardown (Specs 0205/0207).
public static class GameHost
{
    public const int ExitOk = 0;
    public const int ExitGameplayError = 1;
    public const int ExitInitOrConfigError = 2;

    public static int Run(IGameModule module, GameHostOptions options, TextWriter? errorWriter = null) =>
        Run(module, options, out _, errorWriter);

    public static int Run(IGameModule module, GameHostOptions options, out FrameTimingSummary timing, TextWriter? errorWriter = null)
    {
        timing = default;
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
        if ((uint)options.RenderPath > (uint)RenderPath.Deferred)
        {
            err.WriteLine($"[Atlantis.GameHost] Invalid options.RenderPath value: {(uint)options.RenderPath}.");
            return ExitInitOrConfigError;
        }
        if ((uint)options.DiffuseGiMode > (uint)DiffuseGiMode.ProbeSurfel)
        {
            err.WriteLine($"[Atlantis.GameHost] Invalid options.DiffuseGiMode value: {(uint)options.DiffuseGiMode}.");
            return ExitInitOrConfigError;
        }
        if ((options.DiffuseGiMode == DiffuseGiMode.ProbeHybrid || options.DiffuseGiMode == DiffuseGiMode.ProbeSurfel) &&
            options.RenderPath != RenderPath.Deferred)
        {
            err.WriteLine(
                $"[Atlantis.GameHost] DiffuseGiMode.{options.DiffuseGiMode} requires RenderPath.Deferred (got RenderPath.{options.RenderPath}).");
            return ExitInitOrConfigError;
        }
        if ((uint)options.SpecularGiMode > (uint)SpecularGiMode.Hybrid)
        {
            err.WriteLine($"[Atlantis.GameHost] Invalid options.SpecularGiMode value: {(uint)options.SpecularGiMode}.");
            return ExitInitOrConfigError;
        }
        if ((uint)options.GiQualityTier > (uint)GiQualityTier.High)
        {
            err.WriteLine($"[Atlantis.GameHost] Invalid options.GiQualityTier value: {(uint)options.GiQualityTier}.");
            return ExitInitOrConfigError;
        }
        if (options.GiQualityTier != GiQualityTier.Default)
        {
            if (options.DiffuseGiMode != DiffuseGiMode.Legacy || options.SpecularGiMode != SpecularGiMode.Off)
            {
                err.WriteLine(
                    $"[Atlantis.GameHost] GiQualityTier.{options.GiQualityTier} cannot be combined with explicit DiffuseGiMode/SpecularGiMode.");
                return ExitInitOrConfigError;
            }
            if ((options.GiQualityTier == GiQualityTier.Medium || options.GiQualityTier == GiQualityTier.High) &&
                options.RenderPath != RenderPath.Deferred)
            {
                err.WriteLine(
                    $"[Atlantis.GameHost] GiQualityTier.{options.GiQualityTier} requires RenderPath.Deferred (got RenderPath.{options.RenderPath}).");
                return ExitInitOrConfigError;
            }
        }
        else if (options.SpecularGiMode != SpecularGiMode.Off && options.RenderPath != RenderPath.Deferred)
        {
            err.WriteLine(
                $"[Atlantis.GameHost] SpecularGiMode.{options.SpecularGiMode} requires RenderPath.Deferred (got RenderPath.{options.RenderPath}).");
            return ExitInitOrConfigError;
        }
        if (options.Headless && options.ParentWindowHandle != 0ul)
        {
            err.WriteLine("[Atlantis.GameHost] Headless mode cannot be combined with ParentWindowHandle.");
            return ExitInitOrConfigError;
        }
        if ((options.HeadlessWidth == 0u) != (options.HeadlessHeight == 0u) ||
            options.HeadlessWidth > 16384u || options.HeadlessHeight > 16384u)
        {
            err.WriteLine(
                $"[Atlantis.GameHost] Invalid Headless dimensions: {options.HeadlessWidth}x{options.HeadlessHeight}.");
            return ExitInitOrConfigError;
        }

        bool hasRecord = !string.IsNullOrWhiteSpace(options.RecordReplayPath);
        bool hasPlayback = !string.IsNullOrWhiteSpace(options.PlaybackReplayPath);
        if (hasRecord && hasPlayback)
        {
            err.WriteLine("[Atlantis.GameHost] RecordReplayPath and PlaybackReplayPath are mutually exclusive.");
            return ExitInitOrConfigError;
        }

        InputActionMap actionMap;
        try
        {
            if (options.InputActions is not null)
                actionMap = options.InputActions;
            else if (!string.IsNullOrWhiteSpace(options.InputActionsPath))
                actionMap = InputActionMap.FromJson(File.ReadAllText(options.InputActionsPath));
            else
                actionMap = new InputActionMap();
        }
        catch (Exception ex)
        {
            err.WriteLine($"[Atlantis.GameHost] Failed to load InputActionMap: {ex.Message}");
            return ExitInitOrConfigError;
        }

        InputReplayReader? replayReader = null;
        if (hasPlayback)
        {
            try
            {
                replayReader = new InputReplayReader(InputReplay.Load(options.PlaybackReplayPath!));
            }
            catch (Exception ex)
            {
                err.WriteLine($"[Atlantis.GameHost] Failed to load replay '{options.PlaybackReplayPath}': {ex.Message}");
                return ExitInitOrConfigError;
            }
        }

        FixedStepLoop loop;
        try
        {
            float fixedDt = replayReader is not null ? replayReader.FixedDeltaTime : options.FixedDeltaTime;
            loop = new FixedStepLoop(fixedDt, options.MaxFrameDelta, options.MaxFixedStepsPerFrame);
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

        // Load optional scene_components_manifest.json and prepare initial scene components before starting native host (Spec 0218 R3/R4).
        SceneComponentsManifest? componentsManifest = null;
        string? componentsRootDir = null;
        ComponentStore? initialPreparedStore = null;
        if (!TryLoadAndPrepareInitialComponents(options, err, out componentsManifest, out componentsRootDir, out initialPreparedStore))
        {
            return ExitInitOrConfigError;
        }

        // Opt-in Jolt 3D physics world created before OnStart when module implements IPhysics3DModule (Spec 0344 R4).
        Physics3DHost? physics3D = null;
        if (module is IPhysics3DModule physics3DModule)
        {
            Physics3DWorldConfig physicsCfg;
            try
            {
                physicsCfg = physics3DModule.GetPhysics3DConfig();
            }
            catch (Exception ex)
            {
                err.WriteLine($"[Atlantis.GameHost] Failed to obtain Physics3DWorldConfig: {ex.Message}");
                return ExitInitOrConfigError;
            }
            var (pHost, pErr) = Physics3DHost.Create(physicsCfg, options.SdkRoot);
            if (pHost is null)
            {
                err.WriteLine($"[Atlantis.GameHost] {pErr}");
                return ExitInitOrConfigError;
            }
            physics3D = pHost;
            if (!string.IsNullOrWhiteSpace(options.CatalogPath))
            {
                string? catDir = Path.GetDirectoryName(Path.GetFullPath(options.CatalogPath));
                if (!string.IsNullOrWhiteSpace(catDir))
                {
                    string shapeManifestCandidate = Path.Combine(catDir, "physics_shapes_manifest.json");
                    if (File.Exists(shapeManifestCandidate))
                        physics3D.DefaultShapesManifestPath = shapeManifestCandidate;
                }
            }
        }

        var (bridge, createError) = NativeRuntimeBridge.Create(options);
        if (bridge is null)
        {
            physics3D?.Dispose();
            err.WriteLine($"[Atlantis.GameHost] {createError}");
            return ExitInitOrConfigError;
        }
        if (options.PresentMode != PresentMode.Fifo)
        {
            bridge.SetPresentMode(options.PresentMode);
        }
        bridge.SetGpuTimingEnabled(options.EnableGpuTiming);

        if (replayReader is not null && replayReader.SceneGuid != options.SceneGuid)
        {
            NativeRuntimeBridge.Log(
                NativeLogLevel.Warn,
                $"[Atlantis.GameHost] Replay sceneGuid {replayReader.SceneGuid} differs from active sceneGuid {options.SceneGuid}.");
        }

        var input = new ReplayRunner.SnapshotInputState();
        IInputActions actions = actionMap.CreateEvaluator(input);
        var world = new LiveWorldView(bridge);
        var commands = new EntityCommandBuffer();
        var animations = new LiveAnimationView(bridge);
        var hud = new LiveHudView(bridge);
        var ui = new LiveUiView(bridge);
        var decals = new LiveDecalView(bridge);
        var water = new LiveWaterView(bridge);
        var terrainBlend = new LiveTerrainBlendView(bridge);
        var foliage = new LiveFoliageFieldView(bridge);
        var lod = new LiveLodView(bridge);
        var vfx = new LiveVfxView(bridge);
        var lights = new LiveLightView(bridge);
        var wind = new LiveWindView(bridge);
        var audio = new LiveAudioView(bridge);
        var scenes = new LiveSceneManager(bridge);
        string saveDir = string.IsNullOrWhiteSpace(options.SaveDirectory)
            ? FileSaveStore.ResolveDefaultDirectory(options.ApplicationName)
            : options.SaveDirectory;
        var saves = new FileSaveStore(saveDir);
        var components = new ComponentStore();
        if (initialPreparedStore is not null) components.SwapFrom(initialPreparedStore);
        var events = new EventBus();
        var assets = new LiveAssetLoader(bridge);
        bool wantsProfile = !string.IsNullOrWhiteSpace(options.ProfileReportPath);
        if (wantsProfile && module is SystemGameModule sysMod && sysMod.Profiler is null)
            sysMod.Profiler = new GameplayProfiler();
        PlaytestTrace? activeTrace = !string.IsNullOrWhiteSpace(options.PlaytestTracePath) || options.FailOnAssertionFailure
            ? new PlaytestTrace() : null;
        IPlaytestTrace traceView = activeTrace is not null ? activeTrace : EmptyPlaytestTrace.Instance;
        var diagnostics = new LiveRenderDiagnostics(bridge, options.PresentMode, hud, decals, water, vfx, lights);
        var context = new LiveGameContext(bridge, world, commands, animations, hud, ui, decals, water, terrainBlend, foliage, lod, vfx, lights, wind, physics3D, audio, scenes, saves, input, actions, components, events, assets, traceView, diagnostics, loop);
        InputReplayWriter? replayWriter = hasRecord ? new InputReplayWriter(options.SceneGuid, loop.FixedDeltaTime) : null;

        int exitCode = ExitOk;
        bool started = false;
        bool inShutdown = false;
        ulong framesRun = 0;
        long managedTickTicks = 0;
        long managedUpdateTicks = 0;
        long nativeFrameTicks = 0;
        long loopAllocatedBytes = 0;
        int gc0Delta = 0;
        int gc1Delta = 0;
        int gc2Delta = 0;
        var frameHistogram = new FrameTimeHistogram();
        var gpuHistogram = new FrameTimeHistogram();
        double gpuFrameSumMs = 0.0;
        ulong gpuFrameSamples = 0;
        double cpuRecordSubmitSumMs = 0.0;
        double presentWaitSumMs = 0.0;
        ulong renderStatsSamples = 0;
        RenderFrameStats lastRenderStats = RenderFrameStats.Empty;
        uint peakMainPassDraws = 0;
        uint peakSubmittedDrawItems = 0;
        double preLoopProcessAgeMs = 0.0;
        try
        {
            using Process proc = Process.GetCurrentProcess();
            preLoopProcessAgeMs = Math.Max(0.0, (DateTime.UtcNow - proc.StartTime.ToUniversalTime()).TotalMilliseconds);
        }
        catch { }
        long preLoopAnchorTimestamp = Stopwatch.GetTimestamp();
        double startupMs = 0.0;
        bool startupRecorded = false;

        try
        {
            started = true;
            try
            {
                InputSnapshot initialSnap = replayReader is not null
                    ? InputSnapshot.Empty
                    : bridge.PollInput(consumeEdges: false);
                input.Update(in initialSnap);
                activeTrace?.SetClock(loop.TickCount, loop.ElapsedFixedTime);
                module.OnStart(context);
                bridge.ApplyWorldCommands();
                if (!scenes.HasPendingTransition) commands.Flush(world, components);
                ApplyPendingSceneTransitions(module, context, bridge, world, commands, scenes, hud, decals, water, lights, components, events, loop,
                    physics3D, options.SdkRoot, componentsManifest, componentsRootDir, options.ComponentBinders, err, ref exitCode);
                if (exitCode == ExitOk && !context.ExitRequested) physics3D?.FlushInitialCommands();
            }
            catch (Exception ex)
            {
                ReportException("OnStart", ex, err);
                exitCode = ExitGameplayError;
            }

            bridge.ResetTimingCounters();
            physics3D?.ResetTimingCounters();
            long allocBeforeLoop = GC.GetTotalAllocatedBytes(false);
            int gc0Before = GC.CollectionCount(0);
            int gc1Before = GC.CollectionCount(1);
            int gc2Before = GC.CollectionCount(2);
            long previousTimestamp = Stopwatch.GetTimestamp();
            double invFreq = 1.0 / Stopwatch.Frequency;
            double ticksToMsLoop = 1000.0 * invFreq;
            ulong playbackTick = 0;
            bool hostPaused = false;

            while (exitCode == ExitOk && !context.ExitRequested && bridge.ShouldContinue)
            {
                long frameStartTimestamp = Stopwatch.GetTimestamp();
                if (options.MaxFrames.HasValue && (options.MaxFrames.Value <= 0 || framesRun >= (ulong)options.MaxFrames.Value))
                {
                    bridge.RequestClose();
                    break;
                }

                // Observe native pause/resume and Android surface availability (Spec 0235 R3).
                NativeLifecycleFlags lcFlags = bridge.GetLifecycleState();
                bool isPaused = (lcFlags & NativeLifecycleFlags.Paused) != 0;
                bool isSurfaceReady = (lcFlags & NativeLifecycleFlags.SurfaceReady) != 0;
                if (isPaused && !hostPaused)
                {
                    hostPaused = true;
                    input.ClearTouches();
                    try
                    {
                        context.SyncTraceClock();
                        module.OnPause(context);
                    }
                    catch (Exception ex)
                    {
                        ReportException("OnPause", ex, err);
                        exitCode = ExitGameplayError;
                        bridge.RequestClose();
                        break;
                    }
                }
                else if (!isPaused && hostPaused)
                {
                    hostPaused = false;
                    loop.ResetAccumulator();
                    previousTimestamp = Stopwatch.GetTimestamp();
                    try
                    {
                        context.SyncTraceClock();
                        module.OnResume(context);
                    }
                    catch (Exception ex)
                    {
                        ReportException("OnResume", ex, err);
                        exitCode = ExitGameplayError;
                        bridge.RequestClose();
                        break;
                    }
                }

                if (hostPaused || (!isSurfaceReady && !options.Headless && replayReader is null))
                {
                    try
                    {
                        nativeFrameTicks += bridge.RunFrameTimed();
                    }
                    catch (Exception ex)
                    {
                        ReportException("RunFrame", ex, err);
                        exitCode = ExitGameplayError;
                        break;
                    }
                    Thread.Sleep(16);
                    continue;
                }

                // Budgeted between-frame async asset commit (0 P/Invoke crossings when no loads are in flight, Spec 0232 R2).
                assets.PumpIfInFlight(options.MaxAssetCommitsPerFrame);

                if (replayReader is not null)
                {
                    if (playbackTick >= replayReader.TickCount)
                    {
                        bridge.RequestClose();
                        break;
                    }

                    ulong currentTick = playbackTick++;
                    InputSnapshot snap = replayReader.SampleTick(currentTick);
                    input.UpdateTouchesFromReader(replayReader);
                    if (input.TouchCount > 0)
                    {
                        (uint vw, uint vh) = bridge.GetViewportExtent();
                        input.SetViewportSize(vw, vh);
                    }
                    context.SetInterpolationAlpha(0.0f);

                    RunFixedTickPhase(module, context, bridge, world, commands, scenes, components, events, input, loop, physics3D, in snap, ref managedTickTicks, err, ref exitCode);
                    if (exitCode == ExitOk && !context.ExitRequested)
                        ApplyPendingSceneTransitions(module, context, bridge, world, commands, scenes, hud, decals, water, lights, components, events, loop,
                            physics3D, options.SdkRoot, componentsManifest, componentsRootDir, options.ComponentBinders, err, ref exitCode);
                    if (exitCode != ExitOk || context.ExitRequested)
                    {
                        bridge.RequestClose();
                        break;
                    }

                    RunUpdatePhase(module, context, bridge, world, commands, scenes, components, loop.FixedDeltaTime, ref managedUpdateTicks, err, ref exitCode);
                    if (exitCode == ExitOk && !context.ExitRequested)
                        ApplyPendingSceneTransitions(module, context, bridge, world, commands, scenes, hud, decals, water, lights, components, events, loop,
                            physics3D, options.SdkRoot, componentsManifest, componentsRootDir, options.ComponentBinders, err, ref exitCode);
                }
                else
                {
                    long nowTimestamp = Stopwatch.GetTimestamp();
                    double deltaSeconds = (nowTimestamp - previousTimestamp) * invFreq;
                    previousTimestamp = nowTimestamp;
                    double clampedDelta = (double.IsFinite(deltaSeconds) && deltaSeconds > 0.0)
                        ? Math.Min(deltaSeconds, loop.MaxFrameDelta)
                        : 0.0;

                    int steps = loop.Advance(clampedDelta);
                    if (framesRun == 0 && steps == 0)
                    {
                        // Guarantee at least one initial tick on frame 0 so deterministic short runs execute OnFixedTick.
                        steps = 1;
                    }

                    for (int step = 0; step < steps && exitCode == ExitOk && !context.ExitRequested; ++step)
                    {
                        ulong tickIndex = loop.TickCount;
                        RunLiveFixedTickPhase(module, context, bridge, world, commands, scenes, components, events, input, loop, physics3D, replayWriter, tickIndex, step == 0,
                            ref managedTickTicks, err, ref exitCode);
                        if (exitCode == ExitOk && !context.ExitRequested && scenes.HasPendingTransition)
                        {
                            ApplyPendingSceneTransitions(module, context, bridge, world, commands, scenes, hud, decals, water, lights, components, events, loop,
                                physics3D, options.SdkRoot, componentsManifest, componentsRootDir, options.ComponentBinders, err, ref exitCode);
                            break;
                        }
                    }

                    if (exitCode != ExitOk || context.ExitRequested)
                    {
                        bridge.RequestClose();
                        break;
                    }

                    float alpha = Math.Clamp((float)(loop.Accumulator / loop.FixedDeltaTime), 0.0f, 0.999999f);
                    context.SetInterpolationAlpha(alpha);
                    RunUpdatePhase(module, context, bridge, world, commands, scenes, components, (float)clampedDelta, ref managedUpdateTicks, err, ref exitCode);
                    if (exitCode == ExitOk && !context.ExitRequested)
                        ApplyPendingSceneTransitions(module, context, bridge, world, commands, scenes, hud, decals, water, lights, components, events, loop,
                            physics3D, options.SdkRoot, componentsManifest, componentsRootDir, options.ComponentBinders, err, ref exitCode);
                }

                if (exitCode != ExitOk || context.ExitRequested)
                {
                    bridge.RequestClose();
                    break;
                }

                if (!bridge.ShouldContinue) break;
                try
                {
                    hud.FlushIfDirty();
                    decals.FlushIfDirty();
                    water.FlushIfDirty();
                    vfx.FlushIfDirty();
                    lights.FlushIfDirty();
                    physics3D?.FlushDebugLinesIfNeeded(bridge);
                    nativeFrameTicks += bridge.RunFrameTimed();
                    RenderFrameStats frameStats = bridge.GetRenderStats();
                    diagnostics.UpdateCachedStats(in frameStats);
                    if (frameStats.FrameIndex > lastRenderStats.FrameIndex)
                    {
                        renderStatsSamples++;
                        cpuRecordSubmitSumMs += frameStats.CpuRecordSubmitMs;
                        presentWaitSumMs += frameStats.PresentWaitMs;
                        if (frameStats.MainPassDraws > peakMainPassDraws) peakMainPassDraws = frameStats.MainPassDraws;
                        if (frameStats.SubmittedDrawItems > peakSubmittedDrawItems) peakSubmittedDrawItems = frameStats.SubmittedDrawItems;
                        if (frameStats.GpuTimingValid && frameStats.GpuFrameMs.HasValue)
                        {
                            double gpuMs = frameStats.GpuFrameMs.Value;
                            gpuHistogram.Record(gpuMs);
                            gpuFrameSumMs += gpuMs;
                            gpuFrameSamples++;
                        }
                        lastRenderStats = frameStats;
                    }
                    if (framesRun == 0)
                    {
                        (uint vw, uint vh) = bridge.GetViewportExtent();
                        input.SetViewportSize(vw, vh);
                    }
                }
                catch (Exception ex)
                {
                    ReportException("RunFrame", ex, err);
                    exitCode = ExitGameplayError;
                    break;
                }
                long frameEndTimestamp = Stopwatch.GetTimestamp();
                if (!startupRecorded)
                {
                    startupRecorded = true;
                    startupMs = preLoopProcessAgeMs + (frameEndTimestamp - preLoopAnchorTimestamp) * ticksToMsLoop;
                }
                frameHistogram.Record((frameEndTimestamp - frameStartTimestamp) * ticksToMsLoop);
                framesRun++;
            }

            loopAllocatedBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocBeforeLoop);
            gc0Delta = Math.Max(0, GC.CollectionCount(0) - gc0Before);
            gc1Delta = Math.Max(0, GC.CollectionCount(1) - gc1Before);
            gc2Delta = Math.Max(0, GC.CollectionCount(2) - gc2Before);
        }
        finally
        {
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            long peakWorkingSetBytes = ReadPeakWorkingSetBytes();
            string activeModeLabel = lastRenderStats.ActivePresentMode switch
            {
                PresentMode.Mailbox => "mailbox",
                PresentMode.Immediate => "immediate",
                _ => "fifo",
            };
            timing = new FrameTimingSummary(
                Frames: framesRun,
                FixedTicks: loop.TickCount,
                ManagedTickMs: managedTickTicks * ticksToMs,
                ManagedUpdateMs: managedUpdateTicks * ticksToMs,
                BoundaryMs: (bridge.BoundaryTicks + (physics3D?.BoundaryTicks ?? 0L)) * ticksToMs,
                BoundaryCrossings: bridge.BoundaryCrossings + (physics3D?.BoundaryCrossings ?? 0L),
                NativeFrameMs: nativeFrameTicks * ticksToMs,
                TotalAllocatedBytes: loopAllocatedBytes)
            {
                StartupMs = startupMs,
                FrameP50Ms = frameHistogram.Percentile(0.50),
                FrameP95Ms = frameHistogram.Percentile(0.95),
                FrameP99Ms = frameHistogram.Percentile(0.99),
                FrameMaxMs = frameHistogram.MaxMs,
                PeakWorkingSetBytes = peakWorkingSetBytes,
                GcGen0 = gc0Delta,
                GcGen1 = gc1Delta,
                GcGen2 = gc2Delta,
                PresentMode = activeModeLabel,
                GpuFrameMeanMs = gpuFrameSamples > 0 ? gpuFrameSumMs / gpuFrameSamples : null,
                GpuFrameP50Ms = gpuFrameSamples > 0 ? gpuHistogram.Percentile(0.50) : null,
                GpuFrameP95Ms = gpuFrameSamples > 0 ? gpuHistogram.Percentile(0.95) : null,
                CpuRecordSubmitMeanMs = renderStatsSamples > 0 ? cpuRecordSubmitSumMs / renderStatsSamples : 0.0,
                PresentWaitMeanMs = renderStatsSamples > 0 ? presentWaitSumMs / renderStatsSamples : 0.0,
                LastMainPassDraws = lastRenderStats.MainPassDraws,
                LastMainPassCulled = lastRenderStats.MainPassCulled,
                LastShadowPassDraws = lastRenderStats.ShadowPassDraws,
                LastSubmittedDrawItems = lastRenderStats.SubmittedDrawItems,
                LastUiBatchCount = lastRenderStats.UiBatchCount,
                PeakMainPassDraws = peakMainPassDraws,
                PeakSubmittedDrawItems = peakSubmittedDrawItems,
            };

            if (started && !inShutdown)
            {
                inShutdown = true;
                try
                {
                    activeTrace?.SetClock(loop.TickCount, loop.ElapsedFixedTime);
                    module.OnShutdown(context);
                }
                catch (Exception ex)
                {
                    ReportException("OnShutdown", ex, err);
                    if (exitCode == ExitOk) exitCode = ExitGameplayError;
                }
            }

            if (options.FailOnAssertionFailure && activeTrace is not null && activeTrace.FailedAssertionCount > 0 && exitCode == ExitOk)
            {
                err.WriteLine($"[Atlantis.GameHost] {activeTrace.FailedAssertionCount} playtest assertion(s) failed.");
                exitCode = ExitGameplayError;
            }

            if (exitCode == ExitOk && replayWriter is not null && hasRecord)
            {
                try
                {
                    replayWriter.Build().Save(options.RecordReplayPath!);
                }
                catch (Exception ex)
                {
                    ReportException("SaveReplay", ex, err);
                    exitCode = ExitGameplayError;
                }
            }

            if (exitCode == ExitOk && !string.IsNullOrWhiteSpace(options.TimingReportPath))
            {
                try
                {
                    timing.Save(options.TimingReportPath!);
                }
                catch (Exception ex)
                {
                    ReportException("SaveTiming", ex, err);
                    exitCode = ExitGameplayError;
                }
            }

            if (wantsProfile && module is SystemGameModule profiledMod && profiledMod.Profiler is not null)
            {
                try
                {
                    profiledMod.Profiler.BuildReport().Save(options.ProfileReportPath!);
                }
                catch (Exception ex)
                {
                    ReportException("SaveProfile", ex, err);
                    if (exitCode == ExitOk) exitCode = ExitGameplayError;
                }
            }

            if (activeTrace is not null && !string.IsNullOrWhiteSpace(options.PlaytestTracePath))
            {
                try
                {
                    activeTrace.BuildReport(options.ApplicationName, scenes.CurrentSceneGuid, loop.TickCount, exitCode)
                        .Save(options.PlaytestTracePath!);
                }
                catch (Exception ex)
                {
                    ReportException("SavePlaytestTrace", ex, err);
                    if (exitCode == ExitOk) exitCode = ExitGameplayError;
                }
            }

            // Unconditional native shutdown + destroy ensures Vulkan Validation Layers and Jolt stay leak-free.
            physics3D?.Dispose();
            bridge.Dispose();
        }

        return exitCode;
    }

    // Reads PeakWorkingSet64 on Windows and falls back to /proc/self/status VmHWM/WorkingSet64 on Linux/Android (Spec 0388 R1).
    internal static long ReadPeakWorkingSetBytes()
    {
        try
        {
            using Process proc = Process.GetCurrentProcess();
            proc.Refresh();
            if (proc.PeakWorkingSet64 > 0L)
                return proc.PeakWorkingSet64;
            long vmHwm = ReadProcSelfStatusBytes("VmHWM:");
            if (vmHwm > 0L)
                return vmHwm;
            if (proc.WorkingSet64 > 0L)
                return proc.WorkingSet64;
            return ReadProcSelfStatusBytes("VmRSS:");
        }
        catch
        {
            return 0L;
        }
    }

    private static long ReadProcSelfStatusBytes(string fieldPrefix)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/proc/self/status"))
            return 0L;
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            if (!line.StartsWith(fieldPrefix, StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> rest = line.AsSpan(fieldPrefix.Length).Trim();
            int end = 0;
            while (end < rest.Length && char.IsDigit(rest[end])) end++;
            if (end > 0 && long.TryParse(rest.Slice(0, end), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long kib) && kib > 0L)
                return kib * 1024L;
            break;
        }
        return 0L;
    }

    private static void RunFixedTickPhase(
        IGameModule module, LiveGameContext context, NativeRuntimeBridge bridge, LiveWorldView world,
        EntityCommandBuffer commands, LiveSceneManager scenes, ComponentStore components, EventBus events,
        ReplayRunner.SnapshotInputState input, FixedStepLoop loop, Physics3DHost? physics3D, in InputSnapshot snap,
        ref long managedTicks, TextWriter err, ref int exitCode)
    {
        long boundaryBefore = bridge.BoundaryTicks + (physics3D?.BoundaryTicks ?? 0L);
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            input.Update(in snap);
            events.AdvanceTick();
            context.SyncTraceClock();
            var scopedAnim = context.Animations as IAnimationTickScopedView;
            scopedAnim?.BeginFixedTick(loop.TickCount);
            try
            {
                FixedStepPhysicsDriver.RunModuleTick(module, context, world, scenes, physics3D, loop.FixedDeltaTime);
            }
            finally
            {
                scopedAnim?.EndFixedTick();
            }
            loop.RecordCompletedTick();
            if (context.Vfx is LiveVfxView liveVfx) liveVfx.EnqueueFixedStep(loop.FixedDeltaTime, loop.TickCount);
            bridge.ApplyWorldCommands();
            if (!scenes.HasPendingTransition) commands.Flush(world, components);
        }
        catch (Exception ex)
        {
            ReportException("OnFixedTick", ex, err);
            exitCode = ExitGameplayError;
        }
        finally
        {
            long boundaryAfter = bridge.BoundaryTicks + (physics3D?.BoundaryTicks ?? 0L);
            managedTicks += Math.Max(0L, (Stopwatch.GetTimestamp() - t0) - (boundaryAfter - boundaryBefore));
        }
    }

    private static void RunLiveFixedTickPhase(
        IGameModule module, LiveGameContext context, NativeRuntimeBridge bridge, LiveWorldView world,
        EntityCommandBuffer commands, LiveSceneManager scenes, ComponentStore components, EventBus events,
        ReplayRunner.SnapshotInputState input, FixedStepLoop loop, Physics3DHost? physics3D, InputReplayWriter? replayWriter,
        ulong tickIndex, bool consumeEdges, ref long managedTicks, TextWriter err, ref int exitCode)
    {
        long boundaryBefore = bridge.BoundaryTicks + (physics3D?.BoundaryTicks ?? 0L);
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            InputSnapshot snap = bridge.PollInput(consumeEdges);
            int touchCount = bridge.PollTouches(consumeEdges, input.TouchBuffer);
            input.SetTouchCount(touchCount);
            if (touchCount > 0)
            {
                (uint vw, uint vh) = bridge.GetViewportExtent();
                input.SetViewportSize(vw, vh);
            }
            replayWriter?.RecordTick(tickIndex, in snap);
            input.Update(in snap);
            events.AdvanceTick();
            context.SyncTraceClock();
            var scopedAnim = context.Animations as IAnimationTickScopedView;
            scopedAnim?.BeginFixedTick(loop.TickCount);
            try
            {
                FixedStepPhysicsDriver.RunModuleTick(module, context, world, scenes, physics3D, loop.FixedDeltaTime);
            }
            finally
            {
                scopedAnim?.EndFixedTick();
            }
            loop.RecordCompletedTick();
            if (context.Vfx is LiveVfxView liveVfx) liveVfx.EnqueueFixedStep(loop.FixedDeltaTime, loop.TickCount);
            bridge.ApplyWorldCommands();
            if (!scenes.HasPendingTransition) commands.Flush(world, components);
        }
        catch (Exception ex)
        {
            ReportException("OnFixedTick", ex, err);
            exitCode = ExitGameplayError;
        }
        finally
        {
            long boundaryAfter = bridge.BoundaryTicks + (physics3D?.BoundaryTicks ?? 0L);
            managedTicks += Math.Max(0L, (Stopwatch.GetTimestamp() - t0) - (boundaryAfter - boundaryBefore));
        }
    }

    private static void RunUpdatePhase(
        IGameModule module, LiveGameContext context, NativeRuntimeBridge bridge, LiveWorldView world,
        EntityCommandBuffer commands, LiveSceneManager scenes, ComponentStore components, float deltaTime,
        ref long managedTicks, TextWriter err, ref int exitCode)
    {
        long boundaryBefore = bridge.BoundaryTicks;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            context.SyncTraceClock();
            module.OnUpdate(context, deltaTime);
            bridge.ApplyWorldCommands();
            if (!scenes.HasPendingTransition) commands.Flush(world, components);
        }
        catch (Exception ex)
        {
            ReportException("OnUpdate", ex, err);
            exitCode = ExitGameplayError;
        }
        finally
        {
            managedTicks += Math.Max(0L, (Stopwatch.GetTimestamp() - t0) - (bridge.BoundaryTicks - boundaryBefore));
        }
    }

    private static bool TryLoadAndPrepareInitialComponents(
        GameHostOptions options,
        TextWriter err,
        out SceneComponentsManifest? manifest,
        out string? rootDir,
        out ComponentStore? preparedStore)
    {
        manifest = null;
        rootDir = null;
        preparedStore = null;

        string? manifestPath = options.ComponentsManifestPath;
        bool explicitPath = !string.IsNullOrWhiteSpace(manifestPath);
        if (!explicitPath && !string.IsNullOrWhiteSpace(options.CatalogPath))
        {
            string? catalogDir = Path.GetDirectoryName(Path.GetFullPath(options.CatalogPath));
            if (!string.IsNullOrWhiteSpace(catalogDir))
            {
                string candidate = Path.Combine(catalogDir, "scene_components_manifest.json");
                if (File.Exists(candidate)) manifestPath = candidate;
            }
        }
        if (string.IsNullOrWhiteSpace(manifestPath)) return true;

        try
        {
            string fullManifest = Path.GetFullPath(manifestPath);
            manifest = SceneComponents.LoadManifest(fullManifest);
            string cookedDir = Path.GetDirectoryName(fullManifest)!;
            rootDir = Path.GetDirectoryName(cookedDir) ?? cookedDir;
        }
        catch (Exception ex)
        {
            err.WriteLine($"[Atlantis.GameHost] [GSC006] Failed to load scene components manifest '{manifestPath}': {ex.Message}");
            return false;
        }

        PreparedSceneComponents prep = SceneComponents.PrepareFromManifest(manifest, rootDir, options.SceneGuid, options.ComponentBinders);
        if (!prep.IsOk)
        {
            foreach (SceneComponentDiagnostic d in prep.Diagnostics)
                err.WriteLine($"[Atlantis.GameHost] [{d.Code}] {d.Path}{d.Pointer}: {d.Message}");
            return false;
        }
        preparedStore = prep.Store;
        return true;
    }

    private static void ApplyPendingSceneTransitions(
        IGameModule module, LiveGameContext context, NativeRuntimeBridge bridge, LiveWorldView world,
        EntityCommandBuffer commands, LiveSceneManager scenes, LiveHudView hud, LiveDecalView decals, LiveWaterView water, LiveLightView lights, ComponentStore components,
        EventBus events, FixedStepLoop loop, Physics3DHost? physics3D, string? sdkRoot, SceneComponentsManifest? componentsManifest, string? componentsRootDir,
        SceneComponentBinderRegistry? componentBinders, TextWriter err, ref int exitCode)
    {
        const int maxChained = 4;
        int count = 0;
        while (exitCode == ExitOk && !context.ExitRequested && scenes.TryConsumePending(out AssetGuid target, out SceneTransitionKind kind))
        {
            if (++count > maxChained)
            {
                ReportException("OnSceneLoaded", new InvalidOperationException("Scene transition chain exceeded limit."), err);
                exitCode = ExitGameplayError;
                return;
            }

            AssetGuid previous = scenes.CurrentSceneGuid;

            // Step 1: Prepare target components and optional Physics3D world before invoking native scene swap (Spec 0218 R4, Spec 0344 R4).
            ComponentStore preparedStore;
            if (componentsManifest is not null && componentsRootDir is not null)
            {
                PreparedSceneComponents prep = SceneComponents.PrepareFromManifest(
                    componentsManifest, componentsRootDir, target, componentBinders);
                if (!prep.IsOk)
                {
                    string summary = $"[Atlantis.GameHost] [GSC007] Component preparation failed for transition {previous} -> {target}; keeping current scene.";
                    err.WriteLine(summary);
                    NativeRuntimeBridge.Log(NativeLogLevel.Error, summary);
                    foreach (SceneComponentDiagnostic d in prep.Diagnostics)
                    {
                        string detail = $"[Atlantis.GameHost] [{d.Code}] {d.Path}{d.Pointer}: {d.Message}";
                        err.WriteLine(detail);
                        NativeRuntimeBridge.Log(NativeLogLevel.Error, detail);
                    }
                    continue;
                }
                preparedStore = prep.Store!;
            }
            else
            {
                preparedStore = new ComponentStore();
            }

            NativePhysicsBridge? preparedPhysics = null;
            if (physics3D is not null && module is IPhysics3DModule physics3DMod)
            {
                Physics3DWorldConfig nextPhysCfg;
                try
                {
                    nextPhysCfg = physics3DMod.GetPhysics3DConfig();
                }
                catch (Exception ex)
                {
                    string msg = $"[Atlantis.GameHost] Physics3D config preparation failed ({previous} -> {target}): {ex.Message}; keeping current scene.";
                    err.WriteLine(msg);
                    NativeRuntimeBridge.Log(NativeLogLevel.Error, msg);
                    continue;
                }
                if (!Physics3DHost.TryPrepareBridge(nextPhysCfg, sdkRoot, out preparedPhysics, out string? pErr))
                {
                    string msg = $"[Atlantis.GameHost] Physics3D world preparation failed ({previous} -> {target}): {pErr}; keeping current scene.";
                    err.WriteLine(msg);
                    NativeRuntimeBridge.Log(NativeLogLevel.Error, msg);
                    continue;
                }

                // Validate target scene P2 physics hierarchy, transforms & cooked .aphysshape blobs BEFORE native swap (Spec 0350 R2).
                if (componentsManifest is not null && componentsManifest.TryGetScene(target, out SceneComponentsManifestScene targetSceneEntry))
                {
                    IReadOnlyList<Physics3DSceneDiagnostic> physDiags = Physics3DSceneSync.ValidateTransitionScene(
                        preparedPhysics!, targetSceneEntry, preparedStore, physics3D.DefaultShapesManifestPath);
                    if (physDiags.Count > 0)
                    {
                        preparedPhysics!.Dispose();
                        string summary = $"[Atlantis.GameHost] Physics3D scene validation failed ({previous} -> {target}); keeping current scene.";
                        err.WriteLine(summary);
                        NativeRuntimeBridge.Log(NativeLogLevel.Error, summary);
                        for (int di = 0; di < physDiags.Count; ++di)
                        {
                            Physics3DSceneDiagnostic pd = physDiags[di];
                            string detail = $"[Atlantis.GameHost] [{pd.Code}] entity={pd.Entity} component={pd.Component}: {pd.Message}";
                            err.WriteLine(detail);
                            NativeRuntimeBridge.Log(NativeLogLevel.Error, detail);
                        }
                        continue;
                    }
                }
            }

            // Step 2: Native transactional scene swap; discard prepared state on failure so old scene + physics stay intact.
            try
            {
                bridge.LoadScene(target);
            }
            catch (Exception ex)
            {
                preparedPhysics?.Dispose();
                string msg = $"[Atlantis.GameHost] [GSC007] Native scene swap failed ({previous} -> {target}): {ex.Message}; keeping current scene.";
                err.WriteLine(msg);
                NativeRuntimeBridge.Log(NativeLogLevel.Error, msg);
                continue;
            }

            // Step 3: Discard prior-scene commands and events, swap components & physics, refresh scene view, and invoke OnSceneLoaded.
            commands.ResetForSceneTransition();
            events.ClearAll();
            if (physics3D is not null && preparedPhysics is not null) physics3D.CommitPreparedBridge(preparedPhysics);
            components.SwapFrom(preparedStore);
            scenes.RefreshFromBridge();
            hud.Clear();
            decals.Clear();
            water.Clear();
            lights.ResetAfterSceneTransition();
            loop.ResetAccumulator();
            try
            {
                var transition = new SceneTransitionInfo(previous, scenes.CurrentSceneGuid, scenes.SceneGeneration, kind);
                module.OnSceneLoaded(context, transition);
                bridge.ApplyWorldCommands();
                if (!scenes.HasPendingTransition)
                {
                    commands.Flush(world, components);
                    physics3D?.FlushInitialCommands();
                }
            }
            catch (Exception ex)
            {
                ReportException("OnSceneLoaded", ex, err);
                exitCode = ExitGameplayError;
                return;
            }
        }

        if (exitCode == ExitOk && !context.ExitRequested && !commands.IsEmpty && !scenes.HasPendingTransition)
        {
            try
            {
                commands.Flush(world, components);
            }
            catch (Exception ex)
            {
                ReportException("FlushCommands", ex, err);
                exitCode = ExitGameplayError;
            }
        }
    }

    private static void ReportException(string phase, Exception ex, TextWriter err)
    {
        string formatted = $"[Atlantis.GameHost] Unhandled exception in {phase}: {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}";
        err.WriteLine(formatted);
        NativeRuntimeBridge.Log(NativeLogLevel.Error, formatted);
    }

    private sealed class LiveWorldView : IWorldView, IEntityLifecycleBackend
    {
        private readonly NativeRuntimeBridge _bridge;
        public LiveWorldView(NativeRuntimeBridge bridge) => _bridge = bridge;
        public bool Exists(EntityGuid entity) => _bridge.EntityExists(entity);
        public TransformData GetTransform(EntityGuid entity) => _bridge.GetTransform(entity);
        public void SetTransform(EntityGuid entity, TransformData transform) => _bridge.SetTransform(entity, transform);
        public void GetTransforms(ReadOnlySpan<EntityGuid> entities, Span<TransformData> destination) => _bridge.GetTransforms(entities, destination);
        public void SetTransforms(ReadOnlySpan<EntityGuid> entities, ReadOnlySpan<TransformData> transforms) => _bridge.SetTransforms(entities, transforms);
        public void GetEntityStates(ReadOnlySpan<EntityGuid> entities, Span<byte> outFlags, Span<TransformData> outTransforms) =>
            _bridge.GetEntityStates(entities, outFlags, outTransforms);
        public ulong GetGeneration(EntityGuid entity) => _bridge.GetEntityGeneration(entity);
        public EntityRef GetRef(EntityGuid entity) => new(entity, _bridge.GetEntityGeneration(entity));
        public bool IsAlive(EntityRef entity) => entity.IsValid && _bridge.GetEntityGeneration(entity.Guid) == entity.Generation;
        public bool IsActive(EntityGuid entity) => _bridge.IsEntityActive(entity);
        public bool IsActive(EntityRef entity) => IsAlive(entity) && _bridge.IsEntityActive(entity.Guid);
        public void SetEntityEmissive(EntityGuid entity, Vector3? linearRgb) => _bridge.SetEntityEmissive(entity, linearRgb);
        public Vector3? GetEntityEmissive(EntityGuid entity) => _bridge.GetEntityEmissive(entity);
        public bool TryGetParent(EntityGuid entity, out EntityGuid parent) => _bridge.TryGetEntityParent(entity, out parent);
        public bool SupportsBatchEntityBindings => _bridge.SupportsEntityBindingStatesBatch;
        public void GetEntityBindingStates(ReadOnlySpan<EntityGuid> entities, Span<EntityBindingState> outStates) =>
            _bridge.GetEntityBindingStates(entities, outStates);
        bool IEntityLifecycleBackend.SupportsBatchLifecycle => true;
        void IEntityLifecycleBackend.ExecuteLifecycleBatch(ReadOnlySpan<LifecycleBatchItem> items, Span<byte> outApplied) =>
            _bridge.ExecuteLifecycleBatch(items, outApplied);
        bool IEntityLifecycleBackend.TrySpawn(EntityGuid entity, in TransformData transform, AssetGuid? meshAsset, AssetGuid? materialAsset, bool active) =>
            _bridge.TrySpawnEntity(entity, in transform, meshAsset, materialAsset, active);
        bool IEntityLifecycleBackend.TrySetActive(EntityGuid entity, bool active, ulong expectedGeneration) =>
            _bridge.TrySetEntityActive(entity, active, expectedGeneration);
        bool IEntityLifecycleBackend.TryDestroy(EntityGuid entity, ulong expectedGeneration) =>
            _bridge.TryDestroyEntity(entity, expectedGeneration);
    }

    private sealed class LiveAnimationView : IAnimationView, IAnimationPoseView, IAnimationLayerView, IAnimationTickScopedView
    {
        private readonly NativeRuntimeBridge _bridge;
        private bool _inFixedTick;
        private ulong _currentTick;
        private bool _steppedInCurrentTick;
        private int _duplicateStepCount;

        public LiveAnimationView(NativeRuntimeBridge bridge) => _bridge = bridge;
        public bool SupportsPoseSubmission => _bridge.SupportsAnimationPoseSubmission;
        public bool SupportsLayeredPoses => _bridge.SupportsAnimationLayeredPoses;
        void IAnimationTickScopedView.BeginFixedTick(ulong tick) { _inFixedTick = true; _currentTick = tick; _steppedInCurrentTick = false; }
        void IAnimationTickScopedView.EndFixedTick() => _inFixedTick = false;
        public uint GetClipCount(EntityGuid entity) => _bridge.GetAnimationClipCount(entity);
        public AnimationClipInfo GetClipInfo(EntityGuid entity, uint clipIndex) => _bridge.GetAnimationClipInfo(entity, clipIndex);
        public AnimationJointInfo GetJointInfo(EntityGuid entity, uint jointIndex) => _bridge.GetAnimationJointInfo(entity, jointIndex);
        public void Play(EntityGuid entity, string clipName, bool loop = true, float speed = 1.0f, float blendDurationSeconds = 0.0f) =>
            _bridge.PlayAnimation(entity, clipName, loop, speed, blendDurationSeconds);
        public void PlayBatch(ReadOnlySpan<AnimationPlayCommand> commands) =>
            _bridge.PlayAnimationBatch(commands);
        public void SubmitPoses(ReadOnlySpan<AnimationPoseCommand> commands) =>
            _bridge.SubmitAnimationPoses(commands);
        public void SetBoneMask(uint maskId, ReadOnlySpan<float> jointWeights) =>
            _bridge.SetAnimationBoneMask(maskId, jointWeights);
        public void SubmitLayeredPoses(ReadOnlySpan<AnimationLayeredPoseCommand> commands) =>
            _bridge.SubmitAnimationLayeredPoses(commands);
        public void SetSocket(in AnimationSocketDesc desc) => _bridge.SetAnimationSocket(in desc);
        public void RemoveSocket(EntityGuid entity, string socketName) => _bridge.RemoveAnimationSocket(entity, socketName);
        public bool TryGetSocketPose(EntityGuid entity, string socketName, out AnimationSocketPose pose) =>
            _bridge.TryGetAnimationSocketPose(entity, socketName, out pose);
        public void AttachEntityToSocket(EntityGuid hostEntity, string? socketName, EntityGuid attachedEntity) =>
            _bridge.AttachEntityToAnimationSocket(hostEntity, socketName, attachedEntity);
        public void Stop(EntityGuid entity) => _bridge.StopAnimation(entity);
        public void Step(float deltaSeconds)
        {
            if (_inFixedTick)
            {
                if (_steppedInCurrentTick)
                {
                    _duplicateStepCount++;
                    NativeRuntimeBridge.Log(NativeLogLevel.Warn,
                        $"[Atlantis.Animation] Duplicate IAnimationView.Step({deltaSeconds}) suppressed on tick {_currentTick} (count={_duplicateStepCount}).");
                    return;
                }
                _steppedInCurrentTick = true;
            }
            _bridge.StepAnimations(deltaSeconds);
        }
        public AnimationState GetState(EntityGuid entity) => _bridge.GetAnimationState(entity);
        public AnimationRuntimeStats GetStats() => _bridge.GetAnimationStats();
    }

    private sealed class LiveHudView : IHudView
    {
        private readonly NativeRuntimeBridge _bridge;
        private readonly System.Collections.Generic.List<HudCommand> _commands = new();
        private bool _dirty;

        public LiveHudView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public uint ViewportWidth => _bridge.GetViewportExtent().Width;
        public uint ViewportHeight => _bridge.GetViewportExtent().Height;

        public void Clear()
        {
            if (_commands.Count > 0) _dirty = true;
            _commands.Clear();
            _dirty = true;
        }

        public void DrawRect(float x, float y, float width, float height, HudColor color)
        {
            _commands.Add(new HudCommand(HudCommandKind.FilledRect, x, y, width, height, 1.0f, color));
            _dirty = true;
        }

        public void DrawOutline(float x, float y, float width, float height, float thickness, HudColor color)
        {
            _commands.Add(new HudCommand(HudCommandKind.OutlineRect, x, y, width, height, thickness, color));
            _dirty = true;
        }

        public void DrawText(float x, float y, string text, HudColor color, float scale = 2.0f)
        {
            _commands.Add(new HudCommand(HudCommandKind.Text, x, y, 0.0f, 0.0f, scale, color, text ?? string.Empty));
            _dirty = true;
        }

        internal void FlushIfDirty()
        {
            if (!_dirty) return;
            _dirty = false;
            _bridge.SetHudCommands(_commands);
        }
    }

    private sealed class LiveAudioView : IAudioView
    {
        private readonly NativeRuntimeBridge _bridge;
        public LiveAudioView(NativeRuntimeBridge bridge) => _bridge = bridge;
        public AudioClipId LoadWav(string path) => _bridge.LoadAudioWav(path);
        public void Unload(AudioClipId clip) => _bridge.UnloadAudioClip(clip);
        public void PlaySfx(AudioClipId clip, float volume = 1.0f, float pitch = 1.0f) => _bridge.PlayAudioSfx(clip, volume, pitch);
        public void PlaySfx(AudioClipId clip, float volume, float pitch, float pan) => _bridge.PlayAudioSfx(clip, volume, pitch, pan);
        public void PlayBgm(AudioClipId clip, bool loop = true, float volume = 1.0f) => _bridge.PlayAudioBgm(clip, loop, volume);
        public void StopBgm() => _bridge.StopAudioBgm();
        public void SetBusVolume(AudioBus bus, float volume) => _bridge.SetAudioBusVolume(bus, volume);
        public AudioStatus GetStatus() => _bridge.GetAudioStatus();
    }

    private sealed class LiveSceneManager : ISceneManager
    {
        private readonly NativeRuntimeBridge _bridge;
        private AssetGuid? _pendingTarget;
        private SceneTransitionKind _pendingKind;

        public LiveSceneManager(NativeRuntimeBridge bridge)
        {
            _bridge = bridge;
            RefreshFromBridge();
        }

        public AssetGuid CurrentSceneGuid { get; private set; }
        public ulong SceneGeneration { get; private set; }
        public bool HasPendingTransition => _pendingTarget.HasValue;

        public bool HasScene(AssetGuid sceneGuid) => _bridge.HasScene(sceneGuid);

        public void LoadScene(AssetGuid sceneGuid)
        {
            if (sceneGuid.IsNil || !_bridge.HasScene(sceneGuid))
                throw new ArgumentException($"Scene '{sceneGuid}' is not present in the active asset catalog.", nameof(sceneGuid));
            _pendingTarget = sceneGuid;
            _pendingKind = sceneGuid == CurrentSceneGuid ? SceneTransitionKind.Reload : SceneTransitionKind.Switch;
        }

        public void ReloadCurrentScene()
        {
            _pendingTarget = CurrentSceneGuid;
            _pendingKind = SceneTransitionKind.Reload;
        }

        internal bool TryConsumePending(out AssetGuid target, out SceneTransitionKind kind)
        {
            if (!_pendingTarget.HasValue)
            {
                target = default;
                kind = default;
                return false;
            }
            target = _pendingTarget.Value;
            kind = _pendingKind;
            _pendingTarget = null;
            return true;
        }

        internal void RefreshFromBridge()
        {
            (AssetGuid guid, ulong gen) = _bridge.GetSceneState();
            CurrentSceneGuid = guid;
            SceneGeneration = gen;
        }
    }

    private sealed class LiveAssetLoader : IAssetLoader
    {
        private readonly NativeRuntimeBridge _bridge;
        private readonly System.Collections.Generic.List<ulong> _inFlightIds = new(8);

        public LiveAssetLoader(NativeRuntimeBridge bridge) => _bridge = bridge;

        public AssetLoadHandle LoadMeshAsync(AssetGuid meshGuid, bool cancelOnSceneSwitch = true) =>
            Enqueue(meshGuid, AssetLoadKind.Mesh, cancelOnSceneSwitch);

        public AssetLoadHandle LoadMaterialAsync(AssetGuid materialGuid, bool cancelOnSceneSwitch = true) =>
            Enqueue(materialGuid, AssetLoadKind.Material, cancelOnSceneSwitch);

        public AssetLoadHandle PreloadSceneAsync(AssetGuid sceneGuid) =>
            Enqueue(sceneGuid, AssetLoadKind.Scene, cancelOnSceneSwitch: false);

        public AssetLoadStatus GetStatus(AssetLoadHandle handle) =>
            handle.Id == 0UL ? AssetLoadStatus.Invalid : _bridge.GetAsyncAssetStatus(handle.Id);

        public bool Cancel(AssetLoadHandle handle)
        {
            if (handle.Id == 0UL) return false;
            bool ok = _bridge.CancelAsyncAssetLoad(handle.Id);
            if (ok) RemoveInFlight(handle.Id);
            return ok;
        }

        public bool Release(AssetLoadHandle handle)
        {
            if (handle.Id == 0UL) return false;
            bool ok = _bridge.ReleaseAsyncAsset(handle.Id);
            RemoveInFlight(handle.Id);
            return ok;
        }

        public bool IsResident(AssetGuid assetGuid, AssetLoadKind kind) =>
            _bridge.IsAssetResident(assetGuid, kind);

        public int Pump(int maxCommits = 4)
        {
            uint budget = maxCommits <= 0 ? 0u : (uint)maxCommits;
            uint committed = _bridge.PumpAsyncAssetLoads(budget);
            PruneCompletedInFlight();
            return (int)committed;
        }

        internal void PumpIfInFlight(int maxCommits)
        {
            if (_inFlightIds.Count == 0) return;
            _ = Pump(maxCommits);
        }

        private AssetLoadHandle Enqueue(AssetGuid guid, AssetLoadKind kind, bool cancelOnSceneSwitch)
        {
            if (guid.IsNil) throw new ArgumentException("Asset GUID must not be nil.", nameof(guid));
            ulong id = _bridge.BeginAsyncAssetLoad(guid, kind, cancelOnSceneSwitch);
            _inFlightIds.Add(id);
            return new AssetLoadHandle(id, guid, kind);
        }

        private void RemoveInFlight(ulong id)
        {
            for (int i = _inFlightIds.Count - 1; i >= 0; --i)
            {
                if (_inFlightIds[i] == id) _inFlightIds.RemoveAt(i);
            }
        }

        private void PruneCompletedInFlight()
        {
            for (int i = _inFlightIds.Count - 1; i >= 0; --i)
            {
                AssetLoadStatus st = _bridge.GetAsyncAssetStatus(_inFlightIds[i]);
                if (st != AssetLoadStatus.Pending && st != AssetLoadStatus.Loading) _inFlightIds.RemoveAt(i);
            }
        }
    }

    private sealed class LiveGameContext : IGameContext, IPhysics3DTickHost
    {
        private readonly NativeRuntimeBridge _bridge;
        private readonly Physics3DHost? _physics3D;
        private readonly FixedStepLoop _loop;

        public LiveGameContext(NativeRuntimeBridge bridge, IWorldView world, IEntityCommands commands, IAnimationView animations, IHudView hud, IUiView ui, IDecalView decals, IWaterView water, ITerrainBlendView terrainBlend, IFoliageFieldView foliage, ILodView lod, IVfxView vfx, ILightView lights, IWindView wind, Physics3DHost? physics3D, IAudioView audio, ISceneManager scenes, ISaveStore saves, IInputState input, IInputActions actions, ComponentStore components, IEventBus events, IAssetLoader assets, IPlaytestTrace trace, IRenderDiagnostics diagnostics, FixedStepLoop loop)
        {
            _bridge = bridge;
            _physics3D = physics3D;
            World = world;
            Commands = commands;
            Animations = animations;
            Hud = hud;
            Ui = ui;
            Decals = decals;
            Water = water;
            TerrainBlend = terrainBlend;
            Foliage = foliage;
            Lod = lod;
            Vfx = vfx;
            Lights = lights;
            Wind = wind;
            Physics3D = physics3D is not null ? physics3D : DisabledPhysics3DView.Instance;
            Audio = audio;
            Scenes = scenes;
            Saves = saves;
            Input = input;
            Actions = actions;
            Components = components;
            Events = events;
            Assets = assets;
            Trace = trace;
            Diagnostics = diagnostics;
            _loop = loop;
        }

        public bool ExitRequested { get; private set; }
        public IWorldView World { get; }
        public IEntityCommands Commands { get; }
        public IAnimationView Animations { get; }
        public IHudView Hud { get; }
        public IUiView Ui { get; }
        public IDecalView Decals { get; }
        public IWaterView Water { get; }
        public ITerrainBlendView TerrainBlend { get; }
        public IFoliageFieldView Foliage { get; }
        public ILodView Lod { get; }
        public IVfxView Vfx { get; }
        public ILightView Lights { get; }
        public IWindView Wind { get; }
        public IPhysics3DView Physics3D { get; }
        public IAudioView Audio { get; }
        public ISceneManager Scenes { get; }
        public ISaveStore Saves { get; }
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public ComponentStore Components { get; }
        public IEventBus Events { get; }
        public IAssetLoader Assets { get; }
        public IPlaytestTrace Trace { get; }
        public IRenderDiagnostics Diagnostics { get; }
        bool IPhysics3DTickHost.IsExitRequested => ExitRequested;
        void IPhysics3DTickHost.ExecutePhysics3DStepIfPending() => _physics3D?.ExecuteTickStepIfPending();
        internal void SyncTraceClock() { if (Trace is PlaytestTrace pt) pt.SetClock(_loop.TickCount, _loop.ElapsedFixedTime); }
        public ulong TickCount => _loop.TickCount;
        public double ElapsedFixedTime => _loop.ElapsedFixedTime;
        public float InterpolationAlpha { get; private set; }

        internal void SetInterpolationAlpha(float alpha) => InterpolationAlpha = alpha;

        public void RequestExit()
        {
            ExitRequested = true;
            _bridge.RequestClose();
        }

        public void LogInfo(string message) => NativeRuntimeBridge.Log(NativeLogLevel.Info, message);
        public void LogError(string message) => NativeRuntimeBridge.Log(NativeLogLevel.Error, message);
    }

    private sealed class LiveUiView : IUiView
    {
        private readonly NativeRuntimeBridge _bridge;

        public LiveUiView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public uint ViewportWidth => _bridge.GetViewportExtent().Width;
        public uint ViewportHeight => _bridge.GetViewportExtent().Height;
        public Atlantis.Ui.Core.Layout.SafeAreaInsets SafeArea => _bridge.GetSafeAreaInsets();
        public uint UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) =>
            _bridge.UploadUiTextureRgba8(width, height, rgbaPixels, nearestFilter);
        public bool ReleaseTexture(uint handle) => _bridge.ReleaseUiTexture(handle);
        public void Submit(Atlantis.Ui.Core.Runtime.UiBatchFrame frame) => _bridge.SubmitUiBatches(frame);
        public void Clear() => _bridge.SubmitUiBatches(null);
        public void SetSafeAreaOverride(Atlantis.Ui.Core.Layout.SafeAreaInsets? insets) => _bridge.SetSafeAreaInsetsOverride(insets);
    }

    private sealed class LiveDecalView : IDecalView
    {
        private const int MaxSupportedDecals = 2048;
        private readonly NativeRuntimeBridge _bridge;
        private NativeProjectedDecal[] _buffer = new NativeProjectedDecal[64];
        private NativePbrDecalV1[] _pbrBuffer = new NativePbrDecalV1[64];
        private int _count;
        private int _pbrCount;
        private bool _dirty;
        private bool _pbrDirty;
        private bool _submittedNonEmpty;
        private bool _pbrSubmittedNonEmpty;

        public LiveDecalView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public int MaxDecals => MaxSupportedDecals;
        public int Count => _count;
        public int PbrCount => _pbrCount;

        public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) =>
            _bridge.UploadDecalTextureRgba8(width, height, rgbaPixels, nearestFilter, DecalColorSpace.Srgb);

        public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter, DecalColorSpace colorSpace) =>
            _bridge.UploadDecalTextureRgba8(width, height, rgbaPixels, nearestFilter, colorSpace);

        public bool ReleaseTexture(DecalTextureHandle handle) =>
            _bridge.ReleaseDecalTexture(handle);

        public void Clear()
        {
            if (_count > 0 || _submittedNonEmpty) _dirty = true;
            _count = 0;
        }

        public void Draw(in ProjectedDecal decal)
        {
            if (_count >= MaxSupportedDecals)
                throw new InvalidOperationException($"Projected decal count exceeded limit ({MaxSupportedDecals}).");
            if (_count == _buffer.Length)
            {
                int nextLen = Math.Min(MaxSupportedDecals, _buffer.Length * 2);
                Array.Resize(ref _buffer, nextLen);
            }
            _buffer[_count++] = NativeProjectedDecal.From(in decal);
            _dirty = true;
        }

        public void ClearPbr()
        {
            if (_pbrCount > 0 || _pbrSubmittedNonEmpty) _pbrDirty = true;
            _pbrCount = 0;
        }

        public void DrawPbr(in PbrDecal decal)
        {
            if (_pbrCount >= MaxSupportedDecals)
                throw new InvalidOperationException($"PBR decal count exceeded limit ({MaxSupportedDecals}).");
            if (_pbrCount == _pbrBuffer.Length)
            {
                int nextLen = Math.Min(MaxSupportedDecals, _pbrBuffer.Length * 2);
                Array.Resize(ref _pbrBuffer, nextLen);
            }
            _pbrBuffer[_pbrCount++] = NativePbrDecalV1.From(in decal);
            _pbrDirty = true;
        }

        internal void FlushIfDirty()
        {
            if (_dirty)
            {
                _dirty = false;
                _submittedNonEmpty = _count > 0;
                _bridge.SetProjectedDecals(_count == 0 ? ReadOnlySpan<NativeProjectedDecal>.Empty : _buffer.AsSpan(0, _count));
            }
            if (_pbrDirty)
            {
                _pbrDirty = false;
                _pbrSubmittedNonEmpty = _pbrCount > 0;
                _bridge.SetPbrDecals(_pbrCount == 0 ? ReadOnlySpan<NativePbrDecalV1>.Empty : _pbrBuffer.AsSpan(0, _pbrCount));
            }
        }
    }

    private sealed class LiveWaterView : IWaterView
    {
        private const int MaxSupportedWaterSurfaces = 16;
        private readonly NativeRuntimeBridge _bridge;
        private readonly NativeWaterSurface[] _buffer = new NativeWaterSurface[MaxSupportedWaterSurfaces];
        private readonly NativeWaterSurfaceV2[] _bufferV2 = new NativeWaterSurfaceV2[MaxSupportedWaterSurfaces];
        private readonly NativeWaterSurfaceV3[] _bufferV3 = new NativeWaterSurfaceV3[MaxSupportedWaterSurfaces];
        private int _count;
        private bool _dirty;
        private bool _submittedNonEmpty;

        public LiveWaterView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public int MaxWaterSurfaces => MaxSupportedWaterSurfaces;
        public int Count => _count;

        public void Clear()
        {
            if (_count > 0 || _submittedNonEmpty) _dirty = true;
            _count = 0;
        }

        public void Draw(in WaterSurface surface)
        {
            if (_count >= MaxSupportedWaterSurfaces)
                throw new InvalidOperationException($"Water surface count exceeded limit ({MaxSupportedWaterSurfaces}).");
            if (_bridge.SupportsWaterV3)
                _bufferV3[_count++] = NativeWaterSurfaceV3.From(in surface);
            else if (_bridge.SupportsWaterReflectionsAndContactShadows)
                _bufferV2[_count++] = NativeWaterSurfaceV2.From(in surface);
            else
                _buffer[_count++] = NativeWaterSurface.From(in surface);
            _dirty = true;
        }

        public uint RegisterTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool generateMips = true) =>
            _bridge.RegisterWaterTextureRgba8(width, height, rgbaPixels, generateMips);

        public bool ReleaseTexture(uint handle) => _bridge.ReleaseWaterTexture(handle);

        internal void FlushIfDirty()
        {
            if (!_dirty) return;
            _dirty = false;
            _submittedNonEmpty = _count > 0;
            if (_bridge.SupportsWaterV3)
                _bridge.SetWaterSurfacesV3(_count == 0 ? ReadOnlySpan<NativeWaterSurfaceV3>.Empty : _bufferV3.AsSpan(0, _count));
            else if (_bridge.SupportsWaterReflectionsAndContactShadows)
                _bridge.SetWaterSurfacesV2(_count == 0 ? ReadOnlySpan<NativeWaterSurfaceV2>.Empty : _bufferV2.AsSpan(0, _count));
            else
                _bridge.SetWaterSurfaces(_count == 0 ? ReadOnlySpan<NativeWaterSurface>.Empty : _buffer.AsSpan(0, _count));
        }
    }

    private sealed class LiveTerrainBlendView : ITerrainBlendView
    {
        private readonly NativeRuntimeBridge _bridge;
        private bool _active;

        public LiveTerrainBlendView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public bool IsActive => _active;

        public void SetBaseBlend(in TerrainBaseBlend config, ReadOnlySpan<byte> heightMaskRgba8, ReadOnlySpan<byte> albedoSrgbRgba8)
        {
            _bridge.SetTerrainBaseBlend(in config, heightMaskRgba8, albedoSrgbRgba8);
            _active = _bridge.SupportsTerrainBaseBlend;
        }

        public void Clear()
        {
            _bridge.ClearTerrainBaseBlend();
            _active = false;
        }
    }

    private sealed class LiveFoliageFieldView : IFoliageFieldView
    {
        private readonly NativeRuntimeBridge _bridge;
        private bool _active;

        public LiveFoliageFieldView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public bool IsActive => _active;

        public void SetFoliageField(in FoliageFieldConfig config, ReadOnlySpan<byte> heightMaskRgba8,
                                    ReadOnlySpan<byte> densityRgba8, ReadOnlySpan<byte> groundAlbedoSrgbRgba8)
        {
            _bridge.SetFoliageField(in config, heightMaskRgba8, densityRgba8, groundAlbedoSrgbRgba8);
            _active = _bridge.SupportsFoliageScatter;
        }

        public void Clear()
        {
            _bridge.ClearFoliageField();
            _active = false;
        }
    }

    private sealed class LiveLodView : ILodView
    {
        private readonly NativeRuntimeBridge _bridge;

        public LiveLodView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public bool RegisterMeshGroup(in MeshLodGroupDesc group) => _bridge.RegisterMeshLodGroup(in group);

        public bool UnregisterMeshGroup(AssetGuid baseMeshGuid) => _bridge.UnregisterMeshLodGroup(baseMeshGuid);

        public void SetGlobalBias(float lodBias, int forcedLod = -1) => _bridge.SetGlobalLodBias(lodBias, forcedLod);

        public LodStats GetStats() => _bridge.GetLodStats();
    }

    private sealed class LiveVfxView : IVfxView
    {
        private const int MaxBufferedCommands = 4096;
        private readonly NativeRuntimeBridge _bridge;
        private NativeVfxCommand[] _commands = new NativeVfxCommand[64];
        private readonly NativeVfxCommand[] _singleCmd = new NativeVfxCommand[1];
        private readonly NativeVfxCommandResult[] _singleResult = new NativeVfxCommandResult[1];
        private int _count;
        private uint _sequence;
        private ulong _currentFixedTick;
        private int _registeredProgramCount;

        public LiveVfxView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public VfxProgramHandle RegisterProgramAvfx(ReadOnlySpan<byte> avfxBytes)
        {
            uint handle = _bridge.RegisterVfxProgramAvfx(avfxBytes);
            if (handle != 0u) _registeredProgramCount++;
            return new VfxProgramHandle(handle);
        }

        public VfxProgramHandle RegisterProgramAsset(AssetGuid vfxAssetGuid)
        {
            uint handle = _bridge.RegisterVfxProgramAsset(vfxAssetGuid);
            if (handle != 0u) _registeredProgramCount++;
            return new VfxProgramHandle(handle);
        }

        public bool ReleaseProgram(VfxProgramHandle handle)
        {
            FlushIfDirty();
            bool ok = _bridge.ReleaseVfxProgram(handle.Value);
            if (ok && _registeredProgramCount > 0) _registeredProgramCount--;
            return ok;
        }

        public VfxTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) =>
            new(_bridge.UploadVfxTextureRgba8(width, height, rgbaPixels, nearestFilter));

        public bool ReleaseTexture(VfxTextureHandle handle) =>
            _bridge.ReleaseVfxTexture(handle.Value);

        public VfxInstanceHandle PlayOneShot(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) =>
            PlayImmediate(looping: false, program, position, normal, scale, seed);

        public VfxInstanceHandle PlayLooping(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) =>
            PlayImmediate(looping: true, program, position, normal, scale, seed);

        private VfxInstanceHandle PlayImmediate(bool looping, VfxProgramHandle program, Vector3 position, Vector3 normal, float scale, uint? seed)
        {
            if (!program.IsValid) return VfxInstanceHandle.Invalid;
            FlushIfDirty();
            _singleCmd[0] = NativeVfxCommand.CreatePlay(looping, program.Value, position, normal, scale, seed, _currentFixedTick, _sequence++);
            _bridge.SubmitVfxCommands(_singleCmd, _singleResult);
            return _singleResult[0].Result == 0 ? new VfxInstanceHandle(_singleResult[0].InstanceHandle) : VfxInstanceHandle.Invalid;
        }

        public void Stop(VfxInstanceHandle instance, VfxStopMode mode = VfxStopMode.Drain)
        {
            if (!instance.IsValid) return;
            Enqueue(NativeVfxCommand.CreateStop(instance.Value, mode, _currentFixedTick, _sequence++));
        }

        public void SetTransform(VfxInstanceHandle instance, Vector3 position, Vector3 normal, float scale = 1.0f)
        {
            if (!instance.IsValid) return;
            Enqueue(NativeVfxCommand.CreateSetTransform(instance.Value, position, normal, scale, _currentFixedTick, _sequence++));
        }

        public void AttachToEntity(VfxInstanceHandle instance, EntityGuid entity, Vector3 localOffset = default,
                                   float scale = 1.0f, bool followRotation = true, bool autoDrainOnDestroy = true)
        {
            if (!instance.IsValid) return;
            Enqueue(NativeVfxCommand.CreateAttachEntity(instance.Value, entity, localOffset, scale,
                followRotation, autoDrainOnDestroy, _currentFixedTick, _sequence++));
        }

        public void DetachFromEntity(VfxInstanceHandle instance)
        {
            if (!instance.IsValid) return;
            Enqueue(NativeVfxCommand.CreateDetachEntity(instance.Value, _currentFixedTick, _sequence++));
        }

        public void SetFloat(VfxInstanceHandle instance, string parameterId, float value)
        {
            if (!instance.IsValid || string.IsNullOrEmpty(parameterId)) return;
            Enqueue(NativeVfxCommand.CreateSetFloat(instance.Value, parameterId, value, _currentFixedTick, _sequence++));
        }

        public void SetColor(VfxInstanceHandle instance, string parameterId, Vector3 linearRgb)
        {
            if (!instance.IsValid || string.IsNullOrEmpty(parameterId)) return;
            Enqueue(NativeVfxCommand.CreateSetColor(instance.Value, parameterId, linearRgb, _currentFixedTick, _sequence++));
        }

        public void StepTicks(uint tickCount)
        {
            if (tickCount == 0u) return;
            Enqueue(NativeVfxCommand.CreateStepTicks(tickCount, _currentFixedTick, _sequence++));
        }

        public void ClearAll()
        {
            Enqueue(NativeVfxCommand.CreateClearAll(_currentFixedTick, _sequence++));
        }

        public VfxStats GetStats()
        {
            FlushIfDirty();
            return _bridge.GetVfxStats();
        }

        internal void EnqueueFixedStep(float fixedDeltaTime, ulong fixedTick)
        {
            _currentFixedTick = fixedTick;
            if (_registeredProgramCount <= 0 && _count == 0) return;
            Enqueue(NativeVfxCommand.CreateStepSeconds(fixedDeltaTime, fixedTick, _sequence++));
        }

        private void Enqueue(in NativeVfxCommand cmd)
        {
            if (_count >= MaxBufferedCommands) FlushIfDirty();
            if (_count == _commands.Length)
            {
                Array.Resize(ref _commands, Math.Min(MaxBufferedCommands, _commands.Length * 2));
            }
            _commands[_count++] = cmd;
        }

        internal void FlushIfDirty()
        {
            if (_count == 0) return;
            int n = _count;
            _count = 0;
            _bridge.SubmitVfxCommands(_commands.AsSpan(0, n), Span<NativeVfxCommandResult>.Empty);
        }
    }

    private sealed class LiveLightView : ILightView
    {
        private const int MaxSupportedLights = 64;
        private const int MaxSupportedAreaLights = 16;
        private readonly NativeRuntimeBridge _bridge;
        private readonly NativeDynamicLight[] _buffer = new NativeDynamicLight[MaxSupportedLights];
        private readonly NativeAreaLight[] _areaBuffer = new NativeAreaLight[MaxSupportedAreaLights];
        private int _count;
        private bool _dirty;
        private bool _submittedNonEmpty;

        public LiveLightView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public int MaxLights => MaxSupportedLights;
        public int Count => _count;

        public void Clear()
        {
            if (_count > 0 || _submittedNonEmpty) _dirty = true;
            _count = 0;
        }

        public void Submit(in DynamicLight light)
        {
            if (_count >= MaxSupportedLights)
                throw new InvalidOperationException($"Dynamic light count exceeded limit ({MaxSupportedLights}).");
            _buffer[_count++] = NativeDynamicLight.From(in light);
            _dirty = true;
        }

        public void SetAtmosphereOverride(in AtmosphereOverride atmosphere) => _bridge.SetAtmosphereOverride(in atmosphere);

        public void ClearAtmosphereOverride() => _bridge.ClearAtmosphereOverride();

        public void SetContactShadows(in ContactShadowSettings settings) => _bridge.SetContactShadows(in settings);

        public void ClearContactShadows() => _bridge.ClearContactShadows();

        public void SetAreaLights(ReadOnlySpan<AreaLight> lights)
        {
            if (lights.Length > MaxSupportedAreaLights)
                throw new InvalidOperationException($"Area light count exceeded limit ({MaxSupportedAreaLights}).");
            for (int i = 0; i < lights.Length; ++i) _areaBuffer[i] = NativeAreaLight.From(in lights[i]);
            _bridge.SetAreaLights(lights.Length == 0 ? ReadOnlySpan<NativeAreaLight>.Empty : _areaBuffer.AsSpan(0, lights.Length));
        }

        public void ClearAreaLights() => _bridge.SetAreaLights(ReadOnlySpan<NativeAreaLight>.Empty);

        public void SetColorGrading(in ColorGradingSettings settings) => _bridge.SetColorGrading(in settings);

        public void ClearColorGrading() => _bridge.ClearColorGrading();

        public void SetVolumetricFog(in VolumetricFogSettings settings) => _bridge.SetVolumetricFog(in settings);

        public void ClearVolumetricFog() => _bridge.ClearVolumetricFog();

        public void SetSkyAtmosphere(in SkyAtmosphereSettings settings) => _bridge.SetSkyAtmosphere(in settings);

        public void ClearSkyAtmosphere() => _bridge.ClearSkyAtmosphere();

        public void SetSurfaceRealism(in SurfaceRealismSettings settings) => _bridge.SetSurfaceRealism(in settings);

        public void ClearSurfaceRealism() => _bridge.ClearSurfaceRealism();

        internal void ResetAfterSceneTransition()
        {
            _count = 0;
            _dirty = false;
            _submittedNonEmpty = false;
        }

        internal void FlushIfDirty()
        {
            if (!_dirty) return;
            _dirty = false;
            _submittedNonEmpty = _count > 0;
            _bridge.SetDynamicLights(_count == 0 ? ReadOnlySpan<NativeDynamicLight>.Empty : _buffer.AsSpan(0, _count));
        }
    }

    private sealed class LiveWindView : IWindView
    {
        private readonly NativeRuntimeBridge _bridge;

        public LiveWindView(NativeRuntimeBridge bridge) => _bridge = bridge;

        public void SetGlobal(in GlobalWind wind) => _bridge.SetGlobalWind(in wind);

        public bool RegisterMeshProfile(in MeshWindProfile profile) => _bridge.RegisterMeshWindProfile(in profile);

        public bool UnregisterMeshProfile(AssetGuid baseMeshGuid) => _bridge.UnregisterMeshWindProfile(baseMeshGuid);
    }
    private sealed class LiveRenderDiagnostics : IRenderDiagnostics
    {
        private readonly NativeRuntimeBridge _bridge;
        private readonly LiveHudView _hud;
        private readonly LiveDecalView _decals;
        private readonly LiveWaterView _water;
        private readonly LiveVfxView _vfx;
        private readonly LiveLightView _lights;
        private RenderFrameStats _lastStats = RenderFrameStats.Empty;
        private PresentMode _preferredMode;

        public LiveRenderDiagnostics(NativeRuntimeBridge bridge, PresentMode initialMode, LiveHudView hud, LiveDecalView decals, LiveWaterView water, LiveVfxView vfx, LiveLightView lights)
        {
            _bridge = bridge;
            _preferredMode = initialMode;
            _hud = hud;
            _decals = decals;
            _water = water;
            _vfx = vfx;
            _lights = lights;
        }

        public RenderFrameStats LastFrameStats => _lastStats;
        public PresentMode PreferredPresentMode => _preferredMode;

        internal void UpdateCachedStats(in RenderFrameStats stats) => _lastStats = stats;

        public void SetPresentMode(PresentMode mode)
        {
            _preferredMode = mode;
            _bridge.SetPresentMode(mode);
        }

        public GiQualityTier ActiveGiQualityTier => _bridge.GetGiQualityTier();

        public bool SetGiQualityTier(GiQualityTier tier) => _bridge.TrySetGiQualityTier(tier);

        public GiDebugView ActiveGiDebugView => _bridge.GetGiDebugView();

        public bool SetGiDebugView(GiDebugView view) => _bridge.TrySetGiDebugView(view);

        public GiStats GiStats => _bridge.GetGiStats();

        public bool CaptureFramePng(string outputPath, out uint width, out uint height)
        {
            _bridge.ApplyWorldCommands();
            _hud.FlushIfDirty();
            _decals.FlushIfDirty();
            _water.FlushIfDirty();
            _vfx.FlushIfDirty();
            _lights.FlushIfDirty();
            return _bridge.TryCaptureFramePng(outputPath, out width, out height);
        }
    }
}
