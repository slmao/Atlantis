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
    All = SolidBodies | Triggers | Sleeping | CenterOfMass,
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
        System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DCharacterHandle>? entityCharacters = null)
    {
        IsOk = isOk;
        Diagnostics = diagnostics;
        CreatedBodies = createdBodies;
        LoadedShapes = loadedShapes;
        EntityBodies = entityBodies ?? s_emptyBodies;
        CreatedCharacters = createdCharacters;
        EntityCharacters = entityCharacters ?? s_emptyCharacters;
    }

    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DBodyHandle> s_emptyBodies = new();
    private static readonly System.Collections.Generic.Dictionary<EntityGuid, Physics3DCharacterHandle> s_emptyCharacters = new();

    public bool IsOk { get; }
    public System.Collections.Generic.IReadOnlyList<Physics3DSceneDiagnostic> Diagnostics { get; }
    public int CreatedBodies { get; }
    public int LoadedShapes { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DBodyHandle> EntityBodies { get; }
    public int CreatedCharacters { get; }
    public System.Collections.Generic.IReadOnlyDictionary<EntityGuid, Physics3DCharacterHandle> EntityCharacters { get; }
}

public sealed class Physics3DWorldConfig
{
    public Vector3 Gravity { get; set; } = new(0.0f, -9.81f, 0.0f);
    public uint MaxBodies { get; set; } = 4096u;
    public uint MaxBodyPairs { get; set; } = 16384u;
    public uint MaxContactConstraints { get; set; } = 16384u;
    public uint TempAllocatorBytes { get; set; } = 10u * 1024u * 1024u;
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
