using System;
using System.IO;
using Atlantis.Engine;
using Atlantis.Rules.Core;

namespace BeaconRelay.GameLogic;

// User-owned Path A IGameModule hosting the ported BeaconRelay fixed-step simulation (Specs 0372 / 0384 R1 M5).
public sealed class BeaconRelayModule : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private BeaconRelaySimulation? _sim;

    public string Policy { get; init; } = "AlternatingPulse";
    public ulong Tick => _sim?.Tick ?? 0UL;

    public BeaconRelayModule()
        : this(null, "AlternatingPulse")
    {
    }

    public BeaconRelayModule(string? projectRoot, string policy = "AlternatingPulse")
    {
        _configuredProjectRoot = projectRoot;
        Policy = policy;
    }

    public void OnStart(IGameContext context)
    {
        string projectDir = !string.IsNullOrWhiteSpace(_configuredProjectRoot)
            ? Path.GetFullPath(_configuredProjectRoot)
            : (Environment.GetEnvironmentVariable("ATLANTIS_PROJECT_DIR") ?? Directory.GetCurrentDirectory());
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
        string scenePath = Path.Combine(projectDir, BeaconRelaySimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(schedPath))
            throw new FileNotFoundException($"[BeaconRelay] Missing baseline schedule: '{schedPath}'.", schedPath);
        if (!File.Exists(scenePath))
            throw new FileNotFoundException($"[BeaconRelay] Missing entry scene: '{scenePath}'.", scenePath);
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        RelayScenePositions pos = BeaconRelaySimulation.LoadWorldPositionsFromSceneTxt(scenePath);
        _sim = new BeaconRelaySimulation(sched, pos, Policy);
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_sim is not null && _sim.Tick < BeaconRelaySimulation.TotalTicks)
            _sim.StepTick();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
    }

    public void OnShutdown(IGameContext context)
    {
        _sim = null;
    }
}
