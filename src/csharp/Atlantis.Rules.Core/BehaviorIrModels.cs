using System.Collections.Generic;

namespace Atlantis.Rules.Core;

// Closed, non-Turing-complete declarative behavior IR models for cross-engine execution (Specs 0368 / 0375).
public sealed record BehaviorVariableDef(
    long Initial,
    long? Min = null,
    long? Max = null);

public sealed record BehaviorActorSpawnRule(
    double SpawnX,
    double SpawnY,
    IReadOnlyList<double> LaneZ,
    double GoalX,
    string ActorHpField,
    string ActorRewardField,
    string OnSpawnIncrementVar,
    string OnClearIncrementVar,
    string OnClearAddRewardVar,
    string OnBreachIncrementVar,
    string OnBreachDecrementVar,
    long OnBreachPenalty);

public sealed record BehaviorEmitterRule(
    string EntityGuid,
    ulong IntervalTicks,
    int Damage,
    IReadOnlyList<int> PreferredLanes,
    double? MaxRange = null);

public sealed record BehaviorActionRule(
    string Id,
    string EntityGuid,
    double Radius,
    int Damage,
    ulong CooldownTicks,
    ulong InitialDelayTicks,
    string KeyHint,
    string? IncrementVar = null);

public sealed record BehaviorPolicyDriver(
    string Mode,
    string? Action = null,
    IReadOnlyList<string>? Actions = null,
    string? InputStream = null);

public sealed record BehaviorTriggerZone(
    string EntityGuid,
    double[] LocalCenter,
    double[] LocalHalfExtents,
    uint LayerMask,
    uint TagId,
    string? ZoneId = null,
    string TriggerKind = "passive",
    int Priority = 0,
    bool OneShot = false,
    string? OnEnterIncrementVar = null,
    string? OnEnterAddVar = null,
    long OnEnterDelta = 0L);

public sealed record BehaviorObservedEntity(
    string EntityGuid,
    string? ActiveIfVarPositive = null);

public sealed record BehaviorRngConfig(
    string Algorithm,
    ulong Seed);

public sealed record BehaviorActorTypeDef(
    double HpScale = 1.0,
    double SpeedScale = 1.0,
    double RewardScale = 1.0,
    string? PresentationKey = null);

public sealed record BehaviorPresentationDef(
    IReadOnlyDictionary<string, string> ActorMeshes,
    IReadOnlyList<string> HudCounters,
    string? HitVfxId = null,
    string? HitAudioId = null);

public sealed record BehaviorInputBinding(
    string ActionId,
    IReadOnlyList<string> KeyHints,
    string? TouchZone = null,
    string? PointerButton = null,
    string? Kind = null);

// Canonical discrete input event shared across Browser, Node, Windows, and Android (Specs 0375 / 0394).
public sealed record BehaviorInputEvent(
    ulong Tick,
    int Sequence,
    string ActionId,
    double Value = 1.0,
    string Phase = "pulse");

public sealed record BehaviorIrDocument(
    string Schema,
    int Version,
    int TickRateHz,
    ulong TotalTicks,
    ulong CheckpointIntervalTicks,
    IReadOnlyDictionary<string, BehaviorVariableDef> Variables,
    BehaviorActorSpawnRule ActorSpawn,
    IReadOnlyList<BehaviorEmitterRule> Emitters,
    IReadOnlyList<BehaviorActionRule> Actions,
    IReadOnlyDictionary<string, BehaviorPolicyDriver> Policies,
    IReadOnlyList<BehaviorTriggerZone> TriggerZones,
    IReadOnlyList<BehaviorObservedEntity> ObservedEntities,
    string Sha256Hex,
    string BreachMode = "goalX",
    BehaviorRngConfig? Rng = null,
    IReadOnlyDictionary<string, BehaviorActorTypeDef>? ActorTypes = null,
    BehaviorPresentationDef? Presentation = null,
    IReadOnlyList<BehaviorInputBinding>? InputBindings = null,
    string Mode = "laneDefense",
    GridActionConfig? GridAction = null)
{
    public const string SchemaId = "atlantis.behavior_ir/1";
    public const string SchemaIdV2 = "atlantis.behavior_ir/2";
    public const string SchemaIdV3 = "atlantis.behavior_ir/3";
    public bool IsGridAction => Version == 3 && Mode == "gridAction" && GridAction is not null;
}
