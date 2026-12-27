using System;

namespace Atlantis.Editor.Model;

// Horizontal drag-scrub helper for non-Transform numeric Inspector fields (Spec 0337 R4).
public sealed class ScalarFieldScrub
{
    public const double DragActivationPixels = 3.0;

    public string FieldPath { get; }
    public float StartValue { get; }
    public float CurrentValue { get; private set; }
    public double StartPointerX { get; }
    public float Sensitivity { get; }
    public float SnapIncrement { get; }
    public float? MinValue { get; }
    public float? MaxValue { get; }
    public bool IsDragging { get; private set; }
    public bool HasChanged => MathF.Abs(CurrentValue - StartValue) > 1e-6f;

    public ScalarFieldScrub(string fieldPath, float startValue, double pointerX)
    {
        FieldPath = fieldPath;
        StartValue = startValue;
        CurrentValue = startValue;
        StartPointerX = pointerX;
        (Sensitivity, SnapIncrement, MinValue, MaxValue) = ProfileFor(fieldPath, startValue);
    }

    public (bool Activated, bool Changed, float Value) Update(double pointerX, bool fine, bool snap)
    {
        double dx = pointerX - StartPointerX;
        bool activated = false;
        if (!IsDragging)
        {
            if (Math.Abs(dx) < DragActivationPixels) return (false, false, CurrentValue);
            IsDragging = true;
            activated = true;
        }

        double scale = fine ? 0.1 : 1.0;
        float next = StartValue + (float)(dx * Sensitivity * scale);
        if (snap && SnapIncrement > 0f)
            next = MathF.Round(next / SnapIncrement) * SnapIncrement;
        if (MinValue is float lo && next < lo) next = lo;
        if (MaxValue is float hi && next > hi) next = hi;
        if (!float.IsFinite(next)) next = StartValue;

        bool changed = MathF.Abs(next - CurrentValue) > 1e-6f;
        CurrentValue = next;
        return (activated, changed, CurrentValue);
    }

    public static (float Sensitivity, float Snap, float? Min, float? Max) ProfileFor(string path, float current) => path switch
    {
        "Camera.fovYDegrees" => (0.25f, 5.0f, 10.0f, 150.0f),
        "Camera.nearZ" => (0.005f, 0.05f, 0.001f, 100.0f),
        "Camera.farZ" => (2.0f, 10.0f, 0.1f, 100000.0f),
        "Camera.exposureCompensationEv" => (0.02f, 0.25f, -12.0f, 12.0f),
        "Camera.lookLutStrength" => (0.005f, 0.1f, 0.0f, 1.0f),
        "Camera.bloom.strength" or "Camera.bloom.threshold" => (0.01f, 0.1f, 0.0f, 16.0f),
        "Camera.fog.density" => (0.001f, 0.01f, 0.0f, 10.0f),
        "Camera.shadowGrade.strength" => (0.005f, 0.1f, 0.0f, 1.0f),
        "Light.intensity" => (MathF.Max(0.05f, MathF.Abs(current) * 0.01f), 0.5f, 0.0f, 100000.0f),
        "Light.range" => (0.1f, 1.0f, 0.01f, 10000.0f),
        _ => (MathF.Max(0.01f, MathF.Abs(current) * 0.005f), 0.1f, null, null),
    };
}
