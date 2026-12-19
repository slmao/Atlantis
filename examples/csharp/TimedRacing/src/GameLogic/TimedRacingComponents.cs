using Atlantis.Engine;

namespace TimedRacing.GameLogic;

// Scene-persisted ordered checkpoint, finish line, and boost pad configuration (Spec 0226 R1).
[AtlantisComponent]
public partial struct RaceGateConfig
{
    public int GateIndex;
    public float BoostImpulse;
    public byte IsFinish;
}

// Scene-persisted arcade vehicle handling parameters tunable without recompiling C# (Spec 0226 R1).
[AtlantisComponent]
public partial struct RacerTuningConfig
{
    public float MaxSpeed;
    public float Acceleration;
    public float SteeringRate;
    public float Drag;
}
