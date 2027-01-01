using System.Collections.Generic;
using System.IO;
using Atlantis.Rules.Core;

namespace PulseCorridor.GameLogic;

// Zero-translation simulation generated from 'PulseCorridor' declarative Behavior IR (Spec 0368 / ADR 0400).
public static class PulseCorridorSimulation
{
    public const string PrototypeName = "PulseCorridor";
    public const int TickRateHz = 60;
    public const ulong TotalTicks = 1800UL;
    public const ulong DefaultSeed = BehaviorIrEngine.DefaultSeed;
    public const string EntrySceneRelativePath = "assets/scenes/pulsecorridor_level.scene.txt";
    public const string BehaviorIrRelativePath = "gameplay/behavior/behavior_ir.json";

    public static BehaviorIrRunSummary RunPolicyAndWriteTrace(
        string projectDir,
        string policy,
        string traceOutPath,
        ulong seed = DefaultSeed) =>
        BehaviorIrEngine.RunPolicyAndWriteTrace(
            projectDir, PrototypeName, EntrySceneRelativePath, BehaviorIrRelativePath, policy, traceOutPath, seed);

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string outDir,
        ulong seed = DefaultSeed) =>
        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(
            projectDir, PrototypeName, EntrySceneRelativePath, BehaviorIrRelativePath, outDir, seed);

    public static BehaviorIrEngine CreateEngine(string projectDir, string policy)
    {
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json"));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Dictionary<string, double[]> worldPos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        return new BehaviorIrEngine(ir, sched, worldPos, policy);
    }
}
