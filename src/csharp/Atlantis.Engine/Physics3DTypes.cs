using System;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed public 3D physics types and interfaces backed by Jolt Physics via C ABI v1.34 (Spec 0344 R4).

public enum Physics3DMotionType : byte
{
    Static = 0,
    Dynamic = 1,
}

[Flags]
public enum Physics3DBodyStateFlags : uint
{
    None = 0u,
    IsSleeping = 1u << 0,
    JustSlept = 1u << 1,
    Teleported = 1u << 2,
}

public readonly record struct Physics3DBodyHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public sealed class Physics3DWorldConfig
{
    public Vector3 Gravity { get; set; } = new(0.0f, -9.81f, 0.0f);
    public uint MaxBodies { get; set; } = 4096u;
    public uint MaxBodyPairs { get; set; } = 16384u;
    public uint MaxContactConstraints { get; set; } = 16384u;
    public uint TempAllocatorBytes { get; set; } = 10u * 1024u * 1024u;
}

public struct BoxBodyCreateDesc
{
    public EntityRef Entity;
    public Physics3DMotionType MotionType;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 HalfExtents;
    public Vector3 Scale;
    public Vector3 LinearVelocity;
    public Vector3 AngularVelocity;
    public float Mass;
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public bool AllowSleep;
    public bool Enabled;
    public bool SyncTransformToWorld;

    public static BoxBodyCreateDesc CreateStatic(
        Vector3 position,
        Vector3 halfExtents,
        EntityRef entity = default,
        Quaternion? rotation = null) => new()
    {
        Entity = entity,
        MotionType = Physics3DMotionType.Static,
        Position = position,
        Rotation = rotation ?? Quaternion.Identity,
        HalfExtents = halfExtents,
        Scale = Vector3.One,
        Mass = 0.0f,
        Friction = 0.5f,
        Restitution = 0.0f,
        LinearDamping = 0.05f,
        AngularDamping = 0.05f,
        AllowSleep = true,
        Enabled = true,
        SyncTransformToWorld = false,
    };

    public static BoxBodyCreateDesc CreateDynamic(
        Vector3 position,
        Vector3 halfExtents,
        float mass = 1.0f,
        EntityRef entity = default,
        Quaternion? rotation = null,
        bool syncTransformToWorld = true) => new()
    {
        Entity = entity,
        MotionType = Physics3DMotionType.Dynamic,
        Position = position,
        Rotation = rotation ?? Quaternion.Identity,
        HalfExtents = halfExtents,
        Scale = Vector3.One,
        Mass = mass,
        Friction = 0.5f,
        Restitution = 0.0f,
        LinearDamping = 0.05f,
        AngularDamping = 0.05f,
        AllowSleep = true,
        Enabled = true,
        SyncTransformToWorld = syncTransformToWorld,
    };
}

public readonly record struct Physics3DBodyState(
    Physics3DBodyHandle Handle,
    EntityRef Entity,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    Physics3DBodyStateFlags Flags);

public readonly record struct Physics3DWorldStats(
    uint LiveBodies,
    uint ActiveDynamicBodies,
    uint MaxBodies,
    uint TempAllocatorBytes,
    ulong StepCount,
    long BoundaryCrossings);

public interface IPhysics3DView
{
    bool IsEnabled { get; }
    Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc);
    void DestroyBody(Physics3DBodyHandle handle);
    void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled);
    void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse);
    void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false);
    ReadOnlySpan<Physics3DBodyState> LastChangedBodies { get; }
    bool TryGetBodyState(Physics3DBodyHandle handle, out Physics3DBodyState state);
    Physics3DWorldStats GetStats();
}

// Opt-in module contract activating Jolt 3D physics identically in Live and ReplayRunner (Spec 0344 R4 / ADR 0378 D4).
public interface IPhysics3DModule
{
    Physics3DWorldConfig GetPhysics3DConfig();
}

// Optional post-physics hook for plain IGameModule implementations (SystemGameModule uses SystemPhase.FixedPostPhysics).
public interface IPhysics3DPostStep
{
    void OnPostPhysics(IGameContext context, float fixedDeltaTime);
}

// ADR-0050 (Ry * Rx * Rz) Euler <-> Quaternion conversion helpers for render-world writeback (Spec 0344 R4).
public static class Physics3DMath
{
    // Verifies C# unmanaged struct sizes and field offsets match C ABI v1.34 byte-for-byte (Spec 0344 R3).
    public static void VerifyNativeLayoutParity() => Native.NativePhysicsBridge.VerifyLayoutParity();

    public static Quaternion Adr0050EulerToQuaternion(Vector3 eulerRadians)
    {
        Quaternion qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, eulerRadians.Y);
        Quaternion qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, eulerRadians.X);
        Quaternion qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, eulerRadians.Z);
        return Quaternion.Normalize(qy * qx * qz);
    }

    public static Vector3 QuaternionToAdr0050Euler(Quaternion rotation)
    {
        double lenSq = (double)rotation.X * rotation.X + (double)rotation.Y * rotation.Y +
                       (double)rotation.Z * rotation.Z + (double)rotation.W * rotation.W;
        double inv = lenSq > 1e-12 ? 1.0 / Math.Sqrt(lenSq) : 0.0;
        double x = inv > 0.0 ? rotation.X * inv : 0.0;
        double y = inv > 0.0 ? rotation.Y * inv : 0.0;
        double z = inv > 0.0 ? rotation.Z * inv : 0.0;
        double w = inv > 0.0 ? rotation.W * inv : 1.0;

        double r00 = 1.0 - 2.0 * (y * y + z * z);
        double r02 = 2.0 * (x * z + y * w);
        double r10 = 2.0 * (x * y + z * w);
        double r11 = 1.0 - 2.0 * (x * x + z * z);
        double r12 = 2.0 * (y * z - x * w);
        double r20 = 2.0 * (x * z - y * w);
        double r22 = 1.0 - 2.0 * (x * x + y * y);

        double sinX = Math.Clamp(-r12, -1.0, 1.0);
        double ex;
        double ey;
        double ez;
        if (Math.Abs(sinX) < 0.999999)
        {
            ex = Math.Asin(sinX);
            ey = Math.Atan2(r02, r22);
            ez = Math.Atan2(r10, r11);
        }
        else
        {
            ex = Math.CopySign(Math.PI * 0.5, sinX);
            ey = Math.Atan2(-r20, r00);
            ez = 0.0;
        }
        return new Vector3((float)ex, (float)ey, (float)ez);
    }
}

public sealed class DisabledPhysics3DView : IPhysics3DView
{
    public static DisabledPhysics3DView Instance { get; } = new();

    private DisabledPhysics3DView() { }

    public bool IsEnabled => false;
    public ReadOnlySpan<Physics3DBodyState> LastChangedBodies => ReadOnlySpan<Physics3DBodyState>.Empty;

    public Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc) => throw NotEnabled();
    public void DestroyBody(Physics3DBodyHandle handle) => throw NotEnabled();
    public void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled) => throw NotEnabled();
    public void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse) => throw NotEnabled();
    public void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false) => throw NotEnabled();

    public bool TryGetBodyState(Physics3DBodyHandle handle, out Physics3DBodyState state)
    {
        state = default;
        return false;
    }

    public Physics3DWorldStats GetStats() => default;

    private static InvalidOperationException NotEnabled() =>
        new("Physics3D is not enabled for this module. Implement IPhysics3DModule to opt into Jolt 3D physics.");
}
