using System;
using System.Numerics;
using System.Threading;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Internal hook exposed on live/headless game contexts so SystemScheduler.RunFixedTick steps physics between FixedSimulation and FixedPostPhysics (Spec 0344 R4).
internal interface IPhysics3DTickHost
{
    bool IsExitRequested { get; }
    void ExecutePhysics3DStepIfPending();
}

// Pure-managed zero-allocation-steady-state host bridging IPhysics3DView to NativePhysicsBridge (Specs 0344, 0348 & 0350).
internal sealed class Physics3DHost : IPhysics3DView, IDisposable
{
    private static int s_nextManagedWorldId;

    private enum EcsBindingState : byte
    {
        Unbound = 0,
        PendingObserve = 1,
        BoundLive = 2,
    }

    private struct SyncCandidate
    {
        public EntityRef Entity;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 LocalScale;
        public int Slot;
        public byte Kind; // 0 = body, 1 = character, 2 = secondary visual
    }

    private struct BodyEntry
    {
        public uint Generation;
        public bool Occupied;
        public bool PendingDestroy;
        public bool CreatedInNative;
        public bool SyncTransformToWorld;
        public Physics3DMotionType MotionType;
        public Vector3 LocalScale;
        public EntityRef BoundEntity;
        public EcsBindingState BindingState;
        public IWorldView? BoundWorld;
        public ulong CachedBindingTick;
        public EntityBindingState CachedBinding;
        public NativePhysicsBodyHandle NativeHandle;
        public Physics3DBodyState CachedState;
    }

    private struct ShapeEntry
    {
        public uint Generation;
        public bool Occupied;
        public NativePhysicsShapeHandle NativeHandle;
    }

    private struct CharacterEntry
    {
        public uint Generation;
        public bool Occupied;
        public bool SyncTransformToWorld;
        public bool EnableInnerBody;
        public bool HasPendingControl;
        public Vector3 LocalScale;
        public EntityRef BoundEntity;
        public EcsBindingState BindingState;
        public IWorldView? BoundWorld;
        public ulong CachedBindingTick;
        public EntityBindingState CachedBinding;
        public NativePhysicsCharacterHandle NativeHandle;
        public NativePhysicsCharacterControl PendingControl;
        public Physics3DCharacterState CachedState;
    }

    private struct JointEntry
    {
        public uint Generation;
        public bool Occupied;
        public bool HasPendingControl;
        public Physics3DBodyHandle BodyA;
        public Physics3DBodyHandle BodyB;
        public NativePhysicsJointHandle NativeHandle;
        public NativePhysicsJointControl PendingControl;
        public Physics3DJointState CachedState;
    }

    private struct RagdollEntry
    {
        public uint Generation;
        public bool Occupied;
        public int PartCount;
        public bool HasAnySyncedPart;
        public bool[] SyncPartFlags;
        public Vector3[] PartLocalScales;
        public NativePhysicsRagdollHandle NativeHandle;
    }

    private struct VehicleEntry
    {
        public uint Generation;
        public bool Occupied;
        public bool HasPendingControl;
        public Physics3DBodyHandle ChassisBody;
        public int WheelCount;
        public bool HasAnySyncedWheel;
        public bool[] SyncWheelFlags;
        public Vector3[] WheelLocalScales;
        public NativePhysicsVehicleHandle NativeHandle;
        public NativePhysicsVehicleControl PendingControl;
        public Physics3DVehicleState CachedState;
    }

    private struct PendingCommand
    {
        public uint Kind;
        public uint ManagedSlot;
        public uint ManagedGeneration;
        public NativePhysicsCommandV3 NativeCmd;
    }

    private struct RetiredHandleEntry
    {
        public NativePhysicsBodyHandle NativeHandle;
        public Physics3DBodyHandle ManagedHandle;
    }

    private NativePhysicsBridge? _bridge;
    private uint _managedWorldId;
    private uint _sceneGeneration;
    private BodyEntry[] _entries = new BodyEntry[64];
    private int _entryCount;
    private int[] _freeSlots = new int[64];
    private int _freeSlotCount;
    private int[] _nativeSlotToManaged = new int[64];

    private ShapeEntry[] _shapeEntries = new ShapeEntry[32];
    private int _shapeEntryCount;
    private int[] _freeShapeSlots = new int[32];
    private int _freeShapeSlotCount;

    private CharacterEntry[] _charEntries = new CharacterEntry[16];
    private int _charEntryCount;
    private int[] _freeCharSlots = new int[16];
    private int _freeCharSlotCount;
    private int[] _nativeCharSlotToManaged = new int[16];
    private NativePhysicsCharacterControl[] _flushCharControlScratch = new NativePhysicsCharacterControl[16];
    private NativePhysicsCharacterState[] _nativeCharStateScratch = new NativePhysicsCharacterState[16];
    private Physics3DCharacterState[] _lastCharacterStates = new Physics3DCharacterState[16];
    private int _lastCharacterStateCount;

    private JointEntry[] _jointEntries = new JointEntry[16];
    private int _jointEntryCount;
    private int[] _freeJointSlots = new int[16];
    private int _freeJointSlotCount;
    private int[] _nativeJointSlotToManaged = new int[16];
    private NativePhysicsJointControl[] _flushJointControlScratch = new NativePhysicsJointControl[16];
    private NativePhysicsJointState[] _nativeJointStateScratch = new NativePhysicsJointState[16];
    private Physics3DJointState[] _lastJointStates = new Physics3DJointState[16];
    private int _lastJointStateCount;
    private PhysicsJointBrokenEvent[] _jointBrokenEvents = new PhysicsJointBrokenEvent[16];
    private int _jointBrokenEventCount;

    private readonly System.Collections.Generic.List<Physics3DBodyHandle> _syncedSceneBodies = new();
    private readonly System.Collections.Generic.List<Physics3DShapeHandle> _syncedSceneShapes = new();
    private readonly System.Collections.Generic.List<Physics3DCharacterHandle> _syncedSceneCharacters = new();
    private readonly System.Collections.Generic.List<Physics3DJointHandle> _syncedSceneJoints = new();
    private readonly System.Collections.Generic.List<Physics3DVehicleHandle> _syncedSceneVehicles = new();

    private RagdollEntry[] _ragdollEntries = new RagdollEntry[8];
    private int _ragdollEntryCount;
    private int[] _freeRagdollSlots = new int[8];
    private int _freeRagdollSlotCount;
    private NativePhysicsRagdollPartPose[] _nativeRagdollPoseControlScratch = new NativePhysicsRagdollPartPose[64];
    private NativePhysicsRagdollPartState[] _nativeRagdollPartStateScratch = new NativePhysicsRagdollPartState[64];

    private VehicleEntry[] _vehicleEntries = new VehicleEntry[8];
    private int _vehicleEntryCount;
    private int[] _freeVehicleSlots = new int[8];
    private int _freeVehicleSlotCount;
    private int[] _nativeVehicleSlotToManaged = new int[8];
    private NativePhysicsVehicleControl[] _flushVehicleControlScratch = new NativePhysicsVehicleControl[8];
    private NativePhysicsVehicleState[] _nativeVehicleStateScratch = new NativePhysicsVehicleState[8];
    private Physics3DVehicleState[] _lastVehicleStates = new Physics3DVehicleState[8];
    private int _lastVehicleStateCount;
    private NativePhysicsVehicleWheelState[] _nativeVehicleWheelStateScratch = new NativePhysicsVehicleWheelState[16];

    private PendingCommand[] _pending = new PendingCommand[64];
    private int _pendingCount;
    private NativePhysicsCommandV3[] _flushCmdV3Scratch = new NativePhysicsCommandV3[64];
    private NativePhysicsCommandV2[] _flushCmdV2Scratch = new NativePhysicsCommandV2[64];
    private NativePhysicsBodyHandle[] _flushHandleScratch = new NativePhysicsBodyHandle[64];
    private int[] _flushPendingIdxScratch = new int[64];
    private int[] _destroySlotsScratch = new int[64];
    private int _destroySlotsCount;
    private RetiredHandleEntry[] _retiredHandles = new RetiredHandleEntry[16];
    private int _retiredHandleCount;

    private NativeDebugLine[] _nativeDebugLineScratch = Array.Empty<NativeDebugLine>();
    private Physics3DDebugLine[] _managedDebugLineScratch = Array.Empty<Physics3DDebugLine>();
    private bool _debugDrawEnabled;
    private bool _debugDrawPreviouslySubmitted;
    private Physics3DDebugDrawFlags _debugDrawFlags = Physics3DDebugDrawFlags.All;
    private uint _debugDrawMaxSegments = 65536u;
    internal string? DefaultShapesManifestPath { get; set; }

    private NativePhysicsBodyState[] _nativeStateScratch = new NativePhysicsBodyState[64];
    private Physics3DBodyState[] _changedStates = new Physics3DBodyState[64];
    private int _changedCount;
    private EntityGuid[] _syncGuids = new EntityGuid[64];
    private TransformData[] _syncTransforms = new TransformData[64];
    private EntityGuid[] _bindingQueryGuids = new EntityGuid[64];
    private EntityBindingState[] _bindingQueryStates = new EntityBindingState[64];
    private int[] _bindingQuerySlots = new int[64];
    private byte[] _bindingQueryKinds = new byte[64];
    private SyncCandidate[] _syncCandidates = new SyncCandidate[64];
    private int[] _deferredParentedIndices = new int[32];
    private IWorldView? _syncingWorld;

    private NativePhysicsEvent[] _nativeEventScratch = new NativePhysicsEvent[64];
    private PhysicsContactEvent[] _contactEvents = new PhysicsContactEvent[32];
    private int _contactEventCount;
    private PhysicsTriggerEvent[] _triggerEvents = new PhysicsTriggerEvent[32];
    private int _triggerEventCount;

    private NativePhysicsQuery[] _nativeQueryScratch = new NativePhysicsQuery[16];
    private NativePhysicsQueryHit[] _nativeQueryHitScratch = new NativePhysicsQueryHit[64];
    private NativePhysicsQueryRange[] _nativeQueryRangeScratch = new NativePhysicsQueryRange[16];

    private readonly int _initialEventCapacity;
    private bool _eventBusReserved;

    // Per-tick guard state driven by FixedStepPhysicsDriver.
    private bool _tickActive;
    private bool _steppedThisTick;
    private ulong _activeTickIndex;
    private float _activeFixedDt;
    private IWorldView? _activeWorld;
    private IEventBus? _activeEvents;
    private ulong _monotonicStepTick;
    private bool _disposed;

    private Physics3DHost(NativePhysicsBridge bridge, Physics3DWorldConfig config)
    {
        _bridge = bridge;
        _managedWorldId = NextWorldId();
        int stateCap = Math.Clamp((int)config.MaxBodies, 64, 4096);
        int eventCap = Math.Clamp((int)config.MaxBodies * 2, 128, 8192);
        _initialEventCapacity = eventCap;
        _nativeStateScratch = new NativePhysicsBodyState[stateCap];
        _changedStates = new Physics3DBodyState[stateCap];
        _syncGuids = new EntityGuid[stateCap];
        _syncTransforms = new TransformData[stateCap];
        _nativeEventScratch = new NativePhysicsEvent[eventCap];
        _contactEvents = new PhysicsContactEvent[eventCap];
        _triggerEvents = new PhysicsTriggerEvent[Math.Min(eventCap, 512)];
        Array.Fill(_nativeSlotToManaged, -1);
        Array.Fill(_nativeCharSlotToManaged, -1);
        Array.Fill(_nativeJointSlotToManaged, -1);
        Array.Fill(_nativeVehicleSlotToManaged, -1);
    }

    internal static (Physics3DHost? Host, string? Error) Create(Physics3DWorldConfig config, string? sdkRoot)
    {
        var (bridge, error) = NativePhysicsBridge.Create(config, sdkRoot);
        if (bridge is null) return (null, error);
        return (new Physics3DHost(bridge, config), null);
    }

    internal static Physics3DHost CreateBorrowed(NativePhysicsBridge borrowedBridge, Physics3DWorldConfig config)
        => new(borrowedBridge, config);

    internal void FlushPendingBeforeBatchStep()
    {
        EnsureLive();
        if (_pendingCount > 0) FlushPendingCommands();
        FlushPendingCharacterControls();
        FlushPendingJointControls();
        FlushPendingVehicleControls();
    }

    internal void RefreshAfterBatchStep(ulong tickIndex)
    {
        EnsureLive();
        _monotonicStepTick = tickIndex;
        RefreshManagedCachesAfterStep(world: null, events: null);
    }

    internal void OnExternalSnapshotRestored(ReadOnlySpan<byte> snapshot)
    {
        EnsureLive();
        ClearPendingAndRefreshAfterRestore(snapshot);
    }

    public bool IsEnabled => !_disposed && _bridge is not null;
    public bool DebugDrawEnabled
    {
        get => _debugDrawEnabled;
        set => _debugDrawEnabled = value;
    }
    public Physics3DDebugDrawFlags DebugDrawFlags
    {
        get => _debugDrawFlags;
        set => _debugDrawFlags = value;
    }
    public uint DebugDrawMaxSegments
    {
        get => _debugDrawMaxSegments;
        set => _debugDrawMaxSegments = value;
    }
    public ReadOnlySpan<Physics3DBodyState> LastChangedBodies => _changedStates.AsSpan(0, _changedCount);
    public ReadOnlySpan<PhysicsContactEvent> LastContactEvents => _contactEvents.AsSpan(0, _contactEventCount);
    public ReadOnlySpan<PhysicsTriggerEvent> LastTriggerEvents => _triggerEvents.AsSpan(0, _triggerEventCount);
    public ReadOnlySpan<Physics3DCharacterState> LastCharacterStates => _lastCharacterStates.AsSpan(0, _lastCharacterStateCount);
    public ReadOnlySpan<Physics3DJointState> LastJointStates => _lastJointStates.AsSpan(0, _lastJointStateCount);
    public ReadOnlySpan<PhysicsJointBrokenEvent> LastJointBrokenEvents => _jointBrokenEvents.AsSpan(0, _jointBrokenEventCount);
    public ReadOnlySpan<Physics3DVehicleState> LastVehicleStates => _lastVehicleStates.AsSpan(0, _lastVehicleStateCount);
    internal long BoundaryTicks => _bridge?.BoundaryTicks ?? 0L;
    internal long BoundaryCrossings => _bridge?.BoundaryCrossings ?? 0L;
    internal bool SteppedThisTick => _steppedThisTick;
    internal uint SceneGeneration => _sceneGeneration;

    internal void ResetTimingCounters() => _bridge?.ResetTimingCounters();

    // Flushes bodies queued during OnStart / OnSceneLoaded so tick-0 pre-step queries observe initial colliders (Spec 0348 R3).
    internal void FlushInitialCommands()
    {
        if (_disposed || _bridge is null || _pendingCount == 0) return;
        FlushPendingCommands();
    }

    // Prepare-then-commit world replacement on scene transition: preserves old world if new config or scene swap fails (Spec 0344 R4).
    internal static bool TryPrepareBridge(Physics3DWorldConfig newConfig, string? sdkRoot, out NativePhysicsBridge? prepared, out string? error)
    {
        var (nextBridge, err) = NativePhysicsBridge.Create(newConfig, sdkRoot);
        prepared = nextBridge;
        error = err;
        return nextBridge is not null;
    }

    internal void CommitPreparedBridge(NativePhysicsBridge nextBridge)
    {
        _bridge?.Dispose();
        _bridge = nextBridge;
        _managedWorldId = NextWorldId();
        _sceneGeneration++;
        Array.Clear(_entries, 0, _entryCount);
        Array.Clear(_charEntries, 0, _charEntryCount);
        _entryCount = 0;
        _freeSlotCount = 0;
        _shapeEntryCount = 0;
        _freeShapeSlotCount = 0;
        _charEntryCount = 0;
        _freeCharSlotCount = 0;
        _lastCharacterStateCount = 0;
        _jointEntryCount = 0;
        _freeJointSlotCount = 0;
        _lastJointStateCount = 0;
        _jointBrokenEventCount = 0;
        _ragdollEntryCount = 0;
        _freeRagdollSlotCount = 0;
        _vehicleEntryCount = 0;
        _freeVehicleSlotCount = 0;
        _lastVehicleStateCount = 0;
        _syncedSceneVehicles.Clear();
        _syncedSceneJoints.Clear();
        _syncedSceneBodies.Clear();
        _syncedSceneShapes.Clear();
        _syncedSceneCharacters.Clear();
        _pendingCount = 0;
        _changedCount = 0;
        _contactEventCount = 0;
        _triggerEventCount = 0;
        _retiredHandleCount = 0;
        _monotonicStepTick = 0;
        _tickActive = false;
        _steppedThisTick = false;
        Array.Fill(_nativeSlotToManaged, -1);
        Array.Fill(_nativeCharSlotToManaged, -1);
        Array.Fill(_nativeJointSlotToManaged, -1);
        Array.Fill(_nativeVehicleSlotToManaged, -1);
    }

    internal void BeginTick(IWorldView world, IEventBus? events, float fixedDt)
    {
        if (!_eventBusReserved && events is EventBus bus)
        {
            bus.Reserve<PhysicsContactEvent>(_initialEventCapacity);
            bus.Reserve<PhysicsTriggerEvent>(Math.Min(_initialEventCapacity, 512));
            bus.Reserve<PhysicsJointBrokenEvent>(Math.Min(_initialEventCapacity, 256));
            _eventBusReserved = true;
        }
        _activeWorld = world;
        _activeEvents = events;
        _activeFixedDt = fixedDt;
        _activeTickIndex = ++_monotonicStepTick;
        _tickActive = true;
        _steppedThisTick = false;
        ReconcileEcsBindingsAtBeginTick(world);
    }

    private EcsBindingState ResolveInitialBindingState(EntityRef entity, out IWorldView? boundWorld)
    {
        boundWorld = null;
        if (entity.Guid.IsNil || entity.Generation == 0UL) return EcsBindingState.Unbound;
        // SyncFromScene already verified live entity refs on _syncingWorld; mid-tick creates promote in StepAndSync's O(1) batch.
        if (_syncingWorld is not null)
        {
            boundWorld = _syncingWorld;
            return EcsBindingState.BoundLive;
        }
        return EcsBindingState.PendingObserve;
    }

    private void EnsureBindingQueryScratch(int needed)
    {
        if (_bindingQueryGuids.Length >= needed) return;
        int next = Math.Max(needed, _bindingQueryGuids.Length * 2);
        Array.Resize(ref _bindingQueryGuids, next);
        Array.Resize(ref _bindingQueryStates, next);
        Array.Resize(ref _bindingQuerySlots, next);
        Array.Resize(ref _bindingQueryKinds, next);
    }

    private void EnsureSyncCandidateScratch(int needed)
    {
        if (_syncCandidates.Length >= needed) return;
        Array.Resize(ref _syncCandidates, Math.Max(needed, _syncCandidates.Length * 2));
    }

    // Single batched O(1) ECS lifecycle + hierarchy check at fixed-tick start (Spec 0364 R1-R2 / ADR 0397 D1-D2).
    private void ReconcileEcsBindingsAtBeginTick(IWorldView world)
    {
        if (_disposed || _bridge is null) return;
        int qCount = 0;
        for (int i = 0; i < _entryCount; ++i)
        {
            ref readonly BodyEntry e = ref _entries[i];
            if (!e.Occupied || e.PendingDestroy || e.BindingState == EcsBindingState.Unbound) continue;
            if (e.BindingState == EcsBindingState.BoundLive && !ReferenceEquals(e.BoundWorld, world)) continue;
            EnsureBindingQueryScratch(qCount + 1);
            _bindingQueryGuids[qCount] = e.BoundEntity.Guid;
            _bindingQuerySlots[qCount] = i;
            _bindingQueryKinds[qCount] = 0;
            qCount++;
        }
        for (int i = 0; i < _charEntryCount; ++i)
        {
            ref readonly CharacterEntry ce = ref _charEntries[i];
            if (!ce.Occupied || ce.BindingState == EcsBindingState.Unbound) continue;
            if (ce.BindingState == EcsBindingState.BoundLive && !ReferenceEquals(ce.BoundWorld, world)) continue;
            EnsureBindingQueryScratch(qCount + 1);
            _bindingQueryGuids[qCount] = ce.BoundEntity.Guid;
            _bindingQuerySlots[qCount] = i;
            _bindingQueryKinds[qCount] = 1;
            qCount++;
        }
        if (qCount == 0) return;

        world.GetEntityBindingStates(_bindingQueryGuids.AsSpan(0, qCount), _bindingQueryStates.AsSpan(0, qCount));

        bool anyBodyRetired = false;
        for (int i = 0; i < qCount; ++i)
        {
            ref readonly EntityBindingState st = ref _bindingQueryStates[i];
            int slot = _bindingQuerySlots[i];
            if (_bindingQueryKinds[i] == 0)
            {
                ref BodyEntry e = ref _entries[slot];
                if (!e.Occupied || e.PendingDestroy) continue;
                bool aliveMatch = st.Exists && st.Generation == e.BoundEntity.Generation;
                if (e.BindingState == EcsBindingState.PendingObserve)
                {
                    if (aliveMatch)
                    {
                        e.BindingState = EcsBindingState.BoundLive;
                        e.BoundWorld = world;
                    }
                    e.CachedBinding = st;
                    e.CachedBindingTick = _activeTickIndex;
                }
                else if (e.BindingState == EcsBindingState.BoundLive && ReferenceEquals(e.BoundWorld, world))
                {
                    if (!aliveMatch)
                    {
                        DestroyBody(new Physics3DBodyHandle(_managedWorldId, (uint)slot, e.Generation));
                        anyBodyRetired = true;
                    }
                    else
                    {
                        e.CachedBinding = st;
                        e.CachedBindingTick = _activeTickIndex;
                    }
                }
            }
            else
            {
                ref CharacterEntry ce = ref _charEntries[slot];
                if (!ce.Occupied) continue;
                bool aliveMatch = st.Exists && st.Generation == ce.BoundEntity.Generation;
                if (ce.BindingState == EcsBindingState.PendingObserve)
                {
                    if (aliveMatch)
                    {
                        ce.BindingState = EcsBindingState.BoundLive;
                        ce.BoundWorld = world;
                    }
                    ce.CachedBinding = st;
                    ce.CachedBindingTick = _activeTickIndex;
                }
                else if (ce.BindingState == EcsBindingState.BoundLive && ReferenceEquals(ce.BoundWorld, world))
                {
                    if (!aliveMatch)
                    {
                        DestroyCharacter(new Physics3DCharacterHandle(_managedWorldId, (uint)slot, ce.Generation));
                    }
                    else
                    {
                        ce.CachedBinding = st;
                        ce.CachedBindingTick = _activeTickIndex;
                    }
                }
            }
        }

        if (anyBodyRetired)
        {
            FlushPendingCommands();
        }
    }

    internal void ExecuteTickStepIfPending()
    {
        if (!_tickActive || _steppedThisTick) return;
        _steppedThisTick = true;
        StepAndSync(_activeWorld!, _activeEvents, _activeFixedDt, _activeTickIndex);
    }

    internal void EndTick()
    {
        _tickActive = false;
        _activeWorld = null;
        _activeEvents = null;
    }

    public Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc)
    {
        var bodyDesc = new Body3DCreateDesc
        {
            Entity = desc.Entity,
            MotionType = desc.MotionType,
            ShapeKind = Physics3DShapeKind.Box,
            MotionQuality = Physics3DMotionQuality.Discrete,
            Position = desc.Position,
            Rotation = desc.Rotation == default ? Quaternion.Identity : desc.Rotation,
            ShapeParams = desc.HalfExtents,
            Scale = desc.Scale == default ? Vector3.One : desc.Scale,
            LinearVelocity = desc.LinearVelocity,
            AngularVelocity = desc.AngularVelocity,
            Mass = desc.Mass,
            Material = new PhysicsMaterial3D
            {
                Friction = desc.Friction,
                Restitution = desc.Restitution,
                LinearDamping = desc.LinearDamping,
                AngularDamping = desc.AngularDamping,
                GravityFactor = 1.0f,
            },
            LayerBits = PhysicsLayers.World,
            CollisionMask = PhysicsLayers.All,
            TagId = 0u,
            ColliderId = 0u,
            IsTrigger = false,
            AllowSleep = desc.AllowSleep,
            Enabled = desc.Enabled,
            SyncTransformToWorld = desc.SyncTransformToWorld,
        };
        return CreateBody(in bodyDesc);
    }

    public Physics3DBodyHandle CreateBody(in Body3DCreateDesc desc) => CreateBodyWithLocalScale(in desc, Vector3.One);

    internal Physics3DBodyHandle CreateBodyWithLocalScale(in Body3DCreateDesc desc, Vector3 authoredLocalScale)
    {
        EnsureLive();
        NativePhysicsShapeHandle nativeShape = default;
        if (desc.ShapeHandle.IsValid)
        {
            nativeShape = ResolveValidShape(desc.ShapeHandle).NativeHandle;
        }

        int slot = AllocateManagedSlot();
        ref BodyEntry e = ref _entries[slot];
        e.Generation = (e.Generation == 0u || e.Generation == uint.MaxValue) ? 1u : (e.Generation + 1u);
        e.Occupied = true;
        e.PendingDestroy = false;
        e.CreatedInNative = false;
        e.SyncTransformToWorld = desc.SyncTransformToWorld;
        e.MotionType = desc.MotionType;
        e.LocalScale = authoredLocalScale == default ? Vector3.One : authoredLocalScale;
        e.BoundEntity = desc.Entity;
        e.BindingState = ResolveInitialBindingState(desc.Entity, out e.BoundWorld);
        e.CachedBindingTick = 0UL;
        e.CachedBinding = default;
        e.NativeHandle = default;

        var handle = new Physics3DBodyHandle(_managedWorldId, (uint)slot, e.Generation);
        Quaternion rot = desc.Rotation == default ? Quaternion.Identity : desc.Rotation;
        Vector3 scale = desc.Scale == default ? Vector3.One : desc.Scale;
        e.CachedState = new Physics3DBodyState(
            handle, desc.Entity, desc.Position, rot, desc.LinearVelocity, desc.AngularVelocity, Physics3DBodyStateFlags.None);

        byte flags = 0;
        if (desc.AllowSleep) flags |= NativePhysicsConstants.FlagAllowSleep;
        if (desc.Enabled) flags |= NativePhysicsConstants.FlagEnabled;
        if (desc.IsTrigger) flags |= NativePhysicsConstants.FlagIsTrigger;

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdCreateBody,
            EntityGuid = NativeGuid.FromEntity(desc.Entity.Guid),
            EntityGeneration = desc.Entity.Generation,
            ShapeHandle = nativeShape,
            MotionType = (byte)desc.MotionType,
            ShapeKind = (byte)desc.ShapeKind,
            MotionQuality = (byte)desc.MotionQuality,
            Flags = flags,
            LayerBits = desc.LayerBits,
            CollisionMask = desc.CollisionMask,
            TagId = desc.TagId,
            ColliderId = desc.ColliderId,
            Mass = desc.Mass,
            GravityFactor = desc.Material.GravityFactor,
            Friction = desc.Material.Friction,
            Restitution = desc.Material.Restitution,
            LinearDamping = desc.Material.LinearDamping,
            AngularDamping = desc.Material.AngularDamping,
            PosX = desc.Position.X,
            PosY = desc.Position.Y,
            PosZ = desc.Position.Z,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
            LocalCenterX = desc.LocalCenter.X,
            LocalCenterY = desc.LocalCenter.Y,
            LocalCenterZ = desc.LocalCenter.Z,
            ShapeParam0 = desc.ShapeParams.X,
            ShapeParam1 = desc.ShapeParams.Y,
            ShapeParam2 = desc.ShapeParams.Z,
            ScaleX = scale.X,
            ScaleY = scale.Y,
            ScaleZ = scale.Z,
            LinVelX = desc.LinearVelocity.X,
            LinVelY = desc.LinearVelocity.Y,
            LinVelZ = desc.LinearVelocity.Z,
            AngVelX = desc.AngularVelocity.X,
            AngVelY = desc.AngularVelocity.Y,
            AngVelZ = desc.AngularVelocity.Z,
            Reserved = 0u,
            Reserved2 = 0u,
        };
        Enqueue(NativePhysicsConstants.CmdCreateBody, (uint)slot, e.Generation, in cmd);
        return handle;
    }

    public Physics3DShapeHandle CreateShapeFromBlob(ReadOnlySpan<byte> blob)
    {
        if (!TryCreateShapeFromBlob(blob, out Physics3DShapeHandle handle, out string? error))
            throw new InvalidOperationException(error ?? "Failed to create Physics3D shape from blob.");
        return handle;
    }

    public bool TryCreateShapeFromBlob(ReadOnlySpan<byte> blob, out Physics3DShapeHandle handle, out string? error)
    {
        EnsureLive();
        if (!_bridge!.TryCreateShapeFromBlob(blob, out NativePhysicsShapeHandle nativeHandle, out error))
        {
            handle = default;
            return false;
        }
        int slot = AllocateShapeSlot();
        ref ShapeEntry s = ref _shapeEntries[slot];
        s.Generation = (s.Generation == 0u || s.Generation == uint.MaxValue) ? 1u : (s.Generation + 1u);
        s.Occupied = true;
        s.NativeHandle = nativeHandle;
        handle = new Physics3DShapeHandle(_managedWorldId, (uint)slot, s.Generation);
        return true;
    }

    public void DestroyShape(Physics3DShapeHandle handle)
    {
        EnsureLive();
        ref ShapeEntry s = ref ResolveValidShape(handle);
        NativePhysicsShapeHandle native = s.NativeHandle;
        s.Occupied = false;
        s.NativeHandle = default;
        if (_freeShapeSlotCount == _freeShapeSlots.Length)
            Array.Resize(ref _freeShapeSlots, _freeShapeSlots.Length * 2);
        _freeShapeSlots[_freeShapeSlotCount++] = (int)handle.Slot;
        _bridge!.DestroyShape(native);
    }

    public bool TryCookCompoundShape(ReadOnlySpan<Physics3DSubShapeDesc> children, out byte[] blob, out string? error)
    {
        EnsureLive();
        return NativePhysicsBridge.TryCookCompoundShape(children, out blob, out error);
    }

    public int ExtractDebugLines(
        Span<Physics3DDebugLine> outLines,
        out int requiredLines,
        Physics3DDebugDrawFlags flags = Physics3DDebugDrawFlags.All,
        uint maxSegments = 65536u)
    {
        EnsureLive();
        FlushInitialCommands();
        if (outLines.Length > _nativeDebugLineScratch.Length)
            _nativeDebugLineScratch = new NativeDebugLine[Math.Max(outLines.Length, Math.Max(64, _nativeDebugLineScratch.Length * 2))];

        int count = _bridge!.ExtractDebugLines(
            (uint)flags,
            maxSegments,
            outLines.IsEmpty ? Span<NativeDebugLine>.Empty : _nativeDebugLineScratch.AsSpan(0, outLines.Length),
            out requiredLines);
        if (count <= 0) return count;

        for (int i = 0; i < count; ++i)
        {
            ref readonly NativeDebugLine nl = ref _nativeDebugLineScratch[i];
            outLines[i] = new Physics3DDebugLine(
                new Vector3(nl.AX, nl.AY, nl.AZ),
                new Vector3(nl.BX, nl.BY, nl.BZ),
                new Vector4(nl.R, nl.G, nl.B, nl.A));
        }
        return count;
    }

    internal void FlushDebugLinesIfNeeded(NativeRuntimeBridge runtimeBridge)
    {
        if (_disposed || _bridge is null || !runtimeBridge.SupportsPhysicsP2) return;
        if (!_debugDrawEnabled)
        {
            if (_debugDrawPreviouslySubmitted)
            {
                _debugDrawPreviouslySubmitted = false;
                runtimeBridge.SetDebugLines(ReadOnlySpan<Physics3DDebugLine>.Empty);
            }
            return;
        }

        int cap = (int)Math.Clamp(_debugDrawMaxSegments, 64u, 65536u);
        if (_managedDebugLineScratch.Length < cap) _managedDebugLineScratch = new Physics3DDebugLine[cap];
        int count = ExtractDebugLines(_managedDebugLineScratch.AsSpan(0, cap), out int req, _debugDrawFlags, _debugDrawMaxSegments);
        if (count < 0 && req > _managedDebugLineScratch.Length && req <= 65536)
        {
            _managedDebugLineScratch = new Physics3DDebugLine[req];
            count = ExtractDebugLines(_managedDebugLineScratch.AsSpan(0, req), out _, _debugDrawFlags, _debugDrawMaxSegments);
        }
        if (count >= 0)
        {
            runtimeBridge.SetDebugLines(_managedDebugLineScratch.AsSpan(0, count));
            _debugDrawPreviouslySubmitted = count > 0;
        }
    }

    public Physics3DSceneSyncResult SyncFromScene(
        IWorldView world,
        ComponentStore components,
        string? physicsShapesManifestPath = null)
    {
        EnsureLive();
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(components);
        string? resolvedManifest = string.IsNullOrWhiteSpace(physicsShapesManifestPath)
            ? DefaultShapesManifestPath
            : physicsShapesManifestPath;
        IWorldView? prevSyncWorld = _syncingWorld;
        _syncingWorld = world;
        try
        {
            return Physics3DSceneSync.SyncIntoHost(this, world, components, resolvedManifest);
        }
        finally
        {
            _syncingWorld = prevSyncWorld;
        }
    }

    internal Physics3DSceneSyncResult CommitSyncedScene(
        System.Collections.Generic.List<Physics3DSceneSync.PreparedBodyPlan> plans,
        System.Collections.Generic.List<Physics3DShapeHandle> newShapes,
        System.Collections.Generic.List<Physics3DSceneSync.PreparedCharacterPlan> characterPlans,
        System.Collections.Generic.List<Physics3DSceneSync.PreparedJointPlan> jointPlans,
        System.Collections.Generic.List<Physics3DSceneSync.PreparedVehiclePlan> vehiclePlans)
    {
        // Flush prior pending commands so live body stats reflect the exact pre-commit world.
        FlushInitialCommands();

        // Pre-check net post-swap body capacity before mutating the existing synced scene.
        long oldSyncedNativeBodies = 0L;
        for (int i = 0; i < _syncedSceneBodies.Count; ++i)
        {
            if (TryGetBodyState(_syncedSceneBodies[i], out _)) oldSyncedNativeBodies++;
        }
        for (int i = 0; i < _syncedSceneCharacters.Count; ++i)
        {
            Physics3DCharacterHandle ch = _syncedSceneCharacters[i];
            if (TryGetCharacterState(ch, out _) && _charEntries[ch.Slot].EnableInnerBody) oldSyncedNativeBodies++;
        }

        long newNeededBodies = plans.Count;
        for (int i = 0; i < characterPlans.Count; ++i)
        {
            if ((characterPlans[i].Desc.Flags & Physics3DCharacterCreateFlags.EnableInnerBody) != 0) newNeededBodies++;
        }

        NativePhysicsWorldStats stats = _bridge!.GetStats();
        long retainedBodies = Math.Max(0L, (long)stats.LiveBodies - oldSyncedNativeBodies);
        long projectedBodies = retainedBodies + newNeededBodies;
        if (projectedBodies > stats.MaxBodies)
        {
            CleanupShapesQuietly(newShapes);
            return new Physics3DSceneSyncResult(
                false,
                new[]
                {
                    new Physics3DSceneDiagnostic(
                        "PHYS207",
                        default,
                        "Physics3D",
                        $"Scene sync requires {projectedBodies} bodies ({retainedBodies} retained + {newNeededBodies} scene), exceeding world MaxBodies ({stats.MaxBodies}).")
                },
                0,
                0);
        }

        // When headroom permits old + new simultaneously, create new objects first so mid-commit failures keep old handles untouched.
        bool canStageAlongsideOld = (long)stats.LiveBodies + newNeededBodies <= stats.MaxBodies;
        if (!canStageAlongsideOld)
        {
            DestroyPreviousSyncedScene();
        }

        var newBodies = new System.Collections.Generic.List<Physics3DBodyHandle>(plans.Count);
        var newChars = new System.Collections.Generic.List<Physics3DCharacterHandle>(characterPlans.Count);
        var newJoints = new System.Collections.Generic.List<Physics3DJointHandle>(jointPlans.Count);
        var newVehicles = new System.Collections.Generic.List<Physics3DVehicleHandle>(vehiclePlans.Count);
        var entityMap = new System.Collections.Generic.Dictionary<EntityGuid, Physics3DBodyHandle>(plans.Count);
        var charMap = new System.Collections.Generic.Dictionary<EntityGuid, Physics3DCharacterHandle>(characterPlans.Count);
        var jointMap = new System.Collections.Generic.Dictionary<EntityGuid, Physics3DJointHandle>(jointPlans.Count);
        var vehicleMap = new System.Collections.Generic.Dictionary<EntityGuid, Physics3DVehicleHandle>(vehiclePlans.Count);

        try
        {
            for (int i = 0; i < plans.Count; ++i)
            {
                Physics3DSceneSync.PreparedBodyPlan p = plans[i];
                Body3DCreateDesc bodyDesc = p.Desc;
                Physics3DBodyHandle h = CreateBodyWithLocalScale(in bodyDesc, p.AuthoredLocalScale);
                newBodies.Add(h);
                entityMap[p.Entity] = h;
            }
            FlushInitialCommands();

            for (int i = 0; i < characterPlans.Count; ++i)
            {
                Physics3DSceneSync.PreparedCharacterPlan cp = characterPlans[i];
                Character3DCreateDesc charDesc = cp.Desc;
                Physics3DCharacterHandle ch = CreateCharacterWithLocalScale(in charDesc, cp.AuthoredLocalScale);
                newChars.Add(ch);
                charMap[cp.Entity] = ch;
            }

            for (int i = 0; i < jointPlans.Count; ++i)
            {
                Physics3DSceneSync.PreparedJointPlan jp = jointPlans[i];
                Joint3DCreateDesc jDesc = jp.Desc;
                jDesc.BodyB = entityMap[jp.OwnerEntity];
                jDesc.BodyA = jp.ConnectedEntity.IsNil ? default : entityMap[jp.ConnectedEntity];
                Physics3DJointHandle jh = CreateJoint(in jDesc);
                if (jp.InitialControl is Joint3DControl initCtrl)
                {
                    SetJointControl(jh, in initCtrl);
                }
                newJoints.Add(jh);
                jointMap[jp.OwnerEntity] = jh;
            }

            for (int i = 0; i < vehiclePlans.Count; ++i)
            {
                Physics3DSceneSync.PreparedVehiclePlan vp = vehiclePlans[i];
                Vehicle3DCreateDesc vDesc = vp.Desc;
                vDesc.ChassisBody = entityMap[vp.ChassisEntity];
                Physics3DVehicleHandle vh = CreateVehicle(in vDesc);
                newVehicles.Add(vh);
                vehicleMap[vp.ChassisEntity] = vh;
            }
        }
        catch (Exception ex)
        {
            DestroySyncedHandleLists(newVehicles, newJoints, newChars, newBodies, newShapes);
            return new Physics3DSceneSyncResult(
                false,
                new[]
                {
                    new Physics3DSceneDiagnostic(
                        "PHYS207",
                        default,
                        "Physics3D",
                        $"Scene sync commit failed and temporary objects were rolled back: {ex.Message}")
                },
                0,
                0);
        }

        if (canStageAlongsideOld)
        {
            DestroyPreviousSyncedScene();
        }

        _syncedSceneBodies.AddRange(newBodies);
        _syncedSceneShapes.AddRange(newShapes);
        _syncedSceneCharacters.AddRange(newChars);
        _syncedSceneJoints.AddRange(newJoints);
        _syncedSceneVehicles.AddRange(newVehicles);

        return new Physics3DSceneSyncResult(
            true, Array.Empty<Physics3DSceneDiagnostic>(), plans.Count, newShapes.Count, entityMap,
            characterPlans.Count, charMap, jointPlans.Count, jointMap, vehiclePlans.Count, vehicleMap);
    }

    private void DestroyPreviousSyncedScene()
    {
        DestroySyncedHandleLists(
            _syncedSceneVehicles, _syncedSceneJoints, _syncedSceneCharacters, _syncedSceneBodies, _syncedSceneShapes);
        _syncedSceneVehicles.Clear();
        _syncedSceneJoints.Clear();
        _syncedSceneCharacters.Clear();
        _syncedSceneBodies.Clear();
        _syncedSceneShapes.Clear();
    }

    private void DestroySyncedHandleLists(
        System.Collections.Generic.List<Physics3DVehicleHandle> vehicles,
        System.Collections.Generic.List<Physics3DJointHandle> joints,
        System.Collections.Generic.List<Physics3DCharacterHandle> characters,
        System.Collections.Generic.List<Physics3DBodyHandle> bodies,
        System.Collections.Generic.List<Physics3DShapeHandle> shapes)
    {
        for (int i = 0; i < vehicles.Count; ++i)
        {
            if (TryGetVehicleState(vehicles[i], out _))
            {
                try { DestroyVehicle(vehicles[i]); } catch { }
            }
        }
        for (int i = 0; i < joints.Count; ++i)
        {
            if (TryGetJointState(joints[i], out _))
            {
                try { DestroyJoint(joints[i]); } catch { }
            }
        }
        for (int i = 0; i < characters.Count; ++i)
        {
            if (TryGetCharacterState(characters[i], out _))
            {
                try { DestroyCharacter(characters[i]); } catch { }
            }
        }
        for (int i = 0; i < bodies.Count; ++i)
        {
            if (TryGetBodyState(bodies[i], out _))
            {
                try { DestroyBody(bodies[i]); } catch { }
            }
        }
        try { FlushInitialCommands(); } catch { }
        CleanupShapesQuietly(shapes);
    }

    private void CleanupShapesQuietly(System.Collections.Generic.List<Physics3DShapeHandle> shapes)
    {
        for (int i = 0; i < shapes.Count; ++i)
        {
            if (IsShapeLive(shapes[i]))
            {
                try { DestroyShape(shapes[i]); } catch { }
            }
        }
    }

    public Physics3DCharacterHandle CreateCharacter(in Character3DCreateDesc desc) =>
        CreateCharacterWithLocalScale(in desc, Vector3.One);

    internal Physics3DCharacterHandle CreateCharacterWithLocalScale(in Character3DCreateDesc desc, Vector3 authoredLocalScale)
    {
        EnsureLive();
        FlushInitialCommands();

        Quaternion rot = desc.Rotation == default ? Quaternion.Identity : desc.Rotation;
        float padding = desc.CharacterPadding > 0.0f ? desc.CharacterPadding : 0.02f;
        float predDist = desc.PredictiveContactDistance > 0.0f ? desc.PredictiveContactDistance : 0.10f;
        float penRec = desc.PenetrationRecoverySpeed > 0.0f ? desc.PenetrationRecoverySpeed : 1.0f;
        var nativeDesc = new NativePhysicsCharacterCreateDesc
        {
            StructSize = 120u,
            Flags = (uint)desc.Flags,
            EntityGeneration = desc.Entity.Generation,
            Entity = NativeGuid.FromEntity(desc.Entity.Guid),
            PosX = desc.Position.X,
            PosY = desc.Position.Y,
            PosZ = desc.Position.Z,
            Radius = desc.Radius,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
            Height = desc.Height,
            Mass = desc.Mass,
            MaxStrength = desc.MaxStrength,
            MaxSlopeRadians = desc.MaxSlopeDegrees * (MathF.PI / 180.0f),
            MaxStepHeight = desc.MaxStepHeight,
            StickToFloorStepDown = desc.StickToFloorStepDown,
            CharacterPadding = padding,
            PredictiveContactDistance = predDist,
            PenetrationRecoverySpeed = penRec,
            LayerBits = desc.LayerBits == 0u ? PhysicsLayers.Player : desc.LayerBits,
            CollisionMask = desc.CollisionMask,
            TagId = desc.TagId,
            ColliderId = desc.ColliderId,
            Reserved = 0u,
        };

        NativePhysicsCharacterHandle nativeHandle = _bridge!.CreateCharacter(in nativeDesc);
        int slot = AllocateCharacterSlot();
        ref CharacterEntry ce = ref _charEntries[slot];
        ce.Generation = (ce.Generation == 0u || ce.Generation == uint.MaxValue) ? 1u : (ce.Generation + 1u);
        ce.Occupied = true;
        ce.SyncTransformToWorld = (desc.Flags & Physics3DCharacterCreateFlags.SyncTransformToWorld) != 0;
        ce.EnableInnerBody = (desc.Flags & Physics3DCharacterCreateFlags.EnableInnerBody) != 0;
        ce.HasPendingControl = false;
        ce.LocalScale = authoredLocalScale == default ? Vector3.One : authoredLocalScale;
        ce.BoundEntity = desc.Entity;
        ce.BindingState = ResolveInitialBindingState(desc.Entity, out ce.BoundWorld);
        ce.CachedBindingTick = 0UL;
        ce.CachedBinding = default;
        ce.NativeHandle = nativeHandle;
        EnsureNativeCharSlotMap((int)nativeHandle.Slot + 1);
        _nativeCharSlotToManaged[nativeHandle.Slot] = slot;

        var managedHandle = new Physics3DCharacterHandle(_managedWorldId, (uint)slot, ce.Generation);
        ce.CachedState = new Physics3DCharacterState(
            managedHandle, desc.Entity, default, desc.Position, rot, Vector3.Zero, Vector3.Zero,
            Vector3.Zero, Vector3.UnitY, Vector3.Zero, default, default,
            Physics3DCharacterGroundState.InAir, Physics3DCharacterStateFlags.None);
        RefreshCharacterStatesFromNative();
        return managedHandle;
    }

    public void DestroyCharacter(Physics3DCharacterHandle handle)
    {
        EnsureLive();
        ref CharacterEntry ce = ref ResolveValidCharacter(handle);
        NativePhysicsCharacterHandle native = ce.NativeHandle;
        if (native.Slot < (uint)_nativeCharSlotToManaged.Length && _nativeCharSlotToManaged[native.Slot] == (int)handle.Slot)
            _nativeCharSlotToManaged[native.Slot] = -1;
        ce.Occupied = false;
        ce.HasPendingControl = false;
        ce.BindingState = EcsBindingState.Unbound;
        ce.BoundWorld = null;
        ce.CachedBindingTick = 0UL;
        ce.NativeHandle = default;
        if (_freeCharSlotCount == _freeCharSlots.Length)
            Array.Resize(ref _freeCharSlots, _freeCharSlots.Length * 2);
        _freeCharSlots[_freeCharSlotCount++] = (int)handle.Slot;
        _bridge!.DestroyCharacter(native);
        RefreshCharacterStatesFromNative();
    }

    public void SetCharacterInput(Physics3DCharacterHandle handle, in Character3DMoveInput input)
    {
        EnsureLive();
        ref CharacterEntry ce = ref ResolveValidCharacter(handle);
        uint flags = 0u;
        if (input.JumpPressed) flags |= NativePhysicsConstants.CharCtrlFlagJumpPressed;
        if (input.JumpHeld) flags |= NativePhysicsConstants.CharCtrlFlagJumpHeld;
        if (input.DisableStepUp) flags |= NativePhysicsConstants.CharCtrlFlagDisableStepUp;
        if (input.DisableStickToFloor) flags |= NativePhysicsConstants.CharCtrlFlagDisableStickToFloor;
        if (input.OverrideVerticalVelocity) flags |= NativePhysicsConstants.CharCtrlFlagOverrideVerticalVelocity;

        Vector3 rmDelta = Vector3.Zero;
        Quaternion? rotOpt = input.FacingRotation;
        if (input.RootMotion is CharacterRootMotionDelta rm)
        {
            flags |= NativePhysicsConstants.CharCtrlFlagUseRootMotion;
            if (rm.IncludeVertical) flags |= NativePhysicsConstants.CharCtrlFlagRootMotionIncludeY;
            rmDelta = rm.WorldDelta;
            if (rm.FacingRotation.HasValue) rotOpt = rm.FacingRotation;
        }
        Quaternion rot = Quaternion.Identity;
        if (rotOpt is Quaternion q)
        {
            flags |= NativePhysicsConstants.CharCtrlFlagApplyRotation;
            rot = q == default ? Quaternion.Identity : q;
        }

        ce.PendingControl = new NativePhysicsCharacterControl
        {
            StructSize = 88u,
            Flags = flags,
            Character = ce.NativeHandle,
            DesiredVelX = input.DesiredVelocity.X,
            DesiredVelY = input.DesiredVelocity.Y,
            DesiredVelZ = input.DesiredVelocity.Z,
            GravityFactor = input.GravityFactor,
            RootMotionX = rmDelta.X,
            RootMotionY = rmDelta.Y,
            RootMotionZ = rmDelta.Z,
            AirControl = input.AirControl,
            FacingRotX = rot.X,
            FacingRotY = rot.Y,
            FacingRotZ = rot.Z,
            FacingRotW = rot.W,
            JumpSpeed = input.JumpSpeed,
            CoyoteTime = input.CoyoteTime,
            JumpBufferTime = input.JumpBufferTime,
            Reserved = 0u,
        };
        ce.HasPendingControl = true;
    }

    public void TeleportCharacter(
        Physics3DCharacterHandle handle,
        Vector3 position,
        Quaternion? rotation = null,
        bool clearVelocity = true,
        bool resetTimers = true,
        Vector3 linearVelocity = default)
    {
        EnsureLive();
        FlushInitialCommands();
        ref CharacterEntry ce = ref ResolveValidCharacter(handle);
        uint flags = 0u;
        if (clearVelocity) flags |= NativePhysicsConstants.CharTpFlagClearVelocity;
        if (resetTimers) flags |= NativePhysicsConstants.CharTpFlagResetTimers;
        Quaternion rot = Quaternion.Identity;
        if (rotation is Quaternion q)
        {
            flags |= NativePhysicsConstants.CharTpFlagApplyRotation;
            rot = q == default ? Quaternion.Identity : q;
        }
        var tp = new NativePhysicsCharacterTeleport
        {
            StructSize = 64u,
            Flags = flags,
            Character = ce.NativeHandle,
            PosX = position.X,
            PosY = position.Y,
            PosZ = position.Z,
            LinVelX = linearVelocity.X,
            LinVelY = linearVelocity.Y,
            LinVelZ = linearVelocity.Z,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
        };
        _bridge!.TeleportCharacter(in tp);
        RefreshCharacterStatesFromNative();
    }

    public bool TryGetCharacterState(Physics3DCharacterHandle handle, out Physics3DCharacterState state)
    {
        if (IsEnabled && handle.WorldId == _managedWorldId && handle.Generation != 0u && handle.Slot < (uint)_charEntryCount)
        {
            ref readonly CharacterEntry ce = ref _charEntries[handle.Slot];
            if (ce.Occupied && ce.Generation == handle.Generation)
            {
                state = ce.CachedState;
                return true;
            }
        }
        state = default;
        return false;
    }

    public bool TryGetCharacterLocomotionFeedback(
        Physics3DCharacterHandle handle,
        float fixedDeltaTime,
        out CharacterLocomotionFeedback feedback)
    {
        if (TryGetCharacterState(handle, out Physics3DCharacterState st))
        {
            feedback = CharacterAnimationBridge.ComputeLocomotionFeedback(in st, fixedDeltaTime);
            return true;
        }
        feedback = default;
        return false;
    }

    public Physics3DJointHandle CreateJoint(in Joint3DCreateDesc desc)
    {
        EnsureLive();
        FlushInitialCommands();

        NativePhysicsBodyHandle nativeB = ResolveValidEntry(desc.BodyB).NativeHandle;
        NativePhysicsBodyHandle nativeA = default;
        if (desc.BodyA.IsValid)
        {
            nativeA = ResolveValidEntry(desc.BodyA).NativeHandle;
        }

        NativePhysicsJointCreateDesc nativeDesc = NativePhysicsBridge.PackJointCreateDesc(in desc, nativeA, nativeB);
        NativePhysicsJointHandle nativeJoint = _bridge!.CreateJoint(in nativeDesc);

        int slot = AllocateJointSlot();
        ref JointEntry je = ref _jointEntries[slot];
        je.Generation = (je.Generation == 0u || je.Generation == uint.MaxValue) ? 1u : (je.Generation + 1u);
        je.Occupied = true;
        je.HasPendingControl = false;
        je.BodyA = desc.BodyA;
        je.BodyB = desc.BodyB;
        je.NativeHandle = nativeJoint;
        EnsureNativeJointSlotMap((int)nativeJoint.Slot + 1);
        _nativeJointSlotToManaged[nativeJoint.Slot] = slot;

        var managedHandle = new Physics3DJointHandle(_managedWorldId, (uint)slot, je.Generation);
        je.CachedState = new Physics3DJointState(
            managedHandle, desc.Kind, Physics3DJointStateFlags.Enabled, desc.TagId,
            desc.BodyA, desc.BodyB, default, default, 0.0f, 0.0f, 0.0f, 0.0f);
        RefreshJointStatesFromNative(events: null);
        return managedHandle;
    }

    public void DestroyJoint(Physics3DJointHandle handle)
    {
        EnsureLive();
        ref JointEntry je = ref ResolveValidJoint(handle);
        NativePhysicsJointHandle native = je.NativeHandle;
        ReleaseManagedJointSlot((int)handle.Slot, native);
        _bridge!.DestroyJoint(native);
        RefreshJointStatesFromNative(events: null);
    }

    public void SetJointControl(Physics3DJointHandle handle, in Joint3DControl control)
    {
        EnsureLive();
        ref JointEntry je = ref ResolveValidJoint(handle);
        je.PendingControl = NativePhysicsBridge.PackJointControl(je.NativeHandle, in control);
        je.HasPendingControl = true;
    }

    public bool TryGetJointState(Physics3DJointHandle handle, out Physics3DJointState state)
    {
        if (IsEnabled && handle.WorldId == _managedWorldId && handle.Generation != 0u && handle.Slot < (uint)_jointEntryCount)
        {
            ref readonly JointEntry je = ref _jointEntries[handle.Slot];
            if (je.Occupied && je.Generation == handle.Generation)
            {
                state = je.CachedState;
                return true;
            }
        }
        state = default;
        return false;
    }

    public Physics3DRagdollHandle CreateRagdoll(in Ragdoll3DCreateDesc desc)
    {
        EnsureLive();
        FlushInitialCommands();
        NativePhysicsRagdollHandle nativeHandle = _bridge!.CreateRagdoll(in desc);
        int slot = AllocateRagdollSlot();
        ref RagdollEntry re = ref _ragdollEntries[slot];
        re.Generation = (re.Generation == 0u || re.Generation == uint.MaxValue) ? 1u : (re.Generation + 1u);
        re.Occupied = true;
        re.PartCount = desc.Parts.Length;
        re.SyncPartFlags = new bool[desc.Parts.Length];
        re.PartLocalScales = new Vector3[desc.Parts.Length];
        re.HasAnySyncedPart = false;
        for (int i = 0; i < desc.Parts.Length; ++i)
        {
            bool sync = desc.Parts[i].SyncTransformToWorld && !desc.Parts[i].Entity.Guid.IsNil;
            re.SyncPartFlags[i] = sync;
            if (sync) re.HasAnySyncedPart = true;
            Vector3 scl = Vector3.One;
            if (_activeWorld is not null && !desc.Parts[i].Entity.Guid.IsNil && _activeWorld.Exists(desc.Parts[i].Entity.Guid))
                scl = _activeWorld.GetTransform(desc.Parts[i].Entity.Guid).Scale;
            re.PartLocalScales[i] = scl == default ? Vector3.One : scl;
        }
        re.NativeHandle = nativeHandle;
        return new Physics3DRagdollHandle(_managedWorldId, (uint)slot, re.Generation);
    }

    public void DestroyRagdoll(Physics3DRagdollHandle handle)
    {
        EnsureLive();
        ref RagdollEntry re = ref ResolveValidRagdoll(handle);
        NativePhysicsRagdollHandle native = re.NativeHandle;
        re.Occupied = false;
        re.HasAnySyncedPart = false;
        re.NativeHandle = default;
        if (_freeRagdollSlotCount == _freeRagdollSlots.Length)
            Array.Resize(ref _freeRagdollSlots, _freeRagdollSlots.Length * 2);
        _freeRagdollSlots[_freeRagdollSlotCount++] = (int)handle.Slot;
        _bridge!.DestroyRagdoll(native);
    }

    public void SetRagdollControl(Physics3DRagdollHandle handle, in Ragdoll3DControl control)
    {
        EnsureLive();
        ref RagdollEntry re = ref ResolveValidRagdoll(handle);
        _bridge!.SetRagdollControl(re.NativeHandle, in control, ref _nativeRagdollPoseControlScratch);
    }

    public void AddRagdollImpulse(Physics3DRagdollHandle handle, int partIndex, Vector3 impulse)
    {
        EnsureLive();
        ref RagdollEntry re = ref ResolveValidRagdoll(handle);
        _bridge!.AddRagdollImpulse(re.NativeHandle, partIndex, impulse);
    }

    public int ReadRagdollPoses(
        Physics3DRagdollHandle handle,
        Span<Physics3DRagdollPartState> outStates,
        out int requiredParts)
    {
        EnsureLive();
        ref RagdollEntry re = ref ResolveValidRagdoll(handle);
        if (outStates.Length > _nativeRagdollPartStateScratch.Length)
            _nativeRagdollPartStateScratch = new NativePhysicsRagdollPartState[Math.Max(outStates.Length, 64)];
        int count = _bridge!.ReadRagdollPoses(
            re.NativeHandle,
            outStates.IsEmpty ? Span<NativePhysicsRagdollPartState>.Empty : _nativeRagdollPartStateScratch.AsSpan(0, outStates.Length),
            out requiredParts);
        if (count <= 0) return count;
        for (int i = 0; i < count; ++i)
        {
            ref readonly NativePhysicsRagdollPartState ns = ref _nativeRagdollPartStateScratch[i];
            outStates[i] = new Physics3DRagdollPartState(
                handle,
                ns.PartIndex,
                new EntityRef(ns.Entity.ToEntity(), ns.EntityGeneration),
                new Vector3(ns.PosX, ns.PosY, ns.PosZ),
                new Quaternion(ns.RotX, ns.RotY, ns.RotZ, ns.RotW),
                new Vector3(ns.LinVelX, ns.LinVelY, ns.LinVelZ),
                new Vector3(ns.AngVelX, ns.AngVelY, ns.AngVelZ),
                ns.Flags);
        }
        return count;
    }

    public Physics3DVehicleHandle CreateVehicle(in Vehicle3DCreateDesc desc)
    {
        EnsureLive();
        FlushInitialCommands();
        NativePhysicsBodyHandle nativeChassis = ResolveValidEntry(desc.ChassisBody).NativeHandle;
        NativePhysicsVehicleHandle nativeHandle = _bridge!.CreateVehicle(in desc, nativeChassis);

        int slot = AllocateVehicleSlot();
        ref VehicleEntry ve = ref _vehicleEntries[slot];
        ve.Generation = (ve.Generation == 0u || ve.Generation == uint.MaxValue) ? 1u : (ve.Generation + 1u);
        ve.Occupied = true;
        ve.HasPendingControl = false;
        ve.ChassisBody = desc.ChassisBody;
        ve.WheelCount = desc.Wheels.Length;
        ve.SyncWheelFlags = new bool[desc.Wheels.Length];
        ve.WheelLocalScales = new Vector3[desc.Wheels.Length];
        ve.HasAnySyncedWheel = false;
        for (int i = 0; i < desc.Wheels.Length; ++i)
        {
            bool sync = desc.Wheels[i].SyncVisualEntity && !desc.Wheels[i].VisualEntity.Guid.IsNil;
            ve.SyncWheelFlags[i] = sync;
            if (sync) ve.HasAnySyncedWheel = true;
            Vector3 scl = desc.Wheels[i].VisualLocalScale;
            if (scl == default && _activeWorld is not null && !desc.Wheels[i].VisualEntity.Guid.IsNil &&
                _activeWorld.Exists(desc.Wheels[i].VisualEntity.Guid))
            {
                scl = _activeWorld.GetTransform(desc.Wheels[i].VisualEntity.Guid).Scale;
            }
            ve.WheelLocalScales[i] = scl == default ? Vector3.One : scl;
        }
        ve.NativeHandle = nativeHandle;
        EnsureNativeVehicleSlotMap((int)nativeHandle.Slot + 1);
        _nativeVehicleSlotToManaged[nativeHandle.Slot] = slot;

        var managedHandle = new Physics3DVehicleHandle(_managedWorldId, (uint)slot, ve.Generation);
        ve.CachedState = new Physics3DVehicleState(
            managedHandle, desc.ChassisBody, default, desc.TagId, (uint)desc.Wheels.Length, 0u,
            0.0f, 0.0f, desc.EngineMinRpm, 0, Physics3DVehicleStateFlags.None);
        RefreshVehicleStatesFromNative();
        return managedHandle;
    }

    public void DestroyVehicle(Physics3DVehicleHandle handle)
    {
        EnsureLive();
        ref VehicleEntry ve = ref ResolveValidVehicle(handle);
        NativePhysicsVehicleHandle native = ve.NativeHandle;
        ReleaseManagedVehicleSlot((int)handle.Slot, native);
        _bridge!.DestroyVehicle(native);
        RefreshVehicleStatesFromNative();
    }

    public void SetVehicleControl(Physics3DVehicleHandle handle, in Vehicle3DControl control)
    {
        EnsureLive();
        ref VehicleEntry ve = ref ResolveValidVehicle(handle);
        ve.PendingControl = new NativePhysicsVehicleControl
        {
            StructSize = 48u,
            Flags = (uint)control.Flags,
            Vehicle = ve.NativeHandle,
            Forward = control.Forward,
            Right = control.Right,
            Brake = control.Brake,
            HandBrake = control.HandBrake,
            ManualGear = control.ManualGear,
            ClutchFriction = control.ClutchFriction,
        };
        ve.HasPendingControl = true;
    }

    public bool TryGetVehicleState(Physics3DVehicleHandle handle, out Physics3DVehicleState state)
    {
        if (IsEnabled && handle.WorldId == _managedWorldId && handle.Generation != 0u && handle.Slot < (uint)_vehicleEntryCount)
        {
            ref readonly VehicleEntry ve = ref _vehicleEntries[handle.Slot];
            if (ve.Occupied && ve.Generation == handle.Generation)
            {
                state = ve.CachedState;
                return true;
            }
        }
        state = default;
        return false;
    }

    public int ReadVehicleWheelStates(
        Physics3DVehicleHandle handle,
        Span<Physics3DVehicleWheelState> outWheels,
        out int requiredWheels)
    {
        EnsureLive();
        ref VehicleEntry ve = ref ResolveValidVehicle(handle);
        if (outWheels.Length > _nativeVehicleWheelStateScratch.Length)
            _nativeVehicleWheelStateScratch = new NativePhysicsVehicleWheelState[Math.Max(outWheels.Length, 16)];
        int count = _bridge!.ReadVehicleWheelStates(
            ve.NativeHandle,
            outWheels.IsEmpty ? Span<NativePhysicsVehicleWheelState>.Empty : _nativeVehicleWheelStateScratch.AsSpan(0, outWheels.Length),
            out requiredWheels);
        if (count <= 0) return count;
        for (int i = 0; i < count; ++i)
        {
            ref readonly NativePhysicsVehicleWheelState ns = ref _nativeVehicleWheelStateScratch[i];
            outWheels[i] = new Physics3DVehicleWheelState(
                handle,
                ns.WheelIndex,
                new EntityRef(ns.VisualEntity.ToEntity(), ns.VisualEntityGeneration),
                new Vector3(ns.WorldPosX, ns.WorldPosY, ns.WorldPosZ),
                new Quaternion(ns.WorldRotX, ns.WorldRotY, ns.WorldRotZ, ns.WorldRotW),
                new Vector3(ns.ContactPtX, ns.ContactPtY, ns.ContactPtZ),
                new Vector3(ns.ContactNormX, ns.ContactNormY, ns.ContactNormZ),
                new EntityRef(ns.ContactEntity.ToEntity(), ns.ContactEntityGeneration),
                ns.SuspensionLength,
                ns.SteerAngleRadians,
                ns.RotationAngleRadians,
                ns.AngularVelocity,
                ns.LongitudinalSlip,
                ns.LateralSlip,
                (Physics3DVehicleWheelStateFlags)ns.Flags);
        }
        return count;
    }

    public void DestroyBody(Physics3DBodyHandle handle)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Body is already queued for destruction.");
        e.PendingDestroy = true;

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdDestroyBody,
        };
        Enqueue(NativePhysicsConstants.CmdDestroyBody, handle.Slot, handle.Generation, in cmd);
    }

    public void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot modify a body queued for destruction.");

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdSetBodyEnabled,
            Flags = enabled ? NativePhysicsConstants.FlagEnabled : (byte)0,
        };
        Enqueue(NativePhysicsConstants.CmdSetBodyEnabled, handle.Slot, handle.Generation, in cmd);
    }

    public void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot apply impulse to a body queued for destruction.");

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdAddImpulse,
            VecParamX = impulse.X,
            VecParamY = impulse.Y,
            VecParamZ = impulse.Z,
        };
        Enqueue(NativePhysicsConstants.CmdAddImpulse, handle.Slot, handle.Generation, in cmd);
    }

    public void AddForce(Physics3DBodyHandle handle, Vector3 force)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot apply force to a body queued for destruction.");

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdAddForce,
            VecParamX = force.X,
            VecParamY = force.Y,
            VecParamZ = force.Z,
        };
        Enqueue(NativePhysicsConstants.CmdAddForce, handle.Slot, handle.Generation, in cmd);
    }

    public void SetVelocity(Physics3DBodyHandle handle, Vector3? linearVelocity = null, Vector3? angularVelocity = null)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot set velocity on a body queued for destruction.");
        if (!linearVelocity.HasValue && !angularVelocity.HasValue)
            throw new ArgumentException("SetVelocity requires linearVelocity and/or angularVelocity.");

        byte flags = 0;
        Vector3 lin = default;
        Vector3 ang = default;
        if (linearVelocity.HasValue)
        {
            flags |= NativePhysicsConstants.FlagSetLinearVelocity;
            lin = linearVelocity.Value;
        }
        if (angularVelocity.HasValue)
        {
            flags |= NativePhysicsConstants.FlagSetAngularVelocity;
            ang = angularVelocity.Value;
        }

        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdSetVelocity,
            Flags = flags,
            LinVelX = lin.X,
            LinVelY = lin.Y,
            LinVelZ = lin.Z,
            AngVelX = ang.X,
            AngVelY = ang.Y,
            AngVelZ = ang.Z,
        };
        Enqueue(NativePhysicsConstants.CmdSetVelocity, handle.Slot, handle.Generation, in cmd);
    }

    public void MoveKinematic(Physics3DBodyHandle handle, Vector3 targetPosition, Quaternion targetRotation)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot move a body queued for destruction.");

        Quaternion rot = targetRotation == default ? Quaternion.Identity : targetRotation;
        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdMoveKinematic,
            PosX = targetPosition.X,
            PosY = targetPosition.Y,
            PosZ = targetPosition.Z,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
        };
        Enqueue(NativePhysicsConstants.CmdMoveKinematic, handle.Slot, handle.Generation, in cmd);
    }

    public void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot teleport a body queued for destruction.");

        Quaternion rot = rotation == default ? Quaternion.Identity : rotation;
        var cmd = new NativePhysicsCommandV3
        {
            StructSize = 216u,
            Kind = NativePhysicsConstants.CmdTeleport,
            Flags = clearVelocity ? NativePhysicsConstants.FlagClearVelocity : (byte)0,
            PosX = position.X,
            PosY = position.Y,
            PosZ = position.Z,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
        };
        Enqueue(NativePhysicsConstants.CmdTeleport, handle.Slot, handle.Generation, in cmd);
    }

    public int ExecuteQueries(
        ReadOnlySpan<Physics3DQueryDesc> queries,
        Span<Physics3DQueryHit> outHits,
        Span<Physics3DQueryRange> outRanges,
        out int totalRequiredHits)
    {
        EnsureLive();
        totalRequiredHits = 0;
        if (queries.IsEmpty) return 0;
        if (!outRanges.IsEmpty && outRanges.Length < queries.Length)
            throw new ArgumentException("outRanges length must be 0 or >= queries.Length.", nameof(outRanges));

        if (_nativeQueryScratch.Length < queries.Length)
            _nativeQueryScratch = new NativePhysicsQuery[Math.Max(queries.Length, _nativeQueryScratch.Length * 2)];
        if (_nativeQueryRangeScratch.Length < queries.Length)
            _nativeQueryRangeScratch = new NativePhysicsQueryRange[Math.Max(queries.Length, _nativeQueryRangeScratch.Length * 2)];
        if (outHits.Length > _nativeQueryHitScratch.Length)
            _nativeQueryHitScratch = new NativePhysicsQueryHit[Math.Max(outHits.Length, _nativeQueryHitScratch.Length * 2)];

        for (int i = 0; i < queries.Length; ++i)
        {
            ref readonly Physics3DQueryDesc q = ref queries[i];
            Quaternion rot = q.Rotation == default ? Quaternion.Identity : q.Rotation;
            NativePhysicsBodyHandle ignoreNative = default;
            if (q.IgnoreBody.IsValid)
            {
                if (q.IgnoreBody.WorldId != _managedWorldId)
                    throw new ArgumentException($"Query[{i}].IgnoreBody belongs to another Physics3D world.");
                if (q.IgnoreBody.Slot < (uint)_entryCount)
                {
                    ref readonly BodyEntry ie = ref _entries[q.IgnoreBody.Slot];
                    if (ie.Occupied && ie.CreatedInNative && ie.Generation == q.IgnoreBody.Generation)
                        ignoreNative = ie.NativeHandle;
                }
            }
            _nativeQueryScratch[i] = new NativePhysicsQuery
            {
                StructSize = 120u,
                Kind = (uint)q.Kind,
                LayerMask = q.LayerMask,
                Flags = (uint)q.Flags,
                MaxHits = q.MaxHits,
                MaxDistance = q.MaxDistance,
                IgnoreBody = ignoreNative,
                IgnoreEntityGuid = NativeGuid.FromEntity(q.IgnoreEntity.Guid),
                IgnoreEntityGeneration = q.IgnoreEntity.Generation,
                OriginX = q.Origin.X,
                OriginY = q.Origin.Y,
                OriginZ = q.Origin.Z,
                DirX = q.Direction.X,
                DirY = q.Direction.Y,
                DirZ = q.Direction.Z,
                RotX = rot.X,
                RotY = rot.Y,
                RotZ = rot.Z,
                RotW = rot.W,
                ShapeParam0 = q.ShapeParams.X,
                ShapeParam1 = q.ShapeParams.Y,
                ShapeParam2 = q.ShapeParams.Z,
                Reserved = 0u,
            };
        }

        int hitCount = _bridge!.QueryBatch(
            _nativeQueryScratch.AsSpan(0, queries.Length),
            outHits.IsEmpty ? Span<NativePhysicsQueryHit>.Empty : _nativeQueryHitScratch.AsSpan(0, outHits.Length),
            _nativeQueryRangeScratch.AsSpan(0, queries.Length),
            out totalRequiredHits);

        if (!outRanges.IsEmpty)
        {
            for (int i = 0; i < queries.Length; ++i)
            {
                outRanges[i] = new Physics3DQueryRange(
                    (int)_nativeQueryRangeScratch[i].Offset, (int)_nativeQueryRangeScratch[i].Count);
            }
        }

        if (hitCount < 0) return -1;

        for (int i = 0; i < hitCount; ++i)
        {
            ref readonly NativePhysicsQueryHit nh = ref _nativeQueryHitScratch[i];
            outHits[i] = new Physics3DQueryHit(
                nh.QueryIndex,
                TranslateNativeHandle(nh.Body),
                new EntityRef(nh.EntityGuid.ToEntity(), nh.EntityGeneration),
                nh.ColliderId,
                nh.TagId,
                nh.SubShapeId,
                (nh.Flags & NativePhysicsConstants.QueryHitFlagIsTrigger) != 0u,
                nh.Distance,
                new Vector3(nh.PointX, nh.PointY, nh.PointZ),
                new Vector3(nh.NormalX, nh.NormalY, nh.NormalZ));
        }
        return hitCount;
    }

    public int Raycast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits)
    {
        if (query.Kind != Physics3DQueryKind.Raycast)
            throw new ArgumentException("Raycast requires Physics3DQueryKind.Raycast.", nameof(query));
        return ExecuteSingleQuery(in query, outHits, out requiredHits);
    }

    public bool TryRaycastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit)
    {
        if (query.Kind != Physics3DQueryKind.Raycast)
            throw new ArgumentException("TryRaycastClosest requires Physics3DQueryKind.Raycast.", nameof(query));
        Physics3DQueryDesc closest = query;
        closest.Flags |= Physics3DQueryFlags.ClosestOnly;
        Span<Physics3DQueryHit> one = stackalloc Physics3DQueryHit[1];
        int count = ExecuteSingleQuery(in closest, one, out _);
        if (count > 0)
        {
            hit = one[0];
            return true;
        }
        hit = default;
        return false;
    }

    public int Overlap(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits)
    {
        if (query.Kind is not (Physics3DQueryKind.OverlapSphere or Physics3DQueryKind.OverlapBox or Physics3DQueryKind.OverlapCapsule))
            throw new ArgumentException("Overlap requires an Overlap query kind.", nameof(query));
        return ExecuteSingleQuery(in query, outHits, out requiredHits);
    }

    public int ShapeCast(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits)
    {
        if (query.Kind is not (Physics3DQueryKind.ShapeCastSphere or Physics3DQueryKind.ShapeCastBox or Physics3DQueryKind.ShapeCastCapsule))
            throw new ArgumentException("ShapeCast requires a ShapeCast query kind.", nameof(query));
        return ExecuteSingleQuery(in query, outHits, out requiredHits);
    }

    public bool TryShapeCastClosest(in Physics3DQueryDesc query, out Physics3DQueryHit hit)
    {
        if (query.Kind is not (Physics3DQueryKind.ShapeCastSphere or Physics3DQueryKind.ShapeCastBox or Physics3DQueryKind.ShapeCastCapsule))
            throw new ArgumentException("TryShapeCastClosest requires a ShapeCast query kind.", nameof(query));
        Physics3DQueryDesc closest = query;
        closest.Flags |= Physics3DQueryFlags.ClosestOnly;
        Span<Physics3DQueryHit> one = stackalloc Physics3DQueryHit[1];
        int count = ExecuteSingleQuery(in closest, one, out _);
        if (count > 0)
        {
            hit = one[0];
            return true;
        }
        hit = default;
        return false;
    }

    private int ExecuteSingleQuery(in Physics3DQueryDesc query, Span<Physics3DQueryHit> outHits, out int requiredHits)
    {
        ReadOnlySpan<Physics3DQueryDesc> single = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref System.Runtime.CompilerServices.Unsafe.AsRef(in query), 1);
        return ExecuteQueries(single, outHits, Span<Physics3DQueryRange>.Empty, out requiredHits);
    }

    public bool TryGetBodyState(Physics3DBodyHandle handle, out Physics3DBodyState state)
    {
        if (IsEnabled && handle.WorldId == _managedWorldId && handle.Generation != 0u && handle.Slot < (uint)_entryCount)
        {
            ref readonly BodyEntry e = ref _entries[handle.Slot];
            if (e.Occupied && !e.PendingDestroy && e.Generation == handle.Generation)
            {
                state = e.CachedState;
                return true;
            }
        }
        state = default;
        return false;
    }

    public Physics3DWorldStats GetStats()
    {
        EnsureLive();
        NativePhysicsWorldStats s = _bridge!.GetStats();
        return new Physics3DWorldStats(
            s.LiveBodies, s.ActiveDynamicBodies, s.MaxBodies, s.TempAllocatorBytes, s.StepCount, _bridge.BoundaryCrossings);
    }

    public Physics3DDeterminismInfo GetDeterminismInfo()
    {
        EnsureLive();
        return _bridge!.GetDeterminismInfo();
    }

    public ulong ComputeStateDigest()
    {
        EnsureLive();
        if (_pendingCount > 0) FlushPendingCommands();
        return _bridge!.ComputeStateDigest();
    }

    public int SaveSnapshot(Span<byte> outBytes, out int requiredBytes)
    {
        EnsureLive();
        if (_pendingCount > 0) FlushPendingCommands();
        return _bridge!.SaveSnapshot(outBytes, out requiredBytes);
    }

    public bool TryRestoreSnapshot(ReadOnlySpan<byte> snapshot, out string? error)
    {
        EnsureLive();
        if (!_bridge!.TryRestoreSnapshot(snapshot, out error))
            return false;
        ClearPendingAndRefreshAfterRestore(snapshot);
        return true;
    }

    public void RestoreSnapshot(ReadOnlySpan<byte> snapshot)
    {
        if (!TryRestoreSnapshot(snapshot, out string? error))
            throw new InvalidOperationException($"Physics3D RestoreSnapshot failed: {error}");
    }

    private void ClearPendingAndRefreshAfterRestore(ReadOnlySpan<byte> snapshot)
    {
        // Reverse-undo uncommitted creates/destroys on managed handle tables (keeping Generation bumped so cancelled handles stay invalid).
        RollbackPendingCommands(0);
        _pendingCount = 0;
        _destroySlotsCount = 0;
        _retiredHandleCount = 0;
        _contactEventCount = 0;
        _triggerEventCount = 0;
        _jointBrokenEventCount = 0;
        for (int i = 0; i < _charEntryCount; ++i) _charEntries[i].HasPendingControl = false;
        for (int i = 0; i < _jointEntryCount; ++i) _jointEntries[i].HasPendingControl = false;
        for (int i = 0; i < _vehicleEntryCount; ++i) _vehicleEntries[i].HasPendingControl = false;

        // Realign managed monotonic tick counter with the APSN v1 header's lastTickIndex (offset 32, uint64 LE).
        if (snapshot.Length >= 40)
        {
            ulong restoredLastTick = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(snapshot.Slice(32, 8));
            if (_tickActive && !_steppedThisTick)
            {
                _monotonicStepTick = restoredLastTick + 1UL;
                _activeTickIndex = _monotonicStepTick;
            }
            else
            {
                _monotonicStepTick = restoredLastTick;
            }
        }

        // Refresh managed body, character, joint & vehicle cached states from native post-restore buffers.
        int count = _bridge!.ReadChanges(ref _nativeStateScratch);
        if (_changedStates.Length < count) _changedStates = new Physics3DBodyState[Math.Max(count, _changedStates.Length * 2)];
        int outBody = 0;
        for (int i = 0; i < count; ++i)
        {
            ref readonly NativePhysicsBodyState ns = ref _nativeStateScratch[i];
            int managedSlot = (ns.Handle.Slot < (uint)_nativeSlotToManaged.Length)
                ? _nativeSlotToManaged[ns.Handle.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _entryCount || !_entries[managedSlot].Occupied) continue;
            ref BodyEntry entry = ref _entries[managedSlot];
            var st = new Physics3DBodyState(
                new Physics3DBodyHandle(_managedWorldId, (uint)managedSlot, entry.Generation),
                new EntityRef(ns.EntityGuid.ToEntity(), ns.EntityGeneration),
                new Vector3(ns.PosX, ns.PosY, ns.PosZ),
                new Quaternion(ns.RotX, ns.RotY, ns.RotZ, ns.RotW),
                new Vector3(ns.LinVelX, ns.LinVelY, ns.LinVelZ),
                new Vector3(ns.AngVelX, ns.AngVelY, ns.AngVelZ),
                (Physics3DBodyStateFlags)ns.Flags);
            entry.CachedState = st;
            _changedStates[outBody++] = st;
        }
        _changedCount = outBody;

        RefreshCharacterStatesFromNative();
        RefreshVehicleStatesFromNative();
        RefreshJointStatesFromNative(events: null);
        _jointBrokenEventCount = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tickActive = false;
        _activeWorld = null;
        _activeEvents = null;
        _bridge?.Dispose();
        _bridge = null;
    }

    private void StepAndSync(IWorldView world, IEventBus? events, float fixedDt, ulong tickIndex)
    {
        EnsureLive();
        FlushPendingCommands();
        FlushPendingCharacterControls();
        FlushPendingJointControls();
        FlushPendingVehicleControls();
        _bridge!.Step(fixedDt, tickIndex);
        RefreshManagedCachesAfterStep(world, events);
    }

    private void RefreshManagedCachesAfterStep(IWorldView? world, IEventBus? events)
    {
        int count = _bridge!.ReadChanges(ref _nativeStateScratch);
        int charCount = _charEntryCount > 0 ? _bridge.ReadCharacterStates(ref _nativeCharStateScratch) : 0;
        if (_changedStates.Length < count) _changedStates = new Physics3DBodyState[Math.Max(count, _changedStates.Length * 2)];
        if (_lastCharacterStates.Length < charCount)
            _lastCharacterStates = new Physics3DCharacterState[Math.Max(charCount, _lastCharacterStates.Length * 2)];
        if (world is not null)
        {
            int neededSync = count + charCount;
            if (_syncGuids.Length < neededSync)
            {
                int next = Math.Max(neededSync, _syncGuids.Length * 2);
                _syncGuids = new EntityGuid[next];
                _syncTransforms = new TransformData[next];
            }
        }

        int outBody = 0;
        int candCount = 0;
        for (int i = 0; i < count; ++i)
        {
            ref readonly NativePhysicsBodyState ns = ref _nativeStateScratch[i];
            int managedSlot = (ns.Handle.Slot < (uint)_nativeSlotToManaged.Length)
                ? _nativeSlotToManaged[ns.Handle.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _entryCount || !_entries[managedSlot].Occupied) continue;

            ref BodyEntry entry = ref _entries[managedSlot];
            var handle = new Physics3DBodyHandle(_managedWorldId, (uint)managedSlot, entry.Generation);
            var entity = new EntityRef(ns.EntityGuid.ToEntity(), ns.EntityGeneration);
            var pos = new Vector3(ns.PosX, ns.PosY, ns.PosZ);
            var rot = new Quaternion(ns.RotX, ns.RotY, ns.RotZ, ns.RotW);
            var linVel = new Vector3(ns.LinVelX, ns.LinVelY, ns.LinVelZ);
            var angVel = new Vector3(ns.AngVelX, ns.AngVelY, ns.AngVelZ);
            var flags = (Physics3DBodyStateFlags)ns.Flags;

            var state = new Physics3DBodyState(handle, entity, pos, rot, linVel, angVel, flags);
            entry.CachedState = state;
            _changedStates[outBody++] = state;

            if (world is not null && entry.SyncTransformToWorld && !entity.Guid.IsNil)
            {
                EnsureSyncCandidateScratch(candCount + 1);
                _syncCandidates[candCount++] = new SyncCandidate
                {
                    Entity = entity,
                    Pos = pos,
                    Rot = rot,
                    LocalScale = entry.LocalScale,
                    Slot = managedSlot,
                    Kind = 0,
                };
            }
        }
        _changedCount = outBody;

        int outCharIdx = 0;
        for (int i = 0; i < charCount; ++i)
        {
            ref readonly NativePhysicsCharacterState ns = ref _nativeCharStateScratch[i];
            int managedSlot = (ns.Character.Slot < (uint)_nativeCharSlotToManaged.Length)
                ? _nativeCharSlotToManaged[ns.Character.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _charEntryCount || !_charEntries[managedSlot].Occupied) continue;

            ref CharacterEntry ce = ref _charEntries[managedSlot];
            Physics3DCharacterState st = BuildManagedCharacterState(managedSlot, ce.Generation, in ns);
            ce.CachedState = st;
            _lastCharacterStates[outCharIdx++] = st;

            if (world is not null && ce.SyncTransformToWorld && !st.Entity.Guid.IsNil)
            {
                EnsureSyncCandidateScratch(candCount + 1);
                _syncCandidates[candCount++] = new SyncCandidate
                {
                    Entity = st.Entity,
                    Pos = st.Position,
                    Rot = st.Rotation,
                    LocalScale = ce.LocalScale,
                    Slot = managedSlot,
                    Kind = 1,
                };
            }
        }
        _lastCharacterStateCount = outCharIdx;

        if (world is not null && candCount > 0)
        {
            // Batch-fetch binding state only for candidates created during OnFixedTick (steady-state roots reuse BeginTick cache).
            int uncachedCount = 0;
            for (int i = 0; i < candCount; ++i)
            {
                ref readonly SyncCandidate c = ref _syncCandidates[i];
                ulong cachedTick = c.Kind == 0 ? _entries[c.Slot].CachedBindingTick : _charEntries[c.Slot].CachedBindingTick;
                if (cachedTick == _activeTickIndex) continue;
                EnsureBindingQueryScratch(uncachedCount + 1);
                _bindingQueryGuids[uncachedCount] = c.Entity.Guid;
                _bindingQuerySlots[uncachedCount] = c.Slot;
                _bindingQueryKinds[uncachedCount] = c.Kind;
                uncachedCount++;
            }
            if (uncachedCount > 0)
            {
                world.GetEntityBindingStates(
                    _bindingQueryGuids.AsSpan(0, uncachedCount), _bindingQueryStates.AsSpan(0, uncachedCount));
                for (int i = 0; i < uncachedCount; ++i)
                {
                    int slot = _bindingQuerySlots[i];
                    ref readonly EntityBindingState st = ref _bindingQueryStates[i];
                    if (_bindingQueryKinds[i] == 0)
                    {
                        ref BodyEntry e = ref _entries[slot];
                        if (e.BindingState == EcsBindingState.PendingObserve &&
                            st.Exists && st.Generation == e.BoundEntity.Generation)
                        {
                            e.BindingState = EcsBindingState.BoundLive;
                            e.BoundWorld = world;
                        }
                        e.CachedBinding = st;
                        e.CachedBindingTick = _activeTickIndex;
                    }
                    else
                    {
                        ref CharacterEntry ce = ref _charEntries[slot];
                        if (ce.BindingState == EcsBindingState.PendingObserve &&
                            st.Exists && st.Generation == ce.BoundEntity.Generation)
                        {
                            ce.BindingState = EcsBindingState.BoundLive;
                            ce.BoundWorld = world;
                        }
                        ce.CachedBinding = st;
                        ce.CachedBindingTick = _activeTickIndex;
                    }
                }
            }

            int rootSyncCount = 0;
            int parentedCount = 0;
            for (int i = 0; i < candCount; ++i)
            {
                ref readonly SyncCandidate c = ref _syncCandidates[i];
                EntityBindingState st = c.Kind == 0 ? _entries[c.Slot].CachedBinding : _charEntries[c.Slot].CachedBinding;
                if (!st.Exists || (c.Entity.Generation != 0UL && st.Generation != c.Entity.Generation))
                {
                    continue;
                }
                if (!st.HasParent)
                {
                    _syncGuids[rootSyncCount] = c.Entity.Guid;
                    _syncTransforms[rootSyncCount] = new TransformData(
                        c.Pos, Physics3DMath.QuaternionToAdr0050Euler(c.Rot), c.LocalScale);
                    rootSyncCount++;
                }
                else
                {
                    if (parentedCount == _deferredParentedIndices.Length)
                        Array.Resize(ref _deferredParentedIndices, _deferredParentedIndices.Length * 2);
                    _deferredParentedIndices[parentedCount++] = i;
                }
            }

            if (rootSyncCount > 0)
            {
                world.SetTransforms(_syncGuids.AsSpan(0, rootSyncCount), _syncTransforms.AsSpan(0, rootSyncCount));
            }

            // Re-query parent world matrices in one batch AFTER root transforms commit so moving/reparented parents stay exact.
            if (parentedCount > 0)
            {
                EnsureBindingQueryScratch(parentedCount);
                for (int i = 0; i < parentedCount; ++i)
                {
                    _bindingQueryGuids[i] = _syncCandidates[_deferredParentedIndices[i]].Entity.Guid;
                }
                world.GetEntityBindingStates(
                    _bindingQueryGuids.AsSpan(0, parentedCount), _bindingQueryStates.AsSpan(0, parentedCount));

                int childSyncCount = 0;
                for (int i = 0; i < parentedCount; ++i)
                {
                    ref readonly SyncCandidate c = ref _syncCandidates[_deferredParentedIndices[i]];
                    ref readonly EntityBindingState st = ref _bindingQueryStates[i];
                    if (!st.Exists || (c.Entity.Generation != 0UL && st.Generation != c.Entity.Generation))
                    {
                        continue;
                    }
                    _syncGuids[childSyncCount] = c.Entity.Guid;
                    if (st.HasParent && st.HasParentWorldMatrix)
                    {
                        Physics3DTransformMath.TryWorldPoseToParentLocal(
                            c.Pos, c.Rot, in st.ParentWorldMatrix, c.LocalScale, out _syncTransforms[childSyncCount]);
                    }
                    else
                    {
                        _syncTransforms[childSyncCount] = new TransformData(
                            c.Pos, Physics3DMath.QuaternionToAdr0050Euler(c.Rot), c.LocalScale);
                    }
                    childSyncCount++;
                }
                if (childSyncCount > 0)
                {
                    world.SetTransforms(_syncGuids.AsSpan(0, childSyncCount), _syncTransforms.AsSpan(0, childSyncCount));
                }
            }
        }

        // Refresh vehicles & writeback synced child visual wheels and ragdoll limbs AFTER parent chassis transforms are updated.
        RefreshVehicleStatesFromNative();
        if (world is not null)
        {
            SyncSecondaryVisualTransforms(world);
        }

        // Read deterministic Contact & Trigger events and publish pure-unmanaged structs onto IEventBus (Spec 0348 R4 / ADR 0382 D4).
        int eventCount = _bridge.ReadEvents(ref _nativeEventScratch);
        _contactEventCount = 0;
        _triggerEventCount = 0;
        bool canPublish = events is not null && !ReferenceEquals(events, EmptyEventBus.Instance);

        for (int i = 0; i < eventCount; ++i)
        {
            ref readonly NativePhysicsEvent ne = ref _nativeEventScratch[i];
            Physics3DBodyHandle hA = TranslateNativeHandle(ne.BodyA);
            Physics3DBodyHandle hB = TranslateNativeHandle(ne.BodyB);
            var entA = new EntityRef(ne.EntityAGuid.ToEntity(), ne.EntityAGeneration);
            var entB = new EntityRef(ne.EntityBGuid.ToEntity(), ne.EntityBGeneration);

            if (ne.Kind is NativePhysicsConstants.EventContactEnter or NativePhysicsConstants.EventContactStay or NativePhysicsConstants.EventContactExit)
            {
                Physics3DEventPhase phase = ne.Kind == NativePhysicsConstants.EventContactEnter
                    ? Physics3DEventPhase.Enter
                    : (ne.Kind == NativePhysicsConstants.EventContactStay ? Physics3DEventPhase.Stay : Physics3DEventPhase.Exit);
                var ev = new PhysicsContactEvent(
                    phase, hA, hB, entA, entB, ne.TagIdA, ne.TagIdB, ne.ColliderIdA, ne.ColliderIdB,
                    new Vector3(ne.ContactPointX, ne.ContactPointY, ne.ContactPointZ),
                    new Vector3(ne.ContactNormalX, ne.ContactNormalY, ne.ContactNormalZ),
                    ne.PenetrationDepth, ne.NormalImpulse);
                if (_contactEventCount == _contactEvents.Length) Array.Resize(ref _contactEvents, _contactEvents.Length * 2);
                _contactEvents[_contactEventCount++] = ev;
                if (canPublish) events!.Publish(in ev);
            }
            else if (ne.Kind is NativePhysicsConstants.EventTriggerEnter or NativePhysicsConstants.EventTriggerStay or NativePhysicsConstants.EventTriggerExit)
            {
                Physics3DEventPhase phase = ne.Kind == NativePhysicsConstants.EventTriggerEnter
                    ? Physics3DEventPhase.Enter
                    : (ne.Kind == NativePhysicsConstants.EventTriggerStay ? Physics3DEventPhase.Stay : Physics3DEventPhase.Exit);
                var ev = new PhysicsTriggerEvent(
                    phase, hA, hB, entA, entB, ne.TagIdA, ne.TagIdB, ne.ColliderIdA, ne.ColliderIdB);
                if (_triggerEventCount == _triggerEvents.Length) Array.Resize(ref _triggerEvents, _triggerEvents.Length * 2);
                _triggerEvents[_triggerEventCount++] = ev;
                if (canPublish) events!.Publish(in ev);
            }
        }

        // Retired handles are only needed through this step's Exit event translation.
        _retiredHandleCount = 0;

        // Read handle-sorted joint states and emit PhysicsJointBrokenEvent onto IEventBus (0 B/tick; ADR 0390 D2-D3).
        RefreshJointStatesFromNative(canPublish ? events : null);
    }

    private void RollbackPendingCommands(int fromIndex)
    {
        for (int i = _pendingCount - 1; i >= fromIndex; --i)
        {
            ref readonly PendingCommand pc = ref _pending[i];
            int slot = (int)pc.ManagedSlot;
            if ((uint)slot >= (uint)_entryCount) continue;
            ref BodyEntry e = ref _entries[slot];
            if (e.Generation != pc.ManagedGeneration) continue;

            if (pc.Kind == NativePhysicsConstants.CmdDestroyBody)
            {
                e.PendingDestroy = false;
            }
            else if (pc.Kind == NativePhysicsConstants.CmdCreateBody || pc.Kind == NativePhysicsConstants.CmdCreateBoxBody)
            {
                if (!e.CreatedInNative && e.Occupied)
                {
                    e.Occupied = false;
                    e.PendingDestroy = false;
                    e.BindingState = EcsBindingState.Unbound;
                    e.BoundWorld = null;
                    e.CachedBindingTick = 0UL;
                    e.NativeHandle = default;
                    e.CachedState = default;
                    if (_freeSlotCount == _freeSlots.Length) Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
                    _freeSlots[_freeSlotCount++] = slot;
                }
            }
        }
    }

    private void FinalizeDestroyedSlots()
    {
        for (int i = 0; i < _destroySlotsCount; ++i)
        {
            int slot = _destroySlotsScratch[i];
            ref BodyEntry e = ref _entries[slot];
            if (e.CreatedInNative)
            {
                // Preserve (nativeHandle -> old managedHandle) through end-of-step Exit event translation.
                if (_retiredHandleCount == _retiredHandles.Length)
                    Array.Resize(ref _retiredHandles, _retiredHandles.Length * 2);
                _retiredHandles[_retiredHandleCount++] = new RetiredHandleEntry
                {
                    NativeHandle = e.NativeHandle,
                    ManagedHandle = new Physics3DBodyHandle(_managedWorldId, (uint)slot, e.Generation),
                };
                if (e.NativeHandle.Slot < (uint)_nativeSlotToManaged.Length &&
                    _nativeSlotToManaged[e.NativeHandle.Slot] == slot)
                {
                    _nativeSlotToManaged[e.NativeHandle.Slot] = -1;
                }
            }
            e.Occupied = false;
            e.PendingDestroy = false;
            e.CreatedInNative = false;
            e.BindingState = EcsBindingState.Unbound;
            e.BoundWorld = null;
            e.CachedBindingTick = 0UL;
            e.NativeHandle = default;
            var destroyedBody = new Physics3DBodyHandle(_managedWorldId, (uint)slot, e.Generation);
            DetachManagedVehiclesForBody(destroyedBody);
            DetachManagedJointsForBody(destroyedBody);
            if (_freeSlotCount == _freeSlots.Length) Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
            _freeSlots[_freeSlotCount++] = slot;
        }
        _destroySlotsCount = 0;
    }

    private void FlushPendingCommands()
    {
        if (_pendingCount == 0) return;

        // Flush in contiguous slices; only splits when an operation targets a body created earlier in the same tick.
        int cursor = 0;
        int committedCursor = 0;
        _destroySlotsCount = 0;
        try
        {
            while (cursor < _pendingCount)
            {
                int sliceStart = cursor;
                int sliceCount = 0;
                bool hasCreates = false;
                while (cursor < _pendingCount)
                {
                    ref PendingCommand pc = ref _pending[cursor];
                    bool isCreate = pc.Kind == NativePhysicsConstants.CmdCreateBody || pc.Kind == NativePhysicsConstants.CmdCreateBoxBody;
                    if (!isCreate && !_entries[pc.ManagedSlot].CreatedInNative)
                    {
                        break;
                    }
                    EnsureFlushScratch(sliceCount + 1);
                    NativePhysicsCommandV3 nativeCmd = pc.NativeCmd;
                    if (!isCreate)
                    {
                        nativeCmd.Handle = _entries[pc.ManagedSlot].NativeHandle;
                    }
                    else
                    {
                        hasCreates = true;
                    }
                    _flushCmdV3Scratch[sliceCount] = nativeCmd;
                    _flushPendingIdxScratch[sliceCount] = cursor;
                    sliceCount++;
                    cursor++;
                }

                if (sliceCount == 0)
                {
                    throw new InvalidOperationException("Physics3D command targets a body handle that was never created.");
                }

                if (_bridge!.SupportsP2)
                {
                    _bridge.ApplyCommandsV3(
                        _flushCmdV3Scratch.AsSpan(0, sliceCount),
                        hasCreates ? _flushHandleScratch.AsSpan(0, sliceCount) : Span<NativePhysicsBodyHandle>.Empty);
                }
                else
                {
                    for (int i = 0; i < sliceCount; ++i)
                    {
                        _flushCmdV2Scratch[i] = DowngradeToV2(in _flushCmdV3Scratch[i]);
                    }
                    _bridge.ApplyCommandsV2(
                        _flushCmdV2Scratch.AsSpan(0, sliceCount),
                        hasCreates ? _flushHandleScratch.AsSpan(0, sliceCount) : Span<NativePhysicsBodyHandle>.Empty);
                }

                for (int i = 0; i < sliceCount; ++i)
                {
                    ref PendingCommand pc = ref _pending[_flushPendingIdxScratch[i]];
                    bool isCreate = pc.Kind == NativePhysicsConstants.CmdCreateBody || pc.Kind == NativePhysicsConstants.CmdCreateBoxBody;
                    if (isCreate)
                    {
                        NativePhysicsBodyHandle nh = _flushHandleScratch[i];
                        ref BodyEntry e = ref _entries[pc.ManagedSlot];
                        e.NativeHandle = nh;
                        e.CreatedInNative = true;
                        EnsureNativeSlotMap((int)nh.Slot + 1);
                        _nativeSlotToManaged[nh.Slot] = (int)pc.ManagedSlot;
                    }
                    else if (pc.Kind == NativePhysicsConstants.CmdDestroyBody)
                    {
                        if (_destroySlotsCount == _destroySlotsScratch.Length)
                            Array.Resize(ref _destroySlotsScratch, _destroySlotsScratch.Length * 2);
                        _destroySlotsScratch[_destroySlotsCount++] = (int)pc.ManagedSlot;
                    }
                }
                committedCursor = sliceStart + sliceCount;
            }

            FinalizeDestroyedSlots();
        }
        catch
        {
            FinalizeDestroyedSlots();
            RollbackPendingCommands(committedCursor);
            throw;
        }
        finally
        {
            _pendingCount = 0;
            _destroySlotsCount = 0;
        }
    }

    private Physics3DBodyHandle TranslateNativeHandle(NativePhysicsBodyHandle nh)
    {
        if (nh.Slot < (uint)_nativeSlotToManaged.Length)
        {
            int managedSlot = _nativeSlotToManaged[nh.Slot];
            if (managedSlot >= 0 && managedSlot < _entryCount)
            {
                ref readonly BodyEntry entry = ref _entries[managedSlot];
                if (entry.Occupied && entry.CreatedInNative &&
                    entry.NativeHandle.Slot == nh.Slot && entry.NativeHandle.Generation == nh.Generation)
                {
                    return new Physics3DBodyHandle(_managedWorldId, (uint)managedSlot, entry.Generation);
                }
            }
        }
        for (int i = 0; i < _retiredHandleCount; ++i)
        {
            ref readonly RetiredHandleEntry r = ref _retiredHandles[i];
            if (r.NativeHandle.Slot == nh.Slot && r.NativeHandle.Generation == nh.Generation)
                return r.ManagedHandle;
        }
        if (nh.WorldId != 0u && nh.Generation != 0u)
        {
            for (int i = 0; i < _charEntryCount; ++i)
            {
                ref readonly CharacterEntry ce = ref _charEntries[i];
                if (ce.Occupied && ce.CachedState.InnerBody.Slot == nh.Slot && ce.CachedState.InnerBody.Generation == nh.Generation)
                    return ce.CachedState.InnerBody;
            }
        }
        return default;
    }

    private void FlushPendingCharacterControls()
    {
        if (_charEntryCount == 0) return;
        int count = 0;
        for (int i = 0; i < _charEntryCount; ++i)
        {
            ref CharacterEntry ce = ref _charEntries[i];
            if (!ce.Occupied || !ce.HasPendingControl) continue;
            if (count == _flushCharControlScratch.Length)
                Array.Resize(ref _flushCharControlScratch, _flushCharControlScratch.Length * 2);
            _flushCharControlScratch[count++] = ce.PendingControl;
            ce.HasPendingControl = false;
        }
        if (count > 0)
        {
            _bridge!.SetCharacterControls(_flushCharControlScratch.AsSpan(0, count));
        }
    }

    private void RefreshCharacterStatesFromNative()
    {
        if (_bridge is null || !_bridge.SupportsP3 || _charEntryCount == 0)
        {
            _lastCharacterStateCount = 0;
            return;
        }
        int charCount = _bridge.ReadCharacterStates(ref _nativeCharStateScratch);
        if (_lastCharacterStates.Length < charCount)
            _lastCharacterStates = new Physics3DCharacterState[Math.Max(charCount, _lastCharacterStates.Length * 2)];
        int outIdx = 0;
        for (int i = 0; i < charCount; ++i)
        {
            ref readonly NativePhysicsCharacterState ns = ref _nativeCharStateScratch[i];
            int managedSlot = (ns.Character.Slot < (uint)_nativeCharSlotToManaged.Length)
                ? _nativeCharSlotToManaged[ns.Character.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _charEntryCount || !_charEntries[managedSlot].Occupied) continue;
            ref CharacterEntry ce = ref _charEntries[managedSlot];
            Physics3DCharacterState st = BuildManagedCharacterState(managedSlot, ce.Generation, in ns);
            ce.CachedState = st;
            _lastCharacterStates[outIdx++] = st;
        }
        _lastCharacterStateCount = outIdx;
    }

    private Physics3DCharacterState BuildManagedCharacterState(
        int managedSlot,
        uint generation,
        in NativePhysicsCharacterState ns) => new(
        new Physics3DCharacterHandle(_managedWorldId, (uint)managedSlot, generation),
        new EntityRef(ns.Entity.ToEntity(), ns.EntityGeneration),
        ns.InnerBody.Generation != 0u ? new Physics3DBodyHandle(ns.InnerBody.WorldId, ns.InnerBody.Slot, ns.InnerBody.Generation) : default,
        new Vector3(ns.PosX, ns.PosY, ns.PosZ),
        new Quaternion(ns.RotX, ns.RotY, ns.RotZ, ns.RotW),
        new Vector3(ns.LinVelX, ns.LinVelY, ns.LinVelZ),
        new Vector3(ns.ActualDispX, ns.ActualDispY, ns.ActualDispZ),
        new Vector3(ns.GroundPosX, ns.GroundPosY, ns.GroundPosZ),
        new Vector3(ns.GroundNormX, ns.GroundNormY, ns.GroundNormZ),
        new Vector3(ns.GroundVelX, ns.GroundVelY, ns.GroundVelZ),
        TranslateNativeHandle(ns.GroundBody),
        new EntityRef(ns.GroundEntity.ToEntity(), ns.GroundEntityGeneration),
        (Physics3DCharacterGroundState)ns.GroundState,
        (Physics3DCharacterStateFlags)ns.Flags);

    private int AllocateCharacterSlot()
    {
        if (_freeCharSlotCount > 0) return _freeCharSlots[--_freeCharSlotCount];
        if (_charEntryCount == _charEntries.Length) Array.Resize(ref _charEntries, _charEntries.Length * 2);
        return _charEntryCount++;
    }

    private void EnsureNativeCharSlotMap(int needed)
    {
        if (_nativeCharSlotToManaged.Length >= needed) return;
        int oldLen = _nativeCharSlotToManaged.Length;
        int next = Math.Max(needed, oldLen * 2);
        Array.Resize(ref _nativeCharSlotToManaged, next);
        Array.Fill(_nativeCharSlotToManaged, -1, oldLen, next - oldLen);
    }

    private ref CharacterEntry ResolveValidCharacter(Physics3DCharacterHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_charEntryCount)
            throw new ArgumentException($"Invalid or stale Physics3DCharacterHandle ({handle}).", nameof(handle));
        ref CharacterEntry ce = ref _charEntries[handle.Slot];
        if (!ce.Occupied || ce.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DCharacterHandle ({handle}).", nameof(handle));
        return ref ce;
    }

    private void FlushPendingJointControls()
    {
        if (_jointEntryCount == 0) return;
        int count = 0;
        for (int i = 0; i < _jointEntryCount; ++i)
        {
            ref JointEntry je = ref _jointEntries[i];
            if (!je.Occupied || !je.HasPendingControl) continue;
            if (count == _flushJointControlScratch.Length)
                Array.Resize(ref _flushJointControlScratch, _flushJointControlScratch.Length * 2);
            _flushJointControlScratch[count++] = je.PendingControl;
            je.HasPendingControl = false;
        }
        if (count > 0)
        {
            _bridge!.SetJointControls(_flushJointControlScratch.AsSpan(0, count));
        }
    }

    private void RefreshJointStatesFromNative(IEventBus? events)
    {
        _jointBrokenEventCount = 0;
        if (_bridge is null || !_bridge.SupportsP4A || _jointEntryCount == 0)
        {
            _lastJointStateCount = 0;
            return;
        }
        int jointCount = _bridge.ReadJointStates(ref _nativeJointStateScratch);
        if (_lastJointStates.Length < jointCount)
            _lastJointStates = new Physics3DJointState[Math.Max(jointCount, _lastJointStates.Length * 2)];
        int outIdx = 0;
        for (int i = 0; i < jointCount; ++i)
        {
            ref readonly NativePhysicsJointState ns = ref _nativeJointStateScratch[i];
            int managedSlot = (ns.Joint.Slot < (uint)_nativeJointSlotToManaged.Length)
                ? _nativeJointSlotToManaged[ns.Joint.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _jointEntryCount || !_jointEntries[managedSlot].Occupied) continue;

            ref JointEntry je = ref _jointEntries[managedSlot];
            var handle = new Physics3DJointHandle(_managedWorldId, (uint)managedSlot, je.Generation);
            var st = new Physics3DJointState(
                handle,
                (Physics3DJointKind)ns.Kind,
                (Physics3DJointStateFlags)ns.Flags,
                ns.TagId,
                TranslateNativeHandle(ns.BodyA),
                TranslateNativeHandle(ns.BodyB),
                new EntityRef(ns.EntityA.ToEntity(), ns.EntityAGeneration),
                new EntityRef(ns.EntityB.ToEntity(), ns.EntityBGeneration),
                ns.CurrentAngle,
                ns.CurrentDistance,
                ns.AppliedForce,
                ns.AppliedTorque);
            je.CachedState = st;
            _lastJointStates[outIdx++] = st;

            if (st.JustBroke)
            {
                var ev = new PhysicsJointBrokenEvent(
                    st.Joint, st.Kind, st.EntityA, st.EntityB, st.TagId, st.AppliedForce, st.AppliedTorque);
                if (_jointBrokenEventCount == _jointBrokenEvents.Length)
                    Array.Resize(ref _jointBrokenEvents, _jointBrokenEvents.Length * 2);
                _jointBrokenEvents[_jointBrokenEventCount++] = ev;
                if (events is not null) events.Publish(in ev);
            }
        }
        _lastJointStateCount = outIdx;
    }

    private void ReleaseManagedJointSlot(int slot, NativePhysicsJointHandle native)
    {
        if (native.Slot < (uint)_nativeJointSlotToManaged.Length && _nativeJointSlotToManaged[native.Slot] == slot)
            _nativeJointSlotToManaged[native.Slot] = -1;
        ref JointEntry je = ref _jointEntries[slot];
        je.Occupied = false;
        je.HasPendingControl = false;
        je.BodyA = default;
        je.BodyB = default;
        je.NativeHandle = default;
        if (_freeJointSlotCount == _freeJointSlots.Length)
            Array.Resize(ref _freeJointSlots, _freeJointSlots.Length * 2);
        _freeJointSlots[_freeJointSlotCount++] = slot;
    }

    private void DetachManagedJointsForBody(Physics3DBodyHandle body)
    {
        for (int i = 0; i < _jointEntryCount; ++i)
        {
            if (!_jointEntries[i].Occupied) continue;
            if (_jointEntries[i].BodyA == body || _jointEntries[i].BodyB == body)
            {
                ReleaseManagedJointSlot(i, _jointEntries[i].NativeHandle);
            }
        }
    }

    private int AllocateJointSlot()
    {
        if (_freeJointSlotCount > 0) return _freeJointSlots[--_freeJointSlotCount];
        if (_jointEntryCount == _jointEntries.Length) Array.Resize(ref _jointEntries, _jointEntryCount * 2);
        return _jointEntryCount++;
    }

    private void EnsureNativeJointSlotMap(int needed)
    {
        if (_nativeJointSlotToManaged.Length >= needed) return;
        int oldLen = _nativeJointSlotToManaged.Length;
        int next = Math.Max(needed, oldLen * 2);
        Array.Resize(ref _nativeJointSlotToManaged, next);
        Array.Fill(_nativeJointSlotToManaged, -1, oldLen, next - oldLen);
    }

    private ref JointEntry ResolveValidJoint(Physics3DJointHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_jointEntryCount)
            throw new ArgumentException($"Invalid or stale Physics3DJointHandle ({handle}).", nameof(handle));
        ref JointEntry je = ref _jointEntries[handle.Slot];
        if (!je.Occupied || je.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DJointHandle ({handle}).", nameof(handle));
        return ref je;
    }

    private void FlushPendingVehicleControls()
    {
        if (_vehicleEntryCount == 0) return;
        int count = 0;
        for (int i = 0; i < _vehicleEntryCount; ++i)
        {
            ref VehicleEntry ve = ref _vehicleEntries[i];
            if (!ve.Occupied || !ve.HasPendingControl) continue;
            if (count == _flushVehicleControlScratch.Length)
                Array.Resize(ref _flushVehicleControlScratch, _flushVehicleControlScratch.Length * 2);
            _flushVehicleControlScratch[count++] = ve.PendingControl;
            ve.HasPendingControl = false;
        }
        if (count > 0)
        {
            _bridge!.SetVehicleControls(_flushVehicleControlScratch.AsSpan(0, count));
        }
    }

    private void RefreshVehicleStatesFromNative()
    {
        if (_bridge is null || !_bridge.SupportsP4B || _vehicleEntryCount == 0)
        {
            _lastVehicleStateCount = 0;
            return;
        }
        int vehCount = _bridge.ReadVehicleStates(ref _nativeVehicleStateScratch);
        if (_lastVehicleStates.Length < vehCount)
            _lastVehicleStates = new Physics3DVehicleState[Math.Max(vehCount, _lastVehicleStates.Length * 2)];
        int outIdx = 0;
        for (int i = 0; i < vehCount; ++i)
        {
            ref readonly NativePhysicsVehicleState ns = ref _nativeVehicleStateScratch[i];
            int managedSlot = (ns.Vehicle.Slot < (uint)_nativeVehicleSlotToManaged.Length)
                ? _nativeVehicleSlotToManaged[ns.Vehicle.Slot]
                : -1;
            if (managedSlot < 0 || managedSlot >= _vehicleEntryCount || !_vehicleEntries[managedSlot].Occupied) continue;

            ref VehicleEntry ve = ref _vehicleEntries[managedSlot];
            var handle = new Physics3DVehicleHandle(_managedWorldId, (uint)managedSlot, ve.Generation);
            var st = new Physics3DVehicleState(
                handle,
                TranslateNativeHandle(ns.ChassisBody),
                new EntityRef(ns.ChassisEntity.ToEntity(), ns.ChassisEntityGeneration),
                ns.TagId,
                ns.WheelCount,
                ns.GroundedWheelCount,
                ns.SpeedMetersPerSecond,
                ns.ForwardSpeedMetersPerSecond,
                ns.EngineRpm,
                ns.CurrentGear,
                (Physics3DVehicleStateFlags)ns.Flags);
            ve.CachedState = st;
            _lastVehicleStates[outIdx++] = st;
        }
        _lastVehicleStateCount = outIdx;
    }

    private void SyncSecondaryVisualTransforms(IWorldView world)
    {
        if (_bridge is null || !_bridge.SupportsP4B) return;
        int candCount = 0;

        for (int i = 0; i < _vehicleEntryCount; ++i)
        {
            ref readonly VehicleEntry ve = ref _vehicleEntries[i];
            if (!ve.Occupied || !ve.HasAnySyncedWheel || ve.WheelCount <= 0) continue;
            if (_nativeVehicleWheelStateScratch.Length < ve.WheelCount)
                _nativeVehicleWheelStateScratch = new NativePhysicsVehicleWheelState[Math.Max(ve.WheelCount, 16)];
            int wCount = _bridge.ReadVehicleWheelStates(
                ve.NativeHandle, _nativeVehicleWheelStateScratch.AsSpan(0, ve.WheelCount), out _);
            for (int wi = 0; wi < wCount && wi < ve.WheelCount; ++wi)
            {
                if (!ve.SyncWheelFlags[wi]) continue;
                ref readonly NativePhysicsVehicleWheelState ws = ref _nativeVehicleWheelStateScratch[wi];
                EntityGuid guid = ws.VisualEntity.ToEntity();
                if (guid.IsNil) continue;
                EnsureSyncCandidateScratch(candCount + 1);
                _syncCandidates[candCount++] = new SyncCandidate
                {
                    Entity = new EntityRef(guid, ws.VisualEntityGeneration),
                    Pos = new Vector3(ws.WorldPosX, ws.WorldPosY, ws.WorldPosZ),
                    Rot = new Quaternion(ws.WorldRotX, ws.WorldRotY, ws.WorldRotZ, ws.WorldRotW),
                    LocalScale = ve.WheelLocalScales[wi],
                    Kind = 2,
                };
            }
        }

        for (int i = 0; i < _ragdollEntryCount; ++i)
        {
            ref readonly RagdollEntry re = ref _ragdollEntries[i];
            if (!re.Occupied || !re.HasAnySyncedPart || re.PartCount <= 0) continue;
            if (_nativeRagdollPartStateScratch.Length < re.PartCount)
                _nativeRagdollPartStateScratch = new NativePhysicsRagdollPartState[Math.Max(re.PartCount, 64)];
            int pCount = _bridge.ReadRagdollPoses(
                re.NativeHandle, _nativeRagdollPartStateScratch.AsSpan(0, re.PartCount), out _);
            for (int pi = 0; pi < pCount && pi < re.PartCount; ++pi)
            {
                if (!re.SyncPartFlags[pi]) continue;
                ref readonly NativePhysicsRagdollPartState ps = ref _nativeRagdollPartStateScratch[pi];
                if ((ps.Flags & 2u) == 0u) continue;
                EntityGuid guid = ps.Entity.ToEntity();
                if (guid.IsNil) continue;
                EnsureSyncCandidateScratch(candCount + 1);
                _syncCandidates[candCount++] = new SyncCandidate
                {
                    Entity = new EntityRef(guid, ps.EntityGeneration),
                    Pos = new Vector3(ps.PosX, ps.PosY, ps.PosZ),
                    Rot = new Quaternion(ps.RotX, ps.RotY, ps.RotZ, ps.RotW),
                    LocalScale = re.PartLocalScales[pi],
                    Kind = 2,
                };
            }
        }

        if (candCount == 0) return;

        EnsureBindingQueryScratch(candCount);
        for (int i = 0; i < candCount; ++i) _bindingQueryGuids[i] = _syncCandidates[i].Entity.Guid;
        world.GetEntityBindingStates(_bindingQueryGuids.AsSpan(0, candCount), _bindingQueryStates.AsSpan(0, candCount));

        if (_syncGuids.Length < candCount)
        {
            int next = Math.Max(candCount, _syncGuids.Length * 2);
            _syncGuids = new EntityGuid[next];
            _syncTransforms = new TransformData[next];
        }
        int secCount = 0;
        for (int i = 0; i < candCount; ++i)
        {
            ref readonly SyncCandidate c = ref _syncCandidates[i];
            ref readonly EntityBindingState st = ref _bindingQueryStates[i];
            if (!st.Exists || (c.Entity.Generation != 0UL && st.Generation != c.Entity.Generation)) continue;
            _syncGuids[secCount] = c.Entity.Guid;
            if (st.HasParent && st.HasParentWorldMatrix)
            {
                Physics3DTransformMath.TryWorldPoseToParentLocal(
                    c.Pos, c.Rot, in st.ParentWorldMatrix, c.LocalScale, out _syncTransforms[secCount]);
            }
            else
            {
                _syncTransforms[secCount] = new TransformData(
                    c.Pos, Physics3DMath.QuaternionToAdr0050Euler(c.Rot), c.LocalScale);
            }
            secCount++;
        }

        if (secCount > 0)
        {
            world.SetTransforms(_syncGuids.AsSpan(0, secCount), _syncTransforms.AsSpan(0, secCount));
        }
    }

    private int AllocateRagdollSlot()
    {
        if (_freeRagdollSlotCount > 0) return _freeRagdollSlots[--_freeRagdollSlotCount];
        if (_ragdollEntryCount == _ragdollEntries.Length) Array.Resize(ref _ragdollEntries, _ragdollEntries.Length * 2);
        return _ragdollEntryCount++;
    }

    private ref RagdollEntry ResolveValidRagdoll(Physics3DRagdollHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_ragdollEntryCount)
            throw new ArgumentException($"Invalid or stale Physics3DRagdollHandle ({handle}).", nameof(handle));
        ref RagdollEntry re = ref _ragdollEntries[handle.Slot];
        if (!re.Occupied || re.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DRagdollHandle ({handle}).", nameof(handle));
        return ref re;
    }

    private void ReleaseManagedVehicleSlot(int slot, NativePhysicsVehicleHandle native)
    {
        if (native.Slot < (uint)_nativeVehicleSlotToManaged.Length && _nativeVehicleSlotToManaged[native.Slot] == slot)
            _nativeVehicleSlotToManaged[native.Slot] = -1;
        ref VehicleEntry ve = ref _vehicleEntries[slot];
        ve.Occupied = false;
        ve.HasPendingControl = false;
        ve.HasAnySyncedWheel = false;
        ve.ChassisBody = default;
        ve.NativeHandle = default;
        if (_freeVehicleSlotCount == _freeVehicleSlots.Length)
            Array.Resize(ref _freeVehicleSlots, _freeVehicleSlots.Length * 2);
        _freeVehicleSlots[_freeVehicleSlotCount++] = slot;
    }

    private void DetachManagedVehiclesForBody(Physics3DBodyHandle body)
    {
        for (int i = 0; i < _vehicleEntryCount; ++i)
        {
            if (!_vehicleEntries[i].Occupied) continue;
            if (_vehicleEntries[i].ChassisBody == body)
            {
                ReleaseManagedVehicleSlot(i, _vehicleEntries[i].NativeHandle);
            }
        }
    }

    private int AllocateVehicleSlot()
    {
        if (_freeVehicleSlotCount > 0) return _freeVehicleSlots[--_freeVehicleSlotCount];
        if (_vehicleEntryCount == _vehicleEntries.Length) Array.Resize(ref _vehicleEntries, _vehicleEntries.Length * 2);
        return _vehicleEntryCount++;
    }

    private void EnsureNativeVehicleSlotMap(int needed)
    {
        if (_nativeVehicleSlotToManaged.Length >= needed) return;
        int oldLen = _nativeVehicleSlotToManaged.Length;
        int next = Math.Max(needed, oldLen * 2);
        Array.Resize(ref _nativeVehicleSlotToManaged, next);
        Array.Fill(_nativeVehicleSlotToManaged, -1, oldLen, next - oldLen);
    }

    private ref VehicleEntry ResolveValidVehicle(Physics3DVehicleHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_vehicleEntryCount)
            throw new ArgumentException($"Invalid or stale Physics3DVehicleHandle ({handle}).", nameof(handle));
        ref VehicleEntry ve = ref _vehicleEntries[handle.Slot];
        if (!ve.Occupied || ve.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DVehicleHandle ({handle}).", nameof(handle));
        return ref ve;
    }

    private void Enqueue(uint kind, uint slot, uint gen, in NativePhysicsCommandV3 nativeCmd)
    {
        if (_pendingCount == _pending.Length) Array.Resize(ref _pending, _pending.Length * 2);
        _pending[_pendingCount++] = new PendingCommand
        {
            Kind = kind,
            ManagedSlot = slot,
            ManagedGeneration = gen,
            NativeCmd = nativeCmd,
        };
    }

    private int AllocateManagedSlot()
    {
        if (_freeSlotCount > 0) return _freeSlots[--_freeSlotCount];
        if (_entryCount == _entries.Length) Array.Resize(ref _entries, _entries.Length * 2);
        return _entryCount++;
    }

    private int AllocateShapeSlot()
    {
        if (_freeShapeSlotCount > 0) return _freeShapeSlots[--_freeShapeSlotCount];
        if (_shapeEntryCount == _shapeEntries.Length) Array.Resize(ref _shapeEntries, _shapeEntries.Length * 2);
        return _shapeEntryCount++;
    }

    private bool IsShapeLive(Physics3DShapeHandle handle) =>
        handle.WorldId == _managedWorldId && handle.Generation != 0u && handle.Slot < (uint)_shapeEntryCount &&
        _shapeEntries[handle.Slot].Occupied && _shapeEntries[handle.Slot].Generation == handle.Generation;

    private ref ShapeEntry ResolveValidShape(Physics3DShapeHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_shapeEntryCount)
            throw new ArgumentException($"Invalid or stale Physics3DShapeHandle ({handle}).", nameof(handle));
        ref ShapeEntry s = ref _shapeEntries[handle.Slot];
        if (!s.Occupied || s.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DShapeHandle ({handle}).", nameof(handle));
        return ref s;
    }

    private static NativePhysicsCommandV2 DowngradeToV2(in NativePhysicsCommandV3 v3) => new()
    {
        StructSize = 184u,
        Kind = v3.Kind,
        Handle = v3.Handle,
        EntityGuid = v3.EntityGuid,
        EntityGeneration = v3.EntityGeneration,
        MotionType = v3.MotionType,
        ShapeKind = v3.ShapeKind,
        MotionQuality = v3.MotionQuality,
        Flags = v3.Flags,
        LayerBits = v3.LayerBits,
        CollisionMask = v3.CollisionMask,
        TagId = v3.TagId,
        ColliderId = v3.ColliderId,
        Mass = v3.Mass,
        GravityFactor = v3.GravityFactor,
        Friction = v3.Friction,
        Restitution = v3.Restitution,
        LinearDamping = v3.LinearDamping,
        AngularDamping = v3.AngularDamping,
        PosX = v3.PosX,
        PosY = v3.PosY,
        PosZ = v3.PosZ,
        RotX = v3.RotX,
        RotY = v3.RotY,
        RotZ = v3.RotZ,
        RotW = v3.RotW,
        ShapeParam0 = v3.ShapeParam0,
        ShapeParam1 = v3.ShapeParam1,
        ShapeParam2 = v3.ShapeParam2,
        ScaleX = v3.ScaleX,
        ScaleY = v3.ScaleY,
        ScaleZ = v3.ScaleZ,
        LinVelX = v3.LinVelX,
        LinVelY = v3.LinVelY,
        LinVelZ = v3.LinVelZ,
        AngVelX = v3.AngVelX,
        AngVelY = v3.AngVelY,
        AngVelZ = v3.AngVelZ,
        VecParamX = v3.VecParamX,
        VecParamY = v3.VecParamY,
        VecParamZ = v3.VecParamZ,
        Reserved = 0u,
    };

    private void EnsureFlushScratch(int needed)
    {
        if (_flushCmdV3Scratch.Length >= needed) return;
        int next = Math.Max(needed, _flushCmdV3Scratch.Length * 2);
        Array.Resize(ref _flushCmdV3Scratch, next);
        Array.Resize(ref _flushCmdV2Scratch, next);
        Array.Resize(ref _flushHandleScratch, next);
        Array.Resize(ref _flushPendingIdxScratch, next);
    }

    private void EnsureNativeSlotMap(int needed)
    {
        if (_nativeSlotToManaged.Length >= needed) return;
        int oldLen = _nativeSlotToManaged.Length;
        int next = Math.Max(needed, oldLen * 2);
        Array.Resize(ref _nativeSlotToManaged, next);
        Array.Fill(_nativeSlotToManaged, -1, oldLen, next - oldLen);
    }

    private ref BodyEntry ResolveValidEntry(Physics3DBodyHandle handle)
    {
        if (handle.WorldId != _managedWorldId || handle.Generation == 0u || handle.Slot >= (uint)_entryCount)
            throw new ArgumentException($"Invalid or stale Physics3DBodyHandle ({handle}).", nameof(handle));
        ref BodyEntry e = ref _entries[handle.Slot];
        if (!e.Occupied || e.Generation != handle.Generation)
            throw new ArgumentException($"Invalid or stale Physics3DBodyHandle ({handle}).", nameof(handle));
        return ref e;
    }

    private void EnsureLive()
    {
        if (_disposed || _bridge is null) throw new ObjectDisposedException(nameof(Physics3DHost));
    }

    private static uint NextWorldId()
    {
        uint id = unchecked((uint)Interlocked.Increment(ref s_nextManagedWorldId));
        return id == 0u ? unchecked((uint)Interlocked.Increment(ref s_nextManagedWorldId)) : id;
    }
}

// Unified fixed-step driver shared by GameHost (Live / Replay) and ReplayRunner (zero-GPU) (Specs 0344 & 0348).
internal static class FixedStepPhysicsDriver
{
    internal static void RunModuleTick(
        IGameModule module,
        IGameContext context,
        IWorldView world,
        ISceneManager scenes,
        Physics3DHost? physics3D,
        float fixedDeltaTime)
    {
        if (physics3D is null)
        {
            module.OnFixedTick(context, fixedDeltaTime);
            return;
        }

        physics3D.BeginTick(world, context.Events, fixedDeltaTime);
        try
        {
            module.OnFixedTick(context, fixedDeltaTime);
            // Only perform post-OnFixedTick step for plain IGameModules (SystemScheduler steps inside RunFixedTick),
            // and never spuriously step if exiting or switching/discarding the scene (Spec 0344 R4).
            bool exitRequested = context is IPhysics3DTickHost tickHost && tickHost.IsExitRequested;
            if (!physics3D.SteppedThisTick && !exitRequested && !scenes.HasPendingTransition)
            {
                physics3D.ExecuteTickStepIfPending();
                if (module is IPhysics3DPostStep postStep)
                {
                    postStep.OnPostPhysics(context, fixedDeltaTime);
                }
            }
        }
        finally
        {
            physics3D.EndTick();
        }
    }
}
