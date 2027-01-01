using System;
using System.IO;
using Atlantis.Engine;
using Atlantis.Rules.Core;

namespace BeaconRelay.GameLogic;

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

// Native Atlantis IGameModule hosting the ported BeaconRelay fixed-step simulation (Spec 0367 R4).
public sealed class BeaconRelayModule : IGameModule
{
    private BeaconRelaySimulation? _sim;

    public string Policy { get; init; } = "AlternatingPulse";

    public void OnStart(IGameContext context)
    {
        string projectDir = Environment.GetEnvironmentVariable("ATLANTIS_PROJECT_DIR") ?? Directory.GetCurrentDirectory();
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
        string scenePath = Path.Combine(projectDir, BeaconRelaySimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(schedPath) && File.Exists(scenePath))
        {
            RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
            RelayScenePositions pos = BeaconRelaySimulation.LoadWorldPositionsFromSceneTxt(scenePath);
            _sim = new BeaconRelaySimulation(sched, pos, Policy);
        }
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
