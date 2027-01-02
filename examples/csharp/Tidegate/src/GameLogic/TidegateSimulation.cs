#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Rules.Core;

namespace Tidegate.GameLogic;

// Zero-translation v3 gridAction simulation delegating directly through TidegateModule so host and parity share one executor (Spec 0394).
public static class TidegateSimulation
{
    public const string PrototypeName = "Tidegate";
    public const int TickRateHz = 60;
    public const ulong TotalTicks = 900UL;
    public const ulong DefaultSeed = BehaviorIrEngine.DefaultSeed;
    public const string EntrySceneRelativePath = "assets/scenes/tidegate_level.scene.txt";
    public const string BehaviorIrRelativePath = "gameplay/behavior/behavior_ir.json";

    public static BehaviorIrRunSummary RunPolicyAndWriteTrace(
        string projectDir,
        string policy,
        string traceOutPath,
        ulong seed = DefaultSeed)
    {
        var mod = new TidegateModule(projectDir, policy, traceOutPath, seed);
        mod.RunHeadlessToCompletion();
        return mod.LastSummary ?? throw new InvalidDataException("Module finished without producing a run summary.");
    }

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string outDir,
        ulong seed = DefaultSeed)
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var summaries = new List<BehaviorIrRunSummary>(ir.Policies.Count);
        foreach (string policy in ir.Policies.Keys.OrderBy(static k => k, System.StringComparer.Ordinal))
            summaries.Add(RunPolicyAndWriteTrace(projectDir, policy, Path.Combine(outDir, $"{policy}.trace.json"), seed));
        return summaries;
    }

    public static BehaviorIrEngine CreateEngine(
        string projectDir,
        string policy,
        bool interactiveMode = false,
        string? scheduleOverridePath = null,
        bool recordTickDigests = true,
        bool? useOptimizedKernel = null)
    {
        string schedPath = string.IsNullOrWhiteSpace(scheduleOverridePath)
            ? Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json")
            : Path.GetFullPath(scheduleOverridePath);
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var (worldPos, worldMats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(
            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        bool effectiveO1 = useOptimizedKernel ?? BehaviorIrEngine.ReadO1OptimizedKernelFromProject(projectDir, defaultValue: false);
        return new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode, worldMats, useOptimizedKernel: effectiveO1, recordTickDigests: recordTickDigests);
    }
}
