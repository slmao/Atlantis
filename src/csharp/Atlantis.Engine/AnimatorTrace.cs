using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum AnimationClipBindingStatus : byte
{
    Unbound = 0,
    Bound = 1,
    Missing = 2,
    Ambiguous = 3,
}

public sealed record AnimationBindingDiagnostic(
    EntityGuid Entity,
    int StateIndex,
    string StateName,
    string ClipName,
    AnimationClipBindingStatus Status,
    int MatchCount,
    IReadOnlyList<float>? CandidateDurations = null);

public enum AnimationStepDiagnosticKind : byte
{
    None = 0,
    DuplicateStepInTick = 1,
    MultipleAutoStepSchedulers = 2,
}

public sealed record AnimationStepDiagnostic(
    AnimationStepDiagnosticKind Kind,
    ulong Tick,
    int DuplicateCount,
    float SuppressedDeltaSeconds,
    string Message);

public enum AnimationTransitionRejectReason : byte
{
    None = 0,
    SelfTransitionDisabled = 1,
    ExitTimeNotReached = 2,
    ConditionFailed = 3,
    PreemptedByHigherPriority = 4,
}

public readonly record struct AnimationConditionEval(
    int ParamIndex,
    AnimationParamKind Kind,
    AnimationConditionOp Op,
    float ActualFloat,
    int ActualInt,
    float ThresholdFloat,
    int ThresholdInt,
    bool Passed);

public sealed record AnimationCandidateEval(
    int TransitionIndex,
    bool IsAnyState,
    int FromStateIndex,
    int ToStateIndex,
    int Priority,
    int DefinitionOrder,
    bool HasExitTime,
    float ExitTimeNormalized,
    float ActualTotalNormalized,
    AnimationTransitionRejectReason RejectReason,
    IReadOnlyList<AnimationConditionEval> Conditions);

public sealed record AnimatorTickTraceEntry(
    ulong Tick,
    EntityGuid Entity,
    bool Active,
    AnimationClipBindingStatus BindingStatus,
    int FromStateIndex,
    int ToStateIndex,
    bool Transitioned,
    int WinningTransitionIndex,
    float StateTimeSeconds,
    float NormalizedTime,
    int CompletedLoops,
    float ClipDurationSeconds,
    float BlendDurationSeconds,
    IReadOnlyList<AnimationEvent> EmittedEvents,
    IReadOnlyList<AnimationCandidateEval> Candidates);

// Opt-in bounded ring buffer for per-tick animator decisions and events (Spec 0271 R6, 0 B/tick when not attached).
public sealed class AnimatorTraceRecorder
{
    public const int DefaultCapacity = 300;

    private readonly AnimatorTickTraceEntry[] _ring;
    private int _head;
    private int _count;

    public AnimatorTraceRecorder(int capacity = DefaultCapacity, EntityGuid? entityFilter = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _ring = new AnimatorTickTraceEntry[capacity];
        EntityFilter = entityFilter;
    }

    public int Capacity => _ring.Length;
    public int Count => _count;
    public EntityGuid? EntityFilter { get; set; }

    public bool Accepts(EntityGuid entity) => !EntityFilter.HasValue || EntityFilter.Value == entity;

    public void Record(AnimatorTickTraceEntry entry)
    {
        if (!Accepts(entry.Entity)) return;
        int slot = (_head + _count) % _ring.Length;
        _ring[slot] = entry;
        if (_count < _ring.Length)
            _count++;
        else
            _head = (_head + 1) % _ring.Length;
    }

    public AnimatorTickTraceEntry this[int chronologicalIndex]
    {
        get
        {
            if ((uint)chronologicalIndex >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(chronologicalIndex));
            return _ring[(_head + chronologicalIndex) % _ring.Length];
        }
    }

    public AnimatorTickTraceEntry[] Snapshot()
    {
        var result = new AnimatorTickTraceEntry[_count];
        for (int i = 0; i < _count; ++i) result[i] = _ring[(_head + i) % _ring.Length];
        return result;
    }

    public void Clear()
    {
        Array.Clear(_ring, 0, _ring.Length);
        _head = 0;
        _count = 0;
    }
}
