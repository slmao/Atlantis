using System;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed public 3D physics types and interfaces backed by Jolt Physics via C ABI v1.34/v1.35/v1.36 (Specs 0344, 0348 & 0350).

public enum Physics3DMotionType : byte
{
    Static = 0,
    Dynamic = 1,
    Kinematic = 2,
}

public enum Physics3DShapeKind : byte
{
    Box = 1,
    Sphere = 2,
    Capsule = 3,
    ConvexHull = 4,
    TriangleMesh = 5,
    HeightField = 6,
    Compound = 7,
}

public enum Physics3DMotionQuality : byte
{
    Discrete = 0,
    LinearCast = 1,
}

[Flags]
public enum Physics3DBodyStateFlags : uint
{
    None = 0u,
    IsSleeping = 1u << 0,
    JustSlept = 1u << 1,
    Teleported = 1u << 2,
}

public enum Physics3DQueryKind : uint
{
    Raycast = 1u,
    OverlapSphere = 2u,
    OverlapBox = 3u,
    OverlapCapsule = 4u,
    ShapeCastSphere = 5u,
    ShapeCastBox = 6u,
    ShapeCastCapsule = 7u,
}

[Flags]
public enum Physics3DQueryFlags : uint
{
    None = 0u,
    IncludeTriggers = 1u << 0,
    ClosestOnly = 1u << 1,
    IgnoreBackfaces = 1u << 2,
}

public enum Physics3DEventPhase : byte
{
    Enter = 1,
    Stay = 2,
    Exit = 3,
}

public readonly record struct Physics3DBodyHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public readonly record struct Physics3DShapeHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public readonly record struct Physics3DCharacterHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public readonly record struct Physics3DJointHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public enum Physics3DJointKind : uint
{
    Fixed = 1u,
    Hinge = 2u,
    Distance = 3u,
    SixDof = 4u,
}

public enum Physics3DJointSpace : uint
{
    LocalToEntity = 0u,
    WorldSpace = 1u,
}

[Flags]
public enum Physics3DJointCreateFlags : uint
{
    None = 0u,
    Enabled = 1u << 0,
    DisableConnectedCollision = 1u << 1,
    AutoDetectAnchor = 1u << 2,
    SwingPyramid = 1u << 3,
    Default = Enabled | DisableConnectedCollision,
}

[Flags]
public enum Physics3DJointControlFlags : uint
{
    None = 0u,
    SetEnabled = 1u << 0,
    EnabledValue = 1u << 1,
    SetMotor = 1u << 2,
    SetLimits = 1u << 3,
    SetSpring = 1u << 4,
    SetFriction = 1u << 5,
    WakeBodies = 1u << 6,
}

[Flags]
public enum Physics3DJointStateFlags : uint
{
    None = 0u,
    Enabled = 1u << 0,
    Broken = 1u << 1,
    JustBroke = 1u << 2,
    MotorActive = 1u << 3,
    AtMinLimit = 1u << 4,
    AtMaxLimit = 1u << 5,
}

// Pure-managed creation descriptor for Fixed, Hinge, Distance/Spring, and SixDOF two-body constraints (Spec 0356 R1/R3 / ADR 0390 D1).
public struct Joint3DCreateDesc
{
    public Physics3DJointKind Kind;
    public Physics3DJointSpace Space;
    public Physics3DJointCreateFlags Flags;
    // Zero handle anchors BodyB to static world (JPH::Body::sFixedToWorld).
    public Physics3DBodyHandle BodyA;
    public Physics3DBodyHandle BodyB;
    public Vector3 AnchorA;
    public Vector3 AnchorB;
    public Vector3 AxisA;
    public Vector3 NormalA;
    public Vector3 AxisB;
    public Vector3 NormalB;
    // Distance uses LimitsMinTranslation.X / LimitsMaxTranslation.X; SixDOF uses X/Y/Z (min > max fixes axis).
    public Vector3 LimitsMinTranslation;
    public Vector3 LimitsMaxTranslation;
    // Hinge uses LimitsMinRotation.X / LimitsMaxRotation.X (rad); SixDOF uses X/Y/Z (rad, min > max fixes axis).
    public Vector3 LimitsMinRotation;
    public Vector3 LimitsMaxRotation;
    public Physics3DSpringMode SpringMode;
    public Vector3 SpringFrequency;
    public Vector3 SpringDamping;
    public Vector3 MaxFrictionTranslation;
    public Vector3 MaxFrictionRotation;
    public float MotorFrequency;
    public float MotorDamping;
    public float MotorMaxForce;
    public float MotorMaxTorque;
    public float BreakForce;
    public float BreakTorque;
    public uint TagId;
    public byte VelocityStepsOverride;
    public byte PositionStepsOverride;

    public static Joint3DCreateDesc CreateFixed(
        Physics3DBodyHandle bodyA,
        Physics3DBodyHandle bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        Physics3DJointSpace space = Physics3DJointSpace.LocalToEntity,
        bool autoDetectAnchor = true,
        float breakForce = 0.0f,
        float breakTorque = 0.0f,
        uint tagId = 0u,
        bool disableConnectedCollision = true,
        bool enabled = true) => new()
    {
        Kind = Physics3DJointKind.Fixed,
        Space = space,
        Flags = (enabled ? Physics3DJointCreateFlags.Enabled : Physics3DJointCreateFlags.None)
                | (disableConnectedCollision ? Physics3DJointCreateFlags.DisableConnectedCollision : Physics3DJointCreateFlags.None)
                | (autoDetectAnchor ? Physics3DJointCreateFlags.AutoDetectAnchor : Physics3DJointCreateFlags.None),
        BodyA = bodyA,
        BodyB = bodyB,
        AnchorA = anchorA,
        AnchorB = anchorB,
        AxisA = Vector3.UnitX,
        NormalA = Vector3.UnitY,
        AxisB = Vector3.UnitX,
        NormalB = Vector3.UnitY,
        MotorFrequency = 2.0f,
        MotorDamping = 1.0f,
        BreakForce = breakForce,
        BreakTorque = breakTorque,
        TagId = tagId,
    };

    public static Joint3DCreateDesc CreateHinge(
        Physics3DBodyHandle bodyA,
        Physics3DBodyHandle bodyB,
        Vector3 anchorA,
        Vector3 anchorB,
        Vector3? axisA = null,
        Vector3? axisB = null,
        Vector3? normalA = null,
        Vector3? normalB = null,
        Physics3DJointSpace space = Physics3DJointSpace.LocalToEntity,
        float limitsMinRadians = -MathF.PI,
        float limitsMaxRadians = MathF.PI,
        float limitSpringFrequency = 0.0f,
        float limitSpringDamping = 0.0f,
        float maxFrictionTorque = 0.0f,
        float motorFrequency = 6.0f,
        float motorDamping = 1.0f,
        float motorMaxTorque = 0.0f,
        float breakForce = 0.0f,
        float breakTorque = 0.0f,
        uint tagId = 0u,
        bool disableConnectedCollision = true,
        bool enabled = true) => new()
    {
        Kind = Physics3DJointKind.Hinge,
        Space = space,
        Flags = (enabled ? Physics3DJointCreateFlags.Enabled : Physics3DJointCreateFlags.None)
                | (disableConnectedCollision ? Physics3DJointCreateFlags.DisableConnectedCollision : Physics3DJointCreateFlags.None),
        BodyA = bodyA,
        BodyB = bodyB,
        AnchorA = anchorA,
        AnchorB = anchorB,
        AxisA = axisA ?? Vector3.UnitY,
        NormalA = normalA ?? Vector3.Zero,
        AxisB = axisB ?? (axisA ?? Vector3.UnitY),
        NormalB = normalB ?? Vector3.Zero,
        LimitsMinRotation = new Vector3(limitsMinRadians, 0.0f, 0.0f),
        LimitsMaxRotation = new Vector3(limitsMaxRadians, 0.0f, 0.0f),
        SpringFrequency = new Vector3(limitSpringFrequency, 0.0f, 0.0f),
        SpringDamping = new Vector3(limitSpringDamping, 0.0f, 0.0f),
        MaxFrictionRotation = new Vector3(maxFrictionTorque, 0.0f, 0.0f),
        MotorFrequency = motorFrequency,
        MotorDamping = motorDamping,
        MotorMaxTorque = motorMaxTorque,
        BreakForce = breakForce,
        BreakTorque = breakTorque,
        TagId = tagId,
    };

    public static Joint3DCreateDesc CreateDistance(
        Physics3DBodyHandle bodyA,
        Physics3DBodyHandle bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        Physics3DJointSpace space = Physics3DJointSpace.LocalToEntity,
        float minDistance = -1.0f,
        float maxDistance = -1.0f,
        Physics3DSpringMode springMode = Physics3DSpringMode.FrequencyAndDamping,
        float springFrequency = 0.0f,
        float springDamping = 0.0f,
        float breakForce = 0.0f,
        uint tagId = 0u,
        bool disableConnectedCollision = true,
        bool enabled = true) => new()
    {
        Kind = Physics3DJointKind.Distance,
        Space = space,
        Flags = (enabled ? Physics3DJointCreateFlags.Enabled : Physics3DJointCreateFlags.None)
                | (disableConnectedCollision ? Physics3DJointCreateFlags.DisableConnectedCollision : Physics3DJointCreateFlags.None),
        BodyA = bodyA,
        BodyB = bodyB,
        AnchorA = anchorA,
        AnchorB = anchorB,
        LimitsMinTranslation = new Vector3(minDistance, 0.0f, 0.0f),
        LimitsMaxTranslation = new Vector3(maxDistance, 0.0f, 0.0f),
        SpringMode = springMode,
        SpringFrequency = new Vector3(springFrequency, 0.0f, 0.0f),
        SpringDamping = new Vector3(springDamping, 0.0f, 0.0f),
        MotorFrequency = 2.0f,
        MotorDamping = 1.0f,
        BreakForce = breakForce,
        TagId = tagId,
    };

    // Note: Per Jolt SixDOFConstraint, translation motors operate in Body1 constraint space, angular velocity motors in Body2 CS, and target orientation in Body1 CS.
    public static Joint3DCreateDesc CreateSixDof(
        Physics3DBodyHandle bodyA,
        Physics3DBodyHandle bodyB,
        Vector3 anchorA,
        Vector3 anchorB,
        Vector3 limitsMinTranslation,
        Vector3 limitsMaxTranslation,
        Vector3 limitsMinRotation,
        Vector3 limitsMaxRotation,
        Vector3? axisA = null,
        Vector3? normalA = null,
        Vector3? axisB = null,
        Vector3? normalB = null,
        Physics3DJointSpace space = Physics3DJointSpace.WorldSpace,
        bool swingPyramid = false,
        Physics3DSpringMode springMode = Physics3DSpringMode.FrequencyAndDamping,
        Vector3 springFrequency = default,
        Vector3 springDamping = default,
        Vector3 maxFrictionTranslation = default,
        Vector3 maxFrictionRotation = default,
        float motorFrequency = 5.0f,
        float motorDamping = 1.0f,
        float motorMaxForce = 0.0f,
        float motorMaxTorque = 0.0f,
        float breakForce = 0.0f,
        float breakTorque = 0.0f,
        uint tagId = 0u,
        bool disableConnectedCollision = true,
        bool enabled = true) => new()
    {
        Kind = Physics3DJointKind.SixDof,
        Space = space,
        Flags = (enabled ? Physics3DJointCreateFlags.Enabled : Physics3DJointCreateFlags.None)
                | (disableConnectedCollision ? Physics3DJointCreateFlags.DisableConnectedCollision : Physics3DJointCreateFlags.None)
                | (swingPyramid ? Physics3DJointCreateFlags.SwingPyramid : Physics3DJointCreateFlags.None),
        BodyA = bodyA,
        BodyB = bodyB,
        AnchorA = anchorA,
        AnchorB = anchorB,
        AxisA = axisA ?? Vector3.UnitX,
        NormalA = normalA ?? Vector3.UnitY,
        AxisB = axisB ?? (axisA ?? Vector3.UnitX),
        NormalB = normalB ?? (normalA ?? Vector3.UnitY),
        LimitsMinTranslation = limitsMinTranslation,
        LimitsMaxTranslation = limitsMaxTranslation,
        LimitsMinRotation = limitsMinRotation,
        LimitsMaxRotation = limitsMaxRotation,
        SpringMode = springMode,
        SpringFrequency = springFrequency,
        SpringDamping = springDamping,
        MaxFrictionTranslation = maxFrictionTranslation,
        MaxFrictionRotation = maxFrictionRotation,
        MotorFrequency = motorFrequency,
        MotorDamping = motorDamping,
        MotorMaxForce = motorMaxForce,
        MotorMaxTorque = motorMaxTorque,
        BreakForce = breakForce,
        BreakTorque = breakTorque,
        TagId = tagId,
    };
}

// Per-tick runtime joint control (enable/disable, Hinge/SixDOF motors, limits, spring, friction; Spec 0356 R1/R3).
public struct Joint3DControl
{
    public Physics3DJointControlFlags Flags;
    public Physics3DMotorMode MotorTX;
    public Physics3DMotorMode MotorTY;
    public Physics3DMotorMode MotorTZ;
    public Physics3DMotorMode MotorRX;
    public Physics3DMotorMode MotorRY;
    public Physics3DMotorMode MotorRZ;
    public Physics3DSpringMode SpringMode;
    public Vector3 TargetLinearVelocity;
    public float TargetAngularScalar;
    public Vector3 TargetPosition;
    public float MaxFrictionScalar;
    public Vector3 TargetAngularVelocity;
    public float SpringFrequency;
    public Quaternion TargetOrientation;
    public float LimitMin;
    public float LimitMax;
    public float SpringDamping;
    public float MotorMaxTorqueOrForce;

    public static Joint3DControl SetEnabled(bool enabled) => new()
    {
        Flags = Physics3DJointControlFlags.SetEnabled
                | (enabled ? Physics3DJointControlFlags.EnabledValue : Physics3DJointControlFlags.None)
                | Physics3DJointControlFlags.WakeBodies,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetHingeVelocityMotor(float targetRadPerSec, float maxTorque = 0.0f) => new()
    {
        Flags = Physics3DJointControlFlags.SetMotor | Physics3DJointControlFlags.WakeBodies,
        MotorTX = Physics3DMotorMode.Velocity,
        TargetAngularScalar = targetRadPerSec,
        MotorMaxTorqueOrForce = maxTorque,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetHingePositionMotor(float targetAngleRadians, float maxTorque = 0.0f) => new()
    {
        Flags = Physics3DJointControlFlags.SetMotor | Physics3DJointControlFlags.WakeBodies,
        MotorTX = Physics3DMotorMode.Position,
        TargetAngularScalar = targetAngleRadians,
        MotorMaxTorqueOrForce = maxTorque,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetHingeMotorOff() => new()
    {
        Flags = Physics3DJointControlFlags.SetMotor | Physics3DJointControlFlags.WakeBodies,
        MotorTX = Physics3DMotorMode.Off,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetHingeLimits(float minRadians, float maxRadians) => new()
    {
        Flags = Physics3DJointControlFlags.SetLimits | Physics3DJointControlFlags.WakeBodies,
        LimitMin = minRadians,
        LimitMax = maxRadians,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetDistanceRange(
        float minDistance,
        float maxDistance,
        float? springFrequency = null,
        float? springDamping = null,
        Physics3DSpringMode springMode = Physics3DSpringMode.FrequencyAndDamping) => new()
    {
        Flags = Physics3DJointControlFlags.SetLimits
                | Physics3DJointControlFlags.WakeBodies
                | ((springFrequency.HasValue || springDamping.HasValue) ? Physics3DJointControlFlags.SetSpring : Physics3DJointControlFlags.None),
        LimitMin = minDistance,
        LimitMax = maxDistance,
        SpringMode = springMode,
        SpringFrequency = springFrequency ?? 0.0f,
        SpringDamping = springDamping ?? 0.0f,
        TargetOrientation = Quaternion.Identity,
    };

    public static Joint3DControl SetSixDofMotors(
        Physics3DMotorMode motorTX = Physics3DMotorMode.Off,
        Physics3DMotorMode motorTY = Physics3DMotorMode.Off,
        Physics3DMotorMode motorTZ = Physics3DMotorMode.Off,
        Physics3DMotorMode motorRX = Physics3DMotorMode.Off,
        Physics3DMotorMode motorRY = Physics3DMotorMode.Off,
        Physics3DMotorMode motorRZ = Physics3DMotorMode.Off,
        Vector3 targetLinearVelocity = default,
        Vector3 targetPosition = default,
        Vector3 targetAngularVelocity = default,
        Quaternion? targetOrientation = null,
        float maxTorqueOrForce = 0.0f) => new()
    {
        Flags = Physics3DJointControlFlags.SetMotor | Physics3DJointControlFlags.WakeBodies,
        MotorTX = motorTX,
        MotorTY = motorTY,
        MotorTZ = motorTZ,
        MotorRX = motorRX,
        MotorRY = motorRY,
        MotorRZ = motorRZ,
        TargetLinearVelocity = targetLinearVelocity,
        TargetPosition = targetPosition,
        TargetAngularVelocity = targetAngularVelocity,
        TargetOrientation = targetOrientation ?? Quaternion.Identity,
        MotorMaxTorqueOrForce = maxTorqueOrForce,
    };
}

// Authoritative post-step state snapshot for a TwoBodyConstraint (Spec 0356 R1/R3).
public readonly record struct Physics3DJointState(
    Physics3DJointHandle Joint,
    Physics3DJointKind Kind,
    Physics3DJointStateFlags Flags,
    uint TagId,
    Physics3DBodyHandle BodyA,
    Physics3DBodyHandle BodyB,
    EntityRef EntityA,
    EntityRef EntityB,
    float CurrentAngle,
    float CurrentDistance,
    float AppliedForce,
    float AppliedTorque)
{
    public bool IsEnabled => (Flags & Physics3DJointStateFlags.Enabled) != 0;
    public bool IsBroken => (Flags & Physics3DJointStateFlags.Broken) != 0;
    public bool JustBroke => (Flags & Physics3DJointStateFlags.JustBroke) != 0;
}

// Pure-unmanaged IEventBus event published when a breakable joint snaps (0 B/tick; Spec 0356 R3 / ADR 0390 D2-D3).
public readonly struct PhysicsJointBrokenEvent
{
    public Physics3DJointHandle Joint { get; }
    public Physics3DJointKind Kind { get; }
    public EntityRef EntityA { get; }
    public EntityRef EntityB { get; }
    public uint TagId { get; }
    public float AppliedForce { get; }
    public float AppliedTorque { get; }

    public PhysicsJointBrokenEvent(
        Physics3DJointHandle joint,
        Physics3DJointKind kind,
        EntityRef entityA,
        EntityRef entityB,
        uint tagId,
        float appliedForce,
        float appliedTorque)
    {
        Joint = joint;
        Kind = kind;
        EntityA = entityA;
        EntityB = entityB;
        TagId = tagId;
        AppliedForce = appliedForce;
        AppliedTorque = appliedTorque;
    }
}

public enum Physics3DCharacterGroundState : uint
{
    OnGround = 0u,
    OnSteepGround = 1u,
    NotSupported = 2u,
    InAir = 3u,
}

[Flags]
public enum Physics3DCharacterCreateFlags : uint
{
    None = 0u,
    EnableInnerBody = 1u << 0,
    EnhancedInternalEdgeRemoval = 1u << 1,
    InheritGroundVelocity = 1u << 2,
    PushDynamicBodies = 1u << 3,
    SyncTransformToWorld = 1u << 4,
    Default = EnableInnerBody | InheritGroundVelocity | PushDynamicBodies | SyncTransformToWorld,
}

[Flags]
public enum Physics3DCharacterControlFlags : uint
{
    None = 0u,
    JumpPressed = 1u << 0,
    JumpHeld = 1u << 1,
    UseRootMotion = 1u << 2,
    RootMotionIncludeY = 1u << 3,
    ApplyRotation = 1u << 4,
    DisableStepUp = 1u << 5,
    DisableStickToFloor = 1u << 6,
    OverrideVerticalVelocity = 1u << 7,
}

[Flags]
public enum Physics3DCharacterTeleportFlags : uint
{
    None = 0u,
    ClearVelocity = 1u << 0,
    ApplyRotation = 1u << 1,
    ResetTimers = 1u << 2,
    Default = ClearVelocity | ResetTimers,
}

[Flags]
public enum Physics3DCharacterStateFlags : uint
{
    None = 0u,
    SteppedUp = 1u << 0,
    StuckToFloor = 1u << 1,
    HitWall = 1u << 2,
    HitCeiling = 1u << 3,
    Jumped = 1u << 4,
    Teleported = 1u << 5,
    MaxHitsExceeded = 1u << 6,
}

// Descriptor for creating a feet-anchored CharacterVirtual capsule (Spec 0354 R1/R3).
public struct Character3DCreateDesc
{
    public EntityRef Entity;
    public Vector3 Position;
    public Quaternion Rotation;
    public float Radius;
    public float Height;
    public float Mass;
    public float MaxStrength;
    public float MaxSlopeDegrees;
    public float MaxStepHeight;
    public float StickToFloorStepDown;
    public float CharacterPadding;
    public float PredictiveContactDistance;
    public float PenetrationRecoverySpeed;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public Physics3DCharacterCreateFlags Flags;

    public static Character3DCreateDesc Create(
        Vector3 position,
        float radius = 0.35f,
        float height = 1.80f,
        EntityRef entity = default,
        Quaternion? rotation = null,
        float mass = 70.0f,
        float maxStrength = 150.0f,
        float maxSlopeDegrees = 45.0f,
        float maxStepHeight = 0.40f,
        float stickToFloorStepDown = 0.50f,
        uint layerBits = PhysicsLayers.Player,
        uint collisionMask = PhysicsLayers.All,
        uint tagId = 0u,
        uint colliderId = 0u,
        Physics3DCharacterCreateFlags flags = Physics3DCharacterCreateFlags.Default) => new()
    {
        Entity = entity,
        Position = position,
        Rotation = rotation ?? Quaternion.Identity,
        Radius = radius,
        Height = height,
        Mass = mass,
        MaxStrength = maxStrength,
        MaxSlopeDegrees = maxSlopeDegrees,
        MaxStepHeight = maxStepHeight,
        StickToFloorStepDown = stickToFloorStepDown,
        CharacterPadding = 0.02f,
        PredictiveContactDistance = 0.10f,
        PenetrationRecoverySpeed = 1.0f,
        LayerBits = layerBits,
        CollisionMask = collisionMask,
        TagId = tagId,
        ColliderId = colliderId,
        Flags = flags,
    };

    public static Character3DCreateDesc FromComponent(
        in CharacterController3D comp,
        Vector3 position,
        Quaternion? rotation = null,
        EntityRef entity = default) => new()
    {
        Entity = entity,
        Position = position,
        Rotation = rotation ?? Quaternion.Identity,
        Radius = comp.Radius,
        Height = comp.Height,
        Mass = comp.Mass,
        MaxStrength = comp.MaxStrength,
        MaxSlopeDegrees = comp.MaxSlopeDegrees,
        MaxStepHeight = comp.MaxStepHeight,
        StickToFloorStepDown = comp.StickToFloorStepDown,
        CharacterPadding = 0.02f,
        PredictiveContactDistance = 0.10f,
        PenetrationRecoverySpeed = 1.0f,
        LayerBits = comp.LayerBits == 0u ? PhysicsLayers.Player : comp.LayerBits,
        CollisionMask = comp.CollisionMask,
        TagId = comp.TagId,
        ColliderId = comp.ColliderId,
        Flags = (Physics3DCharacterCreateFlags)(comp.Flags & 0x1Fu),
    };
}

// Per-tick Root Motion desired world displacement input (Spec 0354 R3 / ADR 0388 D4).
public readonly record struct CharacterRootMotionDelta(
    Vector3 WorldDelta,
    bool IncludeVertical = false,
    Quaternion? FacingRotation = null);

// Per-tick gameplay movement input for a CharacterVirtual (Spec 0354 R1/R3).
public struct Character3DMoveInput
{
    public Vector3 DesiredVelocity;
    public bool JumpPressed;
    public bool JumpHeld;
    public CharacterRootMotionDelta? RootMotion;
    public Quaternion? FacingRotation;
    public float GravityFactor;
    public float AirControl;
    public float JumpSpeed;
    public float CoyoteTime;
    public float JumpBufferTime;
    public bool DisableStepUp;
    public bool DisableStickToFloor;
    public bool OverrideVerticalVelocity;

    public static Character3DMoveInput Create(
        Vector3 desiredVelocity,
        bool jumpPressed = false,
        bool jumpHeld = false,
        Quaternion? facingRotation = null,
        float gravityFactor = 1.0f,
        float airControl = 0.35f,
        float jumpSpeed = 8.0f,
        float coyoteTime = 0.12f,
        float jumpBufferTime = 0.12f,
        CharacterRootMotionDelta? rootMotion = null,
        bool disableStepUp = false,
        bool disableStickToFloor = false,
        bool overrideVerticalVelocity = false) => new()
    {
        DesiredVelocity = desiredVelocity,
        JumpPressed = jumpPressed,
        JumpHeld = jumpHeld,
        RootMotion = rootMotion,
        FacingRotation = facingRotation,
        GravityFactor = gravityFactor,
        AirControl = airControl,
        JumpSpeed = jumpSpeed,
        CoyoteTime = coyoteTime,
        JumpBufferTime = jumpBufferTime,
        DisableStepUp = disableStepUp,
        DisableStickToFloor = disableStickToFloor,
        OverrideVerticalVelocity = overrideVerticalVelocity,
    };

    public static Character3DMoveInput FromComponent(
        in CharacterController3D comp,
        Vector3 desiredVelocity,
        bool jumpPressed = false,
        bool jumpHeld = false,
        Quaternion? facingRotation = null,
        CharacterRootMotionDelta? rootMotion = null) =>
        Create(
            desiredVelocity,
            jumpPressed,
            jumpHeld,
            facingRotation,
            comp.GravityFactor,
            comp.AirControl,
            comp.JumpSpeed,
            comp.CoyoteTime,
            comp.JumpBufferTime,
            rootMotion);
}

// Authoritative post-step state snapshot for a CharacterVirtual (Spec 0354 R1/R3).
public readonly record struct Physics3DCharacterState(
    Physics3DCharacterHandle Handle,
    EntityRef Entity,
    Physics3DBodyHandle InnerBody,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 ActualDisplacement,
    Vector3 GroundPosition,
    Vector3 GroundNormal,
    Vector3 GroundVelocity,
    Physics3DBodyHandle GroundBody,
    EntityRef GroundEntity,
    Physics3DCharacterGroundState GroundState,
    Physics3DCharacterStateFlags Flags)
{
    public bool IsGrounded => GroundState == Physics3DCharacterGroundState.OnGround;
    public bool HitWall => (Flags & Physics3DCharacterStateFlags.HitWall) != 0;
    public bool SteppedUp => (Flags & Physics3DCharacterStateFlags.SteppedUp) != 0;
}

// Collision-resolved locomotion feedback derived from ActualDisplacement so animations never moonwalk against walls (Spec 0354 R3 / ADR 0388 D4).
public readonly record struct CharacterLocomotionFeedback(
    Vector3 ActualDisplacement,
    Vector3 ActualVelocity,
    float PlanarSpeed,
    float VerticalSpeed,
    Physics3DCharacterGroundState GroundState,
    bool IsGrounded,
    bool SteppedUp,
    bool HitWall,
    Vector3 GroundNormal,
    Vector3 GroundVelocity);

// Optional parameter IDs for zero-alloc binding of CharacterLocomotionFeedback onto AnimatorHost (Spec 0354 R3).
public readonly record struct CharacterLocomotionParamIds(
    AnimationParamId? PlanarSpeed = null,
    AnimationParamId? VerticalSpeed = null,
    AnimationParamId? IsGrounded = null,
    AnimationParamId? HitWall = null,
    AnimationParamId? SteppedUp = null);

// Pure-managed bridge converting collision-resolved character motion into AnimatorHost parameters (zero native AnimationHost edits; Spec 0354 R3).
public static class CharacterAnimationBridge
{
    public static CharacterLocomotionFeedback ComputeLocomotionFeedback(
        in Physics3DCharacterState state,
        float fixedDeltaTime)
    {
        float invDt = (float.IsFinite(fixedDeltaTime) && fixedDeltaTime > 1e-6f) ? (1.0f / fixedDeltaTime) : 0.0f;
        Vector3 actualVel = state.ActualDisplacement * invDt;
        // Subtract ground platform velocity when grounded so standing still on a moving platform reports ~0 planar speed.
        Vector3 relVel = state.IsGrounded ? (actualVel - state.GroundVelocity) : actualVel;
        float planarSpeed = MathF.Sqrt(relVel.X * relVel.X + relVel.Z * relVel.Z);
        if (planarSpeed < 1e-3f) planarSpeed = 0.0f;
        return new CharacterLocomotionFeedback(
            state.ActualDisplacement,
            actualVel,
            planarSpeed,
            actualVel.Y,
            state.GroundState,
            state.IsGrounded,
            state.SteppedUp,
            state.HitWall,
            state.GroundNormal,
            state.GroundVelocity);
    }

    public static void ApplyLocomotionFeedback(
        AnimatorHost animator,
        EntityGuid entity,
        in CharacterLocomotionFeedback feedback,
        in CharacterLocomotionParamIds paramIds)
    {
        ArgumentNullException.ThrowIfNull(animator);
        if (paramIds.PlanarSpeed is AnimationParamId speedId)
            animator.SetFloat(entity, speedId, feedback.PlanarSpeed);
        if (paramIds.VerticalSpeed is AnimationParamId vSpeedId)
            animator.SetFloat(entity, vSpeedId, feedback.VerticalSpeed);
        if (paramIds.IsGrounded is AnimationParamId groundedId)
            animator.SetBool(entity, groundedId, feedback.IsGrounded);
        if (paramIds.HitWall is AnimationParamId hitWallId)
            animator.SetBool(entity, hitWallId, feedback.HitWall);
        if (paramIds.SteppedUp is AnimationParamId steppedUpId)
            animator.SetBool(entity, steppedUpId, feedback.SteppedUp);
    }
}

[Flags]
public enum Physics3DDebugDrawFlags : uint
{
    None = 0u,
    SolidBodies = 1u << 0,
    Triggers = 1u << 1,
    Sleeping = 1u << 2,
    CenterOfMass = 1u << 3,
    Joints = 1u << 4,
    Vehicles = 1u << 5,
    All = SolidBodies | Triggers | Sleeping | CenterOfMass | Joints | Vehicles,
}

public readonly record struct Physics3DDebugLine(Vector3 A, Vector3 B, Vector4 Color);

public struct Physics3DSubShapeDesc
{
    public Physics3DShapeKind ShapeKind;
    public uint SubColliderId;
    public Vector3 LocalPosition;
    public Quaternion LocalRotation;
    public Vector3 LocalScale;
    public Vector3 ShapeParams;
    public byte[]? CookedBlob;
}

public sealed record Physics3DSceneDiagnostic(
    string Code,
    EntityGuid Entity,
    string Component,
    string Message);

public sealed class Physics3DSceneSyncResult
{
    public Physics3DSceneSyncResult(
        bool isOk,
        System.Collections.Generic.IReadOnlyList<Physics3DSceneDiagnostic> diagnostics,
        int createdBodies,
        int loadedShapes,
        System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DBodyHandle>? entityBodies = null,
        int createdCharacters = 0,
        System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DCharacterHandle>? entityCharacters = null,
        int createdJoints = 0,
        System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DJointHandle>? entityJoints = null,
        int createdVehicles = 0,
        System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DVehicleHandle>? entityVehicles = null)
    {
        IsOk = isOk;
        Diagnostics = diagnostics;
        CreatedBodies = createdBodies;
        LoadedShapes = loadedShapes;
        EntityBodies = entityBodies ?? s_emptyBodies;
        CreatedCharacters = createdCharacters;
        EntityCharacters = entityCharacters ?? s_emptyCharacters;
        CreatedJoints = createdJoints;
        EntityJoints = entityJoints ?? s_emptyJoints;
        CreatedVehicles = createdVehicles;
        EntityVehicles = entityVehicles ?? s_emptyVehicles;
    }

    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DBodyHandle> s_emptyBodies = new();
    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DCharacterHandle> s_emptyCharacters = new();
    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DJointHandle> s_emptyJoints = new();
    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DVehicleHandle> s_emptyVehicles = new();

    public bool IsOk { get; }
    public System.Collections.Generic.IReadOnlyList<Physics3DSceneDiagnostic> Diagnostics { get; }
    public int CreatedBodies { get; }
    public int LoadedShapes { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DBodyHandle> EntityBodies { get; }
    public int CreatedCharacters { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DCharacterHandle> EntityCharacters { get; }
    public int CreatedJoints { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DJointHandle> EntityJoints { get; }
    public int CreatedVehicles { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DVehicleHandle> EntityVehicles { get; }
}

public sealed class Physics3DWorldConfig
{
    public const uint AutoWorkerThreads = 0xFFFFFFFFu;

    public Vector3 Gravity { get; set; } = new(0.0f, -9.81f, 0.0f);
    public uint MaxBodies { get; set; } = 4096u;
    public uint MaxBodyPairs { get; set; } = 16384u;
    public uint MaxContactConstraints { get; set; } = 16384u;
    public uint TempAllocatorBytes { get; set; } = 10u * 1024u * 1024u;
    // 0 = JobSystemSingleThreaded (default), 1..16 = JobSystemThreadPool, AutoWorkerThreads = hardware auto (Spec 0361 R1).
    public uint WorkerThreadCount { get; set; } = 0u;
}

public readonly record struct Physics3DDeterminismInfo(
    uint JoltVersionMajor,
    uint JoltVersionMinor,
    uint JoltVersionPatch,
    uint WorkerThreadCount,
    bool CrossPlatformDeterministic,
    bool DoublePrecision,
    string JoltCommitSha,
    string CompilerId,
    string TargetArch,
    string BuildConfig);

public sealed class Physics3DBatchConfig
{
    public uint WorldCount { get; set; } = 1u;
    // 0 = sequential reference, 1..16 = persistent C++20 worker pool, Physics3DWorldConfig.AutoWorkerThreads = auto.
    public uint BatchWorkerThreads { get; set; } = 0u;
    public Physics3DWorldConfig WorldConfig { get; set; } = new();
}

// P0 Box descriptor preserved verbatim for backward compatibility.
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

// P1/P2 unified 3D body creation descriptor supporting primitive & complex shapes, LocalCenter, positive scale, Kinematic, CCD, 32-bit layers, and Triggers (Specs 0348 & 0350).
public struct Body3DCreateDesc
{
    public EntityRef Entity;
    public Physics3DMotionType MotionType;
    public Physics3DShapeKind ShapeKind;
    public Physics3DMotionQuality MotionQuality;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 LocalCenter;
    // Box: HalfExtents; Sphere: (Radius, 0, 0); Capsule: (Radius, HalfHeight, 0).
    public Vector3 ShapeParams;
    public Physics3DShapeHandle ShapeHandle;
    public Vector3 Scale;
    public Vector3 LinearVelocity;
    public Vector3 AngularVelocity;
    public float Mass;
    public PhysicsMaterial3D Material;
    public uint LayerBits;
    public uint CollisionMask;
    public uint TagId;
    public uint ColliderId;
    public bool IsTrigger;
    public bool AllowSleep;
    public bool Enabled;
    public bool SyncTransformToWorld;

    public static Body3DCreateDesc FromBox(
        in BoxCollider3D collider,
        Vector3 position,
        Quaternion? rotation = null,
        Rigidbody3D? rigidbody = null,
        EntityRef entity = default,
        PhysicsMaterial3D? staticMaterial = null,
        Vector3? scale = null) =>
        Build(Physics3DShapeKind.Box, collider.LocalCenter, collider.HalfExtents, default,
            collider.LayerBits, collider.CollisionMask, collider.TagId, collider.ColliderId,
            collider.IsTrigger != 0, collider.Enabled != 0,
            position, rotation, scale, rigidbody, entity, staticMaterial);

    public static Body3DCreateDesc FromSphere(
        in SphereCollider3D collider,
        Vector3 position,
        Quaternion? rotation = null,
        Rigidbody3D? rigidbody = null,
        EntityRef entity = default,
        PhysicsMaterial3D? staticMaterial = null,
        Vector3? scale = null) =>
        Build(Physics3DShapeKind.Sphere, collider.LocalCenter, new Vector3(collider.Radius, 0.0f, 0.0f), default,
            collider.LayerBits, collider.CollisionMask, collider.TagId, collider.ColliderId,
            collider.IsTrigger != 0, collider.Enabled != 0,
            position, rotation, scale, rigidbody, entity, staticMaterial);

    public static Body3DCreateDesc FromCapsule(
        in CapsuleCollider3D collider,
        Vector3 position,
        Quaternion? rotation = null,
        Rigidbody3D? rigidbody = null,
        EntityRef entity = default,
        PhysicsMaterial3D? staticMaterial = null,
        Vector3? scale = null) =>
        Build(Physics3DShapeKind.Capsule, collider.LocalCenter, new Vector3(collider.Radius, collider.HalfHeight, 0.0f), default,
            collider.LayerBits, collider.CollisionMask, collider.TagId, collider.ColliderId,
            collider.IsTrigger != 0, collider.Enabled != 0,
            position, rotation, scale, rigidbody, entity, staticMaterial);

    public static Body3DCreateDesc FromShape(
        Physics3DShapeKind shapeKind,
        Physics3DShapeHandle shapeHandle,
        Vector3 position,
        Quaternion? rotation = null,
        Vector3? scale = null,
        Vector3 localCenter = default,
        Rigidbody3D? rigidbody = null,
        EntityRef entity = default,
        PhysicsMaterial3D? staticMaterial = null,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        bool isTrigger = false,
        uint tagId = 0u,
        uint colliderId = 0u,
        bool enabled = true) =>
        Build(shapeKind, localCenter, Vector3.Zero, shapeHandle, layerBits, collisionMask, tagId, colliderId,
            isTrigger, enabled, position, rotation, scale, rigidbody, entity, staticMaterial);

    private static Body3DCreateDesc Build(
        Physics3DShapeKind shapeKind,
        Vector3 localCenter,
        Vector3 shapeParams,
        Physics3DShapeHandle shapeHandle,
        uint layerBits,
        uint collisionMask,
        uint tagId,
        uint colliderId,
        bool isTrigger,
        bool enabled,
        Vector3 position,
        Quaternion? rotation,
        Vector3? scale,
        Rigidbody3D? rigidbody,
        EntityRef entity,
        PhysicsMaterial3D? staticMaterial)
    {
        bool hasRb = rigidbody.HasValue;
        Rigidbody3D rb = rigidbody ?? default;
        return new Body3DCreateDesc
        {
            Entity = entity,
            MotionType = hasRb ? (Physics3DMotionType)rb.MotionType : Physics3DMotionType.Static,
            ShapeKind = shapeKind,
            MotionQuality = hasRb ? (Physics3DMotionQuality)rb.MotionQuality : Physics3DMotionQuality.Discrete,
            Position = position,
            Rotation = rotation ?? Quaternion.Identity,
            LocalCenter = localCenter,
            ShapeParams = shapeParams,
            ShapeHandle = shapeHandle,
            Scale = scale ?? Vector3.One,
            Mass = hasRb ? rb.Mass : 0.0f,
            Material = hasRb ? rb.Material : (staticMaterial ?? PhysicsMaterial3D.Default),
            LayerBits = layerBits == 0u ? PhysicsLayers.World : layerBits,
            CollisionMask = collisionMask,
            TagId = tagId,
            ColliderId = colliderId,
            IsTrigger = isTrigger,
            AllowSleep = !hasRb || rb.AllowSleep != 0,
            Enabled = enabled,
            SyncTransformToWorld = hasRb && rb.SyncTransformToWorld != 0,
        };
    }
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

public struct Physics3DQueryDesc
{
    public Physics3DQueryKind Kind;
    public Vector3 Origin;
    public Vector3 Direction;
    public Quaternion Rotation;
    public Vector3 ShapeParams;
    public float MaxDistance;
    public uint LayerMask;
    public Physics3DQueryFlags Flags;
    public uint MaxHits;
    public Physics3DBodyHandle IgnoreBody;
    public EntityRef IgnoreEntity;

    public static Physics3DQueryDesc Raycast(
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        uint layerMask = PhysicsLayers.All,
        bool closestOnly = false,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.Raycast,
        Origin = origin,
        Direction = direction,
        Rotation = Quaternion.Identity,
        MaxDistance = maxDistance,
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (closestOnly ? Physics3DQueryFlags.ClosestOnly : Physics3DQueryFlags.None)
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc OverlapSphere(
        Vector3 center,
        float radius,
        uint layerMask = PhysicsLayers.All,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.OverlapSphere,
        Origin = center,
        Rotation = Quaternion.Identity,
        ShapeParams = new Vector3(radius, 0.0f, 0.0f),
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc OverlapBox(
        Vector3 center,
        Vector3 halfExtents,
        Quaternion? rotation = null,
        uint layerMask = PhysicsLayers.All,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.OverlapBox,
        Origin = center,
        Rotation = rotation ?? Quaternion.Identity,
        ShapeParams = halfExtents,
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc OverlapCapsule(
        Vector3 center,
        float radius,
        float halfHeight,
        Quaternion? rotation = null,
        uint layerMask = PhysicsLayers.All,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.OverlapCapsule,
        Origin = center,
        Rotation = rotation ?? Quaternion.Identity,
        ShapeParams = new Vector3(radius, halfHeight, 0.0f),
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc ShapeCastSphere(
        Vector3 origin,
        float radius,
        Vector3 direction,
        float maxDistance,
        uint layerMask = PhysicsLayers.All,
        bool closestOnly = false,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.ShapeCastSphere,
        Origin = origin,
        Direction = direction,
        Rotation = Quaternion.Identity,
        ShapeParams = new Vector3(radius, 0.0f, 0.0f),
        MaxDistance = maxDistance,
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (closestOnly ? Physics3DQueryFlags.ClosestOnly : Physics3DQueryFlags.None)
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc ShapeCastBox(
        Vector3 origin,
        Vector3 halfExtents,
        Quaternion rotation,
        Vector3 direction,
        float maxDistance,
        uint layerMask = PhysicsLayers.All,
        bool closestOnly = false,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.ShapeCastBox,
        Origin = origin,
        Direction = direction,
        Rotation = rotation,
        ShapeParams = halfExtents,
        MaxDistance = maxDistance,
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (closestOnly ? Physics3DQueryFlags.ClosestOnly : Physics3DQueryFlags.None)
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };

    public static Physics3DQueryDesc ShapeCastCapsule(
        Vector3 origin,
        float radius,
        float halfHeight,
        Quaternion rotation,
        Vector3 direction,
        float maxDistance,
        uint layerMask = PhysicsLayers.All,
        bool closestOnly = false,
        bool includeTriggers = false,
        Physics3DBodyHandle ignoreBody = default,
        EntityRef ignoreEntity = default,
        uint maxHits = 0u) => new()
    {
        Kind = Physics3DQueryKind.ShapeCastCapsule,
        Origin = origin,
        Direction = direction,
        Rotation = rotation,
        ShapeParams = new Vector3(radius, halfHeight, 0.0f),
        MaxDistance = maxDistance,
        LayerMask = layerMask,
        Flags = Physics3DQueryFlags.IgnoreBackfaces
                | (closestOnly ? Physics3DQueryFlags.ClosestOnly : Physics3DQueryFlags.None)
                | (includeTriggers ? Physics3DQueryFlags.IncludeTriggers : Physics3DQueryFlags.None),
        MaxHits = maxHits,
        IgnoreBody = ignoreBody,
        IgnoreEntity = ignoreEntity,
    };
}

public readonly record struct Physics3DQueryHit(
    uint QueryIndex,
    Physics3DBodyHandle Body,
    EntityRef Entity,
    uint ColliderId,
    uint TagId,
    uint SubShapeId,
    bool IsTrigger,
    float Distance,
    Vector3 Point,
    Vector3 Normal);

public readonly record struct Physics3DQueryRange(int Offset, int Count);

// Pure-unmanaged IEventBus contact event published after Physics3D.Step (zero strings, 0 B/tick; Spec 0348 R4 / ADR 0382 D4).
public readonly struct PhysicsContactEvent
{
    public Physics3DEventPhase Phase { get; }
    public Physics3DBodyHandle BodyA { get; }
    public Physics3DBodyHandle BodyB { get; }
    public EntityRef EntityA { get; }
    public EntityRef EntityB { get; }
    public uint TagIdA { get; }
    public uint TagIdB { get; }
    public uint ColliderIdA { get; }
    public uint ColliderIdB { get; }
    public Vector3 ContactPoint { get; }
    public Vector3 ContactNormal { get; }
    public float PenetrationDepth { get; }
    public float NormalImpulse { get; }

    public PhysicsContactEvent(
        Physics3DEventPhase phase,
        Physics3DBodyHandle bodyA,
        Physics3DBodyHandle bodyB,
        EntityRef entityA,
        EntityRef entityB,
        uint tagIdA,
        uint tagIdB,
        uint colliderIdA,
        uint colliderIdB,
        Vector3 contactPoint,
        Vector3 contactNormal,
        float penetrationDepth,
        float normalImpulse)
    {
        Phase = phase;
        BodyA = bodyA;
        BodyB = bodyB;
        EntityA = entityA;
        EntityB = entityB;
        TagIdA = tagIdA;
        TagIdB = tagIdB;
        ColliderIdA = colliderIdA;
        ColliderIdB = colliderIdB;
        ContactPoint = contactPoint;
        ContactNormal = contactNormal;
        PenetrationDepth = penetrationDepth;
        NormalImpulse = normalImpulse;
    }
}

// Pure-unmanaged IEventBus trigger event published after Physics3D.Step (zero strings, 0 B/tick; Spec 0348 R4 / ADR 0382 D4).
public readonly struct PhysicsTriggerEvent
{
    public Physics3DEventPhase Phase { get; }
    public Physics3DBodyHandle TriggerBody { get; }
    public Physics3DBodyHandle VisitorBody { get; }
    public EntityRef TriggerEntity { get; }
    public EntityRef VisitorEntity { get; }
    public uint TriggerTagId { get; }
    public uint VisitorTagId { get; }
    public uint TriggerColliderId { get; }
    public uint VisitorColliderId { get; }

    public PhysicsTriggerEvent(
        Physics3DEventPhase phase,
        Physics3DBodyHandle triggerBody,
        Physics3DBodyHandle visitorBody,
        EntityRef triggerEntity,
        EntityRef visitorEntity,
        uint triggerTagId,
        uint visitorTagId,
        uint triggerColliderId,
        uint visitorColliderId)
    {
        Phase = phase;
        TriggerBody = triggerBody;
        VisitorBody = visitorBody;
        TriggerEntity = triggerEntity;
        VisitorEntity = visitorEntity;
        TriggerTagId = triggerTagId;
        VisitorTagId = visitorTagId;
        TriggerColliderId = triggerColliderId;
        VisitorColliderId = visitorColliderId;
    }
}

public interface IPhysics3DView
{
    bool IsEnabled { get; }

    // P0 body & motion API (preserved verbatim)
    Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc);
    void DestroyBody(Physics3DBodyHandle handle);
    void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled);
    void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse);
    void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false);
    ReadOnlySpan<Physics3DBodyState> LastChangedBodies { get; }
    bool TryGetBodyState(Physics3DBodyHandle handle, out Physics3DBodyState state);
    Physics3DWorldStats GetStats();

    // P1 body, motion, spatial query & event API (Spec 0348 R1-R5)
    Physics3DBodyHandle CreateBody(in Body3DCreateDesc desc);
    void AddForce(Physics3DBodyHandle handle, Vector3 force);
    void SetVelocity(Physics3DBodyHandle handle, Vector3? linearVelocity = null, Vector3? angularVelocity = null);
    void MoveKinematic(Physics3DBodyHandle handle, Vector3 targetPosition, Quaternion targetRotation);

    int ExecuteQueries(
        ReadOnlySpan<Physics3DQueryDesc> queries,
        Span<Physics3DQueryHit> outHits,
        Span<Physics3DQueryRange> outRanges,
        out int totalRequiredHits);
    int Raycast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits);
    bool TryRaycastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit);
    int Overlap(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits);
    int ShapeCast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits);
    bool TryShapeCastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit);

    ReadOnlySpan<PhysicsContactEvent> LastContactEvents { get; }
    ReadOnlySpan<PhysicsTriggerEvent> LastTriggerEvents { get; }

    // P2 complex shapes, scene-component hierarchy sync & runtime debug wireframes (Spec 0350 R1-R6)
    bool DebugDrawEnabled { get; set; }
    Physics3DDebugDrawFlags DebugDrawFlags { get; set; }
    uint DebugDrawMaxSegments { get; set; }
    Physics3DShapeHandle CreateShapeFromBlob(ReadOnlySpan<byte> blob);
    bool TryCreateShapeFromBlob(ReadOnlySpan<byte> blob, out Physics3DShapeHandle handle, out string? error);
    void DestroyShape(Physics3DShapeHandle handle);
    bool TryCookCompoundShape(ReadOnlySpan<Physics3DSubShapeDesc> children, out byte[] blob, out string? error);
    int ExtractDebugLines(
        Span<Physics3DDebugLine> outLines,
        out int requiredLines,
        Physics3DDebugDrawFlags flags = Physics3DDebugDrawFlags.All,
        uint maxSegments = 65536u);
    Physics3DSceneSyncResult SyncFromScene(
        IWorldView world,
        ComponentStore components,
        string? physicsShapesManifestPath = null);

    // P3 CharacterVirtual controller, teleport, state readback & collision-resolved locomotion feedback (Spec 0354 R1-R3)
    Physics3DCharacterHandle CreateCharacter(in Character3DCreateDesc desc);
    void DestroyCharacter(Physics3DCharacterHandle handle);
    void SetCharacterInput(Physics3DCharacterHandle handle, in Character3DMoveInput input);
    void TeleportCharacter(
        Physics3DCharacterHandle handle,
        Vector3 position,
        Quaternion? rotation = null,
        bool clearVelocity = true,
        bool resetTimers = true,
        Vector3 linearVelocity = default);
    ReadOnlySpan<Physics3DCharacterState> LastCharacterStates { get; }
    bool TryGetCharacterState(Physics3DCharacterHandle handle, out Physics3DCharacterState state);
    bool TryGetCharacterLocomotionFeedback(
        Physics3DCharacterHandle handle,
        float fixedDeltaTime,
        out CharacterLocomotionFeedback feedback);

    // P4-A Two-Body Joints & Constraints (Fixed, Hinge, Distance/Spring, SixDOF; Spec 0356 R1-R3 / ADR 0390)
    Physics3DJointHandle CreateJoint(in Joint3DCreateDesc desc);
    void DestroyJoint(Physics3DJointHandle handle);
    void SetJointControl(Physics3DJointHandle handle, in Joint3DControl control);
    ReadOnlySpan<Physics3DJointState> LastJointStates { get; }
    ReadOnlySpan<PhysicsJointBrokenEvent> LastJointBrokenEvents { get; }
    bool TryGetJointState(Physics3DJointHandle handle, out Physics3DJointState state);

    // P4-B Articulated Ragdoll & Wheeled Vehicle Constraint (Spec 0359 R1-R3 / ADR 0393)
    Physics3DRagdollHandle CreateRagdoll(in Ragdoll3DCreateDesc desc);
    void DestroyRagdoll(Physics3DRagdollHandle handle);
    void SetRagdollControl(Physics3DRagdollHandle handle, in Ragdoll3DControl control);
    void AddRagdollImpulse(Physics3DRagdollHandle handle, int partIndex, Vector3 impulse);
    int ReadRagdollPoses(Physics3DRagdollHandle handle, Span<Physics3DRagdollPartState> outStates, out int requiredParts);

    Physics3DVehicleHandle CreateVehicle(in Vehicle3DCreateDesc desc);
    void DestroyVehicle(Physics3DVehicleHandle handle);
    void SetVehicleControl(Physics3DVehicleHandle handle, in Vehicle3DControl control);
    ReadOnlySpan<Physics3DVehicleState> LastVehicleStates { get; }
    bool TryGetVehicleState(Physics3DVehicleHandle handle, out Physics3DVehicleState state);
    int ReadVehicleWheelStates(Physics3DVehicleHandle handle, Span<Physics3DVehicleWheelState> outWheels, out int requiredWheels);

    // P5 Determinism Provenance, Canonical Digest & APSN v1 State Snapshots (Spec 0361 R2-R5 / ADR 0395)
    Physics3DDeterminismInfo GetDeterminismInfo();
    ulong ComputeStateDigest();
    int SaveSnapshot(Span<byte> outBytes, out int requiredBytes);
    bool TryRestoreSnapshot(ReadOnlySpan<byte> snapshot, out string? error);
    void RestoreSnapshot(ReadOnlySpan<byte> snapshot);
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
    // Verifies C# unmanaged struct sizes and field offsets match C ABI v1.34/v1.35 byte-for-byte (Specs 0344 & 0348).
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
    public bool DebugDrawEnabled { get => false; set { } }
    public Physics3DDebugDrawFlags DebugDrawFlags { get => Physics3DDebugDrawFlags.All; set { } }
    public uint DebugDrawMaxSegments { get => 65536u; set { } }
    public ReadOnlySpan<Physics3DBodyState> LastChangedBodies => ReadOnlySpan<Physics3DBodyState>.Empty;
    public ReadOnlySpan<PhysicsContactEvent> LastContactEvents => ReadOnlySpan<PhysicsContactEvent>.Empty;
    public ReadOnlySpan<PhysicsTriggerEvent> LastTriggerEvents => ReadOnlySpan<PhysicsTriggerEvent>.Empty;
    public ReadOnlySpan<Physics3DCharacterState> LastCharacterStates => ReadOnlySpan<Physics3DCharacterState>.Empty;
    public ReadOnlySpan<Physics3DJointState> LastJointStates => ReadOnlySpan<Physics3DJointState>.Empty;
    public ReadOnlySpan<PhysicsJointBrokenEvent> LastJointBrokenEvents => ReadOnlySpan<PhysicsJointBrokenEvent>.Empty;
    public ReadOnlySpan<Physics3DVehicleState> LastVehicleStates => ReadOnlySpan<Physics3DVehicleState>.Empty;

    public Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc) => throw NotEnabled();
    public Physics3DBodyHandle CreateBody(in Body3DCreateDesc desc) => throw NotEnabled();
    public void DestroyBody(Physics3DBodyHandle handle) => throw NotEnabled();
    public void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled) => throw NotEnabled();
    public void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse) => throw NotEnabled();
    public void AddForce(Physics3DBodyHandle handle, Vector3 force) => throw NotEnabled();
    public void SetVelocity(Physics3DBodyHandle handle, Vector3? linearVelocity = null, Vector3? angularVelocity = null) => throw NotEnabled();
    public void MoveKinematic(Physics3DBodyHandle handle, Vector3 targetPosition, Quaternion targetRotation) => throw NotEnabled();
    public void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false) => throw NotEnabled();

    public Physics3DShapeHandle CreateShapeFromBlob(ReadOnlySpan<byte> blob) => throw NotEnabled();
    public bool TryCreateShapeFromBlob(ReadOnlySpan<byte> blob, out Physics3DShapeHandle handle, out string? error)
    {
        handle = default;
        error = "Physics3D is not enabled.";
        return false;
    }
    public void DestroyShape(Physics3DShapeHandle handle) => throw NotEnabled();
    public bool TryCookCompoundShape(ReadOnlySpan<Physics3DSubShapeDesc> children, out byte[] blob, out string? error)
    {
        blob = Array.Empty<byte>();
        error = "Physics3D is not enabled.";
        return false;
    }
    public int ExtractDebugLines(
        Span<Physics3DDebugLine> outLines,
        out int requiredLines,
        Physics3DDebugDrawFlags flags = Physics3DDebugDrawFlags.All,
        uint maxSegments = 65536u) => throw NotEnabled();
    public Physics3DSceneSyncResult SyncFromScene(
        IWorldView world,
        ComponentStore components,
        string? physicsShapesManifestPath = null) => throw NotEnabled();

    public Physics3DCharacterHandle CreateCharacter(in Character3DCreateDesc desc) => throw NotEnabled();
    public void DestroyCharacter(Physics3DCharacterHandle handle) => throw NotEnabled();
    public void SetCharacterInput(Physics3DCharacterHandle handle, in Character3DMoveInput input) => throw NotEnabled();
    public void TeleportCharacter(
        Physics3DCharacterHandle handle,
        Vector3 position,
        Quaternion? rotation = null,
        bool clearVelocity = true,
        bool resetTimers = true,
        Vector3 linearVelocity = default) => throw NotEnabled();
    public bool TryGetCharacterState(Physics3DCharacterHandle handle, out Physics3DCharacterState state)
    {
        state = default;
        return false;
    }
    public bool TryGetCharacterLocomotionFeedback(
        Physics3DCharacterHandle handle,
        float fixedDeltaTime,
        out CharacterLocomotionFeedback feedback)
    {
        feedback = default;
        return false;
    }

    public Physics3DJointHandle CreateJoint(in Joint3DCreateDesc desc) => throw NotEnabled();
    public void DestroyJoint(Physics3DJointHandle handle) => throw NotEnabled();
    public void SetJointControl(Physics3DJointHandle handle, in Joint3DControl control) => throw NotEnabled();
    public bool TryGetJointState(Physics3DJointHandle handle, out Physics3DJointState state)
    {
        state = default;
        return false;
    }

    public Physics3DRagdollHandle CreateRagdoll(in Ragdoll3DCreateDesc desc) => throw NotEnabled();
    public void DestroyRagdoll(Physics3DRagdollHandle handle) => throw NotEnabled();
    public void SetRagdollControl(Physics3DRagdollHandle handle, in Ragdoll3DControl control) => throw NotEnabled();
    public void AddRagdollImpulse(Physics3DRagdollHandle handle, int partIndex, Vector3 impulse) => throw NotEnabled();
    public int ReadRagdollPoses(Physics3DRagdollHandle handle, Span<Physics3DRagdollPartState> outStates, out int requiredParts) => throw NotEnabled();

    public Physics3DVehicleHandle CreateVehicle(in Vehicle3DCreateDesc desc) => throw NotEnabled();
    public void DestroyVehicle(Physics3DVehicleHandle handle) => throw NotEnabled();
    public void SetVehicleControl(Physics3DVehicleHandle handle, in Vehicle3DControl control) => throw NotEnabled();
    public bool TryGetVehicleState(Physics3DVehicleHandle handle, out Physics3DVehicleState state)
    {
        state = default;
        return false;
    }
    public int ReadVehicleWheelStates(Physics3DVehicleHandle handle, Span<Physics3DVehicleWheelState> outWheels, out int requiredWheels) => throw NotEnabled();
    public Physics3DDeterminismInfo GetDeterminismInfo() => throw NotEnabled();
    public ulong ComputeStateDigest() => throw NotEnabled();
    public int SaveSnapshot(Span<byte> outBytes, out int requiredBytes) => throw NotEnabled();
    public bool TryRestoreSnapshot(ReadOnlySpan<byte> snapshot, out string? error)
    {
        error = "Physics3D is not enabled.";
        return false;
    }
    public void RestoreSnapshot(ReadOnlySpan<byte> snapshot) => throw NotEnabled();

    public int ExecuteQueries(
        ReadOnlySpan<Physics3DQueryDesc> queries,
        Span<Physics3DQueryHit> outHits,
        Span<Physics3DQueryRange> outRanges,
        out int totalRequiredHits) => throw NotEnabled();

    public int Raycast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits) => throw NotEnabled();
    public bool TryRaycastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit) => throw NotEnabled();
    public int Overlap(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits) => throw NotEnabled();
    public int ShapeCast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits) => throw NotEnabled();
    public bool TryShapeCastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit) => throw NotEnabled();

    public bool TryGetBodyState(Physics3DBodyHandle handle, out Physics3DBodyState state)
    {
        state = default;
        return false;
    }

    public Physics3DWorldStats GetStats() => default;

    private static InvalidOperationException NotEnabled() =>
        new("Physics3D is not enabled for this module. Implement IPhysics3DModule to opt into Jolt 3D physics.");
}

// --- P4-B Articulated Ragdoll & Wheeled Vehicle Types (Spec 0359 R1-R3 / ADR 0393) ---

public readonly record struct Physics3DRagdollHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public readonly record struct Physics3DVehicleHandle(uint WorldId, uint Slot, uint Generation)
{
    public bool IsValid => WorldId != 0u && Generation != 0u;
}

public enum Physics3DRagdollJointKind : uint
{
    None = 0u,
    Fixed = 1u,
    Hinge = 2u,
    SwingTwist = 3u,
}

public enum Physics3DRagdollMode : uint
{
    Disabled = 0u,
    Kinematic = 1u,
    Powered = 2u,
    Dynamic = 3u,
}

[Flags]
public enum Physics3DRagdollCreateFlags : uint
{
    None = 0u,
    DisableParentChildCollision = 1u << 0,
    DisableAllSelfCollision = 1u << 1,
    Stabilize = 1u << 2,
    Default = DisableParentChildCollision | Stabilize,
}

[Flags]
public enum Physics3DRagdollControlFlags : uint
{
    None = 0u,
    SetMode = 1u << 0,
    SetPose = 1u << 1,
    DriveKinematics = 1u << 2,
    DriveMotors = 1u << 3,
    ResetWarmStart = 1u << 4,
    WakeBodies = 1u << 5,
}

public struct Ragdoll3DPartDesc
{
    public EntityRef Entity;
    public int ParentIndex;
    public Physics3DRagdollJointKind JointKind;
    public Physics3DShapeKind ShapeKind;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 ShapeParams;
    public float Mass;
    public float Friction;
    public float Restitution;
    public float LinearDamping;
    public float AngularDamping;
    public uint LayerBits;
    public uint CollisionMask;
    public Vector3 JointPosition;
    public Vector3 JointTwistAxis;
    public Vector3 JointPlaneAxis;
    public float NormalHalfConeRadians;
    public float PlaneHalfConeRadians;
    public float TwistMinRadians;
    public float TwistMaxRadians;
    public float MotorFrequency;
    public float MotorDamping;
    public float MotorMaxTorque;
    public bool SyncTransformToWorld;
}

public struct Ragdoll3DCreateDesc
{
    public Physics3DRagdollMode InitialMode;
    public Physics3DRagdollCreateFlags Flags;
    public uint TagId;
    public Ragdoll3DPartDesc[] Parts;
}

public readonly record struct Ragdoll3DPartPose(Vector3 Position, Quaternion Rotation);

public struct Ragdoll3DControl
{
    public Physics3DRagdollMode Mode;
    public Physics3DRagdollControlFlags Flags;
    public float DriveDeltaTime;
    public Ragdoll3DPartPose[]? TargetPoses;

    public static Ragdoll3DControl SwitchMode(Physics3DRagdollMode mode, bool wakeBodies = true) => new()
    {
        Mode = mode,
        Flags = Physics3DRagdollControlFlags.SetMode | (wakeBodies ? Physics3DRagdollControlFlags.WakeBodies : Physics3DRagdollControlFlags.None),
    };
}

public readonly record struct Physics3DRagdollPartState(
    Physics3DRagdollHandle Ragdoll,
    uint PartIndex,
    EntityRef Entity,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    uint Flags)
{
    public bool IsActive => (Flags & 1u) != 0u;
    public bool IsInPhysicsSystem => (Flags & 2u) != 0u;
}

// Ready-to-use 10-limb humanoid ragdoll preset factory (Spec 0359 R1 / ADR 0393 D1).
public static class Ragdoll3DPresets
{
    public const int HumanoidPartCount = 10;

    public static Ragdoll3DCreateDesc CreateHumanoid(
        Vector3 rootPosition,
        ReadOnlySpan<EntityRef> limbEntities = default,
        Physics3DRagdollMode initialMode = Physics3DRagdollMode.Powered,
        uint layerBits = PhysicsLayers.World,
        uint collisionMask = PhysicsLayers.All,
        uint tagId = 0u,
        bool syncTransformsToWorld = true)
    {
        var parts = new Ragdoll3DPartDesc[HumanoidPartCount];

        void Set(int i, int parent, Physics3DRagdollJointKind jk, Physics3DShapeKind sk,
            Vector3 sp, Vector3 relPos, float mass, Vector3 jRelPos, Vector3 twistAx, Vector3 planeAx,
            float normCone, float planeCone, float tMin, float tMax)
        {
            parts[i] = new Ragdoll3DPartDesc
            {
                ParentIndex = parent,
                JointKind = jk,
                ShapeKind = sk,
                Position = rootPosition + relPos,
                Rotation = Quaternion.Identity,
                ShapeParams = sp,
                Mass = mass,
                Friction = 0.55f,
                Restitution = 0.05f,
                LinearDamping = 0.08f,
                AngularDamping = 0.15f,
                LayerBits = layerBits == 0u ? PhysicsLayers.World : layerBits,
                CollisionMask = collisionMask,
                JointPosition = rootPosition + jRelPos,
                JointTwistAxis = twistAx,
                JointPlaneAxis = planeAx,
                NormalHalfConeRadians = normCone,
                PlaneHalfConeRadians = planeCone,
                TwistMinRadians = tMin,
                TwistMaxRadians = tMax,
                MotorFrequency = 10.0f,
                MotorDamping = 1.0f,
                MotorMaxTorque = 180.0f,
                SyncTransformToWorld = syncTransformsToWorld,
            };
        }

        Set(0, -1, Physics3DRagdollJointKind.None, Physics3DShapeKind.Box, new(0.16f, 0.10f, 0.12f), new(0f, 0f, 0f), 12f, Vector3.Zero, Vector3.UnitY, Vector3.UnitX, 0f, 0f, 0f, 0f);
        Set(1, 0, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Box, new(0.15f, 0.14f, 0.11f), new(0f, 0.24f, 0f), 10f, new(0f, 0.10f, 0f), Vector3.UnitY, Vector3.UnitX, 0.35f, 0.35f, -0.35f, 0.35f);
        Set(2, 1, Physics3DRagdollJointKind.Fixed, Physics3DShapeKind.Box, new(0.17f, 0.13f, 0.12f), new(0f, 0.50f, 0f), 9f, new(0f, 0.38f, 0f), Vector3.UnitY, Vector3.UnitX, 0f, 0f, 0f, 0f);
        Set(3, 2, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Sphere, new(0.11f, 0f, 0f), new(0f, 0.75f, 0f), 4.5f, new(0f, 0.64f, 0f), Vector3.UnitY, Vector3.UnitX, 0.45f, 0.45f, -0.6f, 0.6f);
        Set(4, 2, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Capsule, new(0.055f, 0.12f, 0f), new(-0.30f, 0.50f, 0f), 3.0f, new(-0.18f, 0.55f, 0f), -Vector3.UnitX, Vector3.UnitY, 0.9f, 0.9f, -0.5f, 0.5f);
        Set(5, 4, Physics3DRagdollJointKind.Hinge, Physics3DShapeKind.Capsule, new(0.048f, 0.11f, 0f), new(-0.30f, 0.24f, 0f), 2.2f, new(-0.30f, 0.36f, 0f), Vector3.UnitX, Vector3.UnitZ, 0f, 0f, -1.8f, 0.05f);
        Set(6, 2, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Capsule, new(0.055f, 0.12f, 0f), new(0.30f, 0.50f, 0f), 3.0f, new(0.18f, 0.55f, 0f), Vector3.UnitX, Vector3.UnitY, 0.9f, 0.9f, -0.5f, 0.5f);
        Set(7, 6, Physics3DRagdollJointKind.Hinge, Physics3DShapeKind.Capsule, new(0.048f, 0.11f, 0f), new(0.30f, 0.24f, 0f), 2.2f, new(0.30f, 0.36f, 0f), Vector3.UnitX, Vector3.UnitZ, 0f, 0f, -1.8f, 0.05f);
        Set(8, 0, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Capsule, new(0.075f, 0.20f, 0f), new(-0.10f, -0.34f, 0f), 6.0f, new(-0.10f, -0.10f, 0f), -Vector3.UnitY, Vector3.UnitX, 0.7f, 0.7f, -0.4f, 0.4f);
        Set(9, 0, Physics3DRagdollJointKind.SwingTwist, Physics3DShapeKind.Capsule, new(0.075f, 0.20f, 0f), new(0.10f, -0.34f, 0f), 6.0f, new(0.10f, -0.10f, 0f), -Vector3.UnitY, Vector3.UnitX, 0.7f, 0.7f, -0.4f, 0.4f);
        for (int i = 0; i < parts.Length && i < limbEntities.Length; ++i)
        {
            parts[i].Entity = limbEntities[i];
        }

        return new Ragdoll3DCreateDesc
        {
            InitialMode = initialMode,
            Flags = Physics3DRagdollCreateFlags.Default,
            TagId = tagId,
            Parts = parts,
        };
    }
}

[Flags]
public enum Physics3DVehicleCreateFlags : uint
{
    None = 0u,
    Enabled = 1u << 0,
    EnableSuspensionForcePoint = 1u << 1,
    Default = Enabled,
}

[Flags]
public enum Physics3DVehicleControlFlags : uint
{
    None = 0u,
    SetDriverInput = 1u << 0,
    SetManualGear = 1u << 1,
    WakeBody = 1u << 2,
}

[Flags]
public enum Physics3DVehicleStateFlags : uint
{
    None = 0u,
    AnyWheelGrounded = 1u << 0,
    AllWheelsGrounded = 1u << 1,
    Active = 1u << 2,
}

[Flags]
public enum Physics3DVehicleWheelStateFlags : uint
{
    None = 0u,
    HasContact = 1u << 0,
    HitHardPoint = 1u << 1,
}

public struct Vehicle3DWheelDesc
{
    public EntityRef VisualEntity;
    public Vector3 Position;
    public Vector3 SuspensionForcePoint;
    public Vector3 SuspensionDirection;
    public Vector3 SteeringAxis;
    public Vector3 WheelUp;
    public Vector3 WheelForward;
    public float SuspensionMinLength;
    public float SuspensionMaxLength;
    public float SuspensionPreloadLength;
    public float SuspensionFrequency;
    public float SuspensionDamping;
    public float Radius;
    public float Width;
    public float Inertia;
    public float AngularDamping;
    public float MaxSteerAngleRadians;
    public float MaxBrakeTorque;
    public float MaxHandBrakeTorque;
    public float LongitudinalFrictionScale;
    public float LateralFrictionScale;
    public bool SyncVisualEntity;
    public Vector3 VisualLocalScale;
}

public readonly record struct Vehicle3DDifferentialDesc(
    int LeftWheel,
    int RightWheel,
    float DifferentialRatio = 3.42f,
    float LeftRightSplit = 0.5f,
    float LimitedSlipRatio = 1.4f,
    float EngineTorqueRatio = 1.0f);

public readonly record struct Vehicle3DAntiRollBarDesc(
    int LeftWheel,
    int RightWheel,
    float Stiffness = 1000.0f);

public struct Vehicle3DCreateDesc
{
    public Physics3DBodyHandle ChassisBody;
    public Physics3DVehicleCreateFlags Flags;
    public uint TagId;
    public Vector3 Up;
    public Vector3 Forward;
    public float MaxPitchRollAngleRadians;
    public VehicleCollisionTesterKind CollisionTesterKind;
    public float CollisionTesterRadius;
    public uint WheelCollisionMask;
    public float EngineMaxTorque;
    public float EngineMinRpm;
    public float EngineMaxRpm;
    public float EngineInertia;
    public float EngineAngularDamping;
    public VehicleTransmissionMode TransmissionMode;
    public float ShiftUpRpm;
    public float ShiftDownRpm;
    public float ClutchStrength;
    public float SwitchTime;
    public float DifferentialLimitedSlipRatio;
    public Vehicle3DDifferentialDesc[]? Differentials;
    public Vehicle3DAntiRollBarDesc[]? AntiRollBars;
    public Vehicle3DWheelDesc[] Wheels;
}

public struct Vehicle3DControl
{
    public Physics3DVehicleControlFlags Flags;
    public float Forward;
    public float Right;
    public float Brake;
    public float HandBrake;
    public int ManualGear;
    public float ClutchFriction;

    public static Vehicle3DControl Driver(float forward, float right, float brake = 0.0f, float handBrake = 0.0f, bool wakeBody = true) => new()
    {
        Flags = Physics3DVehicleControlFlags.SetDriverInput | (wakeBody ? Physics3DVehicleControlFlags.WakeBody : Physics3DVehicleControlFlags.None),
        Forward = forward,
        Right = right,
        Brake = brake,
        HandBrake = handBrake,
    };
}

public readonly record struct Physics3DVehicleState(
    Physics3DVehicleHandle Vehicle,
    Physics3DBodyHandle ChassisBody,
    EntityRef ChassisEntity,
    uint TagId,
    uint WheelCount,
    uint GroundedWheelCount,
    float SpeedMetersPerSecond,
    float ForwardSpeedMetersPerSecond,
    float EngineRpm,
    int CurrentGear,
    Physics3DVehicleStateFlags Flags)
{
    public bool AnyWheelGrounded => (Flags & Physics3DVehicleStateFlags.AnyWheelGrounded) != 0;
    public bool AllWheelsGrounded => (Flags & Physics3DVehicleStateFlags.AllWheelsGrounded) != 0;
}

public readonly record struct Physics3DVehicleWheelState(
    Physics3DVehicleHandle Vehicle,
    uint WheelIndex,
    EntityRef VisualEntity,
    Vector3 WorldPosition,
    Quaternion WorldRotation,
    Vector3 ContactPoint,
    Vector3 ContactNormal,
    EntityRef ContactEntity,
    float SuspensionLength,
    float SteerAngleRadians,
    float RotationAngleRadians,
    float AngularVelocity,
    float LongitudinalSlip,
    float LateralSlip,
    Physics3DVehicleWheelStateFlags Flags)
{
    public bool HasContact => (Flags & Physics3DVehicleWheelStateFlags.HasContact) != 0;
}
