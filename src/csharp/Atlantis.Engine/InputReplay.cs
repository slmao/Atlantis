using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public readonly record struct InputReplayEvent(ulong Tick, InputSnapshot Snapshot, TouchPoint[]? Touches = null);

// Optional UI replay environment metadata (additive in atlantis.input_replay/1 header, Spec 0238 R3).
public readonly record struct UiReplayEnvironment(
    uint ViewportWidth,
    uint ViewportHeight,
    float SafeLeft = 0f,
    float SafeTop = 0f,
    float SafeRight = 0f,
    float SafeBottom = 0f,
    string Locale = "en-US",
    float Scale = 1f,
    string FontDigest = "",
    string PackageDigest = "");

// Sparse line-delimited JSON input replay (schema atlantis.input_replay/1, Spec 0207 R4).
public sealed class InputReplay
{
    public const string SchemaId = "atlantis.input_replay/1";

    public InputReplay(AssetGuid sceneGuid, float fixedDeltaTime, ulong tickCount, IReadOnlyList<InputReplayEvent> events, UiReplayEnvironment? uiEnvironment = null)
    {
        if (sceneGuid.IsNil) throw new ArgumentException("sceneGuid must be non-nil.", nameof(sceneGuid));
        if (!float.IsFinite(fixedDeltaTime) || fixedDeltaTime <= 0.0f)
            throw new ArgumentOutOfRangeException(nameof(fixedDeltaTime));
        SceneGuid = sceneGuid;
        FixedDeltaTime = fixedDeltaTime;
        TickCount = tickCount;
        Events = events ?? Array.Empty<InputReplayEvent>();
        UiEnvironment = uiEnvironment;
    }

    public AssetGuid SceneGuid { get; }
    public float FixedDeltaTime { get; }
    public ulong TickCount { get; }
    public IReadOnlyList<InputReplayEvent> Events { get; }
    public UiReplayEnvironment? UiEnvironment { get; }

    public string ToJsonLines()
    {
        var sb = new StringBuilder();
        sb.Append("{\"schema\":\"").Append(SchemaId)
          .Append("\",\"sceneGuid\":\"").Append(SceneGuid.ToString())
          .Append("\",\"fixedDeltaTime\":").Append(FixedDeltaTime.ToString("G9", CultureInfo.InvariantCulture))
          .Append(",\"tickCount\":").Append(TickCount.ToString(CultureInfo.InvariantCulture));
        if (UiEnvironment is { } u)
        {
            sb.Append(",\"uiEnv\":{\"viewport\":[").Append(u.ViewportWidth).Append(',').Append(u.ViewportHeight)
              .Append("],\"safeArea\":[").Append(Fmt(u.SafeLeft)).Append(',').Append(Fmt(u.SafeTop)).Append(',')
              .Append(Fmt(u.SafeRight)).Append(',').Append(Fmt(u.SafeBottom))
              .Append("],\"locale\":").Append(JsonSerializer.Serialize(u.Locale ?? "en-US"))
              .Append(",\"scale\":").Append(Fmt(u.Scale))
              .Append(",\"fontDigest\":").Append(JsonSerializer.Serialize(u.FontDigest ?? string.Empty))
              .Append(",\"packageDigest\":").Append(JsonSerializer.Serialize(u.PackageDigest ?? string.Empty))
              .Append('}');
        }
        sb.Append("}\n");

        foreach (InputReplayEvent ev in Events)
        {
            InputSnapshot s = ev.Snapshot;
            sb.Append("{\"tick\":").Append(ev.Tick.ToString(CultureInfo.InvariantCulture))
              .Append(",\"keysDown\":[").Append(s.KeysDown0).Append(',').Append(s.KeysDown1).Append(']')
              .Append(",\"keysPressed\":[").Append(s.KeysPressed0).Append(',').Append(s.KeysPressed1).Append(']')
              .Append(",\"keysReleased\":[").Append(s.KeysReleased0).Append(',').Append(s.KeysReleased1).Append(']')
              .Append(",\"pointer\":[")
              .Append(Fmt(s.PointerPosition.X)).Append(',').Append(Fmt(s.PointerPosition.Y)).Append(',')
              .Append(Fmt(s.PointerDelta.X)).Append(',').Append(Fmt(s.PointerDelta.Y)).Append(']')
              .Append(",\"wheel\":[").Append(Fmt(s.WheelDelta.X)).Append(',').Append(Fmt(s.WheelDelta.Y)).Append(']')
              .Append(",\"buttons\":").Append((byte)s.PointerButtons)
              .Append(",\"focused\":").Append(s.WindowFocused ? "true" : "false");
            if (ev.Touches is { Length: > 0 })
            {
                sb.Append(",\"touches\":[");
                for (int ti = 0; ti < ev.Touches.Length; ++ti)
                {
                    if (ti > 0) sb.Append(',');
                    TouchPoint tp = ev.Touches[ti];
                    sb.Append('[').Append(tp.Id).Append(',').Append((byte)tp.Phase).Append(',')
                      .Append(Fmt(tp.Position.X)).Append(',').Append(Fmt(tp.Position.Y)).Append(',')
                      .Append(Fmt(tp.Delta.X)).Append(',').Append(Fmt(tp.Delta.Y)).Append(',')
                      .Append(Fmt(tp.Pressure)).Append(']');
                }
                sb.Append(']');
            }
            sb.Append("}\n");
        }
        return sb.ToString();
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, ToJsonLines(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    public static InputReplay Load(string path) => Parse(File.ReadAllText(path));

    public static InputReplay Parse(string jsonLines)
    {
        using var reader = new StringReader(jsonLines);
        string? headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine)) throw new FormatException("Empty replay file.");

        AssetGuid sceneGuid;
        float fixedDt;
        ulong tickCount;
        UiReplayEnvironment? uiEnv = null;
        using (JsonDocument hdoc = JsonDocument.Parse(headerLine))
        {
            JsonElement h = hdoc.RootElement;
            if (!h.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != SchemaId)
                throw new FormatException($"Expected replay schema '{SchemaId}'.");
            sceneGuid = AssetGuid.Parse(h.GetProperty("sceneGuid").GetString() ?? string.Empty);
            fixedDt = h.GetProperty("fixedDeltaTime").GetSingle();
            tickCount = h.GetProperty("tickCount").GetUInt64();
            if (h.TryGetProperty("uiEnv", out JsonElement ue) && ue.ValueKind == JsonValueKind.Object)
            {
                JsonElement vp = ue.GetProperty("viewport");
                JsonElement sa = ue.GetProperty("safeArea");
                uiEnv = new UiReplayEnvironment(
                    vp[0].GetUInt32(), vp[1].GetUInt32(),
                    sa[0].GetSingle(), sa[1].GetSingle(), sa[2].GetSingle(), sa[3].GetSingle(),
                    ue.TryGetProperty("locale", out JsonElement loc) ? (loc.GetString() ?? "en-US") : "en-US",
                    ue.TryGetProperty("scale", out JsonElement sc) ? sc.GetSingle() : 1f,
                    ue.TryGetProperty("fontDigest", out JsonElement fd) ? (fd.GetString() ?? string.Empty) : string.Empty,
                    ue.TryGetProperty("packageDigest", out JsonElement pd) ? (pd.GetString() ?? string.Empty) : string.Empty);
            }
        }

        var events = new List<InputReplayEvent>();
        ulong lastTick = 0;
        bool hasLast = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement e = doc.RootElement;
            ulong tick = e.GetProperty("tick").GetUInt64();
            if (hasLast && tick <= lastTick) throw new FormatException("Replay tick indices must strictly increase.");
            lastTick = tick;
            hasLast = true;

            JsonElement kd = e.GetProperty("keysDown");
            JsonElement kp = e.GetProperty("keysPressed");
            JsonElement kr = e.GetProperty("keysReleased");
            JsonElement ptr = e.GetProperty("pointer");
            JsonElement wh = e.GetProperty("wheel");
            var snap = new InputSnapshot(
                kd[0].GetUInt64(), kd[1].GetUInt64(),
                kp[0].GetUInt64(), kp[1].GetUInt64(),
                kr[0].GetUInt64(), kr[1].GetUInt64(),
                new Vector2(ptr[0].GetSingle(), ptr[1].GetSingle()),
                new Vector2(ptr[2].GetSingle(), ptr[3].GetSingle()),
                new Vector2(wh[0].GetSingle(), wh[1].GetSingle()),
                (PointerButton)e.GetProperty("buttons").GetByte(),
                e.GetProperty("focused").GetBoolean());
            TouchPoint[]? touches = null;
            if (e.TryGetProperty("touches", out JsonElement tArr) && tArr.ValueKind == JsonValueKind.Array)
            {
                int n = Math.Min(tArr.GetArrayLength(), TouchPoint.MaxTouches);
                if (n > 0)
                {
                    touches = new TouchPoint[n];
                    int idx = 0;
                    foreach (JsonElement item in tArr.EnumerateArray())
                    {
                        if (idx >= n) break;
                        touches[idx++] = new TouchPoint(
                            item[0].GetInt32(),
                            (TouchPhase)item[1].GetByte(),
                            new Vector2(item[2].GetSingle(), item[3].GetSingle()),
                            new Vector2(item[4].GetSingle(), item[5].GetSingle()),
                            item.GetArrayLength() >= 7 ? item[6].GetSingle() : 1.0f);
                    }
                }
            }
            events.Add(new InputReplayEvent(tick, snap, touches));
        }

        return new InputReplay(sceneGuid, fixedDt, tickCount, events, uiEnv);
    }

    private static string Fmt(float v) => v.ToString("G9", CultureInfo.InvariantCulture);
}

// Records per-tick input snapshots sparsely (emitting only state transitions or transient edge ticks).
public sealed class InputReplayWriter
{
    private readonly AssetGuid _sceneGuid;
    private readonly float _fixedDeltaTime;
    private readonly List<InputReplayEvent> _events = new();
    private InputSnapshot _lastSteady = InputSnapshot.Empty;
    private ulong _tickCount;

    public InputReplayWriter(AssetGuid sceneGuid, float fixedDeltaTime)
    {
        _sceneGuid = sceneGuid;
        _fixedDeltaTime = fixedDeltaTime;
    }

    public void RecordTick(ulong tick, in InputSnapshot snapshot)
    {
        _tickCount = Math.Max(_tickCount, tick + 1);
        InputSnapshot steady = snapshot with
        {
            KeysPressed0 = 0,
            KeysPressed1 = 0,
            KeysReleased0 = 0,
            KeysReleased1 = 0,
            PointerDelta = Vector2.Zero,
            WheelDelta = Vector2.Zero,
        };
        if (snapshot.HasTransientDeltas || steady != _lastSteady)
        {
            _events.Add(new InputReplayEvent(tick, snapshot));
            _lastSteady = steady;
        }
    }

    public InputReplay Build() => new(_sceneGuid, _fixedDeltaTime, _tickCount, _events);
}

// Sequential O(1) playback cursor reconstructing the exact InputSnapshot for each recorded tick.
public sealed class InputReplayReader
{
    private readonly InputReplay _replay;
    private int _cursor;
    private InputSnapshot _steady = InputSnapshot.Empty;
    private TouchPoint[]? _lastEventTouches;

    public InputReplayReader(InputReplay replay) => _replay = replay;

    public ulong TickCount => _replay.TickCount;
    public float FixedDeltaTime => _replay.FixedDeltaTime;
    public AssetGuid SceneGuid => _replay.SceneGuid;

    public InputSnapshot SampleTick(ulong tick)
    {
        _lastEventTouches = null;
        while (_cursor < _replay.Events.Count && _replay.Events[_cursor].Tick < tick)
        {
            _steady = StripTransients(_replay.Events[_cursor].Snapshot);
            _cursor++;
        }
        if (_cursor < _replay.Events.Count && _replay.Events[_cursor].Tick == tick)
        {
            InputReplayEvent ev = _replay.Events[_cursor];
            _steady = StripTransients(ev.Snapshot);
            _lastEventTouches = ev.Touches;
            _cursor++;
            return ev.Snapshot;
        }
        return _steady;
    }

    public bool HasCurrentTouches => _lastEventTouches is { Length: > 0 };

    public int CopyCurrentTouches(Span<TouchPoint> destination)
    {
        if (_lastEventTouches is null || _lastEventTouches.Length == 0) return 0;
        int count = Math.Min(_lastEventTouches.Length, destination.Length);
        for (int i = 0; i < count; ++i) destination[i] = _lastEventTouches[i];
        return count;
    }

    private static InputSnapshot StripTransients(in InputSnapshot s) =>
        s with
        {
            KeysPressed0 = 0,
            KeysPressed1 = 0,
            KeysReleased0 = 0,
            KeysReleased1 = 0,
            PointerDelta = Vector2.Zero,
            WheelDelta = Vector2.Zero,
        };
}

// Zero-GPU deterministic headless replay runner for fast unit and CI replay verification (Spec 0207 R4).
public static class ReplayRunner
{
    public static ulong RunHeadless(
        IGameModule module,
        IWorldView world,
        InputReplay replay,
        InputActionMap? actions = null,
        ComponentStore? components = null,
        IAnimationView? animations = null,
        IHudView? hud = null,
        IAudioView? audio = null,
        ISceneManager? scenes = null,
        ISaveStore? saves = null,
        SceneComponentsManifest? componentsManifest = null,
        string? componentsRootDirectory = null,
        SceneComponentBinderRegistry? componentBinders = null,
        TextWriter? errorWriter = null,
        Func<AssetGuid, bool>? sceneSwapHook = null,
        IAssetLoader? assets = null,
        PlaytestTrace? trace = null,
        IReadOnlyList<(ulong Tick, HostLifecycleEvent Event)>? lifecycleEvents = null,
        IVfxView? vfx = null,
        string? sdkRoot = null) =>
        RunHeadlessCore(
            module, world, replay, collectTiming: false, out _, actions, components, animations, hud, audio, scenes, saves,
            componentsManifest, componentsRootDirectory, componentBinders, errorWriter, sceneSwapHook, assets, trace, lifecycleEvents, vfx, sdkRoot);

    // Zero-GPU deterministic headless replay returning timing and GC attribution (Specs 0207/0225 R1).
    public static ulong RunHeadless(
        IGameModule module,
        IWorldView world,
        InputReplay replay,
        out FrameTimingSummary timing,
        InputActionMap? actions = null,
        ComponentStore? components = null,
        IAnimationView? animations = null,
        IHudView? hud = null,
        IAudioView? audio = null,
        ISceneManager? scenes = null,
        ISaveStore? saves = null,
        SceneComponentsManifest? componentsManifest = null,
        string? componentsRootDirectory = null,
        SceneComponentBinderRegistry? componentBinders = null,
        TextWriter? errorWriter = null,
        Func<AssetGuid, bool>? sceneSwapHook = null,
        IAssetLoader? assets = null,
        PlaytestTrace? trace = null,
        IReadOnlyList<(ulong Tick, HostLifecycleEvent Event)>? lifecycleEvents = null,
        IVfxView? vfx = null,
        string? sdkRoot = null) =>
        RunHeadlessCore(
            module, world, replay, collectTiming: true, out timing, actions, components, animations, hud, audio, scenes, saves,
            componentsManifest, componentsRootDirectory, componentBinders, errorWriter, sceneSwapHook, assets, trace, lifecycleEvents, vfx, sdkRoot);

    private static ulong RunHeadlessCore(
        IGameModule module,
        IWorldView world,
        InputReplay replay,
        bool collectTiming,
        out FrameTimingSummary timing,
        InputActionMap? actions,
        ComponentStore? components,
        IAnimationView? animations,
        IHudView? hud,
        IAudioView? audio,
        ISceneManager? scenes,
        ISaveStore? saves,
        SceneComponentsManifest? componentsManifest,
        string? componentsRootDirectory,
        SceneComponentBinderRegistry? componentBinders,
        TextWriter? errorWriter,
        Func<AssetGuid, bool>? sceneSwapHook,
        IAssetLoader? assets,
        PlaytestTrace? trace,
        IReadOnlyList<(ulong Tick, HostLifecycleEvent Event)>? lifecycleEvents,
        IVfxView? vfx,
        string? sdkRoot)
    {
        timing = default;
        Physics3DHost? physics3D = null;
        if (module is IPhysics3DModule physics3DModule)
        {
            Physics3DWorldConfig physicsCfg = physics3DModule.GetPhysics3DConfig();
            var (pHost, pErr) = Physics3DHost.Create(physicsCfg, sdkRoot);
            if (pHost is null)
            {
                string msg = $"[Atlantis.ReplayRunner] {pErr}";
                errorWriter?.WriteLine(msg);
                throw new InvalidOperationException(msg);
            }
            physics3D = pHost;
            if (!string.IsNullOrWhiteSpace(componentsRootDirectory))
            {
                string shapeManifestCandidate = Path.Combine(componentsRootDirectory, "cooked", "physics_shapes_manifest.json");
                if (File.Exists(shapeManifestCandidate))
                    physics3D.DefaultShapesManifestPath = shapeManifestCandidate;
            }
        }

        try
        {
        var input = new SnapshotInputState();
        IInputActions actionEval = (actions ?? new InputActionMap()).CreateEvaluator(input);
        var playback = new InputReplayReader(replay);
        IHudView activeHud = hud ?? new HeadlessHudView();
        ComponentStore activeComponents = components ?? new ComponentStore();
        ISceneManager activeScenes = scenes ?? new HeadlessSceneManager(replay.SceneGuid);
        ISaveStore activeSaves = saves ?? new MemorySaveStore();
        IEntityLifecycleBackend backend = world as IEntityLifecycleBackend ?? new FallbackWorldLifecycleBackend(world);
        var commands = new EntityCommandBuffer();
        var events = new EventBus();
        IPlaytestTrace activeTrace = trace is not null ? trace : EmptyPlaytestTrace.Instance;
        IAnimationView activeAnimations = animations ?? new HeadlessAnimationView();
        IVfxView activeVfx = vfx ?? EmptyVfxView.Instance;
        if (activeAnimations is HeadlessAnimationView headlessAnims && world is HeadlessWorldView headlessWorld)
            headlessAnims.AttachWorld(headlessWorld);
        var ctx = new HeadlessContext(world, commands, activeAnimations, activeHud, audio ?? new HeadlessAudioView(), activeVfx, physics3D, activeScenes, activeSaves, input, actionEval, activeComponents, events, assets, activeTrace, replay.FixedDeltaTime);

        if (componentsManifest is not null)
        {
            string rootDir = componentsRootDirectory ?? string.Empty;
            PreparedSceneComponents initialPrep = SceneComponents.PrepareFromManifest(
                componentsManifest, rootDir, activeScenes.CurrentSceneGuid, componentBinders);
            if (!initialPrep.IsOk)
            {
                var msg = new StringBuilder();
                foreach (SceneComponentDiagnostic d in initialPrep.Diagnostics)
                {
                    string line = $"[{d.Code}] {d.Path}{d.Pointer}: {d.Message}";
                    errorWriter?.WriteLine(line);
                    msg.AppendLine(line);
                }
                throw new InvalidDataException(msg.ToString().TrimEnd());
            }
            activeComponents.SwapFrom(initialPrep.Store!);
            SeedHeadlessSceneTransforms(world, componentsManifest, activeScenes.CurrentSceneGuid);
        }

        trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
        module.OnStart(ctx);
        if (!activeScenes.HasPendingTransition) commands.Flush(backend, activeComponents);
        ApplyHeadlessSceneTransitions(module, ctx, world, backend, commands, activeScenes, activeHud, activeComponents, events,
            physics3D, sdkRoot, componentsManifest, componentsRootDirectory, componentBinders, errorWriter, sceneSwapHook);
        if (!ctx.ExitRequested) physics3D?.FlushInitialCommands();

        physics3D?.ResetTimingCounters();

        FrameTimeHistogram? frameHistogram = collectTiming ? new FrameTimeHistogram() : null;
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        long managedTickTicks = 0;
        long managedUpdateTicks = 0;
        long loopAllocatedBytes = 0;
        int gc0Delta = 0;
        int gc1Delta = 0;
        int gc2Delta = 0;
        long allocBefore = collectTiming ? GC.GetTotalAllocatedBytes(false) : 0;
        int gc0Before = collectTiming ? GC.CollectionCount(0) : 0;
        int gc1Before = collectTiming ? GC.CollectionCount(1) : 0;
        int gc2Before = collectTiming ? GC.CollectionCount(2) : 0;
        try
        {
            bool headlessPaused = false;
            int lcCursor = 0;
            for (ulong tick = 0; tick < replay.TickCount && !ctx.ExitRequested; ++tick)
            {
                if (lifecycleEvents is not null)
                {
                    while (lcCursor < lifecycleEvents.Count && lifecycleEvents[lcCursor].Tick == tick)
                    {
                        HostLifecycleEvent ev = lifecycleEvents[lcCursor++].Event;
                        if (ev == HostLifecycleEvent.Pause && !headlessPaused)
                        {
                            headlessPaused = true;
                            input.ClearTouches();
                            trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
                            module.OnPause(ctx);
                        }
                        else if (ev == HostLifecycleEvent.Resume && headlessPaused)
                        {
                            headlessPaused = false;
                            trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
                            module.OnResume(ctx);
                        }
                        else if (ev == HostLifecycleEvent.Quit)
                        {
                            ctx.RequestExit();
                        }
                    }
                    if (ctx.ExitRequested) break;
                    if (headlessPaused) continue;
                }
                long frameStart = collectTiming ? Stopwatch.GetTimestamp() : 0;
                input.Update(playback.SampleTick(tick));
                input.UpdateTouchesFromReader(playback);
                events.AdvanceTick();
                ctx.PumpHeadlessAssetsIfCreated();
                trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
                long physBoundaryBefore = physics3D?.BoundaryTicks ?? 0L;
                long t0 = collectTiming ? Stopwatch.GetTimestamp() : 0;
                var scopedAnim = activeAnimations as IAnimationTickScopedView;
                scopedAnim?.BeginFixedTick(tick);
                try
                {
                    FixedStepPhysicsDriver.RunModuleTick(module, ctx, world, activeScenes, physics3D, replay.FixedDeltaTime);
                }
                finally
                {
                    scopedAnim?.EndFixedTick();
                }
                if (activeVfx is HeadlessVfxView headlessVfx) headlessVfx.StepTicks(1u);
                ctx.TickCount = tick + 1;
                if (!ctx.ExitRequested && !activeScenes.HasPendingTransition) commands.Flush(backend, activeComponents);
                if (!ctx.ExitRequested)
                    ApplyHeadlessSceneTransitions(module, ctx, world, backend, commands, activeScenes, activeHud, activeComponents, events,
                        physics3D, sdkRoot, componentsManifest, componentsRootDirectory, componentBinders, errorWriter, sceneSwapHook);
                if (collectTiming)
                {
                    long physDelta = (physics3D?.BoundaryTicks ?? 0L) - physBoundaryBefore;
                    managedTickTicks += Math.Max(0L, (Stopwatch.GetTimestamp() - t0) - physDelta);
                }
                if (ctx.ExitRequested)
                {
                    frameHistogram?.Record((Stopwatch.GetTimestamp() - frameStart) * ticksToMs);
                    break;
                }
                long u0 = collectTiming ? Stopwatch.GetTimestamp() : 0;
                trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
                module.OnUpdate(ctx, replay.FixedDeltaTime);
                if (!ctx.ExitRequested && !activeScenes.HasPendingTransition) commands.Flush(backend, activeComponents);
                if (!ctx.ExitRequested)
                    ApplyHeadlessSceneTransitions(module, ctx, world, backend, commands, activeScenes, activeHud, activeComponents, events,
                        physics3D, sdkRoot, componentsManifest, componentsRootDirectory, componentBinders, errorWriter, sceneSwapHook);
                if (collectTiming)
                {
                    managedUpdateTicks += Stopwatch.GetTimestamp() - u0;
                    frameHistogram!.Record((Stopwatch.GetTimestamp() - frameStart) * ticksToMs);
                }
            }
            if (collectTiming)
            {
                loopAllocatedBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocBefore);
                gc0Delta = Math.Max(0, GC.CollectionCount(0) - gc0Before);
                gc1Delta = Math.Max(0, GC.CollectionCount(1) - gc1Before);
                gc2Delta = Math.Max(0, GC.CollectionCount(2) - gc2Before);
            }
        }
        finally
        {
            if (collectTiming)
            {
                long peakWs = 0;
                try
                {
                    using Process proc = Process.GetCurrentProcess();
                    proc.Refresh();
                    peakWs = proc.PeakWorkingSet64;
                }
                catch { }
                timing = new FrameTimingSummary(
                    Frames: ctx.TickCount,
                    FixedTicks: ctx.TickCount,
                    ManagedTickMs: managedTickTicks * ticksToMs,
                    ManagedUpdateMs: managedUpdateTicks * ticksToMs,
                    BoundaryMs: (physics3D?.BoundaryTicks ?? 0L) * ticksToMs,
                    BoundaryCrossings: physics3D?.BoundaryCrossings ?? 0L,
                    NativeFrameMs: 0.0,
                    TotalAllocatedBytes: loopAllocatedBytes)
                {
                    FrameP50Ms = frameHistogram!.Percentile(0.50),
                    FrameP95Ms = frameHistogram.Percentile(0.95),
                    FrameP99Ms = frameHistogram.Percentile(0.99),
                    FrameMaxMs = frameHistogram.MaxMs,
                    PeakWorkingSetBytes = peakWs,
                    GcGen0 = gc0Delta,
                    GcGen1 = gc1Delta,
                    GcGen2 = gc2Delta,
                };
            }
            trace?.SetClock(ctx.TickCount, ctx.ElapsedFixedTime);
            module.OnShutdown(ctx);
        }
        return ctx.TickCount;
        }
        finally
        {
            physics3D?.Dispose();
        }
    }

    private static void SeedHeadlessSceneTransforms(IWorldView world, SceneComponentsManifest manifest, AssetGuid sceneGuid)
    {
        if (!manifest.TryGetScene(sceneGuid, out SceneComponentsManifestScene entry)) return;
        for (int i = 0; i < entry.Entities.Count; ++i)
        {
            SceneManifestEntityEntry e = entry.Entities[i];
            world.SetTransform(e.Guid, e.InitialTransform);
        }
        if (world is HeadlessWorldView hw)
        {
            for (int i = 0; i < entry.Entities.Count; ++i)
            {
                SceneManifestEntityEntry e = entry.Entities[i];
                if (e.Parent is { IsNil: false } parent) hw.SetParent(e.Guid, parent);
            }
        }
    }

    private static void ApplyHeadlessSceneTransitions(
        IGameModule module, HeadlessContext ctx, IWorldView world, IEntityLifecycleBackend backend,
        EntityCommandBuffer commands, ISceneManager scenes, IHudView hud, ComponentStore components, EventBus events,
        Physics3DHost? physics3D, string? sdkRoot,
        SceneComponentsManifest? componentsManifest, string? componentsRootDir, SceneComponentBinderRegistry? componentBinders,
        TextWriter? errorWriter, Func<AssetGuid, bool>? sceneSwapHook)
    {
        if (scenes is not HeadlessSceneManager hs) return;
        const int maxChained = 4;
        int count = 0;
        while (!ctx.ExitRequested && hs.TryConsumePending(out AssetGuid target, out SceneTransitionKind kind))
        {
            if (++count > maxChained)
                throw new InvalidOperationException("Headless scene transition chain exceeded limit.");

            AssetGuid previous = hs.CurrentSceneGuid;
            ComponentStore preparedStore;
            if (componentsManifest is not null)
            {
                PreparedSceneComponents prep = SceneComponents.PrepareFromManifest(
                    componentsManifest, componentsRootDir ?? string.Empty, target, componentBinders);
                if (!prep.IsOk)
                {
                    errorWriter?.WriteLine($"[GSC007] Headless component preparation failed ({previous} -> {target}); keeping current scene.");
                    foreach (SceneComponentDiagnostic d in prep.Diagnostics)
                        errorWriter?.WriteLine($"[{d.Code}] {d.Path}{d.Pointer}: {d.Message}");
                    continue;
                }
                preparedStore = prep.Store!;
            }
            else
            {
                preparedStore = new ComponentStore();
            }

            Native.NativePhysicsBridge? preparedPhysics = null;
            if (physics3D is not null && module is IPhysics3DModule p3dMod)
            {
                Physics3DWorldConfig nextPhysCfg;
                try
                {
                    nextPhysCfg = p3dMod.GetPhysics3DConfig();
                }
                catch (Exception ex)
                {
                    errorWriter?.WriteLine($"[Atlantis.ReplayRunner] Physics3D config preparation failed ({previous} -> {target}): {ex.Message}; keeping current scene.");
                    continue;
                }
                if (!Physics3DHost.TryPrepareBridge(nextPhysCfg, sdkRoot, out preparedPhysics, out string? pErr))
                {
                    errorWriter?.WriteLine($"[Atlantis.ReplayRunner] Physics3D world preparation failed ({previous} -> {target}): {pErr}; keeping current scene.");
                    continue;
                }

                if (componentsManifest is not null && componentsManifest.TryGetScene(target, out SceneComponentsManifestScene targetSceneEntry))
                {
                    IReadOnlyList<Physics3DSceneDiagnostic> physDiags = Physics3DSceneSync.ValidateTransitionScene(
                        preparedPhysics!, targetSceneEntry, preparedStore, physics3D.DefaultShapesManifestPath);
                    if (physDiags.Count > 0)
                    {
                        preparedPhysics!.Dispose();
                        errorWriter?.WriteLine($"[Atlantis.ReplayRunner] Physics3D scene validation failed ({previous} -> {target}); keeping current scene.");
                        for (int di = 0; di < physDiags.Count; ++di)
                        {
                            Physics3DSceneDiagnostic pd = physDiags[di];
                            errorWriter?.WriteLine($"[{pd.Code}] entity={pd.Entity} component={pd.Component}: {pd.Message}");
                        }
                        continue;
                    }
                }
            }

            if (sceneSwapHook is not null && !sceneSwapHook(target))
            {
                preparedPhysics?.Dispose();
                errorWriter?.WriteLine($"[GSC007] Headless scene swap hook failed ({previous} -> {target}); keeping current scene.");
                continue;
            }

            SceneTransitionInfo info = hs.CommitTransition(target, kind);
            commands.ResetForSceneTransition();
            events.ClearAll();
            if (physics3D is not null && preparedPhysics is not null) physics3D.CommitPreparedBridge(preparedPhysics);
            ctx.NotifyHeadlessAssetsSceneCommitted();
            if (world is HeadlessWorldView hw && sceneSwapHook is null) hw.ResetForScene();
            if (componentsManifest is not null) SeedHeadlessSceneTransforms(world, componentsManifest, target);
            components.SwapFrom(preparedStore);
            hud.Clear();
            module.OnSceneLoaded(ctx, info);
            if (!scenes.HasPendingTransition)
            {
                commands.Flush(backend, components);
                physics3D?.FlushInitialCommands();
            }
        }

        if (!ctx.ExitRequested && !commands.IsEmpty && !scenes.HasPendingTransition)
            commands.Flush(backend, components);
    }

    internal sealed class SnapshotInputState : IInputState
    {
        private InputSnapshot _snap = InputSnapshot.Empty;
        private TouchPoint[]? _touches;
        private int _touchCount;
        private Vector2 _viewportSize = new(1280.0f, 720.0f);

        public void Update(in InputSnapshot snap) => _snap = snap;
        public void SetViewportSize(float width, float height)
        {
            if (width > 0.0f && height > 0.0f) _viewportSize = new Vector2(width, height);
        }
        public void UpdateTouchesFromReader(InputReplayReader reader)
        {
            if (!reader.HasCurrentTouches) { _touchCount = 0; return; }
            _touches ??= new TouchPoint[TouchPoint.MaxTouches];
            _touchCount = reader.CopyCurrentTouches(_touches);
        }
        public void UpdateTouches(ReadOnlySpan<TouchPoint> source)
        {
            if (source.IsEmpty) { _touchCount = 0; return; }
            _touches ??= new TouchPoint[TouchPoint.MaxTouches];
            int n = Math.Min(source.Length, _touches.Length);
            for (int i = 0; i < n; ++i) _touches[i] = source[i];
            _touchCount = n;
        }
        internal Span<TouchPoint> TouchBuffer => _touches ??= new TouchPoint[TouchPoint.MaxTouches];
        internal void SetTouchCount(int count) => _touchCount = Math.Clamp(count, 0, TouchPoint.MaxTouches);
        public void ClearTouches() => _touchCount = 0;

        public bool IsKeyDown(KeyCode key) => _snap.IsKeyDown(key);
        public bool WasKeyPressed(KeyCode key) => _snap.WasKeyPressed(key);
        public bool WasKeyReleased(KeyCode key) => _snap.WasKeyReleased(key);
        public Vector2 PointerPosition => _snap.PointerPosition;
        public Vector2 PointerDelta => _snap.PointerDelta;
        public Vector2 WheelDelta => _snap.WheelDelta;
        public bool IsPointerDown(PointerButton button) => _snap.IsPointerDown(button);
        public bool IsWindowFocused => _snap.WindowFocused;
        public int TouchCount => _touchCount;
        public ReadOnlySpan<TouchPoint> Touches =>
            _touches is null || _touchCount == 0 ? ReadOnlySpan<TouchPoint>.Empty : new ReadOnlySpan<TouchPoint>(_touches, 0, _touchCount);
        public Vector2 TouchViewportSize => _viewportSize;
    }

    private sealed class HeadlessContext : IGameContext, IPhysics3DTickHost
    {
        private readonly Physics3DHost? _physics3D;
        private readonly float _fixedDt;
        private IAssetLoader? _assets;
        public HeadlessContext(IWorldView world, IEntityCommands commands, IAnimationView animations, IHudView hud, IAudioView audio, IVfxView vfx, Physics3DHost? physics3D, ISceneManager scenes, ISaveStore saves, IInputState input, IInputActions actions, ComponentStore components, IEventBus events, IAssetLoader? assets, IPlaytestTrace trace, float fixedDt)
        {
            _physics3D = physics3D;
            World = world;
            Commands = commands;
            Animations = animations;
            Hud = hud;
            Audio = audio;
            Vfx = vfx;
            Physics3D = physics3D is not null ? physics3D : DisabledPhysics3DView.Instance;
            Scenes = scenes;
            Saves = saves;
            Input = input;
            Actions = actions;
            Components = components;
            Events = events;
            _assets = assets;
            Trace = trace;
            _fixedDt = fixedDt;
        }
        public IWorldView World { get; }
        public IEntityCommands Commands { get; }
        public IAnimationView Animations { get; }
        public IHudView Hud { get; }
        public IAudioView Audio { get; }
        public IVfxView Vfx { get; }
        public IPhysics3DView Physics3D { get; }
        public ISceneManager Scenes { get; }
        public ISaveStore Saves { get; }
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public ComponentStore Components { get; }
        public IEventBus Events { get; }
        public IAssetLoader Assets => _assets ??= new HeadlessAssetLoader();
        public IPlaytestTrace Trace { get; }
        bool IPhysics3DTickHost.IsExitRequested => ExitRequested;
        void IPhysics3DTickHost.ExecutePhysics3DStepIfPending() => _physics3D?.ExecuteTickStepIfPending();
        internal void PumpHeadlessAssetsIfCreated() { if (_assets is HeadlessAssetLoader ha) ha.Pump(); }
        internal void NotifyHeadlessAssetsSceneCommitted() { if (_assets is HeadlessAssetLoader ha) ha.OnSceneTransitionCommitted(); }
        public ulong TickCount { get; set; }
        public double ElapsedFixedTime => TickCount * (double)_fixedDt;
        public float InterpolationAlpha => 0.0f;
        public bool ExitRequested { get; private set; }
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }
}
