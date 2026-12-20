using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Core.Animations;

// Zero-allocation steady-state visual-channel keyframe player with scrubbing, interrupt policies, and single-shot callbacks (Spec 0262 R2).
public sealed class UiAnimationPlayer
{
    private readonly record struct KeyframeSample(float Time, float V0, float V1, float V2, float V3, UiEasingKind Easing);

    private sealed class CompiledTrack
    {
        public required string Target { get; init; }
        public required UiAnimProperty Property { get; init; }
        public required KeyframeSample[] Samples { get; init; }
    }

    private sealed class CompiledAnimation
    {
        public required string Name { get; init; }
        public required float Duration { get; init; }
        public required bool Loop { get; init; }
        public required UiInterruptPolicy InterruptPolicy { get; init; }
        public string? OnCompleteAction { get; init; }
        public string? OnCancelAction { get; init; }
        public required CompiledTrack[] Tracks { get; init; }
    }

    private struct ActiveInstance
    {
        public string AnimationName;
        public ulong Generation;
        public UiInterruptPolicy InterruptPolicy;
        public string? OnCompleteAction;
        public string? OnCancelAction;
        public float Duration;
        public float Elapsed;
        public bool Loop;
        public bool Active;
        public bool Terminated;
    }

    private struct ActiveTrack
    {
        public ulong InstanceGeneration;
        public UiRuntimeNode Node;
        public UiAnimProperty Property;
        public KeyframeSample[] Samples;
        public bool OverrideStart;
        public float Start0, Start1, Start2, Start3;
    }

    private readonly Dictionary<string, CompiledAnimation> _definitions = new(StringComparer.Ordinal);
    private ActiveInstance[] _instances = new ActiveInstance[8];
    private int _instanceCount;
    private ActiveTrack[] _tracks = new ActiveTrack[16];
    private int _trackCount;
    private ulong _nextGeneration = 1;

    public bool ReducedMotion { get; set; }

    public void ClearDefinitions(bool suppressCallbacks = true)
    {
        StopAll(actions: null, frameIndex: 0, onEnded: null, suppressCallbacks: suppressCallbacks);
        _definitions.Clear();
    }

    public void Register(UiAnimationDefinition def)
    {
        var compiledTracks = new CompiledTrack[def.Tracks.Count];
        for (int i = 0; i < def.Tracks.Count; ++i)
        {
            UiTweenTrack src = def.Tracks[i];
            KeyframeSample[] samples;
            if (src.Keyframes.Count >= 2)
            {
                samples = new KeyframeSample[src.Keyframes.Count];
                for (int k = 0; k < src.Keyframes.Count; ++k)
                {
                    UiKeyframe kf = src.Keyframes[k];
                    ReadValues(kf.Value, out float v0, out float v1, out float v2, out float v3);
                    samples[k] = new KeyframeSample(MathF.Max(0f, kf.TimeSeconds), v0, v1, v2, v3, kf.Easing ?? src.Easing);
                }
                SortSamplesStable(samples);
            }
            else
            {
                float delay = MathF.Max(0f, src.DelaySeconds);
                float dur = MathF.Max(0.0001f, src.DurationSeconds > 0f ? src.DurationSeconds : def.DurationSeconds);
                ReadValues(src.From, out float f0, out float f1, out float f2, out float f3);
                ReadValues(src.To, out float t0, out float t1, out float t2, out float t3);
                samples = new[]
                {
                    new KeyframeSample(delay, f0, f1, f2, f3, UiEasingKind.Linear),
                    new KeyframeSample(delay + dur, t0, t1, t2, t3, src.Easing),
                };
            }
            compiledTracks[i] = new CompiledTrack { Target = src.Target, Property = src.Property, Samples = samples };
        }

        _definitions[def.Name] = new CompiledAnimation
        {
            Name = def.Name,
            Duration = def.EffectiveDurationSeconds,
            Loop = def.Loop,
            InterruptPolicy = def.InterruptPolicy,
            OnCompleteAction = def.OnCompleteAction,
            OnCancelAction = def.OnCancelAction,
            Tracks = compiledTracks,
        };
    }

    public bool TryGetDuration(string animationName, out float durationSeconds)
    {
        if (_definitions.TryGetValue(animationName, out CompiledAnimation? comp))
        {
            durationSeconds = comp.Duration;
            return true;
        }
        durationSeconds = 0f;
        return false;
    }

    public bool IsPlaying(string animationName)
    {
        for (int i = 0; i < _instanceCount; ++i)
            if (_instances[i].Active && string.Equals(_instances[i].AnimationName, animationName, StringComparison.Ordinal))
                return true;
        return false;
    }

    public bool Play(
        string animationName,
        Func<string, UiRuntimeNode?> findNode,
        UiInterruptPolicy? interruptOverride = null,
        UiActionQueue? actions = null,
        ulong frameIndex = 0,
        Action<UiAnimationCompletedEvent>? onEnded = null)
    {
        if (!_definitions.TryGetValue(animationName, out CompiledAnimation? def)) return false;
        UiInterruptPolicy policy = interruptOverride ?? def.InterruptPolicy;

        // Interrupt any already-playing instance of the same animation cleanly (at most one Interrupted callback).
        InterruptByName(animationName, policy, UiAnimationEndReason.Interrupted, actions, frameIndex, onEnded, suppressCallbacks: false);

        ulong gen = ++_nextGeneration;
        int addedTracks = 0;
        for (int i = 0; i < def.Tracks.Length; ++i)
        {
            CompiledTrack src = def.Tracks[i];
            UiRuntimeNode? node = findNode(src.Target);
            if (node is null) continue;

            // Capture current rendered visual value before interrupting competing tracks if BlendFromCurrent is active.
            bool blendStart = false;
            float bs0 = 0f, bs1 = 0f, bs2 = 0f, bs3 = 0f;
            bool hadConflict = HasActiveTrackOn(node, src.Property);
            if (policy == UiInterruptPolicy.BlendFromCurrent && hadConflict)
                blendStart = TryReadLiveNodeValue(node, src.Property, out bs0, out bs1, out bs2, out bs3);

            InterruptCompetingTracks(node, src.Property, policy, actions, frameIndex, onEnded);

            var track = new ActiveTrack
            {
                InstanceGeneration = gen,
                Node = node,
                Property = src.Property,
                Samples = src.Samples,
                OverrideStart = blendStart,
                Start0 = bs0, Start1 = bs1, Start2 = bs2, Start3 = bs3,
            };

            float initialTime = ReducedMotion ? def.Duration : 0f;
            EvaluateAndApply(in track, initialTime);
            addedTracks++;

            if (!ReducedMotion)
            {
                if (_trackCount == _tracks.Length)
                    Array.Resize(ref _tracks, _tracks.Length * 2);
                _tracks[_trackCount++] = track;
            }
        }

        if (addedTracks == 0) return false;

        if (ReducedMotion)
        {
            var instant = new ActiveInstance
            {
                AnimationName = def.Name,
                Generation = gen,
                InterruptPolicy = policy,
                OnCompleteAction = def.OnCompleteAction,
                OnCancelAction = def.OnCancelAction,
                Duration = def.Duration,
                Elapsed = def.Duration,
                Loop = false,
                Active = false,
                Terminated = false,
            };
            TerminateInstance(ref instant, UiAnimationEndReason.Completed, actions, frameIndex, onEnded, suppressCallbacks: false);
            return true;
        }

        if (_instanceCount == _instances.Length)
            Array.Resize(ref _instances, _instances.Length * 2);
        _instances[_instanceCount++] = new ActiveInstance
        {
            AnimationName = def.Name,
            Generation = gen,
            InterruptPolicy = policy,
            OnCompleteAction = def.OnCompleteAction,
            OnCancelAction = def.OnCancelAction,
            Duration = def.Duration,
            Elapsed = 0f,
            Loop = def.Loop,
            Active = true,
            Terminated = false,
        };
        return true;
    }

    // Evaluates one animation deterministically at timeSeconds with zero callbacks and zero layout rebuilds (Editor scrub & runtime parity).
    public bool SampleAt(string animationName, float timeSeconds, Func<string, UiRuntimeNode?> findNode)
    {
        if (!_definitions.TryGetValue(animationName, out CompiledAnimation? def)) return false;
        InterruptByName(animationName, UiInterruptPolicy.HoldCurrent, UiAnimationEndReason.Cancelled, null, 0, null, suppressCallbacks: true);

        float clamped = Math.Clamp(timeSeconds, 0f, def.Duration);
        bool applied = false;
        for (int i = 0; i < def.Tracks.Length; ++i)
        {
            CompiledTrack src = def.Tracks[i];
            UiRuntimeNode? node = findNode(src.Target);
            if (node is null) continue;
            EvaluateSamples(src.Samples, false, 0f, 0f, 0f, 0f, clamped, out float v0, out float v1, out float v2, out float v3);
            ApplyProperty(node, src.Property, v0, v1, v2, v3);
            applied = true;
        }
        return applied;
    }

    public bool Stop(
        string animationName,
        UiInterruptPolicy? interruptOverride = null,
        UiActionQueue? actions = null,
        ulong frameIndex = 0,
        Action<UiAnimationCompletedEvent>? onEnded = null,
        bool suppressCallbacks = false) =>
        InterruptByName(animationName, interruptOverride, UiAnimationEndReason.Cancelled, actions, frameIndex, onEnded, suppressCallbacks);

    public bool StopAll(
        UiActionQueue? actions = null,
        ulong frameIndex = 0,
        Action<UiAnimationCompletedEvent>? onEnded = null,
        bool suppressCallbacks = false)
    {
        bool changed = _instanceCount > 0 || _trackCount > 0;
        for (int i = 0; i < _trackCount; ++i)
        {
            ClearTrackOverride(_tracks[i].Node, _tracks[i].Property);
            _tracks[i] = default;
        }
        _trackCount = 0;

        int count = _instanceCount;
        _instanceCount = 0;
        for (int i = 0; i < count; ++i)
        {
            ActiveInstance inst = _instances[i];
            _instances[i] = default;
            if (!inst.Terminated)
                TerminateInstance(ref inst, suppressCallbacks ? UiAnimationEndReason.Disposed : UiAnimationEndReason.Cancelled, actions, frameIndex, onEnded, suppressCallbacks);
        }
        return changed;
    }

    // Cancels active tracks targeting a closing overlay subtree and resets their overrides cleanly for next open (Spec 0262 R2).
    public bool StopTargetsInSubtree(
        UiRuntimeNode subtreeRoot,
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded)
    {
        bool changed = false;
        for (int i = _trackCount - 1; i >= 0; --i)
        {
            if (!IsDescendantOrSelf(subtreeRoot, _tracks[i].Node)) continue;
            ulong gen = _tracks[i].InstanceGeneration;
            ClearTrackOverride(_tracks[i].Node, _tracks[i].Property);
            RemoveTrackAt(i);
            changed = true;
            TerminateIfOrphaned(gen, UiAnimationEndReason.Cancelled, actions, frameIndex, onEnded, suppressCallbacks: false);
        }
        return changed;
    }

    // Cancels active tracks whose target nodes became hidden after a controller page switch (Spec 0262 R2).
    public bool StopHiddenTargets(
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded)
    {
        bool changed = false;
        for (int i = _trackCount - 1; i >= 0; --i)
        {
            if (_tracks[i].Node.IsVisible) continue;
            ulong gen = _tracks[i].InstanceGeneration;
            ClearTrackOverride(_tracks[i].Node, _tracks[i].Property);
            RemoveTrackAt(i);
            changed = true;
            TerminateIfOrphaned(gen, UiAnimationEndReason.Cancelled, actions, frameIndex, onEnded, suppressCallbacks: false);
        }
        return changed;
    }

    // Advances all active keyframe timelines on OnUpdate cadence with 0 B/frame steady-state allocation (Spec 0262 R2).
    public bool Advance(
        float dtSeconds,
        UiActionQueue? actions = null,
        ulong frameIndex = 0,
        Action<UiAnimationCompletedEvent>? onEnded = null)
    {
        if (_instanceCount == 0 || dtSeconds <= 0f) return false;
        bool visualChanged = false;

        for (int i = _instanceCount - 1; i >= 0; --i)
        {
            ref ActiveInstance inst = ref _instances[i];
            if (!inst.Active || inst.Terminated) continue;

            inst.Elapsed += dtSeconds;
            bool finished = false;
            float sampleTime = inst.Elapsed;
            if (inst.Elapsed >= inst.Duration)
            {
                if (inst.Loop)
                {
                    inst.Elapsed %= inst.Duration;
                    sampleTime = inst.Elapsed;
                }
                else
                {
                    sampleTime = inst.Duration;
                    finished = true;
                }
            }

            ulong gen = inst.Generation;
            for (int t = 0; t < _trackCount; ++t)
            {
                if (_tracks[t].InstanceGeneration != gen) continue;
                EvaluateAndApply(in _tracks[t], sampleTime);
                visualChanged = true;
            }

            if (finished)
            {
                ActiveInstance completed = inst;
                RemoveTracksForGeneration(gen);
                RemoveInstanceAt(i);
                TerminateInstance(ref completed, UiAnimationEndReason.Completed, actions, frameIndex, onEnded, suppressCallbacks: false);
            }
        }
        return visualChanged;
    }

    private bool InterruptByName(
        string animationName,
        UiInterruptPolicy? policyOverride,
        UiAnimationEndReason reason,
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded,
        bool suppressCallbacks)
    {
        bool changed = false;
        for (int i = _instanceCount - 1; i >= 0; --i)
        {
            if (!string.Equals(_instances[i].AnimationName, animationName, StringComparison.Ordinal)) continue;
            ActiveInstance inst = _instances[i];
            UiInterruptPolicy effPolicy = policyOverride ?? inst.InterruptPolicy;
            ApplyInterruptToGeneration(inst.Generation, effPolicy, inst.Duration);
            RemoveTracksForGeneration(inst.Generation);
            RemoveInstanceAt(i);
            TerminateInstance(ref inst, reason, actions, frameIndex, onEnded, suppressCallbacks);
            changed = true;
        }
        return changed;
    }

    private void InterruptCompetingTracks(
        UiRuntimeNode node,
        UiAnimProperty property,
        UiInterruptPolicy incomingPolicy,
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded)
    {
        for (int i = _trackCount - 1; i >= 0; --i)
        {
            if (!ReferenceEquals(_tracks[i].Node, node) || _tracks[i].Property != property) continue;
            ulong gen = _tracks[i].InstanceGeneration;
            if (incomingPolicy == UiInterruptPolicy.Reset)
                ClearTrackOverride(node, property);
            else if (incomingPolicy == UiInterruptPolicy.SnapToEnd)
                EvaluateAndApply(in _tracks[i], float.MaxValue);
            RemoveTrackAt(i);
            TerminateIfOrphaned(gen, UiAnimationEndReason.Interrupted, actions, frameIndex, onEnded, suppressCallbacks: false);
        }
    }

    private void ApplyInterruptToGeneration(ulong gen, UiInterruptPolicy policy, float duration)
    {
        for (int i = 0; i < _trackCount; ++i)
        {
            if (_tracks[i].InstanceGeneration != gen) continue;
            if (policy == UiInterruptPolicy.Reset)
                ClearTrackOverride(_tracks[i].Node, _tracks[i].Property);
            else if (policy == UiInterruptPolicy.SnapToEnd)
                EvaluateAndApply(in _tracks[i], duration);
        }
    }

    private void TerminateIfOrphaned(
        ulong gen,
        UiAnimationEndReason reason,
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded,
        bool suppressCallbacks)
    {
        for (int i = 0; i < _trackCount; ++i)
            if (_tracks[i].InstanceGeneration == gen) return;
        for (int i = _instanceCount - 1; i >= 0; --i)
        {
            if (_instances[i].Generation != gen) continue;
            ActiveInstance inst = _instances[i];
            RemoveInstanceAt(i);
            TerminateInstance(ref inst, reason, actions, frameIndex, onEnded, suppressCallbacks);
            return;
        }
    }

    private static void TerminateInstance(
        ref ActiveInstance inst,
        UiAnimationEndReason reason,
        UiActionQueue? actions,
        ulong frameIndex,
        Action<UiAnimationCompletedEvent>? onEnded,
        bool suppressCallbacks)
    {
        if (inst.Terminated) return;
        inst.Terminated = true;
        inst.Active = false;
        if (suppressCallbacks) return;

        if (actions is not null)
        {
            string? act = reason == UiAnimationEndReason.Completed ? inst.OnCompleteAction : inst.OnCancelAction;
            if (!string.IsNullOrEmpty(act))
                actions.Enqueue(act, inst.AnimationName, frameIndex);
        }
        onEnded?.Invoke(new UiAnimationCompletedEvent(inst.AnimationName, reason, inst.Generation));
    }

    private bool HasActiveTrackOn(UiRuntimeNode node, UiAnimProperty prop)
    {
        for (int i = 0; i < _trackCount; ++i)
            if (ReferenceEquals(_tracks[i].Node, node) && _tracks[i].Property == prop) return true;
        return false;
    }

    private void RemoveTracksForGeneration(ulong gen)
    {
        for (int i = _trackCount - 1; i >= 0; --i)
            if (_tracks[i].InstanceGeneration == gen) RemoveTrackAt(i);
    }

    private void RemoveTrackAt(int idx)
    {
        _tracks[idx] = _tracks[_trackCount - 1];
        _tracks[--_trackCount] = default;
    }

    private void RemoveInstanceAt(int idx)
    {
        _instances[idx] = _instances[_instanceCount - 1];
        _instances[--_instanceCount] = default;
    }

    private static void SortSamplesStable(KeyframeSample[] samples)
    {
        for (int i = 1; i < samples.Length; ++i)
        {
            KeyframeSample cur = samples[i];
            int j = i - 1;
            while (j >= 0 && samples[j].Time > cur.Time)
            {
                samples[j + 1] = samples[j];
                j--;
            }
            samples[j + 1] = cur;
        }
    }

    private static void EvaluateAndApply(in ActiveTrack tr, float timeSeconds)
    {
        EvaluateSamples(tr.Samples, tr.OverrideStart, tr.Start0, tr.Start1, tr.Start2, tr.Start3, timeSeconds, out float v0, out float v1, out float v2, out float v3);
        ApplyProperty(tr.Node, tr.Property, v0, v1, v2, v3);
    }

    private static void EvaluateSamples(
        KeyframeSample[] samples,
        bool overrideStart, float s0, float s1, float s2, float s3,
        float timeSeconds,
        out float v0, out float v1, out float v2, out float v3)
    {
        int n = samples.Length;
        if (n == 0) { v0 = v1 = v2 = v3 = 0f; return; }
        if (n == 1 || timeSeconds <= samples[0].Time)
        {
            if (overrideStart) { v0 = s0; v1 = s1; v2 = s2; v3 = s3; }
            else { v0 = samples[0].V0; v1 = samples[0].V1; v2 = samples[0].V2; v3 = samples[0].V3; }
            return;
        }
        int last = n - 1;
        if (timeSeconds >= samples[last].Time)
        {
            v0 = samples[last].V0; v1 = samples[last].V1; v2 = samples[last].V2; v3 = samples[last].V3;
            return;
        }

        int seg = 0;
        for (int i = 0; i < last; ++i)
        {
            if (timeSeconds <= samples[i + 1].Time) { seg = i; break; }
        }
        KeyframeSample a = samples[seg];
        KeyframeSample b = samples[seg + 1];
        float a0 = seg == 0 && overrideStart ? s0 : a.V0;
        float a1 = seg == 0 && overrideStart ? s1 : a.V1;
        float a2 = seg == 0 && overrideStart ? s2 : a.V2;
        float a3 = seg == 0 && overrideStart ? s3 : a.V3;

        float span = b.Time - a.Time;
        float rawT = span <= 1e-6f ? 1f : (timeSeconds - a.Time) / span;
        float t = UiTweenTrack.EvaluateEasing(b.Easing, rawT);
        v0 = a0 + (b.V0 - a0) * t;
        v1 = a1 + (b.V1 - a1) * t;
        v2 = a2 + (b.V2 - a2) * t;
        v3 = a3 + (b.V3 - a3) * t;
    }

    private static void ReadValues(UiPropValue val, out float v0, out float v1, out float v2, out float v3)
    {
        if (val.Kind == UiPropKind.Vec4)
        {
            var s = val.AsVec4();
            v0 = (float)s[0]; v1 = (float)s[1]; v2 = (float)s[2]; v3 = (float)s[3];
            return;
        }
        v0 = (float)val.AsDouble();
        v1 = v2 = v3 = 0f;
    }

    private static bool TryReadLiveNodeValue(UiRuntimeNode node, UiAnimProperty prop, out float v0, out float v1, out float v2, out float v3)
    {
        v0 = v1 = v2 = v3 = 0f;
        switch (prop)
        {
            case UiAnimProperty.Opacity:
                v0 = node.AnimOpacity ?? node.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(node, "opacity", 1.0);
                return true;
            case UiAnimProperty.OffsetX:
                v0 = node.AnimOffsetX;
                return true;
            case UiAnimProperty.OffsetY:
                v0 = node.AnimOffsetY;
                return true;
            case UiAnimProperty.Scale:
                v0 = node.AnimScale;
                return true;
            case UiAnimProperty.Color:
                if (node.HasAnimColor) { v0 = node.AnimColorR; v1 = node.AnimColorG; v2 = node.AnimColorB; v3 = node.AnimColorA; return true; }
                return false;
            default:
                return false;
        }
    }

    private static void ApplyProperty(UiRuntimeNode node, UiAnimProperty prop, float v0, float v1, float v2, float v3)
    {
        switch (prop)
        {
            case UiAnimProperty.Opacity:
                node.AnimOpacity = Math.Clamp(v0, 0f, 1f);
                break;
            case UiAnimProperty.OffsetX:
                node.AnimOffsetX = v0;
                break;
            case UiAnimProperty.OffsetY:
                node.AnimOffsetY = v0;
                break;
            case UiAnimProperty.Scale:
                node.AnimScale = MathF.Max(0.01f, v0);
                break;
            case UiAnimProperty.Color:
                node.AnimColorR = v0;
                node.AnimColorG = v1;
                node.AnimColorB = v2;
                node.AnimColorA = v3;
                node.HasAnimColor = true;
                break;
        }
    }

    private static void ClearTrackOverride(UiRuntimeNode? node, UiAnimProperty prop)
    {
        if (node is null) return;
        switch (prop)
        {
            case UiAnimProperty.Opacity: node.AnimOpacity = null; break;
            case UiAnimProperty.OffsetX: node.AnimOffsetX = 0f; break;
            case UiAnimProperty.OffsetY: node.AnimOffsetY = 0f; break;
            case UiAnimProperty.Scale: node.AnimScale = 1f; break;
            case UiAnimProperty.Color: node.HasAnimColor = false; break;
        }
    }

    private static bool IsDescendantOrSelf(UiRuntimeNode ancestor, UiRuntimeNode candidate)
    {
        UiRuntimeNode? cur = candidate;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = cur.Parent;
        }
        return false;
    }
}
