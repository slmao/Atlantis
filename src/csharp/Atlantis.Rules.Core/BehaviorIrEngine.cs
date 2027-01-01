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
    public int Lane { get; init; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public int Hp { get; set; }
    public int Reward { get; init; }
    public double VxPerTick { get; init; }
    public bool Active { get; set; }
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

// Deterministic runtime-safe executor for atlantis.behavior_ir/1 with per-tick rolling digest & 4x4 affine scene eval (Spec 0368 / Spec 0372).
public sealed class BehaviorIrEngine
{
    public const ulong DefaultSeed = 20270101UL;

    private readonly BehaviorIrDocument _ir;
    private readonly RuleScheduleDocument _schedule;
    private readonly IReadOnlyDictionary<string, double[]> _worldPos;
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
    private int _policyCursor;
    private string _rollingDigest = new('0', 64);
    private string _lastTickDigest = new('0', 16);

    public BehaviorIrDocument Document => _ir;
    public string Policy { get; }
    public ulong Tick { get; private set; }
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
        bool interactiveMode = false)
    {
        _ir = document;
        _schedule = schedule;
        _worldPos = entityWorldPositions;
        Policy = policy;

        if (_ir.Policies.TryGetValue(policy, out BehaviorPolicyDriver? driver))
            _policyDriver = driver;
        else if (interactiveMode)
            _policyDriver = new BehaviorPolicyDriver("none");
        else
            throw new InvalidDataException($"[BIR_REF] Policy '{policy}' is not declared in Behavior IR.");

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

        _actors = new List<BehaviorActor>(Math.Max(16, schedule.Items.Count));
        _tickDigests = new List<string>((int)Math.Min(document.TotalTicks, 65536UL));
        _spawnDeltaX = _ir.ActorSpawn.GoalX - _ir.ActorSpawn.SpawnX;
    }

    public void StepTick(string? manualActionId = null)
    {
        Tick++;

        // 1. Scheduled actor spawn in document order.
        BehaviorActorSpawnRule spawn = _ir.ActorSpawn;
        for (int i = 0; i < _schedule.Items.Count; ++i)
        {
            RuleScheduleItem item = _schedule.Items[i];
            if (item.AtTick != Tick) continue;
            double z = item.Lane >= 0 && item.Lane < spawn.LaneZ.Count ? spawn.LaneZ[item.Lane] : 0.0;
            double vx = _spawnDeltaX / Math.Max(1.0, (double)item.MaxDwellTicks);
            _actors.Add(new BehaviorActor
            {
                ItemId = item.ItemId,
                Lane = item.Lane,
                X = spawn.SpawnX,
                Y = spawn.SpawnY,
                Z = z,
                Hp = item.MaxHp,
                Reward = item.Reward,
                VxPerTick = vx,
                Active = true,
            });
            AddVar(spawn.OnSpawnIncrementVar, 1L);
        }

        // 2. Policy or manual cooldown-gated action.
        string? actionId = manualActionId ?? PickPolicyAction();
        if (actionId is not null
            && _actionsById.TryGetValue(actionId, out BehaviorActionRule? action)
            && Tick >= _actionNextReady[actionId])
        {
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
                if (manualActionId is null && _policyDriver.Mode == "alternate")
                    _policyCursor = (_policyCursor + 1) % _policyDriver.Actions!.Count;
            }
        }

        // 3. Periodic entity-anchored emitters.
        for (int eIdx = 0; eIdx < _ir.Emitters.Count; ++eIdx)
        {
            BehaviorEmitterRule emitter = _ir.Emitters[eIdx];
            if (Tick % emitter.IntervalTicks != 0UL) continue;
            FireEmitter(emitter, _worldPos[emitter.EntityGuid], _emitterPreferredLanes[eIdx]);
        }

        // 4. Kill, movement, and goal breach resolution.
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
            a.X += a.VxPerTick;
            bool breached = (_spawnDeltaX < 0.0 && a.X <= spawn.GoalX) || (_spawnDeltaX > 0.0 && a.X >= spawn.GoalX);
            if (breached)
            {
                a.Active = false;
                AddVar(spawn.OnBreachIncrementVar, 1L);
                AddVar(spawn.OnBreachDecrementVar, -spawn.OnBreachPenalty);
            }
        }

        // 5. Fold full per-tick dynamic state (vars, cooldowns, cursor, active actors) into rolling SHA-256 (Spec 0372 R2 / B3).
        AdvanceRollingDigest();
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
        Dictionary<string, double[]> worldPos = LoadWorldPositionsFromSceneTxt(scenePath);

        var engine = new BehaviorIrEngine(ir, sched, worldPos, policy);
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

    // Resolves full 4x4 affine parent hierarchies (local * parent in row-vector convention) directly from .scene.txt (Spec 0372 R3 / B4).
    public static Dictionary<string, double[]> LoadWorldPositionsFromSceneTxt(string scenePath)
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
        var visiting = new HashSet<int>();
        foreach (int id in nodes.Keys)
        {
            Matrix4x4 w = WorldOf(id, visiting);
            byGuid[nodes[id].Guid] = new[] { Round4(w.M41), Round4(w.M42), Round4(w.M43) };
        }
        return byGuid;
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
