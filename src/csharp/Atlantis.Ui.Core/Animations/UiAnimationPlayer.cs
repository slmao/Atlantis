using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Ui.Core.Animations;

// Zero-allocation steady-state visual-channel animation player with ReducedMotion and clean stop restore.
public sealed class UiAnimationPlayer
{
    private struct ActiveTrack
    {
        public string AnimationName;
        public UiRuntimeNode Node;
        public UiAnimProperty Property;
        public UiEasingKind Easing;
        public float Delay;
        public float Duration;
        public float Elapsed;
        public bool Loop;
        public float From0, From1, From2, From3;
        public float To0, To1, To2, To3;
        public bool Active;
    }

    private readonly Dictionary<string, UiAnimationDefinition> _definitions = new(StringComparer.Ordinal);
    private ActiveTrack[] _tracks = new ActiveTrack[16];
    private int _trackCount;

    public bool ReducedMotion { get; set; }

    public void ClearDefinitions()
    {
        StopAll();
        _definitions.Clear();
    }

    public void Register(UiAnimationDefinition def) => _definitions[def.Name] = def;

    public bool IsPlaying(string animationName)
    {
        for (int i = 0; i < _trackCount; ++i)
            if (_tracks[i].Active && string.Equals(_tracks[i].AnimationName, animationName, StringComparison.Ordinal))
                return true;
        return false;
    }

    public bool Play(string animationName, Func<string, UiRuntimeNode?> findNode)
    {
        if (!_definitions.TryGetValue(animationName, out UiAnimationDefinition? def)) return false;
        Stop(animationName);

        bool applied = false;
        for (int i = 0; i < def.Tracks.Count; ++i)
        {
            UiTweenTrack src = def.Tracks[i];
            UiRuntimeNode? node = findNode(src.Target);
            if (node is null) continue;

            float dur = MathF.Max(0.0001f, src.DurationSeconds > 0f ? src.DurationSeconds : def.DurationSeconds);
            ReadValues(src.From, out float f0, out float f1, out float f2, out float f3);
            ReadValues(src.To, out float t0, out float t1, out float t2, out float t3);

            var track = new ActiveTrack
            {
                AnimationName = def.Name,
                Node = node,
                Property = src.Property,
                Easing = src.Easing,
                Delay = MathF.Max(0f, src.DelaySeconds),
                Duration = dur,
                Elapsed = ReducedMotion ? src.DelaySeconds + dur : 0f,
                Loop = !ReducedMotion && def.Loop,
                From0 = f0, From1 = f1, From2 = f2, From3 = f3,
                To0 = t0, To1 = t1, To2 = t2, To3 = t3,
                Active = !ReducedMotion,
            };

            ApplySample(in track, ReducedMotion ? 1f : (track.Delay <= 0f ? 0f : 0f));
            applied = true;

            if (!ReducedMotion)
            {
                if (_trackCount == _tracks.Length)
                    Array.Resize(ref _tracks, _tracks.Length * 2);
                _tracks[_trackCount++] = track;
            }
        }
        return applied;
    }

    public bool Stop(string animationName)
    {
        bool changed = false;
        for (int i = _trackCount - 1; i >= 0; --i)
        {
            if (!string.Equals(_tracks[i].AnimationName, animationName, StringComparison.Ordinal)) continue;
            _tracks[i].Node.ClearAnimationOverrides();
            _tracks[i] = _tracks[_trackCount - 1];
            _tracks[--_trackCount] = default;
            changed = true;
        }
        return changed;
    }

    public bool StopAll()
    {
        bool changed = _trackCount > 0;
        for (int i = 0; i < _trackCount; ++i)
        {
            _tracks[i].Node?.ClearAnimationOverrides();
            _tracks[i] = default;
        }
        _trackCount = 0;
        return changed;
    }

    // Advances all active tracks on OnUpdate cadence with 0 B/frame heap allocation.
    public bool Advance(float dtSeconds)
    {
        if (_trackCount == 0 || dtSeconds <= 0f) return false;
        bool visualChanged = false;
        for (int i = _trackCount - 1; i >= 0; --i)
        {
            ref ActiveTrack tr = ref _tracks[i];
            if (!tr.Active) continue;
            tr.Elapsed += dtSeconds;

            if (tr.Elapsed < tr.Delay) continue;
            float local = tr.Elapsed - tr.Delay;
            float rawT = local / tr.Duration;

            if (rawT >= 1f)
            {
                if (tr.Loop)
                {
                    tr.Elapsed = tr.Delay + (local % tr.Duration);
                    rawT = (tr.Elapsed - tr.Delay) / tr.Duration;
                }
                else
                {
                    rawT = 1f;
                    tr.Active = false;
                }
            }

            float eased = UiTweenTrack.EvaluateEasing(tr.Easing, rawT);
            ApplySample(in tr, eased);
            visualChanged = true;

            if (!tr.Active)
            {
                _tracks[i] = _tracks[_trackCount - 1];
                _tracks[--_trackCount] = default;
            }
        }
        return visualChanged;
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

    private static void ApplySample(in ActiveTrack tr, float t)
    {
        float Lerp(float a, float b) => a + (b - a) * t;
        switch (tr.Property)
        {
            case UiAnimProperty.Opacity:
                tr.Node.AnimOpacity = Math.Clamp(Lerp(tr.From0, tr.To0), 0f, 1f);
                break;
            case UiAnimProperty.OffsetX:
                tr.Node.AnimOffsetX = Lerp(tr.From0, tr.To0);
                break;
            case UiAnimProperty.OffsetY:
                tr.Node.AnimOffsetY = Lerp(tr.From0, tr.To0);
                break;
            case UiAnimProperty.Scale:
                tr.Node.AnimScale = MathF.Max(0.01f, Lerp(tr.From0, tr.To0));
                break;
            case UiAnimProperty.Color:
                tr.Node.AnimColorR = Lerp(tr.From0, tr.To0);
                tr.Node.AnimColorG = Lerp(tr.From1, tr.To1);
                tr.Node.AnimColorB = Lerp(tr.From2, tr.To2);
                tr.Node.AnimColorA = Lerp(tr.From3, tr.To3);
                tr.Node.HasAnimColor = true;
                break;
        }
    }
}
