using System.Numerics;
using Atlantis.Engine;

namespace RuinsAdventure.GameLogic;

// Pure-value gameplay components validated by Atlantis.Engine.Generators (Spec 0216 R1).
[AtlantisComponent]
public partial struct AdventureProgress
{
    public Vector3 ActiveCheckpoint;
    public int CrystalsCollected;
    public int RetryCount;
    public int CheckpointIndex;
    public byte GateOpen;
    public byte LastGrounded;
}

[AtlantisComponent]
public partial struct AdventureCrystal
{
    public int Index;
    public byte Collected;
    public float SpinPhase;
}

[AtlantisComponent]
public partial struct AdventureCheckpoint
{
    public Vector3 SpawnPosition;
    public int Index;
}

// Scene-persisted checkpoint design parameters bound from gameplay/scenes/<guid>.components.json (Spec 0218 R6).
[AtlantisComponent]
public partial struct CheckpointConfig
{
    public int Index;
    public Vector3 RespawnOffset;
}
