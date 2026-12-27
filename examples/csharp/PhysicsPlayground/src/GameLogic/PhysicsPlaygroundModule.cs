using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace PhysicsPlayground.GameLogic;

public readonly record struct PlaygroundTickSnapshot(
    ulong Tick,
    Physics3DBodyState[] Bodies);

// P0 3D physics sample: static floor, 4-box stack, and impulse-driven striker box (Spec 0344 R5).
public sealed class PhysicsPlaygroundModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
{
    public static readonly AssetGuid SceneGuid = AssetGuid.Parse("34400000-0000-4000-8000-000000000001");
    public static readonly EntityGuid GroundEntity = EntityGuid.Parse("34400000-0000-4000-8000-000000000101");
    public static readonly EntityGuid[] DynamicEntities =
    {
        EntityGuid.Parse("34400000-0000-4000-8000-000000000102"),
        EntityGuid.Parse("34400000-0000-4000-8000-000000000103"),
        EntityGuid.Parse("34400000-0000-4000-8000-000000000104"),
        EntityGuid.Parse("34400000-0000-4000-8000-000000000105"),
        EntityGuid.Parse("34400000-0000-4000-8000-000000000106"), // striker box
    };

    private static readonly Vector3[] InitialDynamicPositions =
    {
        new(0.0f, 0.52f, 0.0f),
        new(0.0f, 1.54f, 0.0f),
        new(0.0f, 2.56f, 0.0f),
        new(0.0f, 3.58f, 0.0f),
        new(-4.5f, 0.55f, 0.0f),
    };

    private static readonly float[] DynamicMasses = { 1.0f, 1.0f, 1.0f, 1.0f, 2.0f };

    private readonly Physics3DBodyHandle[] _dynamicHandles = new Physics3DBodyHandle[DynamicEntities.Length];
    private readonly Physics3DBodyState[] _snapshotScratch = new Physics3DBodyState[DynamicEntities.Length];
    private readonly List<PlaygroundTickSnapshot>? _recordedSnapshots;
    private Physics3DBodyHandle _groundHandle;
    private ulong _postPhysicsTicks;
    private int _impulsesFired;

    public PhysicsPlaygroundModule(bool recordPerTickSnapshots = false)
    {
        if (recordPerTickSnapshots) _recordedSnapshots = new List<PlaygroundTickSnapshot>(640);
    }

    public ulong PostPhysicsTicks => _postPhysicsTicks;
    public int ImpulsesFired => _impulsesFired;
    public IReadOnlyList<PlaygroundTickSnapshot>? RecordedSnapshots => _recordedSnapshots;
    public ReadOnlySpan<Physics3DBodyState> LatestBodyStates => _snapshotScratch;

    public static InputActionMap CreateDefaultInputActions() => new InputActionMap()
        .BindAction("ImpulseRight", KeyCode.Space, KeyCode.D)
        .BindAction("ImpulseUp", KeyCode.W)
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
        var floorDesc = BoxBodyCreateDesc.CreateStatic(
            new Vector3(0.0f, -0.5f, 0.0f),
            new Vector3(10.0f, 0.5f, 10.0f),
            context.World.GetRef(GroundEntity));
        floorDesc.Friction = 0.6f;
        _groundHandle = context.Physics3D.CreateBox(in floorDesc);

        for (int i = 0; i < DynamicEntities.Length; ++i)
        {
            var boxDesc = BoxBodyCreateDesc.CreateDynamic(
                InitialDynamicPositions[i],
                new Vector3(0.5f, 0.5f, 0.5f),
                DynamicMasses[i],
                context.World.GetRef(DynamicEntities[i]));
            boxDesc.Friction = 0.55f;
            boxDesc.Restitution = 0.05f;
            _dynamicHandles[i] = context.Physics3D.CreateBox(in boxDesc);
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (context.Actions.WasActionJustPressed("ImpulseRight"))
        {
            context.Physics3D.AddImpulse(_dynamicHandles[4], new Vector3(24.0f, 2.5f, 0.0f));
            _impulsesFired++;
        }
        if (context.Actions.WasActionJustPressed("ImpulseUp"))
        {
            context.Physics3D.AddImpulse(_dynamicHandles[4], new Vector3(0.0f, 12.0f, 0.0f));
            _impulsesFired++;
        }
        if (context.Actions.WasActionJustPressed("Reset"))
        {
            for (int i = 0; i < _dynamicHandles.Length; ++i)
            {
                context.Physics3D.Teleport(_dynamicHandles[i], InitialDynamicPositions[i], Quaternion.Identity, clearVelocity: true);
            }
        }
    }

    public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
    {
        _postPhysicsTicks++;
        for (int i = 0; i < _dynamicHandles.Length; ++i)
        {
            if (context.Physics3D.TryGetBodyState(_dynamicHandles[i], out Physics3DBodyState st))
            {
                _snapshotScratch[i] = st;
            }
        }
        if (_recordedSnapshots is not null)
        {
            var copy = new Physics3DBodyState[_snapshotScratch.Length];
            Array.Copy(_snapshotScratch, copy, _snapshotScratch.Length);
            _recordedSnapshots.Add(new PlaygroundTickSnapshot(_postPhysicsTicks, copy));
        }
    }

    public void OnShutdown(IGameContext context) { }
}
