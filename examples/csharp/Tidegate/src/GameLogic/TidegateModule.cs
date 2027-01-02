#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace Tidegate.GameLogic;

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

// Generic v3 gridAction IGameModule: concurrent held multi-key/touch input, pooled 4-way yaw/recoil/blink rendering,
// dynamic terrain SetActive & SetEntityEmissive, bounded catch-up PresentationEvent -> Vfx/Audio drain,
// declarative HUD, and Trace.AssertRule integration (Spec 0394 R2/R5/R6/R7 / ADR 0417).
public sealed class TidegateModule : IGameModule
{
    private const int MaxQueuedPresentationEvents = 512;
    private static readonly string[] SemanticActionIds = { "moveN", "moveE", "moveS", "moveW", "fire", "pause", "restart", "exit" };
    private static readonly Dictionary<string, (string? VfxRel, string? AudioRel)> EventFeedbackAssets = new(StringComparer.Ordinal)
    {
        ["CoreDamaged"] = ("gameplay/presentation/vfx/core_hit.avfx", "gameplay/presentation/audio/core_hit.wav"),
        ["EnemyDestroyed"] = ("gameplay/presentation/vfx/explosion.avfx", "gameplay/presentation/audio/explode.wav"),
        ["EnemyFired"] = ("gameplay/presentation/vfx/muzzle_enemy.avfx", "gameplay/presentation/audio/enemy_shot.wav"),
        ["EntryWarning"] = ("gameplay/presentation/vfx/warning.avfx", "gameplay/presentation/audio/warning.wav"),
        ["OutcomeChanged"] = (null, "gameplay/presentation/audio/outcome.wav"),
        ["PlayerDestroyed"] = ("gameplay/presentation/vfx/explosion.avfx", "gameplay/presentation/audio/player_hit.wav"),
        ["PlayerFired"] = ("gameplay/presentation/vfx/muzzle.avfx", "gameplay/presentation/audio/shot.wav"),
        ["PlayerRespawned"] = ("gameplay/presentation/vfx/respawn.avfx", "gameplay/presentation/audio/respawn.wav"),
        ["ShotBlockedHardWall"] = ("gameplay/presentation/vfx/spark.avfx", "gameplay/presentation/audio/ricochet.wav"),
        ["ShotBlockedInvuln"] = ("gameplay/presentation/vfx/spark_cyan.avfx", "gameplay/presentation/audio/ricochet.wav"),
        ["WallDamaged"] = ("gameplay/presentation/vfx/spark.avfx", "gameplay/presentation/audio/wall_hit.wav"),
        ["WallDestroyed"] = ("gameplay/presentation/vfx/debris.avfx", "gameplay/presentation/audio/wall_break.wav"),
    };

    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly string? _scheduleOverridePath;
    private readonly string? _inputStreamPath;
    private readonly Dictionary<ulong, string> _captureRequests;

    private readonly Queue<BehaviorInputEvent> _manualInputQueue = new();
    private readonly BehaviorInputEvent[] _liveEventScratch = new BehaviorInputEvent[16];
    private readonly bool[] _prevHeld = new bool[5]; // moveN, moveE, moveS, moveW, fire
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(16);
    private readonly Queue<GridPresentationEvent> _queuedPresentationEvents = new(64);
    private readonly Dictionary<string, (AssetGuid Mesh, AssetGuid Material)> _actorTemplates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stack<EntityGuid>> _freePool = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (EntityGuid Guid, string Key)> _liveEnemies = new();
    private readonly Dictionary<int, (EntityGuid Guid, string Key)> _liveProjectiles = new();
    private readonly Dictionary<int, bool> _enemyEmissiveActive = new();
    private readonly Dictionary<string, VfxProgramHandle> _vfxPrograms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AudioClipId> _audioClips = new(StringComparer.Ordinal);

    private EntityGuid[] _batchGuids = new EntityGuid[64];
    private TransformData[] _batchTransforms = new TransformData[64];
    private (AssetGuid Mesh, AssetGuid Material)? _defaultTemplate;
    private EntityGuid _playerEntity;
    private string _playerEntityKey = string.Empty;
    private bool _playerSpawned;
    private bool _playerLastActive = true;
    private bool _playerEmissiveOn;

    private EntityGuid[] _wallGuids = Array.Empty<EntityGuid>();
    private bool[] _wallActive = Array.Empty<bool>();
    private int[] _wallFlashTicks = Array.Empty<int>();
    private EntityGuid[] _entryWarningGuids = Array.Empty<EntityGuid>();
    private bool[] _entryWarningLit = Array.Empty<bool>();
    private EntityGuid _coreEntity;
    private EntityGuid _coreBeaconEntity;
    private TransformData _coreBeaconBaseTransform;
    private bool _hasCoreBeaconBase;
    private int _coreFlashTicks;
    private bool _coreEmissiveOn;

    private string? _resolvedProjectRoot;
    private string? _resolvedInputStreamSha256;
    private BehaviorIrEngine? _engine;
    private GridActionEngine? _grid;
    private int _forwardedAssertionCount;
    private bool _terminalMetricsRecorded;
    private bool _traceWritten;
    private ulong _lastCheckpointTick;
    private int _updateCalls;
    private bool _hasTouchStick;

    public BehaviorIrEngine? Engine => _engine;
    public GridActionEngine? GridEngine => _grid;
    public ulong Tick => _grid?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }
    public int DrainedPresentationEventCount { get; private set; }

    public TidegateModule()
        : this(null, OperatingSystem.IsAndroid() ? "Interactive" : "center_breach", null, BehaviorIrEngine.DefaultSeed, OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed", false, null)
    {
    }

    public TidegateModule(
        string? projectRoot,
        string policy = "center_breach",
        string? traceOutPath = null,
        ulong seed = BehaviorIrEngine.DefaultSeed,
        string executionSource = "offline_module",
        bool exitOnComplete = false,
        IReadOnlyDictionary<ulong, string>? captureRequests = null,
        string? scheduleOverridePath = null,
        string? inputStreamPath = null)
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
    }

    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
        map.BindAction("moveN", KeyCode.W, KeyCode.UpArrow);
        map.BindAction("moveE", KeyCode.D, KeyCode.RightArrow);
        map.BindAction("moveS", KeyCode.S, KeyCode.DownArrow);
        map.BindAction("moveW", KeyCode.A, KeyCode.LeftArrow);
        map.BindAction("fire", KeyCode.Space);
        map.BindTouchAction("fire", 0.76f, 0.62f, 0.98f, 0.96f);
        map.BindAction("pause", KeyCode.P);
        map.BindTouchAction("pause", 0.84f, 0f, 0.92f, 0.12f);
        map.BindAction("restart", KeyCode.R);
        map.BindTouchAction("restart", 0.92f, 0f, 1f, 0.12f);
        map.BindAction("exit", KeyCode.Escape);
        map.BindTouchStick2D("move_stick", 0.16f, 0.78f, 0.12f, 0.2f);
        return map;
    }

    // Standard reflection factory consumed by AtlantisGameActivity for Intent-driven runs (Spec 0388 / 0394).
    public static IGameModule CreateFromLaunchArgs(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p)
            ? p
            : (OperatingSystem.IsAndroid() ? "Interactive" : "center_breach");
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        string? inputStream = args.TryGetValue("inputStream", out string? inp) && !string.IsNullOrWhiteSpace(inp) ? inp : null;
        string? traceOut = args.TryGetValue("traceOut", out string? tr) && !string.IsNullOrWhiteSpace(tr) ? tr : null;
        string execSource = args.TryGetValue("executionSource", out string? es) && !string.IsNullOrWhiteSpace(es)
            ? es
            : (OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed");
        bool exitOnComplete = args.TryGetValue("exitOnComplete", out string? eoc) &&
            (string.Equals(eoc, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(eoc, "1", StringComparison.Ordinal));
        Dictionary<ulong, string>? captures = null;
        if (args.TryGetValue("captures", out string? capJson) && !string.IsNullOrWhiteSpace(capJson))
        {
            using JsonDocument doc = JsonDocument.Parse(capJson);
            captures = new Dictionary<ulong, string>();
            foreach (JsonProperty kv in doc.RootElement.EnumerateObject())
            {
                if (ulong.TryParse(kv.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick) &&
                    kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                    captures[tick] = kv.Value.GetString()!;
            }
        }
        return new TidegateModule(dataRoot, policy, traceOut, TidegateSimulation.DefaultSeed, execSource, exitOnComplete, captures, schedule, inputStream);
    }

    public void EnqueueAction(string actionId, string phase = "pulse")
    {
        if (!string.IsNullOrWhiteSpace(actionId))
            _manualInputQueue.Enqueue(new BehaviorInputEvent((_grid?.Tick ?? 0UL) + 1UL, 0, actionId, 1.0, phase));
    }

    public void EnqueueInputEvent(BehaviorInputEvent ev) => _manualInputQueue.Enqueue(ev);

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _manualInputQueue.Clear();
        _queuedPresentationEvents.Clear();
        _actorTemplates.Clear();
        _freePool.Clear();
        _liveEnemies.Clear();
        _liveProjectiles.Clear();
        _enemyEmissiveActive.Clear();
        _vfxPrograms.Clear();
        _audioClips.Clear();
        Array.Clear(_prevHeld);
        _defaultTemplate = null;
        _playerSpawned = false;
        _playerEntity = default;
        _playerLastActive = true;
        _playerEmissiveOn = false;
        _coreEntity = default;
        _coreBeaconEntity = default;
        _hasCoreBeaconBase = false;
        _coreFlashTicks = 0;
        _coreEmissiveOn = false;
        _forwardedAssertionCount = 0;
        _terminalMetricsRecorded = false;
        _traceWritten = false;
        _lastCheckpointTick = 0UL;
        _updateCalls = 0;
        DrainedPresentationEventCount = 0;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        bool recordDigests = !string.IsNullOrWhiteSpace(_traceOutPath);
        _engine = TidegateSimulation.CreateEngine(root, _policy, _interactiveMode, _scheduleOverridePath, recordDigests);
        _grid = _engine.GridAction ?? throw new InvalidDataException("Behavior IR v3 module requires gridAction engine.");
        _hasTouchStick = _grid.Config.TouchStick is not null;

        // Bind input stream (explicit CLI override takes precedence, otherwise policy's declared inputStream).
        _resolvedInputStreamSha256 = null;
        string? effectiveInputPath = _inputStreamPath;
        if (string.IsNullOrWhiteSpace(effectiveInputPath) && !_interactiveMode
            && _engine.Document.Policies.TryGetValue(_policy, out BehaviorPolicyDriver? polDef)
            && string.Equals(polDef.Mode, "inputStream", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(polDef.InputStream))
        {
            string candidate = Path.Combine(root, "gameplay", "inputs", $"{polDef.InputStream}.input.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Policy '{_policy}' input stream not found: '{candidate}'.", candidate);
            effectiveInputPath = candidate;
        }
        if (!string.IsNullOrWhiteSpace(effectiveInputPath))
        {
            _engine.SetInputStream(BehaviorIrEngine.LoadInputStream(effectiveInputPath!));
            _resolvedInputStreamSha256 = BehaviorIrEngine.Sha256FileUtf8LfNoBom(effectiveInputPath!);
        }

        string scenePath = Path.Combine(root, TidegateSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var (renderables, _) = BehaviorIrEngine.LoadSceneMetadataFromSceneTxt(scenePath);
        Dictionary<string, EntityGuid> nodeMap = LoadEntityMapNodeLookup(root);

        if (_engine.Document.Presentation?.ActorMeshes is not null)
        {
            foreach (var kv in _engine.Document.Presentation.ActorMeshes)
            {
                string keyGuid = kv.Value.ToLowerInvariant();
                if (!renderables.TryGetValue(keyGuid, out var assets)) continue;
                if (!AssetGuid.TryParse(assets.MeshGuid, out AssetGuid meshId) || !AssetGuid.TryParse(assets.MaterialGuid, out AssetGuid matId)) continue;
                _actorTemplates[kv.Key] = (meshId, matId);
                _defaultTemplate ??= (meshId, matId);
                if (ctx is not null && EntityGuid.TryParse(keyGuid, out EntityGuid tplEntity) && ctx.World.Exists(tplEntity))
                    ctx.Commands.SetActive(tplEntity, false);
            }
        }

        // Bind destructible wall, core, core beacon, and entry warning entities from IR GUIDs (or entity_map node fallback).
        GridLayoutDef layout = _grid.Config.Grid;
        _wallGuids = new EntityGuid[layout.DestructibleWalls.Count];
        _wallActive = new bool[layout.DestructibleWalls.Count];
        _wallFlashTicks = new int[layout.DestructibleWalls.Count];
        for (int i = 0; i < layout.DestructibleWalls.Count; ++i)
        {
            GridDestructibleWallDef w = layout.DestructibleWalls[i];
            EntityGuid wg = ResolveGridEntityGuid(w.EntityGuid, w.Id is not null ? $"wall_{w.Id}" : $"wall_{w.X}_{w.Y}", nodeMap);
            _wallGuids[i] = wg;
            _wallActive[i] = true;
            if (ctx is not null && !wg.IsNil && ctx.World.Exists(wg))
            {
                ctx.Commands.SetActive(wg, true);
                ctx.World.SetEntityEmissive(wg, null);
            }
        }

        _coreEntity = ResolveGridEntityGuid(layout.Core.EntityGuid, "core", nodeMap);
        _coreBeaconEntity = ResolveGridEntityGuid(layout.Core.BeaconEntityGuid, "core_beacon", nodeMap);
        if (ctx is not null && !_coreBeaconEntity.IsNil && ctx.World.Exists(_coreBeaconEntity))
        {
            _coreBeaconBaseTransform = ctx.World.GetTransform(_coreBeaconEntity);
            _hasCoreBeaconBase = true;
        }

        _entryWarningGuids = new EntityGuid[layout.Entries.Count];
        _entryWarningLit = new bool[layout.Entries.Count];
        for (int i = 0; i < layout.Entries.Count; ++i)
        {
            GridEntryDef e = layout.Entries[i];
            EntityGuid eg = ResolveGridEntityGuid(e.WarningEntityGuid, $"entry_warn_{e.Id}", nodeMap);
            _entryWarningGuids[i] = eg;
            _entryWarningLit[i] = false;
            if (ctx is not null && !eg.IsNil && ctx.World.Exists(eg))
                ctx.World.SetEntityEmissive(eg, null);
        }

        if (ctx is not null)
        {
            RegisterFeedbackAssets(ctx, root);
            SyncPresentationState(ctx);
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null || _grid is null)
            throw new InvalidOperationException("TidegateModule.OnFixedTick called before OnStart.");

        int liveCount = 0;
        ulong nextTick = _grid.Tick + 1UL;
        if (context is not null)
            liveCount = CollectConcurrentLiveInputs(context, nextTick, liveCount);
        while (_manualInputQueue.Count > 0 && liveCount < _liveEventScratch.Length)
            _liveEventScratch[liveCount++] = _manualInputQueue.Dequeue();

        ulong tickBefore = _grid.Tick;
        _grid.StepTick(liveCount > 0 ? _liveEventScratch.AsSpan(0, liveCount) : ReadOnlySpan<BehaviorInputEvent>.Empty);

        // Detect clean Restart (triggered via Restart input or external Reset): restore terrain, pool, and event buffers.
        if (_grid.Tick < tickBefore || (_grid.Tick == 0UL && tickBefore > 0UL))
        {
            OnGridResetVisuals(context);
            return;
        }

        if (_grid.ExitRequested && context is not null)
            context.RequestExit();

        // Buffer all simulation presentation events so multi-tick fixed catch-up never drops VFX/Audio before OnUpdate.
        ReadOnlySpan<GridPresentationEvent> emitted = _grid.PendingEvents;
        for (int i = 0; i < emitted.Length; ++i)
        {
            GridPresentationEvent ev = emitted[i];
            if (_queuedPresentationEvents.Count >= MaxQueuedPresentationEvents)
                _queuedPresentationEvents.Dequeue();
            _queuedPresentationEvents.Enqueue(ev);
            if (ev.Kind == GridPresentationEventKind.WallDamaged && (uint)ev.PrimaryId < (uint)_wallFlashTicks.Length)
                _wallFlashTicks[ev.PrimaryId] = 8;
            else if (ev.Kind == GridPresentationEventKind.CoreDamaged)
                _coreFlashTicks = 12;
        }
        _grid.ClearPendingEvents();

        if (context is not null)
            ForwardRuleAssertions(context.Trace);

        ulong t = _grid.Tick;
        if (!string.IsNullOrWhiteSpace(_traceOutPath) && t > _lastCheckpointTick
            && (t % _engine.Document.CheckpointIntervalTicks == 0UL || _grid.IsTerminal || t == _engine.Document.TotalTicks))
        {
            _checkpoints.Add(_engine.CaptureCheckpoint());
            _lastCheckpointTick = t;
        }

        if (context is not null)
            SyncPresentationState(context);

        if (_grid.IsTerminal)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || _grid is null || context is null) return;
        _updateCalls++;
        DrainPresentationEvents(context);
        DrawLiveHud(context);

        if (_updateCalls > 1 && _captureRequests.Count > 0)
        {
            List<ulong>? done = null;
            foreach (var kv in _captureRequests)
            {
                if (_grid.Tick < kv.Key && !_grid.IsTerminal) continue;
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

        if (_exitOnComplete && _grid.IsTerminal && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (context is not null && _grid is not null)
        {
            DrainPresentationEvents(context);
            ForwardRuleAssertions(context.Trace);
        }
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        if (context is not null)
        {
            foreach (VfxProgramHandle h in _vfxPrograms.Values)
                if (h.IsValid) context.Vfx.ReleaseProgram(h);
            foreach (AudioClipId c in _audioClips.Values)
                if (c.IsValid) context.Audio.Unload(c);
        }
        _vfxPrograms.Clear();
        _audioClips.Clear();
        _liveEnemies.Clear();
        _liveProjectiles.Clear();
        _freePool.Clear();
        _queuedPresentationEvents.Clear();
        _engine = null;
        _grid = null;
    }

    // Steps offline without GPU until terminal outcome or maxTicks, optionally forwarding ruleAssertions to PlaytestTrace.
    public void RunHeadlessToCompletion(IPlaytestTrace? trace = null)
    {
        OnStart(null!);
        float fixedDt = 1.0f / TidegateSimulation.TickRateHz;
        ulong maxTicks = _engine!.Document.TotalTicks;
        for (ulong i = 0UL; i < maxTicks && !_grid!.IsTerminal; ++i)
        {
            OnFixedTick(null!, fixedDt);
            if (trace is not null) ForwardRuleAssertions(trace);
        }
        if (trace is not null) ForwardRuleAssertions(trace);
        OnShutdown(null!);
    }

    private int CollectConcurrentLiveInputs(IGameContext context, ulong tick, int count)
    {
        IInputActions actions = context.Actions;
        // Meta inputs are always polled (Pause/Restart/Exit work across Playing, Paused, and Terminal states).
        if (actions.WasActionJustPressed(SemanticActionIds[5]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[5], 1.0, "press");
        if (actions.WasActionJustPressed(SemanticActionIds[6]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[6], 1.0, "press");
        if (actions.WasActionJustPressed(SemanticActionIds[7]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[7], 1.0, "press");

        if (!_interactiveMode) return count;

        // Optional touch virtual thumbstick converted cleanly into cardinal held state.
        int stickDir = -1;
        if (_hasTouchStick)
        {
            Vector2 stick = actions.ReadAxis2D("move_stick");
            float ax = MathF.Abs(stick.X), ay = MathF.Abs(stick.Y);
            if (ax > 0.0f || ay > 0.0f)
                stickDir = ay >= ax ? (stick.Y > 0.0f ? 0 : 2) : (stick.X > 0.0f ? 1 : 3);
        }

        // Concurrent held polling for all 4 cardinal move actions + Fire (never breaks on first action).
        for (int k = 0; k < 5; ++k)
        {
            bool pressed = actions.IsActionPressed(SemanticActionIds[k]) || (k < 4 && stickDir == k);
            if (pressed && !_prevHeld[k] && count < _liveEventScratch.Length)
                _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[k], 1.0, "press");
            else if (!pressed && _prevHeld[k] && count < _liveEventScratch.Length)
                _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[k], 0.0, "release");
            _prevHeld[k] = pressed;
        }
        return count;
    }

    private void OnGridResetVisuals(IGameContext? context)
    {
        _checkpoints.Clear();
        _queuedPresentationEvents.Clear();
        Array.Clear(_prevHeld);
        Array.Clear(_wallFlashTicks);
        _coreFlashTicks = 0;
        _forwardedAssertionCount = 0;
        _terminalMetricsRecorded = false;
        _traceWritten = false;
        _lastCheckpointTick = 0UL;
        LastSummary = null;

        if (context is null) return;
        for (int i = 0; i < _wallGuids.Length; ++i)
        {
            _wallActive[i] = true;
            if (!_wallGuids[i].IsNil && context.World.Exists(_wallGuids[i]))
            {
                context.Commands.SetActive(_wallGuids[i], true);
                context.World.SetEntityEmissive(_wallGuids[i], null);
            }
        }
        for (int i = 0; i < _entryWarningGuids.Length; ++i)
        {
            _entryWarningLit[i] = false;
            if (!_entryWarningGuids[i].IsNil && context.World.Exists(_entryWarningGuids[i]))
                context.World.SetEntityEmissive(_entryWarningGuids[i], null);
        }
        if (!_coreEntity.IsNil && context.World.Exists(_coreEntity))
            context.World.SetEntityEmissive(_coreEntity, null);
        _coreEmissiveOn = false;

        foreach (var kv in _liveEnemies) ReleasePooledEntity(context, kv.Value.Guid, kv.Value.Key);
        _liveEnemies.Clear();
        _enemyEmissiveActive.Clear();
        foreach (var kv in _liveProjectiles) ReleasePooledEntity(context, kv.Value.Guid, kv.Value.Key);
        _liveProjectiles.Clear();
        SyncPresentationState(context);
    }

    private void SyncPresentationState(IGameContext context)
    {
        if (_grid is null) return;
        int batchCount = 0;
        GridActionConfig cfg = _grid.Config;
        double cellSize = cfg.Grid.CellSize;

        // 1. Player tank: exact 4-way yaw + recoil offset along -facing + invulnerability blink/emissive.
        GridPlayerSnapshot ps = _grid.PlayerSnapshot;
        if (_defaultTemplate.HasValue)
        {
            _grid.ToWorldPosition(ps.X, ps.Y, out double px, out double py, out double pz);
            float yaw = GridActionEngine.DirToYawRadians(ps.Dir);
            if (ps.RecoilTicks > 0 && cfg.Player.RecoilTicks > 0)
            {
                float recoilFrac = ps.RecoilTicks / (float)cfg.Player.RecoilTicks;
                float recoilOffset = 0.10f * (float)cellSize * recoilFrac;
                px -= MathF.Sin(yaw) * recoilOffset;
                pz -= MathF.Cos(yaw) * recoilOffset;
            }
            var playerTr = new TransformData(new Vector3((float)px, (float)py, (float)pz), new Vector3(0f, yaw, 0f), Vector3.One);
            bool visible = ps.Alive && (ps.InvulnTicks == 0 || ((_grid.Tick / 4UL) % 2UL == 0UL));
            if (!_playerSpawned)
            {
                string pk = cfg.Player.PresentationKey;
                var tpl = _actorTemplates.TryGetValue(pk, out var found) ? found : _defaultTemplate.Value;
                _playerEntity = context.Commands.Spawn(playerTr, tpl.Mesh, tpl.Material, active: visible);
                _playerEntityKey = pk;
                _playerSpawned = true;
                _playerLastActive = visible;
            }
            else
            {
                if (visible != _playerLastActive)
                {
                    context.Commands.SetActive(_playerEntity, visible);
                    _playerLastActive = visible;
                }
                if (visible) AppendBatchTransform(_playerEntity, playerTr, ref batchCount);
            }
            bool wantInvulnGlow = ps.Alive && ps.InvulnTicks > 0;
            if (wantInvulnGlow != _playerEmissiveOn && !_playerEntity.IsNil)
            {
                context.World.SetEntityEmissive(_playerEntity, wantInvulnGlow ? new Vector3(0.35f, 1.8f, 2.2f) : null);
                _playerEmissiveOn = wantInvulnGlow;
            }
        }

        // 2. Pooled enemy tanks: exact 4-way yaw + aim telegraph / hit-flash emissive.
        ReadOnlySpan<GridEnemyState> enemies = _grid.Enemies;
        for (int i = 0; i < enemies.Length; ++i)
        {
            GridEnemyState e = enemies[i];
            if (e.Active)
            {
                if (!_defaultTemplate.HasValue) continue;
                _grid.ToWorldPosition(e.X, e.Y, out double ex, out double ey, out double ez);
                var tr = new TransformData(new Vector3((float)ex, (float)ey, (float)ez), new Vector3(0f, GridActionEngine.DirToYawRadians(e.Dir), 0f), Vector3.One);
                EntityGuid eg;
                if (_liveEnemies.TryGetValue(i, out var slot))
                {
                    eg = slot.Guid;
                    AppendBatchTransform(eg, tr, ref batchCount);
                }
                else
                {
                    string typeName = _grid.EnemyTypeNames[e.TypeIndex];
                    string presKey = cfg.EnemyTypes[typeName].PresentationKey;
                    eg = AcquirePooledEntity(context, presKey, tr, out bool reused);
                    _liveEnemies[i] = (eg, presKey);
                    if (reused) AppendBatchTransform(eg, tr, ref batchCount);
                }

                bool wantEmissive = e.HitFlashTicks > 0 || e.AimFlashTicks > 0 || e.AiState == GridEnemyAiState.Aim;
                bool hadEmissive = _enemyEmissiveActive.TryGetValue(i, out bool prevEm) && prevEm;
                if (wantEmissive)
                {
                    Vector3 rgb = e.HitFlashTicks > 0 ? new Vector3(2.8f, 2.8f, 2.8f) : new Vector3(2.6f, 0.55f, 0.08f);
                    context.World.SetEntityEmissive(eg, rgb);
                    _enemyEmissiveActive[i] = true;
                }
                else if (hadEmissive)
                {
                    context.World.SetEntityEmissive(eg, null);
                    _enemyEmissiveActive[i] = false;
                }
            }
            else if (_liveEnemies.TryGetValue(i, out var dead))
            {
                if (_enemyEmissiveActive.TryGetValue(i, out bool prevEm) && prevEm)
                {
                    context.World.SetEntityEmissive(dead.Guid, null);
                    _enemyEmissiveActive[i] = false;
                }
                ReleasePooledEntity(context, dead.Guid, dead.Key);
                _liveEnemies.Remove(i);
            }
        }

        // 3. Pooled projectiles: exact 4-way yaw.
        ReadOnlySpan<GridProjectileState> projs = _grid.Projectiles;
        for (int i = 0; i < projs.Length; ++i)
        {
            GridProjectileState p = projs[i];
            if (p.Active)
            {
                if (!_defaultTemplate.HasValue) continue;
                _grid.ToWorldPosition(p.X, p.Y, out double sx, out double sy, out double sz);
                var tr = new TransformData(new Vector3((float)sx, (float)sy + 0.25f, (float)sz), new Vector3(0f, GridActionEngine.DirToYawRadians(p.Dir), 0f), Vector3.One);
                if (_liveProjectiles.TryGetValue(i, out var slot))
                {
                    AppendBatchTransform(slot.Guid, tr, ref batchCount);
                }
                else
                {
                    string presKey = p.IsPlayer ? cfg.Projectiles.Player.PresentationKey : cfg.Projectiles.Enemy.PresentationKey;
                    EntityGuid pg = AcquirePooledEntity(context, presKey, tr, out bool reused);
                    _liveProjectiles[i] = (pg, presKey);
                    if (reused) AppendBatchTransform(pg, tr, ref batchCount);
                }
            }
            else if (_liveProjectiles.TryGetValue(i, out var dead))
            {
                ReleasePooledEntity(context, dead.Guid, dead.Key);
                _liveProjectiles.Remove(i);
            }
        }

        // 4. Destructible walls SetActive + hit-flash emissive.
        ReadOnlySpan<int> wallHps = _grid.WallHps;
        for (int i = 0; i < _wallGuids.Length && i < wallHps.Length; ++i)
        {
            EntityGuid wg = _wallGuids[i];
            if (wg.IsNil || !context.World.Exists(wg)) continue;
            bool shouldBeActive = wallHps[i] > 0;
            if (shouldBeActive != _wallActive[i])
            {
                context.Commands.SetActive(wg, shouldBeActive);
                _wallActive[i] = shouldBeActive;
                if (!shouldBeActive)
                {
                    _wallFlashTicks[i] = 0;
                    context.World.SetEntityEmissive(wg, null);
                }
            }
            if (shouldBeActive && _wallFlashTicks[i] > 0)
            {
                _wallFlashTicks[i]--;
                context.World.SetEntityEmissive(wg, _wallFlashTicks[i] > 0 ? new Vector3(2.4f, 1.2f, 0.35f) : null);
            }
        }

        // 5. Wave entry warning lights SetEntityEmissive blink.
        ulong warnMask = _grid.ActiveWarningEntryMask;
        bool blinkPhase = ((_grid.Tick / 6UL) % 2UL) == 0UL;
        for (int i = 0; i < _entryWarningGuids.Length; ++i)
        {
            EntityGuid eg = _entryWarningGuids[i];
            if (eg.IsNil || !context.World.Exists(eg)) continue;
            bool lit = i < 64 && ((warnMask & (1UL << i)) != 0UL) && blinkPhase;
            if (lit != _entryWarningLit[i])
            {
                context.World.SetEntityEmissive(eg, lit ? new Vector3(3.2f, 0.35f, 0.06f) : null);
                _entryWarningLit[i] = lit;
            }
        }

        // 6. Core damage flash & rotating core beacon.
        if (_coreFlashTicks > 0)
        {
            _coreFlashTicks--;
            bool lit = _coreFlashTicks > 0;
            if (lit != _coreEmissiveOn && !_coreEntity.IsNil && context.World.Exists(_coreEntity))
            {
                context.World.SetEntityEmissive(_coreEntity, lit ? new Vector3(3.4f, 0.2f, 0.15f) : null);
                _coreEmissiveOn = lit;
            }
        }
        if (_hasCoreBeaconBase && !_coreBeaconEntity.IsNil && context.World.Exists(_coreBeaconEntity))
        {
            float spinYaw = _coreBeaconBaseTransform.EulerAnglesRadians.Y + ((float)_grid.Tick * 0.08f);
            var beaconTr = _coreBeaconBaseTransform with { EulerAnglesRadians = new Vector3(_coreBeaconBaseTransform.EulerAnglesRadians.X, spinYaw, _coreBeaconBaseTransform.EulerAnglesRadians.Z) };
            AppendBatchTransform(_coreBeaconEntity, beaconTr, ref batchCount);
        }

        if (batchCount > 0)
            context.World.SetTransforms(_batchGuids.AsSpan(0, batchCount), _batchTransforms.AsSpan(0, batchCount));
    }

    private void RegisterFeedbackAssets(IGameContext ctx, string root)
    {
        foreach (var kv in EventFeedbackAssets)
        {
            if (!string.IsNullOrEmpty(kv.Value.VfxRel) && !_vfxPrograms.ContainsKey(kv.Value.VfxRel!))
            {
                string full = Path.Combine(root, kv.Value.VfxRel!.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    VfxProgramHandle handle = ctx.Vfx.RegisterProgramAvfx(File.ReadAllBytes(full));
                    if (handle.IsValid) _vfxPrograms[kv.Value.VfxRel!] = handle;
                }
            }
            if (!string.IsNullOrEmpty(kv.Value.AudioRel) && !_audioClips.ContainsKey(kv.Value.AudioRel!))
            {
                string full = Path.Combine(root, kv.Value.AudioRel!.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    AudioClipId clip = ctx.Audio.LoadWav(full);
                    if (clip.IsValid) _audioClips[kv.Value.AudioRel!] = clip;
                }
            }
        }
    }

    private void DrainPresentationEvents(IGameContext ctx)
    {
        if (_grid is null) return;
        while (_queuedPresentationEvents.Count > 0)
        {
            GridPresentationEvent ev = _queuedPresentationEvents.Dequeue();
            DrainedPresentationEventCount++;
            string kindName = ev.Kind.ToString();
            if (!EventFeedbackAssets.TryGetValue(kindName, out var assets)) continue;
            if (!string.IsNullOrEmpty(assets.VfxRel) && _vfxPrograms.TryGetValue(assets.VfxRel!, out VfxProgramHandle prog) && prog.IsValid)
            {
                _grid.ToWorldPosition(ev.XUnits, ev.YUnits, out double wx, out double wy, out double wz);
                uint seed = (uint)(ev.Tick * 31UL + (ulong)ev.Kind * 7UL + (ulong)(ev.PrimaryId & 0xFFFF));
                ctx.Vfx.PlayOneShot(prog, new Vector3((float)wx, (float)wy + 0.35f, (float)wz), Vector3.UnitY, 1.0f, seed == 0u ? 1u : seed);
            }
            if (!string.IsNullOrEmpty(assets.AudioRel) && _audioClips.TryGetValue(assets.AudioRel!, out AudioClipId clip) && clip.IsValid)
            {
                ctx.Audio.PlaySfx(clip, 0.85f, 1.0f);
            }
        }
    }

    private void ForwardRuleAssertions(IPlaytestTrace trace)
    {
        if (_grid is null || !trace.IsEnabled) return;
        IReadOnlyList<BehaviorRuleAssertionResult> results = _grid.AssertionResults;
        while (_forwardedAssertionCount < results.Count)
        {
            BehaviorRuleAssertionResult a = results[_forwardedAssertionCount++];
            trace.AssertRule(a.Name, a.Passed, a.Detail);
        }
        if (_grid.IsTerminal && !_terminalMetricsRecorded)
        {
            _terminalMetricsRecorded = true;
            trace.RecordMetric("coreHp", _grid.CoreHp);
            trace.RecordMetric("kills", _grid.Kills);
            trace.RecordMetric("score", _grid.Score);
            trace.RecordMetric("wallsBroken", _grid.WallsBroken);
            trace.RecordMetric("firstBreachTick", _grid.FirstBreachTick);
            trace.RecordMetric("reserveLives", _grid.PlayerSnapshot.ReserveLives);
            trace.RecordMetric("terminalTick", _grid.Tick);
            trace.RecordEvent("gridAction.terminal", $"outcome={_grid.Lifecycle};defeatReason={_grid.DefeatReason}");
        }
    }

    private void DrawLiveHud(IGameContext context)
    {
        if (_grid is null) return;
        IHudView hud = context.Hud;
        hud.Clear();
        GridHudDef h = _grid.Config.Hud ?? new GridHudDef();
        var segs = new List<string>(6);
        if (h.ShowWave) segs.Add($"WAVE {_grid.CurrentWaveOneBased}/{_grid.TotalWaves}");
        if (h.ShowEnemies) segs.Add($"ENEMIES={_grid.ActiveEnemyCount}");
        if (h.ShowCoreHp) segs.Add($"CORE={_grid.CoreHp}");
        if (h.ShowLives) segs.Add($"LIVES={_grid.PlayerSnapshot.ReserveLives}");
        if (h.ShowScore) segs.Add($"SCORE={_grid.Score}");

        string header = $"Tidegate [{_policy}] {_grid.Lifecycle.ToString().ToUpperInvariant()} T={_grid.Tick}";
        string stats = string.Join("  ", segs);
        float boxW = MathF.Max(640f, 48f + MathF.Max(header.Length * 12.2f, stats.Length * 11.8f));
        hud.DrawRect(16f, 16f, boxW, 82f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, boxW, 82f, 2f, HudColor.AccentCyan);
        hud.DrawText(28f, 26f, header, HudColor.White, 1.5f);
        hud.DrawText(28f, 58f, stats, HudColor.AccentGold, 1.4f);

        if (_grid.Lifecycle is GridActionLifecycleState.Paused or GridActionLifecycleState.Victory or GridActionLifecycleState.Defeat or GridActionLifecycleState.Timeout)
        {
            float vw = hud.ViewportWidth > 0 ? hud.ViewportWidth : 1280f;
            float vh = hud.ViewportHeight > 0 ? hud.ViewportHeight : 720f;
            float pw = 520f, ph = 132f;
            float px = MathF.Floor((vw - pw) * 0.5f), py = MathF.Floor((vh - ph) * 0.5f);
            string title = _grid.Lifecycle switch
            {
                GridActionLifecycleState.Paused => "PAUSED",
                GridActionLifecycleState.Victory => "VICTORY",
                GridActionLifecycleState.Defeat => _grid.DefeatReason == GridActionDefeatReason.CoreDestroyed ? "DEFEAT: CORE DESTROYED" : "DEFEAT: OUT OF LIVES",
                _ => "TIME LIMIT REACHED",
            };
            string hint = _grid.Lifecycle == GridActionLifecycleState.Paused
                ? "[P] RESUME   [ESC] EXIT"
                : "[R] RESTART   [ESC] EXIT";
            hud.DrawRect(px, py, pw, ph, HudColor.PanelDark);
            hud.DrawOutline(px, py, pw, ph, 2f, _grid.Lifecycle == GridActionLifecycleState.Victory ? HudColor.AccentGold : HudColor.AccentCyan);
            hud.DrawText(px + 28f, py + 28f, title, HudColor.White, 1.8f);
            hud.DrawText(px + 28f, py + 76f, hint, HudColor.MutedGray, 1.4f);
        }
    }

    private EntityGuid AcquirePooledEntity(IGameContext ctx, string key, TransformData tr, out bool reused)
    {
        if (_freePool.TryGetValue(key, out Stack<EntityGuid>? stack) && stack.Count > 0)
        {
            EntityGuid g = stack.Pop();
            ctx.Commands.SetActive(g, true);
            reused = true;
            return g;
        }
        var tpl = _actorTemplates.TryGetValue(key, out var found) ? found : _defaultTemplate!.Value;
        reused = false;
        return ctx.Commands.Spawn(tr, tpl.Mesh, tpl.Material, active: true);
    }

    private void ReleasePooledEntity(IGameContext ctx, EntityGuid guid, string key)
    {
        ctx.Commands.SetActive(guid, false);
        if (!_freePool.TryGetValue(key, out Stack<EntityGuid>? stack))
        {
            stack = new Stack<EntityGuid>();
            _freePool[key] = stack;
        }
        stack.Push(guid);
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

    private static Dictionary<string, EntityGuid> LoadEntityMapNodeLookup(string root)
    {
        var map = new Dictionary<string, EntityGuid>(StringComparer.Ordinal);
        string path = Path.Combine(root, "gameplay", "parity", "entity_map.json");
        if (!File.Exists(path)) return map;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("bindings", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("nodeName", out JsonElement n) && item.TryGetProperty("entityGuid", out JsonElement g)
                        && n.ValueKind == JsonValueKind.String && g.ValueKind == JsonValueKind.String
                        && EntityGuid.TryParse(g.GetString()!, out EntityGuid eg))
                        map[n.GetString()!] = eg;
                }
            }
        }
        catch { }
        return map;
    }

    private static EntityGuid ResolveGridEntityGuid(string? explicitGuid, string fallbackNodeName, Dictionary<string, EntityGuid> nodeMap)
    {
        if (!string.IsNullOrWhiteSpace(explicitGuid) && EntityGuid.TryParse(explicitGuid!, out EntityGuid parsed))
            return parsed;
        return nodeMap.TryGetValue(fallbackNodeName, out EntityGuid fromMap) ? fromMap : default;
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _grid is null || _resolvedProjectRoot is null) return;
        Dictionary<string, long> counters = _grid.CaptureCounters();
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            string schedPath = string.IsNullOrWhiteSpace(_scheduleOverridePath)
                ? Path.Combine(_resolvedProjectRoot, "gameplay", "schedules", "baseline.schedule.json")
                : Path.GetFullPath(_scheduleOverridePath);
            string protPath = Path.Combine(_resolvedProjectRoot, "gameplay", "protection", "baseline.protection.json");
            string scenePath = Path.Combine(_resolvedProjectRoot, TidegateSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
            string irPath = Path.Combine(_resolvedProjectRoot, TidegateSimulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));
            string importRecPath = Path.Combine(_resolvedProjectRoot, "gameplay", "parity", "import_record.json");
            string? importRecSha = File.Exists(importRecPath) ? BehaviorIrEngine.Sha256FileUtf8LfNoBom(importRecPath) : null;

            var finalBuf = new StringBuilder(_checkpoints.Count * 76);
            var jsonCps = new List<object>(_checkpoints.Count);
            foreach (BehaviorIrCheckpoint cp in _checkpoints)
            {
                finalBuf.Append(cp.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
                jsonCps.Add(new
                {
                    tick = cp.Tick,
                    stateDigest = cp.StateDigest,
                    rollingDigest = cp.RollingDigest,
                    counters = cp.Counters,
                    entities = cp.Entities.Select(static e => new { entityGuid = e.EntityGuid, position = e.Position, active = e.Active }).ToArray(),
                });
            }
            string finalDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(finalBuf.ToString()))).ToLowerInvariant();
            string outcomeStr = _grid.Lifecycle.ToString();
            string defeatStr = _grid.DefeatReason.ToString();

            var traceDoc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["schema"] = "atlantis.parity_trace/2",
                ["prototypeName"] = TidegateSimulation.PrototypeName,
                ["policy"] = _policy,
                ["tickRateHz"] = _engine.Document.TickRateHz,
                ["totalTicks"] = _engine.Document.TotalTicks,
                ["terminalTick"] = _grid.Tick,
                ["outcome"] = outcomeStr,
                ["defeatReason"] = defeatStr,
                ["seed"] = _seed,
                ["executionSource"] = _executionSource,
                ["importRecordSha256"] = importRecSha,
                ["scheduleSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(schedPath),
                ["protectionSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(protPath),
                ["sceneSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(scenePath),
                ["behaviorIrSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(irPath),
                ["tickDigests"] = _grid.TickDigests,
                ["checkpoints"] = jsonCps,
                ["finalDigest"] = finalDigest,
                ["assertions"] = _grid.AssertionResults.Select(static a => new
                {
                    name = a.Name, tick = a.Tick, passed = a.Passed, metric = a.Metric,
                    actual = a.Actual, op = a.Op, expected = a.Expected, detail = a.Detail,
                }).ToArray(),
            };
            if (_resolvedInputStreamSha256 is not null)
                traceDoc["inputStreamSha256"] = _resolvedInputStreamSha256;

            string fullOut = Path.GetFullPath(_traceOutPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
            _traceWritten = true;
            LastSummary = new BehaviorIrRunSummary(_policy, finalDigest, _grid.Tick, counters, DigestRecorded: true);
            return;
        }
        LastSummary = new BehaviorIrRunSummary(_policy, _grid.RecordsTickDigests ? _grid.RollingDigest : null, _grid.Tick, counters, DigestRecorded: _grid.RecordsTickDigests);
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
