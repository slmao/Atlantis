using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace PhysicsJointsPlayground.GameLogic;

public readonly record struct JointsP4ATickSnapshot(
    ulong Tick,
    Vector3 HeroPosition,
    float DoorAngle,
    Vector3 CratePosition,
    bool LatchBroken,
    Vector3 PendulumPosition,
    float PendulumDistance,
    Vector3 GatePosition,
    int BrokenEventCount);

// Standalone P4-A Joints & Constraints showcase exercising world-anchored HingeJoint3D door (pushed by
// CharacterController3D + motor-closed), breakable FixedJoint3D crate latch emitting PhysicsJointBrokenEvent,
// damped DistanceJoint3D spring pendulum, and runtime SixDOF motorized sliding gate (Spec 0356 R4).
public sealed class PhysicsJointsPlaygroundModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
{
    public static readonly AssetGuid SceneGuid = AssetGuid.Parse("35600000-0000-4000-8000-000000000001");
    public static readonly EntityGuid HeroEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000101");
    public static readonly EntityGuid HingedDoorEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000104");
    public static readonly EntityGuid BreakableCrateEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000105");
    public static readonly EntityGuid SpringPendulumEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000107");
    public static readonly EntityGuid SlidingGateAnchorEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000108");
    public static readonly EntityGuid SlidingGateEntity = EntityGuid.Parse("35600000-0000-4000-8000-000000000109");

    public const uint TagHingedDoor = 401u;
    public const uint TagBreakableLatch = 402u;
    public const uint TagSpringPendulum = 403u;
    public const uint TagSlidingGate = 404u;

    private readonly bool _enableDebugDraw;
    private readonly bool _measureZeroAlloc;
    private readonly List<JointsP4ATickSnapshot>? _recordedSnapshots;

    private Physics3DCharacterHandle _heroHandle;
    private Physics3DBodyHandle _crateHandle;
    private Physics3DBodyHandle _pendulumHandle;
    private Physics3DBodyHandle _gateAnchorHandle;
    private Physics3DBodyHandle _gateHandle;

    private Physics3DJointHandle _doorJointHandle;
    private Physics3DJointHandle _latchJointHandle;
    private Physics3DJointHandle _springJointHandle;
    private Physics3DJointHandle _gateJointHandle;

    private CharacterController3D _heroConfig = CharacterController3D.Create();
    private ulong _tickCount;
    private float _maxAbsDoorAngle;
    private float _finalDoorAngle;
    private bool _sawDoorCloseMotor;
    private int _brokenEventCount;
    private uint _lastBrokenTagId;
    private float _crateMinY = 100.0f;
    private float _cratePreBreakMinY = 100.0f;
    private float _pendulumMinY = 100.0f;
    private float _pendulumMaxY = -100.0f;
    private float _gateMaxX;
    private float _gateMaxLateralDrift;
    private long _allocStartBytes;
    private long _steadyAllocBytes;

    public PhysicsJointsPlaygroundModule(
        bool recordSnapshots = false,
        bool enableDebugDraw = false,
        bool measureZeroAlloc = false)
    {
        _enableDebugDraw = enableDebugDraw;
        _measureZeroAlloc = measureZeroAlloc;
        if (recordSnapshots) _recordedSnapshots = new List<JointsP4ATickSnapshot>(320);
    }

    public IReadOnlyList<JointsP4ATickSnapshot>? RecordedSnapshots => _recordedSnapshots;
    public ulong TickCount => _tickCount;
    public float MaxAbsDoorAngle => _maxAbsDoorAngle;
    public float FinalDoorAngle => _finalDoorAngle;
    public bool SawDoorCloseMotor => _sawDoorCloseMotor;
    public int BrokenEventCount => _brokenEventCount;
    public uint LastBrokenTagId => _lastBrokenTagId;
    public float CratePreBreakMinY => _cratePreBreakMinY;
    public float CrateMinY => _crateMinY;
    public float PendulumMinY => _pendulumMinY;
    public float PendulumMaxY => _pendulumMaxY;
    public float GateMaxX => _gateMaxX;
    public float GateMaxLateralDrift => _gateMaxLateralDrift;
    public long SteadyAllocBytes => _steadyAllocBytes;

    public static InputActionMap CreateDefaultInputActions() => new InputActionMap()
        .BindAction("MoveRight", KeyCode.D, KeyCode.RightArrow)
        .BindAction("MoveLeft", KeyCode.A, KeyCode.LeftArrow)
        .BindAction("MoveForward", KeyCode.W, KeyCode.UpArrow)
        .BindAction("MoveBack", KeyCode.S, KeyCode.DownArrow)
        .BindAction("SnapLatch", KeyCode.E)
        .BindAction("CloseDoor", KeyCode.F)
        .BindAction("SlideGate", KeyCode.G);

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
            throw new InvalidOperationException($"PhysicsJointsPlayground SyncFromScene failed: {first}");
        }
        if (!sync.EntityCharacters.TryGetValue(HeroEntity, out _heroHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing Hero CharacterController3D.");
        if (!sync.EntityBodies.TryGetValue(BreakableCrateEntity, out _crateHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing BreakableCrate body.");
        if (!sync.EntityBodies.TryGetValue(SpringPendulumEntity, out _pendulumHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing SpringPendulum body.");
        if (!sync.EntityBodies.TryGetValue(SlidingGateAnchorEntity, out _gateAnchorHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing SlidingGateAnchor body.");
        if (!sync.EntityBodies.TryGetValue(SlidingGateEntity, out _gateHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing SlidingGate body.");

        if (!sync.EntityJoints.TryGetValue(HingedDoorEntity, out _doorJointHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing HingedDoor HingeJoint3D.");
        if (!sync.EntityJoints.TryGetValue(BreakableCrateEntity, out _latchJointHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing BreakableCrate FixedJoint3D.");
        if (!sync.EntityJoints.TryGetValue(SpringPendulumEntity, out _springJointHandle))
            throw new InvalidOperationException("PhysicsJointsPlayground missing SpringPendulum DistanceJoint3D.");

        if (context.Components.TryGet(HeroEntity, out CharacterController3D cfg))
            _heroConfig = cfg;

        // Runtime SixDOF motorized linear slider gate (X limited [-0.5, +2.5], Y/Z/RotX/RotY/RotZ fixed).
        var gateDesc = Joint3DCreateDesc.CreateSixDof(
            _gateAnchorHandle,
            _gateHandle,
            anchorA: new Vector3(3.5f, 1.0f, 2.5f),
            anchorB: new Vector3(3.5f, 1.0f, 2.5f),
            limitsMinTranslation: new Vector3(-0.5f, 0.0f, 0.0f),
            limitsMaxTranslation: new Vector3(2.5f, 0.0f, 0.0f),
            limitsMinRotation: Vector3.Zero,
            limitsMaxRotation: Vector3.Zero,
            axisA: Vector3.UnitX,
            normalA: Vector3.UnitY,
            axisB: Vector3.UnitX,
            normalB: Vector3.UnitY,
            space: Physics3DJointSpace.WorldSpace,
            motorFrequency: 6.0f,
            motorDamping: 1.0f,
            motorMaxForce: 250.0f,
            tagId: TagSlidingGate);
        _gateJointHandle = context.Physics3D.CreateJoint(in gateDesc);
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_measureZeroAlloc && _tickCount == 60UL)
        {
            _allocStartBytes = GC.GetAllocatedBytesForCurrentThread();
        }

        float moveX = 0.0f;
        float moveZ = 0.0f;
        if (context.Actions.IsActionPressed("MoveRight")) moveX += 1.0f;
        if (context.Actions.IsActionPressed("MoveLeft")) moveX -= 1.0f;
        if (context.Actions.IsActionPressed("MoveBack")) moveZ += 1.0f;
        if (context.Actions.IsActionPressed("MoveForward")) moveZ -= 1.0f;
        var wishDir = new Vector3(moveX, 0.0f, moveZ);
        if (wishDir.LengthSquared() > 1e-6f) wishDir = Vector3.Normalize(wishDir);

        Quaternion? facing = wishDir.LengthSquared() > 1e-6f
            ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(wishDir.X, wishDir.Z))
            : null;
        Character3DMoveInput move = Character3DMoveInput.FromComponent(
            in _heroConfig, wishDir * _heroConfig.MoveSpeed, false, false, facing);
        context.Physics3D.SetCharacterInput(_heroHandle, in move);

        if (context.Actions.WasActionJustPressed("SnapLatch"))
        {
            context.Physics3D.AddImpulse(_crateHandle, new Vector3(0.0f, -140.0f, 0.0f));
        }
        if (context.Actions.WasActionJustPressed("SlideGate"))
        {
            var gateCtrl = Joint3DControl.SetSixDofMotors(
                motorTX: Physics3DMotorMode.Velocity,
                targetLinearVelocity: new Vector3(2.2f, 0.0f, 0.0f),
                maxTorqueOrForce: 250.0f);
            context.Physics3D.SetJointControl(_gateJointHandle, in gateCtrl);
        }
        if (context.Actions.WasActionJustPressed("CloseDoor"))
        {
            _sawDoorCloseMotor = true;
            var closeCtrl = Joint3DControl.SetHingePositionMotor(0.0f, maxTorque: 120.0f);
            context.Physics3D.SetJointControl(_doorJointHandle, in closeCtrl);
        }
    }

    public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
    {
        _tickCount++;

        ReadOnlySpan<PhysicsJointBrokenEvent> broken = context.Events.Read<PhysicsJointBrokenEvent>();
        for (int i = 0; i < broken.Length; ++i)
        {
            _brokenEventCount++;
            _lastBrokenTagId = broken[i].TagId;
        }

        Vector3 heroPos = context.Physics3D.TryGetCharacterState(_heroHandle, out Physics3DCharacterState hs) ? hs.Position : Vector3.Zero;
        float doorAngle = context.Physics3D.TryGetJointState(_doorJointHandle, out Physics3DJointState ds) ? ds.CurrentAngle : 0.0f;
        bool latchBroken = context.Physics3D.TryGetJointState(_latchJointHandle, out Physics3DJointState ls) && ls.IsBroken;
        float springDist = context.Physics3D.TryGetJointState(_springJointHandle, out Physics3DJointState ss) ? ss.CurrentDistance : 0.0f;
        Vector3 cratePos = context.Physics3D.TryGetBodyState(_crateHandle, out Physics3DBodyState cs) ? cs.Position : Vector3.Zero;
        Vector3 pendPos = context.Physics3D.TryGetBodyState(_pendulumHandle, out Physics3DBodyState ps) ? ps.Position : Vector3.Zero;
        Vector3 gatePos = context.Physics3D.TryGetBodyState(_gateHandle, out Physics3DBodyState gs) ? gs.Position : Vector3.Zero;

        float absAngle = MathF.Abs(doorAngle);
        if (absAngle > _maxAbsDoorAngle) _maxAbsDoorAngle = absAngle;
        _finalDoorAngle = doorAngle;

        if (!latchBroken && cratePos.Y < _cratePreBreakMinY) _cratePreBreakMinY = cratePos.Y;
        if (cratePos.Y < _crateMinY) _crateMinY = cratePos.Y;
        if (pendPos.Y < _pendulumMinY) _pendulumMinY = pendPos.Y;
        if (pendPos.Y > _pendulumMaxY) _pendulumMaxY = pendPos.Y;
        if (gatePos.X > _gateMaxX) _gateMaxX = gatePos.X;
        float lateral = MathF.Max(MathF.Abs(gatePos.Y - 1.0f), MathF.Abs(gatePos.Z - 2.5f));
        if (lateral > _gateMaxLateralDrift) _gateMaxLateralDrift = lateral;

        if (_measureZeroAlloc && _tickCount == 240UL)
        {
            _steadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocStartBytes;
        }

        _recordedSnapshots?.Add(new JointsP4ATickSnapshot(
            _tickCount, heroPos, doorAngle, cratePos, latchBroken, pendPos, springDist, gatePos, _brokenEventCount));
    }

    public void OnUpdate(IGameContext context, float deltaTime) { }
    public void OnShutdown(IGameContext context) { }
}
