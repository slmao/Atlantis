using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Blittable C ABI v1.34/v1.35/v1.37/v1.39/v1.42/v1.43/v1.45 3D physics structs matching atlantis_runtime_capi.h byte-for-byte (Specs 0344, 0348, 0350, 0354, 0356, 0358 & 0361).

internal static class NativePhysicsConstants
{
    internal const uint RequiredAbiMinor = 34u;
    internal const uint RequiredP1AbiMinor = 35u;
    internal const uint RequiredP2AbiMinor = 37u;
    internal const uint RequiredP3AbiMinor = 39u;
    internal const uint RequiredP4AAbiMinor = 42u;
    internal const uint RequiredP4BAbiMinor = 43u;
    internal const uint RequiredP5AbiMinor = 45u;

    internal const uint WorkerThreadsAuto = 0xFFFFFFFFu;
    internal const uint DeterminismFlagCrossPlatform = 1u << 0;
    internal const uint DeterminismFlagDoublePrecision = 1u << 1;

    internal const uint CmdCreateBoxBody = 1u;
    internal const uint CmdDestroyBody = 2u;
    internal const uint CmdSetBodyEnabled = 3u;
    internal const uint CmdAddImpulse = 4u;
    internal const uint CmdTeleport = 5u;
    internal const uint CmdCreateBody = 6u;
    internal const uint CmdAddForce = 7u;
    internal const uint CmdSetVelocity = 8u;
    internal const uint CmdMoveKinematic = 9u;

    internal const byte ShapeBox = 1;
    internal const byte ShapeSphere = 2;
    internal const byte ShapeCapsule = 3;
    internal const byte ShapeConvexHull = 4;
    internal const byte ShapeTriangleMesh = 5;
    internal const byte ShapeHeightField = 6;
    internal const byte ShapeCompound = 7;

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

    internal const uint DebugFlagSolidBodies = 1u << 0;
    internal const uint DebugFlagTriggers = 1u << 1;
    internal const uint DebugFlagSleeping = 1u << 2;
    internal const uint DebugFlagCenterOfMass = 1u << 3;
    internal const uint DebugFlagJoints = 1u << 4;
    internal const uint DebugFlagVehicles = 1u << 5;

    internal const uint CharCreateFlagEnableInnerBody = 1u << 0;
    internal const uint CharCreateFlagEnhancedInternalEdge = 1u << 1;
    internal const uint CharCreateFlagInheritGroundVelocity = 1u << 2;
    internal const uint CharCreateFlagPushDynamicBodies = 1u << 3;
    internal const uint CharCreateFlagSyncTransformToWorld = 1u << 4;

    internal const uint CharCtrlFlagJumpPressed = 1u << 0;
    internal const uint CharCtrlFlagJumpHeld = 1u << 1;
    internal const uint CharCtrlFlagUseRootMotion = 1u << 2;
    internal const uint CharCtrlFlagRootMotionIncludeY = 1u << 3;
    internal const uint CharCtrlFlagApplyRotation = 1u << 4;
    internal const uint CharCtrlFlagDisableStepUp = 1u << 5;
    internal const uint CharCtrlFlagDisableStickToFloor = 1u << 6;
    internal const uint CharCtrlFlagOverrideVerticalVelocity = 1u << 7;

    internal const uint CharTpFlagClearVelocity = 1u << 0;
    internal const uint CharTpFlagApplyRotation = 1u << 1;
    internal const uint CharTpFlagResetTimers = 1u << 2;

    internal const uint JointKindFixed = 1u;
    internal const uint JointKindHinge = 2u;
    internal const uint JointKindDistance = 3u;
    internal const uint JointKindSixDof = 4u;

    internal const uint JointCreateFlagEnabled = 1u << 0;
    internal const uint JointCreateFlagDisableConnectedCollision = 1u << 1;
    internal const uint JointCreateFlagAutoDetectAnchor = 1u << 2;
    internal const uint JointCreateFlagSwingPyramid = 1u << 3;

    internal const uint JointCtrlFlagSetEnabled = 1u << 0;
    internal const uint JointCtrlFlagEnabledValue = 1u << 1;
    internal const uint JointCtrlFlagSetMotor = 1u << 2;
    internal const uint JointCtrlFlagSetLimits = 1u << 3;
    internal const uint JointCtrlFlagSetSpring = 1u << 4;
    internal const uint JointCtrlFlagSetFriction = 1u << 5;
    internal const uint JointCtrlFlagWakeBodies = 1u << 6;

    internal const uint JointStateFlagEnabled = 1u << 0;
    internal const uint JointStateFlagBroken = 1u << 1;
    internal const uint JointStateFlagJustBroke = 1u << 2;
    internal const uint JointStateFlagMotorActive = 1u << 3;
    internal const uint JointStateFlagAtMinLimit = 1u << 4;
    internal const uint JointStateFlagAtMaxLimit = 1u << 5;

    internal const uint RagdollMaxParts = 64u;
    internal const uint VehicleMaxWheels = 16u;
    internal const uint VehicleMaxDifferentials = 4u;
    internal const uint VehicleMaxAntiRollBars = 4u;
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

// 16-byte sequential layout matching AtlantisPhysicsShapeHandle in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsShapeHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

// 80-byte (64-bit) sequential layout matching AtlantisPhysicsSubShapeDescV1 in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsSubShapeDesc
{
    public uint StructSize;
    public uint ShapeKind;
    public uint SubColliderId;
    public uint CookedBlobSize;
    public byte* CookedBlob;
    public float LocalPosX;
    public float LocalPosY;
    public float LocalPosZ;
    public float LocalRotX;
    public float LocalRotY;
    public float LocalRotZ;
    public float LocalRotW;
    public float LocalScaleX;
    public float LocalScaleY;
    public float LocalScaleZ;
    public float ShapeParam0;
    public float ShapeParam1;
    public float ShapeParam2;
    public uint Reserved;
}

// 160-byte (64-bit) sequential layout matching AtlantisPhysicsShapeCookDescV1 in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsShapeCookDesc
{
    public uint StructSize;
    public uint ShapeKind;
    public uint VertexFloatCount;
    public uint IndexCount;
    public uint HeightSampleCount;
    public uint HeightBlockSize;
    public uint CompoundChildCount;
    public uint Reserved;
    public float* VerticesXyz;
    public uint* Indices;
    public float* HeightSamples;
    public NativePhysicsSubShapeDesc* CompoundChildren;
    public float HeightOffsetX;
    public float HeightOffsetY;
    public float HeightOffsetZ;
    public float HeightScaleX;
    public float HeightScaleY;
    public float HeightScaleZ;
    public float ConvexHullMaxError;
    public float SimplifyTargetRatio;
    public fixed byte SourceContentSha256[32];
    public fixed byte ConfigSha256[32];
}

// 216-byte sequential layout matching AtlantisPhysicsCommandV3 in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCommandV3
{
    public uint StructSize;
    public uint Kind;
    public NativePhysicsBodyHandle Handle;
    public NativeGuid EntityGuid;
    public ulong EntityGeneration;
    public NativePhysicsShapeHandle ShapeHandle;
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
    public float LocalCenterX;
    public float LocalCenterY;
    public float LocalCenterZ;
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
    public uint Reserved2;
}

// 16-byte sequential layout matching AtlantisPhysicsDebugDrawOptionsV1 in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsDebugDrawOptions
{
    public uint StructSize;
    public uint Flags;
    public uint MaxSegments;
    public uint Reserved;
}

// 40-byte sequential layout matching AtlantisDebugLineV1 in atlantis_runtime_capi.h (Spec 0350 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeDebugLine
{
    public float AX;
    public float AY;
    public float AZ;
    public float BX;
    public float BY;
    public float BZ;
    public float R;
    public float G;
    public float B;
    public float A;
}

// 16-byte sequential layout matching AtlantisPhysicsCharacterHandle in atlantis_runtime_capi.h (Spec 0354 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCharacterHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

// 120-byte sequential layout matching AtlantisPhysicsCharacterCreateDescV1 in atlantis_runtime_capi.h (Spec 0354 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCharacterCreateDesc
{
    public uint StructSize;
    public uint Flags;
    public ulong EntityGeneration;
    public NativeGuid Entity;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float Radius;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float Height;
    public float Mass;
    public float MaxStrength;
    public float MaxSlopeRadians;
    public float MaxStepHeight;
    public float StickToFloorStepDown;
    public float CharacterPadding;
    public float PredictiveContactDistance;
    public float PenetrationRecoverySpeed;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public uint Reserved;
}

// 88-byte sequential layout matching AtlantisPhysicsCharacterControlV1 in atlantis_runtime_capi.h (Spec 0354 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCharacterControl
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsCharacterHandle Character;
    public float DesiredVelX;
    public float DesiredVelY;
    public float DesiredVelZ;
    public float GravityFactor;
    public float RootMotionX;
    public float RootMotionY;
    public float RootMotionZ;
    public float AirControl;
    public float FacingRotX;
    public float FacingRotY;
    public float FacingRotZ;
    public float FacingRotW;
    public float JumpSpeed;
    public float CoyoteTime;
    public float JumpBufferTime;
    public uint Reserved;
}

// 64-byte sequential layout matching AtlantisPhysicsCharacterTeleportV1 in atlantis_runtime_capi.h (Spec 0354 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCharacterTeleport
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsCharacterHandle Character;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
}

// 216-byte sequential layout matching AtlantisPhysicsCharacterStateV1 in atlantis_runtime_capi.h (Spec 0354 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsCharacterState
{
    public uint StructSize;
    public uint GroundState;
    public ulong EntityGeneration;
    public ulong GroundEntityGeneration;
    public NativeGuid Entity;
    public NativeGuid GroundEntity;
    public NativePhysicsCharacterHandle Character;
    public NativePhysicsBodyHandle InnerBody;
    public NativePhysicsBodyHandle GroundBody;
    public float PosX;
    public float PosY;
    public float PosZ;
    public uint Flags;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public uint Reserved0;
    public float ActualDispX;
    public float ActualDispY;
    public float ActualDispZ;
    public uint Reserved1;
    public float GroundPosX;
    public float GroundPosY;
    public float GroundPosZ;
    public uint Reserved2;
    public float GroundNormX;
    public float GroundNormY;
    public float GroundNormZ;
    public uint Reserved3;
    public float GroundVelX;
    public float GroundVelY;
    public float GroundVelZ;
    public uint Reserved4;
}

// 16-byte sequential layout matching AtlantisPhysicsJointHandle in atlantis_runtime_capi.h (Spec 0356 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsJointHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

// 256-byte sequential layout matching AtlantisPhysicsJointCreateDescV1 in atlantis_runtime_capi.h (Spec 0356 R2).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsJointCreateDesc
{
    public uint StructSize;
    public uint Kind;
    public uint Space;
    public uint Flags;
    public NativePhysicsBodyHandle BodyA;
    public NativePhysicsBodyHandle BodyB;
    public float AnchorAX;
    public float AnchorAY;
    public float AnchorAZ;
    public uint TagId;
    public float AnchorBX;
    public float AnchorBY;
    public float AnchorBZ;
    public uint SpringMode;
    public float AxisAX;
    public float AxisAY;
    public float AxisAZ;
    public float MotorFrequency;
    public float NormalAX;
    public float NormalAY;
    public float NormalAZ;
    public float MotorDamping;
    public float AxisBX;
    public float AxisBY;
    public float AxisBZ;
    public float MotorMaxForce;
    public float NormalBX;
    public float NormalBY;
    public float NormalBZ;
    public float MotorMaxTorque;
    public fixed float LimitsMin[6];
    public fixed float LimitsMax[6];
    public fixed float SpringFrequency[3];
    public float BreakForce;
    public fixed float SpringDamping[3];
    public float BreakTorque;
    public fixed float MaxFriction[6];
    public byte VelocityStepsOverride;
    public byte PositionStepsOverride;
    public byte Reserved0;
    public byte Reserved1;
    public uint Reserved2;
}

// 112-byte sequential layout matching AtlantisPhysicsJointControlV1 in atlantis_runtime_capi.h (Spec 0356 R2).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsJointControl
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsJointHandle Joint;
    public fixed byte MotorStates[6];
    public byte SpringMode;
    public byte Reserved0;
    public float TargetLinVelX;
    public float TargetLinVelY;
    public float TargetLinVelZ;
    public float TargetAngularScalar;
    public float TargetPosX;
    public float TargetPosY;
    public float TargetPosZ;
    public float MaxFrictionScalar;
    public float TargetAngVelX;
    public float TargetAngVelY;
    public float TargetAngVelZ;
    public float SpringFrequency;
    public float TargetOrientX;
    public float TargetOrientY;
    public float TargetOrientZ;
    public float TargetOrientW;
    public float LimitMin;
    public float LimitMax;
    public float SpringDamping;
    public float MotorMaxTorqueOrForce;
}

// 128-byte sequential layout matching AtlantisPhysicsJointStateV1 in atlantis_runtime_capi.h (Spec 0356 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsJointState
{
    public uint StructSize;
    public uint Kind;
    public uint Flags;
    public uint TagId;
    public NativePhysicsJointHandle Joint;
    public NativePhysicsBodyHandle BodyA;
    public NativePhysicsBodyHandle BodyB;
    public NativeGuid EntityA;
    public NativeGuid EntityB;
    public ulong EntityAGeneration;
    public ulong EntityBGeneration;
    public float CurrentAngle;
    public float CurrentDistance;
    public float AppliedForce;
    public float AppliedTorque;
}

// 16-byte sequential layout matching AtlantisPhysicsRagdollHandle in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsRagdollHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

// 176-byte sequential layout matching AtlantisPhysicsRagdollPartDescV1 in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsRagdollPartDesc
{
    public uint StructSize;
    public int ParentIndex;
    public ulong EntityGeneration;
    public NativeGuid Entity;
    public uint JointKind;
    public uint ShapeKind;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float Mass;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float ShapeParam0;
    public float ShapeParam1;
    public float ShapeParam2;
    public float Friction;
    public float JointPosX;
    public float JointPosY;
    public float JointPosZ;
    public float Restitution;
    public float JointTwistAxisX;
    public float JointTwistAxisY;
    public float JointTwistAxisZ;
    public float LinearDamping;
    public float JointPlaneAxisX;
    public float JointPlaneAxisY;
    public float JointPlaneAxisZ;
    public float AngularDamping;
    public float NormalHalfConeRadians;
    public float PlaneHalfConeRadians;
    public float TwistMinRadians;
    public float TwistMaxRadians;
    public float MotorFrequency;
    public float MotorDamping;
    public float MotorMaxTorque;
    public uint LayerBits;
    public uint CollisionMask;
    public uint Reserved;
}

// 32-byte (64-bit) sequential layout matching AtlantisPhysicsRagdollCreateDescV1 in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsRagdollCreateDesc
{
    public uint StructSize;
    public uint Flags;
    public uint InitialMode;
    public uint TagId;
    public uint PartCount;
    public uint Reserved;
    public NativePhysicsRagdollPartDesc* Parts;
}

// 32-byte sequential layout matching AtlantisPhysicsRagdollPartPoseV1 in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsRagdollPartPose
{
    public float PosX;
    public float PosY;
    public float PosZ;
    public uint Reserved;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
}

// 48-byte (64-bit) sequential layout matching AtlantisPhysicsRagdollControlV1 in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsRagdollControl
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsRagdollHandle Ragdoll;
    public uint Mode;
    public float DriveDeltaTime;
    public uint TargetPoseCount;
    public uint Reserved;
    public NativePhysicsRagdollPartPose* TargetPoses;
}

// 112-byte sequential layout matching AtlantisPhysicsRagdollPartStateV1 in atlantis_runtime_capi.h (Spec 0359 R1).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsRagdollPartState
{
    public uint StructSize;
    public uint PartIndex;
    public ulong EntityGeneration;
    public NativePhysicsRagdollHandle Ragdoll;
    public NativeGuid Entity;
    public float PosX;
    public float PosY;
    public float PosZ;
    public uint Flags;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float LinVelX;
    public float LinVelY;
    public float LinVelZ;
    public uint Reserved0;
    public float AngVelX;
    public float AngVelY;
    public float AngVelZ;
    public uint Reserved1;
}

// 16-byte sequential layout matching AtlantisPhysicsVehicleHandle in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleHandle
{
    public uint WorldId;
    public uint Slot;
    public uint Generation;
    public uint Reserved;
}

// 160-byte sequential layout matching AtlantisPhysicsVehicleWheelDescV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleWheelDesc
{
    public uint StructSize;
    public uint Flags;
    public ulong VisualEntityGeneration;
    public NativeGuid VisualEntity;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float SuspensionMinLength;
    public float ForcePtX;
    public float ForcePtY;
    public float ForcePtZ;
    public float SuspensionMaxLength;
    public float SuspDirX;
    public float SuspDirY;
    public float SuspDirZ;
    public float SuspensionPreloadLength;
    public float SteerAxisX;
    public float SteerAxisY;
    public float SteerAxisZ;
    public float SuspensionFrequency;
    public float WheelUpX;
    public float WheelUpY;
    public float WheelUpZ;
    public float SuspensionDamping;
    public float WheelFwdX;
    public float WheelFwdY;
    public float WheelFwdZ;
    public float Radius;
    public float Width;
    public float Inertia;
    public float AngularDamping;
    public float MaxSteerAngleRadians;
    public float MaxBrakeTorque;
    public float MaxHandBrakeTorque;
    public float LongitudinalFrictionScale;
    public float LateralFrictionScale;
}

// 24-byte sequential layout matching AtlantisPhysicsVehicleDifferentialDescV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleDifferentialDesc
{
    public int LeftWheel;
    public int RightWheel;
    public float DifferentialRatio;
    public float LeftRightSplit;
    public float LimitedSlipRatio;
    public float EngineTorqueRatio;
}

// 12-byte sequential layout matching AtlantisPhysicsVehicleAntiRollBarDescV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleAntiRollBarDesc
{
    public int LeftWheel;
    public int RightWheel;
    public float Stiffness;
}

// 280-byte (64-bit) sequential layout matching AtlantisPhysicsVehicleCreateDescV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsVehicleCreateDesc
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsBodyHandle ChassisBody;
    public uint TagId;
    public uint CollisionTesterKind;
    public uint WheelCollisionMask;
    public uint TransmissionMode;
    public float UpX;
    public float UpY;
    public float UpZ;
    public float MaxPitchRollAngleRadians;
    public float FwdX;
    public float FwdY;
    public float FwdZ;
    public float CollisionTesterRadius;
    public float EngineMaxTorque;
    public float EngineMinRpm;
    public float EngineMaxRpm;
    public float EngineInertia;
    public float EngineAngularDamping;
    public float ShiftUpRpm;
    public float ShiftDownRpm;
    public float ClutchStrength;
    public float SwitchTime;
    public float DifferentialLimitedSlipRatio;
    public uint DifferentialCount;
    public uint AntiRollBarCount;
    public NativePhysicsVehicleDifferentialDesc Diff0;
    public NativePhysicsVehicleDifferentialDesc Diff1;
    public NativePhysicsVehicleDifferentialDesc Diff2;
    public NativePhysicsVehicleDifferentialDesc Diff3;
    public NativePhysicsVehicleAntiRollBarDesc AntiRoll0;
    public NativePhysicsVehicleAntiRollBarDesc AntiRoll1;
    public NativePhysicsVehicleAntiRollBarDesc AntiRoll2;
    public NativePhysicsVehicleAntiRollBarDesc AntiRoll3;
    public uint WheelCount;
    public uint Reserved;
    public NativePhysicsVehicleWheelDesc* Wheels;
}

// 48-byte sequential layout matching AtlantisPhysicsVehicleControlV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleControl
{
    public uint StructSize;
    public uint Flags;
    public NativePhysicsVehicleHandle Vehicle;
    public float Forward;
    public float Right;
    public float Brake;
    public float HandBrake;
    public int ManualGear;
    public float ClutchFriction;
}

// 96-byte sequential layout matching AtlantisPhysicsVehicleStateV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleState
{
    public uint StructSize;
    public uint Flags;
    public ulong ChassisEntityGeneration;
    public NativePhysicsVehicleHandle Vehicle;
    public NativePhysicsBodyHandle ChassisBody;
    public NativeGuid ChassisEntity;
    public uint TagId;
    public uint WheelCount;
    public uint GroundedWheelCount;
    public int CurrentGear;
    public float SpeedMetersPerSecond;
    public float ForwardSpeedMetersPerSecond;
    public float EngineRpm;
    public uint Reserved;
}

// 152-byte sequential layout matching AtlantisPhysicsVehicleWheelStateV1 in atlantis_runtime_capi.h (Spec 0359 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsVehicleWheelState
{
    public uint StructSize;
    public uint WheelIndex;
    public ulong VisualEntityGeneration;
    public ulong ContactEntityGeneration;
    public NativePhysicsVehicleHandle Vehicle;
    public NativeGuid VisualEntity;
    public NativeGuid ContactEntity;
    public float WorldPosX;
    public float WorldPosY;
    public float WorldPosZ;
    public uint Flags;
    public float WorldRotX;
    public float WorldRotY;
    public float WorldRotZ;
    public float WorldRotW;
    public float ContactPtX;
    public float ContactPtY;
    public float ContactPtZ;
    public float SuspensionLength;
    public float ContactNormX;
    public float ContactNormY;
    public float ContactNormZ;
    public float SteerAngleRadians;
    public float RotationAngleRadians;
    public float AngularVelocity;
    public float LongitudinalSlip;
    public float LateralSlip;
}

// 40-byte sequential layout matching AtlantisPhysicsWorldConfigV2 in atlantis_runtime_capi.h (Spec 0361 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsWorldConfigV2
{
    public uint StructSize;
    public float GravityX;
    public float GravityY;
    public float GravityZ;
    public uint MaxBodies;
    public uint MaxBodyPairs;
    public uint MaxContactConstraints;
    public uint TempAllocatorBytes;
    public uint WorkerThreadCount;
    public uint Reserved;
}

// 128-byte sequential layout matching AtlantisPhysicsDeterminismInfoV1 in atlantis_runtime_capi.h (Spec 0361 R5).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePhysicsDeterminismInfo
{
    public uint StructSize;
    public uint JoltVersionMajor;
    public uint JoltVersionMinor;
    public uint JoltVersionPatch;
    public uint WorkerThreadCount;
    public uint Flags;
    public fixed byte JoltCommitSha[48];
    public fixed byte CompilerId[16];
    public fixed byte TargetArch[16];
    public fixed byte BuildConfig[16];
    public uint Reserved0;
    public uint Reserved1;
}

// 56-byte sequential layout matching AtlantisPhysicsBatchConfigV1 in atlantis_runtime_capi.h (Spec 0361 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePhysicsBatchConfig
{
    public uint StructSize;
    public uint WorldCount;
    public uint BatchWorkerThreads;
    public uint Reserved;
    public NativePhysicsWorldConfigV2 WorldConfig;
}
