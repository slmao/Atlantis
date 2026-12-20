using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Atlantis.Ui.Core.Animations;

public enum UiEasingKind : byte
{
    Linear = 0,
    EaseOutCubic = 1,
    EaseInOutCubic = 2,
    EaseInCubic = 3,
    EaseOutQuad = 4,
    EaseInQuad = 5,
    EaseOutBack = 6,
    Step = 7,
}

public enum UiAnimProperty : byte
{
    Opacity = 0,
    OffsetX = 1,
    OffsetY = 2,
    Scale = 3,
    Color = 4,
}

public enum UiInterruptPolicy : byte
{
    Reset = 0,
    SnapToEnd = 1,
    HoldCurrent = 2,
    BlendFromCurrent = 3,
}

public enum UiAnimationEndReason : byte
{
    Completed = 0,
    Interrupted = 1,
    Cancelled = 2,
    Disposed = 3,
}

public readonly record struct UiAnimationCompletedEvent(string AnimationName, UiAnimationEndReason Reason, ulong Generation);

public sealed class UiKeyframe
{
    public float TimeSeconds { get; set; }
    public UiPropValue Value { get; set; } = UiPropValue.FromDouble(0.0);
    public UiEasingKind? Easing { get; set; }

    public UiKeyframe DeepClone() => new()
    {
        TimeSeconds = TimeSeconds,
        Value = Value.DeepClone(),
        Easing = Easing,
    };
}

public sealed class UiTweenTrack
{
    public string TrackId { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public UiAnimProperty Property { get; set; } = UiAnimProperty.Opacity;
    public UiPropValue From { get; set; } = UiPropValue.FromDouble(0.0);
    public UiPropValue To { get; set; } = UiPropValue.FromDouble(1.0);
    public UiEasingKind Easing { get; set; } = UiEasingKind.EaseOutCubic;
    public float DelaySeconds { get; set; }
    public float DurationSeconds { get; set; } = 0.25f;
    public List<UiKeyframe> Keyframes { get; } = new();

    public float ComputeEndTime(float fallbackDuration)
    {
        if (Keyframes.Count >= 2)
        {
            float maxT = 0f;
            for (int i = 0; i < Keyframes.Count; ++i)
                if (Keyframes[i].TimeSeconds > maxT) maxT = Keyframes[i].TimeSeconds;
            return MathF.Max(0.0001f, maxT);
        }
        float dur = DurationSeconds > 0f ? DurationSeconds : fallbackDuration;
        return MathF.Max(0.0001f, MathF.Max(0f, DelaySeconds) + MathF.Max(0.0001f, dur));
    }

    public UiTweenTrack DeepClone()
    {
        var copy = new UiTweenTrack
        {
            TrackId = TrackId,
            Target = Target,
            Property = Property,
            From = From.DeepClone(),
            To = To.DeepClone(),
            Easing = Easing,
            DelaySeconds = DelaySeconds,
            DurationSeconds = DurationSeconds,
        };
        for (int i = 0; i < Keyframes.Count; ++i) copy.Keyframes.Add(Keyframes[i].DeepClone());
        return copy;
    }

    public static float EvaluateEasing(UiEasingKind kind, float t)
    {
        float x = Math.Clamp(t, 0f, 1f);
        switch (kind)
        {
            case UiEasingKind.Linear: return x;
            case UiEasingKind.EaseOutCubic: return 1f - MathF.Pow(1f - x, 3f);
            case UiEasingKind.EaseInOutCubic: return x < 0.5f ? 4f * x * x * x : 1f - MathF.Pow(-2f * x + 2f, 3f) * 0.5f;
            case UiEasingKind.EaseInCubic: return x * x * x;
            case UiEasingKind.EaseOutQuad: return 1f - (1f - x) * (1f - x);
            case UiEasingKind.EaseInQuad: return x * x;
            case UiEasingKind.EaseOutBack:
            {
                const float c1 = 1.70158f;
                const float c3 = c1 + 1f;
                float u = x - 1f;
                return 1f + c3 * u * u * u + c1 * u * u;
            }
            case UiEasingKind.Step: return x >= 1f ? 1f : 0f;
            default: return x;
        }
    }

    public static string ToCamelCase(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
}

// Declarative visual-channel UI animation timeline (interpolates transient render overrides only; never mutates .ui.json).
public sealed class UiAnimationDefinition
{
    public string Name { get; set; } = string.Empty;
    public float DurationSeconds { get; set; } = 0.25f;
    public bool Loop { get; set; }
    public UiInterruptPolicy InterruptPolicy { get; set; } = UiInterruptPolicy.Reset;
    public string? OnCompleteAction { get; set; }
    public string? OnCancelAction { get; set; }
    public List<UiTweenTrack> Tracks { get; } = new();

    public float EffectiveDurationSeconds
    {
        get
        {
            float maxT = MathF.Max(0.0001f, DurationSeconds);
            for (int i = 0; i < Tracks.Count; ++i)
            {
                float endT = Tracks[i].ComputeEndTime(DurationSeconds);
                if (endT > maxT) maxT = endT;
            }
            return maxT;
        }
    }

    public UiAnimationDefinition DeepClone()
    {
        var copy = new UiAnimationDefinition
        {
            Name = Name,
            DurationSeconds = DurationSeconds,
            Loop = Loop,
            InterruptPolicy = InterruptPolicy,
            OnCompleteAction = OnCompleteAction,
            OnCancelAction = OnCancelAction,
        };
        for (int i = 0; i < Tracks.Count; ++i) copy.Tracks.Add(Tracks[i].DeepClone());
        return copy;
    }

    public static UiAnimationDefinition ParseJson(string name, JsonElement el, List<UiDiagnostic> diagnostics)
    {
        var def = new UiAnimationDefinition
        {
            Name = !string.IsNullOrEmpty(name)
                ? name
                : (el.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? "") : ""),
            DurationSeconds = el.TryGetProperty("duration", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetSingle() : 0.25f,
            Loop = el.TryGetProperty("loop", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True,
            OnCompleteAction = el.TryGetProperty("onComplete", out JsonElement ocEl) && ocEl.ValueKind == JsonValueKind.String ? ocEl.GetString() : null,
            OnCancelAction = el.TryGetProperty("onCancel", out JsonElement ocnEl) && ocnEl.ValueKind == JsonValueKind.String ? ocnEl.GetString() : null,
        };
        if (el.TryGetProperty("interrupt", out JsonElement intEl) && intEl.ValueKind == JsonValueKind.String)
        {
            if (Enum.TryParse<UiInterruptPolicy>(intEl.GetString(), ignoreCase: true, out UiInterruptPolicy ip))
                def.InterruptPolicy = ip;
            else
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Unknown interrupt policy '{intEl.GetString()}' on animation '{def.Name}'.", property: "interrupt"));
        }

        if (el.TryGetProperty("tracks", out JsonElement tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in tracksEl.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                string trackId = t.TryGetProperty("trackId", out JsonElement tid) && tid.ValueKind == JsonValueKind.String ? (tid.GetString() ?? "") : "";
                string tgt = t.TryGetProperty("target", out JsonElement te) && te.ValueKind == JsonValueKind.String ? (te.GetString() ?? "") : "";
                string propStr = t.TryGetProperty("property", out JsonElement pe) && pe.ValueKind == JsonValueKind.String ? (pe.GetString() ?? "opacity") : "opacity";
                if (!Enum.TryParse<UiAnimProperty>(propStr, ignoreCase: true, out UiAnimProperty prop))
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Unknown animation property '{propStr}' on '{def.Name}'.", nodeId: tgt, property: "property"));
                string easeStr = t.TryGetProperty("easing", out JsonElement ee) && ee.ValueKind == JsonValueKind.String ? (ee.GetString() ?? "easeOutCubic") : "easeOutCubic";
                if (!Enum.TryParse<UiEasingKind>(easeStr, ignoreCase: true, out UiEasingKind ease))
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Unknown easing '{easeStr}' on '{def.Name}'.", nodeId: tgt, property: "easing"));

                UiPropValue from = t.TryGetProperty("from", out JsonElement fe) && UiPropValue.TryFromJson(fe, out UiPropValue? fv, out _) && fv is not null ? fv : UiPropValue.FromDouble(0);
                UiPropValue to = t.TryGetProperty("to", out JsonElement toe) && UiPropValue.TryFromJson(toe, out UiPropValue? tv, out _) && tv is not null ? tv : UiPropValue.FromDouble(1);
                float delay = t.TryGetProperty("delay", out JsonElement dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetSingle() : 0f;
                float dur = t.TryGetProperty("duration", out JsonElement td) && td.ValueKind == JsonValueKind.Number ? td.GetSingle() : def.DurationSeconds;

                var track = new UiTweenTrack { TrackId = trackId, Target = tgt, Property = prop, From = from, To = to, Easing = ease, DelaySeconds = delay, DurationSeconds = dur };
                if (t.TryGetProperty("keyframes", out JsonElement kfArr) && kfArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement kEl in kfArr.EnumerateArray())
                    {
                        if (kEl.ValueKind != JsonValueKind.Object) continue;
                        float time = kEl.TryGetProperty("time", out JsonElement tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetSingle() : 0f;
                        UiPropValue kv = kEl.TryGetProperty("value", out JsonElement ve) && UiPropValue.TryFromJson(ve, out UiPropValue? parsedVal, out _) && parsedVal is not null
                            ? parsedVal
                            : UiPropValue.FromDouble(0);
                        UiEasingKind? kEase = null;
                        if (kEl.TryGetProperty("easing", out JsonElement ke) && ke.ValueKind == JsonValueKind.String)
                        {
                            if (Enum.TryParse<UiEasingKind>(ke.GetString(), ignoreCase: true, out UiEasingKind parsedEase)) kEase = parsedEase;
                            else diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Unknown keyframe easing '{ke.GetString()}' on '{def.Name}'.", nodeId: tgt, property: "easing"));
                        }
                        track.Keyframes.Add(new UiKeyframe { TimeSeconds = time, Value = kv, Easing = kEase });
                    }
                }
                def.Tracks.Add(track);
            }
        }
        return def;
    }

    public void WriteJson(Utf8JsonWriter writer, bool includeName = false)
    {
        writer.WriteStartObject();
        if (includeName && !string.IsNullOrEmpty(Name)) writer.WriteString("name", Name);
        writer.WritePropertyName("duration"); UiPropValue.WriteCanonicalNumber(writer, DurationSeconds);
        if (Loop) writer.WriteBoolean("loop", true);
        if (InterruptPolicy != UiInterruptPolicy.Reset) writer.WriteString("interrupt", UiTweenTrack.ToCamelCase(InterruptPolicy.ToString()));
        if (!string.IsNullOrEmpty(OnCompleteAction)) writer.WriteString("onComplete", OnCompleteAction);
        if (!string.IsNullOrEmpty(OnCancelAction)) writer.WriteString("onCancel", OnCancelAction);
        writer.WritePropertyName("tracks");
        writer.WriteStartArray();
        foreach (UiTweenTrack tr in Tracks)
        {
            writer.WriteStartObject();
            if (!string.IsNullOrEmpty(tr.TrackId)) writer.WriteString("trackId", tr.TrackId);
            writer.WriteString("target", tr.Target);
            writer.WriteString("property", UiTweenTrack.ToCamelCase(tr.Property.ToString()));
            if (tr.Keyframes.Count >= 2)
            {
                writer.WriteString("easing", UiTweenTrack.ToCamelCase(tr.Easing.ToString()));
                writer.WritePropertyName("keyframes");
                writer.WriteStartArray();
                foreach (UiKeyframe kf in tr.Keyframes.OrderBy(static k => k.TimeSeconds))
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("time"); UiPropValue.WriteCanonicalNumber(writer, kf.TimeSeconds);
                    writer.WritePropertyName("value"); kf.Value.WriteJson(writer);
                    if (kf.Easing.HasValue) writer.WriteString("easing", UiTweenTrack.ToCamelCase(kf.Easing.Value.ToString()));
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            else
            {
                writer.WritePropertyName("from"); tr.From.WriteJson(writer);
                writer.WritePropertyName("to"); tr.To.WriteJson(writer);
                writer.WriteString("easing", UiTweenTrack.ToCamelCase(tr.Easing.ToString()));
                if (tr.DelaySeconds > 0f) { writer.WritePropertyName("delay"); UiPropValue.WriteCanonicalNumber(writer, tr.DelaySeconds); }
                if (MathF.Abs(tr.DurationSeconds - DurationSeconds) > 1e-4f) { writer.WritePropertyName("duration"); UiPropValue.WriteCanonicalNumber(writer, tr.DurationSeconds); }
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

// Declarative state/overlay transition linking controller page switches or overlay open/close to an animation timeline (Spec 0262 R1).
public sealed class UiTransitionDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Trigger { get; set; } = "controller";
    public string Source { get; set; } = string.Empty;
    public string? FromState { get; set; }
    public string ToState { get; set; } = string.Empty;
    public string Animation { get; set; } = string.Empty;
    public UiInterruptPolicy InterruptPolicy { get; set; } = UiInterruptPolicy.Reset;
    public bool ResetOnReopen { get; set; } = true;

    public bool Matches(string trigger, string source, string? fromState, string toState)
    {
        if (!string.Equals(Trigger, trigger, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Source, source, StringComparison.Ordinal)) return false;
        if (!string.Equals(ToState, toState, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(FromState) || string.Equals(FromState, "*", StringComparison.Ordinal)) return true;
        return string.Equals(FromState, fromState, StringComparison.Ordinal);
    }

    public UiTransitionDefinition DeepClone() => new()
    {
        Name = Name,
        Trigger = Trigger,
        Source = Source,
        FromState = FromState,
        ToState = ToState,
        Animation = Animation,
        InterruptPolicy = InterruptPolicy,
        ResetOnReopen = ResetOnReopen,
    };

    public static UiTransitionDefinition ParseJson(JsonElement el, List<UiDiagnostic> diagnostics)
    {
        var def = new UiTransitionDefinition
        {
            Name = el.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "") : "",
            Trigger = el.TryGetProperty("trigger", out JsonElement tr) && tr.ValueKind == JsonValueKind.String ? (tr.GetString() ?? "controller") : "controller",
            Source = el.TryGetProperty("source", out JsonElement s) && s.ValueKind == JsonValueKind.String ? (s.GetString() ?? "") : "",
            FromState = el.TryGetProperty("from", out JsonElement f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null,
            ToState = el.TryGetProperty("to", out JsonElement to) && to.ValueKind == JsonValueKind.String ? (to.GetString() ?? "") : "",
            Animation = el.TryGetProperty("animation", out JsonElement a) && a.ValueKind == JsonValueKind.String ? (a.GetString() ?? "") : "",
            ResetOnReopen = !el.TryGetProperty("resetOnReopen", out JsonElement r) || r.ValueKind != JsonValueKind.False,
        };
        if (el.TryGetProperty("interrupt", out JsonElement ipEl) && ipEl.ValueKind == JsonValueKind.String)
        {
            if (Enum.TryParse<UiInterruptPolicy>(ipEl.GetString(), ignoreCase: true, out UiInterruptPolicy ip))
                def.InterruptPolicy = ip;
            else
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Unknown interrupt policy '{ipEl.GetString()}' on transition '{def.Name}'.", property: "interrupt"));
        }
        return def;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        writer.WriteString("trigger", Trigger);
        writer.WriteString("source", Source);
        if (!string.IsNullOrEmpty(FromState)) writer.WriteString("from", FromState);
        writer.WriteString("to", ToState);
        writer.WriteString("animation", Animation);
        if (InterruptPolicy != UiInterruptPolicy.Reset) writer.WriteString("interrupt", UiTweenTrack.ToCamelCase(InterruptPolicy.ToString()));
        if (!ResetOnReopen) writer.WriteBoolean("resetOnReopen", false);
        writer.WriteEndObject();
    }
}
