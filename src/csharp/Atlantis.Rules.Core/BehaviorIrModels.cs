using System.Collections.Generic;

namespace Atlantis.Rules.Core;

// Closed, non-Turing-complete declarative behavior IR models for cross-engine execution (Spec 0368 R1 / ADR 0400 D1).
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
    IReadOnlyList<string>? Actions = null);

public sealed record BehaviorTriggerZone(
    string EntityGuid,
    double[] LocalCenter,
    double[] LocalHalfExtents,
    uint LayerMask,
    uint TagId);

public sealed record BehaviorObservedEntity(
    string EntityGuid,
    string? ActiveIfVarPositive = null);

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
    string Sha256Hex)
{
    public const string SchemaId = "atlantis.behavior_ir/1";
}
