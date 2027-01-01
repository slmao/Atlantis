using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Rules.Core;

namespace BeaconRelay.GameLogic;

public readonly record struct RelayScenePositions(
    double[] BeaconCore,
    double[] ShieldNorth,
    double[] ShieldSouth,
    double[] PylonNorth,
    double[] PylonSouth);

public sealed record BeaconRelayRunSummary(
    string Policy,
    string FinalDigest,
    int Activated,
    int Cleared,
    int Breached,
    int Score,
    int CoreIntegrity,
    int OverdrivesFired);

// Deterministic C# port of examples/threejs_prototypes/BeaconRelay/src/sim/simulation.ts (Spec 0367 R4).
public sealed class BeaconRelaySimulation
{
    public const string PrototypeName = "BeaconRelay";
    public const int TickRateHz = 60;
    public const ulong TotalTicks = 1800UL;
    public const ulong DefaultSeed = 20270101UL;
    public const string EntrySceneRelativePath = "assets/scenes/beaconrelay_level.scene.txt";

    public const string GuidBeaconCore = "36700000-0000-4000-8000-000000000201";
    public const string GuidShieldNorth = "36700000-0000-4000-8000-000000000202";
    public const string GuidShieldSouth = "36700000-0000-4000-8000-000000000203";
    public const string GuidPylonNorth = "36700000-0000-4000-8000-000000000301";
    public const string GuidPylonSouth = "36700000-0000-4000-8000-000000000302";

    private static readonly double[] LaneZ = { -4.5, -1.5, 1.5, 4.5 };
    private const double SpawnX = 10.5;
    private const double CoreX = -4.0;
    private const ulong TowerFireInterval = 30UL;
    private const int TowerDamage = 12;
    private const ulong OverdriveCooldown = 90UL;
    private const int OverdriveDamage = 28;
    private const double PylonRangeSq = 6.5 * 6.5;
    private const ulong CheckpointInterval = 300UL;

    private sealed class ActiveDrone
    {
        public string ItemId = "";
        public int Lane;
        public double X;
        public double Z;
        public int Hp;
        public int Reward;
        public double SpeedPerTick;
        public bool Active;
    }

    private readonly RuleScheduleDocument _schedule;
    private readonly RelayScenePositions _positions;
    private readonly string _policy;
    private readonly List<ActiveDrone> _drones = new(16);
    private ulong _nextOverdriveTick = 60UL;
    private bool _nextAlternatingNorth = true;

    public ulong Tick { get; private set; }
    public int Activated { get; private set; }
    public int Cleared { get; private set; }
    public int Breached { get; private set; }
    public int Score { get; private set; }
    public int CoreIntegrity { get; private set; } = 100;
    public int OverdrivesFired { get; private set; }

    public BeaconRelaySimulation(RuleScheduleDocument schedule, RelayScenePositions positions, string policy)
    {
        _schedule = schedule;
        _positions = positions;
        _policy = policy;
    }

    public void StepTick(string? manualChannel = null)
    {
        Tick++;

        foreach (RuleScheduleItem item in _schedule.Items)
        {
            if (item.AtTick == Tick)
            {
                double z = item.Lane >= 0 && item.Lane < LaneZ.Length ? LaneZ[item.Lane] : 0.0;
                double speed = (SpawnX - CoreX) / Math.Max(1.0, (double)item.MaxDwellTicks);
                _drones.Add(new ActiveDrone
                {
                    ItemId = item.ItemId,
                    Lane = item.Lane,
                    X = SpawnX,
                    Z = z,
                    Hp = item.MaxHp,
                    Reward = item.Reward,
                    SpeedPerTick = speed,
                    Active = true,
                });
                Activated++;
            }
        }

        string? channel = manualChannel ?? PickPolicyChannel();
        if (channel is not null && Tick >= _nextOverdriveTick)
        {
            double[] pylon = channel == "north" ? _positions.PylonNorth : _positions.PylonSouth;
            bool hitAny = false;
            foreach (ActiveDrone d in _drones)
            {
                if (!d.Active) continue;
                double dx = d.X - pylon[0];
                double dz = d.Z - pylon[2];
                if (dx * dx + dz * dz <= PylonRangeSq)
                {
                    d.Hp -= OverdriveDamage;
                    hitAny = true;
                }
            }
            if (hitAny)
            {
                OverdrivesFired++;
                _nextOverdriveTick = Tick + OverdriveCooldown;
                if (_policy == "AlternatingPulse") _nextAlternatingNorth = !_nextAlternatingNorth;
            }
        }

        if (Tick % TowerFireInterval == 0UL)
        {
            FireTower(_positions.ShieldNorth, 0, 1);
            FireTower(_positions.ShieldSouth, 2, 3);
        }

        foreach (ActiveDrone d in _drones)
        {
            if (!d.Active) continue;
            if (d.Hp <= 0)
            {
                d.Active = false;
                Cleared++;
                Score += d.Reward;
                continue;
            }
            d.X -= d.SpeedPerTick;
            if (d.X <= CoreX)
            {
                d.Active = false;
                Breached++;
                CoreIntegrity = Math.Max(0, CoreIntegrity - 10);
            }
        }
    }

    public static BeaconRelayRunSummary RunPolicyAndWriteTrace(
        string projectDir,
        string policy,
        string traceOutPath,
        ulong seed = DefaultSeed)
    {
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
        string protPath = Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json");
        string scenePath = Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        RuleProtectionDocument prot = RuleDocumentCodec.LoadProtection(protPath);
        string sceneSha = Sha256Hex(File.ReadAllBytes(scenePath));
        RelayScenePositions positions = LoadWorldPositionsFromSceneTxt(scenePath);

        var sim = new BeaconRelaySimulation(sched, positions, policy);
        var checkpoints = new List<object>(6);
        var finalBuf = new StringBuilder(512);

        for (ulong t = 1UL; t <= TotalTicks; ++t)
        {
            sim.StepTick();
            if (t % CheckpointInterval == 0UL || t == TotalTicks)
            {
                var counters = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["activated"] = sim.Activated,
                    ["breached"] = sim.Breached,
                    ["cleared"] = sim.Cleared,
                    ["coreIntegrity"] = sim.CoreIntegrity,
                    ["overdrivesFired"] = sim.OverdrivesFired,
                    ["score"] = sim.Score,
                };
                var entities = new (string Guid, double[] Pos, bool Active)[]
                {
                    (GuidBeaconCore, positions.BeaconCore, sim.CoreIntegrity > 0),
                    (GuidShieldNorth, positions.ShieldNorth, true),
                    (GuidShieldSouth, positions.ShieldSouth, true),
                    (GuidPylonNorth, positions.PylonNorth, true),
                    (GuidPylonSouth, positions.PylonSouth, true),
                };
                string stateDigest = ComputeStateDigest(t, counters, entities);
                finalBuf.Append(t.ToString(CultureInfo.InvariantCulture)).Append(':').Append(stateDigest).Append('\n');
                checkpoints.Add(new
                {
                    tick = t,
                    stateDigest,
                    counters,
                    entities = entities.Select(static e => new { entityGuid = e.Guid, position = e.Pos, active = e.Active }).ToArray(),
                });
            }
        }

        string finalDigest = Sha256Hex(Encoding.UTF8.GetBytes(finalBuf.ToString()));
        var traceDoc = new
        {
            schema = "atlantis.parity_trace/1",
            prototypeName = PrototypeName,
            policy,
            tickRateHz = TickRateHz,
            totalTicks = TotalTicks,
            seed,
            scheduleSha256 = sched.Sha256Hex,
            protectionSha256 = prot.Sha256Hex,
            sceneSha256 = sceneSha,
            checkpoints,
            finalDigest,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(traceOutPath))!);
        File.WriteAllText(traceOutPath, JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        return new BeaconRelayRunSummary(policy, finalDigest, sim.Activated, sim.Cleared, sim.Breached, sim.Score, sim.CoreIntegrity, sim.OverdrivesFired);
    }

    public static IReadOnlyList<BeaconRelayRunSummary> RunAllPoliciesAndWriteTraces(string projectDir, string outDir)
    {
        string[] policies = { "NoOp", "BoostNorth", "BoostSouth", "AlternatingPulse" };
        var summaries = new List<BeaconRelayRunSummary>(policies.Length);
        foreach (string p in policies)
            summaries.Add(RunPolicyAndWriteTrace(projectDir, p, Path.Combine(outDir, $"{p}.trace.json")));
        return summaries;
    }

    // Resolves world positions across parented nodes directly from Atlantis .scene.txt (no authoring dependency).
    public static RelayScenePositions LoadWorldPositionsFromSceneTxt(string scenePath)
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

        double[] WorldOf(int id)
        {
            var n = nodes[id];
            if (!n.ParentId.HasValue) return new[] { Round4(n.Pos[0]), Round4(n.Pos[1]), Round4(n.Pos[2]) };
            double[] pw = WorldOf(n.ParentId.Value);
            return new[] { Round4(pw[0] + n.Pos[0]), Round4(pw[1] + n.Pos[1]), Round4(pw[2] + n.Pos[2]) };
        }

        var byGuid = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (int id in nodes.Keys) byGuid[nodes[id].Guid] = WorldOf(id);

        return new RelayScenePositions(
            byGuid[GuidBeaconCore],
            byGuid[GuidShieldNorth],
            byGuid[GuidShieldSouth],
            byGuid[GuidPylonNorth],
            byGuid[GuidPylonSouth]);
    }

    private string? PickPolicyChannel() => _policy switch
    {
        "NoOp" => null,
        "BoostNorth" => "north",
        "BoostSouth" => "south",
        _ => _nextAlternatingNorth ? "north" : "south",
    };

    private void FireTower(double[] towerPos, int prefLaneA, int prefLaneB)
    {
        ActiveDrone? best = null;
        double bestDistSq = double.PositiveInfinity;
        foreach (ActiveDrone d in _drones)
        {
            if (!d.Active || d.Hp <= 0) continue;
            if (d.Lane != prefLaneA && d.Lane != prefLaneB) continue;
            double dx = d.X - towerPos[0];
            double dz = d.Z - towerPos[2];
            double distSq = dx * dx + dz * dz;
            if (distSq < bestDistSq) { bestDistSq = distSq; best = d; }
        }
        if (best is null)
        {
            foreach (ActiveDrone d in _drones)
            {
                if (!d.Active || d.Hp <= 0) continue;
                double dx = d.X - towerPos[0];
                double dz = d.Z - towerPos[2];
                double distSq = dx * dx + dz * dz;
                if (distSq < bestDistSq) { bestDistSq = distSq; best = d; }
            }
        }
        if (best is not null) best.Hp -= TowerDamage;
    }

    private static string ComputeStateDigest(
        ulong tick,
        IReadOnlyDictionary<string, long> counters,
        IReadOnlyList<(string Guid, double[] Pos, bool Active)> entities)
    {
        var sb = new StringBuilder(256);
        sb.Append("t=").Append(tick.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in counters.OrderBy(static k => k.Key, StringComparer.Ordinal))
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value.ToString(CultureInfo.InvariantCulture));
        foreach (var e in entities.OrderBy(static x => x.Guid, StringComparer.Ordinal))
        {
            sb.Append('|').Append(e.Guid).Append(':').Append(e.Active ? '1' : '0').Append(':')
              .Append(FmtFixed4(e.Pos[0])).Append(',').Append(FmtFixed4(e.Pos[1])).Append(',').Append(FmtFixed4(e.Pos[2]));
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
}
