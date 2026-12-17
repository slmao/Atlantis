using System;
using System.Numerics;

namespace Atlantis.Engine;

// Deterministic zero-allocation kinematic capsule character controller (Spec 0208 R4).
public sealed class CharacterController
{
    private const float SkinWidth = 0.001f;
    private const float GroundProbeDepth = 0.02f;

    private float _coyoteTimer;
    private float _jumpBufferTimer;

    public CharacterController(Vector3 initialFeetPosition, CharacterControllerConfig? config = null)
    {
        Config = config ?? new CharacterControllerConfig();
        if (Config.Radius <= 0.0f || Config.Height <= 0.0f)
            throw new ArgumentOutOfRangeException(nameof(config), "CharacterController Radius and Height must be > 0.");
        Position = initialFeetPosition;
        GroundNormal = Vector3.UnitY;
    }

    public CharacterControllerConfig Config { get; }
    public Vector3 Position { get; private set; }
    public Vector3 Velocity { get; private set; }
    public bool IsGrounded { get; private set; }
    public Vector3 GroundNormal { get; private set; }

    public Aabb GetBounds() => Aabb.FromFeetCapsule(Position, Config.Radius, Config.Height);

    public void Teleport(Vector3 feetPosition)
    {
        Position = feetPosition;
        Velocity = Vector3.Zero;
        IsGrounded = false;
        GroundNormal = Vector3.UnitY;
        _coyoteTimer = 0.0f;
        _jumpBufferTimer = 0.0f;
    }

    public CharacterMoveResult Step(
        PhysicsWorld world,
        Vector2 moveInput,
        bool jumpPressed,
        bool jumpHeld,
        float fixedDeltaTime,
        uint collisionMask = PhysicsLayers.World)
    {
        if (fixedDeltaTime <= 0.0f || !float.IsFinite(fixedDeltaTime))
            return new CharacterMoveResult(Position, Velocity, IsGrounded, GroundNormal, false, false, false);

        float lenSq = moveInput.LengthSquared();
        if (lenSq > 1.0f) moveInput /= MathF.Sqrt(lenSq);

        // Coyote time and jump buffering allow crisp deterministic jumps across gaps.
        _jumpBufferTimer = jumpPressed ? Config.JumpBufferTime : MathF.Max(0.0f, _jumpBufferTimer - fixedDeltaTime);
        _coyoteTimer = IsGrounded ? Config.CoyoteTime : MathF.Max(0.0f, _coyoteTimer - fixedDeltaTime);

        float wishX = moveInput.X * Config.MoveSpeed;
        float wishZ = -moveInput.Y * Config.MoveSpeed;
        float vx = Velocity.X;
        float vy = Velocity.Y;
        float vz = Velocity.Z;

        if (IsGrounded)
        {
            vx = wishX;
            vz = wishZ;
        }
        else
        {
            float blend = Math.Clamp(Config.AirControl * 10.0f * fixedDeltaTime, 0.0f, 1.0f);
            vx += (wishX - vx) * blend;
            vz += (wishZ - vz) * blend;
        }

        if (_jumpBufferTimer > 0.0f && _coyoteTimer > 0.0f)
        {
            vy = Config.JumpSpeed;
            _jumpBufferTimer = 0.0f;
            _coyoteTimer = 0.0f;
            IsGrounded = false;
        }

        vy -= Config.Gravity * fixedDeltaTime;

        Vector3 pos = Position;
        bool hitWall = false;
        bool hitCeiling = false;
        bool steppedUp = false;

        // Resolve X axis with optional ledge step-up.
        float dx = vx * fixedDeltaTime;
        if (MathF.Abs(dx) > 1e-7f)
        {
            ResolveHorizontalAxis(world, collisionMask, axisIndex: 0, dx, ref pos, ref vx, ref hitWall, ref steppedUp);
        }

        // Resolve Z axis with optional ledge step-up.
        float dz = vz * fixedDeltaTime;
        if (MathF.Abs(dz) > 1e-7f)
        {
            ResolveHorizontalAxis(world, collisionMask, axisIndex: 2, dz, ref pos, ref vz, ref hitWall, ref steppedUp);
        }

        // Resolve vertical Y axis (ground landing and ceiling clamping).
        bool groundedNow = false;
        Vector3 groundNormal = Vector3.UnitY;
        float dy = vy * fixedDeltaTime;
        pos.Y += dy;
        Aabb boxY = Aabb.FromFeetCapsule(pos, Config.Radius, Config.Height);
        int count = world.StaticColliderCount;
        for (int i = 0; i < count; ++i)
        {
            StaticCollider c = world.GetStaticCollider(i);
            if (!c.Enabled || (c.LayerMask & collisionMask) == 0 || !boxY.Intersects(c.Bounds)) continue;
            if (dy <= 0.0f)
            {
                pos.Y = c.Bounds.Max.Y;
                vy = 0.0f;
                groundedNow = true;
                groundNormal = Vector3.UnitY;
            }
            else
            {
                pos.Y = c.Bounds.Min.Y - Config.Height;
                vy = 0.0f;
                hitCeiling = true;
            }
            boxY = Aabb.FromFeetCapsule(pos, Config.Radius, Config.Height);
        }

        // Thin downward ground probe preserves grounded state when standing flush on a surface.
        if (!groundedNow && vy <= 0.0f)
        {
            Aabb probe = new(
                new Vector3(pos.X - Config.Radius + SkinWidth, pos.Y - GroundProbeDepth, pos.Z - Config.Radius + SkinWidth),
                new Vector3(pos.X + Config.Radius - SkinWidth, pos.Y + SkinWidth, pos.Z + Config.Radius - SkinWidth));
            if (world.IntersectsAnyStatic(in probe, collisionMask))
            {
                groundedNow = true;
                groundNormal = Vector3.UnitY;
            }
        }

        Position = pos;
        Velocity = new Vector3(vx, vy, vz);
        IsGrounded = groundedNow;
        GroundNormal = groundNormal;
        return new CharacterMoveResult(Position, Velocity, IsGrounded, GroundNormal, hitWall, hitCeiling, steppedUp);
    }

    private void ResolveHorizontalAxis(
        PhysicsWorld world, uint collisionMask, int axisIndex, float delta,
        ref Vector3 pos, ref float axisVel, ref bool hitWall, ref bool steppedUp)
    {
        Vector3 candidate = pos;
        if (axisIndex == 0) candidate.X += delta;
        else candidate.Z += delta;

        // Shrink vertical bounds slightly by SkinWidth so resting flush on ground does not register as a side wall.
        Aabb box = MakeSideSweepBounds(candidate);
        int count = world.StaticColliderCount;
        for (int i = 0; i < count; ++i)
        {
            StaticCollider c = world.GetStaticCollider(i);
            if (!c.Enabled || (c.LayerMask & collisionMask) == 0 || !box.Intersects(c.Bounds)) continue;

            // Attempt deterministic step-up when grounded and ledge top is within Config.StepHeight.
            float stepRise = c.Bounds.Max.Y - pos.Y;
            if (IsGrounded && stepRise > 0.0f && stepRise <= Config.StepHeight + SkinWidth)
            {
                Vector3 lifted = candidate;
                lifted.Y = c.Bounds.Max.Y;
                Aabb liftedBox = MakeSideSweepBounds(lifted);
                if (!world.IntersectsAnyStatic(in liftedBox, collisionMask))
                {
                    candidate = lifted;
                    steppedUp = true;
                    box = liftedBox;
                    continue;
                }
            }

            if (axisIndex == 0)
            {
                candidate.X = delta > 0.0f
                    ? c.Bounds.Min.X - Config.Radius - SkinWidth
                    : c.Bounds.Max.X + Config.Radius + SkinWidth;
            }
            else
            {
                candidate.Z = delta > 0.0f
                    ? c.Bounds.Min.Z - Config.Radius - SkinWidth
                    : c.Bounds.Max.Z + Config.Radius + SkinWidth;
            }
            axisVel = 0.0f;
            hitWall = true;
            box = MakeSideSweepBounds(candidate);
        }

        pos = candidate;
    }

    private Aabb MakeSideSweepBounds(Vector3 feetPos) =>
        new(new Vector3(feetPos.X - Config.Radius, feetPos.Y + SkinWidth, feetPos.Z - Config.Radius),
            new Vector3(feetPos.X + Config.Radius, feetPos.Y + Config.Height - SkinWidth, feetPos.Z + Config.Radius));
}
