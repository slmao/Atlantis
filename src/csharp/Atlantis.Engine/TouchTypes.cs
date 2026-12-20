using System;
using System.Numerics;

namespace Atlantis.Engine;

// Multi-touch pointer phase matching AtlantisTouchPhase in C ABI v1.8 (Spec 0235 R3).
public enum TouchPhase : byte
{
    Began = 0,
    Moved = 1,
    Stationary = 2,
    Ended = 3,
    Cancelled = 4,
}

// Host lifecycle event kind matching AtlantisLifecycleEventKind in C ABI v1.8 (Spec 0235 R1/R3).
public enum HostLifecycleEvent : uint
{
    Pause = 0,
    Resume = 1,
    FocusLost = 2,
    FocusGained = 3,
    Quit = 4,
}

// Single active touch sample in viewport pixel coordinates (Spec 0235 R3).
public readonly record struct TouchPoint(
    int Id,
    TouchPhase Phase,
    Vector2 Position,
    Vector2 Delta,
    float Pressure = 1.0f)
{
    public const int MaxTouches = 10;

    public bool IsActive => Phase != TouchPhase.Ended && Phase != TouchPhase.Cancelled;
}

// Normalized [0..1] screen-space rectangular touch region bound to a semantic action (Spec 0235 R3).
public readonly record struct TouchActionRegion(float MinX, float MinY, float MaxX, float MaxY)
{
    public bool ContainsNormalized(float nx, float ny) =>
        nx >= MinX && nx <= MaxX && ny >= MinY && ny <= MaxY;
}

// Normalized [0..1] screen-space virtual 2D thumbstick bound to a semantic 2D axis (Spec 0235 R3).
public readonly record struct TouchStick2DRegion(float CenterX, float CenterY, float Radius, float DeadZone = 0.1f);
