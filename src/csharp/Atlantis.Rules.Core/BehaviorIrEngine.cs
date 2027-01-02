using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlantis.Rules.Core;

public sealed class BehaviorActor
{
    public required string ItemId { get; set; }
    public string Kind { get; set; } = "default";
    public int Lane { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public int Hp { get; set; }
    public int Reward { get; set; }
    public double VxPerTick { get; set; }
    public bool Active { get; set; }
    public HashSet<string>? TriggeredZones { get; set; }
    internal ulong TriggeredZoneMask { get; set; }
}

public sealed record BehaviorObservedSnapshot(
    string EntityGuid,
    double[] Position,
    bool Active);

public sealed record BehaviorIrCheckpoint(
    ulong Tick,
    string StateDigest,
    string RollingDigest,
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyList<BehaviorObservedSnapshot> Entities);

public sealed record BehaviorIrRunSummary(
    string Policy,
    string? FinalDigest,
    ulong TotalTicks,
    IReadOnlyDictionary<string, long> FinalVariables,
    bool DigestRecorded = true);

public sealed record SceneCameraInfo(
    Matrix4x4 WorldMatrix,
    float FovYRad,
    float NearZ,
    float FarZ);

public sealed record BehaviorWorkloadSample(
    ulong Tick,
    int LogicalActive,
    int? SceneBound,
    int FrustumVisible,
    int? SubmittedInstances,
    double MinProjectedAreaPx,
    double MaxProjectedAreaPx,
    int OccludedSampleCount,
    double TickMs,
    long GcAllocatedBytes,
    int? TotalSceneDrawItems = null);

// Deterministic runtime-safe executor for atlantis.behavior_ir/1 with per-tick rolling digest & 4x4 affine scene eval (Spec 0368 / Spec 0372).
public sealed class BehaviorIrEngine
{
    public const ulong DefaultSeed = 20270101UL;

    private readonly BehaviorIrDocument _ir;
    private readonly RuleScheduleDocument _schedule;
    private readonly IReadOnlyDictionary<string, double[]> _worldPos;
    private readonly IReadOnlyDictionary<string, Matrix4x4> _worldMatrices;
    private readonly List<(BehaviorTriggerZone Zone, Matrix4x4 InvWorld)> _sortedActiveZones = new();
    private readonly HashSet<string> _firedOneShotZones = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BehaviorActionRule> _actionsById;
    private readonly Dictionary<string, ulong> _actionNextReady;
    private readonly string[] _sortedVarNames;
    private readonly string[] _sortedActionIds;
    private readonly Dictionary<string, long> _vars;
    private readonly BehaviorPolicyDriver _policyDriver;
    private readonly List<BehaviorActor> _actors;
    private readonly HashSet<int>[] _emitterPreferredLanes;
    private readonly double _spawnDeltaX;
    private readonly StringBuilder _stateBuf = new(256);
    private readonly StringBuilder _rollBuf = new(320);
    private readonly List<string> _tickDigests;
    private readonly List<BehaviorInputEvent> _inputStream = new();
    private readonly bool _useOptimizedKernel;
    private readonly bool _recordTickDigests;
    private readonly GridActionEngine? _gridEngine;
    private readonly BehaviorInputEvent[] _singleEventScratch = new BehaviorInputEvent[1];

    // O1 zero-alloc hot-path structures: pre-sorted spawn cursor, integer var/action slots & compact active-actor table (Spec 0378 R2).
    private readonly PreparedSpawn[] _sortedSpawns;
    private readonly BehaviorActor[] _actorPool;
    private int[] _activeIndices;
    private int _activeCount;
    private int _scheduleCursor;
    private readonly Dictionary<string, int> _varIndexByName;
    private readonly long[] _varValues;
    private readonly long[] _varInitials;
    private readonly long[] _varMins;
    private readonly long[] _varMaxs;
    private readonly bool[] _varHasMin;
    private readonly bool[] _varHasMax;
    private readonly SlotBackedVarView _varView;
    private readonly int _onSpawnVarIdx, _onClearVarIdx, _onClearRewardVarIdx, _onBreachVarIdx, _onBreachDecVarIdx;
    private readonly Dictionary<string, int> _actionIndexById;
    private readonly PreparedAction[] _preparedActions;
    private readonly ulong[] _actionNextReadyArr;
    private readonly int _policySingleActionIdx;
    private readonly int[] _policyAlternateIndices;
    private readonly PreparedEmitter[] _preparedEmitters;
    private readonly PreparedZone[] _preparedZones;
    private ulong _firedOneShotMask;
    private byte[] _utf8Scratch = new byte[1024];

    private int _inputCursor;
    private int _policyCursor;
    private ulong _rngState;
    private bool _paused;
    private string _rollingDigest = new('0', 64);
    private string _lastTickDigest = new('0', 16);

    public BehaviorIrDocument Document => _ir;
    public GridActionEngine? GridAction => _gridEngine;
    public string Policy { get; }
    public ulong Tick { get => _gridEngine?.Tick ?? _tickField; private set => _tickField = value; }
    private ulong _tickField;
    public ulong RngState => _gridEngine?.RngState ?? _rngState;
    public bool IsPaused => _gridEngine?.IsPaused ?? _paused;
    public bool IsTerminal => _gridEngine?.IsTerminal ?? (_tickField >= _ir.TotalTicks);
    public bool UsesOptimizedKernel => _useOptimizedKernel;
    public bool RecordsTickDigests => _recordTickDigests;
    public string RollingDigest => _gridEngine?.RollingDigest ?? _rollingDigest;
    public string LastTickDigest => _gridEngine?.LastTickDigest ?? _lastTickDigest;
    public IReadOnlyList<string> TickDigests => _gridEngine?.TickDigests ?? _tickDigests;
    public IReadOnlyDictionary<string, long> Variables => _gridEngine is not null ? _gridEngine.CaptureCounters() : (_useOptimizedKernel ? _varView : _vars);
    public IReadOnlyList<BehaviorActor> Actors => _actors;

    private readonly struct PreparedSpawn
    {
        public readonly ulong AtTick;
        public readonly string ItemId;
        public readonly string Kind;
        public readonly int Lane;
        public readonly double Z;
        public readonly int Hp;
        public readonly int Reward;
        public readonly double VxPerTick;

        public PreparedSpawn(ulong atTick, string itemId, string kind, int lane, double z, int hp, int reward, double vx)
        {
            AtTick = atTick; ItemId = itemId; Kind = kind; Lane = lane; Z = z; Hp = hp; Reward = reward; VxPerTick = vx;
        }
    }

    private readonly struct PreparedAction
    {
        public readonly double PosX, PosZ, RadiusSq;
        public readonly int Damage, IncrementVarIdx;
        public readonly ulong CooldownTicks, InitialDelayTicks;

        public PreparedAction(double posX, double posZ, double radiusSq, int damage, int incVarIdx, ulong cooldown, ulong initialDelay)
        {
            PosX = posX; PosZ = posZ; RadiusSq = radiusSq; Damage = damage; IncrementVarIdx = incVarIdx; CooldownTicks = cooldown; InitialDelayTicks = initialDelay;
        }
    }

    private readonly struct PreparedEmitter
    {
        public readonly ulong IntervalTicks;
        public readonly double PosX, PosZ, MaxRangeSq;
        public readonly int Damage;
        public readonly bool HasPreferredLanes;
        public readonly ulong PreferredLaneMask;
        public readonly HashSet<int>? PreferredLaneOverflow;

        public PreparedEmitter(ulong interval, double posX, double posZ, double maxRangeSq, int damage, bool hasPref, ulong mask, HashSet<int>? overflow)
        {
            IntervalTicks = interval; PosX = posX; PosZ = posZ; MaxRangeSq = maxRangeSq; Damage = damage; HasPreferredLanes = hasPref; PreferredLaneMask = mask; PreferredLaneOverflow = overflow;
        }
    }

    private readonly struct PreparedZone
    {
        public readonly BehaviorTriggerZone Zone;
        public readonly Matrix4x4 InvWorld;
        public readonly string ZoneId;
        public readonly bool IsBreach, OneShot;
        public readonly int IncVarIdx, AddVarIdx;
        public readonly long AddDelta;

        public PreparedZone(BehaviorTriggerZone zone, Matrix4x4 invWorld, string zoneId, bool isBreach, bool oneShot, int incVarIdx, int addVarIdx, long addDelta)
        {
            Zone = zone; InvWorld = invWorld; ZoneId = zoneId; IsBreach = isBreach; OneShot = oneShot; IncVarIdx = incVarIdx; AddVarIdx = addVarIdx; AddDelta = addDelta;
        }
    }

    private sealed class SlotBackedVarView : IReadOnlyDictionary<string, long>
    {
        private readonly Dictionary<string, int> _index;
        private readonly long[] _values;
        public SlotBackedVarView(Dictionary<string, int> index, long[] values) { _index = index; _values = values; }
        public long this[string key] => _values[_index[key]];
        public IEnumerable<string> Keys => _index.Keys;
        public IEnumerable<long> Values => _values;
        public int Count => _index.Count;
        public bool ContainsKey(string key) => _index.ContainsKey(key);
        public bool TryGetValue(string key, out long value)
        {
            if (_index.TryGetValue(key, out int idx)) { value = _values[idx]; return true; }
            value = 0L;
            return false;
        }
        public IEnumerator<KeyValuePair<string, long>> GetEnumerator()
        {
            foreach (var kv in _index) yield return new KeyValuePair<string, long>(kv.Key, _values[kv.Value]);
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Binary-compatible 6-parameter overload forwarding to the dual-mode constructor with O1 optimized kernel enabled by default.
    public BehaviorIrEngine(
        BehaviorIrDocument document,
        RuleScheduleDocument schedule,
        IReadOnlyDictionary<string, double[]> entityWorldPositions,
        string policy,
        bool interactiveMode = false,
        IReadOnlyDictionary<string, Matrix4x4>? entityWorldMatrices = null)
        : this(document, schedule, entityWorldPositions, policy, interactiveMode, entityWorldMatrices, useOptimizedKernel: true, recordTickDigests: true)
    {
    }

    public BehaviorIrEngine(
        BehaviorIrDocument document,
        RuleScheduleDocument schedule,
        IReadOnlyDictionary<string, double[]> entityWorldPositions,
        string policy,
        bool interactiveMode,
        IReadOnlyDictionary<string, Matrix4x4>? entityWorldMatrices,
        bool useOptimizedKernel,
        bool recordTickDigests = true)
    {
        _ir = document;
        _schedule = schedule;
        _worldPos = entityWorldPositions;
        _worldMatrices = entityWorldMatrices ?? BuildTranslationMatrices(entityWorldPositions);
        _useOptimizedKernel = useOptimizedKernel;
        _recordTickDigests = recordTickDigests;
        Policy = policy;

        if (_ir.Policies.TryGetValue(policy, out BehaviorPolicyDriver? driver))
            _policyDriver = driver;
        else if (interactiveMode)
            _policyDriver = new BehaviorPolicyDriver("none");
        else
            throw new InvalidDataException($"[BIR_REF] Policy '{policy}' is not declared in Behavior IR.");

        _rngState = _ir.Rng?.Seed ?? 0UL;

        if (_ir.IsGridAction)
        {
            _gridEngine = new GridActionEngine(_ir, recordTickDigests, useOptimizedKernel);
            _vars = new Dictionary<string, long>(StringComparer.Ordinal);
            _sortedVarNames = Array.Empty<string>();
            _sortedActionIds = Array.Empty<string>();
            _actionsById = new Dictionary<string, BehaviorActionRule>(StringComparer.Ordinal);
            _actionNextReady = new Dictionary<string, ulong>(StringComparer.Ordinal);
            _actors = new List<BehaviorActor>();
            _emitterPreferredLanes = Array.Empty<HashSet<int>>();
            _tickDigests = new List<string>();
            _sortedSpawns = Array.Empty<PreparedSpawn>();
            _actorPool = Array.Empty<BehaviorActor>();
            _activeIndices = Array.Empty<int>();
            _varIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
            _varValues = Array.Empty<long>();
            _varInitials = Array.Empty<long>();
            _varMins = Array.Empty<long>();
            _varMaxs = Array.Empty<long>();
            _varHasMin = Array.Empty<bool>();
            _varHasMax = Array.Empty<bool>();
            _varView = new SlotBackedVarView(_varIndexByName, _varValues);
            _actionIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
            _preparedActions = Array.Empty<PreparedAction>();
            _actionNextReadyArr = Array.Empty<ulong>();
            _policyAlternateIndices = Array.Empty<int>();
            _preparedEmitters = Array.Empty<PreparedEmitter>();
            _preparedZones = Array.Empty<PreparedZone>();
            return;
        }

        _vars = new Dictionary<string, long>(_ir.Variables.Count, StringComparer.Ordinal);
        foreach (var kv in _ir.Variables)
        {
            if (kv.Value.Initial < BehaviorIrCodec.MinSafeInteger || kv.Value.Initial > BehaviorIrCodec.MaxSafeInteger)
                throw new InvalidDataException($"[BIR_RANGE] Variable '{kv.Key}' initial exceeds safe integer domain.");
            _vars[kv.Key] = kv.Value.Initial;
        }
        _sortedVarNames = _ir.Variables.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

        _actionsById = new Dictionary<string, BehaviorActionRule>(_ir.Actions.Count, StringComparer.Ordinal);
        _actionNextReady = new Dictionary<string, ulong>(_ir.Actions.Count, StringComparer.Ordinal);
        foreach (BehaviorActionRule a in _ir.Actions)
        {
            RequireWorldPos(a.EntityGuid);
            _actionsById[a.Id] = a;
            _actionNextReady[a.Id] = a.InitialDelayTicks;
        }
        _sortedActionIds = _actionsById.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

        _emitterPreferredLanes = new HashSet<int>[_ir.Emitters.Count];
        for (int i = 0; i < _ir.Emitters.Count; ++i)
        {
            RequireWorldPos(_ir.Emitters[i].EntityGuid);
            _emitterPreferredLanes[i] = new HashSet<int>(_ir.Emitters[i].PreferredLanes);
        }
        foreach (BehaviorObservedEntity obs in _ir.ObservedEntities)
            RequireWorldPos(obs.EntityGuid);

        // Precompute inverse world matrices and canonical (priority DESC, zoneId ASC) order for v2 active trigger zones (Spec 0375 R2).
        if (_ir.Version >= 2)
        {
            foreach (BehaviorTriggerZone tz in _ir.TriggerZones
                .Where(static z => z.TriggerKind != "passive")
                .OrderByDescending(static z => z.Priority)
                .ThenBy(static z => z.ZoneId ?? z.EntityGuid, StringComparer.Ordinal))
            {
                RequireWorldPos(tz.EntityGuid);
                if (!_worldMatrices.TryGetValue(tz.EntityGuid, out Matrix4x4 worldMat))
                    throw new InvalidDataException($"[BIR_REF] Missing scene world matrix for triggerZone '{tz.ZoneId}'.");
                if (MathF.Abs(worldMat.GetDeterminant()) < 1e-6f || !Matrix4x4.Invert(worldMat, out Matrix4x4 invWorld))
                    throw new InvalidDataException($"[BIR_SINGULAR_TRANSFORM] Trigger zone '{tz.ZoneId}' ({tz.EntityGuid}) has singular world transform.");
                _sortedActiveZones.Add((tz, invWorld));
            }
        }

        _actors = new List<BehaviorActor>(Math.Max(16, schedule.Items.Count));
        _tickDigests = new List<string>(recordTickDigests ? (int)Math.Min(document.TotalTicks, 65536UL) : 0);
        _spawnDeltaX = _ir.ActorSpawn.GoalX - _ir.ActorSpawn.SpawnX;

        // Pre-bind integer variable slots in sorted canonical order (Spec 0378 R2 O1).
        int vc = _sortedVarNames.Length;
        _varIndexByName = new Dictionary<string, int>(vc, StringComparer.Ordinal);
        _varValues = new long[vc];
        _varInitials = new long[vc];
        _varMins = new long[vc];
        _varMaxs = new long[vc];
        _varHasMin = new bool[vc];
        _varHasMax = new bool[vc];
        for (int i = 0; i < vc; ++i)
        {
            string vn = _sortedVarNames[i];
            BehaviorVariableDef def = _ir.Variables[vn];
            _varIndexByName[vn] = i;
            _varValues[i] = def.Initial;
            _varInitials[i] = def.Initial;
            _varHasMin[i] = def.Min.HasValue;
            _varMins[i] = def.Min ?? 0L;
            _varHasMax[i] = def.Max.HasValue;
            _varMaxs[i] = def.Max ?? 0L;
        }
        _varView = new SlotBackedVarView(_varIndexByName, _varValues);

        BehaviorActorSpawnRule sp = _ir.ActorSpawn;
        _onSpawnVarIdx = _varIndexByName[sp.OnSpawnIncrementVar];
        _onClearVarIdx = _varIndexByName[sp.OnClearIncrementVar];
        _onClearRewardVarIdx = _varIndexByName[sp.OnClearAddRewardVar];
        _onBreachVarIdx = _varIndexByName[sp.OnBreachIncrementVar];
        _onBreachDecVarIdx = _varIndexByName[sp.OnBreachDecrementVar];

        // Pre-bind actions in sorted canonical order so cooldown arrays avoid dictionary hashing.
        int ac = _sortedActionIds.Length;
        _actionIndexById = new Dictionary<string, int>(ac, StringComparer.Ordinal);
        _preparedActions = new PreparedAction[ac];
        _actionNextReadyArr = new ulong[ac];
        for (int i = 0; i < ac; ++i)
        {
            string id = _sortedActionIds[i];
            BehaviorActionRule a = _actionsById[id];
            double[] p = _worldPos[a.EntityGuid];
            _actionIndexById[id] = i;
            _preparedActions[i] = new PreparedAction(
                p[0], p[2], a.Radius * a.Radius, a.Damage,
                a.IncrementVar is not null ? _varIndexByName[a.IncrementVar] : -1,
                a.CooldownTicks, a.InitialDelayTicks);
            _actionNextReadyArr[i] = a.InitialDelayTicks;
        }
        _policySingleActionIdx = _policyDriver.Mode == "repeat" && _policyDriver.Action is not null ? _actionIndexById[_policyDriver.Action] : -1;
        _policyAlternateIndices = _policyDriver.Mode == "alternate" && _policyDriver.Actions is not null
            ? _policyDriver.Actions.Select(id => _actionIndexById[id]).ToArray()
            : Array.Empty<int>();

        // Pre-bind emitters with fast 64-lane bitmask when all preferred lanes are in [0..63].
        _preparedEmitters = new PreparedEmitter[_ir.Emitters.Count];
        for (int i = 0; i < _ir.Emitters.Count; ++i)
        {
            BehaviorEmitterRule em = _ir.Emitters[i];
            double[] p = _worldPos[em.EntityGuid];
            double maxRangeSq = em.MaxRange.HasValue ? em.MaxRange.Value * em.MaxRange.Value : double.PositiveInfinity;
            ulong laneMask = 0UL;
            bool overflow = false;
            foreach (int ln in em.PreferredLanes)
            {
                if (ln >= 0 && ln < 64) laneMask |= 1UL << ln;
                else overflow = true;
            }
            _preparedEmitters[i] = new PreparedEmitter(
                em.IntervalTicks, p[0], p[2], maxRangeSq, em.Damage,
                em.PreferredLanes.Count > 0, laneMask, overflow ? _emitterPreferredLanes[i] : null);
        }

        // Pre-bind active trigger zones with integer var indices.
        _preparedZones = new PreparedZone[_sortedActiveZones.Count];
        for (int i = 0; i < _sortedActiveZones.Count; ++i)
        {
            var (tz, invW) = _sortedActiveZones[i];
            _preparedZones[i] = new PreparedZone(
                tz, invW, tz.ZoneId ?? tz.EntityGuid,
                tz.TriggerKind == "breach", tz.OneShot,
                tz.OnEnterIncrementVar is not null ? _varIndexByName[tz.OnEnterIncrementVar] : -1,
                tz.OnEnterAddVar is not null && tz.OnEnterDelta != 0L ? _varIndexByName[tz.OnEnterAddVar] : -1,
                tz.OnEnterDelta);
        }

        // Pre-sort schedule items stably by (AtTick ASC, OriginalIndex ASC) and pre-allocate actor pool for 0 B/tick steady-state runs.
        ValidateScheduleActorBounds(_ir, schedule);
        int sc = schedule.Items.Count;
        if (useOptimizedKernel && sc > 0)
        {
            var order = new int[sc];
            for (int i = 0; i < sc; ++i) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int cmp = schedule.Items[a].AtTick.CompareTo(schedule.Items[b].AtTick);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            _sortedSpawns = new PreparedSpawn[sc];
            _actorPool = new BehaviorActor[sc];
            for (int i = 0; i < sc; ++i)
            {
                RuleScheduleItem item = schedule.Items[order[i]];
                double z = item.Lane >= 0 && item.Lane < sp.LaneZ.Count ? sp.LaneZ[item.Lane] : 0.0;
                double hpScale = 1.0, speedScale = 1.0, rewardScale = 1.0;
                if (_ir.ActorTypes is not null && _ir.ActorTypes.TryGetValue(item.Kind, out BehaviorActorTypeDef? at))
                {
                    hpScale = at.HpScale; speedScale = at.SpeedScale; rewardScale = at.RewardScale;
                }
                int hp = ComputeScaledInt32(item.MaxHp, hpScale, 1, $"actor '{item.ItemId}' maxHp");
                int reward = ComputeScaledInt32(item.Reward, rewardScale, 0, $"actor '{item.ItemId}' reward");
                double vx = (_spawnDeltaX / Math.Max(1.0, (double)item.MaxDwellTicks)) * speedScale;
                _sortedSpawns[i] = new PreparedSpawn(item.AtTick, item.ItemId, item.Kind, item.Lane, z, hp, reward, vx);
                _actorPool[i] = new BehaviorActor { ItemId = item.ItemId, Kind = item.Kind };
            }
            _activeIndices = new int[Math.Max(16, sc)];
        }
        else
        {
            _sortedSpawns = Array.Empty<PreparedSpawn>();
            _actorPool = Array.Empty<BehaviorActor>();
            _activeIndices = Array.Empty<int>();
        }
    }

    // Shared TS/C# Int32 safe-range rounding preventing silent Int32 wraparound on large actorTypes scales (Spec 0384 R3 / M8).
    public static int ComputeScaledInt32(int baseValue, double scale, int minValue, string fieldLabel)
    {
        double raw = baseValue * scale;
        if (!double.IsFinite(raw))
            throw new InvalidDataException($"[BIR_OVERFLOW] Scaled {fieldLabel} ({baseValue} * {scale}) is non-finite.");
        double rounded = Math.Round(raw, MidpointRounding.AwayFromZero);
        if (rounded > int.MaxValue || rounded < int.MinValue)
            throw new InvalidDataException($"[BIR_OVERFLOW] Scaled {fieldLabel} ({baseValue} * {scale} = {rounded}) exceeds shared Int32 bounds [{minValue}, {int.MaxValue}].");
        return Math.Max(minValue, (int)rounded);
    }

    public static void ValidateScheduleActorBounds(BehaviorIrDocument ir, RuleScheduleDocument schedule)
    {
        for (int i = 0; i < schedule.Items.Count; ++i)
        {
            RuleScheduleItem item = schedule.Items[i];
            double hpScale = 1.0, rewardScale = 1.0;
            if (ir.ActorTypes is not null && ir.ActorTypes.TryGetValue(item.Kind, out BehaviorActorTypeDef? at))
            {
                hpScale = at.HpScale;
                rewardScale = at.RewardScale;
            }
            _ = ComputeScaledInt32(item.MaxHp, hpScale, 1, $"actor '{item.ItemId}' maxHp");
            _ = ComputeScaledInt32(item.Reward, rewardScale, 0, $"actor '{item.ItemId}' reward");
        }
    }

    // Reads actual O1 toggle from gameplay/optimization/optimization_state.json so N0/N1 execute their packaged kernel (Spec 0384 R1 / B2).
    public static bool ReadO1OptimizedKernelFromProject(string projectDir, bool defaultValue = false)
    {
        string statePath = Path.Combine(projectDir, "gameplay", "optimization", "optimization_state.json");
        if (!File.Exists(statePath)) return defaultValue;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8));
        if (!doc.RootElement.TryGetProperty("o1OptimizedKernel", out JsonElement el)
            || (el.ValueKind != JsonValueKind.True && el.ValueKind != JsonValueKind.False))
            throw new InvalidDataException($"[OPT_STATE] Missing boolean 'o1OptimizedKernel' in '{statePath}'.");
        return el.GetBoolean();
    }

    public void SetPaused(bool paused)
    {
        if (_gridEngine is not null)
        {
            if (paused != _gridEngine.IsPaused) _gridEngine.TryTogglePause();
            return;
        }
        _paused = paused;
    }

    // Resets simulation deterministically back to tick 0 for clean Start/Pause/Restart workflows (Spec 0376 R2/R3).
    public void Reset()
    {
        if (_gridEngine is not null)
        {
            _gridEngine.Reset();
            return;
        }
        Tick = 0UL;
        _rngState = _ir.Rng?.Seed ?? 0UL;
        Array.Copy(_varInitials, _varValues, _varInitials.Length);
        for (int i = 0; i < _preparedActions.Length; ++i)
            _actionNextReadyArr[i] = _preparedActions[i].InitialDelayTicks;
        if (!_useOptimizedKernel)
        {
            foreach (var kv in _ir.Variables) _vars[kv.Key] = kv.Value.Initial;
            foreach (BehaviorActionRule a in _ir.Actions) _actionNextReady[a.Id] = a.InitialDelayTicks;
        }
        _actors.Clear();
        _activeCount = 0;
        _scheduleCursor = 0;
        _firedOneShotMask = 0UL;
        if (_firedOneShotZones.Count > 0) _firedOneShotZones.Clear();
        _tickDigests.Clear();
        _inputCursor = 0;
        _policyCursor = 0;
        _paused = false;
        _rollingDigest = new('0', 64);
        _lastTickDigest = new('0', 16);
    }

    // Zero-allocation 64-bit exact per-tick state hash covering tick, cursor, RNG, variables, cooldowns & all active actors (Spec 0384).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public ulong ComputeFastStateHash64()
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        static ulong Mix(ulong h, ulong v) => (h ^ v) * fnvPrime;

        ulong h = Mix(fnvOffset, Tick);
        h = Mix(h, (ulong)(uint)_policyCursor);
        h = Mix(h, _rngState);
        for (int i = 0; i < _sortedVarNames.Length; ++i)
        {
            long val = _useOptimizedKernel ? _varValues[i] : _vars[_sortedVarNames[i]];
            h = Mix(h, unchecked((ulong)val));
        }
        for (int i = 0; i < _sortedActionIds.Length; ++i)
        {
            ulong cd = _useOptimizedKernel ? _actionNextReadyArr[i] : _actionNextReady[_sortedActionIds[i]];
            h = Mix(h, cd);
        }
        if (_useOptimizedKernel)
        {
            h = Mix(h, (ulong)(uint)_activeCount);
            for (int k = 0; k < _activeCount; ++k)
            {
                BehaviorActor a = _actors[_activeIndices[k]];
                h = Mix(h, (ulong)(uint)StringComparer.Ordinal.GetHashCode(a.ItemId));
                h = Mix(h, (ulong)(uint)a.Lane);
                h = Mix(h, unchecked((ulong)a.Hp));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.X))));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.Y))));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.Z))));
            }
        }
        else
        {
            int activeCount = 0;
            for (int i = 0; i < _actors.Count; ++i)
                if (_actors[i].Active) activeCount++;
            h = Mix(h, (ulong)(uint)activeCount);
            for (int i = 0; i < _actors.Count; ++i)
            {
                BehaviorActor a = _actors[i];
                if (!a.Active) continue;
                h = Mix(h, (ulong)(uint)StringComparer.Ordinal.GetHashCode(a.ItemId));
                h = Mix(h, (ulong)(uint)a.Lane);
                h = Mix(h, unchecked((ulong)a.Hp));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.X))));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.Y))));
                h = Mix(h, unchecked((ulong)BitConverter.DoubleToInt64Bits(Round4(a.Z))));
            }
        }
        return h;
    }

    public int GetActiveActorCount()
    {
        if (_useOptimizedKernel) return _activeCount;
        int count = 0;
        for (int i = 0; i < _actors.Count; ++i)
            if (_actors[i].Active) count++;
        return count;
    }

    // Evaluates logical active actors against active camera frustum & screen coverage for atlantis.workload_telemetry/1 (Spec 0376 / Spec 0384 R3).
    public BehaviorWorkloadSample CaptureWorkloadSample(
        SceneCameraInfo? camera,
        int viewportWidth,
        int viewportHeight,
        int? sceneBoundCount,
        int? submittedInstances,
        double tickMs,
        long gcAllocatedBytes,
        float actorBoundingRadius = 0.45f,
        int? totalSceneDrawItems = null)
    {
        int logicalActive = 0, frustumVisible = 0, occluded = 0;
        double minArea = double.PositiveInfinity, maxArea = 0.0;
        Matrix4x4 viewMat = Matrix4x4.Identity;
        double tanHalfFov = 0.5, aspect = viewportHeight > 0 ? (double)viewportWidth / viewportHeight : 16.0 / 9.0, focalPx = 400.0;
        float nearZ = 0.1f, farZ = 200.0f;
        bool hasCam = camera is not null && Matrix4x4.Invert(camera.WorldMatrix, out viewMat);
        if (hasCam)
        {
            tanHalfFov = Math.Tan(camera!.FovYRad * 0.5);
            focalPx = (viewportHeight * 0.5) / Math.Max(1e-5, tanHalfFov);
            nearZ = camera.NearZ;
            farZ = camera.FarZ;
        }
        var screenCells = hasCam ? new HashSet<long>() : null;

        for (int i = 0; i < _actors.Count; ++i)
        {
            BehaviorActor a = _actors[i];
            if (!a.Active) continue;
            logicalActive++;
            if (!hasCam) continue;
            Vector3 vp = Vector3.Transform(new Vector3((float)a.X, (float)a.Y, (float)a.Z), viewMat);
            double depth = -vp.Z;
            if (depth < nearZ || depth > farZ) continue;
            double ndcX = vp.X / (depth * tanHalfFov * aspect);
            double ndcY = vp.Y / (depth * tanHalfFov);
            if (Math.Abs(ndcX) > 1.0 || Math.Abs(ndcY) > 1.0) continue;
            frustumVisible++;
            double radiusPx = (actorBoundingRadius * focalPx) / depth;
            double areaPx = Math.PI * radiusPx * radiusPx;
            if (areaPx < minArea) minArea = areaPx;
            if (areaPx > maxArea) maxArea = areaPx;
            int cx = (int)Math.Floor((ndcX * 0.5 + 0.5) * viewportWidth / 4.0);
            int cy = (int)Math.Floor((0.5 - ndcY * 0.5) * viewportHeight / 4.0);
            if (!screenCells!.Add(((long)cx << 32) | (uint)cy)) occluded++;
        }

        if (frustumVisible == 0) minArea = 0.0;
        return new BehaviorWorkloadSample(
            Tick,
            logicalActive,
            sceneBoundCount,
            frustumVisible,
            submittedInstances,
            Math.Round(minArea, 2),
            Math.Round(maxArea, 2),
            occluded,
            Math.Round(tickMs, 4),
            gcAllocatedBytes,
            totalSceneDrawItems);
    }

    public static IReadOnlyList<BehaviorInputEvent> LoadInputStream(string path) =>
        ParseInputStream(File.ReadAllBytes(path));

    // Parses canonical {tick, sequence, actionId, value} streams (object envelope or bare array, Spec 0376 R2).
    public static IReadOnlyList<BehaviorInputEvent> ParseInputStream(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) utf8 = utf8[3..];
        using JsonDocument doc = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement arr;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            arr = doc.RootElement;
        else if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("events", out JsonElement evEl) && evEl.ValueKind == JsonValueKind.Array)
            arr = evEl;
        else
            throw new InvalidDataException("[BIR_INPUT] Input stream must be a JSON array or object with 'events' array.");

        var list = new List<BehaviorInputEvent>(arr.GetArrayLength());
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("tick", out JsonElement tEl) || !tEl.TryGetUInt64(out ulong tick)
                || !item.TryGetProperty("sequence", out JsonElement sEl) || !sEl.TryGetInt32(out int seq)
                || !item.TryGetProperty("actionId", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("[BIR_INPUT] Each input event requires integer tick/sequence and string actionId.");
            double val = item.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetDouble() : 1.0;
            string phase = "pulse";
            if (item.TryGetProperty("phase", out JsonElement pEl) && pEl.ValueKind != JsonValueKind.Null)
            {
                if (pEl.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("[BIR_INPUT_INVALID_PHASE] Input event 'phase' must be a string.");
                phase = pEl.GetString()!;
                if (phase is not ("press" or "hold" or "release" or "pulse"))
                    throw new InvalidDataException($"[BIR_INPUT_INVALID_PHASE] Invalid input event phase '{phase}'.");
            }
            list.Add(new BehaviorInputEvent(tick, seq, aEl.GetString()!, val, phase));
        }
        return list;
    }

    public static void WriteWorkloadReport(
        string outPath,
        string prototypeName,
        string workloadName,
        string policy,
        int viewportWidth,
        int viewportHeight,
        IReadOnlyList<BehaviorWorkloadSample> samples,
        bool gpuTelemetryAvailable = true,
        int? minLogicalActive301To900 = null,
        int? minSceneBound301To900 = null,
        int? minSubmittedActors301To900 = null,
        int windowTicksChecked = 0)
    {
        int peakLogical = 0, peakVisible = 0;
        int? peakBound = null, peakSubmitted = null, peakTotalDrawItems = null;
        for (int i = 0; i < samples.Count; ++i)
        {
            if (samples[i].LogicalActive > peakLogical) peakLogical = samples[i].LogicalActive;
            if (samples[i].FrustumVisible > peakVisible) peakVisible = samples[i].FrustumVisible;
            if (samples[i].SceneBound.HasValue && (!peakBound.HasValue || samples[i].SceneBound!.Value > peakBound.Value))
                peakBound = samples[i].SceneBound!.Value;
            if (samples[i].SubmittedInstances.HasValue && (!peakSubmitted.HasValue || samples[i].SubmittedInstances!.Value > peakSubmitted.Value))
                peakSubmitted = samples[i].SubmittedInstances!.Value;
            if (samples[i].TotalSceneDrawItems.HasValue && (!peakTotalDrawItems.HasValue || samples[i].TotalSceneDrawItems!.Value > peakTotalDrawItems.Value))
                peakTotalDrawItems = samples[i].TotalSceneDrawItems!.Value;
        }
        var doc = new
        {
            schema = "atlantis.workload_telemetry/1",
            prototypeName,
            workload = workloadName,
            policy,
            viewport = new[] { viewportWidth, viewportHeight },
            gpuTelemetryAvailable,
            peakLogicalActive = peakLogical,
            peakSceneBound = peakBound,
            peakFrustumVisible = peakVisible,
            peakSubmittedInstances = peakSubmitted,
            peakSubmittedActorInstances = peakSubmitted,
            peakTotalSceneDrawItems = peakTotalDrawItems,
            windowTicksChecked,
            minLogicalActive301To900,
            minSceneBound301To900,
            minSubmittedActors301To900,
            samples = samples.Select(static s => new
            {
                tick = s.Tick,
                logicalActive = s.LogicalActive,
                sceneBound = s.SceneBound,
                frustumVisible = s.FrustumVisible,
                submittedInstances = s.SubmittedInstances,
                submittedActorInstances = s.SubmittedInstances,
                totalSceneDrawItems = s.TotalSceneDrawItems,
                minProjectedAreaPx = s.MinProjectedAreaPx,
                maxProjectedAreaPx = s.MaxProjectedAreaPx,
                occludedSampleCount = s.OccludedSampleCount,
                tickMs = s.TickMs,
                gcAllocatedBytes = s.GcAllocatedBytes,
            }).ToArray(),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
    }

    // Extracts renderable (meshGuid, materialGuid) bindings and active camera transform/projection from .scene.txt (Spec 0376 R2/R3).
    public static (Dictionary<string, (string MeshGuid, string MaterialGuid)> RenderablesByGuid, SceneCameraInfo? ActiveCamera) LoadSceneMetadataFromSceneTxt(string scenePath)
    {
        var (_, worldMats) = LoadWorldTransformsFromSceneTxt(scenePath);
        int activeCamId = -1;
        var renderables = new Dictionary<string, (string MeshGuid, string MaterialGuid)>(StringComparer.Ordinal);
        SceneCameraInfo? activeCam = null;
        foreach (string rawLine in File.ReadAllLines(scenePath, Encoding.UTF8))
        {
            string line = rawLine.TrimStart('\uFEFF');
            if (line.StartsWith("active_camera: ", StringComparison.Ordinal))
            {
                int.TryParse(line[15..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out activeCamId);
                continue;
            }
            if (!line.StartsWith("node: ", StringComparison.Ordinal)) continue;
            string[] toks = line[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nodeId = 0;
            string guid = "", mesh = "", mat = "";
            float fovY = 0f, nearZ = 0.5f, farZ = 120f;
            for (int i = 0; i < toks.Length; ++i)
            {
                string t = toks[i];
                if (t.StartsWith("node_id=", StringComparison.Ordinal)) nodeId = int.Parse(t[8..], CultureInfo.InvariantCulture);
                else if (t.StartsWith("guid=", StringComparison.Ordinal)) guid = t[5..].ToLowerInvariant();
                else if (t.StartsWith("mesh=", StringComparison.Ordinal)) mesh = t[5..].ToLowerInvariant();
                else if (t.StartsWith("material=", StringComparison.Ordinal)) mat = t[9..].ToLowerInvariant();
                else if (t.StartsWith("camera_fov_y=", StringComparison.Ordinal)) fovY = float.Parse(t[13..], CultureInfo.InvariantCulture);
                else if (t.StartsWith("camera_near_z=", StringComparison.Ordinal)) nearZ = float.Parse(t[14..], CultureInfo.InvariantCulture);
                else if (t.StartsWith("camera_far_z=", StringComparison.Ordinal)) farZ = float.Parse(t[13..], CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrEmpty(guid) && !string.IsNullOrEmpty(mesh) && !string.IsNullOrEmpty(mat))
                renderables[guid] = (mesh, mat);
            if (nodeId == activeCamId && fovY > 0f && worldMats.TryGetValue(guid, out Matrix4x4 camWorld))
                activeCam = new SceneCameraInfo(camWorld, fovY, nearZ, farZ);
        }
        return (renderables, activeCam);
    }

    // Canonicalizes discrete inputs by (Tick ASC, Sequence ASC), deduplicating identical (Tick, Sequence) keys (Spec 0375 R2).
    public void SetInputStream(IEnumerable<BehaviorInputEvent> events)
    {
        _inputStream.Clear();
        _inputCursor = 0;
        var seen = new HashSet<(ulong Tick, int Seq)>();
        foreach (BehaviorInputEvent ev in events.OrderBy(static e => e.Tick).ThenBy(static e => e.Sequence))
        {
            if (seen.Add((ev.Tick, ev.Sequence))) _inputStream.Add(ev);
        }
        _gridEngine?.SetInputStream(_inputStream);
    }

    // Cross-runtime xorshift64* PRNG (exact match with BigInt mask in TS behavior_ir_v2.ts).
    public ulong NextRngU64()
    {
        if (_rngState == 0UL) throw new InvalidDataException("[BIR_RNG] Behavior IR does not configure an rng seed.");
        ulong x = _rngState;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _rngState = x;
        return unchecked(x * 0x2545F4914F6CDD1DUL);
    }

    public int NextRngInt(int maxExclusive)
    {
        if (maxExclusive <= 0) throw new ArgumentOutOfRangeException(nameof(maxExclusive));
        return (int)(NextRngU64() % (ulong)maxExclusive);
    }

    public void StepTick(ReadOnlySpan<BehaviorInputEvent> liveEvents)
    {
        if (_gridEngine is not null)
        {
            _gridEngine.StepTick(liveEvents);
            return;
        }
        string? manual = liveEvents.Length > 0 ? liveEvents[0].ActionId : null;
        StepTick(manual);
    }

    public void StepTick(string? manualActionId = null)
    {
        if (_gridEngine is not null)
        {
            if (!string.IsNullOrEmpty(manualActionId))
            {
                _singleEventScratch[0] = new BehaviorInputEvent(_gridEngine.Tick + 1UL, 0, manualActionId, 1.0, "pulse");
                _gridEngine.StepTick(_singleEventScratch);
            }
            else
            {
                _gridEngine.StepTick();
            }
            return;
        }
        if (_paused) return;
        if (_useOptimizedKernel)
        {
            StepTickOptimized(manualActionId);
            return;
        }
        Tick++;

        // 1. Scheduled actor spawn in document order (applying optional v2 actorTypes scales).
        BehaviorActorSpawnRule spawn = _ir.ActorSpawn;
        for (int i = 0; i < _schedule.Items.Count; ++i)
        {
            RuleScheduleItem item = _schedule.Items[i];
            if (item.AtTick != Tick) continue;
            double z = item.Lane >= 0 && item.Lane < spawn.LaneZ.Count ? spawn.LaneZ[item.Lane] : 0.0;
            double hpScale = 1.0, speedScale = 1.0, rewardScale = 1.0;
            if (_ir.ActorTypes is not null && _ir.ActorTypes.TryGetValue(item.Kind, out BehaviorActorTypeDef? at))
            {
                hpScale = at.HpScale;
                speedScale = at.SpeedScale;
                rewardScale = at.RewardScale;
            }
            int hp = ComputeScaledInt32(item.MaxHp, hpScale, 1, $"actor '{item.ItemId}' maxHp");
            int reward = ComputeScaledInt32(item.Reward, rewardScale, 0, $"actor '{item.ItemId}' reward");
            double vx = (_spawnDeltaX / Math.Max(1.0, (double)item.MaxDwellTicks)) * speedScale;
            _actors.Add(new BehaviorActor
            {
                ItemId = item.ItemId,
                Kind = item.Kind,
                Lane = item.Lane,
                X = spawn.SpawnX,
                Y = spawn.SpawnY,
                Z = z,
                Hp = hp,
                Reward = reward,
                VxPerTick = vx,
                Active = true,
            });
            AddVar(spawn.OnSpawnIncrementVar, 1L);
        }

        // 2. Canonical input stream (ordered by sequence) OR manual/policy cooldown-gated action.
        bool consumedStream = false;
        while (_inputCursor < _inputStream.Count && _inputStream[_inputCursor].Tick < Tick)
            _inputCursor++;
        while (_inputCursor < _inputStream.Count && _inputStream[_inputCursor].Tick == Tick)
        {
            BehaviorInputEvent ev = _inputStream[_inputCursor++];
            consumedStream = true;
            if (ev.Value > 0.0) TryExecuteAction(ev.ActionId, isPolicyDriven: false);
        }
        if (!consumedStream)
        {
            string? actionId = manualActionId ?? PickPolicyAction();
            if (actionId is not null) TryExecuteAction(actionId, isPolicyDriven: manualActionId is null);
        }

        // 3. Periodic entity-anchored emitters.
        for (int eIdx = 0; eIdx < _ir.Emitters.Count; ++eIdx)
        {
            BehaviorEmitterRule emitter = _ir.Emitters[eIdx];
            if (Tick % emitter.IntervalTicks != 0UL) continue;
            FireEmitter(emitter, _worldPos[emitter.EntityGuid], _emitterPreferredLanes[eIdx]);
        }

        // 4. Kill, movement, and goalX/enterZone settlement in canonical order (never double-counted).
        bool useEnterZoneBreach = _ir.Version >= 2 && _ir.BreachMode == "enterZone";
        for (int i = 0; i < _actors.Count; ++i)
        {
            BehaviorActor a = _actors[i];
            if (!a.Active) continue;
            if (a.Hp <= 0)
            {
                a.Active = false;
                AddVar(spawn.OnClearIncrementVar, 1L);
                AddVar(spawn.OnClearAddRewardVar, a.Reward);
                continue;
            }
            double prevX = a.X, prevY = a.Y, prevZ = a.Z;
            a.X += a.VxPerTick;

            bool breached = false;
            if (_sortedActiveZones.Count > 0)
            {
                bool breachZoneSettled = false;
                for (int zi = 0; zi < _sortedActiveZones.Count; ++zi)
                {
                    var (zone, invWorld) = _sortedActiveZones[zi];
                    string zid = zone.ZoneId ?? zone.EntityGuid;
                    if (zone.OneShot && _firedOneShotZones.Contains(zid)) continue;
                    if (zone.TriggerKind == "breach" && breachZoneSettled) continue;
                    if (a.TriggeredZones is not null && a.TriggeredZones.Contains(zid)) continue;
                    if (!SegmentIntersectsZoneLocalObb(zone, invWorld, prevX, prevY, prevZ, a.X, a.Y, a.Z)) continue;

                    (a.TriggeredZones ??= new HashSet<string>(StringComparer.Ordinal)).Add(zid);
                    if (zone.OneShot) _firedOneShotZones.Add(zid);
                    if (zone.OnEnterIncrementVar is not null) AddVar(zone.OnEnterIncrementVar, 1L);
                    if (zone.OnEnterAddVar is not null && zone.OnEnterDelta != 0L) AddVar(zone.OnEnterAddVar, zone.OnEnterDelta);

                    if (zone.TriggerKind == "breach" && useEnterZoneBreach)
                    {
                        breachZoneSettled = true;
                        breached = true;
                        break;
                    }
                }
            }
            if (!useEnterZoneBreach)
            {
                breached = (_spawnDeltaX < 0.0 && a.X <= spawn.GoalX) || (_spawnDeltaX > 0.0 && a.X >= spawn.GoalX);
            }
            if (breached)
            {
                a.Active = false;
                AddVar(spawn.OnBreachIncrementVar, 1L);
                AddVar(spawn.OnBreachDecrementVar, -spawn.OnBreachPenalty);
            }
        }

        // 5. Fold full per-tick dynamic state (vars, cooldowns, cursor, active actors, optional rng) into tick & rolling digests.
        if (_recordTickDigests) AdvanceRollingDigest();
    }

    // O1 hot-path tick: O(S) schedule cursor, integer slots, compact active-actor table (stable order) & 0 B/tick steady-state alloc (Spec 0378 R2).
    // AggressiveOptimization bypasses Tier-0 QuickJitForLoops instrumentation so O1 runs at full Tier-1 speed from tick 1.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void StepTickOptimized(string? manualActionId)
    {
        Tick++;
        BehaviorActorSpawnRule spawn = _ir.ActorSpawn;

        // 1. Pre-sorted schedule cursor spawn (exact original-document tie order preserved).
        int schedLen = _sortedSpawns.Length;
        while (_scheduleCursor < schedLen && _sortedSpawns[_scheduleCursor].AtTick < Tick)
            _scheduleCursor++;
        while (_scheduleCursor < schedLen && _sortedSpawns[_scheduleCursor].AtTick == Tick)
        {
            ref readonly PreparedSpawn ps = ref _sortedSpawns[_scheduleCursor];
            BehaviorActor a = _actorPool[_scheduleCursor];
            a.ItemId = ps.ItemId;
            a.Kind = ps.Kind;
            a.Lane = ps.Lane;
            a.X = spawn.SpawnX;
            a.Y = spawn.SpawnY;
            a.Z = ps.Z;
            a.Hp = ps.Hp;
            a.Reward = ps.Reward;
            a.VxPerTick = ps.VxPerTick;
            a.Active = true;
            a.TriggeredZoneMask = 0UL;
            if (a.TriggeredZones is not null && a.TriggeredZones.Count > 0) a.TriggeredZones.Clear();

            int actorIdx = _actors.Count;
            _actors.Add(a);
            if (_activeCount >= _activeIndices.Length)
                Array.Resize(ref _activeIndices, _activeIndices.Length * 2);
            _activeIndices[_activeCount++] = actorIdx;
            AddVarSlot(_onSpawnVarIdx, 1L);
            _scheduleCursor++;
        }

        // 2. Canonical input stream OR manual/policy cooldown-gated action via pre-bound integer action index.
        bool consumedStream = false;
        while (_inputCursor < _inputStream.Count && _inputStream[_inputCursor].Tick < Tick)
            _inputCursor++;
        while (_inputCursor < _inputStream.Count && _inputStream[_inputCursor].Tick == Tick)
        {
            BehaviorInputEvent ev = _inputStream[_inputCursor++];
            consumedStream = true;
            if (ev.Value > 0.0 && _actionIndexById.TryGetValue(ev.ActionId, out int actIdx))
                TryExecuteActionOptimized(actIdx, isPolicyDriven: false);
        }
        if (!consumedStream)
        {
            if (manualActionId is not null)
            {
                if (_actionIndexById.TryGetValue(manualActionId, out int actIdx))
                    TryExecuteActionOptimized(actIdx, isPolicyDriven: false);
            }
            else
            {
                int pAct = _policySingleActionIdx >= 0
                    ? _policySingleActionIdx
                    : (_policyAlternateIndices.Length > 0 ? _policyAlternateIndices[_policyCursor] : -1);
                if (pAct >= 0) TryExecuteActionOptimized(pAct, isPolicyDriven: true);
            }
        }

        // 3. Periodic entity-anchored emitters scanning compact active table in exact monotonic spawn order.
        for (int eIdx = 0; eIdx < _preparedEmitters.Length; ++eIdx)
        {
            ref readonly PreparedEmitter em = ref _preparedEmitters[eIdx];
            if (Tick % em.IntervalTicks != 0UL) continue;
            FireEmitterOptimized(in em);
        }

        // 4. Kill, movement, goalX/enterZone settlement & stable in-place active-list compaction (preserves exact spawn order).
        bool useEnterZoneBreach = _ir.Version >= 2 && _ir.BreachMode == "enterZone";
        int zoneCount = _preparedZones.Length;
        int write = 0;
        for (int k = 0; k < _activeCount; ++k)
        {
            int actorIdx = _activeIndices[k];
            BehaviorActor a = _actors[actorIdx];
            if (a.Hp <= 0)
            {
                a.Active = false;
                AddVarSlot(_onClearVarIdx, 1L);
                AddVarSlot(_onClearRewardVarIdx, a.Reward);
                continue;
            }
            double prevX = a.X, prevY = a.Y, prevZ = a.Z;
            a.X += a.VxPerTick;

            bool breached = false;
            if (zoneCount > 0)
            {
                bool breachZoneSettled = false;
                for (int zi = 0; zi < zoneCount; ++zi)
                {
                    ref readonly PreparedZone pz = ref _preparedZones[zi];
                    ulong zBit = zi < 64 ? (1UL << zi) : 0UL;
                    if (pz.OneShot)
                    {
                        if (zi < 64 ? ((_firedOneShotMask & zBit) != 0UL) : _firedOneShotZones.Contains(pz.ZoneId)) continue;
                    }
                    if (pz.IsBreach && breachZoneSettled) continue;
                    if (zi < 64 ? ((a.TriggeredZoneMask & zBit) != 0UL) : (a.TriggeredZones is not null && a.TriggeredZones.Contains(pz.ZoneId))) continue;
                    if (!SegmentIntersectsZoneLocalObb(pz.Zone, pz.InvWorld, prevX, prevY, prevZ, a.X, a.Y, a.Z)) continue;

                    if (zi < 64) a.TriggeredZoneMask |= zBit;
                    else (a.TriggeredZones ??= new HashSet<string>(StringComparer.Ordinal)).Add(pz.ZoneId);

                    if (pz.OneShot)
                    {
                        if (zi < 64) _firedOneShotMask |= zBit;
                        else _firedOneShotZones.Add(pz.ZoneId);
                    }
                    if (pz.IncVarIdx >= 0) AddVarSlot(pz.IncVarIdx, 1L);
                    if (pz.AddVarIdx >= 0) AddVarSlot(pz.AddVarIdx, pz.AddDelta);

                    if (pz.IsBreach && useEnterZoneBreach)
                    {
                        breachZoneSettled = true;
                        breached = true;
                        break;
                    }
                }
            }
            if (!useEnterZoneBreach)
            {
                breached = (_spawnDeltaX < 0.0 && a.X <= spawn.GoalX) || (_spawnDeltaX > 0.0 && a.X >= spawn.GoalX);
            }
            if (breached)
            {
                a.Active = false;
                AddVarSlot(_onBreachVarIdx, 1L);
                AddVarSlot(_onBreachDecVarIdx, -spawn.OnBreachPenalty);
                continue;
            }
            _activeIndices[write++] = actorIdx;
        }
        _activeCount = write;

        // 5. Optional per-tick SHA-256 digest (skipped in zero-alloc timing mode).
        if (_recordTickDigests) AdvanceRollingDigest();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void TryExecuteActionOptimized(int actionIdx, bool isPolicyDriven)
    {
        if (Tick < _actionNextReadyArr[actionIdx]) return;
        ref readonly PreparedAction act = ref _preparedActions[actionIdx];
        double px = act.PosX, pz = act.PosZ, radSq = act.RadiusSq;
        int dmg = act.Damage;
        bool hitAny = false;
        for (int k = 0; k < _activeCount; ++k)
        {
            BehaviorActor a = _actors[_activeIndices[k]];
            double dx = a.X - px;
            double dz = a.Z - pz;
            if (dx * dx + dz * dz <= radSq)
            {
                a.Hp -= dmg;
                hitAny = true;
            }
        }
        if (hitAny)
        {
            _actionNextReadyArr[actionIdx] = Tick + act.CooldownTicks;
            if (act.IncrementVarIdx >= 0) AddVarSlot(act.IncrementVarIdx, 1L);
            if (isPolicyDriven && _policyAlternateIndices.Length > 0)
                _policyCursor = (_policyCursor + 1) % _policyAlternateIndices.Length;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void FireEmitterOptimized(in PreparedEmitter em)
    {
        double px = em.PosX, pz = em.PosZ, maxRangeSq = em.MaxRangeSq;
        BehaviorActor? bestPref = null;
        double bestPrefDistSq = double.PositiveInfinity;
        BehaviorActor? bestAny = null;
        double bestAnyDistSq = double.PositiveInfinity;
        bool hasPref = em.HasPreferredLanes;
        ulong prefMask = em.PreferredLaneMask;
        HashSet<int>? prefOverflow = em.PreferredLaneOverflow;

        // Single pass in strictly ascending spawn-index order guarantees preferred-lane -> fallback -> earliest-spawned tie-break.
        for (int k = 0; k < _activeCount; ++k)
        {
            BehaviorActor a = _actors[_activeIndices[k]];
            if (a.Hp <= 0) continue;
            double dx = a.X - px;
            double dz = a.Z - pz;
            double distSq = dx * dx + dz * dz;
            if (distSq > maxRangeSq) continue;

            if (hasPref)
            {
                bool isPref = prefOverflow is null
                    ? (a.Lane >= 0 && a.Lane < 64 && ((prefMask & (1UL << a.Lane)) != 0UL))
                    : prefOverflow.Contains(a.Lane);
                if (isPref && distSq < bestPrefDistSq)
                {
                    bestPrefDistSq = distSq;
                    bestPref = a;
                }
            }
            if (bestPref is null && distSq < bestAnyDistSq)
            {
                bestAnyDistSq = distSq;
                bestAny = a;
            }
        }
        BehaviorActor? target = bestPref ?? bestAny;
        if (target is not null) target.Hp -= em.Damage;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddVarSlot(int idx, long delta)
    {
        Int128 v = (Int128)_varValues[idx] + delta;
        if (_varHasMin[idx] && v < _varMins[idx]) v = _varMins[idx];
        if (_varHasMax[idx] && v > _varMaxs[idx]) v = _varMaxs[idx];
        if (v < BehaviorIrCodec.MinSafeInteger || v > BehaviorIrCodec.MaxSafeInteger)
            throw new InvalidDataException($"[BIR_OVERFLOW] Variable '{_sortedVarNames[idx]}' value {v} exceeds safe integer bounds.");
        _varValues[idx] = (long)v;
    }

    private void TryExecuteAction(string actionId, bool isPolicyDriven)
    {
        if (!_actionsById.TryGetValue(actionId, out BehaviorActionRule? action) || Tick < _actionNextReady[actionId])
            return;
        double[] pos = _worldPos[action.EntityGuid];
        double radiusSq = action.Radius * action.Radius;
        bool hitAny = false;
        for (int i = 0; i < _actors.Count; ++i)
        {
            BehaviorActor a = _actors[i];
            if (!a.Active) continue;
            double dx = a.X - pos[0];
            double dz = a.Z - pos[2];
            if (dx * dx + dz * dz <= radiusSq)
            {
                a.Hp -= action.Damage;
                hitAny = true;
            }
        }
        if (hitAny)
        {
            _actionNextReady[actionId] = Tick + action.CooldownTicks;
            if (action.IncrementVar is not null) AddVar(action.IncrementVar, 1L);
            if (isPolicyDriven && _policyDriver.Mode == "alternate")
                _policyCursor = (_policyCursor + 1) % _policyDriver.Actions!.Count;
        }
    }

    public BehaviorIrCheckpoint CaptureCheckpoint()
    {
        if (_gridEngine is not null)
        {
            Dictionary<string, long> gCounters = _gridEngine.CaptureCounters();
            var gEntities = new List<BehaviorObservedSnapshot>();
            string gDigest = ComputeStateDigest(_gridEngine.Tick, gCounters, gEntities, _gridEngine.RollingDigest);
            return new BehaviorIrCheckpoint(_gridEngine.Tick, gDigest, _gridEngine.RollingDigest, gCounters, gEntities);
        }
        IReadOnlyDictionary<string, long> vars = Variables;
        var counters = new Dictionary<string, long>(vars.Count, StringComparer.Ordinal);
        for (int i = 0; i < _sortedVarNames.Length; ++i)
        {
            string k = _sortedVarNames[i];
            counters[k] = _useOptimizedKernel ? _varValues[i] : _vars[k];
        }

        var entities = new List<BehaviorObservedSnapshot>(_ir.ObservedEntities.Count);
        foreach (BehaviorObservedEntity obs in _ir.ObservedEntities)
        {
            double[] p = _worldPos[obs.EntityGuid];
            bool active = obs.ActiveIfVarPositive is null || vars[obs.ActiveIfVarPositive] > 0L;
            entities.Add(new BehaviorObservedSnapshot(obs.EntityGuid, new[] { Round4(p[0]), Round4(p[1]), Round4(p[2]) }, active));
        }
        string digest = ComputeStateDigest(Tick, counters, entities, _rollingDigest);
        return new BehaviorIrCheckpoint(Tick, digest, _rollingDigest, counters, entities);
    }

    public static BehaviorIrRunSummary WriteTraceFromCheckpoints(
        string projectDir,
        string prototypeName,
        string entrySceneRelativePath,
        string behaviorIrRelativePath,
        string policy,
        BehaviorIrDocument ir,
        IReadOnlyList<BehaviorIrCheckpoint> capturedCheckpoints,
        IReadOnlyDictionary<string, long> finalVariables,
        string traceOutPath,
        ulong seed = DefaultSeed,
        IReadOnlyList<string>? tickDigests = null,
        string executionSource = "offline_module",
        string? importRecordSha256 = null,
        string? schedulePathOverride = null)
    {
        string schedPath = string.IsNullOrWhiteSpace(schedulePathOverride)
            ? Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json")
            : Path.GetFullPath(schedulePathOverride);
        string protPath = Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json");
        string scenePath = Path.Combine(projectDir, entrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));

        string schedSha = Sha256FileUtf8LfNoBom(schedPath);
        string protSha = Sha256FileUtf8LfNoBom(protPath);
        string sceneSha = Sha256FileUtf8LfNoBom(scenePath);
        string irSha = Sha256FileUtf8LfNoBom(irPath);
        if (importRecordSha256 is null)
        {
            string importRecPath = Path.Combine(projectDir, "gameplay", "parity", "import_record.json");
            if (File.Exists(importRecPath)) importRecordSha256 = Sha256FileUtf8LfNoBom(importRecPath);
        }

        var finalBuf = new StringBuilder(capturedCheckpoints.Count * 76);
        var jsonCheckpoints = new List<object>(capturedCheckpoints.Count);
        foreach (BehaviorIrCheckpoint cp in capturedCheckpoints)
        {
            finalBuf.Append(cp.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
            jsonCheckpoints.Add(new
            {
                tick = cp.Tick,
                stateDigest = cp.StateDigest,
                rollingDigest = cp.RollingDigest,
                counters = cp.Counters,
                entities = cp.Entities.Select(static e => new { entityGuid = e.EntityGuid, position = e.Position, active = e.Active }).ToArray(),
            });
        }

        string finalDigest = Sha256Hex(Encoding.UTF8.GetBytes(finalBuf.ToString()));
        object traceDoc = tickDigests is not null
            ? new
            {
                schema = "atlantis.parity_trace/2",
                prototypeName,
                policy,
                tickRateHz = ir.TickRateHz,
                totalTicks = ir.TotalTicks,
                seed,
                executionSource,
                importRecordSha256,
                scheduleSha256 = schedSha,
                protectionSha256 = protSha,
                sceneSha256 = sceneSha,
                behaviorIrSha256 = irSha,
                tickDigests,
                checkpoints = jsonCheckpoints,
                finalDigest,
            }
            : new
            {
                schema = "atlantis.parity_trace/1",
                prototypeName,
                policy,
                tickRateHz = ir.TickRateHz,
                totalTicks = ir.TotalTicks,
                seed,
                scheduleSha256 = schedSha,
                protectionSha256 = protSha,
                sceneSha256 = sceneSha,
                behaviorIrSha256 = irSha,
                checkpoints = jsonCheckpoints,
                finalDigest,
            };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(traceOutPath))!);
        File.WriteAllText(traceOutPath, JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        return new BehaviorIrRunSummary(policy, finalDigest, ir.TotalTicks, new Dictionary<string, long>(finalVariables, StringComparer.Ordinal));
    }

    public static BehaviorIrRunSummary RunPolicyAndWriteTrace(
        string projectDir,
        string prototypeName,
        string entrySceneRelativePath,
        string behaviorIrRelativePath,
        string policy,
        string traceOutPath,
        ulong seed = DefaultSeed,
        string? schedulePathOverride = null,
        string? inputStreamPath = null)
    {
        string schedPath = string.IsNullOrWhiteSpace(schedulePathOverride)
            ? Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json")
            : Path.GetFullPath(schedulePathOverride);
        string scenePath = Path.Combine(projectDir, entrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        var (worldPos, worldMats) = LoadWorldTransformsFromSceneTxt(scenePath);

        bool useOpt = ReadO1OptimizedKernelFromProject(projectDir, defaultValue: false);
        var engine = new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode: false, entityWorldMatrices: worldMats, useOptimizedKernel: useOpt, recordTickDigests: true);
        if (!string.IsNullOrWhiteSpace(inputStreamPath))
            engine.SetInputStream(LoadInputStream(inputStreamPath));
        var checkpoints = new List<BehaviorIrCheckpoint>((int)(ir.TotalTicks / ir.CheckpointIntervalTicks) + 2);
        for (ulong t = 1UL; t <= ir.TotalTicks; ++t)
        {
            engine.StepTick();
            if (t % ir.CheckpointIntervalTicks == 0UL || t == ir.TotalTicks)
                checkpoints.Add(engine.CaptureCheckpoint());
        }

        return WriteTraceFromCheckpoints(
            projectDir, prototypeName, entrySceneRelativePath, behaviorIrRelativePath,
            policy, ir, checkpoints, engine.Variables, traceOutPath, seed,
            engine.TickDigests, executionSource: "offline_module", importRecordSha256: null, schedulePathOverride: schedPath);
    }

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string prototypeName,
        string entrySceneRelativePath,
        string behaviorIrRelativePath,
        string outDir,
        ulong seed = DefaultSeed,
        string? schedulePathOverride = null,
        string? inputStreamPath = null)
    {
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        var summaries = new List<BehaviorIrRunSummary>(ir.Policies.Count);
        foreach (string policy in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            summaries.Add(RunPolicyAndWriteTrace(projectDir, prototypeName, entrySceneRelativePath, behaviorIrRelativePath, policy, Path.Combine(outDir, $"{policy}.trace.json"), seed, schedulePathOverride, inputStreamPath));
        return summaries;
    }

    // Resolves full 4x4 affine parent hierarchies (positions + full matrices) directly from .scene.txt (Specs 0372 / 0375).
    public static Dictionary<string, double[]> LoadWorldPositionsFromSceneTxt(string scenePath) =>
        LoadWorldTransformsFromSceneTxt(scenePath).Positions;

    public static (Dictionary<string, double[]> Positions, Dictionary<string, Matrix4x4> Matrices) LoadWorldTransformsFromSceneTxt(string scenePath)
    {
        var nodes = new Dictionary<int, (string Guid, int? ParentId, float[] Pos, float[] Rot, float[] Scale)>();
        foreach (string rawLine in File.ReadAllLines(scenePath, Encoding.UTF8))
        {
            string line = rawLine.TrimStart('\uFEFF');
            if (!line.StartsWith("node: ", StringComparison.Ordinal)) continue;
            string[] toks = line[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nodeId = 0;
            int? parentId = null;
            string guid = "";
            float[] pos = { 0f, 0f, 0f };
            float[] rot = { 0f, 0f, 0f };
            float[] scale = { 1f, 1f, 1f };

            for (int i = 0; i < toks.Length; ++i)
            {
                string t = toks[i];
                if (t.StartsWith("node_id=", StringComparison.Ordinal)) nodeId = int.Parse(t[8..], CultureInfo.InvariantCulture);
                else if (t.StartsWith("guid=", StringComparison.Ordinal)) guid = t[5..].ToLowerInvariant();
                else if (t.StartsWith("parent=", StringComparison.Ordinal))
                {
                    string pv = t[7..];
                    parentId = pv == "none" ? null : int.Parse(pv, CultureInfo.InvariantCulture);
                }
                else if (t.StartsWith("position=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    pos[0] = float.Parse(t[9..], CultureInfo.InvariantCulture);
                    pos[1] = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    pos[2] = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                    i += 2;
                }
                else if (t.StartsWith("rotation=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    rot[0] = float.Parse(t[9..], CultureInfo.InvariantCulture);
                    rot[1] = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    rot[2] = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                    i += 2;
                }
                else if (t.StartsWith("scale=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    scale[0] = float.Parse(t[6..], CultureInfo.InvariantCulture);
                    scale[1] = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    scale[2] = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                    i += 2;
                }
            }
            nodes[nodeId] = (guid, parentId, pos, rot, scale);
        }

        var cache = new Dictionary<int, Matrix4x4>(nodes.Count);
        Matrix4x4 WorldOf(int id, HashSet<int> visiting)
        {
            if (cache.TryGetValue(id, out Matrix4x4 cached)) return cached;
            if (!visiting.Add(id)) throw new InvalidDataException($"[BIR_SCENE] Cycle detected at node_id={id}.");
            var n = nodes[id];
            Matrix4x4 local = ComposeLocalTrsYxz(n.Pos, n.Rot, n.Scale);
            Matrix4x4 world = n.ParentId.HasValue ? local * WorldOf(n.ParentId.Value, visiting) : local;
            visiting.Remove(id);
            cache[id] = world;
            return world;
        }

        var byGuid = new Dictionary<string, double[]>(nodes.Count, StringComparer.Ordinal);
        var matByGuid = new Dictionary<string, Matrix4x4>(nodes.Count, StringComparer.Ordinal);
        var visiting = new HashSet<int>();
        foreach (int id in nodes.Keys)
        {
            Matrix4x4 w = WorldOf(id, visiting);
            byGuid[nodes[id].Guid] = new[] { Round4(w.M41), Round4(w.M42), Round4(w.M43) };
            matByGuid[nodes[id].Guid] = w;
        }
        return (byGuid, matByGuid);
    }

    // Continuous inclusive segment-vs-OBB test in local zone space via inverse 4x4 world matrix (0 B heap allocation, Spec 0375 / 0378).
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool SegmentIntersectsZoneLocalObb(
        BehaviorTriggerZone zone,
        Matrix4x4 invZoneWorld,
        double x0, double y0, double z0,
        double x1, double y1, double z1)
    {
        Vector3 p0 = Vector3.Transform(new Vector3((float)x0, (float)y0, (float)z0), invZoneWorld);
        Vector3 p1 = Vector3.Transform(new Vector3((float)x1, (float)y1, (float)z1), invZoneWorld);
        double[] c = zone.LocalCenter;
        double[] h = zone.LocalHalfExtents;

        double tMin = 0.0, tMax = 1.0;
        if (!ClipSlabAxis(p0.X, p1.X, c[0] - h[0], c[0] + h[0], ref tMin, ref tMax)) return false;
        if (!ClipSlabAxis(p0.Y, p1.Y, c[1] - h[1], c[1] + h[1], ref tMin, ref tMax)) return false;
        if (!ClipSlabAxis(p0.Z, p1.Z, c[2] - h[2], c[2] + h[2], ref tMin, ref tMax)) return false;
        return tMax >= 0.0 && tMin <= 1.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipSlabAxis(double s0, double s1, double minB, double maxB, ref double tMin, ref double tMax)
    {
        const double eps = 1e-6;
        double d = s1 - s0;
        if (Math.Abs(d) < 1e-12)
            return s0 >= minB - eps && s0 <= maxB + eps;
        double invD = 1.0 / d;
        double t1 = (minB - eps - s0) * invD;
        double t2 = (maxB + eps - s0) * invD;
        if (t1 > t2) (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }

    private static Dictionary<string, Matrix4x4> BuildTranslationMatrices(IReadOnlyDictionary<string, double[]> positions)
    {
        var map = new Dictionary<string, Matrix4x4>(positions.Count, StringComparer.Ordinal);
        foreach (var kv in positions)
            map[kv.Key] = Matrix4x4.CreateTranslation((float)kv.Value[0], (float)kv.Value[1], (float)kv.Value[2]);
        return map;
    }

    // Matches GltfTransformMath.ComposeLocalTrs (row-vector S * Rz * Rx * Ry * T == column-vector T * Ry * Rx * Rz * S).
    public static Matrix4x4 ComposeLocalTrsYxz(float[] pos, float[] eulerYxz, float[] scale) =>
        Matrix4x4.CreateScale(scale[0], scale[1], scale[2])
        * (Matrix4x4.CreateRotationZ(eulerYxz[2]) * Matrix4x4.CreateRotationX(eulerYxz[0]) * Matrix4x4.CreateRotationY(eulerYxz[1]))
        * Matrix4x4.CreateTranslation(pos[0], pos[1], pos[2]);

    public static bool IsPointInsideTriggerZone(BehaviorTriggerZone zone, double[] zoneWorldPos, double x, double y, double z) =>
        Math.Abs(x - (zoneWorldPos[0] + zone.LocalCenter[0])) <= zone.LocalHalfExtents[0]
        && Math.Abs(y - (zoneWorldPos[1] + zone.LocalCenter[1])) <= zone.LocalHalfExtents[1]
        && Math.Abs(z - (zoneWorldPos[2] + zone.LocalCenter[2])) <= zone.LocalHalfExtents[2];

    // Normalizes UTF-8 BOM and CRLF->LF before hashing so provenance is invariant across OS checkouts and editors (M5 / m2).
    public static string Sha256FileUtf8LfNoBom(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        return Sha256Hex(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));
    }

    private void AdvanceRollingDigest()
    {
        _stateBuf.Clear();
        _stateBuf.Append("t=").Append(Tick.ToString(CultureInfo.InvariantCulture))
                 .Append("|c=").Append(_policyCursor.ToString(CultureInfo.InvariantCulture))
                 .Append("|v:");
        for (int i = 0; i < _sortedVarNames.Length; ++i)
        {
            if (i > 0) _stateBuf.Append(',');
            string k = _sortedVarNames[i];
            long val = _useOptimizedKernel ? _varValues[i] : _vars[k];
            _stateBuf.Append(k).Append('=').Append(val.ToString(CultureInfo.InvariantCulture));
        }
        _stateBuf.Append("|cd:");
        for (int i = 0; i < _sortedActionIds.Length; ++i)
        {
            if (i > 0) _stateBuf.Append(',');
            string id = _sortedActionIds[i];
            ulong cd = _useOptimizedKernel ? _actionNextReadyArr[i] : _actionNextReady[id];
            _stateBuf.Append(id).Append('=').Append(cd.ToString(CultureInfo.InvariantCulture));
        }
        _stateBuf.Append("|a:");
        if (_useOptimizedKernel)
        {
            for (int k = 0; k < _activeCount; ++k)
            {
                if (k > 0) _stateBuf.Append(';');
                BehaviorActor a = _actors[_activeIndices[k]];
                _stateBuf.Append(a.ItemId).Append(':')
                         .Append(a.Lane.ToString(CultureInfo.InvariantCulture)).Append(':')
                         .Append(a.Hp.ToString(CultureInfo.InvariantCulture)).Append(':')
                         .Append(FmtFixed4(a.X)).Append(',')
                         .Append(FmtFixed4(a.Y)).Append(',')
                         .Append(FmtFixed4(a.Z));
            }
        }
        else
        {
            bool firstActor = true;
            for (int i = 0; i < _actors.Count; ++i)
            {
                BehaviorActor a = _actors[i];
                if (!a.Active) continue;
                if (!firstActor) _stateBuf.Append(';');
                firstActor = false;
                _stateBuf.Append(a.ItemId).Append(':')
                         .Append(a.Lane.ToString(CultureInfo.InvariantCulture)).Append(':')
                         .Append(a.Hp.ToString(CultureInfo.InvariantCulture)).Append(':')
                         .Append(FmtFixed4(a.X)).Append(',')
                         .Append(FmtFixed4(a.Y)).Append(',')
                         .Append(FmtFixed4(a.Z));
            }
        }
        if (_ir.Rng is not null)
            _stateBuf.Append("|r=").Append(_rngState.ToString(CultureInfo.InvariantCulture));
        string statePart = _stateBuf.ToString();
        // Independent per-tick 16-hex SHA-256 enables exact tick localization and non-propagating divergence counts (Spec 0373 R4).
        _lastTickDigest = Sha256HexString(statePart)[..16];
        _tickDigests.Add(_lastTickDigest);

        _rollBuf.Clear();
        _rollBuf.Append(_rollingDigest).Append('|').Append(statePart);
        _rollingDigest = Sha256HexString(_rollBuf.ToString());
    }

    private string Sha256HexString(string text)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes > _utf8Scratch.Length)
            Array.Resize(ref _utf8Scratch, Math.Max(maxBytes, _utf8Scratch.Length * 2));
        int written = Encoding.UTF8.GetBytes(text, 0, text.Length, _utf8Scratch, 0);
        Span<byte> hash = stackalloc byte[32];
        SHA256.TryHashData(_utf8Scratch.AsSpan(0, written), hash, out _);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private string? PickPolicyAction() => _policyDriver.Mode switch
    {
        "none" => null,
        "repeat" => _policyDriver.Action,
        "alternate" => _policyDriver.Actions![_policyCursor],
        _ => null,
    };

    private void FireEmitter(BehaviorEmitterRule emitter, double[] pos, HashSet<int> prefLanes)
    {
        double maxRangeSq = emitter.MaxRange.HasValue ? emitter.MaxRange.Value * emitter.MaxRange.Value : double.PositiveInfinity;
        BehaviorActor? best = null;
        double bestDistSq = double.PositiveInfinity;

        if (prefLanes.Count > 0)
        {
            for (int i = 0; i < _actors.Count; ++i)
            {
                BehaviorActor a = _actors[i];
                if (!a.Active || a.Hp <= 0 || !prefLanes.Contains(a.Lane)) continue;
                double dx = a.X - pos[0];
                double dz = a.Z - pos[2];
                double distSq = dx * dx + dz * dz;
                if (distSq <= maxRangeSq && distSq < bestDistSq) { bestDistSq = distSq; best = a; }
            }
        }
        if (best is null)
        {
            for (int i = 0; i < _actors.Count; ++i)
            {
                BehaviorActor a = _actors[i];
                if (!a.Active || a.Hp <= 0) continue;
                double dx = a.X - pos[0];
                double dz = a.Z - pos[2];
                double distSq = dx * dx + dz * dz;
                if (distSq <= maxRangeSq && distSq < bestDistSq) { bestDistSq = distSq; best = a; }
            }
        }
        if (best is not null) best.Hp -= emitter.Damage;
    }

    // Computes in Int128 and clamps [min, max] before checking JS safe-integer bounds (Spec 0372 R4 / M4).
    private void AddVar(string name, long delta)
    {
        BehaviorVariableDef def = _ir.Variables[name];
        Int128 v = (Int128)_vars[name] + delta;
        if (def.Min.HasValue && v < def.Min.Value) v = def.Min.Value;
        if (def.Max.HasValue && v > def.Max.Value) v = def.Max.Value;
        if (v < BehaviorIrCodec.MinSafeInteger || v > BehaviorIrCodec.MaxSafeInteger)
            throw new InvalidDataException($"[BIR_OVERFLOW] Variable '{name}' value {v} exceeds safe integer bounds.");
        _vars[name] = (long)v;
    }

    private void RequireWorldPos(string guid)
    {
        if (!_worldPos.ContainsKey(guid))
            throw new InvalidDataException($"[BIR_REF] Missing scene world position for entityGuid '{guid}'.");
    }

    private static string ComputeStateDigest(
        ulong tick,
        IReadOnlyDictionary<string, long> counters,
        IReadOnlyList<BehaviorObservedSnapshot> entities,
        string rollingDigest)
    {
        var sb = new StringBuilder(320);
        sb.Append("t=").Append(tick.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in counters.OrderBy(static k => k.Key, StringComparer.Ordinal))
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value.ToString(CultureInfo.InvariantCulture));
        foreach (BehaviorObservedSnapshot e in entities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            sb.Append('|').Append(e.EntityGuid).Append(':').Append(e.Active ? '1' : '0').Append(':')
              .Append(FmtFixed4(e.Position[0])).Append(',').Append(FmtFixed4(e.Position[1])).Append(',').Append(FmtFixed4(e.Position[2]));
        }
        sb.Append("|roll=").Append(rollingDigest);
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static double Round4(double v)
    {
        double r = Math.Round(v, 4, MidpointRounding.AwayFromZero);
        return Math.Abs(r) < 0.00005 ? 0.0 : r;
    }

    private static string FmtFixed4(double v)
    {
        double r = Round4(v);
        return r.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
