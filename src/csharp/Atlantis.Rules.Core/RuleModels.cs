using System.Collections.Generic;

namespace Atlantis.Rules.Core;

// Runtime-safe protection, timed schedule, pulse-window analysis, and stale-base rebase models (Spec 0351 / ADR 0385).
public sealed record RuleProtectedEntity(
    string EntityGuid,
    string Label,
    IReadOnlyList<string> Locks,
    float[] ExpectedWorldPosition);

public sealed record RuleWritableEntity(
    string EntityGuid,
    string Label,
    IReadOnlyList<string> AllowedFields);

public sealed record RuleEditableWindow(
    string GroupId,
    ulong StartTick,
    ulong EndTick,
    IReadOnlyList<string> AllowedItemFields);

public sealed record RuleProtectionDocument(
    string Schema,
    int PolicyVersion,
    string SceneGuid,
    IReadOnlyList<RuleProtectedEntity> ProtectedEntities,
    IReadOnlyList<RuleWritableEntity> WritableEntities,
    IReadOnlyList<string> ProtectedGroupIds,
    RuleEditableWindow EditableWindow,
    string Sha256Hex);

public sealed record RuleScheduleItem(
    string ItemId,
    string GroupId,
    string SubGroupId,
    ulong AtTick,
    string Kind,
    int Lane,
    int MaxHp,
    int Reward,
    ulong MaxDwellTicks);

public sealed record RuleScheduleDocument(
    string Schema,
    int HandlerRegistryVersion,
    int TickRateHz,
    ulong ScheduleEndTick,
    ulong TailObservationTicks,
    int MaxItemsPerTick,
    IReadOnlyList<RuleScheduleItem> Items,
    string Sha256Hex);

public sealed record RulePulseInterval(
    int Index,
    ulong StartTick,
    ulong EndTick,
    int ItemCount,
    int PeakConcurrent);

public sealed record RuleScheduleAnalysis(
    string GroupId,
    ulong WindowStartTick,
    ulong WindowEndTick,
    int WindowItemCount,
    int PulseCount,
    IReadOnlyList<RulePulseInterval> Pulses,
    int PeakConcurrentActive,
    ulong PeakTick,
    ulong? MinInteriorBreatherTicks,
    IReadOnlyList<ulong> InteriorBreathers,
    int MaxItemsPerTick);

public sealed record RuleEntityDelta(
    string EntityGuid,
    float[] BeforePosition,
    float[] AfterPosition,
    float[] BeforeRotation,
    float[] AfterRotation,
    float[] BeforeScale,
    float[] AfterScale);

public sealed record RuleScheduleDelta(
    string ItemId,
    ulong BeforeTick,
    ulong AfterTick,
    string BeforeSubGroupId,
    string AfterSubGroupId);

public sealed record RuleRebaseLedgerNote(
    int Version,
    string Kind,
    string Actor,
    string ReceiptId,
    IReadOnlyList<string> TouchedTargets);

public sealed record RuleRebaseSummary(
    int FromVersion,
    int ToVersion,
    IReadOnlyList<RuleRebaseLedgerNote> InterveningEntries,
    IReadOnlyList<RuleEntityDelta> ChangedEntities,
    IReadOnlyList<RuleScheduleDelta> MovedScheduleItems,
    string CompactSummary);
