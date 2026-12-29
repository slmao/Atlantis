using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace RuinsAdventurePhysics3D.GameLogic;

public readonly record struct RuinsP3TickSnapshot(
    ulong Tick,
    Vector3 HeroPosition,
    Vector3 HeroVelocity,
    Vector3 ActualDisplacement,
    Physics3DCharacterGroundState GroundState,
    Physics3DCharacterStateFlags Flags,
    Vector3 CratePosition,
    Vector3 PlatformPosition,
    int CrystalsCollected,
    bool CheckpointActivated,
    int RespawnCount,
    bool StageCleared,
    int AnimStateIndex);

// Standalone P3 Jolt CharacterVirtual migration sample exercising slopes, stairs, kinematic moving platform,
// dynamic crate pushing, collect-once crystals, checkpoint/hazard respawn, inner-proxy raycast,
// Root Motion wall-stop, and CharacterAnimationBridge locomotion feedback (Spec 0354 R4).
public sealed class RuinsAdventurePhysics3DModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
{
    public static readonly AssetGuid SceneGuid = AssetGuid.Parse("35400000-0000-4000-8000-000000000001");
    public static readonly EntityGuid PlayerEntity = EntityGuid.Parse("35400000-0000-4000-8000-000000000101");
    public static readonly EntityGuid CrateEntity = EntityGuid.Parse("35400000-0000-4000-8000-000000000111");
    public static readonly EntityGuid MovingPlatformEntity = EntityGuid.Parse("35400000-0000-4000-8000-000000000115");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("35400000-0000-4000-8000-000000000120");

    public const uint TagPlayer = 100u;
    public const uint TagCrystal1 = 201u;
    public const uint TagCrystal2 = 202u;
    public const uint TagCrystal3 = 203u;
    public const uint TagCrate = 301u;
    public const uint TagCheckpoint = 401u;
    public const uint TagHazardPit = 501u;
    public const uint TagMovingPlatform = 601u;
    public const uint TagExitPortal = 701u;

    private static readonly Vector3 InitialSpawn = new(-8.0f, 0.05f, 0.0f);
    private static readonly Vector3 CheckpointSpawn = new(7.4f, 2.05f, 0.0f);
    private const float PlatformCenterX = 11.9f;
    private const float PlatformAmplitudeX = 2.2f;
    private const float PlatformPeriodSeconds = 4.0f;
    private const float PlatformY = 1.75f;

    private readonly bool _enableDebugDraw;
    private readonly bool _measureZeroAlloc;
    private readonly List<RuinsP3TickSnapshot>? _recordedSnapshots;

    private Physics3DCharacterHandle _heroHandle;
    private Physics3DBodyHandle _crateHandle;
    private Physics3DBodyHandle _platformHandle;
    private CharacterController3D _heroConfig = CharacterController3D.Create();

    private AnimatorHost? _animator;
    private CharacterLocomotionParamIds _animParams;
    private int _animIdleId;
    private int _animRunId;
    private int _animAirId;

    private Vector3 _activeCheckpoint = InitialSpawn;
    private uint _crystalMask;
    private bool _checkpointActivated;
    private bool _pendingHazardRespawn;
    private bool _stageCleared;
    private int _respawnCount;
    private int _triggerEnterCount;
    private int _heroRaycastHits;
    private bool _climbedRamp;
    private bool _climbedStairs;
    private bool _sawSteppedUp;
    private bool _rodeMovingPlatform;
    private bool _sawWallStopIdle;
    private bool _sawRootMotionTick;
    private float _crateMaxX = 5.2f;
    private Vector3 _lastPlatformPos = new(PlatformCenterX + PlatformAmplitudeX, PlatformY, 0.0f);
    private ulong _tickCount;
    private long _allocStartBytes;
    private long _steadyAllocBytes;

    public RuinsAdventurePhysics3DModule(
        bool recordSnapshots = false,
        bool enableDebugDraw = false,
        bool measureZeroAlloc = false)
    {
        _enableDebugDraw = enableDebugDraw;
        _measureZeroAlloc = measureZeroAlloc;
        if (recordSnapshots) _recordedSnapshots = new List<RuinsP3TickSnapshot>(700);
    }

    public IReadOnlyList<RuinsP3TickSnapshot>? RecordedSnapshots => _recordedSnapshots;
    public ulong TickCount => _tickCount;
    public int CrystalsCollected => PopCount(_crystalMask);
    public bool CheckpointActivated => _checkpointActivated;
    public int RespawnCount => _respawnCount;
    public bool StageCleared => _stageCleared;
    public int TriggerEnterCount => _triggerEnterCount;
    public int HeroRaycastHits => _heroRaycastHits;
    public bool ClimbedRamp => _climbedRamp;
    public bool ClimbedStairs => _climbedStairs;
    public bool SawSteppedUp => _sawSteppedUp;
    public bool RodeMovingPlatform => _rodeMovingPlatform;
    public bool SawWallStopIdle => _sawWallStopIdle;
    public bool SawRootMotionTick => _sawRootMotionTick;
    public float CrateMaxX => _crateMaxX;
    public long SteadyAllocBytes => _steadyAllocBytes;

    public static InputActionMap CreateDefaultInputActions() => new InputActionMap()
        .BindAction("MoveRight", KeyCode.D, KeyCode.RightArrow)
        .BindAction("MoveLeft", KeyCode.A, KeyCode.LeftArrow)
        .BindAction("MoveForward", KeyCode.W, KeyCode.UpArrow)
        .BindAction("MoveBack", KeyCode.S, KeyCode.DownArrow)
        .BindAction("Jump", KeyCode.Space)
        .BindAction("RootMotionDash", KeyCode.E)
        .BindAction("Reset", KeyCode.R);

    public Physics3DWorldConfig GetPhysics3DConfig() => new()
    {
        Gravity = new Vector3(0.0f, -9.81f, 0.0f),
        MaxBodies = 128u,
        MaxBodyPairs = 1024u,
        MaxContactConstraints = 1024u,
        TempAllocatorBytes = 2u * 1024u * 1024u,
    };

    public void OnStart(IGameContext context)
    {
        context.Physics3D.DebugDrawEnabled = _enableDebugDraw;
        context.Physics3D.DebugDrawFlags = Physics3DDebugDrawFlags.All;

        Physics3DSceneSyncResult sync = context.Physics3D.SyncFromScene(context.World, context.Components);
        if (!sync.IsOk)
        {
            string first = sync.Diagnostics.Count > 0 ? $"{sync.Diagnostics[0].Code}: {sync.Diagnostics[0].Message}" : "unknown error";
            throw new InvalidOperationException($"RuinsAdventurePhysics3D SyncFromScene failed: {first}");
        }
        if (!sync.EntityCharacters.TryGetValue(PlayerEntity, out _heroHandle))
            throw new InvalidOperationException("RuinsAdventurePhysics3D missing CharacterController3D on PlayerEntity.");
        if (!sync.EntityBodies.TryGetValue(CrateEntity, out _crateHandle))
            throw new InvalidOperationException("RuinsAdventurePhysics3D missing Rigidbody3D on CrateEntity.");
        if (!sync.EntityBodies.TryGetValue(MovingPlatformEntity, out _platformHandle))
            throw new InvalidOperationException("RuinsAdventurePhysics3D missing Kinematic body on MovingPlatformEntity.");

        if (context.Components.TryGet(PlayerEntity, out CharacterController3D cfg))
            _heroConfig = cfg;

        // Build deterministic 3-state locomotion AnimatorHost driven by collision-resolved CharacterAnimationBridge feedback.
        var gb = new AnimationGraphBuilder();
        AnimationParamId pSpeed = gb.AddFloat("PlanarSpeed", 0.0f);
        AnimationParamId pGrounded = gb.AddBool("IsGrounded", true);
        AnimationParamId pHitWall = gb.AddBool("HitWall", false);
        AnimationParamId pSteppedUp = gb.AddBool("SteppedUp", false);
        AnimationStateId sIdle = gb.AddState("Idle", "idle", loop: true, isDefault: true);
        AnimationStateId sRun = gb.AddState("Run", "run", loop: true);
        AnimationStateId sAir = gb.AddState("Air", "air", loop: true);
        gb.AddTransition(sIdle, sRun, 0.0f, false, 1.0f, 0, false, AnimationCondition.IsTrue(pGrounded), AnimationCondition.Greater(pSpeed, 0.35f));
        gb.AddTransition(sRun, sIdle, 0.0f, false, 1.0f, 0, false, AnimationCondition.IsTrue(pGrounded), AnimationCondition.LessOrEqual(pSpeed, 0.35f));
        gb.AddTransition(sIdle, sAir, 0.0f, false, 1.0f, 1, false, AnimationCondition.IsFalse(pGrounded));
        gb.AddTransition(sRun, sAir, 0.0f, false, 1.0f, 1, false, AnimationCondition.IsFalse(pGrounded));
        gb.AddTransition(sAir, sRun, 0.0f, false, 1.0f, 1, false, AnimationCondition.IsTrue(pGrounded), AnimationCondition.Greater(pSpeed, 0.35f));
        gb.AddTransition(sAir, sIdle, 0.0f, false, 1.0f, 0, false, AnimationCondition.IsTrue(pGrounded), AnimationCondition.LessOrEqual(pSpeed, 0.35f));

        _animIdleId = sIdle.Index;
        _animRunId = sRun.Index;
        _animAirId = sAir.Index;
        _animParams = new CharacterLocomotionParamIds(pSpeed, null, pGrounded, pHitWall, pSteppedUp);
        _animator = new AnimatorHost();
        _animator.Attach(PlayerEntity, gb.Build());
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_measureZeroAlloc && _tickCount == 60UL)
        {
            _allocStartBytes = GC.GetAllocatedBytesForCurrentThread();
        }

        // Advance kinematic moving platform smoothly across the hazard pit (Stage 1 MoveKinematic -> Stage 2 CharacterVirtual).
        float nextTime = (float)(_tickCount + 1UL) * fixedDeltaTime;
        float platX = PlatformCenterX + PlatformAmplitudeX * MathF.Cos((2.0f * MathF.PI / PlatformPeriodSeconds) * nextTime);
        _lastPlatformPos = new Vector3(platX, PlatformY, 0.0f);
        context.Physics3D.MoveKinematic(_platformHandle, _lastPlatformPos, Quaternion.Identity);

        if (context.Actions.WasActionJustPressed("Reset"))
        {
            context.Physics3D.TeleportCharacter(_heroHandle, _activeCheckpoint, Quaternion.Identity, clearVelocity: true, resetTimers: true);
        }

        float moveX = 0.0f;
        float moveZ = 0.0f;
        if (context.Actions.IsActionPressed("MoveRight")) moveX += 1.0f;
        if (context.Actions.IsActionPressed("MoveLeft")) moveX -= 1.0f;
        if (context.Actions.IsActionPressed("MoveBack")) moveZ += 1.0f;
        if (context.Actions.IsActionPressed("MoveForward")) moveZ -= 1.0f;
        var wishDir = new Vector3(moveX, 0.0f, moveZ);
        if (wishDir.LengthSquared() > 1e-6f) wishDir = Vector3.Normalize(wishDir);

        bool jumpPressed = context.Actions.WasActionJustPressed("Jump");
        bool jumpHeld = context.Actions.IsActionPressed("Jump");
        bool useRootMotion = context.Actions.IsActionPressed("RootMotionDash");
        CharacterRootMotionDelta? rm = null;
        if (useRootMotion)
        {
            _sawRootMotionTick = true;
            rm = new CharacterRootMotionDelta(new Vector3(5.0f * fixedDeltaTime, 0.0f, 0.0f), IncludeVertical: false);
        }

        Quaternion? facing = null;
        if (useRootMotion)
        {
            facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        }
        else if (wishDir.LengthSquared() > 1e-6f)
        {
            facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(wishDir.X, wishDir.Z));
        }

        Character3DMoveInput input = Character3DMoveInput.FromComponent(
            in _heroConfig,
            wishDir * _heroConfig.MoveSpeed,
            jumpPressed,
            jumpHeld,
            facing,
            rm);
        context.Physics3D.SetCharacterInput(_heroHandle, in input);
    }

    public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
    {
        _tickCount++;
        ReadOnlySpan<PhysicsTriggerEvent> triggers = context.Events.Read<PhysicsTriggerEvent>();
        for (int i = 0; i < triggers.Length; ++i) OnPhysicsTrigger(in triggers[i]);

        if (!context.Physics3D.TryGetCharacterState(_heroHandle, out Physics3DCharacterState hero)) return;

        // Collision-resolved locomotion feedback -> AnimatorHost (wall push clamps PlanarSpeed -> Idle, zero moonwalk!).
        CharacterLocomotionFeedback feedback = CharacterAnimationBridge.ComputeLocomotionFeedback(in hero, fixedDeltaTime);
        int animStateIdx = _animIdleId;
        if (_animator is not null)
        {
            CharacterAnimationBridge.ApplyLocomotionFeedback(_animator, PlayerEntity, in feedback, in _animParams);
            _animator.Step(context, fixedDeltaTime);
            if (_animator.TryGetState(PlayerEntity, out AnimatorSnapshot animSnap))
            {
                animStateIdx = animSnap.StateIndex;
                if (hero.HitWall && feedback.PlanarSpeed < 0.25f && animStateIdx == _animIdleId)
                    _sawWallStopIdle = true;
            }
        }

        if (hero.IsGrounded && hero.Position.X > -0.8f && hero.Position.Y >= 1.40f) _climbedRamp = true;
        if (hero.SteppedUp) _sawSteppedUp = true;
        if (hero.IsGrounded && hero.Position.X > 3.7f && hero.Position.Y >= 1.92f) _climbedStairs = true;
        if (hero.IsGrounded && hero.GroundEntity.Guid == MovingPlatformEntity && MathF.Abs(hero.GroundVelocity.X) > 0.3f)
            _rodeMovingPlatform = true;

        Vector3 cratePos = new(5.2f, 2.48f, 0.0f);
        if (context.Physics3D.TryGetBodyState(_crateHandle, out Physics3DBodyState crateState))
        {
            cratePos = crateState.Position;
            if (cratePos.X > _crateMaxX) _crateMaxX = cratePos.X;
        }

        // Periodic spatial Raycast confirming character inner rigid-body proxy is discoverable by P1 queries.
        if ((_tickCount % 30UL) == 15UL)
        {
            var ray = Physics3DQueryDesc.Raycast(
                new Vector3(hero.Position.X, hero.Position.Y + 0.9f, -4.0f),
                Vector3.UnitZ,
                10.0f,
                PhysicsLayers.Player,
                closestOnly: true);
            if (context.Physics3D.TryRaycastClosest(in ray, out Physics3DQueryHit hit) &&
                hit.Entity.Guid == PlayerEntity && hit.TagId == TagPlayer && hit.Body == hero.InnerBody)
            {
                _heroRaycastHits++;
            }
        }

        // Hazard pit respawn via immediate TeleportCharacter (clears velocity & stale ground contacts).
        if (_pendingHazardRespawn || hero.Position.Y < -2.0f)
        {
            _pendingHazardRespawn = false;
            _respawnCount++;
            context.Physics3D.TeleportCharacter(_heroHandle, _activeCheckpoint, Quaternion.Identity, clearVelocity: true, resetTimers: true);
            context.Physics3D.TryGetCharacterState(_heroHandle, out hero);
        }

        // Smooth follow camera.
        context.World.SetTransform(CameraEntity, new TransformData(
            new Vector3(hero.Position.X + 1.5f, hero.Position.Y + 4.5f, 12.5f),
            new Vector3(-0.28f, 0.0f, 0.0f),
            Vector3.One));

        if (_recordedSnapshots is not null)
        {
            _recordedSnapshots.Add(new RuinsP3TickSnapshot(
                _tickCount,
                hero.Position,
                hero.LinearVelocity,
                hero.ActualDisplacement,
                hero.GroundState,
                hero.Flags,
                cratePos,
                _lastPlatformPos,
                CrystalsCollected,
                _checkpointActivated,
                _respawnCount,
                _stageCleared,
                animStateIdx));
        }

        if (_measureZeroAlloc && _tickCount == 180UL)
        {
            _steadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocStartBytes;
        }
    }

    public void OnShutdown(IGameContext context) { }

    private void OnPhysicsTrigger(in PhysicsTriggerEvent ev)
    {
        if (ev.Phase != Physics3DEventPhase.Enter) return;
        bool involvesPlayer = ev.VisitorEntity.Guid == PlayerEntity || ev.TriggerEntity.Guid == PlayerEntity;
        if (!involvesPlayer) return;

        uint tag = ev.TriggerEntity.Guid == PlayerEntity ? ev.VisitorTagId : ev.TriggerTagId;
        _triggerEnterCount++;
        switch (tag)
        {
            case TagCrystal1:
                _crystalMask |= 1u << 0;
                break;
            case TagCrystal2:
                _crystalMask |= 1u << 1;
                break;
            case TagCrystal3:
                _crystalMask |= 1u << 2;
                break;
            case TagCheckpoint:
                _checkpointActivated = true;
                _activeCheckpoint = CheckpointSpawn;
                break;
            case TagHazardPit:
                _pendingHazardRespawn = true;
                break;
            case TagExitPortal:
                if (_crystalMask == 0x7u) _stageCleared = true;
                break;
        }
    }

    private static int PopCount(uint mask)
    {
        int c = 0;
        while (mask != 0u) { c += (int)(mask & 1u); mask >>= 1; }
        return c;
    }
}
