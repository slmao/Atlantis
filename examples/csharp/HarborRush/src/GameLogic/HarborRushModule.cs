using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace HarborRush.GameLogic;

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

// Generic v2 IGameModule driving BehaviorIrEngine with pooled live 3D actor rendering, touch/KBM input, Pause/Restart, resident soak & workload telemetry (Specs 0376 / 0384).
public sealed class HarborRushModule : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly string? _scheduleOverridePath;
    private readonly string? _inputStreamPath;
    private readonly string? _workloadReportPath;
    private readonly string _workloadName;
    private readonly int _viewportW;
    private readonly int _viewportH;
    private readonly int _soakTargetCycles;
    private readonly double _soakTargetSeconds;
    private readonly string? _soakReportPath;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(16);
    private readonly List<BehaviorWorkloadSample> _workloadSamples = new(256);
    private readonly List<double> _cycleFrameMs = new(2048);
    private readonly List<object> _soakSamples = new(32);
    private readonly Dictionary<ulong, string> _captureRequests;
    private readonly Dictionary<EntityGuid, TransformData> _baseTransforms = new();
    private readonly Dictionary<string, (AssetGuid Mesh, AssetGuid Material)> _actorTemplates = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (EntityGuid Guid, string Key, bool Ready)> _liveActorEntities = new();
    private readonly Dictionary<string, Stack<EntityGuid>> _freeActorPool = new(StringComparer.Ordinal);
    private EntityGuid[] _batchGuids = new EntityGuid[64];
    private TransformData[] _batchTransforms = new TransformData[64];
    private (AssetGuid Mesh, AssetGuid Material)? _defaultActorTemplate;
    private SceneCameraInfo? _activeCamera;
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;
    private bool _soakReportWritten;
    private bool _hadLiveContext;
    private int _updateCalls;
    private int _minLogicalWindow = int.MaxValue;
    private int _minBoundWindow = int.MaxValue;
    private int _minSubmittedActorsWindow = int.MaxValue;
    private int _windowTicksChecked;
    private int _soakCyclesCompleted;
    private long _soakStartTimestamp;
    private long _lastUpdateTimestamp;
    private int _cycleGc0Start, _cycleGc1Start, _cycleGc2Start;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }
    public IReadOnlyList<BehaviorWorkloadSample> WorkloadSamples => _workloadSamples;
    public int SoakCyclesCompleted => _soakCyclesCompleted;
    private bool IsResidentSoak => _soakTargetCycles > 0 || _soakTargetSeconds > 0.0;

    public HarborRushModule()
        : this(null, OperatingSystem.IsAndroid() ? "Interactive" : "BarrageNorth", null, BehaviorIrEngine.DefaultSeed, OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed", false, null)
    {
    }

    public HarborRushModule(
        string? projectRoot,
        string policy = "BarrageNorth",
        string? traceOutPath = null,
        ulong seed = BehaviorIrEngine.DefaultSeed,
        string executionSource = "offline_module",
        bool exitOnComplete = false,
        IReadOnlyDictionary<ulong, string>? captureRequests = null,
        string? scheduleOverridePath = null,
        string? inputStreamPath = null,
        string? workloadReportPath = null,
        string? workloadName = null,
        int viewportWidth = 1280,
        int viewportHeight = 720,
        int soakTargetCycles = 0,
        double soakTargetSeconds = 0.0,
        string? soakReportPath = null)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
        _executionSource = executionSource;
        _exitOnComplete = exitOnComplete;
        _interactiveMode = string.Equals(policy, "Interactive", StringComparison.OrdinalIgnoreCase);
        _captureRequests = captureRequests is not null ? new Dictionary<ulong, string>(captureRequests) : new Dictionary<ulong, string>();
        _scheduleOverridePath = scheduleOverridePath;
        _inputStreamPath = inputStreamPath;
        _workloadReportPath = workloadReportPath;
        _workloadName = string.IsNullOrWhiteSpace(workloadName) ? "baseline" : workloadName!;
        _viewportW = viewportWidth > 0 ? viewportWidth : 1280;
        _viewportH = viewportHeight > 0 ? viewportHeight : 720;
        _soakTargetCycles = Math.Max(0, soakTargetCycles);
        _soakTargetSeconds = Math.Max(0.0, soakTargetSeconds);
        _soakReportPath = soakReportPath;
    }

    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
        map.BindAction("barrage_north", KeyCode.Num1, KeyCode.Q);
        map.BindTouchAction("barrage_north", 0f, 0f, 1f, 0.5f);
        map.BindAction("barrage_south", KeyCode.Num2, KeyCode.E);
        map.BindTouchAction("barrage_south", 0f, 0.5f, 1f, 1f);
        map.BindAction("pause", KeyCode.P);
        map.BindTouchAction("pause", 0.86f, 0.0f, 0.93f, 0.12f);
        map.BindAction("restart", KeyCode.R);
        map.BindTouchAction("restart", 0.93f, 0.0f, 1.0f, 0.12f);
        return map;
    }

    // Standard reflection factory consumed by AtlantisGameActivity for Intent-driven runs (Spec 0388 R2).
    public static IGameModule CreateFromLaunchArgs(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p)
            ? p
            : (OperatingSystem.IsAndroid() ? "Interactive" : "BarrageNorth");
        string? workload = args.TryGetValue("workload", out string? wl) && !string.IsNullOrWhiteSpace(wl) ? wl : null;
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        if (string.IsNullOrWhiteSpace(schedule) && !string.IsNullOrWhiteSpace(workload))
        {
            string candidate = Path.Combine(dataRoot, "gameplay", "schedules", $"{workload}.schedule.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Workload schedule not found: '{candidate}'.", candidate);
            schedule = candidate;
        }
        string? inputStream = args.TryGetValue("inputStream", out string? inp) && !string.IsNullOrWhiteSpace(inp) ? inp : null;
        string? traceOut = args.TryGetValue("traceOut", out string? tr) && !string.IsNullOrWhiteSpace(tr) ? tr : null;
        string? workloadReport = args.TryGetValue("workloadReport", out string? wr) && !string.IsNullOrWhiteSpace(wr) ? wr : null;
        string? soakReport = args.TryGetValue("soakReport", out string? sr) && !string.IsNullOrWhiteSpace(sr) ? sr : null;
        string execSource = args.TryGetValue("executionSource", out string? es) && !string.IsNullOrWhiteSpace(es)
            ? es
            : (OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed");
        bool exitOnComplete = args.TryGetValue("exitOnComplete", out string? eoc) &&
            (string.Equals(eoc, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(eoc, "1", StringComparison.Ordinal));
        int vpW = args.TryGetValue("viewportWidth", out string? vwStr) && int.TryParse(vwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vw) && vw > 0 ? vw : 1280;
        int vpH = args.TryGetValue("viewportHeight", out string? vhStr) && int.TryParse(vhStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vh) && vh > 0 ? vh : 720;
        int soakCycles = args.TryGetValue("soakCycles", out string? scStr) && int.TryParse(scStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int scv) && scv > 0 ? scv : 0;
        double soakSeconds = args.TryGetValue("soakSeconds", out string? ssStr) && double.TryParse(ssStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double ssv) && double.IsFinite(ssv) && ssv > 0.0 ? ssv : 0.0;

        Dictionary<ulong, string>? captures = null;
        if (args.TryGetValue("captures", out string? capJson) && !string.IsNullOrWhiteSpace(capJson))
        {
            using JsonDocument doc = JsonDocument.Parse(capJson);
            captures = new Dictionary<ulong, string>();
            foreach (JsonProperty kv in doc.RootElement.EnumerateObject())
            {
                if (ulong.TryParse(kv.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick) &&
                    kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                {
                    captures[tick] = kv.Value.GetString()!;
                }
            }
        }

        return new HarborRushModule(
            dataRoot, policy, traceOut, HarborRushSimulation.DefaultSeed, execSource, exitOnComplete, captures,
            schedule, inputStream, workloadReport, workload, vpW, vpH, soakCycles, soakSeconds, soakReport);
    }

    // Standard reflection utility hook running in-APK real-kernel ARM64 O1 timing against packaged optimization_state.json (Spec 0388 R2).
    public static int RunLaunchUtility(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string mode = args.TryGetValue("mode", out string? m) ? m : string.Empty;
        if (!string.Equals(mode, "o1_bench", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported launch utility mode '{mode}'.");
        if (!args.TryGetValue("o1BenchOut", out string? outPath) || string.IsNullOrWhiteSpace(outPath))
            throw new ArgumentException("Missing required 'o1BenchOut' path for o1_bench mode.");

        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p) ? p : "SweepAlt";
        string workload = args.TryGetValue("workload", out string? wl) && !string.IsNullOrWhiteSpace(wl) ? wl : "hr_1k";
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        if (string.IsNullOrWhiteSpace(schedule))
        {
            string candidate = Path.Combine(dataRoot, "gameplay", "schedules", $"{workload}.schedule.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Workload schedule not found: '{candidate}'.", candidate);
            schedule = candidate;
        }
        int warmup = args.TryGetValue("o1Warmup", out string? wStr) && int.TryParse(wStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wv) && wv >= 0 ? wv : 3;
        int runs = args.TryGetValue("o1Runs", out string? rStr) && int.TryParse(rStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rv) && rv > 0 ? rv : 9;

        bool o1StateInProject = BehaviorIrEngine.ReadO1OptimizedKernelFromProject(dataRoot, defaultValue: false);
        BehaviorIrEngine eng = HarborRushSimulation.CreateEngine(
            dataRoot, policy, interactiveMode: false, scheduleOverridePath: schedule,
            recordTickDigests: false, useOptimizedKernel: null);
        ulong totalTicks = eng.Document.TotalTicks;

        for (int w = 0; w < warmup; ++w)
        {
            eng.Reset();
            for (ulong t = 1UL; t <= totalTicks; ++t) eng.StepTick();
        }

        double[] samples = new double[runs];
        double sumMs = 0.0;
        long allocMin = long.MaxValue, allocMax = 0L;
        for (int r = 0; r < runs; ++r)
        {
            eng.Reset();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long ts0 = Stopwatch.GetTimestamp();
            for (ulong t = 1UL; t <= totalTicks; ++t) eng.StepTick();
            long ts1 = Stopwatch.GetTimestamp();
            long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);
            double ms = (ts1 - ts0) * 1000.0 / Stopwatch.Frequency;
            samples[r] = Math.Round(ms, 4);
            sumMs += ms;
            if (alloc < allocMin) allocMin = alloc;
            if (alloc > allocMax) allocMax = alloc;
        }
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        double p50 = sorted[sorted.Length / 2];
        double p95 = sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)];

        var report = new
        {
            schema = "atlantis.o1_bench_report/1",
            prototypeName = HarborRushSimulation.PrototypeName,
            policy,
            workload,
            o1Enabled = eng.UsesOptimizedKernel,
            o1StateInProject,
            digestRecorded = false,
            warmup,
            runs,
            totalTicks,
            samplesMs = samples,
            gameplayStepP50Ms = Math.Round(p50, 4),
            gameplayStepP95Ms = Math.Round(p95, 4),
            gameplayStepMeanMs = Math.Round(sumMs / runs, 4),
            minAllocBytes = allocMin == long.MaxValue ? 0L : allocMin,
            maxAllocBytes = allocMax,
            score = eng.Variables.TryGetValue("score", out long scVal) ? scVal : 0L,
            processId = Environment.ProcessId,
        };
        string full = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
        return GameHost.ExitOk;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _workloadSamples.Clear();
        _cycleFrameMs.Clear();
        _soakSamples.Clear();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _actorTemplates.Clear();
        _liveActorEntities.Clear();
        _freeActorPool.Clear();
        _defaultActorTemplate = null;
        _traceWritten = false;
        _soakReportWritten = false;
        _hadLiveContext = ctx is not null;
        _updateCalls = 0;
        _minLogicalWindow = int.MaxValue;
        _minBoundWindow = int.MaxValue;
        _minSubmittedActorsWindow = int.MaxValue;
        _windowTicksChecked = 0;
        _soakCyclesCompleted = 0;
        _soakStartTimestamp = Stopwatch.GetTimestamp();
        _lastUpdateTimestamp = 0L;
        _cycleGc0Start = GC.CollectionCount(0);
        _cycleGc1Start = GC.CollectionCount(1);
        _cycleGc2Start = GC.CollectionCount(2);
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        // Skip per-tick SHA-256 digesting when no trace output is requested (Timing mode, ADR 0408 D2).
        bool recordDigests = !string.IsNullOrWhiteSpace(_traceOutPath);
        _engine = HarborRushSimulation.CreateEngine(root, _policy, _interactiveMode, _scheduleOverridePath, recordDigests);
        if (!string.IsNullOrWhiteSpace(_inputStreamPath))
            _engine.SetInputStream(BehaviorIrEngine.LoadInputStream(_inputStreamPath!));

        string scenePath = Path.Combine(root, HarborRushSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var (renderables, activeCam) = BehaviorIrEngine.LoadSceneMetadataFromSceneTxt(scenePath);
        _activeCamera = activeCam;

        if (_engine.Document.Presentation?.ActorMeshes is not null)
        {
            foreach (var kv in _engine.Document.Presentation.ActorMeshes)
            {
                string keyGuid = kv.Value.ToLowerInvariant();
                if (!renderables.TryGetValue(keyGuid, out var assets)) continue;
                if (!AssetGuid.TryParse(assets.MeshGuid, out AssetGuid meshId) || !AssetGuid.TryParse(assets.MaterialGuid, out AssetGuid matId)) continue;
                _actorTemplates[kv.Key] = (meshId, matId);
                _defaultActorTemplate ??= (meshId, matId);
                if (ctx is not null && EntityGuid.TryParse(keyGuid, out EntityGuid tplEntity) && ctx.World.Exists(tplEntity))
                    ctx.Commands.SetActive(tplEntity, false);
            }
        }

        if (ctx is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (EntityGuid.TryParse(act.EntityGuid, out EntityGuid guid)
                    && ctx.World.Exists(guid)
                    && (!ctx.World.TryGetParent(guid, out EntityGuid parent) || parent.IsNil))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("HarborRushModule.OnFixedTick called before OnStart.");

        if (_interactiveMode && context is not null)
        {
            if (context.Actions.WasActionJustPressed("restart"))
            {
                ResetLiveRun(context);
                return;
            }
            if (context.Actions.WasActionJustPressed("pause"))
            {
                _engine.SetPaused(!_engine.IsPaused);
                return;
            }
        }
        if (_engine.IsPaused || _engine.Tick >= _engine.Document.TotalTicks) return;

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

        long allocBefore = _workloadReportPath is not null ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        long tsBefore = _workloadReportPath is not null ? Stopwatch.GetTimestamp() : 0L;
        _engine.StepTick(manualAction);
        double tickMs = _workloadReportPath is not null ? (Stopwatch.GetTimestamp() - tsBefore) * 1000.0 / Stopwatch.Frequency : 0.0;
        long allocDelta = _workloadReportPath is not null ? Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore) : 0L;

        ulong t = _engine.Tick;
        if (!string.IsNullOrWhiteSpace(_traceOutPath) && (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks))
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (context is not null)
        {
            _hadLiveContext = true;
            SyncVisualFeedback(context);
            SyncActorInstances(context);
        }

        // O(1) zero-alloc per-tick sustained-window assertions across every tick 301..900 (Spec 0384 R3 / M2).
        if (t >= 301UL && t <= 900UL)
        {
            int logicalNow = _engine.GetActiveActorCount();
            if (logicalNow < _minLogicalWindow) _minLogicalWindow = logicalNow;
            if (context is not null)
            {
                int boundNow = _liveActorEntities.Count;
                if (boundNow < _minBoundWindow) _minBoundWindow = boundNow;
                if (boundNow < _minSubmittedActorsWindow) _minSubmittedActorsWindow = boundNow;
            }
            _windowTicksChecked++;
        }

        if (_workloadReportPath is not null && ShouldSampleWorkloadTick(t, _engine.Document.TotalTicks))
        {
            // Offline runs without a live GPU context emit null for sceneBound/submittedInstances instead of fabricating counts (M2).
            int? boundCount = context is not null ? _liveActorEntities.Count : null;
            int? submittedActors = context is not null ? _liveActorEntities.Count : null;
            int? totalSceneDraws = context is not null ? (int)context.Diagnostics.LastFrameStats.SubmittedDrawItems : null;
            _workloadSamples.Add(_engine.CaptureWorkloadSample(_activeCamera, _viewportW, _viewportH, boundCount, submittedActors, tickMs, allocDelta, totalSceneDrawItems: totalSceneDraws));
        }

        if (t == _engine.Document.TotalTicks && !IsResidentSoak)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || context is null) return;
        _updateCalls++;
        if (IsResidentSoak)
        {
            long nowTs = Stopwatch.GetTimestamp();
            if (_lastUpdateTimestamp > 0L)
            {
                double dtMs = (nowTs - _lastUpdateTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (double.IsFinite(dtMs) && dtMs > 0.0) _cycleFrameMs.Add(dtMs);
            }
            _lastUpdateTimestamp = nowTs;
        }
        DrawLiveHud(context);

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

        if (IsResidentSoak && _engine.Tick >= _engine.Document.TotalTicks)
        {
            RecordCompletedSoakCycle(isLive: true);
            double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
            bool cyclesDone = _soakTargetCycles <= 0 || _soakCyclesCompleted >= _soakTargetCycles;
            bool secondsDone = _soakTargetSeconds <= 0.0 || elapsedSec >= _soakTargetSeconds;
            if (cyclesDone && secondsDone)
            {
                FinalizeSummaryAndTrace();
                WriteResidentSoakReport(elapsedSec);
                context.RequestExit();
            }
            else
            {
                ResetLiveRun(context);
            }
            return;
        }

        if (_exitOnComplete && _engine.Tick >= _engine.Document.TotalTicks && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        if (IsResidentSoak && !_soakReportWritten && _soakSamples.Count > 0)
            WriteResidentSoakReport((Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency);
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _liveActorEntities.Clear();
        _freeActorPool.Clear();
        _engine = null;
    }

    public void RunHeadlessToCompletion()
    {
        OnStart(null!);
        float fixedDt = 1.0f / HarborRushSimulation.TickRateHz;
        ulong total = _engine!.Document.TotalTicks;
        if (IsResidentSoak)
        {
            int targetCycles = Math.Max(1, _soakTargetCycles);
            while (true)
            {
                long cycTs = Stopwatch.GetTimestamp();
                for (ulong i = 0UL; i < total; ++i)
                    OnFixedTick(null!, fixedDt);
                double cycMs = (Stopwatch.GetTimestamp() - cycTs) * 1000.0 / Stopwatch.Frequency;
                _cycleFrameMs.Add(Math.Max(0.0001, cycMs / Math.Max(1UL, total)));
                RecordCompletedSoakCycle(isLive: false);
                double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
                if (_soakCyclesCompleted >= targetCycles && elapsedSec >= _soakTargetSeconds)
                {
                    FinalizeSummaryAndTrace();
                    WriteResidentSoakReport(elapsedSec);
                    break;
                }
                ResetLiveRun(null);
            }
        }
        else
        {
            for (ulong i = 0UL; i < total; ++i)
                OnFixedTick(null!, fixedDt);
        }
        OnShutdown(null!);
    }

    private void RecordCompletedSoakCycle(bool isLive)
    {
        _soakCyclesCompleted++;
        double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
        double[] sorted = _cycleFrameMs.ToArray();
        Array.Sort(sorted);
        double Pct(double q) => sorted.Length == 0 ? 0.0 : sorted[(int)Math.Min(sorted.Length - 1, Math.Max(0, Math.Ceiling(sorted.Length * q) - 1))];
        double p50 = Pct(0.50);
        double p95 = Pct(0.95);
        double p99 = Pct(0.99);
        double maxMs = sorted.Length == 0 ? 0.0 : sorted[^1];
        long workingSet = 0L, peakWorkingSet = 0L;
        try
        {
            using Process proc = Process.GetCurrentProcess();
            proc.Refresh();
            workingSet = proc.WorkingSet64;
            peakWorkingSet = proc.PeakWorkingSet64;
        }
        catch { }
        if (workingSet <= 0L) workingSet = ReadProcStatusBytes("VmRSS:");
        if (peakWorkingSet <= 0L) peakWorkingSet = ReadProcStatusBytes("VmHWM:");
        if (peakWorkingSet <= 0L) peakWorkingSet = workingSet;
        int gc0 = Math.Max(0, GC.CollectionCount(0) - _cycleGc0Start);
        int gc1 = Math.Max(0, GC.CollectionCount(1) - _cycleGc1Start);
        int gc2 = Math.Max(0, GC.CollectionCount(2) - _cycleGc2Start);
        int pooled = 0;
        foreach (var stack in _freeActorPool.Values) pooled += stack.Count;

        _soakSamples.Add(new
        {
            cycle = _soakCyclesCompleted,
            elapsedSec = Math.Round(elapsedSec, 4),
            exitCode = 0,
            residentSingleProcess = true,
            isLiveHost = isLive,
            frameCount = sorted.Length,
            frameP50Ms = Math.Round(p50, 4),
            frameP95Ms = Math.Round(p95, 4),
            frameP99Ms = Math.Round(p99, 4),
            frameMaxMs = Math.Round(maxMs, 4),
            workingSetBytes = workingSet,
            peakWorkingSetBytes = workingSet > 0L ? workingSet : peakWorkingSet,
            processPeakWorkingSetBytes = peakWorkingSet,
            managedHeapBytes = GC.GetTotalMemory(false),
            gcGen0Collections = gc0,
            gcGen1Collections = gc1,
            gcGen2Collections = gc2,
            activeActorEntities = _liveActorEntities.Count,
            pooledActorEntities = pooled,
            finalScore = _engine?.Variables.TryGetValue("score", out long sc) == true ? sc : 0L,
        });
    }

    private void WriteResidentSoakReport(double durationSeconds)
    {
        if (_soakReportWritten || string.IsNullOrWhiteSpace(_soakReportPath)) return;
        _soakReportWritten = true;
        var doc = new
        {
            schema = "atlantis.resident_soak_report/1",
            prototypeName = HarborRushSimulation.PrototypeName,
            workload = _workloadName,
            policy = _policy,
            residentSingleProcess = true,
            processId = Environment.ProcessId,
            usesOptimizedKernel = _engine?.UsesOptimizedKernel ?? false,
            durationSeconds = Math.Round(durationSeconds, 4),
            cyclesCompleted = _soakCyclesCompleted,
            samples = _soakSamples,
        };
        string full = Path.GetFullPath(_soakReportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
    }

    private static long ReadProcStatusBytes(string fieldPrefix)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/proc/self/status")) return 0L;
        try
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith(fieldPrefix, StringComparison.Ordinal)) continue;
                ReadOnlySpan<char> rest = line.AsSpan(fieldPrefix.Length).Trim();
                int end = 0;
                while (end < rest.Length && char.IsDigit(rest[end])) end++;
                if (end > 0 && long.TryParse(rest.Slice(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out long kib) && kib > 0L)
                    return kib * 1024L;
                break;
            }
        }
        catch { }
        return 0L;
    }

    private void ResetLiveRun(IGameContext? context)
    {
        _engine!.Reset();
        _checkpoints.Clear();
        _workloadSamples.Clear();
        _cycleFrameMs.Clear();
        _pendingActions.Clear();
        _traceWritten = false;
        _lastUpdateTimestamp = 0L;
        _minLogicalWindow = int.MaxValue;
        _minBoundWindow = int.MaxValue;
        _minSubmittedActorsWindow = int.MaxValue;
        _windowTicksChecked = 0;
        _cycleGc0Start = GC.CollectionCount(0);
        _cycleGc1Start = GC.CollectionCount(1);
        _cycleGc2Start = GC.CollectionCount(2);
        LastSummary = null;
        if (context is not null)
        {
            foreach (var kv in _liveActorEntities)
            {
                context.Commands.SetActive(kv.Value.Guid, false);
                if (!_freeActorPool.TryGetValue(kv.Value.Key, out Stack<EntityGuid>? stack))
                {
                    stack = new Stack<EntityGuid>();
                    _freeActorPool[kv.Value.Key] = stack;
                }
                stack.Push(kv.Value.Guid);
            }
        }
        _liveActorEntities.Clear();
    }

    private void SyncActorInstances(IGameContext context)
    {
        if (_engine is null || !_defaultActorTemplate.HasValue) return;
        IReadOnlyList<BehaviorActor> actors = _engine.Actors;
        int batchCount = 0;

        for (int i = 0; i < actors.Count; ++i)
        {
            BehaviorActor a = actors[i];
            if (a.Active)
            {
                var tr = new TransformData
                {
                    Position = new Vector3((float)a.X, (float)a.Y, (float)a.Z),
                    EulerAnglesRadians = Vector3.Zero,
                    Scale = Vector3.One,
                };
                if (_liveActorEntities.TryGetValue(i, out var slot))
                {
                    if (!slot.Ready)
                        _liveActorEntities[i] = (slot.Guid, slot.Key, true);
                    AppendBatchTransform(slot.Guid, tr, ref batchCount);
                }
                else
                {
                    string presKey = ResolveActorPresentationKey(a.Kind);
                    (AssetGuid Mesh, AssetGuid Material) tpl = _actorTemplates.TryGetValue(presKey, out var found) ? found : _defaultActorTemplate.Value;
                    if (_freeActorPool.TryGetValue(presKey, out Stack<EntityGuid>? stack) && stack.Count > 0)
                    {
                        EntityGuid reused = stack.Pop();
                        context.Commands.SetActive(reused, true);
                        _liveActorEntities[i] = (reused, presKey, true);
                        AppendBatchTransform(reused, tr, ref batchCount);
                    }
                    else
                    {
                        EntityGuid spawned = context.Commands.Spawn(tr, tpl.Mesh, tpl.Material, active: true);
                        _liveActorEntities[i] = (spawned, presKey, false);
                    }
                }
            }
            else if (_liveActorEntities.TryGetValue(i, out var dead))
            {
                context.Commands.SetActive(dead.Guid, false);
                if (!_freeActorPool.TryGetValue(dead.Key, out Stack<EntityGuid>? stack))
                {
                    stack = new Stack<EntityGuid>();
                    _freeActorPool[dead.Key] = stack;
                }
                stack.Push(dead.Guid);
                _liveActorEntities.Remove(i);
            }
        }

        if (batchCount > 0)
            context.World.SetTransforms(_batchGuids.AsSpan(0, batchCount), _batchTransforms.AsSpan(0, batchCount));
    }

    private void AppendBatchTransform(EntityGuid guid, TransformData tr, ref int count)
    {
        if (count >= _batchGuids.Length)
        {
            int next = _batchGuids.Length * 2;
            Array.Resize(ref _batchGuids, next);
            Array.Resize(ref _batchTransforms, next);
        }
        _batchGuids[count] = guid;
        _batchTransforms[count] = tr;
        count++;
    }

    private string ResolveActorPresentationKey(string kind)
    {
        if (_engine?.Document.ActorTypes is not null
            && _engine.Document.ActorTypes.TryGetValue(kind, out BehaviorActorTypeDef? def)
            && !string.IsNullOrEmpty(def.PresentationKey))
            return def.PresentationKey!;
        return kind;
    }

    private static bool ShouldSampleWorkloadTick(ulong tick, ulong totalTicks) =>
        tick == 1UL || tick == 250UL || tick == 301UL || tick == 600UL || tick == 900UL || tick == totalTicks || tick % 10UL == 0UL;

    private void SyncVisualFeedback(IGameContext context)
    {
        if (_engine is null || _baseTransforms.Count == 0) return;
        int activeActors = _engine.GetActiveActorCount();
        float pulse = activeActors > 0 ? 0.12f * MathF.Sin((float)_engine.Tick * 0.25f) : 0.0f;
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
        long integrity = _engine.Variables.TryGetValue("integrity", out long iv) ? iv : 100L;
        string state = _engine.IsPaused ? "PAUSED"
            : integrity <= 0L ? "DEFEAT"
            : _engine.Tick >= _engine.Document.TotalTicks ? "VICTORY"
            : "PLAYING";
        int active = _engine.GetActiveActorCount();
        string header = $"HarborRush [{_policy}] {state} T={_engine.Tick}/{_engine.Document.TotalTicks} ACT={active}";
        var parts = new List<string>(6);
        IReadOnlyList<string>? counters = _engine.Document.Presentation?.HudCounters;
        if (counters is { Count: > 0 })
        {
            for (int i = 0; i < counters.Count; ++i)
            {
                string c = counters[i];
                long v = _engine.Variables.TryGetValue(c, out long cv) ? cv : 0L;
                parts.Add($"{c.ToUpperInvariant()}={v}");
            }
        }
        else
        {
            long score = _engine.Variables.TryGetValue("score", out long sv) ? sv : 0L;
            long cleared = _engine.Variables.TryGetValue("cleared", out long cv) ? cv : 0L;
            long breached = _engine.Variables.TryGetValue("breached", out long bv) ? bv : 0L;
            parts.Add($"SCORE={score}");
            parts.Add($"CLEARED={cleared}");
            parts.Add($"BREACHED={breached}");
        }
        string counterLine = string.Join(" ", parts);
        float boxW = MathF.Max(640f, 48f + MathF.Max(header.Length * 12.8f, counterLine.Length * 12.0f));
        hud.DrawRect(16f, 16f, boxW, 82f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, boxW, 82f, 2f, HudColor.AccentCyan);
        hud.DrawText(28f, 26f, header, HudColor.White, 1.5f);
        hud.DrawText(28f, 58f, counterLine, HudColor.AccentGold, 1.4f);
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _resolvedProjectRoot is null) return;
        if (_workloadReportPath is not null)
        {
            int? minLog = _windowTicksChecked > 0 ? _minLogicalWindow : null;
            int? minBnd = _hadLiveContext && _windowTicksChecked > 0 ? _minBoundWindow : null;
            int? minSub = _hadLiveContext && _windowTicksChecked > 0 ? _minSubmittedActorsWindow : null;
            BehaviorIrEngine.WriteWorkloadReport(
                _workloadReportPath, HarborRushSimulation.PrototypeName, _workloadName, _policy, _viewportW, _viewportH, _workloadSamples,
                gpuTelemetryAvailable: _hadLiveContext,
                minLogicalActive301To900: minLog,
                minSceneBound301To900: minBnd,
                minSubmittedActors301To900: minSub,
                windowTicksChecked: _windowTicksChecked);
        }
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            LastSummary = BehaviorIrEngine.WriteTraceFromCheckpoints(
                _resolvedProjectRoot,
                HarborRushSimulation.PrototypeName,
                HarborRushSimulation.EntrySceneRelativePath,
                HarborRushSimulation.BehaviorIrRelativePath,
                _policy,
                _engine.Document,
                _checkpoints,
                _engine.Variables,
                _traceOutPath!,
                _seed,
                _engine.TickDigests,
                _executionSource,
                importRecordSha256: null,
                schedulePathOverride: _scheduleOverridePath);
            _traceWritten = true;
            return;
        }
        LastSummary = new BehaviorIrRunSummary(
            _policy,
            _engine.RecordsTickDigests ? _engine.RollingDigest : null,
            _engine.Tick,
            new Dictionary<string, long>(_engine.Variables, StringComparer.Ordinal),
            DigestRecorded: _engine.RecordsTickDigests);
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
