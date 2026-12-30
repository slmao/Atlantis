using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace TimedRacingPhysics3D.GameLogic;

public readonly record struct RacingP4BTickSnapshot(
    ulong Tick,
    Vector3 ChassisPosition,
    float ForwardSpeed,
    uint GroundedWheels,
    int CurrentGear,
    float FrontLeftSteerRadians,
    float FrontLeftRotationRadians,
    int GatesCleared,
    bool RagdollCollapsed,
    Vector3 RagdollPelvisPosition);

// Standalone P4-B Wheeled Vehicle & Humanoid Ragdoll timed-circuit showcase (Spec 0359 R4).
public sealed class TimedRacingPhysics3DModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
{
    public static readonly AssetGuid SceneGuid = AssetGuid.Parse("35900000-0000-4000-8000-000000000001");
    public static readonly EntityGuid ChassisEntity = EntityGuid.Parse("35900000-0000-4000-8000-000000000102");
    public static readonly EntityGuid WheelFLEntity = EntityGuid.Parse("35900000-0000-4000-8000-000000000103");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("35900000-0000-4000-8000-000000000122");

    public static readonly EntityGuid[] RagdollLimbEntities =
    {
        EntityGuid.Parse("35900000-0000-4000-8000-000000000112"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000113"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000114"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000115"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000116"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000117"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000118"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000119"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000120"),
        EntityGuid.Parse("35900000-0000-4000-8000-000000000121"),
    };

    public const uint TagRoad = 500u;
    public const uint TagChassis = 501u;
    public const uint TagGate1 = 511u;
    public const uint TagGate2 = 512u;
    public const uint TagBoostGate3 = 513u;
    public const uint TagFinishGate4 = 514u;
    public const uint TagRagdoll = 520u;

    private readonly bool _enableDebugDraw;
    private readonly bool _measureZeroAlloc;
    private readonly List<RacingP4BTickSnapshot>? _recordedSnapshots;
    private readonly Physics3DVehicleWheelState[] _wheelScratch = new Physics3DVehicleWheelState[4];
    private readonly Physics3DRagdollPartState[] _ragdollScratch = new Physics3DRagdollPartState[Ragdoll3DPresets.HumanoidPartCount];

    private Physics3DBodyHandle _chassisBodyHandle;
    private Physics3DVehicleHandle _vehicleHandle;
    private Physics3DRagdollHandle _ragdollHandle;

    private ulong _tickCount;
    private uint _gatesBitmask;
    private int _gatesCleared;
    private bool _lapFinished;
    private ulong _finishTick;
    private bool _ragdollCollapsed;
    private bool _ragdollRaycastHit;
    private float _maxForwardSpeed;
    private float _maxAbsSteerRadians;
    private float _maxWheelRotationRadians;
    private float _ragdollPelvisMinY = 100.0f;
    private float _maxAbsRollPitchCos = 1.0f;
    private long _allocStartBytes;
    private long _steadyAllocBytes;

    public TimedRacingPhysics3DModule(
        bool recordSnapshots = false,
        bool enableDebugDraw = false,
        bool measureZeroAlloc = false)
    {
        _enableDebugDraw = enableDebugDraw;
        _measureZeroAlloc = measureZeroAlloc;
        if (recordSnapshots) _recordedSnapshots = new List<RacingP4BTickSnapshot>(360);
    }

    public IReadOnlyList<RacingP4BTickSnapshot>? RecordedSnapshots => _recordedSnapshots;
    public ulong TickCount => _tickCount;
    public int GatesCleared => _gatesCleared;
    public bool LapFinished => _lapFinished;
    public ulong FinishTick => _finishTick;
    public bool RagdollCollapsed => _ragdollCollapsed;
    public bool RagdollRaycastHit => _ragdollRaycastHit;
    public float MaxForwardSpeed => _maxForwardSpeed;
    public float MaxAbsSteerRadians => _maxAbsSteerRadians;
    public float MaxWheelRotationRadians => _maxWheelRotationRadians;
    public float RagdollPelvisMinY => _ragdollPelvisMinY;
    public float MinChassisUpY => _maxAbsRollPitchCos;
    public long SteadyAllocBytes => _steadyAllocBytes;

    public static InputActionMap CreateDefaultInputActions() => new InputActionMap()
        .BindAction("Throttle", KeyCode.W, KeyCode.UpArrow)
        .BindAction("Brake", KeyCode.S, KeyCode.DownArrow)
        .BindAction("SteerLeft", KeyCode.A, KeyCode.LeftArrow)
        .BindAction("SteerRight", KeyCode.D, KeyCode.RightArrow)
        .BindAction("HandBrake", KeyCode.Space)
        .BindAction("CollapseRagdoll", KeyCode.R);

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
            throw new InvalidOperationException($"TimedRacingPhysics3D SyncFromScene failed: {first}");
        }
        if (!sync.EntityBodies.TryGetValue(ChassisEntity, out _chassisBodyHandle))
            throw new InvalidOperationException("TimedRacingPhysics3D missing Chassis dynamic body.");
        if (!sync.EntityVehicles.TryGetValue(ChassisEntity, out _vehicleHandle))
            throw new InvalidOperationException("TimedRacingPhysics3D missing VehicleChassis3D constraint.");

        // Spawn roadside 10-limb humanoid ragdoll in Powered standing mode synced to scene entities.
        Span<EntityRef> limbRefs = stackalloc EntityRef[Ragdoll3DPresets.HumanoidPartCount];
        for (int i = 0; i < Ragdoll3DPresets.HumanoidPartCount; ++i)
        {
            limbRefs[i] = context.World.Exists(RagdollLimbEntities[i])
                ? context.World.GetRef(RagdollLimbEntities[i])
                : default;
        }
        Ragdoll3DCreateDesc ragdollDesc = Ragdoll3DPresets.CreateHumanoid(
            rootPosition: new Vector3(10.5f, 1.25f, 60.0f),
            limbEntities: limbRefs,
            initialMode: Physics3DRagdollMode.Powered,
            layerBits: 8u,
            collisionMask: PhysicsLayers.All,
            tagId: TagRagdoll,
            syncTransformsToWorld: true);
        _ragdollHandle = context.Physics3D.CreateRagdoll(in ragdollDesc);
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_measureZeroAlloc && _tickCount == 60UL)
        {
            _allocStartBytes = GC.GetAllocatedBytesForCurrentThread();
        }

        float throttle = context.Actions.IsActionPressed("Throttle") ? 1.0f : 0.0f;
        float brake = context.Actions.IsActionPressed("Brake") ? 1.0f : 0.0f;
        float steer = 0.0f;
        if (context.Actions.IsActionPressed("SteerRight")) steer += 0.65f;
        if (context.Actions.IsActionPressed("SteerLeft")) steer -= 0.65f;
        float handBrake = context.Actions.IsActionPressed("HandBrake") ? 1.0f : 0.0f;

        Vehicle3DControl ctrl = Vehicle3DControl.Driver(throttle, steer, brake, handBrake, wakeBody: true);
        context.Physics3D.SetVehicleControl(_vehicleHandle, in ctrl);

        if (!_ragdollCollapsed && context.Actions.WasActionJustPressed("CollapseRagdoll"))
        {
            TriggerRagdollCollapse(context);
        }

        _tickCount++;
    }

    public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
    {
        // Process circuit checkpoint / boost pad / finish trigger events (zero-alloc span iteration).
        ReadOnlySpan<PhysicsTriggerEvent> triggers = context.Physics3D.LastTriggerEvents;
        for (int i = 0; i < triggers.Length; ++i)
        {
            ref readonly PhysicsTriggerEvent ev = ref triggers[i];
            if (ev.Phase != Physics3DEventPhase.Enter || ev.VisitorTagId != TagChassis) continue;
            uint bit = ev.TriggerTagId switch
            {
                TagGate1 => 1u << 0,
                TagGate2 => 1u << 1,
                TagBoostGate3 => 1u << 2,
                TagFinishGate4 => 1u << 3,
                _ => 0u,
            };
            if (bit == 0u || (_gatesBitmask & bit) != 0u) continue;
            _gatesBitmask |= bit;
            _gatesCleared++;
            if (ev.TriggerTagId == TagBoostGate3)
            {
                context.Physics3D.AddImpulse(_chassisBodyHandle, new Vector3(0.0f, 0.0f, 4500.0f));
                if (!_ragdollCollapsed) TriggerRagdollCollapse(context);
            }
            else if (ev.TriggerTagId == TagFinishGate4 && _gatesCleared >= 4)
            {
                _lapFinished = true;
                _finishTick = _tickCount;
            }
        }

        // Read vehicle & wheel telemetry and update chase camera smoothly.
        context.Physics3D.TryGetVehicleState(_vehicleHandle, out Physics3DVehicleState vehState);
        int wheelCount = context.Physics3D.ReadVehicleWheelStates(_vehicleHandle, _wheelScratch, out _);
        float flSteer = wheelCount > 0 ? _wheelScratch[0].SteerAngleRadians : 0.0f;
        float flRot = wheelCount > 0 ? _wheelScratch[0].RotationAngleRadians : 0.0f;
        if (vehState.ForwardSpeedMetersPerSecond > _maxForwardSpeed) _maxForwardSpeed = vehState.ForwardSpeedMetersPerSecond;
        if (MathF.Abs(flSteer) > _maxAbsSteerRadians) _maxAbsSteerRadians = MathF.Abs(flSteer);
        if (MathF.Abs(flRot) > _maxWheelRotationRadians) _maxWheelRotationRadians = MathF.Abs(flRot);

        Vector3 chassisPos = Vector3.Zero;
        if (context.Physics3D.TryGetBodyState(_chassisBodyHandle, out Physics3DBodyState bodyState))
        {
            chassisPos = bodyState.Position;
            Vector3 chassisUp = Vector3.Transform(Vector3.UnitY, bodyState.Rotation);
            if (chassisUp.Y < _maxAbsRollPitchCos) _maxAbsRollPitchCos = chassisUp.Y;
            if (context.World.Exists(CameraEntity))
            {
                context.World.SetTransform(
                    CameraEntity,
                    new TransformData(
                        chassisPos + new Vector3(0.0f, 4.2f, -9.5f),
                        new Vector3(-0.24f, MathF.PI, 0.0f),
                        Vector3.One));
            }
        }

        // Read ragdoll pelvis pose and verify 32-bit layer raycast hits the ragdoll once during the run.
        Vector3 pelvisPos = Vector3.Zero;
        int partCount = context.Physics3D.ReadRagdollPoses(_ragdollHandle, _ragdollScratch, out _);
        if (partCount > 0)
        {
            pelvisPos = _ragdollScratch[0].Position;
            if (pelvisPos.Y < _ragdollPelvisMinY) _ragdollPelvisMinY = pelvisPos.Y;
            if (!_ragdollRaycastHit && _tickCount == 10UL)
            {
                Physics3DQueryDesc ray = Physics3DQueryDesc.Raycast(
                    pelvisPos + new Vector3(0.0f, 0.0f, -3.0f),
                    Vector3.UnitZ,
                    maxDistance: 8.0f,
                    layerMask: 8u,
                    closestOnly: true);
                if (context.Physics3D.TryRaycastClosest(in ray, out Physics3DQueryHit hit) && hit.TagId == TagRagdoll)
                {
                    _ragdollRaycastHit = true;
                }
            }
        }

        if (_measureZeroAlloc && _tickCount == 240UL)
        {
            _steadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocStartBytes;
        }

        _recordedSnapshots?.Add(new RacingP4BTickSnapshot(
            _tickCount,
            chassisPos,
            vehState.ForwardSpeedMetersPerSecond,
            vehState.GroundedWheelCount,
            vehState.CurrentGear,
            flSteer,
            flRot,
            _gatesCleared,
            _ragdollCollapsed,
            pelvisPos));
    }

    public void OnShutdown(IGameContext context) { }

    private void TriggerRagdollCollapse(IGameContext context)
    {
        _ragdollCollapsed = true;
        Ragdoll3DControl ctrl = Ragdoll3DControl.SwitchMode(Physics3DRagdollMode.Dynamic, wakeBodies: true);
        context.Physics3D.SetRagdollControl(_ragdollHandle, in ctrl);
        context.Physics3D.AddRagdollImpulse(_ragdollHandle, 2, new Vector3(160.0f, 40.0f, 20.0f));
    }
}
