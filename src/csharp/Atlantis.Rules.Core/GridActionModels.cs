using System.Collections.Generic;

namespace Atlantis.Rules.Core;

// Closed, non-Turing-complete models for atlantis.behavior_ir/3 mode="gridAction" (Spec 0394 / ADR 0417).
public enum GridDir : byte
{
    North = 0,
    East = 1,
    South = 2,
    West = 3,
}

public static class GridTileFlags
{
    public const byte None = 0;
    public const byte BlocksMove = 1;
    public const byte BlocksShot = 2;
    public const byte Solid = BlocksMove | BlocksShot;
}

public enum GridActionLifecycleState : byte
{
    Playing = 0,
    Paused = 1,
    Victory = 2,
    Defeat = 3,
    Timeout = 4,
}

public enum GridActionDefeatReason : byte
{
    None = 0,
    CoreDestroyed = 1,
    PlayerOutOfLives = 2,
}

public enum GridEnemyAiState : byte
{
    Hold = 0,
    Advance = 1,
    Aim = 2,
    Cooldown = 3,
}

public enum GridPresentationEventKind : byte
{
    None = 0,
    PlayerFired = 1,
    EnemyFired = 2,
    ShotBlockedHardWall = 3,
    ShotBlockedInvuln = 4,
    WallDamaged = 5,
    WallDestroyed = 6,
    EnemySpawned = 7,
    EnemyAimStart = 8,
    EnemyDestroyed = 9,
    PlayerDestroyed = 10,
    PlayerRespawned = 11,
    CoreDamaged = 12,
    EntryWarning = 13,
    WaveStarted = 14,
    OutcomeChanged = 15,
}

public readonly record struct GridPresentationEvent(
    ulong Tick,
    GridPresentationEventKind Kind,
    int XUnits,
    int YUnits,
    GridDir Dir,
    int PrimaryId,
    int SecondaryValue);

public sealed record GridRectDef(int X, int Y, int W, int H, string? MeshKey = null);

public sealed record GridDestructibleWallDef(
    int X,
    int Y,
    int Hp,
    string? Id = null,
    string? EntityGuid = null,
    string? MeshKey = null);

public sealed record GridCellDef(int X, int Y, string? MeshKey = null);

public sealed record GridCoreDef(
    int X,
    int Y,
    int Hp,
    int HalfExtentUnits,
    string? EntityGuid = null,
    string? BeaconEntityGuid = null);

public sealed record GridSpawnPointDef(int X, int Y, GridDir Facing);

public sealed record GridEntryDef(
    string Id,
    int X,
    int Y,
    GridDir Facing,
    string? WarningEntityGuid = null);

public sealed record GridLayoutDef(
    int Cols,
    int Rows,
    int UnitsPerCell,
    double CellSize,
    double[] OriginWorld,
    IReadOnlyList<GridRectDef> HardRects,
    IReadOnlyList<GridDestructibleWallDef> DestructibleWalls,
    IReadOnlyList<GridCellDef> LowBarriers,
    GridCoreDef Core,
    GridSpawnPointDef PlayerSpawn,
    IReadOnlyList<GridEntryDef> Entries);

public sealed record GridPlayerMotorDef(
    int SpeedUnitsPerTick,
    int HalfExtentUnits,
    int FireCooldownTicks,
    int TurnBufferTicks,
    int CenterSnapUnits,
    IReadOnlyList<GridDir> DirTieOrder,
    int ReserveLives,
    int RespawnDelayTicks,
    int RespawnInvulnTicks,
    int MaxActiveProjectiles,
    int RecoilTicks = 6,
    string PresentationKey = "player_tank");

public sealed record GridProjectileFactionDef(
    int SpeedUnitsPerTick,
    int MaxRangeUnits,
    int Damage,
    bool CanBreakWalls,
    string PresentationKey);

public sealed record GridProjectilesDef(
    int MaxPool,
    GridProjectileFactionDef Player,
    GridProjectileFactionDef Enemy);

public sealed record GridEnemyTypeDef(
    int Hp,
    int SpeedUnitsPerTick,
    int HalfExtentUnits,
    int AimTicks,
    int ShootCooldownTicks,
    int MaxRangeCells,
    int Damage,
    int Reward,
    int RerouteWaitTicks,
    string PresentationKey);

public sealed record GridWaveSpawnGroupDef(string EntryId, string EnemyType, int Count);

public sealed record GridWaveDef(
    string Id,
    int WarningTicks,
    int GapTicks,
    int InterWaveTicks,
    int FirstEnemyHoldTicks,
    IReadOnlyList<GridWaveSpawnGroupDef> Spawns);

public sealed record GridWaveDirectorDef(IReadOnlyList<GridWaveDef> Waves);

public sealed record GridLifecycleDef(
    string RestartPolicy = "postTerminalOnly",
    bool AllowDebugRestart = true);

public sealed record GridTouchStickDef(
    double CenterX,
    double CenterY,
    double Radius,
    double DeadZone = 0.2);

public sealed record GridHudDef(
    bool ShowWave = true,
    bool ShowEnemies = true,
    bool ShowCoreHp = true,
    bool ShowLives = true,
    bool ShowScore = true);

public sealed record GridEventFeedbackDef(
    string? VfxAsset = null,
    string? AudioAsset = null);

public sealed record BehaviorRuleAssertionDef(
    string Name,
    string When,
    string Metric,
    string Op,
    long Expected,
    ulong? AtTick = null,
    string? EventKind = null);

public sealed record BehaviorRuleAssertionResult(
    string Name,
    ulong Tick,
    bool Passed,
    string Metric,
    long Actual,
    string Op,
    long Expected,
    string Detail);

public sealed record GridActionConfig(
    GridLayoutDef Grid,
    GridPlayerMotorDef Player,
    GridProjectilesDef Projectiles,
    IReadOnlyDictionary<string, GridEnemyTypeDef> EnemyTypes,
    GridWaveDirectorDef WaveDirector,
    GridLifecycleDef Lifecycle,
    GridTouchStickDef? TouchStick = null,
    GridHudDef? Hud = null,
    IReadOnlyDictionary<string, GridEventFeedbackDef>? EventFeedback = null,
    IReadOnlyList<BehaviorRuleAssertionDef>? RuleAssertions = null);

// Zero-alloc live snapshots exposed to generated v3 presentation hosts (Spec 0394 R6).
public struct GridEnemyState
{
    public int StableId;
    public int TypeIndex;
    public int X;
    public int Y;
    public GridDir Dir;
    public int Hp;
    public GridEnemyAiState AiState;
    public int StateTimer;
    public int BlockedWaitTicks;
    public int AimFlashTicks;
    public int HitFlashTicks;
    public bool Active;
}

public struct GridProjectileState
{
    public int StableId;
    public bool IsPlayer;
    public int X;
    public int Y;
    public GridDir Dir;
    public int SpeedUnitsPerTick;
    public int MaxRangeUnits;
    public int TraveledUnits;
    public int Damage;
    public bool CanBreakWalls;
    public bool Active;
}

public readonly record struct GridPlayerSnapshot(
    bool Alive,
    int X,
    int Y,
    GridDir Dir,
    int ReserveLives,
    int RespawnTimerTicks,
    int InvulnTicks,
    int FireCooldownTicks,
    int RecoilTicks);
