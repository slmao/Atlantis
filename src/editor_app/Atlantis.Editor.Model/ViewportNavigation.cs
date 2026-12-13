using System;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public enum ViewDirection { Front, Back, Left, Right, Top, Bottom }

public enum ViewportMotionKind
{
    Orbit,
    Look,
    Pan,
    Dolly,
    DollyDrag,
    Fly,
    ScaleFlySpeed,
}

/// <summary>
/// A queued or immediate edit-mode camera motion targeting <see cref="EditorCamera"/>.
/// Replayed identically by <see cref="Apply"/> when a discrete navigation settles.
/// </summary>
public readonly record struct ViewportMotion(
    ViewportMotionKind Kind,
    float X,
    float Y,
    float Z = 0,
    float Scalar = 0,
    bool Flag = false)
{
    public bool IsDolly => Kind == ViewportMotionKind.Dolly;

    public static ViewportMotion Orbit(float dx, float dy) => new(ViewportMotionKind.Orbit, dx, dy);
    public static ViewportMotion Look(float dx, float dy) => new(ViewportMotionKind.Look, dx, dy);
    public static ViewportMotion Pan(float dx, float dy, float viewportHeightPixels) =>
        new(ViewportMotionKind.Pan, dx, dy, Scalar: viewportHeightPixels);
    public static ViewportMotion Dolly(float notches) => new(ViewportMotionKind.Dolly, notches, 0);
    public static ViewportMotion DollyDrag(float dy) => new(ViewportMotionKind.DollyDrag, 0, dy);
    public static ViewportMotion Fly(Vector3 direction, float deltaSeconds, bool fast) =>
        new(ViewportMotionKind.Fly, direction.X, direction.Y, direction.Z, Scalar: deltaSeconds, Flag: fast);
    public static ViewportMotion ScaleFlySpeed(float notches) => new(ViewportMotionKind.ScaleFlySpeed, notches, 0);

    public void Apply(EditorCamera camera)
    {
        switch (Kind)
        {
            case ViewportMotionKind.Orbit:
                camera.Orbit(X, Y);
                break;
            case ViewportMotionKind.Look:
                camera.Look(X, Y);
                break;
            case ViewportMotionKind.Pan:
                camera.Pan(X, Y, Scalar);
                break;
            case ViewportMotionKind.Dolly:
                camera.Dolly(X);
                break;
            case ViewportMotionKind.DollyDrag:
                camera.DollyDrag(Y);
                break;
            case ViewportMotionKind.Fly:
                camera.Fly(new Vector3(X, Y, Z), Scalar, Flag);
                break;
            case ViewportMotionKind.ScaleFlySpeed:
                camera.ScaleFlySpeed(X);
                break;
        }
    }
}

public enum ViewportButton
{
    Left,
    Middle,
    Right,
}

public enum ViewportGestureKind
{
    None,
    LeftOrbit,
    AltLeftOrbit,
    MiddlePan,
    RightLookFly,
    AltRightDolly,
}

[Flags]
public enum ViewportFlyKeys
{
    None = 0,
    Forward = 1 << 0,
    Backward = 1 << 1,
    Left = 1 << 2,
    Right = 1 << 3,
    Up = 1 << 4,
    Down = 1 << 5,
    Fast = 1 << 6,
}

public readonly record struct ViewportGestureStart(ViewportGestureKind Gesture, bool Capture, bool CancelAltMenu);

public readonly record struct ViewportPointerEnd(bool ReleaseCapture, bool TriggerPick, bool TogglePick);

public readonly record struct ViewportWheelResult(ViewportMotion Motion, bool IsFlySpeed);

/// <summary>
/// UI-free edit-mode viewport navigation gesture state machine (Spec 0186 R1).
/// Tracks active mouse navigation gestures, held WASD/QE/Shift fly keys, click-vs-drag detection,
/// and unconditional capture/key cancellation. Not thread-safe (UI thread only).
/// </summary>
public sealed class ViewportNavigationSession
{
    public const float DragThresholdPixels = 3.0f;
    public const double MaxFlyDeltaSeconds = 0.1;

    private ViewportGestureKind _gesture = ViewportGestureKind.None;
    private (int X, int Y) _start;
    private (int X, int Y) _last;
    private bool _dragging;
    private bool _pressControl;
    private ViewportFlyKeys _flyKeys = ViewportFlyKeys.None;

    public ViewportGestureKind ActiveGesture => _gesture;
    public bool IsActive => _gesture != ViewportGestureKind.None;
    public bool IsDragging => _dragging;
    public bool IsFlyActive => _gesture == ViewportGestureKind.RightLookFly;
    public ViewportFlyKeys HeldFlyKeys => _flyKeys;

    public ViewportGestureStart BeginPointer(ViewportButton button, int x, int y, bool alt, bool control, bool shift = false)
    {
        _start = (x, y);
        _last = (x, y);
        _pressControl = control;
        _flyKeys = ViewportFlyKeys.None;
        switch (button)
        {
            case ViewportButton.Left:
                _gesture = alt ? ViewportGestureKind.AltLeftOrbit : ViewportGestureKind.LeftOrbit;
                _dragging = alt;
                return new(_gesture, Capture: alt, CancelAltMenu: alt);
            case ViewportButton.Middle:
                _gesture = ViewportGestureKind.MiddlePan;
                _dragging = true;
                return new(_gesture, Capture: true, CancelAltMenu: alt);
            case ViewportButton.Right:
                _gesture = alt ? ViewportGestureKind.AltRightDolly : ViewportGestureKind.RightLookFly;
                _dragging = true;
                if (_gesture == ViewportGestureKind.RightLookFly && shift) _flyKeys |= ViewportFlyKeys.Fast;
                return new(_gesture, Capture: true, CancelAltMenu: alt);
            default:
                _gesture = ViewportGestureKind.None;
                _dragging = false;
                return new(ViewportGestureKind.None, Capture: false, CancelAltMenu: false);
        }
    }

    public (ViewportMotion? Motion, bool StartCapture) MovePointer(int x, int y, float speed, float viewportHeightPixels)
    {
        if (_gesture == ViewportGestureKind.None) return (null, false);
        bool startedCapture = false;
        if (!_dragging && MathF.Max(MathF.Abs(x - _start.X), MathF.Abs(y - _start.Y)) > DragThresholdPixels)
        {
            _dragging = true;
            startedCapture = true;
        }
        int dx = x - _last.X;
        int dy = y - _last.Y;
        _last = (x, y);
        if (!_dragging || (dx == 0 && dy == 0)) return (null, startedCapture);

        float sx = dx * speed;
        float sy = dy * speed;
        ViewportMotion? motion = _gesture switch
        {
            ViewportGestureKind.LeftOrbit or ViewportGestureKind.AltLeftOrbit => ViewportMotion.Orbit(sx, sy),
            ViewportGestureKind.MiddlePan => ViewportMotion.Pan(sx, sy, viewportHeightPixels),
            ViewportGestureKind.RightLookFly => ViewportMotion.Look(sx, sy),
            ViewportGestureKind.AltRightDolly => ViewportMotion.DollyDrag(sy),
            _ => null,
        };
        return (motion, startedCapture);
    }

    public ViewportPointerEnd EndPointer(ViewportButton button)
    {
        if (!Matches(_gesture, button)) return new(false, false, false);
        bool triggerPick = _gesture == ViewportGestureKind.LeftOrbit && !_dragging;
        bool togglePick = triggerPick && _pressControl;
        bool releaseCapture = _dragging || _gesture != ViewportGestureKind.LeftOrbit;
        Reset();
        return new(releaseCapture, triggerPick, togglePick);
    }

    public ViewportWheelResult Wheel(float notches, float speed) =>
        IsFlyActive
            ? new(ViewportMotion.ScaleFlySpeed(notches), IsFlySpeed: true)
            : new(ViewportMotion.Dolly(notches * speed), IsFlySpeed: false);

    public bool SetFlyKey(ViewportFlyKeys key, bool down)
    {
        if (key == ViewportFlyKeys.None) return false;
        if (!down)
        {
            bool changed = (_flyKeys & key) != 0;
            _flyKeys &= ~key;
            return changed;
        }
        if (!IsFlyActive) return false;
        _flyKeys |= key;
        return true;
    }

    public ViewportMotion? FlyTick(double elapsedSeconds, float speedMultiplier)
    {
        if (!IsFlyActive || !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0 ||
            !float.IsFinite(speedMultiplier) || speedMultiplier <= 0.0f)
            return null;
        float right = ((_flyKeys & ViewportFlyKeys.Right) != 0 ? 1f : 0f) - ((_flyKeys & ViewportFlyKeys.Left) != 0 ? 1f : 0f);
        float up = ((_flyKeys & ViewportFlyKeys.Up) != 0 ? 1f : 0f) - ((_flyKeys & ViewportFlyKeys.Down) != 0 ? 1f : 0f);
        float forward = ((_flyKeys & ViewportFlyKeys.Forward) != 0 ? 1f : 0f) - ((_flyKeys & ViewportFlyKeys.Backward) != 0 ? 1f : 0f);
        var direction = new Vector3(right, up, forward);
        float lengthSquared = direction.LengthSquared();
        if (lengthSquared == 0.0f) return null;
        if (lengthSquared > 1.0f) direction /= MathF.Sqrt(lengthSquared);
        float dt = (float)Math.Min(elapsedSeconds, MaxFlyDeltaSeconds) * speedMultiplier;
        return ViewportMotion.Fly(direction, dt, fast: (_flyKeys & ViewportFlyKeys.Fast) != 0);
    }

    public bool Cancel()
    {
        bool hadGesture = _gesture != ViewportGestureKind.None || _flyKeys != ViewportFlyKeys.None;
        Reset();
        return hadGesture;
    }

    private void Reset()
    {
        _gesture = ViewportGestureKind.None;
        _dragging = false;
        _pressControl = false;
        _flyKeys = ViewportFlyKeys.None;
    }

    private static bool Matches(ViewportGestureKind gesture, ViewportButton button) => gesture switch
    {
        ViewportGestureKind.LeftOrbit or ViewportGestureKind.AltLeftOrbit => button == ViewportButton.Left,
        ViewportGestureKind.MiddlePan => button == ViewportButton.Middle,
        ViewportGestureKind.RightLookFly or ViewportGestureKind.AltRightDolly => button == ViewportButton.Right,
        _ => false,
    };
}

public enum ViewportPickOutcome
{
    Selected,
    Cleared,
    Toggled,
    PreservedOnMiss,
    LimitReached,
}

/// <summary>UI-free viewport pick selection semantics for plain and Ctrl+Left-Click picks (Spec 0186 R3).</summary>
public static class ViewportPickSelection
{
    public static ViewportPickOutcome Apply(Selection selection, EntityGuid? hit, bool toggle)
    {
        if (!toggle)
        {
            selection.Select(hit);
            return hit.HasValue ? ViewportPickOutcome.Selected : ViewportPickOutcome.Cleared;
        }
        if (hit is not EntityGuid entity) return ViewportPickOutcome.PreservedOnMiss;
        return selection.Toggle(entity) ? ViewportPickOutcome.Toggled : ViewportPickOutcome.LimitReached;
    }
}

public static class NavigationFraming
{
    public static EditorCamera? Direction(EditorCamera current, ViewDirection direction, int width, int height)
    {
        const float halfTurn = MathF.PI;
        (float yaw, float pitch) = direction switch
        {
            ViewDirection.Back => (halfTurn, 0f),
            ViewDirection.Left => (-halfTurn / 2, 0f),
            ViewDirection.Right => (halfTurn / 2, 0f),
            ViewDirection.Top => (0f, -EditorCamera.MaxPitchRadians),
            ViewDirection.Bottom => (0f, EditorCamera.MaxPitchRadians),
            _ => (0f, 0f),
        };
        EditorCamera candidate = current.Copy();
        candidate.PlaceAtPivot(current.Pivot(), current.PivotDistance, yaw, pitch);
        return Projection(candidate.Pose(), width, height) is null ? null : candidate;
    }

    public static EditorCamera? Focus(EditorCamera current, Vector3 low, Vector3 high, int width, int height)
    {
        if (width <= 0 || height <= 0 || !Finite(low) || !Finite(high) ||
            low.X > high.X || low.Y > high.Y || low.Z > high.Z) return null;
        CameraLens lens = current.Lens;
        var pivot = new Vector3((float)(((double)low.X + high.X) / 2), (float)(((double)low.Y + high.Y) / 2),
                                (float)(((double)low.Z + high.Z) / 2));
        double x = Math.Max((double)pivot.X - low.X, (double)high.X - pivot.X);
        double y = Math.Max((double)pivot.Y - low.Y, (double)high.Y - pivot.Y);
        double z = Math.Max((double)pivot.Z - low.Z, (double)high.Z - pivot.Z);
        double radius = 1.1 * Math.Sqrt(x * x + y * y + z * z);
        double v = lens.FovYRadians / 2.0;
        double h = Math.Atan(Math.Tan(v) * width / height);
        double near = lens.NearZ + radius;
        double far = lens.FarZ - radius;
        if (!(near < far)) return null;
        double distance = radius > 0
            ? Math.Max(Math.Max(near, radius / Math.Sin(Math.Min(v, h))), EditorCamera.MinPivotDistance)
            : Math.Clamp(current.PivotDistance, near + (far - near) * 0.001, far - (far - near) * 0.001);
        if (!double.IsFinite(distance) || distance > far) return null;
        EditorCamera candidate = current.Copy();
        candidate.PlaceAtPivot(pivot, distance);
        if (Projection(candidate.Pose(), width, height) is not CameraMatrices projection) return null;
        for (int corner = 0; corner < 8; ++corner)
        {
            var point = new Vector3((corner & 1) == 0 ? low.X : high.X, (corner & 2) == 0 ? low.Y : high.Y,
                                    (corner & 4) == 0 ? low.Z : high.Z);
            if (CameraConvention.ProjectToNdc(projection, point) is not Vector2 ndc ||
                !float.IsFinite(ndc.X) || !float.IsFinite(ndc.Y) || MathF.Abs(ndc.X) > 1 || MathF.Abs(ndc.Y) > 1)
                return null;
            float depth = CameraConvention.ViewDepth(projection, point);
            if (!float.IsFinite(depth) || depth <= lens.NearZ || depth >= lens.FarZ) return null;
        }
        return candidate;
    }

    public static CameraMatrices? Projection(CameraPose pose, int width, int height)
    {
        CameraLens lens = pose.Lens;
        if (width <= 0 || height <= 0 || !float.IsFinite(lens.FovYRadians) || lens.FovYRadians <= 0 ||
            lens.FovYRadians >= 3.1415926f || !float.IsFinite(lens.NearZ) || !float.IsFinite(lens.FarZ) ||
            lens.NearZ <= 0 || lens.FarZ <= lens.NearZ) return null;
        foreach (float value in pose.WorldMatrix)
            if (!float.IsFinite(value)) return null;
        CameraMatrices? matrices = CameraConvention.Matrices(pose, (float)width / height);
        if (matrices is null) return null;
        foreach (float value in matrices.View)
            if (!float.IsFinite(value)) return null;
        foreach (float value in matrices.Projection)
            if (!float.IsFinite(value)) return null;
        return matrices;
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
