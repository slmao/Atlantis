using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Atlantis.Animation.Authoring;

public sealed record AnimSimEdgeEval(
    string TransitionId,
    string FromStateId,
    string ToStateId,
    bool IsAnyState,
    int Priority,
    bool ExitTimeMet,
    bool ConditionsMet,
    bool Won,
    string Reason,
    string ActualValues);

public sealed record AnimSimFiredEvent(
    string StateId,
    int EventId,
    int Payload,
    float NormalizedTime);

public sealed record AnimSimBlendWeight(
    string ClipId,
    string ClipName,
    float Threshold,
    float Weight,
    float SampleTimeSeconds);

public sealed record AnimSimOverlaySlotStatus(
    bool Active,
    string SlotName,
    string ClipName,
    ulong PlaySerial,
    float Weight,
    float NormalizedTime,
    int Priority,
    string LastReason,
    float TimeSeconds = 0.0f);

public sealed record AnimSimOverlayEnded(
    ulong Tick,
    string SlotName,
    string ClipName,
    ulong PlaySerial,
    string Reason);

public sealed record AnimSimSocketSample(
    ulong Tick,
    string SocketName,
    string BoneName,
    float[] WorldPosition,
    float[]? WorldRotationXyzw = null,
    AnimPoseAuditStatus PoseStatus = AnimPoseAuditStatus.NotMeasured);

public sealed class AnimSimLayerAuditReport
{
    public bool Ok => Diagnostics.Count == 0;
    public int TotalTicks { get; init; }
    public int InMaskBoneCount { get; init; }
    public int OutOfMaskBoneCount { get; init; }
    public AnimPoseAuditStatus PoseAuditStatus { get; init; } = AnimPoseAuditStatus.NotMeasured;
    public int MeasuredTickCount { get; init; }
    public float? OutOfMaskMaxDelta { get; init; }
    public string? WorstOutOfMaskBone { get; init; }
    public ulong? WorstOutOfMaskTick { get; init; }
    public string? UnmeasuredReason { get; init; }
    public int OverlayCompletedCount { get; init; }
    public int OverlayInterruptedCount { get; init; }
    public IReadOnlyList<AnimSimOverlayEnded> OverlayEndedEvents { get; init; } = Array.Empty<AnimSimOverlayEnded>();
    public IReadOnlyList<AnimSimSocketSample> SocketSamples { get; init; } = Array.Empty<AnimSimSocketSample>();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

public sealed record AnimSimTickSnapshot(
    ulong Tick,
    string FromStateId,
    string ActiveStateId,
    string ActiveStateName,
    float NormalizedTime,
    float StateTimeSeconds,
    int CompletedLoops,
    float ClipDurationSeconds,
    string? TransitionTakenId,
    float BlendDurationSeconds,
    IReadOnlyList<AnimSimEdgeEval> EvaluatedEdges,
    IReadOnlyList<AnimSimFiredEvent> FiredEvents,
    IReadOnlyList<AnimSimBlendWeight>? BlendWeights = null,
    AnimSimOverlaySlotStatus? OverlaySlot = null,
    IReadOnlyList<AnimSimOverlayEnded>? OverlayEndedEvents = null);

public sealed class AnimSimResult
{
    public bool Ok => Diagnostics.Count == 0;
    public IReadOnlyList<AnimSimTickSnapshot> Ticks { get; init; } = Array.Empty<AnimSimTickSnapshot>();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

public sealed record AnimSimTickDiff(
    ulong Tick,
    string StateA,
    string StateB,
    float PhaseA,
    float PhaseB,
    float WeightDelta,
    int EventCountA,
    int EventCountB,
    string WeightsSummaryA,
    string WeightsSummaryB);

public sealed record AnimStateFirstEntryDiff(
    string StateName,
    ulong? FirstTickA,
    ulong? FirstTickB,
    long? DeltaTicks);

public sealed class AnimSimCompareReport
{
    public bool Ok => Diagnostics.Count == 0;
    public int TotalTicks { get; init; }
    public int DifferingStateTicks { get; init; }
    public float MaxWeightDelta { get; init; }
    public float MaxPhaseDelta { get; init; }
    public float OverlayWeightMaxDelta { get; init; }
    public int OverlayInterruptionDiffCount { get; init; }
    public int TotalEventsA { get; init; }
    public int TotalEventsB { get; init; }
    public IReadOnlyList<ulong> DuplicateEventTicksA { get; init; } = Array.Empty<ulong>();
    public IReadOnlyList<ulong> DuplicateEventTicksB { get; init; } = Array.Empty<ulong>();
    public IReadOnlyList<AnimStateFirstEntryDiff> StateFirstEntryDiffs { get; init; } = Array.Empty<AnimStateFirstEntryDiff>();
    public IReadOnlyList<AnimSimTickDiff> TickDiffs { get; init; } = Array.Empty<AnimSimTickDiff>();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

// Stateful deterministic simulator mirroring Atlantis.Engine.AnimatorHost tick-for-tick including Blend1D (Spec 0277 A3 / Spec 0279 A4).
public sealed class AnimationControllerSimInstance
{
    private readonly AnimationControllerDocument _doc;
    private readonly CompiledAnimationController _compiled;
    private readonly float[] _clipDurations;
    private readonly float[][] _childDurations;
    private readonly Dictionary<string, int> _paramIndexByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stateIndexById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stateIndexByName = new(StringComparer.Ordinal);
    private readonly bool[] _bools;
    private readonly int[] _ints;
    private readonly float[] _floats;
    private readonly bool[] _triggers;
    private readonly (AnimTransitionDoc Doc, int DefIndex)[][] _orderedEdgesByState;
    private readonly IReadOnlyDictionary<string, float>? _explicitDurations;
    private readonly Dictionary<string, float> _libDurations;

    private bool _started;
    private int _currentState;
    private int _forcedState = -1;
    private float _stateTime;
    private float _sharedPhase;
    private float _effectiveDuration = 1.0f;
    private int _completedLoops;
    private bool _playing;
    private ulong _tick;
    // Spec 0282 A5: single prioritized UpperBody overlay slot state mirroring AnimatorHost.
    private bool _overlayActive;
    private bool _overlayCancelling;
    private ulong _overlaySerial;
    private ulong _nextOverlaySerial;
    private string _overlayClipName = string.Empty;
    private float _overlayDuration;
    private float _overlayTime;
    private float _overlayBlendIn;
    private float _overlayBlendOut;
    private float _overlayCancelFadeDuration;
    private float _overlayCancelFadeElapsed;
    private float _overlayCancelStartWeight;
    private float _overlayWeight;
    private int _overlayPriority;
    private string _overlayLastReason = "None";
    private readonly List<AnimSimOverlayEnded> _pendingOverlayEnded = new();

    public AnimationControllerSimInstance(
        AnimationControllerDocument doc,
        CompiledAnimationController compiled,
        IReadOnlyDictionary<string, float>? clipDurations = null,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null)
    {
        _doc = doc.Clone();
        _compiled = compiled;
        int pCount = _doc.Parameters.Count;
        _bools = new bool[pCount];
        _ints = new int[pCount];
        _floats = new float[pCount];
        _triggers = new bool[pCount];
        for (int i = 0; i < pCount; ++i)
        {
            AnimParameterDoc p = _doc.Parameters[i];
            _paramIndexByName[p.Name] = i;
            _paramIndexByName[p.Id] = i;
        }

        int sCount = _doc.States.Count;
        _clipDurations = new float[sCount];
        _childDurations = new float[sCount][];
        _orderedEdgesByState = new (AnimTransitionDoc, int)[sCount][];
        var libDurations = BuildLibraryDurationLookup(libraries);
        _explicitDurations = clipDurations;
        _libDurations = libDurations;

        for (int i = 0; i < sCount; ++i)
        {
            AnimStateDoc s = _doc.States[i];
            CompiledStateDef cs = _compiled.States[i];
            _stateIndexById[s.Id] = i;
            _stateIndexByName[s.Name] = i;
            if (IsBlend1D(cs))
            {
                _childDurations[i] = new float[cs.BlendChildren.Count];
                for (int c = 0; c < cs.BlendChildren.Count; ++c)
                    _childDurations[i][c] = ResolveDuration(cs.BlendChildren[c].ClipId, cs.BlendChildren[c].ClipName, clipDurations, libDurations);
                _clipDurations[i] = _childDurations[i].Length > 0 ? _childDurations[i][0] : 1.0f;
            }
            else
            {
                _childDurations[i] = Array.Empty<float>();
                _clipDurations[i] = ResolveDuration(cs.ClipId, cs.ClipName, clipDurations, libDurations);
            }

            var ordered = AnimationControllerCompiler.GetOrderedTransitionsForState(_doc, s.Id);
            _orderedEdgesByState[i] = ordered.Select(static o => (o.Transition, o.DefinitionIndex)).ToArray();
        }

        Reset();
    }

    public ulong TickCount => _tick;
    public int ActiveStateIndex => _currentState;
    public string ActiveStateId => _currentState >= 0 && _currentState < _doc.States.Count ? _doc.States[_currentState].Id : string.Empty;
    public string ActiveStateName => _currentState >= 0 && _currentState < _doc.States.Count ? _doc.States[_currentState].Name : string.Empty;
    public float StateTimeSeconds => _stateTime;
    public int CompletedLoops => _completedLoops;
    public bool IsPlaying => _playing;
    public float NormalizedTime
    {
        get
        {
            if (_currentState < 0 || _currentState >= _compiled.States.Count) return 0.0f;
            if (IsBlend1D(_compiled.States[_currentState])) return _sharedPhase;
            float dur = _clipDurations[_currentState];
            return dur > 0.0f ? Math.Clamp(_stateTime / dur, 0.0f, 1.0f) : 0.0f;
        }
    }

    public void Reset()
    {
        for (int i = 0; i < _doc.Parameters.Count; ++i)
        {
            AnimParameterDoc p = _doc.Parameters[i];
            _bools[i] = p.DefaultBool;
            _ints[i] = p.DefaultInt;
            _floats[i] = p.DefaultFloat;
            _triggers[i] = false;
        }
        _currentState = Math.Clamp(_compiled.DefaultStateIndex, 0, Math.Max(0, _doc.States.Count - 1));
        _forcedState = -1;
        _started = false;
        _stateTime = 0.0f;
        _sharedPhase = 0.0f;
        _effectiveDuration = _currentState < _clipDurations.Length ? _clipDurations[_currentState] : 1.0f;
        _completedLoops = 0;
        _playing = false;
        _tick = 0UL;
        _overlayActive = false;
        _overlayCancelling = false;
        _overlaySerial = 0UL;
        _nextOverlaySerial = 0UL;
        _overlayClipName = string.Empty;
        _overlayDuration = 0.0f;
        _overlayTime = 0.0f;
        _overlayWeight = 0.0f;
        _overlayPriority = 0;
        _overlayLastReason = "None";
        _pendingOverlayEnded.Clear();
    }

    public AnimSimOverlaySlotStatus OverlayStatus => new(
        _overlayActive && !_overlayCancelling,
        _doc.OverlaySlot?.Name ?? "UpperBody",
        _overlayActive ? _overlayClipName : string.Empty,
        _overlaySerial,
        _overlayWeight,
        _overlayDuration > 1e-6f ? Math.Clamp(_overlayTime / _overlayDuration, 0.0f, 1.0f) : 0.0f,
        _overlayPriority,
        _overlayLastReason,
        _overlayActive ? _overlayTime : 0.0f);

    public void ApplyBindingDefaults(AnimatorBindingDocument? binding)
    {
        if (binding is null) return;
        foreach ((string k, bool v) in binding.DefaultBoolOverrides) SetBool(k, v);
        foreach ((string k, int v) in binding.DefaultIntOverrides) SetInt(k, v);
        foreach ((string k, float v) in binding.DefaultFloatOverrides) SetFloat(k, v);
    }

    public bool CanPlayOverlaySlot(int priority, out string? rejectReason)
    {
        if (_currentState >= 0 && _currentState < _doc.States.Count && _doc.States[_currentState].CancelsOverlay)
        {
            rejectReason = $"Active state '{_doc.States[_currentState].Name}' cancels overlay.";
            return false;
        }
        if (_overlayActive && !_overlayCancelling && _overlayPriority > priority)
        {
            rejectReason = $"Active overlay priority ({_overlayPriority}) exceeds requested priority ({priority}).";
            return false;
        }
        rejectReason = null;
        return true;
    }

    public bool TryPlayOverlaySlot(
        string clipName, float blendInSeconds, float blendOutSeconds, int priority, out ulong playSerial, out string? rejectReason)
    {
        playSerial = 0UL;
        if (string.IsNullOrWhiteSpace(clipName))
        {
            rejectReason = "Overlay clip name is required.";
            return false;
        }
        if (!CanPlayOverlaySlot(priority, out rejectReason)) return false;

        string slotName = _doc.OverlaySlot?.Name ?? "UpperBody";
        if (_overlayActive && !_overlayCancelling)
        {
            _overlayLastReason = "PreemptedByHigherPriority";
            _pendingOverlayEnded.Add(new AnimSimOverlayEnded(_tick, slotName, _overlayClipName, _overlaySerial, _overlayLastReason));
        }

        playSerial = ++_nextOverlaySerial;
        _overlayActive = true;
        _overlayCancelling = false;
        _overlaySerial = playSerial;
        _overlayClipName = clipName;
        _overlayDuration = ResolveDuration(clipName, clipName, _explicitDurations, _libDurations);
        _overlayTime = 0.0f;
        _overlayBlendIn = blendInSeconds >= 0.0f ? blendInSeconds : (_doc.OverlaySlot?.DefaultBlendInSeconds ?? 0.08f);
        _overlayBlendOut = blendOutSeconds >= 0.0f ? blendOutSeconds : (_doc.OverlaySlot?.DefaultBlendOutSeconds ?? 0.12f);
        _overlayWeight = _overlayBlendIn <= 1e-5f ? 1.0f : 0.0f;
        _overlayPriority = priority;
        return true;
    }

    public bool CancelOverlaySlot(float blendOutSeconds = 0.0f)
    {
        if (!_overlayActive || _overlayCancelling) return false;
        string slotName = _doc.OverlaySlot?.Name ?? "UpperBody";
        _overlayLastReason = "CancelledByRequest";
        _pendingOverlayEnded.Add(new AnimSimOverlayEnded(_tick, slotName, _overlayClipName, _overlaySerial, _overlayLastReason));
        if (float.IsFinite(blendOutSeconds) && blendOutSeconds > 1e-5f && _overlayWeight > 1e-5f)
        {
            _overlayCancelling = true;
            _overlayCancelFadeDuration = blendOutSeconds;
            _overlayCancelFadeElapsed = 0.0f;
            _overlayCancelStartWeight = _overlayWeight;
        }
        else
        {
            ClearOverlay();
        }
        return true;
    }

    private void ClearOverlay()
    {
        _overlayActive = false;
        _overlayCancelling = false;
        _overlayWeight = 0.0f;
        _overlayTime = 0.0f;
        _overlayDuration = 0.0f;
    }

    public bool SetBool(string nameOrId, bool value)
    {
        if (!_paramIndexByName.TryGetValue(nameOrId, out int idx) || _doc.Parameters[idx].Kind != AnimParamKind.Bool) return false;
        _bools[idx] = value;
        return true;
    }

    public bool SetInt(string nameOrId, int value)
    {
        if (!_paramIndexByName.TryGetValue(nameOrId, out int idx) || _doc.Parameters[idx].Kind != AnimParamKind.Int) return false;
        _ints[idx] = value;
        return true;
    }

    public bool SetFloat(string nameOrId, float value)
    {
        if (!float.IsFinite(value)) return false;
        if (!_paramIndexByName.TryGetValue(nameOrId, out int idx) || _doc.Parameters[idx].Kind != AnimParamKind.Float) return false;
        _floats[idx] = value;
        return true;
    }

    public bool SetTrigger(string nameOrId)
    {
        if (!_paramIndexByName.TryGetValue(nameOrId, out int idx) || _doc.Parameters[idx].Kind != AnimParamKind.Trigger) return false;
        _triggers[idx] = true;
        return true;
    }

    public bool ResetTrigger(string nameOrId)
    {
        if (!_paramIndexByName.TryGetValue(nameOrId, out int idx) || _doc.Parameters[idx].Kind != AnimParamKind.Trigger) return false;
        _triggers[idx] = false;
        return true;
    }

    public bool ForceState(string stateNameOrId)
    {
        if (_stateIndexById.TryGetValue(stateNameOrId, out int idx) || _stateIndexByName.TryGetValue(stateNameOrId, out idx))
        {
            _forcedState = idx;
            return true;
        }
        return false;
    }

    public bool GetBool(string nameOrId) => _paramIndexByName.TryGetValue(nameOrId, out int i) && _bools[i];
    public int GetInt(string nameOrId) => _paramIndexByName.TryGetValue(nameOrId, out int i) ? _ints[i] : 0;
    public float GetFloat(string nameOrId) => _paramIndexByName.TryGetValue(nameOrId, out int i) ? _floats[i] : 0.0f;
    public bool IsTriggerSet(string nameOrId) => _paramIndexByName.TryGetValue(nameOrId, out int i) && _triggers[i];

    public AnimSimTickSnapshot Step(float dt)
    {
        ulong tick = _tick++;
        var fired = new List<AnimSimFiredEvent>();
        var evals = new List<AnimSimEdgeEval>();
        string fromStateId = _started ? ActiveStateId : string.Empty;

        if (!_started)
        {
            int initial = _forcedState >= 0 ? _forcedState : _currentState;
            _forcedState = -1;
            _started = true;
            EnterState(initial, tick, fired);
            AdvanceClock(dt, fired);
            AdvanceOverlayClock(tick, dt);
            return BuildSnapshot(tick, fromStateId, null, 0.0f, evals, fired);
        }

        if (_forcedState >= 0)
        {
            int target = _forcedState;
            _forcedState = -1;
            fromStateId = ActiveStateId;
            EnterState(target, tick, fired);
            AdvanceClock(dt, fired);
            AdvanceOverlayClock(tick, dt);
            return BuildSnapshot(tick, fromStateId, "__forced__", 0.0f, evals, fired);
        }

        float curNorm = IsBlend1D(_compiled.States[_currentState])
            ? _sharedPhase
            : (_clipDurations[_currentState] > 0.0f ? Math.Clamp(_stateTime / _clipDurations[_currentState], 0.0f, 1.0f) : 1.0f);
        float curTotalNorm = _completedLoops + curNorm;

        AnimTransitionDoc? winner = null;
        foreach (var (t, _) in _orderedEdgesByState[_currentState])
        {
            int toIdx = _stateIndexById[t.ToStateId];
            if (winner is not null)
            {
                evals.Add(new AnimSimEdgeEval(t.Id, t.FromStateId, t.ToStateId, t.IsAnyState, t.Priority, false, false, false, "SkippedAfterWinner", string.Empty));
                continue;
            }
            if (!t.CanTransitionToSelf && toIdx == _currentState)
            {
                evals.Add(new AnimSimEdgeEval(t.Id, t.FromStateId, t.ToStateId, t.IsAnyState, t.Priority, false, false, false, "SelfTransitionDisallowed", string.Empty));
                continue;
            }
            bool exitMet = !t.HasExitTime || curTotalNorm >= t.ExitTimeNormalized;
            var (condsMet, actualSummary) = EvaluateConditions(t);
            if (!exitMet)
            {
                evals.Add(new AnimSimEdgeEval(t.Id, t.FromStateId, t.ToStateId, t.IsAnyState, t.Priority, false, condsMet, false,
                    $"ExitTimeNotReached({curTotalNorm.ToString("0.###", CultureInfo.InvariantCulture)}<{t.ExitTimeNormalized.ToString("0.###", CultureInfo.InvariantCulture)})",
                    actualSummary));
                continue;
            }
            if (!condsMet)
            {
                evals.Add(new AnimSimEdgeEval(t.Id, t.FromStateId, t.ToStateId, t.IsAnyState, t.Priority, true, false, false, "ConditionFailed", actualSummary));
                continue;
            }

            winner = t;
            evals.Add(new AnimSimEdgeEval(t.Id, t.FromStateId, t.ToStateId, t.IsAnyState, t.Priority, true, true, true, "Taken", actualSummary));
        }

        if (winner is not null)
        {
            ConsumeTriggers(winner);
            fromStateId = ActiveStateId;
            EnterState(_stateIndexById[winner.ToStateId], tick, fired);
            AdvanceClock(dt, fired);
            AdvanceOverlayClock(tick, dt);
            return BuildSnapshot(tick, fromStateId, winner.Id, winner.BlendDurationSeconds, evals, fired);
        }

        AdvanceClock(dt, fired);
        AdvanceOverlayClock(tick, dt);
        return BuildSnapshot(tick, fromStateId, null, 0.0f, evals, fired);
    }

    public static int EvaluateBlend1D(
        IReadOnlyList<CompiledBlend1DChildDef> sortedChildren, float paramValue,
        out int i0, out float w0, out int i1, out float w1)
    {
        int n = sortedChildren.Count;
        i1 = 0; w1 = 0.0f;
        if (n <= 1 || !float.IsFinite(paramValue) || paramValue <= sortedChildren[0].Threshold)
        {
            i0 = 0; w0 = 1.0f; return 1;
        }
        if (paramValue >= sortedChildren[n - 1].Threshold)
        {
            i0 = n - 1; w0 = 1.0f; return 1;
        }
        for (int i = 0; i < n - 1; ++i)
        {
            float t0 = sortedChildren[i].Threshold;
            float t1 = sortedChildren[i + 1].Threshold;
            if (paramValue <= t1)
            {
                float span = t1 - t0;
                float alpha = span > 1e-6f ? Math.Clamp((paramValue - t0) / span, 0.0f, 1.0f) : 0.0f;
                if (alpha <= 1e-6f) { i0 = i; w0 = 1.0f; return 1; }
                if (alpha >= 1.0f - 1e-6f) { i0 = i + 1; w0 = 1.0f; return 1; }
                i0 = i; w0 = 1.0f - alpha; i1 = i + 1; w1 = alpha; return 2;
            }
        }
        i0 = n - 1; w0 = 1.0f; return 1;
    }

    private void EnterState(int stateIdx, ulong tick, List<AnimSimFiredEvent> fired)
    {
        _currentState = stateIdx;
        _stateTime = 0.0f;
        _sharedPhase = 0.0f;
        _completedLoops = 0;
        _playing = true;
        _effectiveDuration = ComputeEffectiveDuration(stateIdx);
        if (_doc.States[stateIdx].CancelsOverlay && _overlayActive)
        {
            if (!_overlayCancelling)
            {
                string slotName = _doc.OverlaySlot?.Name ?? "UpperBody";
                _overlayLastReason = "CancelledByFullBodyState";
                _pendingOverlayEnded.Add(new AnimSimOverlayEnded(tick, slotName, _overlayClipName, _overlaySerial, _overlayLastReason));
            }
            ClearOverlay();
        }
        EmitStateEventsInRange(stateIdx, 0.0f, 0.0f, includeMin: true, fired);
    }

    private void AdvanceOverlayClock(ulong tick, float dt)
    {
        if (!_overlayActive || dt <= 0.0f) return;
        if (_overlayCancelling)
        {
            _overlayCancelFadeElapsed += dt;
            if (_overlayCancelFadeElapsed >= _overlayCancelFadeDuration)
            {
                ClearOverlay();
            }
            else
            {
                float t = Math.Clamp(_overlayCancelFadeElapsed / _overlayCancelFadeDuration, 0.0f, 1.0f);
                _overlayWeight = _overlayCancelStartWeight * (1.0f - t);
            }
            return;
        }
        float next = _overlayTime + dt;
        if (_overlayDuration <= 1e-6f || next >= _overlayDuration)
        {
            string slotName = _doc.OverlaySlot?.Name ?? "UpperBody";
            _overlayLastReason = "Completed";
            _pendingOverlayEnded.Add(new AnimSimOverlayEnded(tick, slotName, _overlayClipName, _overlaySerial, _overlayLastReason));
            ClearOverlay();
            return;
        }
        _overlayTime = next;
        float w = 1.0f;
        if (_overlayBlendIn > 1e-5f && next < _overlayBlendIn)
            w = Math.Clamp(next / _overlayBlendIn, 0.0f, 1.0f);
        float remaining = _overlayDuration - next;
        if (_overlayBlendOut > 1e-5f && remaining < _overlayBlendOut)
            w = MathF.Min(w, Math.Clamp(remaining / _overlayBlendOut, 0.0f, 1.0f));
        _overlayWeight = w;
    }

    private void AdvanceClock(float dt, List<AnimSimFiredEvent> fired)
    {
        if (!_playing || dt <= 0.0f) return;
        CompiledStateDef state = _compiled.States[_currentState];
        if (IsBlend1D(state))
        {
            AdvanceBlend1DClock(state, dt, fired);
            return;
        }

        float dur = _clipDurations[_currentState];
        _effectiveDuration = dur;
        if (dur <= 0.0f || state.Speed <= 0.0f) return;

        float prevTime = _stateTime;
        float prevNorm = Math.Clamp(prevTime / dur, 0.0f, 1.0f);
        float nextTime = prevTime + dt * state.Speed;

        if (state.Loop)
        {
            if (nextTime < dur)
            {
                _stateTime = nextTime;
                EmitStateEventsInRange(_currentState, prevNorm, Math.Clamp(nextTime / dur, 0.0f, 1.0f), includeMin: false, fired);
            }
            else
            {
                int wraps = Math.Max(1, (int)Math.Floor((double)nextTime / dur));
                double wrapped = nextTime - wraps * (double)dur;
                if (wrapped < 0.0) wrapped = 0.0;
                if (wrapped >= dur) { wrapped = 0.0; wraps++; }

                EmitStateEventsInRange(_currentState, prevNorm, 1.0f, includeMin: false, fired);
                int fullCycles = Math.Min(wraps - 1, 1024);
                for (int k = 0; k < fullCycles; ++k)
                    EmitStateEventsInRange(_currentState, 0.0f, 1.0f, includeMin: true, fired);

                _completedLoops += wraps;
                _stateTime = (float)wrapped;
                EmitStateEventsInRange(_currentState, 0.0f, Math.Clamp(_stateTime / dur, 0.0f, 1.0f), includeMin: true, fired);
            }
        }
        else if (nextTime >= dur)
        {
            _stateTime = dur;
            _playing = false;
            EmitStateEventsInRange(_currentState, prevNorm, 1.0f, includeMin: false, fired);
        }
        else
        {
            _stateTime = nextTime;
            EmitStateEventsInRange(_currentState, prevNorm, Math.Clamp(nextTime / dur, 0.0f, 1.0f), includeMin: false, fired);
        }
    }

    private void AdvanceBlend1DClock(CompiledStateDef state, float dt, List<AnimSimFiredEvent> fired)
    {
        float effDur = ComputeEffectiveDuration(_currentState);
        _effectiveDuration = effDur;
        if (effDur <= 1e-6f || state.Speed <= 0.0f) return;

        float prevPhase = _sharedPhase;
        float nextPhase = prevPhase + (dt * state.Speed) / effDur;
        if (state.Loop)
        {
            if (nextPhase < 1.0f)
            {
                _sharedPhase = nextPhase;
                _stateTime = _sharedPhase * effDur;
                EmitStateEventsInRange(_currentState, prevPhase, nextPhase, includeMin: false, fired);
            }
            else
            {
                int wraps = Math.Max(1, (int)Math.Floor((double)nextPhase));
                double wrapped = nextPhase - wraps;
                if (wrapped < 0.0) wrapped = 0.0;
                if (wrapped >= 1.0) { wrapped = 0.0; wraps++; }

                EmitStateEventsInRange(_currentState, prevPhase, 1.0f, includeMin: false, fired);
                int fullCycles = Math.Min(wraps - 1, 1024);
                for (int k = 0; k < fullCycles; ++k)
                    EmitStateEventsInRange(_currentState, 0.0f, 1.0f, includeMin: true, fired);

                _completedLoops += wraps;
                _sharedPhase = (float)wrapped;
                _stateTime = _sharedPhase * effDur;
                EmitStateEventsInRange(_currentState, 0.0f, _sharedPhase, includeMin: true, fired);
            }
        }
        else if (nextPhase >= 1.0f)
        {
            _sharedPhase = 1.0f;
            _stateTime = effDur;
            _playing = false;
            EmitStateEventsInRange(_currentState, prevPhase, 1.0f, includeMin: false, fired);
        }
        else
        {
            _sharedPhase = nextPhase;
            _stateTime = _sharedPhase * effDur;
            EmitStateEventsInRange(_currentState, prevPhase, nextPhase, includeMin: false, fired);
        }
    }

    private float ComputeEffectiveDuration(int stateIdx)
    {
        CompiledStateDef st = _compiled.States[stateIdx];
        if (!IsBlend1D(st) || st.BlendChildren.Count == 0) return _clipDurations[stateIdx];
        float pv = st.BlendParamIndex >= 0 && st.BlendParamIndex < _floats.Length ? _floats[st.BlendParamIndex] : 0.0f;
        int active = EvaluateBlend1D(st.BlendChildren, pv, out int i0, out float w0, out int i1, out float w1);
        float d0 = _childDurations[stateIdx][i0] / st.BlendChildren[i0].TimeScale;
        if (active == 1) return d0 > 1e-6f ? d0 : 1.0f;
        float d1 = _childDurations[stateIdx][i1] / st.BlendChildren[i1].TimeScale;
        float eff = w0 * d0 + w1 * d1;
        return eff > 1e-6f ? eff : 1.0f;
    }

    private void EmitStateEventsInRange(int stateIdx, float min, float max, bool includeMin, List<AnimSimFiredEvent> fired)
    {
        CompiledStateDef st = _compiled.States[stateIdx];
        IReadOnlyList<CompiledEventDef> sourceEvents = st.Events;
        if (IsBlend1D(st) && string.Equals(st.EventSourceMode, "dominantChildOnly", StringComparison.OrdinalIgnoreCase) && st.BlendChildren.Count > 0)
        {
            float pv = st.BlendParamIndex >= 0 && st.BlendParamIndex < _floats.Length ? _floats[st.BlendParamIndex] : 0.0f;
            int active = EvaluateBlend1D(st.BlendChildren, pv, out int i0, out float w0, out int i1, out float w1);
            int dom = (active == 1 || w0 >= w1) ? i0 : i1;
            sourceEvents = st.BlendChildren[dom].Events;
        }
        if (sourceEvents.Count == 0) return;

        var ordered = sourceEvents
            .Select(static (e, i) => (Event: e, Index: i))
            .OrderBy(static x => x.Event.NormalizedTime)
            .ThenBy(static x => x.Index);
        foreach (var (ev, _) in ordered)
        {
            bool afterMin = includeMin ? ev.NormalizedTime >= min : ev.NormalizedTime > min;
            if (afterMin && ev.NormalizedTime <= max)
                fired.Add(new AnimSimFiredEvent(st.Id, ev.EventId, ev.Payload, ev.NormalizedTime));
        }
    }

    private IReadOnlyList<AnimSimBlendWeight> ComputeBlendWeights()
    {
        CompiledStateDef st = _compiled.States[_currentState];
        if (!IsBlend1D(st) || st.BlendChildren.Count == 0)
        {
            return new[] { new AnimSimBlendWeight(st.ClipId, st.ClipName, 0.0f, 1.0f, _stateTime) };
        }
        float pv = st.BlendParamIndex >= 0 && st.BlendParamIndex < _floats.Length ? _floats[st.BlendParamIndex] : 0.0f;
        int active = EvaluateBlend1D(st.BlendChildren, pv, out int i0, out float w0, out int i1, out float w1);
        var list = new List<AnimSimBlendWeight>(st.BlendChildren.Count);
        for (int c = 0; c < st.BlendChildren.Count; ++c)
        {
            CompiledBlend1DChildDef ch = st.BlendChildren[c];
            float w = (c == i0) ? w0 : ((active == 2 && c == i1) ? w1 : 0.0f);
            float dur = _childDurations[_currentState][c];
            float phase = st.Loop ? Wrap01(_sharedPhase + ch.PhaseOffset) : Math.Clamp(_sharedPhase + ch.PhaseOffset, 0.0f, 1.0f);
            float sampleT = st.SyncNormalizedPhase
                ? phase * dur
                : (st.Loop ? _stateTime * ch.TimeScale : Math.Clamp(_stateTime * ch.TimeScale, 0.0f, dur));
            list.Add(new AnimSimBlendWeight(ch.ClipId, ch.ClipName, ch.Threshold, w, sampleT));
        }
        return list;
    }

    private (bool Met, string ActualSummary) EvaluateConditions(AnimTransitionDoc t)
    {
        if (t.Conditions.Count == 0) return (true, "unconditional");
        bool allMet = true;
        var parts = new List<string>(t.Conditions.Count);
        foreach (AnimConditionDoc c in t.Conditions)
        {
            int idx = _paramIndexByName[c.ParamId];
            AnimParameterDoc p = _doc.Parameters[idx];
            bool ok = p.Kind switch
            {
                AnimParamKind.Bool => c.Op == AnimConditionOp.IsTrue ? _bools[idx] : !_bools[idx],
                AnimParamKind.Trigger => _triggers[idx],
                AnimParamKind.Int => c.Op switch
                {
                    AnimConditionOp.Equals => _ints[idx] == c.ThresholdInt,
                    AnimConditionOp.NotEquals => _ints[idx] != c.ThresholdInt,
                    AnimConditionOp.Greater => _ints[idx] > c.ThresholdInt,
                    AnimConditionOp.Less => _ints[idx] < c.ThresholdInt,
                    AnimConditionOp.GreaterOrEqual => _ints[idx] >= c.ThresholdInt,
                    AnimConditionOp.LessOrEqual => _ints[idx] <= c.ThresholdInt,
                    _ => false,
                },
                AnimParamKind.Float => c.Op switch
                {
                    AnimConditionOp.Greater => _floats[idx] > c.ThresholdFloat,
                    AnimConditionOp.Less => _floats[idx] < c.ThresholdFloat,
                    AnimConditionOp.GreaterOrEqual => _floats[idx] >= c.ThresholdFloat,
                    AnimConditionOp.LessOrEqual => _floats[idx] <= c.ThresholdFloat,
                    _ => false,
                },
                _ => false,
            };
            if (!ok) allMet = false;
            string actual = p.Kind switch
            {
                AnimParamKind.Bool => _bools[idx] ? "true" : "false",
                AnimParamKind.Trigger => _triggers[idx] ? "set" : "unset",
                AnimParamKind.Int => _ints[idx].ToString(CultureInfo.InvariantCulture),
                AnimParamKind.Float => _floats[idx].ToString("0.###", CultureInfo.InvariantCulture),
                _ => "?",
            };
            parts.Add($"{p.Name}={actual}({(ok ? "ok" : "fail")})");
        }
        return (allMet, string.Join(", ", parts));
    }

    private void ConsumeTriggers(AnimTransitionDoc winner)
    {
        foreach (AnimConditionDoc c in winner.Conditions)
        {
            if (c.Op != AnimConditionOp.Triggered) continue;
            if (_paramIndexByName.TryGetValue(c.ParamId, out int idx) && _doc.Parameters[idx].Kind == AnimParamKind.Trigger)
                _triggers[idx] = false;
        }
    }

    private AnimSimTickSnapshot BuildSnapshot(
        ulong tick, string fromStateId, string? transitionTakenId, float blendUsed,
        List<AnimSimEdgeEval> evals, List<AnimSimFiredEvent> fired)
    {
        CompiledStateDef st = _compiled.States[_currentState];
        float dur = IsBlend1D(st) ? _effectiveDuration : _clipDurations[_currentState];
        float norm = IsBlend1D(st) ? _sharedPhase : (dur > 0.0f ? Math.Clamp(_stateTime / dur, 0.0f, 1.0f) : 0.0f);
        IReadOnlyList<AnimSimOverlayEnded>? ended = null;
        if (_pendingOverlayEnded.Count > 0)
        {
            ended = _pendingOverlayEnded.ToArray();
            _pendingOverlayEnded.Clear();
        }
        AnimSimOverlaySlotStatus? overlaySnap = (_doc.OverlaySlot is not null || _overlayActive || ended is not null) ? OverlayStatus : null;
        return new AnimSimTickSnapshot(
            tick, fromStateId, ActiveStateId, ActiveStateName, norm, _stateTime,
            _completedLoops, dur, transitionTakenId, blendUsed, evals, fired, ComputeBlendWeights(), overlaySnap, ended);
    }

    private static bool IsBlend1D(CompiledStateDef s) =>
        string.Equals(s.MotionKind, "blend1D", StringComparison.OrdinalIgnoreCase);

    private static float Wrap01(float p)
    {
        if (!float.IsFinite(p)) return 0.0f;
        float w = p % 1.0f;
        return w < 0.0f ? w + 1.0f : w;
    }

    private static Dictionary<string, float> BuildLibraryDurationLookup(IReadOnlyList<AnimationLibraryDocument>? libraries)
    {
        var map = new Dictionary<string, float>(StringComparer.Ordinal);
        if (libraries is null) return map;
        foreach (AnimationLibraryDocument lib in libraries)
        {
            foreach (AnimationLibraryClipDoc c in lib.Clips)
            {
                if (c.DurationSeconds <= 0.0f) continue;
                if (!string.IsNullOrEmpty(c.ClipId)) map.TryAdd(c.ClipId, c.DurationSeconds);
                if (!string.IsNullOrEmpty(c.Name)) map.TryAdd(c.Name, c.DurationSeconds);
            }
        }
        return map;
    }

    private static float ResolveDuration(
        string clipId, string clipName,
        IReadOnlyDictionary<string, float>? explicitDurations,
        Dictionary<string, float> libDurations)
    {
        if (explicitDurations is not null)
        {
            if (!string.IsNullOrEmpty(clipId) && explicitDurations.TryGetValue(clipId, out float d1) && d1 > 0.0f) return d1;
            if (!string.IsNullOrEmpty(clipName) && explicitDurations.TryGetValue(clipName, out float d2) && d2 > 0.0f) return d2;
        }
        if (!string.IsNullOrEmpty(clipId) && libDurations.TryGetValue(clipId, out float d3) && d3 > 0.0f) return d3;
        if (!string.IsNullOrEmpty(clipName) && libDurations.TryGetValue(clipName, out float d4) && d4 > 0.0f) return d4;
        return 1.0f;
    }
}

public static class AnimationControllerSimulator
{
    public static AnimSimResult Simulate(
        AnimationControllerDocument controller,
        AnimationInputScript script,
        IReadOnlyDictionary<string, float>? clipDurations = null,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        AnimatorOverrideMapDocument? overrideMap = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null,
        AnimatorBindingDocument? binding = null)
    {
        var diags = new List<AnimDiagnostic>(script.Validate());
        AnimationCompileResult compiled = AnimationControllerCompiler.Compile(controller, libraries, overrideMap, clipMetadata);
        diags.AddRange(compiled.Errors);
        if (diags.Count > 0 || compiled.Compiled is null)
            return new AnimSimResult { Diagnostics = diags };

        var sim = new AnimationControllerSimInstance(controller, compiled.Compiled, clipDurations, libraries);
        sim.ApplyBindingDefaults(binding);
        foreach ((string k, bool v) in script.InitialBools) sim.SetBool(k, v);
        foreach ((string k, int v) in script.InitialInts) sim.SetInt(k, v);
        foreach ((string k, float v) in script.InitialFloats) sim.SetFloat(k, v);

        var snapshots = new List<AnimSimTickSnapshot>((int)Math.Min(script.TickCount, 100_000UL));
        int evIdx = 0;
        for (ulong tick = 0; tick < script.TickCount; ++tick)
        {
            while (evIdx < script.Events.Count && script.Events[evIdx].Tick == tick)
            {
                AnimInputEvent ev = script.Events[evIdx++];
                switch (ev.Action)
                {
                    case AnimInputActionKind.SetBool: sim.SetBool(ev.TargetName, ev.BoolValue); break;
                    case AnimInputActionKind.SetInt: sim.SetInt(ev.TargetName, ev.IntValue); break;
                    case AnimInputActionKind.SetFloat: sim.SetFloat(ev.TargetName, ev.FloatValue); break;
                    case AnimInputActionKind.SetTrigger: sim.SetTrigger(ev.TargetName); break;
                    case AnimInputActionKind.ResetTrigger: sim.ResetTrigger(ev.TargetName); break;
                    case AnimInputActionKind.ForceState: sim.ForceState(ev.TargetName); break;
                    case AnimInputActionKind.PlaySlot: sim.TryPlayOverlaySlot(ev.TargetName, ev.BlendInSeconds, ev.BlendOutSeconds, ev.Priority, out _, out _); break;
                    case AnimInputActionKind.CancelSlot: sim.CancelOverlaySlot(ev.BlendOutSeconds >= 0.0f ? ev.BlendOutSeconds : 0.0f); break;
                    case AnimInputActionKind.SetActive:
                    default:
                        diags.Add(new AnimDiagnostic(
                            AnimErrorCode.ValidationFailed,
                            controller.DocumentId,
                            "script.action",
                            Tick: tick,
                            Actual: ev.Action.ToString(),
                            Suggestion: "Remove unsupported action from controller verification script or use a supported AnimInputActionKind.",
                            Message: $"Unsupported input script action '{ev.Action}' at tick {tick} in controller simulation."));
                        return new AnimSimResult { Ticks = snapshots, Diagnostics = diags };
                }
            }
            snapshots.Add(sim.Step(script.FixedDeltaSeconds));
        }

        return new AnimSimResult { Ticks = snapshots, Diagnostics = diags };
    }

    // Deterministic A/B speed-curve comparison reporting state, weight, phase, and duplicate-event diffs by tick (Spec 0279 A4 R3).
    public static AnimSimCompareReport Compare(
        AnimationControllerDocument docA,
        AnimationControllerDocument docB,
        AnimationInputScript script,
        IReadOnlyDictionary<string, float>? clipDurations = null,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null)
    {
        AnimSimResult resA = Simulate(docA, script, clipDurations, libraries, null, clipMetadata);
        AnimSimResult resB = Simulate(docB, script, clipDurations, libraries, null, clipMetadata);
        var diags = new List<AnimDiagnostic>();
        diags.AddRange(resA.Diagnostics);
        diags.AddRange(resB.Diagnostics);
        if (diags.Count > 0) return new AnimSimCompareReport { Diagnostics = diags };

        int n = Math.Min(resA.Ticks.Count, resB.Ticks.Count);
        int stateDiffs = 0;
        float maxWeightDelta = 0.0f;
        float maxPhaseDelta = 0.0f;
        float maxOverlayWeightDelta = 0.0f;
        int overlayInterruptDiffs = 0;
        int totalEventsA = 0;
        int totalEventsB = 0;
        var firstEntryA = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var firstEntryB = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var dupA = new List<ulong>();
        var dupB = new List<ulong>();
        var tickDiffs = new List<AnimSimTickDiff>();

        for (int i = 0; i < n; ++i)
        {
            AnimSimTickSnapshot a = resA.Ticks[i];
            AnimSimTickSnapshot b = resB.Ticks[i];
            if (!string.IsNullOrEmpty(a.ActiveStateName)) firstEntryA.TryAdd(a.ActiveStateName, a.Tick);
            if (!string.IsNullOrEmpty(b.ActiveStateName)) firstEntryB.TryAdd(b.ActiveStateName, b.Tick);
            totalEventsA += a.FiredEvents.Count;
            totalEventsB += b.FiredEvents.Count;
            if (HasDuplicateEvent(a.FiredEvents)) dupA.Add(a.Tick);
            if (HasDuplicateEvent(b.FiredEvents)) dupB.Add(b.Tick);

            float phaseDelta = MathF.Abs(a.NormalizedTime - b.NormalizedTime);
            float wDelta = ComputeWeightDelta(a.BlendWeights, b.BlendWeights);
            float ovWDelta = MathF.Abs((a.OverlaySlot?.Weight ?? 0.0f) - (b.OverlaySlot?.Weight ?? 0.0f));
            if (phaseDelta > maxPhaseDelta) maxPhaseDelta = phaseDelta;
            if (wDelta > maxWeightDelta) maxWeightDelta = wDelta;
            if (ovWDelta > maxOverlayWeightDelta) maxOverlayWeightDelta = ovWDelta;

            string ovEndA = FormatOverlayEnded(a.OverlayEndedEvents);
            string ovEndB = FormatOverlayEnded(b.OverlayEndedEvents);
            bool ovEndChanged = !string.Equals(ovEndA, ovEndB, StringComparison.Ordinal);
            if (ovEndChanged) overlayInterruptDiffs++;

            bool stateChanged = !string.Equals(a.ActiveStateId, b.ActiveStateId, StringComparison.Ordinal);
            if (stateChanged) stateDiffs++;

            bool evChanged = a.FiredEvents.Count != b.FiredEvents.Count;
            if (stateChanged || wDelta > 1e-4f || phaseDelta > 1e-4f || ovWDelta > 1e-4f || ovEndChanged || evChanged)
            {
                tickDiffs.Add(new AnimSimTickDiff(
                    a.Tick, a.ActiveStateName, b.ActiveStateName, a.NormalizedTime, b.NormalizedTime,
                    MathF.Max(wDelta, ovWDelta), a.FiredEvents.Count, b.FiredEvents.Count,
                    FormatWeights(a.BlendWeights), FormatWeights(b.BlendWeights)));
            }
        }

        var entryDiffs = new List<AnimStateFirstEntryDiff>();
        foreach (string stateName in firstEntryA.Keys.Union(firstEntryB.Keys, StringComparer.Ordinal).OrderBy(static s => s, StringComparer.Ordinal))
        {
            ulong? ta = firstEntryA.TryGetValue(stateName, out ulong va) ? va : null;
            ulong? tb = firstEntryB.TryGetValue(stateName, out ulong vb) ? vb : null;
            long? delta = ta.HasValue && tb.HasValue ? (long)tb.Value - (long)ta.Value : null;
            entryDiffs.Add(new AnimStateFirstEntryDiff(stateName, ta, tb, delta));
        }

        return new AnimSimCompareReport
        {
            TotalTicks = n,
            DifferingStateTicks = stateDiffs,
            MaxWeightDelta = maxWeightDelta,
            MaxPhaseDelta = maxPhaseDelta,
            OverlayWeightMaxDelta = maxOverlayWeightDelta,
            OverlayInterruptionDiffCount = overlayInterruptDiffs,
            TotalEventsA = totalEventsA,
            TotalEventsB = totalEventsB,
            DuplicateEventTicksA = dupA,
            DuplicateEventTicksB = dupB,
            StateFirstEntryDiffs = entryDiffs,
            TickDiffs = tickDiffs,
        };
    }

    // Spec 0282 A5 Co-authoring: deterministic audit of out-of-mask local TRS delta, pre-IBM FK socket trajectory, and slot interruption reasons.
    public static AnimSimLayerAuditReport AuditLayerAndSockets(
        AnimationControllerDocument doc,
        AnimationInputScript script,
        SkeletonDescriptorDoc? skeleton = null,
        IReadOnlyDictionary<string, float>? clipDurations = null,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        AnimatorOverrideMapDocument? overrideMap = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null,
        AnimatorBindingDocument? binding = null,
        IAnimPoseEvaluator? poseEvaluator = null,
        float[]? entityWorldMatrixColMajor = null)
    {
        AnimationCompileResult comp = AnimationControllerCompiler.Compile(doc, libraries, overrideMap, clipMetadata);
        AnimSimResult sim = Simulate(doc, script, clipDurations, libraries, overrideMap, clipMetadata, binding);
        if (!sim.Ok || comp.Compiled is null)
            return new AnimSimLayerAuditReport { Diagnostics = sim.Diagnostics.Count > 0 ? sim.Diagnostics : comp.Errors };

        var diags = new List<AnimDiagnostic>();
        string targetSig = !string.IsNullOrEmpty(binding?.SkeletonSignature) ? binding!.SkeletonSignature : doc.SkeletonSignature;
        skeleton ??= AnimationControllerCompiler.FindMatchingSkeleton(targetSig, libraries);
        if ((doc.BoneMasks.Count > 0 || doc.Sockets.Count > 0) && (skeleton is null || skeleton.Bones.Count == 0))
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, doc.DocumentId, "skeletonSignature",
                Expected: targetSig,
                Message: $"No skeleton matching '{targetSig}' available to audit masks/sockets for '{doc.DocumentId}'."));
        }

        int inMask = 0, outMask = 0;
        float[]? maskWeights = null;
        if (skeleton is { Bones.Count: > 0 } && doc.BoneMasks.Count > 0)
        {
            AnimBoneMaskDoc mask = doc.BoneMasks.Find(m => string.Equals(m.Id, doc.OverlaySlot?.MaskId, StringComparison.Ordinal)) ?? doc.BoneMasks[0];
            maskWeights = AnimationControllerCompiler.ResolveBoneMaskWeights(skeleton, mask);
            foreach (float w in maskWeights)
            {
                if (w > 1e-6f) inMask++;
                else outMask++;
            }
        }

        var stateById = new Dictionary<string, CompiledStateDef>(comp.Compiled.States.Count, StringComparer.Ordinal);
        foreach (CompiledStateDef cs in comp.Compiled.States) stateById[cs.Id] = cs;
        float[] entityWorld = entityWorldMatrixColMajor is { Length: 16 } ? entityWorldMatrixColMajor : AnimPoseMath.IdentityMat4();
        float[][]? bindGlobals = (poseEvaluator is null && skeleton is { Bones.Count: > 0 } && doc.Sockets.Count > 0)
            ? AnimPoseMath.ComputeBindBoneGlobalMatrices(skeleton)
            : null;

        var allEnded = new List<AnimSimOverlayEnded>();
        var socketSamples = new List<AnimSimSocketSample>();
        int completed = 0, interrupted = 0, measuredTicks = 0;
        float maxDelta = 0.0f;
        string? worstBone = null;
        ulong? worstTick = null;
        string? unmeasuredReason = poseEvaluator is null ? "No pose evaluator / clip track data supplied." : null;

        foreach (AnimSimTickSnapshot snap in sim.Ticks)
        {
            if (snap.OverlayEndedEvents is not null)
            {
                foreach (AnimSimOverlayEnded e in snap.OverlayEndedEvents)
                {
                    allEnded.Add(e);
                    if (string.Equals(e.Reason, "Completed", StringComparison.Ordinal)) completed++;
                    else interrupted++;
                }
            }

            if (poseEvaluator is not null && skeleton is { Bones.Count: > 0 })
            {
                bool baseLoop = stateById.TryGetValue(snap.ActiveStateId, out CompiledStateDef? activeCs) && activeCs.Loop;
                var baseSamples = new List<AnimPoseEvalSample>();
                if (snap.BlendWeights is { Count: > 0 } && activeCs is not null)
                {
                    foreach (AnimSimBlendWeight bw in snap.BlendWeights)
                    {
                        if (bw.Weight > 1e-6f)
                        {
                            string sg = activeCs.BlendChildren.Find(c =>
                                (!string.IsNullOrEmpty(bw.ClipId) && string.Equals(c.ClipId, bw.ClipId, StringComparison.Ordinal)) ||
                                string.Equals(c.ClipName, bw.ClipName, StringComparison.Ordinal))?.SourceGuid ?? string.Empty;
                            baseSamples.Add(new AnimPoseEvalSample(bw.ClipId, bw.ClipName, bw.SampleTimeSeconds, bw.Weight, baseLoop, sg));
                        }
                    }
                }
                else if (activeCs is not null)
                {
                    baseSamples.Add(new AnimPoseEvalSample(activeCs.ClipId, activeCs.ClipName, snap.StateTimeSeconds, 1.0f, baseLoop, activeCs.SourceGuid));
                }

                AnimPoseEvalSample? ovSample = null;
                float ovWeight = 0.0f;
                if (snap.OverlaySlot is { Weight: > 1e-6f } ov && !string.IsNullOrEmpty(ov.ClipName))
                {
                    ovSample = new AnimPoseEvalSample(ov.ClipName, ov.ClipName, ov.TimeSeconds, 1.0f, Looping: false);
                    ovWeight = ov.Weight;
                }

                if (poseEvaluator.TryEvaluateTick(skeleton, baseSamples, ovSample, maskWeights, ovWeight,
                        out AnimEvaluatedPose basePose, out AnimEvaluatedPose finalPose, out string? failReason))
                {
                    measuredTicks++;
                    if (maskWeights is not null)
                    {
                        float d = AnimPoseMath.ComputeOutOfMaskLocalTrsMaxDelta(
                            basePose.LocalPoses, finalPose.LocalPoses, maskWeights, skeleton, out string boneName);
                        if (d > maxDelta)
                        {
                            maxDelta = d;
                            worstBone = boneName;
                            worstTick = snap.Tick;
                        }
                    }

                    foreach (AnimBoneSocketDoc sock in doc.Sockets)
                    {
                        int bIdx = skeleton.Bones.FindIndex(b => string.Equals(b.Name, sock.BoneName, StringComparison.Ordinal));
                        if (bIdx < 0) continue;
                        AnimJointTrs localOff = AnimJointTrs.FromArrays(sock.LocalPosition, sock.LocalRotationXyzw, sock.LocalScale);
                        float[] worldMat = AnimPoseMath.EvaluateSocketWorldMatrix(entityWorld, finalPose.GlobalMatrices, bIdx, localOff);
                        socketSamples.Add(new AnimSimSocketSample(
                            snap.Tick, sock.Name, sock.BoneName,
                            new[] { worldMat[12], worldMat[13], worldMat[14] },
                            AnimPoseMath.ExtractRotationQuat(worldMat),
                            AnimPoseAuditStatus.Measured));
                    }
                }
                else
                {
                    unmeasuredReason ??= failReason ?? $"Pose evaluation failed on tick {snap.Tick}.";
                }
            }
            else if (skeleton is { Bones.Count: > 0 } && bindGlobals is not null && doc.Sockets.Count > 0)
            {
                foreach (AnimBoneSocketDoc sock in doc.Sockets)
                {
                    int bIdx = skeleton.Bones.FindIndex(b => string.Equals(b.Name, sock.BoneName, StringComparison.Ordinal));
                    if (bIdx < 0) continue;
                    AnimJointTrs localOff = AnimJointTrs.FromArrays(sock.LocalPosition, sock.LocalRotationXyzw, sock.LocalScale);
                    float[] worldMat = AnimPoseMath.EvaluateSocketWorldMatrix(entityWorld, bindGlobals, bIdx, localOff);
                    socketSamples.Add(new AnimSimSocketSample(
                        snap.Tick, sock.Name, sock.BoneName,
                        new[] { worldMat[12], worldMat[13], worldMat[14] },
                        AnimPoseMath.ExtractRotationQuat(worldMat),
                        AnimPoseAuditStatus.NotMeasured));
                }
            }
        }

        bool measured = poseEvaluator is not null && sim.Ticks.Count > 0 && measuredTicks == sim.Ticks.Count && unmeasuredReason is null;
        return new AnimSimLayerAuditReport
        {
            TotalTicks = sim.Ticks.Count,
            InMaskBoneCount = inMask,
            OutOfMaskBoneCount = outMask,
            PoseAuditStatus = measured ? AnimPoseAuditStatus.Measured : AnimPoseAuditStatus.NotMeasured,
            MeasuredTickCount = measuredTicks,
            OutOfMaskMaxDelta = measured ? maxDelta : null,
            WorstOutOfMaskBone = measured && maxDelta > 0.0f ? worstBone : null,
            WorstOutOfMaskTick = measured && maxDelta > 0.0f ? worstTick : null,
            UnmeasuredReason = measured ? null : unmeasuredReason,
            OverlayCompletedCount = completed,
            OverlayInterruptedCount = interrupted,
            OverlayEndedEvents = allEnded,
            SocketSamples = socketSamples,
            Diagnostics = diags,
        };
    }

    public static float[][] ComputeBindBoneGlobalPositions(SkeletonDescriptorDoc skeleton)
    {
        float[][] globals = AnimPoseMath.ComputeBindBoneGlobalMatrices(skeleton);
        var pos = new float[globals.Length][];
        for (int i = 0; i < globals.Length; ++i)
            pos[i] = new[] { globals[i][12], globals[i][13], globals[i][14] };
        return pos;
    }

    private static string FormatOverlayEnded(IReadOnlyList<AnimSimOverlayEnded>? events) =>
        events is null || events.Count == 0
            ? string.Empty
            : string.Join(";", events.Select(static e => $"{e.SlotName}:{e.ClipName}:{e.Reason}"));

    private static bool HasDuplicateEvent(IReadOnlyList<AnimSimFiredEvent> events)
    {
        if (events.Count < 2) return false;
        var seen = new HashSet<int>();
        foreach (AnimSimFiredEvent e in events)
            if (!seen.Add(e.EventId)) return true;
        return false;
    }

    private static float ComputeWeightDelta(IReadOnlyList<AnimSimBlendWeight>? a, IReadOnlyList<AnimSimBlendWeight>? b)
    {
        var mapA = new Dictionary<string, float>(StringComparer.Ordinal);
        if (a is not null) foreach (AnimSimBlendWeight x in a) mapA[x.ClipName] = mapA.GetValueOrDefault(x.ClipName) + x.Weight;
        var mapB = new Dictionary<string, float>(StringComparer.Ordinal);
        if (b is not null) foreach (AnimSimBlendWeight x in b) mapB[x.ClipName] = mapB.GetValueOrDefault(x.ClipName) + x.Weight;
        float maxD = 0.0f;
        foreach (string k in mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal))
        {
            mapA.TryGetValue(k, out float wa);
            mapB.TryGetValue(k, out float wb);
            float d = MathF.Abs(wa - wb);
            if (d > maxD) maxD = d;
        }
        return maxD;
    }

    private static string FormatWeights(IReadOnlyList<AnimSimBlendWeight>? weights)
    {
        if (weights is null || weights.Count == 0) return string.Empty;
        return string.Join(", ", weights.Where(static w => w.Weight > 1e-4f)
            .Select(static w => $"{w.ClipName}:{w.Weight.ToString("0.###", CultureInfo.InvariantCulture)}"));
    }
}
