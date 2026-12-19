using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Standard collision and trigger bitmasks (Spec 0208 R3).
public static class PhysicsLayers
{
    public const uint None = 0u;
    public const uint World = 1u << 0;
    public const uint Player = 1u << 1;
    public const uint Trigger = 1u << 2;
    public const uint Hazard = 1u << 3;
    public const uint All = 0xFFFFFFFFu;
}

// Pure-value axis-aligned bounding box with slab raycast and capsule-feet helper (Spec 0208 R3).
public readonly record struct Aabb(Vector3 Min, Vector3 Max)
{
    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Size => Max - Min;
    public Vector3 HalfExtents => (Max - Min) * 0.5f;

    public static Aabb FromCenterHalfExtents(Vector3 center, Vector3 halfExtents) =>
        new(center - halfExtents, center + halfExtents);

    public static Aabb FromFeetCapsule(Vector3 feetPosition, float radius, float height) =>
        new(new Vector3(feetPosition.X - radius, feetPosition.Y, feetPosition.Z - radius),
            new Vector3(feetPosition.X + radius, feetPosition.Y + height, feetPosition.Z + radius));

    public bool Intersects(in Aabb other) =>
        Min.X < other.Max.X && Max.X > other.Min.X &&
        Min.Y < other.Max.Y && Max.Y > other.Min.Y &&
        Min.Z < other.Max.Z && Max.Z > other.Min.Z;

    public bool Contains(Vector3 point) =>
        point.X >= Min.X && point.X <= Max.X &&
        point.Y >= Min.Y && point.Y <= Max.Y &&
        point.Z >= Min.Z && point.Z <= Max.Z;

    public bool RayIntersect(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance, out Vector3 hitNormal)
    {
        hitDistance = 0.0f;
        hitNormal = Vector3.Zero;

        float tMin = 0.0f;
        float tMax = maxDistance;
        Vector3 nMin = Vector3.Zero;

        if (!ClipAxis(origin.X, direction.X, Min.X, Max.X, Vector3.UnitX, ref tMin, ref tMax, ref nMin)) return false;
        if (!ClipAxis(origin.Y, direction.Y, Min.Y, Max.Y, Vector3.UnitY, ref tMin, ref tMax, ref nMin)) return false;
        if (!ClipAxis(origin.Z, direction.Z, Min.Z, Max.Z, Vector3.UnitZ, ref tMin, ref tMax, ref nMin)) return false;

        if (tMax < 0.0f || tMin > tMax || tMin > maxDistance) return false;
        hitDistance = tMin;
        hitNormal = nMin;
        return true;
    }

    private static bool ClipAxis(
        float origin, float dir, float minB, float maxB, Vector3 axis,
        ref float tMin, ref float tMax, ref Vector3 nMin)
    {
        if (MathF.Abs(dir) < 1e-8f)
            return origin >= minB && origin <= maxB;

        float inv = 1.0f / dir;
        float t1 = (minB - origin) * inv;
        float t2 = (maxB - origin) * inv;
        Vector3 normal = -axis;
        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
            normal = axis;
        }
        if (t1 > tMin)
        {
            tMin = t1;
            nMin = normal;
        }
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }
}

public readonly record struct StaticCollider(EntityGuid Entity, Aabb Bounds, uint LayerMask, bool Enabled);

public readonly record struct TriggerVolume(EntityGuid Entity, Aabb Bounds, uint LayerMask, string Tag, bool Enabled);

// Scene-persisted C11-blittable static box collider component (32B, Spec 0221 R1).
[StructLayout(LayoutKind.Sequential)]
public struct BoxCollider
{
    public Vector3 LocalCenter;
    public Vector3 LocalHalfExtents;
    public uint LayerMask;
    public byte InheritScale;
    public byte InheritRotation;
    public byte Enabled;
}

// Scene-persisted C11-blittable trigger volume component (36B, Spec 0221 R1).
[StructLayout(LayoutKind.Sequential)]
public struct TriggerBox
{
    public Vector3 LocalCenter;
    public Vector3 LocalHalfExtents;
    public uint LayerMask;
    public uint TagId;
    public byte InheritScale;
    public byte InheritRotation;
    public byte Enabled;
}

public enum TriggerEventKind : byte
{
    Enter = 0,
    Stay = 1,
    Exit = 2,
}

public readonly record struct TriggerEvent(
    EntityGuid TriggerEntity,
    EntityGuid ActorEntity,
    string Tag,
    TriggerEventKind Kind);

public readonly record struct RaycastHit(EntityGuid Entity, Vector3 Point, Vector3 Normal, float Distance);

public sealed class CharacterControllerConfig
{
    public float Radius { get; set; } = 0.35f;
    public float Height { get; set; } = 1.6f;
    public float Gravity { get; set; } = 24.0f;
    public float MoveSpeed { get; set; } = 6.0f;
    public float AirControl { get; set; } = 0.75f;
    public float JumpSpeed { get; set; } = 9.5f;
    public float StepHeight { get; set; } = 0.35f;
    public float MaxSlopeDegrees { get; set; } = 45.0f;
    public float CoyoteTime { get; set; } = 0.1f;
    public float JumpBufferTime { get; set; } = 0.1f;
}

public readonly record struct CharacterMoveResult(
    Vector3 Position,
    Vector3 Velocity,
    bool IsGrounded,
    Vector3 GroundNormal,
    bool HitWall,
    bool HitCeiling,
    bool SteppedUp);
