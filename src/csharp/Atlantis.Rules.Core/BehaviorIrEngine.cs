using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyList<BehaviorObservedSnapshot> Entities);

public sealed record BehaviorIrRunSummary(
    string Policy,
    string FinalDigest,
    ulong TotalTicks,
    IReadOnlyDictionary<string, long> FinalVariables);

// Deterministic runtime-safe executor for atlantis.behavior_ir/1 matching shared Three.js behavior_ir_runtime.ts (Spec 0368 R2).
public sealed class BehaviorIrEngine
{
    public const ulong DefaultSeed = 20270101UL;

    private readonly BehaviorIrDocument _ir;
    private readonly RuleScheduleDocument _schedule;
    private readonly IReadOnlyDictionary<string, double[]> _worldPos;
    private readonly Dictionary<string, BehaviorActionRule> _actionsById;
    private readonly Dictionary<string, ulong> _actionNextReady;
    private readonly Dictionary<string, long> _vars;
    private readonly BehaviorPolicyDriver _policyDriver;
    private readonly List<BehaviorActor> _actors;
    private readonly HashSet<int>[] _emitterPreferredLanes;
    private readonly double _spawnDeltaX;
    private int _policyCursor;

    public BehaviorIrDocument Document => _ir;
    public string Policy { get; }
    public ulong Tick { get; private set; }
    public IReadOnlyDictionary<string, long> Variables => _vars;
    public IReadOnlyList<BehaviorActor> Actors => _actors;

    public BehaviorIrEngine(
        BehaviorIrDocument document,
        RuleScheduleDocument schedule,
        IReadOnlyDictionary<string, double[]> entityWorldPositions,
        string policy)
    {
        _ir = document;
        _schedule = schedule;
        _worldPos = entityWorldPositions;
        Policy = policy;

        if (!_ir.Policies.TryGetValue(policy, out BehaviorPolicyDriver? driver))
            throw new InvalidDataException($"[BIR_REF] Policy '{policy}' is not declared in Behavior IR.");
        _policyDriver = driver;

        _vars = new Dictionary<string, long>(_ir.Variables.Count, StringComparer.Ordinal);
        foreach (var kv in _ir.Variables) _vars[kv.Key] = kv.Value.Initial;

        _actionsById = new Dictionary<string, BehaviorActionRule>(_ir.Actions.Count, StringComparer.Ordinal);
        _actionNextReady = new Dictionary<string, ulong>(_ir.Actions.Count, StringComparer.Ordinal);
        foreach (BehaviorActionRule a in _ir.Actions)
        {
            RequireWorldPos(a.EntityGuid);
            _actionsById[a.Id] = a;
            _actionNextReady[a.Id] = a.InitialDelayTicks;
        }

        _emitterPreferredLanes = new HashSet<int>[_ir.Emitters.Count];
        for (int i = 0; i < _ir.Emitters.Count; ++i)
        {
            RequireWorldPos(_ir.Emitters[i].EntityGuid);
            _emitterPreferredLanes[i] = new HashSet<int>(_ir.Emitters[i].PreferredLanes);
        }
        foreach (BehaviorObservedEntity obs in _ir.ObservedEntities)
            RequireWorldPos(obs.EntityGuid);

        _actors = new List<BehaviorActor>(Math.Max(16, schedule.Items.Count));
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
    }

    public BehaviorIrCheckpoint CaptureCheckpoint()
    {
        var counters = new Dictionary<string, long>(_vars.Count, StringComparer.Ordinal);
        foreach (string k in _vars.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            counters[k] = _vars[k];

        var entities = new List<BehaviorObservedSnapshot>(_ir.ObservedEntities.Count);
        foreach (BehaviorObservedEntity obs in _ir.ObservedEntities)
        {
            double[] p = _worldPos[obs.EntityGuid];
            bool active = obs.ActiveIfVarPositive is null || _vars[obs.ActiveIfVarPositive] > 0L;
            entities.Add(new BehaviorObservedSnapshot(obs.EntityGuid, new[] { Round4(p[0]), Round4(p[1]), Round4(p[2]) }, active));
        }
        string digest = ComputeStateDigest(Tick, counters, entities);
        return new BehaviorIrCheckpoint(Tick, digest, counters, entities);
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
        string protPath = Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json");
        string scenePath = Path.Combine(projectDir, entrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string irPath = Path.Combine(projectDir, behaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        RuleProtectionDocument prot = RuleDocumentCodec.LoadProtection(protPath);
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        string schedSha = Sha256FileUtf8Lf(schedPath);
        string protSha = Sha256FileUtf8Lf(protPath);
        string sceneSha = Sha256FileUtf8Lf(scenePath);
        Dictionary<string, double[]> worldPos = LoadWorldPositionsFromSceneTxt(scenePath);

        var engine = new BehaviorIrEngine(ir, sched, worldPos, policy);
        var checkpoints = new List<object>((int)(ir.TotalTicks / ir.CheckpointIntervalTicks) + 2);
        var finalBuf = new StringBuilder(512);

        for (ulong t = 1UL; t <= ir.TotalTicks; ++t)
        {
            engine.StepTick();
            if (t % ir.CheckpointIntervalTicks == 0UL || t == ir.TotalTicks)
            {
                BehaviorIrCheckpoint cp = engine.CaptureCheckpoint();
                finalBuf.Append(cp.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
                checkpoints.Add(new
                {
                    tick = cp.Tick,
                    stateDigest = cp.StateDigest,
                    counters = cp.Counters,
                    entities = cp.Entities.Select(static e => new { entityGuid = e.EntityGuid, position = e.Position, active = e.Active }).ToArray(),
                });
            }
        }

        string finalDigest = Sha256Hex(Encoding.UTF8.GetBytes(finalBuf.ToString()));
        var traceDoc = new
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
            checkpoints,
            finalDigest,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(traceOutPath))!);
        File.WriteAllText(traceOutPath, JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        return new BehaviorIrRunSummary(policy, finalDigest, ir.TotalTicks, new Dictionary<string, long>(engine.Variables, StringComparer.Ordinal));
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

    // Resolves parented entity world positions directly from Atlantis .scene.txt (zero authoring dependency).
    public static Dictionary<string, double[]> LoadWorldPositionsFromSceneTxt(string scenePath)
    {
        var nodes = new Dictionary<int, (string Guid, int? ParentId, double[] Pos)>();
        foreach (string rawLine in File.ReadAllLines(scenePath, Encoding.UTF8))
        {
            if (!rawLine.StartsWith("node: ", StringComparison.Ordinal)) continue;
            string[] toks = rawLine[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nodeId = 0;
            int? parentId = null;
            string guid = "";
            var pos = new double[3];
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
                    pos[0] = double.Parse(t[9..], CultureInfo.InvariantCulture);
                    pos[1] = double.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    pos[2] = double.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                    i += 2;
                }
            }
            nodes[nodeId] = (guid, parentId, pos);
        }

        var cache = new Dictionary<int, double[]>(nodes.Count);
        double[] WorldOf(int id, HashSet<int> visiting)
        {
            if (cache.TryGetValue(id, out double[]? cached)) return cached;
            if (!visiting.Add(id)) throw new InvalidDataException($"[BIR_SCENE] Cycle detected at node_id={id}.");
            var n = nodes[id];
            double[] res;
            if (!n.ParentId.HasValue)
            {
                res = new[] { Round4(n.Pos[0]), Round4(n.Pos[1]), Round4(n.Pos[2]) };
            }
            else
            {
                double[] pw = WorldOf(n.ParentId.Value, visiting);
                res = new[] { Round4(pw[0] + n.Pos[0]), Round4(pw[1] + n.Pos[1]), Round4(pw[2] + n.Pos[2]) };
            }
            visiting.Remove(id);
            cache[id] = res;
            return res;
        }

        var byGuid = new Dictionary<string, double[]>(nodes.Count, StringComparer.Ordinal);
        var visiting = new HashSet<int>();
        foreach (int id in nodes.Keys)
            byGuid[nodes[id].Guid] = WorldOf(id, visiting);
        return byGuid;
    }

    public static bool IsPointInsideTriggerZone(BehaviorTriggerZone zone, double[] zoneWorldPos, double x, double y, double z) =>
        Math.Abs(x - (zoneWorldPos[0] + zone.LocalCenter[0])) <= zone.LocalHalfExtents[0]
        && Math.Abs(y - (zoneWorldPos[1] + zone.LocalCenter[1])) <= zone.LocalHalfExtents[1]
        && Math.Abs(z - (zoneWorldPos[2] + zone.LocalCenter[2])) <= zone.LocalHalfExtents[2];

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

    private void AddVar(string name, long delta)
    {
        BehaviorVariableDef def = _ir.Variables[name];
        long v = _vars[name] + delta;
        if (def.Min.HasValue && v < def.Min.Value) v = def.Min.Value;
        if (def.Max.HasValue && v > def.Max.Value) v = def.Max.Value;
        _vars[name] = v;
    }

    private void RequireWorldPos(string guid)
    {
        if (!_worldPos.ContainsKey(guid))
            throw new InvalidDataException($"[BIR_REF] Missing scene world position for entityGuid '{guid}'.");
    }

    private static string ComputeStateDigest(
        ulong tick,
        IReadOnlyDictionary<string, long> counters,
        IReadOnlyList<BehaviorObservedSnapshot> entities)
    {
        var sb = new StringBuilder(256);
        sb.Append("t=").Append(tick.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in counters.OrderBy(static k => k.Key, StringComparer.Ordinal))
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value.ToString(CultureInfo.InvariantCulture));
        foreach (BehaviorObservedSnapshot e in entities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            sb.Append('|').Append(e.EntityGuid).Append(':').Append(e.Active ? '1' : '0').Append(':')
              .Append(FmtFixed4(e.Position[0])).Append(',').Append(FmtFixed4(e.Position[1])).Append(',').Append(FmtFixed4(e.Position[2]));
        }
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static double Round4(double v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);

    private static string FmtFixed4(double v)
    {
        double r = Round4(v);
        if (Math.Abs(r) < 0.00005) r = 0.0;
        return r.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // Normalizes CRLF->LF before hashing so provenance SHA-256 is invariant to Git core.autocrlf on Windows.
    private static string Sha256FileUtf8Lf(string path) =>
        Sha256Hex(Encoding.UTF8.GetBytes(File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n")));
}
