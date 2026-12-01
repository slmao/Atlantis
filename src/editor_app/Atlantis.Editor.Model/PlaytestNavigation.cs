using System;
using System.Numerics;

namespace Atlantis.Editor.Model;

/// <summary>Transient first-person movement for the hosted play view.</summary>
public sealed class PlaytestNavigation
{
    [Flags]
    public enum Movement { Forward = 1, Backward = 2, Left = 4, Right = 8 }

    private const float UnitsPerSecond = 2f;
    private const float MaxSampleSeconds = 0.05f;
    private readonly EditorCamera _look = new();
    private Vector3 _eye;
    private Movement _held;

    private PlaytestNavigation(CameraPose start)
    {
        _look.Reset(start);
        _look.Look(0, 0); // Use the shared yaw/pitch convention without retaining the source roll or scale.
        _eye = _look.Eye;
    }

    public static PlaytestNavigation? Start(CameraPose start)
    {
        if (start.WorldMatrix.Length != 16 ||
            !Array.TrueForAll(start.WorldMatrix, float.IsFinite) ||
            !float.IsFinite(start.Lens.FovYRadians) || start.Lens.FovYRadians <= 0 || start.Lens.FovYRadians >= MathF.PI ||
            !float.IsFinite(start.Lens.NearZ) || start.Lens.NearZ <= 0 ||
            !float.IsFinite(start.Lens.FarZ) || start.Lens.FarZ <= start.Lens.NearZ)
            return null;

        var forward = new Vector3(-start.WorldMatrix[8], -start.WorldMatrix[9], -start.WorldMatrix[10]);
        float length = forward.Length();
        if (!float.IsFinite(length) || length <= 1e-6f ||
            new Vector2(forward.X / length, forward.Z / length).LengthSquared() <= 1e-12f)
            return null;

        return new(start);
    }

    public void SetMovement(Movement direction, bool down) =>
        _held = down ? _held | direction : _held & ~direction;

    public void ReleaseInput() => _held = 0;

    public bool Look(int dxPixels, int dyPixels)
    {
        if (dxPixels == 0 && dyPixels == 0) return false;
        _look.Look(dxPixels, dyPixels);
        return true;
    }

    public bool Advance(float elapsedSeconds)
    {
        int forward = Axis(Movement.Forward, Movement.Backward);
        int right = Axis(Movement.Right, Movement.Left);
        if ((forward == 0 && right == 0) || !float.IsFinite(elapsedSeconds) || elapsedSeconds <= 0)
            return false;

        Vector3 side = _look.Right();
        Vector3 levelForward = new(side.Z, 0, -side.X);
        Vector3 delta = Vector3.Normalize(forward * levelForward + right * side) *
                        (UnitsPerSecond * MathF.Min(elapsedSeconds, MaxSampleSeconds));
        Vector3 next = _eye + delta;
        if (next == _eye) return false;
        _eye = next;
        return true;
    }

    public CameraPose Pose()
    {
        CameraPose pose = _look.Pose();
        pose.WorldMatrix[12] = _eye.X;
        pose.WorldMatrix[13] = _eye.Y;
        pose.WorldMatrix[14] = _eye.Z;
        return pose;
    }

    private int Axis(Movement positive, Movement negative) =>
        ((_held & positive) != 0 ? 1 : 0) - ((_held & negative) != 0 ? 1 : 0);
}
