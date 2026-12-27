using Atlantis.Engine;

namespace Tidefront.GameLogic;

// Scene-persisted parameters for each locked harbor defense turret.
[AtlantisComponent]
public partial struct DefenseTurretConfig
{
    public int TurretSlot;
    public int CooldownTicks;
    public int Damage;
    public float Range;
}

// Scene-persisted parameters for explicitly writable neighbor sea buoys.
[AtlantisComponent]
public partial struct ChannelBuoyConfig
{
    public int BuoyIndex;
    public float SlowRadius;
}
