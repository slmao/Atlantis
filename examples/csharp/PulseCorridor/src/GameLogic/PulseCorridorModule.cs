using Atlantis.Engine;

namespace PulseCorridor.GameLogic;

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

// Native Atlantis IGameModule for 'PulseCorridor' (zero *.Authoring or Atlantis.PrototypeBridge dependencies).
public sealed class PulseCorridorModule : IGameModule
{
    private ulong _tick;

    public void OnStart(IGameContext ctx)
    {
        _tick = 0;
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        _tick++;
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
    }

    public void OnShutdown(IGameContext context)
    {
    }
}
