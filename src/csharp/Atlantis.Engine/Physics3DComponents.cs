using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed C11-blittable P1/P2 3D physics value components directly persistable in atlantis.scene_components/1 (Specs 0348 & 0350).

public enum MeshColliderShapeMode : byte
{
    StaticTriangleMesh = 0,
    ConvexHull = 1,
}

// 20-byte sequential physics material & damping settings (also used for Static colliders or overrides).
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

// 28-byte sequential 3D rigidbody descriptor with flat material fields for atlantis.scene_components/1 (ADR 0384 D1).
[StructLayout(LayoutKind.Sequential)]
public struct Rigidbody3D
{
    public float Mass;
    public byte MotionType;           // Physics3DMotionType
    public byte MotionQuality;        // Physics3DMotionQuality
    public byte AllowSleep;           // 0 = false, non-zero = true
    public byte SyncTransformToWorld; // 0 = false, non-zero = true
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public float GravityFactor;

    public PhysicsMaterial3D Material
    {
        readonly get => new()
        {
            Friction = Friction,
            Restitution = Restitution,
            LinearDamping = LinearDamping,
            AngularDamping = AngularDamping,
            GravityFactor = GravityFactor,
        };
        set
        {
            Friction = value.Friction;
            Restitution = value.Restitution;
            LinearDamping = value.LinearDamping;
            AngularDamping = value.AngularDamping;
            GravityFactor = value.GravityFactor;
        }
    }

    public static Rigidbody3D CreateDynamic(
        float mass = 1.0f,
        Physics3DMotionQuality quality = Physics3DMotionQuality.Discrete,
        PhysicsMaterial3D? material = null,
        bool allowSleep = true,
        bool syncTransformToWorld = true)
    {
        PhysicsMaterial3D mat = material ?? PhysicsMaterial3D.Default;
        return new Rigidbody3D
        {
            Mass = mass,
            MotionType = (byte)Physics3DMotionType.Dynamic,
            MotionQuality = (byte)quality,
            AllowSleep = allowSleep ? (byte)1 : (byte)0,
            SyncTransformToWorld = syncTransformToWorld ? (byte)1 : (byte)0,
            Friction = mat.Friction,
            Restitution = mat.Restitution,
            LinearDamping = mat.LinearDamping,
            AngularDamping = mat.AngularDamping,
            GravityFactor = mat.GravityFactor,
        };
    }

    public static Rigidbody3D CreateKinematic(
        PhysicsMaterial3D? material = null,
        bool syncTransformToWorld = true)
    {
        PhysicsMaterial3D mat = material ?? PhysicsMaterial3D.Default;
        return new Rigidbody3D
        {
            Mass = 0.0f,
            MotionType = (byte)Physics3DMotionType.Kinematic,
            MotionQuality = (byte)Physics3DMotionQuality.Discrete,
            AllowSleep = 0,
            SyncTransformToWorld = syncTransformToWorld ? (byte)1 : (byte)0,
            Friction = mat.Friction,
            Restitution = mat.Restitution,
            LinearDamping = mat.LinearDamping,
            AngularDamping = mat.AngularDamping,
            GravityFactor = mat.GravityFactor,
        };
    }

    public static Rigidbody3D CreateStatic(PhysicsMaterial3D? material = null)
    {
        PhysicsMaterial3D mat = material ?? PhysicsMaterial3D.Default;
        return new Rigidbody3D
        {
            Mass = 0.0f,
            MotionType = (byte)Physics3DMotionType.Static,
            MotionQuality = (byte)Physics3DMotionQuality.Discrete,
            AllowSleep = 1,
            SyncTransformToWorld = 0,
            Friction = mat.Friction,
            Restitution = mat.Restitution,
            LinearDamping = mat.LinearDamping,
            AngularDamping = mat.AngularDamping,
            GravityFactor = mat.GravityFactor,
        };
    }
}

// 44-byte sequential 3D oriented box collider descriptor with LocalCenter offset (Spec 0350 R2).
[StructLayout(LayoutKind.Sequential)]
public struct BoxCollider3D
{
    public Vector3 LocalCenter;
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
        bool enabled = true,
        Vector3 localCenter = default) => new()
    {
        LocalCenter = localCenter,
        HalfExtents = halfExtents,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}

// 36-byte sequential 3D sphere collider descriptor with LocalCenter offset (Spec 0350 R2).
[StructLayout(LayoutKind.Sequential)]
public struct SphereCollider3D
{
    public Vector3 LocalCenter;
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
        bool enabled = true,
        Vector3 localCenter = default) => new()
    {
        LocalCenter = localCenter,
        Radius = radius,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}

// 40-byte sequential 3D Y-axis capsule collider descriptor with LocalCenter offset (Spec 0350 R2).
[StructLayout(LayoutKind.Sequential)]
public struct CapsuleCollider3D
{
    public Vector3 LocalCenter;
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
        bool enabled = true,
        Vector3 localCenter = default) => new()
    {
        LocalCenter = localCenter,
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

// 56-byte sequential 3D mesh collider descriptor referencing an independent catalog Mesh AssetGuid (Spec 0350 R2).
[StructLayout(LayoutKind.Sequential)]
public struct MeshCollider3D
{
    public AssetGuid SourceMeshAsset;
    public Vector3 LocalCenter;
    public byte ShapeMode;            // MeshColliderShapeMode (0 = StaticTriangleMesh, 1 = ConvexHull)
    public byte IsTrigger;
    public byte Enabled;
    public byte Reserved0;
    public float ConvexHullMaxError;
    public float SimplifyTargetRatio; // (0, 1]; 1.0 = lossless
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;

    public static MeshCollider3D Create(
        AssetGuid sourceMeshAsset,
        MeshColliderShapeMode shapeMode = MeshColliderShapeMode.StaticTriangleMesh,
        float convexHullMaxError = 0.05f,
        float simplifyTargetRatio = 1.0f,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        bool isTrigger = false,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true,
        Vector3 localCenter = default) => new()
    {
        SourceMeshAsset = sourceMeshAsset,
        LocalCenter = localCenter,
        ShapeMode = (byte)shapeMode,
        IsTrigger = isTrigger ? (byte)1 : (byte)0,
        Enabled = enabled ? (byte)1 : (byte)0,
        ConvexHullMaxError = convexHullMaxError,
        SimplifyTargetRatio = simplifyTargetRatio,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
    };
}

// 68-byte sequential 3D terrain heightfield collider descriptor referencing a catalog Texture AssetGuid (Spec 0350 R2).
[StructLayout(LayoutKind.Sequential)]
public struct HeightFieldCollider3D
{
    public AssetGuid HeightMapAsset;
    public Vector3 LocalCenter;
    public Vector3 Scale;
    public uint SampleCount; // 0 = auto from heightmap dimensions; otherwise >= 2 * BlockSize and multiple of BlockSize
    public uint BlockSize;   // Jolt block size in [2, 8]
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public byte Enabled;
    public byte Reserved0;
    public byte Reserved1;
    public byte Reserved2;

    public static HeightFieldCollider3D Create(
        AssetGuid heightMapAsset,
        Vector3 scale,
        uint sampleCount = 0u,
        uint blockSize = 2u,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true,
        Vector3 localCenter = default) => new()
    {
        HeightMapAsset = heightMapAsset,
        LocalCenter = localCenter,
        Scale = scale,
        SampleCount = sampleCount,
        BlockSize = blockSize,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        Enabled = enabled ? (byte)1 : (byte)0,
    };
}

// Feature bitflags for CharacterController3D (Spec 0354 R3 / ADR 0388 D4).
[Flags]
public enum CharacterController3DFlags : uint
{
    None = 0u,
    EnableInnerBody = 1u << 0,
    EnhancedInternalEdgeRemoval = 1u << 1,
    InheritGroundVelocity = 1u << 2,
    PushDynamicBodies = 1u << 3,
    SyncTransformToWorld = 1u << 4,
    Enabled = 1u << 5,
    Default = EnableInnerBody | InheritGroundVelocity | PushDynamicBodies | SyncTransformToWorld | Enabled,
}

// 72-byte sequential C11-blittable feet-anchored 3D character controller component (Spec 0354 R3 / ADR 0388 D4).
[StructLayout(LayoutKind.Sequential)]
public struct CharacterController3D
{
    public float Radius;
    public float Height;
    public float Mass;
    public float MaxStrength;
    public float MaxSlopeDegrees;
    public float MaxStepHeight;
    public float StickToFloorStepDown;
    public float MoveSpeed;
    public float JumpSpeed;
    public float AirControl;
    public float CoyoteTime;
    public float JumpBufferTime;
    public float GravityFactor;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public uint Flags;

    public static CharacterController3D Create(
        float radius = 0.35f,
        float height = 1.80f,
        float mass = 70.0f,
        float maxStrength = 150.0f,
        float maxSlopeDegrees = 45.0f,
        float maxStepHeight = 0.40f,
        float stickToFloorStepDown = 0.50f,
        float moveSpeed = 5.5f,
        float jumpSpeed = 8.0f,
        float airControl = 0.35f,
        float coyoteTime = 0.12f,
        float jumpBufferTime = 0.12f,
        float gravityFactor = 1.0f,
        uint layerBits = PhysicsLayers.Player,
        uint collisionMask = PhysicsLayers.All,
        uint tagId = 0u,
        uint colliderId = 0u,
        CharacterController3DFlags flags = CharacterController3DFlags.Default) => new()
    {
        Radius = radius,
        Height = height,
        Mass = mass,
        MaxStrength = maxStrength,
        MaxSlopeDegrees = maxSlopeDegrees,
        MaxStepHeight = maxStepHeight,
        StickToFloorStepDown = stickToFloorStepDown,
        MoveSpeed = moveSpeed,
        JumpSpeed = jumpSpeed,
        AirControl = airControl,
        CoyoteTime = coyoteTime,
        JumpBufferTime = jumpBufferTime,
        GravityFactor = gravityFactor,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        Flags = (uint)flags,
    };
}

// Joint spring parameter mode (Spec 0356 R1/R3 / ADR 0390 D1).
public enum Physics3DSpringMode : byte
{
    FrequencyAndDamping = 0,
    StiffnessAndDamping = 1,
    MassNormalizedStiffnessAndDamping = 2,
}

// Joint motor mode (Spec 0356 R1/R3 / ADR 0390 D1).
public enum Physics3DMotorMode : byte
{
    Off = 0,
    Velocity = 1,
    Position = 2,
    PositionAndVelocity = 3,
}

// Bitflags for FixedJoint3D scene component (Spec 0356 R3 / ADR 0390 D4).
[Flags]
public enum FixedJoint3DFlags : uint
{
    None = 0u,
    Enabled = 1u << 0,
    DisableConnectedCollision = 1u << 1,
    AutoDetectAnchor = 1u << 2,
    WorldSpaceAnchors = 1u << 3,
    Default = Enabled | DisableConnectedCollision | AutoDetectAnchor,
}

// 56-byte sequential C11-blittable Fixed joint scene component (Spec 0356 R3 / ADR 0390 D4).
[StructLayout(LayoutKind.Sequential)]
public struct FixedJoint3D
{
    public EntityGuid ConnectedEntity;
    public Vector3 LocalAnchor;
    public Vector3 ConnectedLocalAnchor;
    public float BreakForce;
    public float BreakTorque;
    public uint TagId;
    public uint Flags;

    public static FixedJoint3D Create(
        EntityGuid connectedEntity = default,
        Vector3 localAnchor = default,
        Vector3 connectedLocalAnchor = default,
        float breakForce = 0.0f,
        float breakTorque = 0.0f,
        uint tagId = 0u,
        FixedJoint3DFlags flags = FixedJoint3DFlags.Default) => new()
    {
        ConnectedEntity = connectedEntity,
        LocalAnchor = localAnchor,
        ConnectedLocalAnchor = connectedLocalAnchor,
        BreakForce = breakForce,
        BreakTorque = breakTorque,
        TagId = tagId,
        Flags = (uint)flags,
    };
}

// Bitflags for HingeJoint3D scene component (Spec 0356 R3 / ADR 0390 D4).
[Flags]
public enum HingeJoint3DFlags : byte
{
    None = 0,
    Enabled = 1 << 0,
    DisableConnectedCollision = 1 << 1,
    UseLimits = 1 << 2,
    WorldSpaceAnchors = 1 << 3,
    Default = Enabled | DisableConnectedCollision | UseLimits,
}

// 112-byte sequential C11-blittable Hinge joint scene component (Spec 0356 R3 / ADR 0390 D4).
[StructLayout(LayoutKind.Sequential)]
public struct HingeJoint3D
{
    public EntityGuid ConnectedEntity;
    public Vector3 LocalAnchor;
    public Vector3 LocalAxis;
    public Vector3 ConnectedLocalAnchor;
    public Vector3 ConnectedLocalAxis;
    public float LimitsMinDegrees;
    public float LimitsMaxDegrees;
    public float LimitSpringFrequency;
    public float LimitSpringDamping;
    public float MaxFrictionTorque;
    public float MotorTargetVelocity;
    public float MotorTargetAngleDegrees;
    public float MotorMaxTorque;
    public float BreakForce;
    public float BreakTorque;
    public uint TagId;
    public byte MotorMode;
    public byte Flags;
    public byte Reserved0;
    public byte Reserved1;

    public static HingeJoint3D Create(
        EntityGuid connectedEntity = default,
        Vector3 localAnchor = default,
        Vector3? localAxis = null,
        Vector3 connectedLocalAnchor = default,
        Vector3? connectedLocalAxis = null,
        float limitsMinDegrees = -90.0f,
        float limitsMaxDegrees = 90.0f,
        float limitSpringFrequency = 0.0f,
        float limitSpringDamping = 0.0f,
        float maxFrictionTorque = 0.0f,
        Physics3DMotorMode motorMode = Physics3DMotorMode.Off,
        float motorTargetVelocity = 0.0f,
        float motorTargetAngleDegrees = 0.0f,
        float motorMaxTorque = 0.0f,
        float breakForce = 0.0f,
        float breakTorque = 0.0f,
        uint tagId = 0u,
        HingeJoint3DFlags flags = HingeJoint3DFlags.Default) => new()
    {
        ConnectedEntity = connectedEntity,
        LocalAnchor = localAnchor,
        LocalAxis = localAxis ?? Vector3.UnitY,
        ConnectedLocalAnchor = connectedLocalAnchor,
        ConnectedLocalAxis = connectedLocalAxis ?? (localAxis ?? Vector3.UnitY),
        LimitsMinDegrees = limitsMinDegrees,
        LimitsMaxDegrees = limitsMaxDegrees,
        LimitSpringFrequency = limitSpringFrequency,
        LimitSpringDamping = limitSpringDamping,
        MaxFrictionTorque = maxFrictionTorque,
        MotorTargetVelocity = motorTargetVelocity,
        MotorTargetAngleDegrees = motorTargetAngleDegrees,
        MotorMaxTorque = motorMaxTorque,
        BreakForce = breakForce,
        BreakTorque = breakTorque,
        TagId = tagId,
        MotorMode = (byte)motorMode,
        Flags = (byte)flags,
    };
}

// Bitflags for DistanceJoint3D scene component (Spec 0356 R3 / ADR 0390 D4).
[Flags]
public enum DistanceJoint3DFlags : byte
{
    None = 0,
    Enabled = 1 << 0,
    DisableConnectedCollision = 1 << 1,
    AutoDetectDistance = 1 << 2,
    WorldSpaceAnchors = 1 << 3,
    Default = Enabled | DisableConnectedCollision,
}

// 68-byte sequential C11-blittable Distance/Spring joint scene component (Spec 0356 R3 / ADR 0390 D4).
[StructLayout(LayoutKind.Sequential)]
public struct DistanceJoint3D
{
    public EntityGuid ConnectedEntity;
    public Vector3 LocalAnchor;
    public Vector3 ConnectedLocalAnchor;
    public float MinDistance;
    public float MaxDistance;
    public float SpringFrequency;
    public float SpringDamping;
    public float BreakForce;
    public uint TagId;
    public byte SpringMode;
    public byte Flags;
    public byte Reserved0;
    public byte Reserved1;

    public static DistanceJoint3D Create(
        EntityGuid connectedEntity = default,
        Vector3 localAnchor = default,
        Vector3 connectedLocalAnchor = default,
        float minDistance = -1.0f,
        float maxDistance = -1.0f,
        float springFrequency = 0.0f,
        float springDamping = 0.0f,
        float breakForce = 0.0f,
        uint tagId = 0u,
        Physics3DSpringMode springMode = Physics3DSpringMode.FrequencyAndDamping,
        DistanceJoint3DFlags flags = DistanceJoint3DFlags.Default) => new()
    {
        ConnectedEntity = connectedEntity,
        LocalAnchor = localAnchor,
        ConnectedLocalAnchor = connectedLocalAnchor,
        MinDistance = minDistance,
        MaxDistance = maxDistance,
        SpringFrequency = springFrequency,
        SpringDamping = springDamping,
        BreakForce = breakForce,
        TagId = tagId,
        SpringMode = (byte)springMode,
        Flags = (byte)flags,
    };
}

// Vehicle drivetrain layout preset for VehicleChassis3D (Spec 0359 R2 / ADR 0393 D3).
public enum VehicleDriveMode : byte
{
    FrontWheelDrive = 0,
    RearWheelDrive = 1,
    AllWheelDrive = 2,
}

// Vehicle wheel-ground collision tester shape (Spec 0359 R2 / ADR 0393 D2).
public enum VehicleCollisionTesterKind : byte
{
    Ray = 0,
    CastSphere = 1,
    CastCylinder = 2,
}

// Vehicle transmission shifting mode (Spec 0359 R2 / ADR 0393 D2).
public enum VehicleTransmissionMode : byte
{
    Auto = 0,
    Manual = 1,
}

// Bitflags for VehicleChassis3D scene component (Spec 0359 R3 / ADR 0393 D3).
[Flags]
public enum VehicleChassis3DFlags : uint
{
    None = 0u,
    Enabled = 1u << 0,
    EnableSuspensionForcePoint = 1u << 1,
    Default = Enabled,
}

// 84-byte sequential C11-blittable wheeled vehicle chassis component (Spec 0359 R3 / ADR 0393 D3).
[StructLayout(LayoutKind.Sequential)]
public struct VehicleChassis3D
{
    public float EngineMaxTorque;
    public float EngineMinRpm;
    public float EngineMaxRpm;
    public float EngineInertia;
    public float ShiftUpRpm;
    public float ShiftDownRpm;
    public float ClutchStrength;
    public float DifferentialLimitedSlipRatio;
    public float AntiRollStiffnessFront;
    public float AntiRollStiffnessRear;
    public float MaxPitchRollDegrees;
    public Vector3 LocalUp;
    public Vector3 LocalForward;
    public uint WheelCollisionMask;
    public uint TagId;
    public uint Flags;
    public byte DriveMode;
    public byte CollisionTesterKind;
    public byte TransmissionMode;
    public byte Reserved0;

    public static VehicleChassis3D Create(
        VehicleDriveMode driveMode = VehicleDriveMode.AllWheelDrive,
        VehicleCollisionTesterKind collisionTester = VehicleCollisionTesterKind.CastCylinder,
        VehicleTransmissionMode transmissionMode = VehicleTransmissionMode.Auto,
        float engineMaxTorque = 550.0f,
        float engineMinRpm = 1000.0f,
        float engineMaxRpm = 6500.0f,
        float engineInertia = 0.5f,
        float shiftUpRpm = 4500.0f,
        float shiftDownRpm = 2000.0f,
        float clutchStrength = 10.0f,
        float differentialLimitedSlipRatio = 1.4f,
        float antiRollStiffnessFront = 1400.0f,
        float antiRollStiffnessRear = 1400.0f,
        float maxPitchRollDegrees = 60.0f,
        Vector3? localUp = null,
        Vector3? localForward = null,
        uint wheelCollisionMask = PhysicsLayers.World,
        uint tagId = 0u,
        VehicleChassis3DFlags flags = VehicleChassis3DFlags.Default) => new()
    {
        EngineMaxTorque = engineMaxTorque,
        EngineMinRpm = engineMinRpm,
        EngineMaxRpm = engineMaxRpm,
        EngineInertia = engineInertia,
        ShiftUpRpm = shiftUpRpm,
        ShiftDownRpm = shiftDownRpm,
        ClutchStrength = clutchStrength,
        DifferentialLimitedSlipRatio = differentialLimitedSlipRatio,
        AntiRollStiffnessFront = antiRollStiffnessFront,
        AntiRollStiffnessRear = antiRollStiffnessRear,
        MaxPitchRollDegrees = maxPitchRollDegrees,
        LocalUp = localUp ?? Vector3.UnitY,
        LocalForward = localForward ?? Vector3.UnitZ,
        WheelCollisionMask = wheelCollisionMask,
        TagId = tagId,
        Flags = (uint)flags,
        DriveMode = (byte)driveMode,
        CollisionTesterKind = (byte)collisionTester,
        TransmissionMode = (byte)transmissionMode,
    };
}

// Bitflags for VehicleWheel3D scene component (Spec 0359 R3 / ADR 0393 D3).
[Flags]
public enum VehicleWheel3DFlags : byte
{
    None = 0,
    Enabled = 1 << 0,
    Steerable = 1 << 1,
    Driven = 1 << 2,
    HandBrake = 1 << 3,
    SyncVisualEntity = 1 << 4,
    DefaultFront = Enabled | Steerable | Driven | SyncVisualEntity,
    DefaultRear = Enabled | Driven | HandBrake | SyncVisualEntity,
}

// 72-byte sequential C11-blittable wheeled vehicle wheel component (Spec 0359 R3 / ADR 0393 D3).
[StructLayout(LayoutKind.Sequential)]
public struct VehicleWheel3D
{
    public Vector3 LocalPosition;
    public Vector3 SuspensionDirection;
    public float SuspensionMinLength;
    public float SuspensionMaxLength;
    public float SuspensionFrequency;
    public float SuspensionDamping;
    public float Radius;
    public float Width;
    public float MaxSteerDegrees;
    public float MaxBrakeTorque;
    public float MaxHandBrakeTorque;
    public float LongitudinalFriction;
    public float LateralFriction;
    public byte AxleIndex;
    public byte WheelSide;
    public byte Flags;
    public byte Reserved0;

    public static VehicleWheel3D Create(
        Vector3 localPosition,
        byte axleIndex,
        byte wheelSide,
        float radius = 0.36f,
        float width = 0.24f,
        float suspensionMinLength = 0.15f,
        float suspensionMaxLength = 0.55f,
        float suspensionFrequency = 1.8f,
        float suspensionDamping = 0.65f,
        float maxSteerDegrees = 30.0f,
        float maxBrakeTorque = 1800.0f,
        float maxHandBrakeTorque = 3500.0f,
        float longitudinalFriction = 1.25f,
        float lateralFriction = 1.35f,
        Vector3? suspensionDirection = null,
        VehicleWheel3DFlags? flags = null) => new()
    {
        LocalPosition = localPosition,
        SuspensionDirection = suspensionDirection ?? -Vector3.UnitY,
        SuspensionMinLength = suspensionMinLength,
        SuspensionMaxLength = suspensionMaxLength,
        SuspensionFrequency = suspensionFrequency,
        SuspensionDamping = suspensionDamping,
        Radius = radius,
        Width = width,
        MaxSteerDegrees = axleIndex == 0 ? maxSteerDegrees : 0.0f,
        MaxBrakeTorque = maxBrakeTorque,
        MaxHandBrakeTorque = axleIndex > 0 ? maxHandBrakeTorque : 0.0f,
        LongitudinalFriction = longitudinalFriction,
        LateralFriction = lateralFriction,
        AxleIndex = axleIndex,
        WheelSide = wheelSide,
        Flags = (byte)(flags ?? (axleIndex == 0 ? VehicleWheel3DFlags.DefaultFront : VehicleWheel3DFlags.DefaultRear)),
    };
}
