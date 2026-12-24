using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum AnimationParamKind : byte
{
    Bool = 0,
    Int = 1,
    Float = 2,
    Trigger = 3,
}

public readonly record struct AnimationParamId(int Index, AnimationParamKind Kind);

public readonly record struct AnimationStateId(int Index);

public enum AnimationConditionOp : byte
{
    IsTrue = 0,
    IsFalse = 1,
    Equals = 2,
    NotEquals = 3,
    Greater = 4,
    Less = 5,
    GreaterOrEqual = 6,
    LessOrEqual = 7,
    Triggered = 8,
}

public readonly record struct AnimationCondition(
    AnimationParamId Param,
    AnimationConditionOp Op,
    float ThresholdFloat = 0.0f,
    int ThresholdInt = 0)
{
    public static AnimationCondition IsTrue(AnimationParamId p) => new(p, AnimationConditionOp.IsTrue);
    public static AnimationCondition IsFalse(AnimationParamId p) => new(p, AnimationConditionOp.IsFalse);
    public static AnimationCondition Triggered(AnimationParamId p) => new(p, AnimationConditionOp.Triggered);
    public static AnimationCondition EqualsInt(AnimationParamId p, int v) => new(p, AnimationConditionOp.Equals, 0.0f, v);
    public static AnimationCondition NotEqualsInt(AnimationParamId p, int v) => new(p, AnimationConditionOp.NotEquals, 0.0f, v);
    public static AnimationCondition Greater(AnimationParamId p, float v) => new(p, AnimationConditionOp.Greater, v, 0);
    public static AnimationCondition Less(AnimationParamId p, float v) => new(p, AnimationConditionOp.Less, v, 0);
    public static AnimationCondition GreaterOrEqual(AnimationParamId p, float v) => new(p, AnimationConditionOp.GreaterOrEqual, v, 0);
    public static AnimationCondition LessOrEqual(AnimationParamId p, float v) => new(p, AnimationConditionOp.LessOrEqual, v, 0);
}

public readonly record struct AnimationTimelineEventDef(float NormalizedTime, int EventId, int Payload = 0);

public enum AnimationMotionKind : byte
{
    SingleClip = 0,
    Blend1D = 1,
}

public enum AnimationEventSourceMode : byte
{
    SharedPhaseTrack = 0,
    DominantChildOnly = 1,
}

public sealed record AnimationBlend1DChild(
    string ClipName,
    float Threshold,
    float TimeScale = 1.0f,
    float PhaseOffset = 0.0f,
    IReadOnlyList<AnimationTimelineEventDef>? Events = null,
    string ClipId = "",
    string SourceGuid = "");

public sealed record AnimationBlend1DDef(
    AnimationParamId Parameter,
    IReadOnlyList<AnimationBlend1DChild> Children,
    bool SyncNormalizedPhase = true,
    AnimationEventSourceMode EventSource = AnimationEventSourceMode.SharedPhaseTrack);

public static class AnimationBlend1DMath
{
    public static int Evaluate(
        IReadOnlyList<AnimationBlend1DChild> sortedChildren,
        float paramValue,
        out int index0, out float weight0,
        out int index1, out float weight1)
    {
        int n = sortedChildren.Count;
        index1 = 0;
        weight1 = 0.0f;
        if (n <= 1 || !float.IsFinite(paramValue) || paramValue <= sortedChildren[0].Threshold)
        {
            index0 = 0;
            weight0 = 1.0f;
            return 1;
        }
        if (paramValue >= sortedChildren[n - 1].Threshold)
        {
            index0 = n - 1;
            weight0 = 1.0f;
            return 1;
        }
        for (int i = 0; i < n - 1; ++i)
        {
            float t0 = sortedChildren[i].Threshold;
            float t1 = sortedChildren[i + 1].Threshold;
            if (paramValue <= t1)
            {
                float span = t1 - t0;
                float alpha = span > 1e-6f ? Math.Clamp((paramValue - t0) / span, 0.0f, 1.0f) : 0.0f;
                if (alpha <= 1e-6f) { index0 = i; weight0 = 1.0f; return 1; }
                if (alpha >= 1.0f - 1e-6f) { index0 = i + 1; weight0 = 1.0f; return 1; }
                index0 = i;
                weight0 = 1.0f - alpha;
                index1 = i + 1;
                weight1 = alpha;
                return 2;
            }
        }
        index0 = n - 1;
        weight0 = 1.0f;
        return 1;
    }

    public static float Wrap01(float phase)
    {
        if (!float.IsFinite(phase)) return 0.0f;
        float w = phase % 1.0f;
        return w < 0.0f ? w + 1.0f : w;
    }
}

public sealed record AnimationStateDef(
    int Index,
    string Name,
    string ClipName,
    bool Loop,
    float Speed,
    IReadOnlyList<AnimationTimelineEventDef> Events,
    AnimationMotionKind MotionKind = AnimationMotionKind.SingleClip,
    AnimationBlend1DDef? Blend1D = null,
    bool CancelsOverlay = false,
    string ClipId = "",
    string SourceGuid = "");

// Spec 0282 A5 R2: bone masks, sockets, and single prioritized UpperBody overlay slot.
public sealed record AnimationBoneMaskDef(
    string Name,
    string RootBone = "",
    IReadOnlyList<string>? ExcludeBones = null,
    float Weight = 1.0f,
    IReadOnlyDictionary<string, float>? BoneWeightOverrides = null,
    float[]? PrecomputedWeights = null,
    bool IncludeSubtree = true);

public sealed record AnimationSocketDef(
    string Name,
    string BoneName,
    int JointIndex = -1,
    float LocalPosX = 0.0f, float LocalPosY = 0.0f, float LocalPosZ = 0.0f,
    float LocalRotX = 0.0f, float LocalRotY = 0.0f, float LocalRotZ = 0.0f, float LocalRotW = 1.0f,
    float LocalScaleX = 1.0f, float LocalScaleY = 1.0f, float LocalScaleZ = 1.0f);

public sealed record AnimationOverlaySlotDef(
    string Name = "UpperBody",
    string MaskName = "",
    float DefaultBlendInSeconds = 0.08f,
    float DefaultBlendOutSeconds = 0.12f,
    int DefaultPriority = 0);

public enum AnimationSlotCompletionReason : byte
{
    None = 0,
    Completed = 1,
    PreemptedByHigherPriority = 2,
    CancelledByFullBodyState = 3,
    CancelledByRequest = 4,
}

public readonly record struct AnimationOverlayPlayRequest(
    string ClipName,
    float BlendInSeconds = -1.0f,
    float BlendOutSeconds = -1.0f,
    int Priority = 0,
    float Speed = 1.0f,
    string? MaskName = null,
    IReadOnlyList<AnimationTimelineEventDef>? Events = null);

public readonly record struct AnimationOverlayStatus(
    bool Active,
    string SlotName,
    string ClipName,
    ulong PlaySerial,
    float Weight,
    float NormalizedTime,
    int Priority,
    AnimationSlotCompletionReason LastCompletionReason);

public readonly record struct AnimationOverlayEndedEvent(
    EntityGuid Entity,
    ulong PlaySerial,
    AnimationSlotCompletionReason Reason);

public sealed record AnimationTransitionDef(
    int FromStateIndex,
    int ToStateIndex,
    float BlendDurationSeconds,
    bool HasExitTime,
    float ExitTimeNormalized,
    int Priority,
    bool CanTransitionToSelf,
    IReadOnlyList<AnimationCondition> Conditions);

public readonly record struct AnimationEvent(EntityGuid Entity, int StateIndex, int EventId, int Payload);

public readonly record struct AnimationStateChangedEvent(EntityGuid Entity, int FromStateIndex, int ToStateIndex);

public readonly record struct AnimatorSnapshot(
    int StateIndex,
    float NormalizedTime,
    float StateTimeSeconds,
    float ClipDurationSeconds,
    bool IsPlaying);

// Immutable, reflection-free animation state-machine graph reusable across entities (Spec 0232 R1).
public sealed class AnimationGraph
{
    public const int AnyStateIndex = -1;

    internal readonly string[] ParamNames;
    internal readonly AnimationParamKind[] ParamKinds;
    internal readonly int[] DefaultInts;
    internal readonly float[] DefaultFloats;
    internal readonly AnimationStateDef[] StateArray;
    internal readonly AnimationTimelineEventDef[][] StateEvents;
    internal readonly AnimationTransitionDef[] AnyTransitions;
    internal readonly int[] AnyTransitionOrders;
    internal readonly AnimationTransitionDef[][] StateTransitions;
    internal readonly int[][] StateTransitionOrders;
    internal readonly Dictionary<string, AnimationParamId> ParamsByName;
    internal readonly Dictionary<string, AnimationStateId> StatesByName;
    internal readonly AnimationBoneMaskDef[] BoneMaskArray;
    internal readonly AnimationSocketDef[] SocketArray;
    internal readonly AnimationOverlaySlotDef? OverlaySlotDef;

    internal AnimationGraph(
        int defaultStateIndex,
        string[] paramNames,
        AnimationParamKind[] paramKinds,
        int[] defaultInts,
        float[] defaultFloats,
        AnimationStateDef[] states,
        AnimationTimelineEventDef[][] stateEvents,
        AnimationTransitionDef[] anyTransitions,
        int[] anyTransitionOrders,
        AnimationTransitionDef[][] stateTransitions,
        int[][] stateTransitionOrders,
        Dictionary<string, AnimationParamId> paramsByName,
        Dictionary<string, AnimationStateId> statesByName,
        AnimationBoneMaskDef[]? boneMasks = null,
        AnimationSocketDef[]? sockets = null,
        AnimationOverlaySlotDef? overlaySlot = null)
    {
        DefaultStateIndex = defaultStateIndex;
        ParamNames = paramNames;
        ParamKinds = paramKinds;
        DefaultInts = defaultInts;
        DefaultFloats = defaultFloats;
        StateArray = states;
        StateEvents = stateEvents;
        AnyTransitions = anyTransitions;
        AnyTransitionOrders = anyTransitionOrders;
        StateTransitions = stateTransitions;
        StateTransitionOrders = stateTransitionOrders;
        ParamsByName = paramsByName;
        StatesByName = statesByName;
        BoneMaskArray = boneMasks ?? Array.Empty<AnimationBoneMaskDef>();
        SocketArray = sockets ?? Array.Empty<AnimationSocketDef>();
        OverlaySlotDef = overlaySlot;
        bool hasBlend1D = false;
        for (int i = 0; i < states.Length; ++i)
            if (states[i].MotionKind == AnimationMotionKind.Blend1D) { hasBlend1D = true; break; }
        HasBlend1D = hasBlend1D;
        HasLayeredFeatures = BoneMaskArray.Length > 0 || SocketArray.Length > 0 || OverlaySlotDef is not null;
    }

    public int DefaultStateIndex { get; }
    public bool HasBlend1D { get; }
    public bool HasLayeredFeatures { get; }
    public IReadOnlyList<AnimationBoneMaskDef> BoneMasks => BoneMaskArray;
    public IReadOnlyList<AnimationSocketDef> Sockets => SocketArray;
    public AnimationOverlaySlotDef? OverlaySlot => OverlaySlotDef;
    public int ParameterCount => ParamKinds.Length;
    public IReadOnlyList<string> ParameterNames => ParamNames;
    public IReadOnlyList<AnimationStateDef> States => StateArray;
    public IReadOnlyList<AnimationTransitionDef> AnyStateTransitions => AnyTransitions;
    public IReadOnlyList<AnimationTransitionDef> GetStateTransitions(int stateIndex) => StateTransitions[stateIndex];

    public bool TryGetParameter(string name, out AnimationParamId id) => ParamsByName.TryGetValue(name, out id);
    public bool TryGetState(string name, out AnimationStateId id) => StatesByName.TryGetValue(name, out id);
}

// Fail-fast builder producing an immutable AnimationGraph (Spec 0232 R1).
public sealed class AnimationGraphBuilder
{
    private readonly List<(string Name, AnimationParamKind Kind, int DefaultInt, float DefaultFloat)> _params = new();
    private readonly Dictionary<string, AnimationParamId> _paramsByName = new(StringComparer.Ordinal);
    private readonly List<(string Name, string ClipName, bool Loop, float Speed, AnimationTimelineEventDef[] Events, AnimationMotionKind MotionKind, AnimationBlend1DDef? Blend1D, bool CancelsOverlay, string ClipId, string SourceGuid)> _states = new();
    private readonly Dictionary<string, AnimationStateId> _statesByName = new(StringComparer.Ordinal);
    private readonly List<(AnimationTransitionDef Def, int Order)> _transitions = new();
    private readonly List<AnimationBoneMaskDef> _boneMasks = new();
    private readonly List<AnimationSocketDef> _sockets = new();
    private AnimationOverlaySlotDef? _overlaySlot;
    private int _defaultState = -1;

    public AnimationParamId AddBool(string name, bool defaultValue = false) =>
        AddParam(name, AnimationParamKind.Bool, defaultValue ? 1 : 0, 0.0f);

    public AnimationParamId AddInt(string name, int defaultValue = 0) =>
        AddParam(name, AnimationParamKind.Int, defaultValue, 0.0f);

    public AnimationParamId AddFloat(string name, float defaultValue = 0.0f)
    {
        if (!float.IsFinite(defaultValue)) throw new ArgumentOutOfRangeException(nameof(defaultValue));
        return AddParam(name, AnimationParamKind.Float, 0, defaultValue);
    }

    public AnimationParamId AddTrigger(string name) =>
        AddParam(name, AnimationParamKind.Trigger, 0, 0.0f);

    public AnimationStateId AddState(
        string name,
        string clipName,
        bool loop = true,
        float speed = 1.0f,
        ReadOnlySpan<AnimationTimelineEventDef> events = default,
        bool isDefault = false,
        bool cancelsOverlay = false,
        string clipId = "",
        string sourceGuid = "")
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("State name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(clipName) && string.IsNullOrWhiteSpace(clipId))
            throw new ArgumentException("Clip name or clipId is required.", nameof(clipName));
        if (!float.IsFinite(speed) || speed < 0.0f) throw new ArgumentOutOfRangeException(nameof(speed));
        if (_statesByName.ContainsKey(name)) throw new InvalidOperationException($"Duplicate animation state '{name}'.");

        var ordered = new (AnimationTimelineEventDef Def, int Order)[events.Length];
        for (int i = 0; i < events.Length; ++i)
        {
            float nt = events[i].NormalizedTime;
            if (!float.IsFinite(nt) || nt < 0.0f || nt > 1.0f)
                throw new ArgumentOutOfRangeException(nameof(events), "Event NormalizedTime must be in [0, 1].");
            ordered[i] = (events[i], i);
        }
        // Preserve definition order for simultaneous NormalizedTime events (Spec 0271 R2).
        Array.Sort(ordered, static (a, b) =>
        {
            int c = a.Def.NormalizedTime.CompareTo(b.Def.NormalizedTime);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });
        var evArr = new AnimationTimelineEventDef[events.Length];
        for (int i = 0; i < ordered.Length; ++i) evArr[i] = ordered[i].Def;

        int idx = _states.Count;
        _states.Add((name, clipName ?? string.Empty, loop, speed, evArr, AnimationMotionKind.SingleClip, null, cancelsOverlay, clipId ?? string.Empty, sourceGuid ?? string.Empty));
        var id = new AnimationStateId(idx);
        _statesByName[name] = id;
        if (isDefault || _defaultState < 0) _defaultState = idx;
        return id;
    }

    // Spec 0279 A4 R2: 1D BlendTree state driven by a Float parameter with optional shared normalized gait phase.
    public AnimationStateId AddBlend1DState(
        string name,
        AnimationParamId parameter,
        IReadOnlyList<AnimationBlend1DChild> children,
        bool loop = true,
        float speed = 1.0f,
        bool syncNormalizedPhase = true,
        AnimationEventSourceMode eventSource = AnimationEventSourceMode.SharedPhaseTrack,
        ReadOnlySpan<AnimationTimelineEventDef> sharedEvents = default,
        bool isDefault = false,
        bool cancelsOverlay = false)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("State name is required.", nameof(name));
        if (_statesByName.ContainsKey(name)) throw new InvalidOperationException($"Duplicate animation state '{name}'.");
        if (parameter.Kind != AnimationParamKind.Float || (uint)parameter.Index >= (uint)_params.Count || _params[parameter.Index].Kind != AnimationParamKind.Float)
            throw new ArgumentException("Blend1D state requires an existing Float parameter.", nameof(parameter));
        if (children is null || children.Count < 2)
            throw new ArgumentException("Blend1D state requires at least 2 children.", nameof(children));
        if (!float.IsFinite(speed) || speed < 0.0f) throw new ArgumentOutOfRangeException(nameof(speed));

        var sorted = new List<AnimationBlend1DChild>(children.Count);
        for (int i = 0; i < children.Count; ++i)
        {
            AnimationBlend1DChild c = children[i];
            if (string.IsNullOrWhiteSpace(c.ClipName) && string.IsNullOrWhiteSpace(c.ClipId))
                throw new ArgumentException($"Blend1D child[{i}] clip name or clipId is required.");
            if (!float.IsFinite(c.Threshold)) throw new ArgumentOutOfRangeException(nameof(children), $"Blend1D child[{i}] threshold must be finite.");
            if (!float.IsFinite(c.TimeScale) || c.TimeScale <= 0.0f) throw new ArgumentOutOfRangeException(nameof(children), $"Blend1D child[{i}] timeScale must be finite and > 0.");
            if (!float.IsFinite(c.PhaseOffset)) throw new ArgumentOutOfRangeException(nameof(children), $"Blend1D child[{i}] phaseOffset must be finite.");
            AnimationTimelineEventDef[]? sortedChildEvs = null;
            if (c.Events is { Count: > 0 }) sortedChildEvs = SortEvents(c.Events);
            sorted.Add(c with { Events = sortedChildEvs });
        }
        sorted.Sort(static (a, b) => a.Threshold.CompareTo(b.Threshold));
        for (int i = 1; i < sorted.Count; ++i)
        {
            if (MathF.Abs(sorted[i].Threshold - sorted[i - 1].Threshold) <= 1e-6f)
                throw new InvalidOperationException($"Duplicate Blend1D threshold {sorted[i].Threshold} in state '{name}'.");
        }

        AnimationTimelineEventDef[] evArr = SortEvents(sharedEvents);
        var blendDef = new AnimationBlend1DDef(parameter, sorted.ToArray(), syncNormalizedPhase, eventSource);
        int idx = _states.Count;
        _states.Add((name, sorted[0].ClipName, loop, speed, evArr, AnimationMotionKind.Blend1D, blendDef, cancelsOverlay, sorted[0].ClipId, sorted[0].SourceGuid));
        var id = new AnimationStateId(idx);
        _statesByName[name] = id;
        if (isDefault || _defaultState < 0) _defaultState = idx;
        return id;
    }

    public AnimationGraphBuilder AddBoneMask(AnimationBoneMaskDef mask)
    {
        if (mask is null || string.IsNullOrWhiteSpace(mask.Name))
            throw new ArgumentException("Bone mask name is required.", nameof(mask));
        _boneMasks.RemoveAll(m => string.Equals(m.Name, mask.Name, StringComparison.Ordinal));
        _boneMasks.Add(mask);
        return this;
    }

    public AnimationGraphBuilder AddSocket(AnimationSocketDef socket)
    {
        if (socket is null || string.IsNullOrWhiteSpace(socket.Name))
            throw new ArgumentException("Socket name is required.", nameof(socket));
        _sockets.RemoveAll(s => string.Equals(s.Name, socket.Name, StringComparison.Ordinal));
        _sockets.Add(socket);
        return this;
    }

    public AnimationGraphBuilder SetOverlaySlot(AnimationOverlaySlotDef slot)
    {
        if (slot is null || string.IsNullOrWhiteSpace(slot.Name))
            throw new ArgumentException("Overlay slot name is required.", nameof(slot));
        _overlaySlot = slot;
        return this;
    }

    private static AnimationTimelineEventDef[] SortEvents(ReadOnlySpan<AnimationTimelineEventDef> events)
    {
        if (events.IsEmpty) return Array.Empty<AnimationTimelineEventDef>();
        var ordered = new (AnimationTimelineEventDef Def, int Order)[events.Length];
        for (int i = 0; i < events.Length; ++i)
        {
            float nt = events[i].NormalizedTime;
            if (!float.IsFinite(nt) || nt < 0.0f || nt > 1.0f)
                throw new ArgumentOutOfRangeException(nameof(events), "Event NormalizedTime must be in [0, 1].");
            ordered[i] = (events[i], i);
        }
        Array.Sort(ordered, static (a, b) =>
        {
            int c = a.Def.NormalizedTime.CompareTo(b.Def.NormalizedTime);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });
        var arr = new AnimationTimelineEventDef[events.Length];
        for (int i = 0; i < ordered.Length; ++i) arr[i] = ordered[i].Def;
        return arr;
    }

    private static AnimationTimelineEventDef[] SortEvents(IReadOnlyList<AnimationTimelineEventDef> events)
    {
        var tmp = new AnimationTimelineEventDef[events.Count];
        for (int i = 0; i < events.Count; ++i) tmp[i] = events[i];
        return SortEvents(tmp.AsSpan());
    }

    public AnimationGraphBuilder AddTransition(
        AnimationStateId fromState,
        AnimationStateId toState,
        float blendDurationSeconds = 0.0f,
        bool hasExitTime = false,
        float exitTimeNormalized = 1.0f,
        int priority = 0,
        bool canTransitionToSelf = false,
        params AnimationCondition[] conditions)
    {
        return AddTransitionCore(fromState.Index, toState.Index, blendDurationSeconds, hasExitTime, exitTimeNormalized,
            priority, canTransitionToSelf, conditions);
    }

    public AnimationGraphBuilder AddAnyStateTransition(
        AnimationStateId toState,
        float blendDurationSeconds = 0.0f,
        int priority = 0,
        bool canTransitionToSelf = false,
        params AnimationCondition[] conditions)
    {
        return AddTransitionCore(AnimationGraph.AnyStateIndex, toState.Index, blendDurationSeconds, false, 1.0f,
            priority, canTransitionToSelf, conditions);
    }

    public AnimationGraph Build()
    {
        if (_states.Count == 0)
            throw new InvalidOperationException("AnimationGraph must contain at least one state.");

        int pCount = _params.Count;
        var paramNames = new string[pCount];
        var paramKinds = new AnimationParamKind[pCount];
        var defaultInts = new int[pCount];
        var defaultFloats = new float[pCount];
        for (int i = 0; i < pCount; ++i)
        {
            paramNames[i] = _params[i].Name;
            paramKinds[i] = _params[i].Kind;
            defaultInts[i] = _params[i].DefaultInt;
            defaultFloats[i] = _params[i].DefaultFloat;
        }

        int sCount = _states.Count;
        var stateDefs = new AnimationStateDef[sCount];
        var stateEvents = new AnimationTimelineEventDef[sCount][];
        for (int i = 0; i < sCount; ++i)
        {
            var s = _states[i];
            stateDefs[i] = new AnimationStateDef(i, s.Name, s.ClipName, s.Loop, s.Speed, s.Events, s.MotionKind, s.Blend1D, s.CancelsOverlay, s.ClipId, s.SourceGuid);
            stateEvents[i] = s.Events;
        }

        var anyList = new List<(AnimationTransitionDef Def, int Order)>();
        var perStateLists = new List<(AnimationTransitionDef Def, int Order)>[sCount];
        for (int i = 0; i < sCount; ++i) perStateLists[i] = new List<(AnimationTransitionDef, int)>();

        for (int i = 0; i < _transitions.Count; ++i)
        {
            var t = _transitions[i];
            if (t.Def.ToStateIndex < 0 || t.Def.ToStateIndex >= sCount)
                throw new InvalidOperationException($"Transition target state index {t.Def.ToStateIndex} out of range.");
            if (t.Def.FromStateIndex != AnimationGraph.AnyStateIndex &&
                (t.Def.FromStateIndex < 0 || t.Def.FromStateIndex >= sCount))
                throw new InvalidOperationException($"Transition source state index {t.Def.FromStateIndex} out of range.");

            for (int c = 0; c < t.Def.Conditions.Count; ++c)
                ValidateCondition(t.Def.Conditions[c], paramKinds);

            if (t.Def.FromStateIndex == AnimationGraph.AnyStateIndex) anyList.Add(t);
            else perStateLists[t.Def.FromStateIndex].Add(t);
        }

        static int CompareTrans((AnimationTransitionDef Def, int Order) a, (AnimationTransitionDef Def, int Order) b)
        {
            int c = a.Def.Priority.CompareTo(b.Def.Priority);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        }

        anyList.Sort(CompareTrans);
        var anyArr = new AnimationTransitionDef[anyList.Count];
        var anyOrders = new int[anyList.Count];
        for (int i = 0; i < anyList.Count; ++i)
        {
            anyArr[i] = anyList[i].Def;
            anyOrders[i] = anyList[i].Order;
        }

        var stateTrans = new AnimationTransitionDef[sCount][];
        var stateTransOrders = new int[sCount][];
        for (int s = 0; s < sCount; ++s)
        {
            perStateLists[s].Sort(CompareTrans);
            var arr = new AnimationTransitionDef[perStateLists[s].Count];
            var ord = new int[perStateLists[s].Count];
            for (int j = 0; j < arr.Length; ++j)
            {
                arr[j] = perStateLists[s][j].Def;
                ord[j] = perStateLists[s][j].Order;
            }
            stateTrans[s] = arr;
            stateTransOrders[s] = ord;
        }

        return new AnimationGraph(
            _defaultState,
            paramNames,
            paramKinds,
            defaultInts,
            defaultFloats,
            stateDefs,
            stateEvents,
            anyArr,
            anyOrders,
            stateTrans,
            stateTransOrders,
            new Dictionary<string, AnimationParamId>(_paramsByName, StringComparer.Ordinal),
            new Dictionary<string, AnimationStateId>(_statesByName, StringComparer.Ordinal),
            _boneMasks.ToArray(),
            _sockets.ToArray(),
            _overlaySlot);
    }

    private AnimationParamId AddParam(string name, AnimationParamKind kind, int defInt, float defFloat)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parameter name is required.", nameof(name));
        if (_paramsByName.ContainsKey(name)) throw new InvalidOperationException($"Duplicate animation parameter '{name}'.");
        var id = new AnimationParamId(_params.Count, kind);
        _params.Add((name, kind, defInt, defFloat));
        _paramsByName[name] = id;
        return id;
    }

    private AnimationGraphBuilder AddTransitionCore(
        int fromState,
        int toState,
        float blendDurationSeconds,
        bool hasExitTime,
        float exitTimeNormalized,
        int priority,
        bool canTransitionToSelf,
        AnimationCondition[]? conditions)
    {
        if (!float.IsFinite(blendDurationSeconds) || blendDurationSeconds < 0.0f)
            throw new ArgumentOutOfRangeException(nameof(blendDurationSeconds));
        if (!float.IsFinite(exitTimeNormalized) || exitTimeNormalized < 0.0f || exitTimeNormalized > 1.0f)
            throw new ArgumentOutOfRangeException(nameof(exitTimeNormalized));
        AnimationCondition[] condArr = conditions is { Length: > 0 } ? (AnimationCondition[])conditions.Clone() : Array.Empty<AnimationCondition>();
        var def = new AnimationTransitionDef(
            fromState, toState, blendDurationSeconds, hasExitTime, exitTimeNormalized, priority, canTransitionToSelf, condArr);
        _transitions.Add((def, _transitions.Count));
        return this;
    }

    private static void ValidateCondition(in AnimationCondition cond, AnimationParamKind[] paramKinds)
    {
        if ((uint)cond.Param.Index >= (uint)paramKinds.Length)
            throw new InvalidOperationException($"Animation condition references unknown parameter index {cond.Param.Index}.");
        AnimationParamKind actual = paramKinds[cond.Param.Index];
        if (actual != cond.Param.Kind)
            throw new InvalidOperationException($"Animation condition parameter kind mismatch ({cond.Param.Kind} vs {actual}).");
        bool ok = actual switch
        {
            AnimationParamKind.Bool => cond.Op is AnimationConditionOp.IsTrue or AnimationConditionOp.IsFalse,
            AnimationParamKind.Trigger => cond.Op == AnimationConditionOp.Triggered,
            AnimationParamKind.Int => cond.Op is AnimationConditionOp.Equals or AnimationConditionOp.NotEquals
                or AnimationConditionOp.Greater or AnimationConditionOp.Less
                or AnimationConditionOp.GreaterOrEqual or AnimationConditionOp.LessOrEqual,
            AnimationParamKind.Float => cond.Op is AnimationConditionOp.Greater or AnimationConditionOp.Less
                or AnimationConditionOp.GreaterOrEqual or AnimationConditionOp.LessOrEqual,
            _ => false,
        };
        if (!ok)
            throw new InvalidOperationException($"Operator {cond.Op} is incompatible with parameter kind {actual}.");
        if (actual == AnimationParamKind.Float && !float.IsFinite(cond.ThresholdFloat))
            throw new InvalidOperationException("Float condition threshold must be finite.");
    }
}

// Batched zero-alloc host driving per-entity AnimationGraphs over IAnimationView and EventBus (Spec 0232 / Spec 0271).
public sealed class AnimatorHost
{
    private sealed class AnimatorInstance
    {
        public readonly EntityGuid Entity;
        public readonly AnimationGraph Graph;
        public readonly int[] IntParams;
        public readonly float[] FloatParams;
        public readonly uint[] ClipIndices;
        public readonly float[] ClipDurations;
        public readonly uint[][] ChildClipIndices;
        public readonly float[][] ChildClipDurations;
        public readonly AnimationClipBindingStatus[] ClipBindingStates;
        public int CurrentState;
        public float StateTimeSeconds;
        public float SharedPhase;
        public float EffectiveDurationSeconds;
        public int CompletedLoops;
        public bool Started;
        public bool Playing;
        public bool ClipBindingsResolved;
        public bool ForceDynamicPath;
        public uint LastObservedClipCount;
        public ulong LastObservedCatalogVersion;
        public ulong LastLayerCatalogVersion;
        public bool PoseControlActive;
        public bool PoseControlLayered;
        public int ForcedState = -1;
        public float ForcedBlend;
        // Pose-driven crossfade source state (used when Graph.HasBlend1D || ForceDynamicPath).
        public bool HasBlendFrom;
        public int PrevState;
        public float PrevStateTimeSeconds;
        public float PrevSharedPhase;
        public float BlendElapsedSeconds;
        public float BlendDurationSeconds;
        // Inline frozen blend-source snapshot for A -> B -> C interrupts (0 B/tick steady-state alloc).
        public bool HasFrozenBlendFrom;
        public int FrozenFromSampleCount;
        public AnimationPoseSample FrozenFrom0;
        public AnimationPoseSample FrozenFrom1;
        public AnimationPoseSample FrozenFrom2;
        public AnimationPoseSample FrozenFrom3;
        // Spec 0282 A5 R2: single prioritized UpperBody overlay slot & native mask/socket registration state.
        public bool LayerResourcesRegistered;
        public Dictionary<string, uint>? MaskIdsByName;
        public bool OverlayActive;
        public bool OverlayCancelling;
        public ulong OverlaySerial;
        public string OverlayClipName = string.Empty;
        public string OverlayMaskName = string.Empty;
        public uint OverlayClipIndex;
        public bool OverlayClipResolved;
        public float OverlayDurationSeconds;
        public float OverlayTimeSeconds;
        public float OverlaySpeed = 1.0f;
        public float OverlayBlendInSeconds;
        public float OverlayBlendOutSeconds;
        public float OverlayCancelFadeDuration;
        public float OverlayCancelFadeElapsed;
        public float OverlayCancelStartWeight;
        public float OverlayCurrentWeight;
        public int OverlayPriority;
        public AnimationTimelineEventDef[]? OverlayEvents;
        public AnimationSlotCompletionReason LastOverlayReason;

        public AnimatorInstance(EntityGuid entity, AnimationGraph graph)
        {
            Entity = entity;
            Graph = graph;
            int n = graph.ParameterCount;
            IntParams = new int[n];
            FloatParams = new float[n];
            if (n > 0)
            {
                Array.Copy(graph.DefaultInts, IntParams, n);
                Array.Copy(graph.DefaultFloats, FloatParams, n);
            }
            int sCount = graph.StateArray.Length;
            ClipIndices = new uint[sCount];
            ClipDurations = new float[sCount];
            ChildClipIndices = new uint[sCount][];
            ChildClipDurations = new float[sCount][];
            for (int s = 0; s < sCount; ++s)
            {
                AnimationBlend1DDef? b = graph.StateArray[s].Blend1D;
                if (b is not null)
                {
                    ChildClipIndices[s] = new uint[b.Children.Count];
                    ChildClipDurations[s] = new float[b.Children.Count];
                }
                else
                {
                    ChildClipIndices[s] = Array.Empty<uint>();
                    ChildClipDurations[s] = Array.Empty<float>();
                }
            }
            ClipBindingStates = new AnimationClipBindingStatus[sCount];
            CurrentState = graph.DefaultStateIndex;
        }

        public bool UsesLayeredSubmission => Graph.HasLayeredFeatures || OverlayActive || OverlayCancelling;
        public bool UsesPoseSubmission => Graph.HasBlend1D || ForceDynamicPath || UsesLayeredSubmission;
    }

    private readonly List<AnimatorInstance> _entries = new(16);
    private readonly Dictionary<EntityGuid, int> _indexByEntity = new(16);
    private readonly List<AnimationBindingDiagnostic> _bindingDiagnostics = new();
    private EntityGuid[] _queryGuids = new EntityGuid[16];
    private byte[] _queryFlags = new byte[16];
    private AnimationPoseCommand[] _poseBatchScratch = new AnimationPoseCommand[16];
    private int _poseBatchCount;
    private AnimationLayeredPoseCommand[] _layeredBatchScratch = new AnimationLayeredPoseCommand[16];
    private int _layeredBatchCount;
    private ulong _nextOverlaySerial;
    private uint _nextBoneMaskId = 1u;
    private readonly List<AnimationOverlayEndedEvent> _pendingOverlayEnded = new();
    private readonly List<(EntityGuid Entity, bool Layered)> _pendingPoseReleases = new(4);

    public int Count => _entries.Count;
    public AnimatorTraceRecorder? TraceRecorder { get; set; }
    public IReadOnlyList<AnimationBindingDiagnostic> BindingDiagnostics => _bindingDiagnostics;
    public Action<AnimationBindingDiagnostic>? OnBindingDiagnostic { get; set; }
    public Action<AnimationOverlayEndedEvent>? OnOverlayCompleted { get; set; }
    public Action<AnimationOverlayEndedEvent>? OnOverlayEnded { get; set; }

    public void Attach(EntityGuid entity, AnimationGraph graph)
    {
        if (entity.IsNil) throw new ArgumentException("Entity GUID must not be nil.", nameof(entity));
        if (graph is null) throw new ArgumentNullException(nameof(graph));
        if (_indexByEntity.ContainsKey(entity))
            throw new InvalidOperationException($"Entity {entity} already has an animator attached.");
        _indexByEntity[entity] = _entries.Count;
        _entries.Add(new AnimatorInstance(entity, graph));
    }

    public bool Detach(EntityGuid entity)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx)) return false;
        AnimatorInstance inst = _entries[idx];
        if (inst.PoseControlActive)
        {
            _pendingPoseReleases.Add((inst.Entity, inst.PoseControlLayered));
            inst.PoseControlActive = false;
        }
        RemoveAtSwap(idx);
        return true;
    }

    public void SetBool(EntityGuid entity, AnimationParamId param, bool value)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Bool);
        inst.IntParams[param.Index] = value ? 1 : 0;
    }

    public void SetBool(EntityGuid entity, string name, bool value) =>
        SetBool(entity, RequireParamByName(entity, name, AnimationParamKind.Bool), value);

    public bool GetBool(EntityGuid entity, AnimationParamId param)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Bool);
        return inst.IntParams[param.Index] != 0;
    }

    public void SetInt(EntityGuid entity, AnimationParamId param, int value)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Int);
        inst.IntParams[param.Index] = value;
    }

    public void SetInt(EntityGuid entity, string name, int value) =>
        SetInt(entity, RequireParamByName(entity, name, AnimationParamKind.Int), value);

    public int GetInt(EntityGuid entity, AnimationParamId param)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Int);
        return inst.IntParams[param.Index];
    }

    public void SetFloat(EntityGuid entity, AnimationParamId param, float value)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Float);
        inst.FloatParams[param.Index] = value;
    }

    public void SetFloat(EntityGuid entity, string name, float value) =>
        SetFloat(entity, RequireParamByName(entity, name, AnimationParamKind.Float), value);

    public float GetFloat(EntityGuid entity, AnimationParamId param)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Float);
        return inst.FloatParams[param.Index];
    }

    public void SetTrigger(EntityGuid entity, AnimationParamId param)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Trigger);
        inst.IntParams[param.Index] = 1;
    }

    public void SetTrigger(EntityGuid entity, string name) =>
        SetTrigger(entity, RequireParamByName(entity, name, AnimationParamKind.Trigger));

    public void ResetTrigger(EntityGuid entity, AnimationParamId param)
    {
        AnimatorInstance inst = RequireInstance(entity);
        RequireParamKind(inst.Graph, param, AnimationParamKind.Trigger);
        inst.IntParams[param.Index] = 0;
    }

    public void ForceState(EntityGuid entity, AnimationStateId state, float blendDurationSeconds = 0.0f)
    {
        if (!float.IsFinite(blendDurationSeconds) || blendDurationSeconds < 0.0f)
            throw new ArgumentOutOfRangeException(nameof(blendDurationSeconds));
        AnimatorInstance inst = RequireInstance(entity);
        if ((uint)state.Index >= (uint)inst.Graph.StateArray.Length)
            throw new ArgumentOutOfRangeException(nameof(state));
        inst.ForcedState = state.Index;
        inst.ForcedBlend = blendDurationSeconds;
    }

    public bool TryGetState(EntityGuid entity, out AnimatorSnapshot snapshot) =>
        TryGetStateProgress(entity, out snapshot, out _);

    public void SetForceDynamicPath(EntityGuid entity, bool forceDynamic)
    {
        RequireInstance(entity).ForceDynamicPath = forceDynamic;
    }

    // Spec 0282 A5 R2: single prioritized UpperBody overlay slot API for gameplay & character AI.
    public bool CanPlayOverlaySlot(EntityGuid entity, int priority, out string? rejectReason)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx))
        {
            rejectReason = "Entity has no attached animator.";
            return false;
        }
        AnimatorInstance inst = _entries[idx];
        if (inst.Graph.StateArray[inst.CurrentState].CancelsOverlay)
        {
            rejectReason = $"Active state '{inst.Graph.StateArray[inst.CurrentState].Name}' cancels overlay.";
            return false;
        }
        if (inst.OverlayActive && !inst.OverlayCancelling && inst.OverlayPriority > priority)
        {
            rejectReason = $"Active overlay priority ({inst.OverlayPriority}) exceeds requested priority ({priority}).";
            return false;
        }
        rejectReason = null;
        return true;
    }

    public bool TryPlayOverlaySlot(EntityGuid entity, in AnimationOverlayPlayRequest request, out ulong playSerial, out string? rejectReason)
    {
        playSerial = 0UL;
        if (string.IsNullOrWhiteSpace(request.ClipName))
        {
            rejectReason = "Overlay clip name is required.";
            return false;
        }
        if (!float.IsFinite(request.Speed) || request.Speed <= 0.0f)
        {
            rejectReason = "Overlay speed must be finite and > 0.";
            return false;
        }
        if (!CanPlayOverlaySlot(entity, request.Priority, out rejectReason)) return false;

        AnimatorInstance inst = RequireInstance(entity);
        if (inst.OverlayActive && !inst.OverlayCancelling)
        {
            var preempted = new AnimationOverlayEndedEvent(
                inst.Entity, inst.OverlaySerial, AnimationSlotCompletionReason.PreemptedByHigherPriority);
            inst.LastOverlayReason = AnimationSlotCompletionReason.PreemptedByHigherPriority;
            _pendingOverlayEnded.Add(preempted);
        }

        float defIn = inst.Graph.OverlaySlotDef?.DefaultBlendInSeconds ?? 0.08f;
        float defOut = inst.Graph.OverlaySlotDef?.DefaultBlendOutSeconds ?? 0.12f;
        playSerial = ++_nextOverlaySerial;
        inst.OverlayActive = true;
        inst.OverlayCancelling = false;
        inst.OverlaySerial = playSerial;
        inst.OverlayClipName = request.ClipName;
        inst.OverlayMaskName = !string.IsNullOrEmpty(request.MaskName)
            ? request.MaskName!
            : (inst.Graph.OverlaySlotDef?.MaskName ?? (inst.Graph.BoneMaskArray.Length > 0 ? inst.Graph.BoneMaskArray[0].Name : string.Empty));
        inst.OverlayClipResolved = false;
        inst.OverlayTimeSeconds = 0.0f;
        inst.OverlayDurationSeconds = 0.0f;
        inst.OverlaySpeed = request.Speed;
        inst.OverlayBlendInSeconds = request.BlendInSeconds >= 0.0f ? request.BlendInSeconds : defIn;
        inst.OverlayBlendOutSeconds = request.BlendOutSeconds >= 0.0f ? request.BlendOutSeconds : defOut;
        inst.OverlayCurrentWeight = inst.OverlayBlendInSeconds <= 1e-5f ? 1.0f : 0.0f;
        inst.OverlayPriority = request.Priority;
        inst.OverlayEvents = request.Events is { Count: > 0 } ? SortOverlayEvents(request.Events) : null;
        return true;
    }

    public bool CancelOverlaySlot(EntityGuid entity, float blendOutSeconds = 0.0f)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx)) return false;
        AnimatorInstance inst = _entries[idx];
        if (!inst.OverlayActive || inst.OverlayCancelling) return false;
        var cancelled = new AnimationOverlayEndedEvent(
            inst.Entity, inst.OverlaySerial, AnimationSlotCompletionReason.CancelledByRequest);
        inst.LastOverlayReason = AnimationSlotCompletionReason.CancelledByRequest;
        _pendingOverlayEnded.Add(cancelled);

        if (float.IsFinite(blendOutSeconds) && blendOutSeconds > 1e-5f && inst.OverlayCurrentWeight > 1e-5f)
        {
            inst.OverlayCancelling = true;
            inst.OverlayCancelFadeDuration = blendOutSeconds;
            inst.OverlayCancelFadeElapsed = 0.0f;
            inst.OverlayCancelStartWeight = inst.OverlayCurrentWeight;
        }
        else
        {
            ClearOverlayState(inst);
        }
        return true;
    }

    public bool TryGetOverlayStatus(EntityGuid entity, out AnimationOverlayStatus status)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx))
        {
            status = default;
            return false;
        }
        AnimatorInstance inst = _entries[idx];
        string slotName = inst.Graph.OverlaySlotDef?.Name ?? "UpperBody";
        float norm = inst.OverlayDurationSeconds > 1e-6f
            ? Math.Clamp(inst.OverlayTimeSeconds / inst.OverlayDurationSeconds, 0.0f, 1.0f)
            : 0.0f;
        status = new AnimationOverlayStatus(
            inst.OverlayActive && !inst.OverlayCancelling,
            slotName,
            inst.OverlayActive ? inst.OverlayClipName : string.Empty,
            inst.OverlaySerial,
            inst.OverlayCurrentWeight,
            norm,
            inst.OverlayPriority,
            inst.LastOverlayReason);
        return true;
    }

    private static void ClearOverlayState(AnimatorInstance inst)
    {
        inst.OverlayActive = false;
        inst.OverlayCancelling = false;
        inst.OverlayClipResolved = false;
        inst.OverlayCurrentWeight = 0.0f;
        inst.OverlayTimeSeconds = 0.0f;
        inst.OverlayDurationSeconds = 0.0f;
        inst.OverlayEvents = null;
    }

    private static AnimationTimelineEventDef[] SortOverlayEvents(IReadOnlyList<AnimationTimelineEventDef> events)
    {
        var arr = new AnimationTimelineEventDef[events.Count];
        for (int i = 0; i < events.Count; ++i) arr[i] = events[i];
        Array.Sort(arr, static (a, b) => a.NormalizedTime.CompareTo(b.NormalizedTime));
        return arr;
    }

    public bool TryGetBlend1DWeights(EntityGuid entity, Span<float> weightsOut, out int childCount)
    {
        childCount = 0;
        if (!_indexByEntity.TryGetValue(entity, out int idx)) return false;
        AnimatorInstance inst = _entries[idx];
        AnimationStateDef st = inst.Graph.StateArray[inst.CurrentState];
        if (st.MotionKind != AnimationMotionKind.Blend1D || st.Blend1D is null) return false;
        childCount = st.Blend1D.Children.Count;
        if (weightsOut.Length < childCount) return false;
        weightsOut.Slice(0, childCount).Clear();
        float pv = inst.FloatParams[st.Blend1D.Parameter.Index];
        int active = AnimationBlend1DMath.Evaluate(st.Blend1D.Children, pv, out int i0, out float w0, out int i1, out float w1);
        weightsOut[i0] = w0;
        if (active == 2) weightsOut[i1] = w1;
        return true;
    }

    public bool TryGetStateProgress(EntityGuid entity, out AnimatorSnapshot snapshot, out int completedLoops)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx))
        {
            snapshot = default;
            completedLoops = 0;
            return false;
        }
        AnimatorInstance inst = _entries[idx];
        AnimationStateDef st = inst.Graph.StateArray[inst.CurrentState];
        float dur = st.MotionKind == AnimationMotionKind.Blend1D ? inst.EffectiveDurationSeconds : inst.ClipDurations[inst.CurrentState];
        float norm = st.MotionKind == AnimationMotionKind.Blend1D
            ? inst.SharedPhase
            : (dur > 0.0f ? Math.Clamp(inst.StateTimeSeconds / dur, 0.0f, 1.0f) : 0.0f);
        snapshot = new AnimatorSnapshot(inst.CurrentState, norm, inst.StateTimeSeconds, dur, inst.Playing);
        completedLoops = inst.CompletedLoops;
        return true;
    }

    public bool TryGetBindingStatus(EntityGuid entity, int stateIndex, out AnimationClipBindingStatus status)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx))
        {
            status = AnimationClipBindingStatus.Unbound;
            return false;
        }
        AnimatorInstance inst = _entries[idx];
        if ((uint)stateIndex >= (uint)inst.ClipBindingStates.Length)
        {
            status = AnimationClipBindingStatus.Unbound;
            return false;
        }
        status = inst.ClipBindingStates[stateIndex];
        return true;
    }

    public void Step(IGameContext context, float fixedDeltaTime)
    {
        IAnimationPoseView? poseView = context.Animations as IAnimationPoseView;
        IAnimationLayerView? layerView = context.Animations as IAnimationLayerView;
        FlushPendingPoseReleases(context, poseView, layerView);

        int count = _entries.Count;
        if (count == 0) return;

        if (_queryGuids.Length < count)
        {
            int next = 16;
            while (next < count) next *= 2;
            _queryGuids = new EntityGuid[next];
            _queryFlags = new byte[next];
        }
        for (int i = 0; i < count; ++i) _queryGuids[i] = _entries[i].Entity;
        context.World.GetEntityStates(_queryGuids.AsSpan(0, count), _queryFlags.AsSpan(0, count), Span<TransformData>.Empty);

        // Process in reverse when compacting dead entities; iterate forward first to keep deterministic event order.
        bool anyDead = false;
        _poseBatchCount = 0;
        _layeredBatchCount = 0;
        FlushPendingOverlayEnded(context);
        IAnimationCatalogVersionView? versionView = context.Animations as IAnimationCatalogVersionView;
        AnimatorTraceRecorder? recorder = TraceRecorder;
        for (int i = 0; i < count; ++i)
        {
            byte flags = _queryFlags[i];
            if ((flags & EntityStateFlags.Exists) == 0)
            {
                anyDead = true;
                continue;
            }
            AnimatorInstance inst = _entries[i];
            if ((flags & EntityStateFlags.Active) == 0)
            {
                if (recorder is not null && recorder.Accepts(inst.Entity))
                {
                    float dur = inst.Graph.StateArray[inst.CurrentState].MotionKind == AnimationMotionKind.Blend1D
                        ? inst.EffectiveDurationSeconds
                        : inst.ClipDurations[inst.CurrentState];
                    float norm = inst.Graph.StateArray[inst.CurrentState].MotionKind == AnimationMotionKind.Blend1D
                        ? inst.SharedPhase
                        : (dur > 0.0f ? Math.Clamp(inst.StateTimeSeconds / dur, 0.0f, 1.0f) : 0.0f);
                    recorder.Record(new AnimatorTickTraceEntry(
                        context.TickCount, inst.Entity, Active: false, inst.ClipBindingStates[inst.CurrentState],
                        inst.CurrentState, inst.CurrentState, Transitioned: false, WinningTransitionIndex: -1,
                        inst.StateTimeSeconds, norm, inst.CompletedLoops, dur, 0.0f,
                        Array.Empty<AnimationEvent>(), Array.Empty<AnimationCandidateEval>()));
                }
                continue;
            }
            if (inst.UsesLayeredSubmission && (layerView is null || !layerView.SupportsLayeredPoses))
            {
                throw new NotSupportedException(
                    "AnimationGraph with BoneMasks, Sockets, or OverlaySlot requires a runtime supporting C ABI >= 1.16 (IAnimationLayerView).");
            }
            if (inst.UsesPoseSubmission && !inst.UsesLayeredSubmission && (poseView is null || !poseView.SupportsPoseSubmission))
            {
                throw new NotSupportedException(
                    "AnimationGraph with Blend1D or ForceDynamicPath requires a runtime supporting C ABI >= 1.14 (IAnimationPoseView).");
            }
            ulong catalogVer = versionView is not null ? versionView.GetCatalogVersion(inst.Entity) : 0UL;
            if (inst.UsesLayeredSubmission && layerView is not null &&
                (!inst.LayerResourcesRegistered || (versionView is not null && inst.LastLayerCatalogVersion != catalogVer)))
            {
                RegisterLayerResourcesOnce(inst, context.Animations, layerView, catalogVer);
            }
            StepInstance(inst, context, poseView, layerView, versionView, catalogVer, fixedDeltaTime, recorder);
        }

        if (_poseBatchCount > 0 && poseView is not null)
        {
            poseView.SubmitPoses(_poseBatchScratch.AsSpan(0, _poseBatchCount));
        }
        if (_layeredBatchCount > 0 && layerView is not null)
        {
            layerView.SubmitLayeredPoses(_layeredBatchScratch.AsSpan(0, _layeredBatchCount));
        }
        FlushPendingOverlayEnded(context);

        if (anyDead)
        {
            for (int i = count - 1; i >= 0; --i)
            {
                if ((_queryFlags[i] & EntityStateFlags.Exists) == 0) RemoveAtSwap(i);
            }
        }
    }

    public void ResetForSceneTransition() => ClearAll();
    public void Shutdown() => ClearAll();

    private void ClearAll()
    {
        _entries.Clear();
        _indexByEntity.Clear();
        _bindingDiagnostics.Clear();
        _pendingPoseReleases.Clear();
    }

    private void FlushPendingPoseReleases(IGameContext context, IAnimationPoseView? poseView, IAnimationLayerView? layerView)
    {
        if (_pendingPoseReleases.Count == 0) return;
        Span<AnimationPoseCommand> relPose = stackalloc AnimationPoseCommand[1];
        Span<AnimationLayeredPoseCommand> relLayered = stackalloc AnimationLayeredPoseCommand[1];
        for (int i = 0; i < _pendingPoseReleases.Count; ++i)
        {
            (EntityGuid entity, bool layered) = _pendingPoseReleases[i];
            if (!context.World.Exists(entity)) continue;
            if (layered && layerView is { SupportsLayeredPoses: true })
            {
                relLayered[0] = AnimationLayeredPoseCommand.Release(entity);
                layerView.SubmitLayeredPoses(relLayered);
            }
            else if (poseView is { SupportsPoseSubmission: true })
            {
                relPose[0] = AnimationPoseCommand.Release(entity);
                poseView.SubmitPoses(relPose);
            }
        }
        _pendingPoseReleases.Clear();
    }

    private static void ReleasePoseControlAndSyncIfNeeded(
        AnimatorInstance inst, IGameContext context, IAnimationPoseView? poseView, IAnimationLayerView? layerView)
    {
        if (!inst.PoseControlActive || inst.UsesPoseSubmission) return;
        if (inst.PoseControlLayered && layerView is { SupportsLayeredPoses: true })
        {
            Span<AnimationLayeredPoseCommand> rel = stackalloc AnimationLayeredPoseCommand[1];
            rel[0] = AnimationLayeredPoseCommand.Release(inst.Entity);
            layerView.SubmitLayeredPoses(rel);
        }
        else if (poseView is { SupportsPoseSubmission: true })
        {
            Span<AnimationPoseCommand> rel = stackalloc AnimationPoseCommand[1];
            rel[0] = AnimationPoseCommand.Release(inst.Entity);
            poseView.SubmitPoses(rel);
        }
        inst.PoseControlActive = false;
        inst.PoseControlLayered = false;
        ClearBlendFrom(inst);
        SyncDirectPlaybackPhase(inst, context);
    }

    private static void SyncDirectPlaybackPhase(AnimatorInstance inst, IGameContext context)
    {
        if (!inst.Started || inst.UsesPoseSubmission) return;
        if (inst.ClipBindingStates[inst.CurrentState] != AnimationClipBindingStatus.Bound) return;
        AnimationStateDef state = inst.Graph.StateArray[inst.CurrentState];
        if (state.MotionKind != AnimationMotionKind.SingleClip) return;
        Span<AnimationPlayCommand> cmd = stackalloc AnimationPlayCommand[1];
        cmd[0] = new AnimationPlayCommand(
            inst.Entity,
            inst.ClipIndices[inst.CurrentState],
            MathF.Max(0.0f, inst.StateTimeSeconds),
            state.Speed,
            0.0f,
            state.Loop,
            RestartIfSameClip: true);
        context.Animations.PlayBatch(cmd);
    }

    private void StepInstance(
        AnimatorInstance inst, IGameContext context, IAnimationPoseView? poseView, IAnimationLayerView? layerView,
        IAnimationCatalogVersionView? versionView, ulong catalogVersion, float dt, AnimatorTraceRecorder? recorder)
    {
        AnimationGraph graph = inst.Graph;
        bool catalogChanged = !inst.ClipBindingsResolved
            || (versionView is not null
                ? catalogVersion != inst.LastObservedCatalogVersion
                : context.Animations.GetClipCount(inst.Entity) != inst.LastObservedClipCount);
        bool currentBecameBound = false;
        bool currentClipReplaced = false;
        if (catalogChanged)
        {
            ResolveClipBindings(inst, context.Animations, catalogVersion, out currentBecameBound, out currentClipReplaced);
        }

        // Release native pose ownership and synchronize phase before evaluating transitions or advancing clocks (R02).
        ReleasePoseControlAndSyncIfNeeded(inst, context, poseView, layerView);

        bool trace = recorder is not null && recorder.Accepts(inst.Entity);
        List<AnimationEvent>? traceEvents = trace ? new List<AnimationEvent>() : null;
        List<AnimationCandidateEval>? traceCandidates = trace ? new List<AnimationCandidateEval>() : null;
        int fromState = inst.Started ? inst.CurrentState : -1;
        bool transitioned = false;
        int winningTransitionIndex = -1;
        float blendUsed = 0.0f;

        if (!inst.Started)
        {
            int initial = inst.ForcedState >= 0 ? inst.ForcedState : inst.CurrentState;
            if (inst.ClipBindingStates[initial] == AnimationClipBindingStatus.Bound)
            {
                inst.ForcedState = -1;
                inst.Started = true;
                EnterState(inst, context, fromState: -1, toState: initial, blendDuration: 0.0f, traceEvents);
                AdvanceClockAndEmitEvents(inst, context, dt, traceEvents);
                AdvanceOverlaySlot(inst, context, dt, traceEvents);
                ReleasePoseControlAndSyncIfNeeded(inst, context, poseView, layerView);
                QueuePoseCommandIfNeeded(inst);
            }
            RecordTraceIfNeeded(recorder, trace, context.TickCount, inst, fromState, transitioned: false,
                winningTransitionIndex: -1, blendUsed: 0.0f, traceEvents, traceCandidates);
            return;
        }

        if (currentBecameBound)
        {
            AnimationStateDef reboundState = graph.StateArray[inst.CurrentState];
            inst.StateTimeSeconds = 0.0f;
            inst.SharedPhase = 0.0f;
            inst.CompletedLoops = 0;
            inst.Playing = true;
            inst.EffectiveDurationSeconds = reboundState.MotionKind == AnimationMotionKind.Blend1D
                ? ComputeBlend1DEffectiveDuration(inst, inst.CurrentState)
                : inst.ClipDurations[inst.CurrentState];
            if (reboundState.MotionKind == AnimationMotionKind.SingleClip && !inst.UsesPoseSubmission)
                PlaySingleClipByIndex(inst, context, inst.CurrentState, 0.0f);
            EmitStateEventsInRange(inst, context, inst.CurrentState, minInclusive: 0.0f, maxInclusive: 0.0f, includeMin: true, traceEvents);
        }
        else if (currentClipReplaced)
        {
            AnimationStateDef replacedState = graph.StateArray[inst.CurrentState];
            if (replacedState.MotionKind == AnimationMotionKind.Blend1D)
            {
                inst.EffectiveDurationSeconds = ComputeBlend1DEffectiveDuration(inst, inst.CurrentState);
                inst.StateTimeSeconds = inst.SharedPhase * inst.EffectiveDurationSeconds;
            }
            else
            {
                float newDur = inst.ClipDurations[inst.CurrentState];
                inst.EffectiveDurationSeconds = newDur;
                inst.StateTimeSeconds = newDur > 0.0f ? Math.Clamp(inst.StateTimeSeconds, 0.0f, newDur) : 0.0f;
                if (inst.Playing) SyncDirectPlaybackPhase(inst, context);
            }
        }

        if (inst.ForcedState >= 0)
        {
            int target = inst.ForcedState;
            float blend = inst.ForcedBlend;
            inst.ForcedState = -1;
            int prev = inst.CurrentState;
            transitioned = true;
            blendUsed = blend;
            EnterState(inst, context, prev, target, blend, traceEvents);
            AdvanceClockAndEmitEvents(inst, context, dt, traceEvents);
            AdvanceOverlaySlot(inst, context, dt, traceEvents);
            ReleasePoseControlAndSyncIfNeeded(inst, context, poseView, layerView);
            QueuePoseCommandIfNeeded(inst);
            RecordTraceIfNeeded(recorder, trace, context.TickCount, inst, prev, transitioned,
                winningTransitionIndex: -1, blendUsed, traceEvents, traceCandidates);
            return;
        }

        AnimationStateDef curStateDef = graph.StateArray[inst.CurrentState];
        float curNorm;
        if (curStateDef.MotionKind == AnimationMotionKind.Blend1D)
        {
            curNorm = inst.SharedPhase;
        }
        else
        {
            float curDur = inst.ClipDurations[inst.CurrentState];
            curNorm = curDur > 0.0f ? Math.Clamp(inst.StateTimeSeconds / curDur, 0.0f, 1.0f) : 1.0f;
        }
        float curTotalNorm = inst.CompletedLoops + curNorm;

        // Evaluate AnyState transitions first, then current-state transitions (at most 1 transition/tick).
        AnimationTransitionDef? chosen;
        if (!trace)
        {
            chosen = FindMatchingTransition(inst, graph.AnyTransitions, curTotalNorm);
            if (chosen is null)
                chosen = FindMatchingTransition(inst, graph.StateTransitions[inst.CurrentState], curTotalNorm);
        }
        else
        {
            chosen = EvaluateTransitionsWithTrace(inst, curTotalNorm, traceCandidates!, out winningTransitionIndex);
        }

        if (chosen is not null)
        {
            ConsumeTriggers(inst, chosen);
            int prev = inst.CurrentState;
            transitioned = true;
            blendUsed = chosen.BlendDurationSeconds;
            EnterState(inst, context, prev, chosen.ToStateIndex, chosen.BlendDurationSeconds, traceEvents);
            AdvanceClockAndEmitEvents(inst, context, dt, traceEvents);
            AdvanceOverlaySlot(inst, context, dt, traceEvents);
            ReleasePoseControlAndSyncIfNeeded(inst, context, poseView, layerView);
            QueuePoseCommandIfNeeded(inst);
            RecordTraceIfNeeded(recorder, trace, context.TickCount, inst, prev, transitioned,
                winningTransitionIndex, blendUsed, traceEvents, traceCandidates);
            return;
        }

        AdvanceClockAndEmitEvents(inst, context, dt, traceEvents);
        AdvanceOverlaySlot(inst, context, dt, traceEvents);
        ReleasePoseControlAndSyncIfNeeded(inst, context, poseView, layerView);
        QueuePoseCommandIfNeeded(inst);
        RecordTraceIfNeeded(recorder, trace, context.TickCount, inst, fromState, transitioned: false,
            winningTransitionIndex: -1, blendUsed: 0.0f, traceEvents, traceCandidates);
    }

    private static void RecordTraceIfNeeded(
        AnimatorTraceRecorder? recorder, bool trace, ulong tick, AnimatorInstance inst,
        int fromState, bool transitioned, int winningTransitionIndex, float blendUsed,
        List<AnimationEvent>? events, List<AnimationCandidateEval>? candidates)
    {
        if (!trace || recorder is null) return;
        AnimationStateDef st = inst.Graph.StateArray[inst.CurrentState];
        float dur = st.MotionKind == AnimationMotionKind.Blend1D ? inst.EffectiveDurationSeconds : inst.ClipDurations[inst.CurrentState];
        float norm = st.MotionKind == AnimationMotionKind.Blend1D
            ? inst.SharedPhase
            : (dur > 0.0f ? Math.Clamp(inst.StateTimeSeconds / dur, 0.0f, 1.0f) : 0.0f);
        recorder.Record(new AnimatorTickTraceEntry(
            tick, inst.Entity, Active: true, inst.ClipBindingStates[inst.CurrentState],
            fromState, inst.CurrentState, transitioned, winningTransitionIndex,
            inst.StateTimeSeconds, norm, inst.CompletedLoops, dur, blendUsed,
            events is { Count: > 0 } ? events.ToArray() : Array.Empty<AnimationEvent>(),
            candidates is { Count: > 0 } ? candidates.ToArray() : Array.Empty<AnimationCandidateEval>(),
            inst.OverlayActive, inst.OverlayCurrentWeight,
            inst.OverlayActive ? inst.OverlayClipName : null,
            inst.LastOverlayReason));
    }

    private void ResolveClipBindings(
        AnimatorInstance inst, IAnimationView anims, ulong catalogVersion,
        out bool currentBecameBound, out bool currentClipReplaced)
    {
        currentBecameBound = false;
        currentClipReplaced = false;
        AnimationStateDef[] states = inst.Graph.StateArray;
        int curState = inst.CurrentState;
        AnimationClipBindingStatus prevCurStatus = inst.ClipBindingStates[curState];
        uint prevCurClip = inst.ClipIndices[curState];
        float prevCurDur = inst.ClipDurations[curState];
        bool hadPreviousBind = inst.ClipBindingsResolved;

        uint clipCount = anims.GetClipCount(inst.Entity);
        inst.LastObservedClipCount = clipCount;
        inst.LastObservedCatalogVersion = catalogVersion;
        if (clipCount == 0u)
        {
            for (int s = 0; s < states.Length; ++s)
            {
                inst.ClipDurations[s] = 0.0f;
                inst.ClipBindingStates[s] = AnimationClipBindingStatus.Unbound;
            }
            inst.ClipBindingsResolved = false;
            return;
        }

        bool anyClipHasId = false;
        for (uint c = 0; c < clipCount; ++c)
        {
            if (!string.IsNullOrEmpty(anims.GetClipInfo(inst.Entity, c).ClipId))
            {
                anyClipHasId = true;
                break;
            }
        }

        // Spec 0303 R3 / ADR 0338 D1: resolve once on attach/catalog change by (SourceGuid, ClipId) -> unique ClipId -> unique ClipName (legacy).
        AnimationClipBindingStatus ResolveSingleClip(
            int stateIdx, string stateName, string clipName, string clipId, string sourceGuid, AnimationClipBindingStatus prevStateStatus,
            out uint clipIdx, out float duration)
        {
            int matches = 0;
            uint matchedIndex = 0u;
            float matchedDuration = 0.0f;
            List<float>? candidateDurations = null;

            void RecordMatch(uint idx, AnimationClipInfo info)
            {
                matches++;
                float d = info.DurationSeconds > 0.0f ? info.DurationSeconds : 0.0f;
                if (matches == 1)
                {
                    matchedIndex = idx;
                    matchedDuration = d;
                }
                else
                {
                    candidateDurations ??= new List<float> { matchedDuration };
                    candidateDurations.Add(d);
                }
            }

            bool matchedByIdentity = false;
            if (!string.IsNullOrEmpty(clipId) && anyClipHasId)
            {
                matchedByIdentity = true;
                if (!string.IsNullOrEmpty(sourceGuid))
                {
                    for (uint c = 0; c < clipCount; ++c)
                    {
                        AnimationClipInfo info = anims.GetClipInfo(inst.Entity, c);
                        if (string.Equals(clipId, info.ClipId, StringComparison.Ordinal) &&
                            string.Equals(sourceGuid, info.SourceGuid, StringComparison.Ordinal))
                        {
                            RecordMatch(c, info);
                        }
                    }
                }
                if (matches == 0)
                {
                    for (uint c = 0; c < clipCount; ++c)
                    {
                        AnimationClipInfo info = anims.GetClipInfo(inst.Entity, c);
                        if (!string.Equals(clipId, info.ClipId, StringComparison.Ordinal)) continue;
                        if (!string.IsNullOrEmpty(sourceGuid) && !string.IsNullOrEmpty(info.SourceGuid)) continue;
                        RecordMatch(c, info);
                    }
                }
            }

            if (!matchedByIdentity)
            {
                for (uint c = 0; c < clipCount; ++c)
                {
                    AnimationClipInfo info = anims.GetClipInfo(inst.Entity, c);
                    if (!string.Equals(clipName, info.Name, StringComparison.Ordinal)) continue;
                    RecordMatch(c, info);
                }
            }

            if (matches == 1)
            {
                clipIdx = matchedIndex;
                duration = matchedDuration;
                return AnimationClipBindingStatus.Bound;
            }
            clipIdx = 0u;
            duration = 0.0f;
            AnimationClipBindingStatus status = matches == 0 ? AnimationClipBindingStatus.Missing : AnimationClipBindingStatus.Ambiguous;
            if (status != prevStateStatus)
            {
                string label = !string.IsNullOrEmpty(clipId) && string.IsNullOrEmpty(clipName) ? clipId : clipName;
                var diag = new AnimationBindingDiagnostic(
                    inst.Entity, stateIdx, stateName, label, status, matches,
                    candidateDurations?.ToArray());
                _bindingDiagnostics.Add(diag);
                OnBindingDiagnostic?.Invoke(diag);
            }
            return status;
        }

        bool blendChildChanged = false;
        for (int s = 0; s < states.Length; ++s)
        {
            AnimationStateDef st = states[s];
            AnimationClipBindingStatus prevSt = inst.ClipBindingStates[s];
            if (st.MotionKind == AnimationMotionKind.Blend1D && st.Blend1D is not null)
            {
                AnimationClipBindingStatus worst = AnimationClipBindingStatus.Bound;
                for (int c = 0; c < st.Blend1D.Children.Count; ++c)
                {
                    uint prevCi = inst.ChildClipIndices[s][c];
                    float prevCd = inst.ChildClipDurations[s][c];
                    AnimationBlend1DChild child = st.Blend1D.Children[c];
                    AnimationClipBindingStatus cst = ResolveSingleClip(
                        s, st.Name, child.ClipName, child.ClipId, child.SourceGuid, prevSt,
                        out inst.ChildClipIndices[s][c], out inst.ChildClipDurations[s][c]);
                    if (cst != AnimationClipBindingStatus.Bound) worst = cst;
                    if (s == curState && (inst.ChildClipIndices[s][c] != prevCi || MathF.Abs(inst.ChildClipDurations[s][c] - prevCd) > 1e-6f))
                        blendChildChanged = true;
                }
                inst.ClipIndices[s] = inst.ChildClipIndices[s][0];
                inst.ClipDurations[s] = inst.ChildClipDurations[s][0];
                inst.ClipBindingStates[s] = worst;
            }
            else
            {
                inst.ClipBindingStates[s] = ResolveSingleClip(
                    s, st.Name, st.ClipName, st.ClipId, st.SourceGuid, prevSt, out inst.ClipIndices[s], out inst.ClipDurations[s]);
            }
        }
        inst.ClipBindingsResolved = true;
        if (hadPreviousBind && inst.OverlayActive) inst.OverlayClipResolved = false;

        if (inst.Started && inst.ClipBindingStates[curState] == AnimationClipBindingStatus.Bound)
        {
            if (prevCurStatus != AnimationClipBindingStatus.Bound)
                currentBecameBound = true;
            else if (inst.ClipIndices[curState] != prevCurClip ||
                     MathF.Abs(inst.ClipDurations[curState] - prevCurDur) > 1e-6f ||
                     blendChildChanged)
                currentClipReplaced = true;
        }
    }

    private static void ClearBlendFrom(AnimatorInstance inst)
    {
        inst.HasBlendFrom = false;
        inst.HasFrozenBlendFrom = false;
        inst.FrozenFromSampleCount = 0;
        inst.BlendElapsedSeconds = 0.0f;
        inst.BlendDurationSeconds = 0.0f;
    }

    private static void CaptureFrozenBlendSnapshot(AnimatorInstance inst, int toState)
    {
        Span<AnimationPoseSample> current = stackalloc AnimationPoseSample[AnimationPoseCommand.MaxSamples];
        int count = CollectBlendedPoseSamples(inst, current);
        int targetSlots = inst.Graph.StateArray[toState].MotionKind == AnimationMotionKind.Blend1D ? 2 : 1;
        int maxFrozen = Math.Max(1, AnimationPoseCommand.MaxSamples - targetSlots);

        if (count > maxFrozen)
        {
            for (int i = 1; i < count; ++i)
            {
                AnimationPoseSample key = current[i];
                int j = i - 1;
                while (j >= 0 && current[j].Weight < key.Weight)
                {
                    current[j + 1] = current[j];
                    --j;
                }
                current[j + 1] = key;
            }
            count = maxFrozen;
        }

        float weightSum = 0.0f;
        for (int i = 0; i < count; ++i) weightSum += current[i].Weight;
        if (count == 0 || weightSum <= 1e-6f)
        {
            inst.HasFrozenBlendFrom = false;
            inst.FrozenFromSampleCount = 0;
            return;
        }

        float inv = 1.0f / weightSum;
        inst.HasFrozenBlendFrom = true;
        inst.FrozenFromSampleCount = count;
        inst.FrozenFrom0 = count > 0 ? current[0] with { Weight = current[0].Weight * inv } : default;
        inst.FrozenFrom1 = count > 1 ? current[1] with { Weight = current[1].Weight * inv } : default;
        inst.FrozenFrom2 = count > 2 ? current[2] with { Weight = current[2].Weight * inv } : default;
        inst.FrozenFrom3 = count > 3 ? current[3] with { Weight = current[3].Weight * inv } : default;
    }

    private void EnterState(
        AnimatorInstance inst, IGameContext context, int fromState, int toState, float blendDuration,
        List<AnimationEvent>? traceEvents)
    {
        if (inst.UsesPoseSubmission)
        {
            if (fromState >= 0 && blendDuration > 0.0f)
            {
                bool midActiveBlend = inst.HasBlendFrom && inst.BlendDurationSeconds > 0.0f &&
                                      inst.BlendElapsedSeconds < inst.BlendDurationSeconds;
                if (midActiveBlend)
                {
                    CaptureFrozenBlendSnapshot(inst, toState);
                    inst.HasBlendFrom = inst.FrozenFromSampleCount > 0;
                    inst.PrevState = fromState;
                    inst.BlendElapsedSeconds = 0.0f;
                    inst.BlendDurationSeconds = inst.HasBlendFrom ? blendDuration : 0.0f;
                }
                else
                {
                    inst.HasFrozenBlendFrom = false;
                    inst.FrozenFromSampleCount = 0;
                    inst.HasBlendFrom = true;
                    inst.PrevState = fromState;
                    inst.PrevStateTimeSeconds = inst.StateTimeSeconds;
                    inst.PrevSharedPhase = inst.SharedPhase;
                    inst.BlendElapsedSeconds = 0.0f;
                    inst.BlendDurationSeconds = blendDuration;
                }
            }
            else
            {
                ClearBlendFrom(inst);
            }
        }

        inst.CurrentState = toState;
        inst.StateTimeSeconds = 0.0f;
        inst.SharedPhase = 0.0f;
        inst.CompletedLoops = 0;
        bool bound = inst.ClipBindingStates[toState] == AnimationClipBindingStatus.Bound;
        inst.Playing = bound;
        AnimationStateDef state = inst.Graph.StateArray[toState];
        if (state.CancelsOverlay && inst.OverlayActive)
        {
            if (!inst.OverlayCancelling)
            {
                var ev = new AnimationOverlayEndedEvent(
                    inst.Entity, inst.OverlaySerial, AnimationSlotCompletionReason.CancelledByFullBodyState);
                inst.LastOverlayReason = AnimationSlotCompletionReason.CancelledByFullBodyState;
                context.Events.Publish(in ev);
                OnOverlayEnded?.Invoke(ev);
            }
            ClearOverlayState(inst);
        }
        if (state.MotionKind == AnimationMotionKind.Blend1D)
        {
            inst.EffectiveDurationSeconds = ComputeBlend1DEffectiveDuration(inst, toState);
        }
        else
        {
            inst.EffectiveDurationSeconds = inst.ClipDurations[toState];
            if (bound && !inst.UsesPoseSubmission)
                PlaySingleClipByIndex(inst, context, toState, blendDuration);
        }

        if (fromState >= 0)
        {
            var changed = new AnimationStateChangedEvent(inst.Entity, fromState, toState);
            context.Events.Publish(in changed);
        }
        if (bound)
            EmitStateEventsInRange(inst, context, toState, minInclusive: 0.0f, maxInclusive: 0.0f, includeMin: true, traceEvents);
    }

    private static void PlaySingleClipByIndex(
        AnimatorInstance inst, IGameContext context, int stateIndex, float blendDurationSeconds)
    {
        AnimationStateDef state = inst.Graph.StateArray[stateIndex];
        Span<AnimationPlayCommand> cmd = stackalloc AnimationPlayCommand[1];
        cmd[0] = new AnimationPlayCommand(
            inst.Entity,
            inst.ClipIndices[stateIndex],
            0.0f,
            state.Speed,
            blendDurationSeconds,
            state.Loop,
            RestartIfSameClip: true);
        context.Animations.PlayBatch(cmd);
    }

    private static void AdvanceClockAndEmitEvents(
        AnimatorInstance inst, IGameContext context, float dt, List<AnimationEvent>? traceEvents)
    {
        if (dt <= 0.0f) return;
        if (inst.ClipBindingStates[inst.CurrentState] != AnimationClipBindingStatus.Bound) return;

        // Continue advancing active crossfades even after a short non-looping target clamps at its end frame (R01).
        if (inst.HasBlendFrom && inst.BlendDurationSeconds > 0.0f)
        {
            if (!inst.HasFrozenBlendFrom) AdvanceBlendSourceClock(inst, dt);
            inst.BlendElapsedSeconds += dt;
            if (inst.BlendElapsedSeconds >= inst.BlendDurationSeconds)
            {
                ClearBlendFrom(inst);
            }
        }

        if (!inst.Playing) return;

        AnimationStateDef state = inst.Graph.StateArray[inst.CurrentState];
        if (state.MotionKind == AnimationMotionKind.Blend1D && state.Blend1D is not null)
        {
            AdvanceBlend1DClockAndEmitEvents(inst, context, state, dt, traceEvents);
            return;
        }

        float dur = inst.ClipDurations[inst.CurrentState];
        if (dur <= 0.0f || state.Speed <= 0.0f) return;

        float prevTime = inst.StateTimeSeconds;
        float prevNorm = Math.Clamp(prevTime / dur, 0.0f, 1.0f);
        float nextTime = prevTime + dt * state.Speed;

        if (state.Loop)
        {
            if (nextTime < dur)
            {
                inst.StateTimeSeconds = nextTime;
                float currNorm = Math.Clamp(nextTime / dur, 0.0f, 1.0f);
                EmitEventsInRange(inst, context, inst.CurrentState, prevNorm, currNorm, includeMin: false, traceEvents);
            }
            else
            {
                // Multi-loop wrap: fire tail (prevNorm, 1], every full cycle [0, 1], and final head [0, currNorm] (Spec 0271 R2).
                int wraps = (int)Math.Floor((double)nextTime / dur);
                if (wraps < 1) wraps = 1;
                double wrapped = nextTime - wraps * (double)dur;
                if (wrapped < 0.0) wrapped = 0.0;
                if (wrapped >= dur)
                {
                    wrapped = 0.0;
                    wraps++;
                }

                EmitEventsInRange(inst, context, inst.CurrentState, prevNorm, 1.0f, includeMin: false, traceEvents);
                int fullCycles = Math.Min(wraps - 1, 1024);
                for (int k = 0; k < fullCycles; ++k)
                    EmitEventsInRange(inst, context, inst.CurrentState, 0.0f, 1.0f, includeMin: true, traceEvents);

                inst.CompletedLoops += wraps;
                inst.StateTimeSeconds = (float)wrapped;
                float currNorm = Math.Clamp(inst.StateTimeSeconds / dur, 0.0f, 1.0f);
                EmitEventsInRange(inst, context, inst.CurrentState, 0.0f, currNorm, includeMin: true, traceEvents);
            }
        }
        else
        {
            if (nextTime >= dur)
            {
                inst.StateTimeSeconds = dur;
                inst.Playing = false;
                EmitEventsInRange(inst, context, inst.CurrentState, prevNorm, 1.0f, includeMin: false, traceEvents);
            }
            else
            {
                inst.StateTimeSeconds = nextTime;
                float currNorm = Math.Clamp(nextTime / dur, 0.0f, 1.0f);
                EmitEventsInRange(inst, context, inst.CurrentState, prevNorm, currNorm, includeMin: false, traceEvents);
            }
        }
    }

    private static float ComputeBlend1DEffectiveDuration(AnimatorInstance inst, int stateIndex)
    {
        AnimationBlend1DDef? b = inst.Graph.StateArray[stateIndex].Blend1D;
        if (b is null) return inst.ClipDurations[stateIndex];
        float pv = inst.FloatParams[b.Parameter.Index];
        int active = AnimationBlend1DMath.Evaluate(b.Children, pv, out int i0, out float w0, out int i1, out float w1);
        float d0 = inst.ChildClipDurations[stateIndex][i0] / b.Children[i0].TimeScale;
        if (active == 1) return d0 > 1e-6f ? d0 : 1.0f;
        float d1 = inst.ChildClipDurations[stateIndex][i1] / b.Children[i1].TimeScale;
        float eff = w0 * d0 + w1 * d1;
        return eff > 1e-6f ? eff : 1.0f;
    }

    private static void AdvanceBlendSourceClock(AnimatorInstance inst, float dt)
    {
        AnimationStateDef prev = inst.Graph.StateArray[inst.PrevState];
        if (prev.Speed <= 0.0f) return;
        if (prev.MotionKind == AnimationMotionKind.Blend1D)
        {
            float eff = ComputeBlend1DEffectiveDuration(inst, inst.PrevState);
            if (eff <= 1e-6f) return;
            float nextPhase = inst.PrevSharedPhase + (dt * prev.Speed) / eff;
            inst.PrevSharedPhase = prev.Loop ? AnimationBlend1DMath.Wrap01(nextPhase) : Math.Clamp(nextPhase, 0.0f, 1.0f);
            inst.PrevStateTimeSeconds = inst.PrevSharedPhase * eff;
        }
        else
        {
            float dur = inst.ClipDurations[inst.PrevState];
            if (dur <= 1e-6f) return;
            float next = inst.PrevStateTimeSeconds + dt * prev.Speed;
            inst.PrevStateTimeSeconds = prev.Loop
                ? (next % dur < 0.0f ? (next % dur) + dur : next % dur)
                : Math.Clamp(next, 0.0f, dur);
        }
    }

    private static void AdvanceBlend1DClockAndEmitEvents(
        AnimatorInstance inst, IGameContext context, AnimationStateDef state, float dt, List<AnimationEvent>? traceEvents)
    {
        float effDur = ComputeBlend1DEffectiveDuration(inst, inst.CurrentState);
        inst.EffectiveDurationSeconds = effDur;
        if (effDur <= 1e-6f || state.Speed <= 0.0f) return;

        float prevPhase = inst.SharedPhase;
        float nextPhase = prevPhase + (dt * state.Speed) / effDur;

        if (state.Loop)
        {
            if (nextPhase < 1.0f)
            {
                inst.SharedPhase = nextPhase;
                inst.StateTimeSeconds = nextPhase * effDur;
                EmitStateEventsInRange(inst, context, inst.CurrentState, prevPhase, nextPhase, includeMin: false, traceEvents);
            }
            else
            {
                int wraps = Math.Max(1, (int)Math.Floor((double)nextPhase));
                double wrapped = nextPhase - wraps;
                if (wrapped < 0.0) wrapped = 0.0;
                if (wrapped >= 1.0) { wrapped = 0.0; wraps++; }

                EmitStateEventsInRange(inst, context, inst.CurrentState, prevPhase, 1.0f, includeMin: false, traceEvents);
                int fullCycles = Math.Min(wraps - 1, 1024);
                for (int k = 0; k < fullCycles; ++k)
                    EmitStateEventsInRange(inst, context, inst.CurrentState, 0.0f, 1.0f, includeMin: true, traceEvents);

                inst.CompletedLoops += wraps;
                inst.SharedPhase = (float)wrapped;
                inst.StateTimeSeconds = inst.SharedPhase * effDur;
                EmitStateEventsInRange(inst, context, inst.CurrentState, 0.0f, inst.SharedPhase, includeMin: true, traceEvents);
            }
        }
        else if (nextPhase >= 1.0f)
        {
            inst.SharedPhase = 1.0f;
            inst.StateTimeSeconds = effDur;
            inst.Playing = false;
            EmitStateEventsInRange(inst, context, inst.CurrentState, prevPhase, 1.0f, includeMin: false, traceEvents);
        }
        else
        {
            inst.SharedPhase = nextPhase;
            inst.StateTimeSeconds = nextPhase * effDur;
            EmitStateEventsInRange(inst, context, inst.CurrentState, prevPhase, nextPhase, includeMin: false, traceEvents);
        }
    }

    private static void EmitStateEventsInRange(
        AnimatorInstance inst, IGameContext context, int stateIndex, float minInclusive, float maxInclusive,
        bool includeMin, List<AnimationEvent>? traceEvents)
    {
        AnimationStateDef state = inst.Graph.StateArray[stateIndex];
        if (state.MotionKind == AnimationMotionKind.Blend1D && state.Blend1D is { EventSource: AnimationEventSourceMode.DominantChildOnly } b)
        {
            float pv = inst.FloatParams[b.Parameter.Index];
            int active = AnimationBlend1DMath.Evaluate(b.Children, pv, out int i0, out float w0, out int i1, out float w1);
            int dom = (active == 1 || w0 >= w1) ? i0 : i1;
            IReadOnlyList<AnimationTimelineEventDef>? domEvents = b.Children[dom].Events;
            if (domEvents is { Count: > 0 })
            {
                for (int i = 0; i < domEvents.Count; ++i)
                {
                    float nt = domEvents[i].NormalizedTime;
                    bool afterMin = includeMin ? nt >= minInclusive : nt > minInclusive;
                    if (afterMin && nt <= maxInclusive)
                    {
                        var ev = new AnimationEvent(inst.Entity, stateIndex, domEvents[i].EventId, domEvents[i].Payload);
                        context.Events.Publish(in ev);
                        traceEvents?.Add(ev);
                    }
                }
            }
            return;
        }
        EmitEventsInRange(inst, context, stateIndex, minInclusive, maxInclusive, includeMin, traceEvents);
    }

    private void FlushPendingOverlayEnded(IGameContext context)
    {
        if (_pendingOverlayEnded.Count == 0) return;
        for (int i = 0; i < _pendingOverlayEnded.Count; ++i)
        {
            AnimationOverlayEndedEvent ev = _pendingOverlayEnded[i];
            context.Events.Publish(in ev);
            if (ev.Reason == AnimationSlotCompletionReason.Completed) OnOverlayCompleted?.Invoke(ev);
            OnOverlayEnded?.Invoke(ev);
        }
        _pendingOverlayEnded.Clear();
    }

    private void RegisterLayerResourcesOnce(
        AnimatorInstance inst, IAnimationView anims, IAnimationLayerView layerView, ulong catalogVersion)
    {
        uint clipCount = anims.GetClipCount(inst.Entity);
        uint jointCount = clipCount > 0u ? anims.GetClipInfo(inst.Entity, 0u).JointCount : 0u;
        AnimationJointInfo[]? joints = null;
        if (jointCount > 0u)
        {
            try
            {
                joints = new AnimationJointInfo[jointCount];
                for (uint j = 0; j < jointCount; ++j) joints[j] = layerView.GetJointInfo(inst.Entity, j);
            }
            catch
            {
                joints = null;
            }
        }

        if (inst.Graph.BoneMaskArray.Length > 0)
        {
            inst.MaskIdsByName ??= new Dictionary<string, uint>(StringComparer.Ordinal);
            foreach (AnimationBoneMaskDef mask in inst.Graph.BoneMaskArray)
            {
                bool hasNameRules = !string.IsNullOrEmpty(mask.RootBone) || (mask.BoneWeightOverrides is { Count: > 0 });
                // Prefer live runtime skeleton bone-name resolution over compile-time joint index arrays (N04).
                float[]? weights = (joints is not null && hasNameRules)
                    ? BuildMaskWeightsFromJoints(joints, mask)
                    : mask.PrecomputedWeights ?? (joints is not null ? BuildMaskWeightsFromJoints(joints, mask) : null);
                if (weights is { Length: > 0 })
                {
                    if (!inst.MaskIdsByName.TryGetValue(mask.Name, out uint id))
                    {
                        id = _nextBoneMaskId++;
                        inst.MaskIdsByName[mask.Name] = id;
                    }
                    layerView.SetBoneMask(id, weights);
                }
            }
        }

        foreach (AnimationSocketDef sock in inst.Graph.SocketArray)
        {
            int jIdx = -1;
            if (joints is not null && !string.IsNullOrEmpty(sock.BoneName))
            {
                // Always remap sockets by live runtime bone name/path when skeleton metadata is available (N04).
                jIdx = FindJointIndexByNameOrPath(joints, sock.BoneName);
            }
            else
            {
                jIdx = sock.JointIndex;
            }
            if (jIdx >= 0)
            {
                layerView.SetSocket(new AnimationSocketDesc(
                    inst.Entity, sock.Name, (uint)jIdx,
                    sock.LocalPosX, sock.LocalPosY, sock.LocalPosZ,
                    sock.LocalRotX, sock.LocalRotY, sock.LocalRotZ, sock.LocalRotW,
                    sock.LocalScaleX, sock.LocalScaleY, sock.LocalScaleZ));
            }
            else if (inst.LayerResourcesRegistered)
            {
                layerView.RemoveSocket(inst.Entity, sock.Name);
            }
        }
        inst.LastLayerCatalogVersion = catalogVersion;
        if (clipCount > 0u || (inst.Graph.BoneMaskArray.Length == 0 && inst.Graph.SocketArray.Length == 0))
            inst.LayerResourcesRegistered = true;
    }

    private static int FindJointIndexByNameOrPath(AnimationJointInfo[] joints, string boneNameOrPath)
    {
        if (string.IsNullOrEmpty(boneNameOrPath)) return -1;
        bool isPath = boneNameOrPath.IndexOf('/') >= 0;
        if (!isPath)
        {
            for (int j = 0; j < joints.Length; ++j)
                if (string.Equals(joints[j].Name, boneNameOrPath, StringComparison.Ordinal)) return j;
            return -1;
        }
        for (int j = 0; j < joints.Length; ++j)
            if (string.Equals(BuildJointPath(joints, j), boneNameOrPath, StringComparison.Ordinal)) return j;
        return -1;
    }

    private static string BuildJointPath(AnimationJointInfo[] joints, int index)
    {
        var chain = new List<string>(8);
        int cur = index;
        for (int hops = 0; hops < joints.Length && cur >= 0 && cur < joints.Length; ++hops)
        {
            chain.Add(joints[cur].Name);
            cur = joints[cur].ParentIndex;
        }
        chain.Reverse();
        return string.Join("/", chain);
    }

    private static float[] BuildMaskWeightsFromJoints(AnimationJointInfo[] joints, AnimationBoneMaskDef mask)
    {
        int n = joints.Length;
        var weights = new float[n];
        int rootIdx = FindJointIndexByNameOrPath(joints, mask.RootBone);
        var excluded = new bool[n];
        if (mask.ExcludeBones is not null)
        {
            for (int e = 0; e < mask.ExcludeBones.Count; ++e)
            {
                int exIdx = FindJointIndexByNameOrPath(joints, mask.ExcludeBones[e]);
                if (exIdx >= 0) excluded[exIdx] = true;
            }
        }
        float defW = Math.Clamp(mask.Weight, 0.0f, 1.0f);
        if (rootIdx >= 0 && defW > 0.0f)
        {
            if (!mask.IncludeSubtree)
            {
                if (!excluded[rootIdx]) weights[rootIdx] = defW;
            }
            else
            {
                for (int i = 0; i < n; ++i)
                {
                    int cur = i;
                    bool hitEx = false, hitRoot = false;
                    for (int hops = 0; hops < n && cur >= 0 && cur < n; ++hops)
                    {
                        if (excluded[cur]) { hitEx = true; break; }
                        if (cur == rootIdx) { hitRoot = true; break; }
                        cur = joints[cur].ParentIndex;
                    }
                    if (hitRoot && !hitEx) weights[i] = defW;
                }
            }
        }
        if (mask.BoneWeightOverrides is not null)
        {
            foreach ((string boneKey, float ov) in mask.BoneWeightOverrides)
            {
                int ovIdx = FindJointIndexByNameOrPath(joints, boneKey);
                if (ovIdx >= 0 && float.IsFinite(ov))
                    weights[ovIdx] = Math.Clamp(ov, 0.0f, 1.0f);
            }
        }
        return weights;
    }

    private void AdvanceOverlaySlot(AnimatorInstance inst, IGameContext context, float dt, List<AnimationEvent>? traceEvents)
    {
        if (!inst.OverlayActive) return;

        if (!inst.OverlayClipResolved)
        {
            uint clipCount = context.Animations.GetClipCount(inst.Entity);
            bool found = false;
            for (uint c = 0; c < clipCount; ++c)
            {
                AnimationClipInfo info = context.Animations.GetClipInfo(inst.Entity, c);
                if (string.Equals(info.Name, inst.OverlayClipName, StringComparison.Ordinal))
                {
                    inst.OverlayClipIndex = c;
                    inst.OverlayDurationSeconds = info.DurationSeconds > 0.0f ? info.DurationSeconds : 0.0f;
                    inst.OverlayClipResolved = true;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                if (!inst.OverlayCancelling)
                {
                    var ev = new AnimationOverlayEndedEvent(
                        inst.Entity, inst.OverlaySerial, AnimationSlotCompletionReason.CancelledByRequest);
                    inst.LastOverlayReason = AnimationSlotCompletionReason.CancelledByRequest;
                    context.Events.Publish(in ev);
                    OnOverlayEnded?.Invoke(ev);
                }
                ClearOverlayState(inst);
                return;
            }
        }

        if (inst.OverlayCancelling)
        {
            inst.OverlayCancelFadeElapsed += dt;
            if (inst.OverlayCancelFadeElapsed >= inst.OverlayCancelFadeDuration)
            {
                ClearOverlayState(inst);
            }
            else
            {
                float t = Math.Clamp(inst.OverlayCancelFadeElapsed / inst.OverlayCancelFadeDuration, 0.0f, 1.0f);
                inst.OverlayCurrentWeight = inst.OverlayCancelStartWeight * (1.0f - t);
            }
            return;
        }

        float dur = inst.OverlayDurationSeconds;
        if (dur <= 1e-6f)
        {
            CompleteOverlay(inst, context);
            return;
        }

        float prevTime = inst.OverlayTimeSeconds;
        float prevNorm = Math.Clamp(prevTime / dur, 0.0f, 1.0f);
        float nextTime = prevTime + dt * inst.OverlaySpeed;
        float currNorm = Math.Clamp(nextTime / dur, 0.0f, 1.0f);

        if (inst.OverlayEvents is { Length: > 0 } oEvs)
        {
            bool includeMin = prevTime == 0.0f;
            for (int i = 0; i < oEvs.Length; ++i)
            {
                float nt = oEvs[i].NormalizedTime;
                bool afterMin = includeMin ? nt >= prevNorm : nt > prevNorm;
                if (afterMin && nt <= currNorm)
                {
                    var ev = new AnimationEvent(inst.Entity, inst.CurrentState, oEvs[i].EventId, oEvs[i].Payload);
                    context.Events.Publish(in ev);
                    traceEvents?.Add(ev);
                }
            }
        }

        if (nextTime >= dur)
        {
            CompleteOverlay(inst, context);
            return;
        }

        inst.OverlayTimeSeconds = nextTime;
        float w = 1.0f;
        if (inst.OverlayBlendInSeconds > 1e-5f && nextTime < inst.OverlayBlendInSeconds)
            w = Math.Clamp(nextTime / inst.OverlayBlendInSeconds, 0.0f, 1.0f);
        float remaining = dur - nextTime;
        if (inst.OverlayBlendOutSeconds > 1e-5f && remaining < inst.OverlayBlendOutSeconds)
            w = MathF.Min(w, Math.Clamp(remaining / inst.OverlayBlendOutSeconds, 0.0f, 1.0f));
        inst.OverlayCurrentWeight = w;
    }

    private void CompleteOverlay(AnimatorInstance inst, IGameContext context)
    {
        var ev = new AnimationOverlayEndedEvent(
            inst.Entity, inst.OverlaySerial, AnimationSlotCompletionReason.Completed);
        inst.LastOverlayReason = AnimationSlotCompletionReason.Completed;
        ClearOverlayState(inst);
        context.Events.Publish(in ev);
        OnOverlayCompleted?.Invoke(ev);
        OnOverlayEnded?.Invoke(ev);
    }

    private static int CollectBlendedPoseSamples(AnimatorInstance inst, Span<AnimationPoseSample> buf)
    {
        int count = 0;
        float targetWeight = 1.0f;
        if (inst.HasBlendFrom && inst.BlendDurationSeconds > 0.0f)
        {
            float fade = Math.Clamp(inst.BlendElapsedSeconds / inst.BlendDurationSeconds, 0.0f, 1.0f);
            float fromWeight = 1.0f - fade;
            if (inst.HasFrozenBlendFrom && inst.FrozenFromSampleCount > 0)
            {
                targetWeight = fade;
                if (fromWeight > 1e-5f)
                {
                    for (int i = 0; i < inst.FrozenFromSampleCount && count < buf.Length; ++i)
                    {
                        AnimationPoseSample smp = i switch
                        {
                            0 => inst.FrozenFrom0,
                            1 => inst.FrozenFrom1,
                            2 => inst.FrozenFrom2,
                            _ => inst.FrozenFrom3,
                        };
                        float w = smp.Weight * fromWeight;
                        if (w > 1e-5f) buf[count++] = smp with { Weight = w };
                    }
                }
            }
            else if (inst.ClipBindingStates[inst.PrevState] == AnimationClipBindingStatus.Bound)
            {
                targetWeight = fade;
                if (fromWeight > 1e-5f)
                {
                    count += CollectStatePoseSamples(inst, inst.PrevState, inst.PrevStateTimeSeconds, inst.PrevSharedPhase, fromWeight, buf.Slice(count));
                }
            }
        }
        if (targetWeight > 1e-5f && count < buf.Length && inst.ClipBindingStates[inst.CurrentState] == AnimationClipBindingStatus.Bound)
        {
            count += CollectStatePoseSamples(inst, inst.CurrentState, inst.StateTimeSeconds, inst.SharedPhase, targetWeight, buf.Slice(count));
        }
        return count;
    }

    private void QueuePoseCommandIfNeeded(AnimatorInstance inst)
    {
        if (!inst.UsesPoseSubmission || inst.ClipBindingStates[inst.CurrentState] != AnimationClipBindingStatus.Bound) return;

        Span<AnimationPoseSample> buf = stackalloc AnimationPoseSample[AnimationPoseCommand.MaxSamples];
        int count = CollectBlendedPoseSamples(inst, buf);
        if (count == 0) return;

        inst.PoseControlActive = true;
        inst.PoseControlLayered = inst.UsesLayeredSubmission;

        if (inst.UsesLayeredSubmission)
        {
            if (_layeredBatchCount >= _layeredBatchScratch.Length)
                Array.Resize(ref _layeredBatchScratch, _layeredBatchScratch.Length * 2);

            int overlayCount = 0;
            uint maskId = 0u;
            float overlayWeight = 0.0f;
            AnimationPoseSample ov0 = default;
            if (inst.OverlayActive && inst.OverlayClipResolved && inst.OverlayCurrentWeight > 1e-5f)
            {
                overlayCount = 1;
                overlayWeight = inst.OverlayCurrentWeight;
                ov0 = new AnimationPoseSample(inst.OverlayClipIndex, inst.OverlayTimeSeconds, 1.0f, Loop: false);
                if (!string.IsNullOrEmpty(inst.OverlayMaskName) && inst.MaskIdsByName is not null &&
                    inst.MaskIdsByName.TryGetValue(inst.OverlayMaskName, out uint mid))
                {
                    maskId = mid;
                }
            }
            bool forceDyn = inst.ForceDynamicPath || count > 1 || overlayCount > 0 || inst.Graph.SocketArray.Length > 0;
            _layeredBatchScratch[_layeredBatchCount++] = new AnimationLayeredPoseCommand(
                inst.Entity,
                count,
                forceDyn,
                buf[0],
                count > 1 ? buf[1] : default,
                count > 2 ? buf[2] : default,
                count > 3 ? buf[3] : default,
                overlayCount,
                maskId,
                overlayWeight,
                ov0);
            return;
        }

        if (_poseBatchCount >= _poseBatchScratch.Length)
            Array.Resize(ref _poseBatchScratch, _poseBatchScratch.Length * 2);

        bool forceDynamic = inst.ForceDynamicPath || count > 1;
        _poseBatchScratch[_poseBatchCount++] = new AnimationPoseCommand(
            inst.Entity,
            count,
            forceDynamic,
            buf[0],
            count > 1 ? buf[1] : default,
            count > 2 ? buf[2] : default,
            count > 3 ? buf[3] : default);
    }

    private static int CollectStatePoseSamples(
        AnimatorInstance inst, int stateIndex, float stateTimeSeconds, float sharedPhase, float stateWeight,
        Span<AnimationPoseSample> dst)
    {
        if (dst.IsEmpty) return 0;
        AnimationStateDef st = inst.Graph.StateArray[stateIndex];
        if (st.MotionKind == AnimationMotionKind.Blend1D && st.Blend1D is not null)
        {
            float pv = inst.FloatParams[st.Blend1D.Parameter.Index];
            int active = AnimationBlend1DMath.Evaluate(st.Blend1D.Children, pv, out int i0, out float w0, out int i1, out float w1);
            int written = 0;
            AnimationBlend1DChild c0 = st.Blend1D.Children[i0];
            float d0 = inst.ChildClipDurations[stateIndex][i0];
            float p0 = st.Loop
                ? AnimationBlend1DMath.Wrap01(sharedPhase + c0.PhaseOffset)
                : Math.Clamp(sharedPhase + c0.PhaseOffset, 0.0f, 1.0f);
            float t0 = st.Blend1D.SyncNormalizedPhase
                ? p0 * d0
                : (st.Loop ? stateTimeSeconds * c0.TimeScale : Math.Clamp(stateTimeSeconds * c0.TimeScale, 0.0f, d0));
            dst[written++] = new AnimationPoseSample(inst.ChildClipIndices[stateIndex][i0], t0, w0 * stateWeight, st.Loop);
            if (active == 2 && dst.Length > 1)
            {
                AnimationBlend1DChild c1 = st.Blend1D.Children[i1];
                float d1 = inst.ChildClipDurations[stateIndex][i1];
                float p1 = st.Loop
                    ? AnimationBlend1DMath.Wrap01(sharedPhase + c1.PhaseOffset)
                    : Math.Clamp(sharedPhase + c1.PhaseOffset, 0.0f, 1.0f);
                float t1 = st.Blend1D.SyncNormalizedPhase
                    ? p1 * d1
                    : (st.Loop ? stateTimeSeconds * c1.TimeScale : Math.Clamp(stateTimeSeconds * c1.TimeScale, 0.0f, d1));
                dst[written++] = new AnimationPoseSample(inst.ChildClipIndices[stateIndex][i1], t1, w1 * stateWeight, st.Loop);
            }
            return written;
        }
        dst[0] = new AnimationPoseSample(inst.ClipIndices[stateIndex], stateTimeSeconds, stateWeight, st.Loop);
        return 1;
    }

    private static void EmitEventsInRange(
        AnimatorInstance inst, IGameContext context, int stateIndex, float minInclusive, float maxInclusive,
        bool includeMin, List<AnimationEvent>? traceEvents)
    {
        AnimationTimelineEventDef[] events = inst.Graph.StateEvents[stateIndex];
        for (int i = 0; i < events.Length; ++i)
        {
            float nt = events[i].NormalizedTime;
            bool afterMin = includeMin ? nt >= minInclusive : nt > minInclusive;
            if (afterMin && nt <= maxInclusive)
            {
                var ev = new AnimationEvent(inst.Entity, stateIndex, events[i].EventId, events[i].Payload);
                context.Events.Publish(in ev);
                traceEvents?.Add(ev);
            }
        }
    }

    private static AnimationTransitionDef? FindMatchingTransition(
        AnimatorInstance inst, AnimationTransitionDef[] candidates, float currentTotalNormalized)
    {
        for (int i = 0; i < candidates.Length; ++i)
        {
            AnimationTransitionDef t = candidates[i];
            if (!t.CanTransitionToSelf && t.ToStateIndex == inst.CurrentState) continue;
            if (t.HasExitTime && currentTotalNormalized < t.ExitTimeNormalized) continue;
            if (AreConditionsMet(inst, t)) return t;
        }
        return null;
    }

    private static AnimationTransitionDef? EvaluateTransitionsWithTrace(
        AnimatorInstance inst, float currentTotalNormalized, List<AnimationCandidateEval> outCandidates,
        out int winningIndex)
    {
        AnimationGraph graph = inst.Graph;
        AnimationTransitionDef? chosen = null;
        int winIdx = -1;
        int cursor = 0;

        void EvaluateGroup(AnimationTransitionDef[] group, int[] orders, bool isAny)
        {
            for (int i = 0; i < group.Length; ++i)
            {
                AnimationTransitionDef t = group[i];
                int idx = cursor++;
                AnimationConditionEval[] condEvals = EvaluateConditionsDetailed(inst, t, out bool condsPassed);
                AnimationTransitionRejectReason reason;
                if (chosen is not null)
                {
                    reason = AnimationTransitionRejectReason.PreemptedByHigherPriority;
                }
                else if (!t.CanTransitionToSelf && t.ToStateIndex == inst.CurrentState)
                {
                    reason = AnimationTransitionRejectReason.SelfTransitionDisabled;
                }
                else if (t.HasExitTime && currentTotalNormalized < t.ExitTimeNormalized)
                {
                    reason = AnimationTransitionRejectReason.ExitTimeNotReached;
                }
                else if (!condsPassed)
                {
                    reason = AnimationTransitionRejectReason.ConditionFailed;
                }
                else
                {
                    reason = AnimationTransitionRejectReason.None;
                    chosen = t;
                    winIdx = idx;
                }

                outCandidates.Add(new AnimationCandidateEval(
                    idx, isAny, t.FromStateIndex, t.ToStateIndex, t.Priority, orders[i],
                    t.HasExitTime, t.ExitTimeNormalized, currentTotalNormalized, reason, condEvals));
            }
        }

        EvaluateGroup(graph.AnyTransitions, graph.AnyTransitionOrders, isAny: true);
        EvaluateGroup(graph.StateTransitions[inst.CurrentState], graph.StateTransitionOrders[inst.CurrentState], isAny: false);
        winningIndex = winIdx;
        return chosen;
    }

    private static AnimationConditionEval[] EvaluateConditionsDetailed(
        AnimatorInstance inst, AnimationTransitionDef t, out bool allPassed)
    {
        IReadOnlyList<AnimationCondition> conds = t.Conditions;
        allPassed = true;
        if (conds.Count == 0) return Array.Empty<AnimationConditionEval>();
        var evals = new AnimationConditionEval[conds.Count];
        for (int i = 0; i < conds.Count; ++i)
        {
            AnimationCondition c = conds[i];
            int idx = c.Param.Index;
            int actualInt = inst.IntParams[idx];
            float actualFloat = inst.FloatParams[idx];
            bool ok = c.Param.Kind switch
            {
                AnimationParamKind.Bool => c.Op == AnimationConditionOp.IsTrue ? actualInt != 0 : actualInt == 0,
                AnimationParamKind.Trigger => actualInt != 0,
                AnimationParamKind.Int => EvalInt(actualInt, c.Op, c.ThresholdInt),
                AnimationParamKind.Float => EvalFloat(actualFloat, c.Op, c.ThresholdFloat),
                _ => false,
            };
            if (!ok) allPassed = false;
            evals[i] = new AnimationConditionEval(
                idx, c.Param.Kind, c.Op, actualFloat, actualInt, c.ThresholdFloat, c.ThresholdInt, ok);
        }
        return evals;
    }

    private static bool AreConditionsMet(AnimatorInstance inst, AnimationTransitionDef t)
    {
        IReadOnlyList<AnimationCondition> conds = t.Conditions;
        for (int i = 0; i < conds.Count; ++i)
        {
            AnimationCondition c = conds[i];
            int idx = c.Param.Index;
            bool ok = c.Param.Kind switch
            {
                AnimationParamKind.Bool => c.Op == AnimationConditionOp.IsTrue ? inst.IntParams[idx] != 0 : inst.IntParams[idx] == 0,
                AnimationParamKind.Trigger => inst.IntParams[idx] != 0,
                AnimationParamKind.Int => EvalInt(inst.IntParams[idx], c.Op, c.ThresholdInt),
                AnimationParamKind.Float => EvalFloat(inst.FloatParams[idx], c.Op, c.ThresholdFloat),
                _ => false,
            };
            if (!ok) return false;
        }
        return true;
    }

    private static bool EvalInt(int v, AnimationConditionOp op, int threshold) => op switch
    {
        AnimationConditionOp.Equals => v == threshold,
        AnimationConditionOp.NotEquals => v != threshold,
        AnimationConditionOp.Greater => v > threshold,
        AnimationConditionOp.Less => v < threshold,
        AnimationConditionOp.GreaterOrEqual => v >= threshold,
        AnimationConditionOp.LessOrEqual => v <= threshold,
        _ => false,
    };

    private static bool EvalFloat(float v, AnimationConditionOp op, float threshold) => op switch
    {
        AnimationConditionOp.Greater => v > threshold,
        AnimationConditionOp.Less => v < threshold,
        AnimationConditionOp.GreaterOrEqual => v >= threshold,
        AnimationConditionOp.LessOrEqual => v <= threshold,
        _ => false,
    };

    private static void ConsumeTriggers(AnimatorInstance inst, AnimationTransitionDef t)
    {
        IReadOnlyList<AnimationCondition> conds = t.Conditions;
        for (int i = 0; i < conds.Count; ++i)
        {
            if (conds[i].Param.Kind == AnimationParamKind.Trigger)
                inst.IntParams[conds[i].Param.Index] = 0;
        }
    }

    private AnimatorInstance RequireInstance(EntityGuid entity)
    {
        if (!_indexByEntity.TryGetValue(entity, out int idx))
            throw new KeyNotFoundException($"No animator attached to entity {entity}.");
        return _entries[idx];
    }

    private AnimationParamId RequireParamByName(EntityGuid entity, string name, AnimationParamKind expected)
    {
        AnimatorInstance inst = RequireInstance(entity);
        if (!inst.Graph.TryGetParameter(name, out AnimationParamId id))
            throw new KeyNotFoundException($"Animation parameter '{name}' not found.");
        RequireParamKind(inst.Graph, id, expected);
        return id;
    }

    private static void RequireParamKind(AnimationGraph graph, AnimationParamId param, AnimationParamKind expected)
    {
        if ((uint)param.Index >= (uint)graph.ParamKinds.Length || graph.ParamKinds[param.Index] != expected || param.Kind != expected)
            throw new ArgumentException($"Invalid parameter {param} for expected kind {expected}.");
    }

    private void RemoveAtSwap(int idx)
    {
        int last = _entries.Count - 1;
        EntityGuid removed = _entries[idx].Entity;
        if (idx != last)
        {
            AnimatorInstance moved = _entries[last];
            _entries[idx] = moved;
            _indexByEntity[moved.Entity] = idx;
        }
        _entries.RemoveAt(last);
        _indexByEntity.Remove(removed);
    }
}

internal sealed class AnimatorSystem : IGameSystem
{
    private readonly AnimatorHost _host;

    public AnimatorSystem(AnimatorHost host, int order, string name)
    {
        _host = host;
        Order = order;
        Name = name;
    }

    public string Name { get; }
    public SystemPhase Phase => SystemPhase.FixedPostPhysics;
    public int Order { get; }

    public void ConfigureAccess(SystemAccessBuilder access) =>
        access.ReadWorld().PublishEvent<AnimationEvent>().PublishEvent<AnimationStateChangedEvent>().PublishEvent<AnimationOverlayEndedEvent>();

    public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => _host.ResetForSceneTransition();

    public void OnTick(IGameContext context, float deltaTime) => _host.Step(context, deltaTime);

    public void OnShutdown(IGameContext context) => _host.Shutdown();
}

// Single deduplicated post-animator step pass so multiple AnimatorHosts never double-step IAnimationView (Spec 0271 R3).
internal sealed class AnimationViewStepSystem : IGameSystem
{
    private readonly List<string> _afterAnimators = new();

    public string Name => "Atlantis.AnimationStep";
    public SystemPhase Phase => SystemPhase.FixedPostPhysics;
    public int Order { get; private set; } = int.MinValue;

    public void DependOn(string animatorSystemName, int animatorOrder)
    {
        _afterAnimators.Add(animatorSystemName);
        if (animatorOrder > Order) Order = animatorOrder;
    }

    public void ConfigureAccess(SystemAccessBuilder access)
    {
        for (int i = 0; i < _afterAnimators.Count; ++i) access.RunAfter(_afterAnimators[i]);
    }

    public void OnTick(IGameContext context, float deltaTime) => context.Animations.Step(deltaTime);
}
