using System.Numerics;
using Atlantis.Engine;

namespace RuinsPrototype.GameLogic;

// Pure-value [AtlantisComponent] structs validated at compile time by Atlantis.Engine.Generators (Spec 0208 R1/R5).
[AtlantisComponent]
public partial struct PlayerProgress
{
    public Vector3 ActiveCheckpoint;
    public int CrystalsCollected;
    public int RetryCount;
    public byte LastGrounded;
}

[AtlantisComponent]
public partial struct CrystalPickup
{
    public int Value;
    public byte Collected;
    public float SpinPhase;
}

[AtlantisComponent]
public partial struct CheckpointMarker
{
    public Vector3 SpawnPosition;
    public int Index;
}
