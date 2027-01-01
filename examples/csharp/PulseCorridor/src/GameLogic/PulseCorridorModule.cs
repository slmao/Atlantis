using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace PulseCorridor.GameLogic;

[AtlantisComponent]
public partial struct ProtectedAnchorConfig
{
    public int SlotIndex;
}

[AtlantisComponent]
public partial struct WritableNodeConfig
{
    public int SlotIndex;
}

// Native Atlantis IGameModule driving BehaviorIrEngine with live GameHost input, HUD, visual feedback & parity trace capture (Spec 0372 / Spec 0373).
public sealed class PulseCorridorModule : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(8);
    private readonly Dictionary<ulong, string> _captureRequests;
    private readonly Dictionary<EntityGuid, TransformData> _baseTransforms = new();
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;
    private int _updateCalls;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }

    public PulseCorridorModule()
        : this(null, "NoOp", null, BehaviorIrEngine.DefaultSeed, OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed", false, null)
    {
    }

    public PulseCorridorModule(
        string? projectRoot,
        string policy = "NoOp",
        string? traceOutPath = null,
        ulong seed = BehaviorIrEngine.DefaultSeed,
        string executionSource = "offline_module",
        bool exitOnComplete = false,
        IReadOnlyDictionary<ulong, string>? captureRequests = null)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
        _executionSource = executionSource;
        _exitOnComplete = exitOnComplete;
        _interactiveMode = string.Equals(policy, "Interactive", StringComparison.OrdinalIgnoreCase);
        _captureRequests = captureRequests is not null ? new Dictionary<ulong, string>(captureRequests) : new Dictionary<ulong, string>();
    }

    // Standard hook discovered by AtlantisGameActivity and Launcher to bind Behavior IR action keys automatically (Spec 0373 R2).
    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
        map.BindAction("pulse_left", KeyCode.Num1);
        map.BindAction("pulse_right", KeyCode.Num2);
        return map;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _traceWritten = false;
        _updateCalls = 0;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        _engine = PulseCorridorSimulation.CreateEngine(root, _policy, _interactiveMode);

        if (ctx is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (EntityGuid.TryParse(act.EntityGuid, out EntityGuid guid) && ctx.World.Exists(guid))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
            foreach (BehaviorObservedEntity obs in _engine.Document.ObservedEntities)
            {
                if (EntityGuid.TryParse(obs.EntityGuid, out EntityGuid guid) && !_baseTransforms.ContainsKey(guid) && ctx.World.Exists(guid))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("PulseCorridorModule.OnFixedTick called before OnStart.");
        if (_engine.Tick >= _engine.Document.TotalTicks) return;

        string? manualAction = _pendingActions.Count > 0 ? _pendingActions.Dequeue() : null;
        if (manualAction is null && _interactiveMode && context is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (context.Actions.WasActionJustPressed(act.Id))
                {
                    manualAction = act.Id;
                    break;
                }
            }
        }

        _engine.StepTick(manualAction);

        ulong t = _engine.Tick;
        if (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks)
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (context is not null)
            SyncVisualFeedback(context);

        if (t == _engine.Document.TotalTicks)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || context is null) return;
        _updateCalls++;
        DrawLiveHud(context);

        // Capture requested frames after at least one RunFrame has presented so the PNG reflects the updated tick (Spec 0373 R2).
        if (_updateCalls > 1 && _captureRequests.Count > 0)
        {
            List<ulong>? done = null;
            foreach (var kv in _captureRequests)
            {
                if (_engine.Tick < kv.Key) continue;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(kv.Value));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                context.Diagnostics.CaptureFramePng(kv.Value);
                (done ??= new List<ulong>()).Add(kv.Key);
            }
            if (done is not null)
            {
                foreach (ulong k in done) _captureRequests.Remove(k);
            }
        }

        if (_exitOnComplete && _engine.Tick >= _engine.Document.TotalTicks && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _engine = null;
    }

    // Runs the full fixed-step lifecycle (OnStart -> TotalTicks x OnFixedTick -> OnShutdown) offline without a GPU host.
    public void RunHeadlessToCompletion()
    {
        OnStart(null!);
        float fixedDt = 1.0f / PulseCorridorSimulation.TickRateHz;
        ulong total = _engine!.Document.TotalTicks;
        for (ulong i = 0UL; i < total; ++i)
            OnFixedTick(null!, fixedDt);
        OnShutdown(null!);
    }

    private void SyncVisualFeedback(IGameContext context)
    {
        if (_engine is null || _baseTransforms.Count == 0) return;
        int activeActors = 0;
        for (int i = 0; i < _engine.Actors.Count; ++i)
            if (_engine.Actors[i].Active) activeActors++;
        float pulse = activeActors > 0 ? 0.15f * MathF.Sin((float)_engine.Tick * 0.25f) : 0.0f;
        foreach (var kv in _baseTransforms)
        {
            TransformData tr = kv.Value with { Position = new Vector3(kv.Value.Position.X, kv.Value.Position.Y + pulse, kv.Value.Position.Z) };
            context.World.SetTransform(kv.Key, tr);
        }
    }

    private void DrawLiveHud(IGameContext context)
    {
        if (_engine is null) return;
        IHudView hud = context.Hud;
        hud.Clear();
        hud.DrawRect(16f, 16f, 520f, 76f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, 520f, 76f, 2f, HudColor.AccentCyan);
        long score = _engine.Variables.TryGetValue("score", out long sv) ? sv : 0;
        long cleared = _engine.Variables.TryGetValue("cleared", out long cv) ? cv : 0;
        long breached = _engine.Variables.TryGetValue("breached", out long bv) ? bv : 0;
        hud.DrawText(28f, 28f, $"PulseCorridor [{_policy}] T={_engine.Tick}/{_engine.Document.TotalTicks}", HudColor.White, 1.6f);
        hud.DrawText(28f, 56f, $"SCORE={score} CLEARED={cleared} BREACHED={breached}", HudColor.AccentGold, 1.5f);
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _resolvedProjectRoot is null) return;
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            LastSummary = BehaviorIrEngine.WriteTraceFromCheckpoints(
                _resolvedProjectRoot,
                PulseCorridorSimulation.PrototypeName,
                PulseCorridorSimulation.EntrySceneRelativePath,
                PulseCorridorSimulation.BehaviorIrRelativePath,
                _policy,
                _engine.Document,
                _checkpoints,
                _engine.Variables,
                _traceOutPath!,
                _seed,
                _engine.TickDigests,
                _executionSource);
            _traceWritten = true;
            return;
        }
        LastSummary = new BehaviorIrRunSummary(
            _policy,
            _engine.RollingDigest,
            _engine.Tick,
            new Dictionary<string, long>(_engine.Variables, StringComparer.Ordinal));
    }

    private static string ResolveProjectRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string full = Path.GetFullPath(explicitRoot);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Project root not found: '{full}'.");
            return full;
        }
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "gameplay", "behavior", "behavior_ir.json")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Unable to locate 'gameplay/behavior/behavior_ir.json' from project root or working directory.");
    }
}
