using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlantis.Rules.Core;

public sealed class BehaviorActor
{
    public required string ItemId { get; init; }
    public string Kind { get; init; } = "default";
    public int Lane { get; init; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public int Hp { get; set; }
    public int Reward { get; init; }
    public double VxPerTick { get; init; }
    public bool Active { get; set; }
    public HashSet<string>? TriggeredZones { get; set; }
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
    string FinalDigest,
    ulong TotalTicks,
    IReadOnlyDictionary<string, long> FinalVariables);

public sealed record SceneCameraInfo(
    Matrix4x4 WorldMatrix,
    float FovYRad,
    float NearZ,
    float FarZ);

public sealed record BehaviorWorkloadSample(
    ulong Tick,
    int LogicalActive,
    int SceneBound,
    int FrustumVisible,
    int SubmittedInstances,
    double MinProjectedAreaPx,
    double MaxProjectedAreaPx,
    int OccludedSampleCount,
    double TickMs,
    long GcAllocatedBytes);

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
    private int _inputCursor;
    private int _policyCursor;
    private ulong _rngState;
    private bool _paused;
    private string _rollingDigest = new('0', 64);
    private string _lastTickDigest = new('0', 16);

    public BehaviorIrDocument Document => _ir;
    public string Policy { get; }
    public ulong Tick { get; private set; }
    public ulong RngState => _rngState;
    public bool IsPaused => _paused;
    public string RollingDigest => _rollingDigest;
    public string LastTickDigest => _lastTickDigest;
    public IReadOnlyList<string> TickDigests => _tickDigests;
    public IReadOnlyDictionary<string, long> Variables => _vars;
    public IReadOnlyList<BehaviorActor> Actors => _actors;

    public BehaviorIrEngine(
        BehaviorIrDocument document,
        RuleScheduleDocument schedule,
        IReadOnlyDictionary<string, double[]> entityWorldPositions,
        string policy,
        bool interactiveMode = false,
        IReadOnlyDictionary<string, Matrix4x4>? entityWorldMatrices = null)
    {
        _ir = document;
        _schedule = schedule;
        _worldPos = entityWorldPositions;
        _worldMatrices = entityWorldMatrices ?? BuildTranslationMatrices(entityWorldPositions);
        Policy = policy;

        if (_ir.Policies.TryGetValue(policy, out BehaviorPolicyDriver? driver))
            _policyDriver = driver;
        else if (interactiveMode)
            _policyDriver = new BehaviorPolicyDriver("none");
        else
            throw new InvalidDataException($"[BIR_REF] Policy '{policy}' is not declared in Behavior IR.");

        _rngState = _ir.Rng?.Seed ?? 0UL;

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
        _tickDigests = new List<string>((int)Math.Min(document.TotalTicks, 65536UL));
        _spawnDeltaX = _ir.ActorSpawn.GoalX - _ir.ActorSpawn.SpawnX;
    }

    public void SetPaused(bool paused) => _paused = paused;

    // Resets simulation deterministically back to tick 0 for clean Start/Pause/Restart workflows (Spec 0376 R2/R3).
    public void Reset()
    {
        Tick = 0UL;
        _rngState = _ir.Rng?.Seed ?? 0UL;
        foreach (var kv in _ir.Variables) _vars[kv.Key] = kv.Value.Initial;
        foreach (BehaviorActionRule a in _ir.Actions) _actionNextReady[a.Id] = a.InitialDelayTicks;
        _actors.Clear();
        _firedOneShotZones.Clear();
        _tickDigests.Clear();
        _inputCursor = 0;
        _policyCursor = 0;
        _paused = false;
        _rollingDigest = new('0', 64);
        _lastTickDigest = new('0', 16);
    }

    public int GetActiveActorCount()
    {
        int count = 0;
        for (int i = 0; i < _actors.Count; ++i)
            if (_actors[i].Active) count++;
        return count;
    }

    // Evaluates logical active actors against active camera frustum & screen coverage for atlantis.workload_telemetry/1 (Spec 0376 R3).
    public BehaviorWorkloadSample CaptureWorkloadSample(
        SceneCameraInfo? camera,
        int viewportWidth,
        int viewportHeight,
        int sceneBoundCount,
        int submittedInstances,
        double tickMs,
        long gcAllocatedBytes,
        float actorBoundingRadius = 0.45f)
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
            gcAllocatedBytes);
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
            list.Add(new BehaviorInputEvent(tick, seq, aEl.GetString()!, val));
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
        IReadOnlyList<BehaviorWorkloadSample> samples)
    {
        int peakLogical = 0, peakBound = 0, peakVisible = 0, peakSubmitted = 0;
        for (int i = 0; i < samples.Count; ++i)
        {
            if (samples[i].LogicalActive > peakLogical) peakLogical = samples[i].LogicalActive;
            if (samples[i].SceneBound > peakBound) peakBound = samples[i].SceneBound;
            if (samples[i].FrustumVisible > peakVisible) peakVisible = samples[i].FrustumVisible;
            if (samples[i].SubmittedInstances > peakSubmitted) peakSubmitted = samples[i].SubmittedInstances;
        }
        var doc = new
        {
            schema = "atlantis.workload_telemetry/1",
            prototypeName,
            workload = workloadName,
            policy,
            viewport = new[] { viewportWidth, viewportHeight },
            peakLogicalActive = peakLogical,
            peakSceneBound = peakBound,
            peakFrustumVisible = peakVisible,
            peakSubmittedInstances = peakSubmitted,
            samples = samples.Select(static s => new
            {
                tick = s.Tick,
                logicalActive = s.LogicalActive,
                sceneBound = s.SceneBound,
                frustumVisible = s.FrustumVisible,
                submittedInstances = s.SubmittedInstances,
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

    public void StepTick(string? manualActionId = null)
    {
        if (_paused) return;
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
            int hp = Math.Max(1, (int)Math.Round(item.MaxHp * hpScale, MidpointRounding.AwayFromZero));
            int reward = Math.Max(0, (int)Math.Round(item.Reward * rewardScale, MidpointRounding.AwayFromZero));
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
        AdvanceRollingDigest();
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
        var counters = new Dictionary<string, long>(_vars.Count, StringComparer.Ordinal);
        foreach (string k in _sortedVarNames) counters[k] = _vars[k];

        var entities = new List<BehaviorObservedSnapshot>(_ir.ObservedEntities.Count);
        foreach (BehaviorObservedEntity obs in _ir.ObservedEntities)
        {
            double[] p = _worldPos[obs.EntityGuid];
            bool active = obs.ActiveIfVarPositive is null || _vars[obs.ActiveIfVarPositive] > 0L;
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
        string? importRecordSha256 = null)
    {
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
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
        ulong seed = DefaultSeed)
    {
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
        string scenePath = Path.Combine(projectDir, entrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        var (worldPos, worldMats) = LoadWorldTransformsFromSceneTxt(scenePath);

        var engine = new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode: false, entityWorldMatrices: worldMats);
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
            engine.TickDigests, executionSource: "offline_module");
    }

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string prototypeName,
        string entrySceneRelativePath,
        string behaviorIrRelativePath,
        string outDir,
        ulong seed = DefaultSeed)
    {
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        var summaries = new List<BehaviorIrRunSummary>(ir.Policies.Count);
        foreach (string policy in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            summaries.Add(RunPolicyAndWriteTrace(projectDir, prototypeName, entrySceneRelativePath, behaviorIrRelativePath, policy, Path.Combine(outDir, $"{policy}.trace.json"), seed));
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

    // Continuous inclusive segment-vs-OBB test in local zone space via inverse 4x4 world matrix (Spec 0375 R2).
    public static bool SegmentIntersectsZoneLocalObb(
        BehaviorTriggerZone zone,
        Matrix4x4 invZoneWorld,
        double x0, double y0, double z0,
        double x1, double y1, double z1)
    {
        Vector3 p0 = Vector3.Transform(new Vector3((float)x0, (float)y0, (float)z0), invZoneWorld);
        Vector3 p1 = Vector3.Transform(new Vector3((float)x1, (float)y1, (float)z1), invZoneWorld);

        double[] minB =
        {
            zone.LocalCenter[0] - zone.LocalHalfExtents[0],
            zone.LocalCenter[1] - zone.LocalHalfExtents[1],
            zone.LocalCenter[2] - zone.LocalHalfExtents[2],
        };
        double[] maxB =
        {
            zone.LocalCenter[0] + zone.LocalHalfExtents[0],
            zone.LocalCenter[1] + zone.LocalHalfExtents[1],
            zone.LocalCenter[2] + zone.LocalHalfExtents[2],
        };
        double[] s0 = { p0.X, p0.Y, p0.Z };
        double[] s1 = { p1.X, p1.Y, p1.Z };

        const double eps = 1e-6;
        double tMin = 0.0, tMax = 1.0;
        for (int axis = 0; axis < 3; ++axis)
        {
            double d = s1[axis] - s0[axis];
            if (Math.Abs(d) < 1e-12)
            {
                if (s0[axis] < minB[axis] - eps || s0[axis] > maxB[axis] + eps) return false;
            }
            else
            {
                double invD = 1.0 / d;
                double t1 = (minB[axis] - eps - s0[axis]) * invD;
                double t2 = (maxB[axis] + eps - s0[axis]) * invD;
                if (t1 > t2) (t1, t2) = (t2, t1);
                tMin = Math.Max(tMin, t1);
                tMax = Math.Min(tMax, t2);
                if (tMin > tMax) return false;
            }
        }
        return tMax >= 0.0 && tMin <= 1.0;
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
            _stateBuf.Append(k).Append('=').Append(_vars[k].ToString(CultureInfo.InvariantCulture));
        }
        _stateBuf.Append("|cd:");
        for (int i = 0; i < _sortedActionIds.Length; ++i)
        {
            if (i > 0) _stateBuf.Append(',');
            string id = _sortedActionIds[i];
            _stateBuf.Append(id).Append('=').Append(_actionNextReady[id].ToString(CultureInfo.InvariantCulture));
        }
        _stateBuf.Append("|a:");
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
        if (_ir.Rng is not null)
            _stateBuf.Append("|r=").Append(_rngState.ToString(CultureInfo.InvariantCulture));
        string statePart = _stateBuf.ToString();
        // Independent per-tick 16-hex SHA-256 enables exact tick localization and non-propagating divergence counts (Spec 0373 R4).
        _lastTickDigest = Sha256Hex(Encoding.UTF8.GetBytes(statePart))[..16];
        _tickDigests.Add(_lastTickDigest);

        _rollBuf.Clear();
        _rollBuf.Append(_rollingDigest).Append('|').Append(statePart);
        _rollingDigest = Sha256Hex(Encoding.UTF8.GetBytes(_rollBuf.ToString()));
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
