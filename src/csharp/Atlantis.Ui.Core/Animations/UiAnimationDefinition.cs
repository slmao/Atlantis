using System;
using System.Collections.Generic;

namespace Atlantis.Ui.Core.Animations;

public enum UiEasingKind : byte
{
    Linear = 0,
    EaseOutCubic = 1,
    EaseInOutCubic = 2,
}

public enum UiAnimProperty : byte
{
    Opacity = 0,
    OffsetX = 1,
    OffsetY = 2,
    Scale = 3,
    Color = 4,
}

public sealed class UiTweenTrack
{
    public string Target { get; set; } = string.Empty;
    public UiAnimProperty Property { get; set; } = UiAnimProperty.Opacity;
    public UiPropValue From { get; set; } = UiPropValue.FromDouble(0.0);
    public UiPropValue To { get; set; } = UiPropValue.FromDouble(1.0);
    public UiEasingKind Easing { get; set; } = UiEasingKind.EaseOutCubic;
    public float DelaySeconds { get; set; }
    public float DurationSeconds { get; set; } = 0.25f;

    public UiTweenTrack DeepClone() => new()
    {
        Target = Target,
        Property = Property,
        From = From.DeepClone(),
        To = To.DeepClone(),
        Easing = Easing,
        DelaySeconds = DelaySeconds,
        DurationSeconds = DurationSeconds,
    };

    public static float EvaluateEasing(UiEasingKind kind, float t)
    {
        float x = Math.Clamp(t, 0f, 1f);
        return kind switch
        {
            UiEasingKind.Linear => x,
            UiEasingKind.EaseOutCubic => 1f - MathF.Pow(1f - x, 3f),
            UiEasingKind.EaseInOutCubic => x < 0.5f ? 4f * x * x * x : 1f - MathF.Pow(-2f * x + 2f, 3f) * 0.5f,
            _ => x,
        };
    }
}

// Declarative visual-channel UI animation (interpolates transient render overrides only; never mutates .ui.json).
public sealed class UiAnimationDefinition
{
    public string Name { get; set; } = string.Empty;
    public float DurationSeconds { get; set; } = 0.25f;
    public bool Loop { get; set; }
    public List<UiTweenTrack> Tracks { get; } = new();

    public UiAnimationDefinition DeepClone()
    {
        var copy = new UiAnimationDefinition { Name = Name, DurationSeconds = DurationSeconds, Loop = Loop };
        for (int i = 0; i < Tracks.Count; ++i) copy.Tracks.Add(Tracks[i].DeepClone());
        return copy;
    }
}
