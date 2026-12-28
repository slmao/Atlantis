using System.Numerics;
using System.Runtime.InteropServices;

namespace Atlantis.Engine;

// Pure-managed C11-blittable P1 3D physics value components (Spec 0348 R5 / ADR 0382 D5; scene/Inspector binding deferred to P2).

// 20-byte sequential physics material & damping settings.
[StructLayout(LayoutKind.Sequential)]
public struct PhysicsMaterial3D
{
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public float GravityFactor;

    public static PhysicsMaterial3D Default => new()
    {
        Friction = 0.5f,
        Restitution = 0.0f,
        LinearDamping = 0.05f,
        AngularDamping = 0.05f,
        GravityFactor = 1.0f,
    };
}

// 28-byte sequential 3D rigidbody descriptor (omitting Rigidbody3D on a collider yields a Static body).
[StructLayout(LayoutKind.Sequential)]
public struct Rigidbody3D
{
    public float Mass;
    public byte MotionType;           // Physics3DMotionType
    public byte MotionQuality;        // Physics3DMotionQuality
    public byte AllowSleep;           // 0 = false, non-zero = true
    public byte SyncTransformToWorld; // 0 = false, non-zero = true
    public PhysicsMaterial3D Material;

    public static Rigidbody3D CreateDynamic(
        float mass = 1.0f,
        Physics3DMotionQuality quality = Physics3DMotionQuality.Discrete,
        PhysicsMaterial3D? material = null,
        bool allowSleep = true,
        bool syncTransformToWorld = true) => new()
    {
        Mass = mass,
        MotionType = (byte)Physics3DMotionType.Dynamic,
        MotionQuality = (byte)quality,
        AllowSleep = allowSleep ? (byte)1 : (byte)0,
        SyncTransformToWorld = syncTransformToWorld ? (byte)1 : (byte)0,
        Material = material ?? PhysicsMaterial3D.Default,
    };

    public static Rigidbody3D CreateKinematic(
        PhysicsMaterial3D? material = null,
        bool syncTransformToWorld = true) => new()
    {
        Mass = 0.0f,
        MotionType = (byte)Physics3DMotionType.Kinematic,
        MotionQuality = (byte)Physics3DMotionQuality.Discrete,
        AllowSleep = 0,
        SyncTransformToWorld = syncTransformToWorld ? (byte)1 : (byte)0,
        Material = material ?? PhysicsMaterial3D.Default,
    };
}

// 32-byte sequential 3D oriented box collider descriptor.
[StructLayout(LayoutKind.Sequential)]
public struct BoxCollider3D
{
    public Vector3 HalfExtents;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public byte IsTrigger;
    public byte Enabled;
    public byte Reserved0;
    public byte Reserved1;

    public static BoxCollider3D Create(
        Vector3 halfExtents,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        bool isTrigger = false,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true) => new()
    {
        HalfExtents = halfExtents,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}

// 24-byte sequential 3D sphere collider descriptor.
[StructLayout(LayoutKind.Sequential)]
public struct SphereCollider3D
{
    public float Radius;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public byte IsTrigger;
    public byte Enabled;
    public byte Reserved0;
    public byte Reserved1;

    public static SphereCollider3D Create(
        float radius,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        bool isTrigger = false,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true) => new()
    {
        Radius = radius,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}

// 28-byte sequential 3D Y-axis capsule collider descriptor (total height = 2 * (HalfHeight + Radius)).
[StructLayout(LayoutKind.Sequential)]
public struct CapsuleCollider3D
{
    public float Radius;
    public float HalfHeight;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public byte IsTrigger;
    public byte Enabled;
    public byte Reserved0;
    public byte Reserved1;

    public static CapsuleCollider3D Create(
        float radius,
        float halfHeight,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        bool isTrigger = false,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true) => new()
    {
        Radius = radius,
        HalfHeight = halfHeight,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}
