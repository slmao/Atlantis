using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Blittable C ABI v1.33 3D physics structs matching atlantis_runtime_capi.h byte-for-byte (Spec 0344 R3).

internal static class NativePhysicsConstants
{
    internal const uint RequiredAbiMinor = 33u;
    internal const uint CmdCreateBoxBody = 1u;
    internal const uint CmdDestroyBody = 2u;
    internal const uint CmdSetBodyEnabled = 3u;
    internal const uint CmdAddImpulse = 4u;
    internal const uint CmdTeleport = 5u;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsBodyHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsWorldConfig
{
    public uint StructSize;
    public float GravityX;
    public float GravityY;
    public float GravityZ;
    public uint MaxBodies;
    public uint MaxBodyPairs;
    public uint MaxContactConstraints;
    public uint TempAllocatorBytes;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCommand
{
    public uint StructSize;
    public uint Kind;
    public NativePhysicsBodyHandle Handle;
    public NativeGuid EntityGuid;
    public ulong EntityGeneration;
    public byte MotionType;
    public byte AllowSleep;
    public byte Enabled;
    public byte ClearVelocity;
    public float Mass;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float HalfX;
    public float HalfY;
    public float HalfZ;
    public float ScaleX;
    public float ScaleY;
    public float ScaleZ;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public float AngVelX;
    public float AngVelY;
    public float AngVelZ;
    public float ImpX;
    public float ImpY;
    public float ImpZ;
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public uint Reserved;
    public uint Reserved2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsBodyState
{
    public NativePhysicsBodyHandle Handle;
    public NativeGuid EntityGuid;
    public ulong EntityGeneration;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public float AngVelX;
    public float AngVelY;
    public float AngVelZ;
    public uint Flags;
    public uint Reserved;
    public uint Reserved2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsWorldStats
{
    public uint StructSize;
    public uint LiveBodies;
    public uint ActiveDynamicBodies;
    public uint MaxBodies;
    public uint TempAllocatorBytes;
    public uint Reserved;
    public ulong StepCount;
}
