using System;
using System.Collections.Generic;
using System.IO;
using Atlantis.Engine;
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

// Native Atlantis IGameModule driving BehaviorIrEngine on OnStart/OnFixedTick/OnShutdown (Spec 0372 R1 / B1).
public sealed class PulseCorridorModule : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(8);
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }

    public PulseCorridorModule() : this(null, "NoOp", null, BehaviorIrEngine.DefaultSeed)
    {
    }

    public PulseCorridorModule(string? projectRoot, string policy = "NoOp", string? traceOutPath = null, ulong seed = BehaviorIrEngine.DefaultSeed)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _pendingActions.Clear();
        _traceWritten = false;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        _engine = PulseCorridorSimulation.CreateEngine(root, _policy);
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("PulseCorridorModule.OnFixedTick called before OnStart.");
        if (_engine.Tick >= _engine.Document.TotalTicks) return;

        string? manualAction = _pendingActions.Count > 0 ? _pendingActions.Dequeue() : null;
        _engine.StepTick(manualAction);

        ulong t = _engine.Tick;
        if (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks)
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (t == _engine.Document.TotalTicks)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        _pendingActions.Clear();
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
                _seed);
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
