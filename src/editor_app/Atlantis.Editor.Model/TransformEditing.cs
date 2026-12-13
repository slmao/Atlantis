using System;
using System.Globalization;
using System.Numerics;

namespace Atlantis.Editor.Model;

public readonly record struct AxisScrubUpdate(
    bool Activated,
    bool Changed,
    Vector3 Vector,
    LocalTransform Local);

/// <summary>
/// UI-free horizontal pointer drag-scrubbing state machine for Inspector Transform X/Y/Z axis tags (Spec 0188 R2).
/// Supports drag threshold (preserving plain click-to-type), Shift 0.1x precision, Ctrl snap steps, non-zero scale
/// safety, and deterministic cancellation back to StartVector.
/// </summary>
public sealed class TransformAxisScrub
{
    public const double DragThresholdPixels = 3.0;

    public const string PositionPath = "Transform.localPosition";
    public const string RotationPath = "Transform.localEulerAnglesRadians";
    public const string ScalePath = "Transform.localScale";

    public string FieldPath { get; }
    public int AxisIndex { get; }
    public LocalTransform StartLocal { get; }
    public Vector3 StartVector { get; }
    public double StartPointerX { get; }
    public bool IsDragging { get; private set; }
    public Vector3 CurrentVector { get; private set; }
    public LocalTransform CurrentLocal { get; private set; }

    public TransformAxisScrub(string fieldPath, int axisIndex, LocalTransform startLocal, double startPointerX)
    {
        if (!IsTransformVectorPath(fieldPath))
            throw new ArgumentException("Unsupported Transform vector path: " + fieldPath, nameof(fieldPath));
        if (axisIndex is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(axisIndex));
        FieldPath = fieldPath;
        AxisIndex = axisIndex;
        StartLocal = startLocal;
        StartVector = VectorOf(startLocal, fieldPath);
        StartPointerX = startPointerX;
        CurrentVector = StartVector;
        CurrentLocal = startLocal;
    }

    public static bool IsTransformVectorPath(string path) =>
        path is PositionPath or RotationPath or ScalePath;

    public static float BaseSensitivity(string path) => path switch
    {
        PositionPath => 0.02f,
        RotationPath => 0.01f,
        ScalePath => 0.01f,
        _ => 0.01f,
    };

    public static float FineSensitivity(string path) => BaseSensitivity(path) * 0.1f;

    public static float SnapStep(string path) => SnapStep(path, GizmoSnapSettings.Default);

    public static float SnapStep(string path, GizmoSnapSettings settings) => path switch
    {
        PositionPath => settings.StepFor(GizmoMode.Translate),
        RotationPath => settings.StepFor(GizmoMode.Rotate),
        ScalePath => settings.StepFor(GizmoMode.Scale),
        _ => 0.1f,
    };

    public AxisScrubUpdate Update(double pointerX, bool fine, bool snap) =>
        Update(pointerX, fine, snap, GizmoSnapSettings.Default);

    public AxisScrubUpdate Update(double pointerX, bool fine, bool snap, GizmoSnapSettings snapSettings)
    {
        if (!double.IsFinite(pointerX))
            return new(false, false, CurrentVector, CurrentLocal);
        double dx = pointerX - StartPointerX;
        bool activated = false;
        if (!IsDragging)
        {
            if (Math.Abs(dx) < DragThresholdPixels)
                return new(false, false, StartVector, StartLocal);
            IsDragging = true;
            activated = true;
        }

        float sensitivity = fine ? FineSensitivity(FieldPath) : BaseSensitivity(FieldPath);
        float startAxis = ComponentOf(StartVector, AxisIndex);
        float value = startAxis + (float)(dx * sensitivity);
        if (snap)
        {
            float step = SnapStep(FieldPath, snapSettings);
            value = MathF.Round(value / step) * step;
            if (FieldPath == ScalePath && MathF.Abs(value) < step * 0.5f)
                value = startAxis < 0.0f ? -step : step;
        }
        if (!float.IsFinite(value))
            return new(activated, false, CurrentVector, CurrentLocal);
        if (value == 0.0f) value = 0.0f; // normalize -0.0f to +0.0f

        Vector3 nextVector = WithComponent(StartVector, AxisIndex, value);
        LocalTransform nextLocal = WithVector(StartLocal, FieldPath, nextVector);
        bool changed = BitConverter.SingleToInt32Bits(nextVector.X) != BitConverter.SingleToInt32Bits(CurrentVector.X) ||
                       BitConverter.SingleToInt32Bits(nextVector.Y) != BitConverter.SingleToInt32Bits(CurrentVector.Y) ||
                       BitConverter.SingleToInt32Bits(nextVector.Z) != BitConverter.SingleToInt32Bits(CurrentVector.Z);
        CurrentVector = nextVector;
        CurrentLocal = nextLocal;
        return new(activated, changed, CurrentVector, CurrentLocal);
    }

    public bool HasChangedFromStart =>
        BitConverter.SingleToInt32Bits(CurrentVector.X) != BitConverter.SingleToInt32Bits(StartVector.X) ||
        BitConverter.SingleToInt32Bits(CurrentVector.Y) != BitConverter.SingleToInt32Bits(StartVector.Y) ||
        BitConverter.SingleToInt32Bits(CurrentVector.Z) != BitConverter.SingleToInt32Bits(StartVector.Z);

    public void Cancel()
    {
        IsDragging = false;
        CurrentVector = StartVector;
        CurrentLocal = StartLocal;
    }

    public static Vector3 VectorOf(LocalTransform local, string path) => path switch
    {
        PositionPath => local.Position,
        RotationPath => local.EulerRadians,
        ScalePath => local.Scale,
        _ => Vector3.Zero,
    };

    public static LocalTransform WithVector(LocalTransform local, string path, Vector3 value) => path switch
    {
        PositionPath => local with { Position = value },
        RotationPath => local with { EulerRadians = value },
        ScalePath => local with { Scale = value },
        _ => local,
    };

    private static float ComponentOf(Vector3 v, int axis) => axis switch
    {
        0 => v.X,
        1 => v.Y,
        _ => v.Z,
    };

    private static Vector3 WithComponent(Vector3 v, int axis, float value) => axis switch
    {
        0 => new Vector3(value, v.Y, v.Z),
        1 => new Vector3(v.X, value, v.Z),
        _ => new Vector3(v.X, v.Y, value),
    };
}

/// <summary>
/// UI-free linear RGB <-> sRGB preview &amp; #RRGGBB hex helpers for Inspector color fields (Spec 0188 R3).
/// </summary>
public static class InspectorColor
{
    public const string LightColorPath = "Light.color";
    public const string FogColorPath = "Camera.fog.color";

    public static bool IsColorField(InspectorField field) =>
        field.Control == FieldControl.Float3 && field.Path is LightColorPath or FogColorPath;

    public static bool HasHdrComponents(Vector3 linear) =>
        linear.X > 1.0f || linear.Y > 1.0f || linear.Z > 1.0f;

    public static float LinearToSrgbChannel(float linear)
    {
        if (!float.IsFinite(linear)) return 0.0f;
        float c = Math.Clamp(linear, 0.0f, 1.0f);
        return c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1.0f / 2.4f) - 0.055f;
    }

    public static float SrgbToLinearChannel(float srgb)
    {
        if (!float.IsFinite(srgb)) return 0.0f;
        float c = Math.Clamp(srgb, 0.0f, 1.0f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    public static (byte R, byte G, byte B) ToPreviewSrgb(Vector3 linear) => (
        ToByte(LinearToSrgbChannel(linear.X)),
        ToByte(LinearToSrgbChannel(linear.Y)),
        ToByte(LinearToSrgbChannel(linear.Z)));

    public static Vector3 FromPreviewSrgb(byte r, byte g, byte b) => new(
        SrgbToLinearChannel(r / 255.0f),
        SrgbToLinearChannel(g / 255.0f),
        SrgbToLinearChannel(b / 255.0f));

    public static string ToHex(Vector3 linear)
    {
        var (r, g, b) = ToPreviewSrgb(linear);
        return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
    }

    public static bool TryParseHex(string? text, out Vector3 linear)
    {
        linear = Vector3.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#') span = span[1..];
        if (span.Length != 6) return false;
        if (!byte.TryParse(span[0..2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(span[2..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(span[4..6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte b))
            return false;
        linear = FromPreviewSrgb(r, g, b);
        return true;
    }

    public static string FormatLinearVec3(Vector3 color) =>
        InspectorModel.FormatVec3(new Vector3(
            float.IsFinite(color.X) ? MathF.Max(0.0f, color.X) : 0.0f,
            float.IsFinite(color.Y) ? MathF.Max(0.0f, color.Y) : 0.0f,
            float.IsFinite(color.Z) ? MathF.Max(0.0f, color.Z) : 0.0f));

    private static byte ToByte(float unit) => (byte)Math.Clamp((int)MathF.Round(unit * 255.0f), 0, 255);
}
