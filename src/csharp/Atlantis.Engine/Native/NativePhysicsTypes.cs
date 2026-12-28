using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Blittable C ABI v1.34/v1.35 3D physics structs matching atlantis_runtime_capi.h byte-for-byte (Specs 0344 & 0348).

internal static class NativePhysicsConstants
{
    internal const uint RequiredAbiMinor = 34u;
    internal const uint RequiredP1AbiMinor = 35u;

    internal const uint CmdCreateBoxBody = 1u;
    internal const uint CmdDestroyBody = 2u;
    internal const uint CmdSetBodyEnabled = 3u;
    internal const uint CmdAddImpulse = 4u;
    internal const uint CmdTeleport = 5u;
    internal const uint CmdCreateBody = 6u;
    internal const uint CmdAddForce = 7u;
    internal const uint CmdSetVelocity = 8u;
    internal const uint CmdMoveKinematic = 9u;

    internal const byte FlagAllowSleep = 1 << 0;
    internal const byte FlagEnabled = 1 << 1;
    internal const byte FlagClearVelocity = 1 << 2;
    internal const byte FlagIsTrigger = 1 << 3;
    internal const byte FlagSetLinearVelocity = 1 << 4;
    internal const byte FlagSetAngularVelocity = 1 << 5;

    internal const uint EventContactEnter = 1u;
    internal const uint EventContactStay = 2u;
    internal const uint EventContactExit = 3u;
    internal const uint EventTriggerEnter = 4u;
    internal const uint EventTriggerStay = 5u;
    internal const uint EventTriggerExit = 6u;

    internal const uint QueryHitFlagIsTrigger = 1u << 0;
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

// 184-byte sequential layout matching AtlantisPhysicsCommandV2 in atlantis_runtime_capi.h (Spec 0348 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCommandV2
{
    public uint StructSize;
    public uint Kind;
    public NativePhysicsBodyHandle Handle;
    public NativeGuid EntityGuid;
    public ulong EntityGeneration;
    public byte MotionType;
    public byte ShapeKind;
    public byte MotionQuality;
    public byte Flags;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public float Mass;
    public float GravityFactor;
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float ShapeParam0;
    public float ShapeParam1;
    public float ShapeParam2;
    public float ScaleX;
    public float ScaleY;
    public float ScaleZ;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public float AngVelX;
    public float AngVelY;
    public float AngVelZ;
    public float VecParamX;
    public float VecParamY;
    public float VecParamZ;
    public uint Reserved;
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

// 120-byte sequential layout matching AtlantisPhysicsQueryV1 in atlantis_runtime_capi.h (Spec 0348 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsQuery
{
    public uint StructSize;
    public uint Kind;
    public uint LayerMask;
    public uint Flags;
    public uint MaxHits;
    public float MaxDistance;
    public NativePhysicsBodyHandle IgnoreBody;
    public NativeGuid IgnoreEntityGuid;
    public ulong IgnoreEntityGeneration;
    public float OriginX;
    public float OriginY;
    public float OriginZ;
    public float DirX;
    public float DirY;
    public float DirZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float ShapeParam0;
    public float ShapeParam1;
    public float ShapeParam2;
    public uint Reserved;
}

// 88-byte sequential layout matching AtlantisPhysicsQueryHitV1 in atlantis_runtime_capi.h (Spec 0348 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsQueryHit
{
    public uint QueryIndex;
    public uint Flags;
    public NativePhysicsBodyHandle Body;
    public NativeGuid EntityGuid;
    public ulong EntityGeneration;
    public uint ColliderId;
    public uint TagId;
    public uint SubShapeId;
    public float Distance;
    public float PointX;
    public float PointY;
    public float PointZ;
    public float NormalX;
    public float NormalY;
    public float NormalZ;
}

// 8-byte sequential layout matching AtlantisPhysicsQueryRangeV1 in atlantis_runtime_capi.h (Spec 0348 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsQueryRange
{
    public uint Offset;
    public uint Count;
}

// 136-byte sequential layout matching AtlantisPhysicsEventV1 in atlantis_runtime_capi.h (Spec 0348 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsEvent
{
    public uint Kind;
    public uint Flags;
    public NativePhysicsBodyHandle BodyA;
    public NativePhysicsBodyHandle BodyB;
    public NativeGuid EntityAGuid;
    public ulong EntityAGeneration;
    public NativeGuid EntityBGuid;
    public ulong EntityBGeneration;
    public uint TagIdA;
    public uint TagIdB;
    public uint ColliderIdA;
    public uint ColliderIdB;
    public float ContactPointX;
    public float ContactPointY;
    public float ContactPointZ;
    public float ContactNormalX;
    public float ContactNormalY;
    public float ContactNormalZ;
    public float PenetrationDepth;
    public float NormalImpulse;
}
