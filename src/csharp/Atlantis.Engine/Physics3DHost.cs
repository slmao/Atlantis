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

// Pure-managed zero-allocation-steady-state host bridging IPhysics3DView to NativePhysicsBridge (Spec 0344 R4).
internal sealed class Physics3DHost : IPhysics3DView, IDisposable
{
    private static int s_nextManagedWorldId;

    private struct BodyEntry
    {
        public uint Generation;
        public bool Occupied;
        public bool PendingDestroy;
        public bool CreatedInNative;
        public bool SyncTransformToWorld;
        public Physics3DMotionType MotionType;
        public NativePhysicsBodyHandle NativeHandle;
        public Physics3DBodyState CachedState;
    }

    private struct PendingCommand
    {
        public uint Kind;
        public uint ManagedSlot;
        public uint ManagedGeneration;
        public NativePhysicsCommand NativeCmd;
    }

    private NativePhysicsBridge? _bridge;
    private uint _managedWorldId;
    private uint _sceneGeneration;
    private BodyEntry[] _entries = new BodyEntry[64];
    private int _entryCount;
    private int[] _freeSlots = new int[64];
    private int _freeSlotCount;
    private int[] _nativeSlotToManaged = new int[64];

    private PendingCommand[] _pending = new PendingCommand[64];
    private int _pendingCount;
    private NativePhysicsCommand[] _flushCmdScratch = new NativePhysicsCommand[64];
    private NativePhysicsBodyHandle[] _flushHandleScratch = new NativePhysicsBodyHandle[64];
    private int[] _flushPendingIdxScratch = new int[64];
    private int[] _destroySlotsScratch = new int[64];
    private int _destroySlotsCount;

    private NativePhysicsBodyState[] _nativeStateScratch = new NativePhysicsBodyState[64];
    private Physics3DBodyState[] _changedStates = new Physics3DBodyState[64];
    private int _changedCount;
    private EntityGuid[] _syncGuids = new EntityGuid[64];
    private TransformData[] _syncTransforms = new TransformData[64];

    // Per-tick guard state driven by FixedStepPhysicsDriver.
    private bool _tickActive;
    private bool _steppedThisTick;
    private ulong _activeTickIndex;
    private float _activeFixedDt;
    private IWorldView? _activeWorld;
    private ulong _monotonicStepTick;
    private bool _disposed;

    private Physics3DHost(NativePhysicsBridge bridge)
    {
        _bridge = bridge;
        _managedWorldId = NextWorldId();
        Array.Fill(_nativeSlotToManaged, -1);
    }

    internal static (Physics3DHost? Host, string? Error) Create(Physics3DWorldConfig config, string? sdkRoot)
    {
        var (bridge, error) = NativePhysicsBridge.Create(config, sdkRoot);
        if (bridge is null) return (null, error);
        return (new Physics3DHost(bridge), null);
    }

    public bool IsEnabled => !_disposed && _bridge is not null;
    public ReadOnlySpan<Physics3DBodyState> LastChangedBodies => _changedStates.AsSpan(0, _changedCount);
    internal long BoundaryTicks => _bridge?.BoundaryTicks ?? 0L;
    internal long BoundaryCrossings => _bridge?.BoundaryCrossings ?? 0L;
    internal bool SteppedThisTick => _steppedThisTick;
    internal uint SceneGeneration => _sceneGeneration;

    internal void ResetTimingCounters() => _bridge?.ResetTimingCounters();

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
        _entryCount = 0;
        _freeSlotCount = 0;
        _pendingCount = 0;
        _changedCount = 0;
        _monotonicStepTick = 0;
        _tickActive = false;
        _steppedThisTick = false;
        Array.Fill(_nativeSlotToManaged, -1);
    }

    internal void BeginTick(IWorldView world, float fixedDt)
    {
        _activeWorld = world;
        _activeFixedDt = fixedDt;
        _activeTickIndex = ++_monotonicStepTick;
        _tickActive = true;
        _steppedThisTick = false;
    }

    internal void ExecuteTickStepIfPending()
    {
        if (!_tickActive || _steppedThisTick) return;
        _steppedThisTick = true;
        StepAndSync(_activeWorld!, _activeFixedDt, _activeTickIndex);
    }

    internal void EndTick()
    {
        _tickActive = false;
        _activeWorld = null;
    }

    public Physics3DBodyHandle CreateBox(in BoxBodyCreateDesc desc)
    {
        EnsureLive();
        int slot = AllocateManagedSlot();
        ref BodyEntry e = ref _entries[slot];
        e.Generation = (e.Generation == 0u || e.Generation == uint.MaxValue) ? 1u : (e.Generation + 1u);
        e.Occupied = true;
        e.PendingDestroy = false;
        e.CreatedInNative = false;
        e.SyncTransformToWorld = desc.SyncTransformToWorld;
        e.MotionType = desc.MotionType;
        e.NativeHandle = default;

        var handle = new Physics3DBodyHandle(_managedWorldId, (uint)slot, e.Generation);
        Quaternion rot = desc.Rotation == default ? Quaternion.Identity : desc.Rotation;
        Vector3 scale = desc.Scale == default ? Vector3.One : desc.Scale;
        e.CachedState = new Physics3DBodyState(
            handle, desc.Entity, desc.Position, rot, desc.LinearVelocity, desc.AngularVelocity, Physics3DBodyStateFlags.None);

        var cmd = new NativePhysicsCommand
        {
            StructSize = 168u,
            Kind = NativePhysicsConstants.CmdCreateBoxBody,
            EntityGuid = NativeGuid.FromEntity(desc.Entity.Guid),
            EntityGeneration = desc.Entity.Generation,
            MotionType = (byte)desc.MotionType,
            AllowSleep = desc.AllowSleep ? (byte)1 : (byte)0,
            Enabled = desc.Enabled ? (byte)1 : (byte)0,
            Mass = desc.Mass,
            PosX = desc.Position.X,
            PosY = desc.Position.Y,
            PosZ = desc.Position.Z,
            RotX = rot.X,
            RotY = rot.Y,
            RotZ = rot.Z,
            RotW = rot.W,
            HalfX = desc.HalfExtents.X,
            HalfY = desc.HalfExtents.Y,
            HalfZ = desc.HalfExtents.Z,
            ScaleX = scale.X,
            ScaleY = scale.Y,
            ScaleZ = scale.Z,
            LinVelX = desc.LinearVelocity.X,
            LinVelY = desc.LinearVelocity.Y,
            LinVelZ = desc.LinearVelocity.Z,
            AngVelX = desc.AngularVelocity.X,
            AngVelY = desc.AngularVelocity.Y,
            AngVelZ = desc.AngularVelocity.Z,
            Friction = desc.Friction,
            Restitution = desc.Restitution,
            LinearDamping = desc.LinearDamping,
            AngularDamping = desc.AngularDamping,
        };
        Enqueue(NativePhysicsConstants.CmdCreateBoxBody, (uint)slot, e.Generation, in cmd);
        return handle;
    }

    public void DestroyBody(Physics3DBodyHandle handle)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Body is already queued for destruction.");
        e.PendingDestroy = true;

        var cmd = new NativePhysicsCommand
        {
            StructSize = 168u,
            Kind = NativePhysicsConstants.CmdDestroyBody,
        };
        Enqueue(NativePhysicsConstants.CmdDestroyBody, handle.Slot, handle.Generation, in cmd);
    }

    public void SetBodyEnabled(Physics3DBodyHandle handle, bool enabled)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot modify a body queued for destruction.");

        var cmd = new NativePhysicsCommand
        {
            StructSize = 168u,
            Kind = NativePhysicsConstants.CmdSetBodyEnabled,
            Enabled = enabled ? (byte)1 : (byte)0,
        };
        Enqueue(NativePhysicsConstants.CmdSetBodyEnabled, handle.Slot, handle.Generation, in cmd);
    }

    public void AddImpulse(Physics3DBodyHandle handle, Vector3 impulse)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot apply impulse to a body queued for destruction.");

        var cmd = new NativePhysicsCommand
        {
            StructSize = 168u,
            Kind = NativePhysicsConstants.CmdAddImpulse,
            ImpX = impulse.X,
            ImpY = impulse.Y,
            ImpZ = impulse.Z,
        };
        Enqueue(NativePhysicsConstants.CmdAddImpulse, handle.Slot, handle.Generation, in cmd);
    }

    public void Teleport(Physics3DBodyHandle handle, Vector3 position, Quaternion rotation, bool clearVelocity = false)
    {
        EnsureLive();
        ref BodyEntry e = ref ResolveValidEntry(handle);
        if (e.PendingDestroy) throw new InvalidOperationException("Cannot teleport a body queued for destruction.");

        Quaternion rot = rotation == default ? Quaternion.Identity : rotation;
        var cmd = new NativePhysicsCommand
        {
            StructSize = 168u,
            Kind = NativePhysicsConstants.CmdTeleport,
            ClearVelocity = clearVelocity ? (byte)1 : (byte)0,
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tickActive = false;
        _activeWorld = null;
        _bridge?.Dispose();
        _bridge = null;
    }

    private void StepAndSync(IWorldView world, float fixedDt, ulong tickIndex)
    {
        EnsureLive();
        FlushPendingCommands();
        _bridge!.Step(fixedDt, tickIndex);
        int count = _bridge.ReadChanges(ref _nativeStateScratch);

        if (_changedStates.Length < count) _changedStates = new Physics3DBodyState[Math.Max(count, _changedStates.Length * 2)];
        if (_syncGuids.Length < count)
        {
            int next = Math.Max(count, _syncGuids.Length * 2);
            _syncGuids = new EntityGuid[next];
            _syncTransforms = new TransformData[next];
        }

        int syncCount = 0;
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
            _changedStates[i] = state;

            if (entry.SyncTransformToWorld && !entity.Guid.IsNil)
            {
                _syncGuids[syncCount] = entity.Guid;
                _syncTransforms[syncCount] = new TransformData(pos, Physics3DMath.QuaternionToAdr0050Euler(rot), Vector3.One);
                syncCount++;
            }
        }
        _changedCount = count;

        if (syncCount > 0)
        {
            world.SetTransforms(_syncGuids.AsSpan(0, syncCount), _syncTransforms.AsSpan(0, syncCount));
        }
    }

    private void FlushPendingCommands()
    {
        if (_pendingCount == 0) return;

        // Flush in contiguous slices; only splits when an operation targets a body created earlier in the same tick.
        int cursor = 0;
        _destroySlotsCount = 0;
        try
        {
            while (cursor < _pendingCount)
            {
                int sliceCount = 0;
                bool hasCreates = false;
                while (cursor < _pendingCount)
                {
                    ref PendingCommand pc = ref _pending[cursor];
                    if (pc.Kind != NativePhysicsConstants.CmdCreateBoxBody && !_entries[pc.ManagedSlot].CreatedInNative)
                    {
                        break;
                    }
                    EnsureFlushScratch(sliceCount + 1);
                    NativePhysicsCommand nativeCmd = pc.NativeCmd;
                    if (pc.Kind != NativePhysicsConstants.CmdCreateBoxBody)
                    {
                        nativeCmd.Handle = _entries[pc.ManagedSlot].NativeHandle;
                    }
                    else
                    {
                        hasCreates = true;
                    }
                    _flushCmdScratch[sliceCount] = nativeCmd;
                    _flushPendingIdxScratch[sliceCount] = cursor;
                    sliceCount++;
                    cursor++;
                }

                if (sliceCount == 0)
                {
                    throw new InvalidOperationException("Physics3D command targets a body handle that was never created.");
                }

                _bridge!.ApplyCommands(
                    _flushCmdScratch.AsSpan(0, sliceCount),
                    hasCreates ? _flushHandleScratch.AsSpan(0, sliceCount) : Span<NativePhysicsBodyHandle>.Empty);

                for (int i = 0; i < sliceCount; ++i)
                {
                    ref PendingCommand pc = ref _pending[_flushPendingIdxScratch[i]];
                    if (pc.Kind == NativePhysicsConstants.CmdCreateBoxBody)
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
            }

            for (int i = 0; i < _destroySlotsCount; ++i)
            {
                int slot = _destroySlotsScratch[i];
                ref BodyEntry e = ref _entries[slot];
                if (e.CreatedInNative && e.NativeHandle.Slot < (uint)_nativeSlotToManaged.Length &&
                    _nativeSlotToManaged[e.NativeHandle.Slot] == slot)
                {
                    _nativeSlotToManaged[e.NativeHandle.Slot] = -1;
                }
                e.Occupied = false;
                e.PendingDestroy = false;
                e.CreatedInNative = false;
                e.NativeHandle = default;
                if (_freeSlotCount == _freeSlots.Length) Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
                _freeSlots[_freeSlotCount++] = slot;
            }
        }
        finally
        {
            _pendingCount = 0;
            _destroySlotsCount = 0;
        }
    }

    private void Enqueue(uint kind, uint slot, uint gen, in NativePhysicsCommand nativeCmd)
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

    private void EnsureFlushScratch(int needed)
    {
        if (_flushCmdScratch.Length >= needed) return;
        int next = Math.Max(needed, _flushCmdScratch.Length * 2);
        Array.Resize(ref _flushCmdScratch, next);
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

// Unified fixed-step driver shared by GameHost (Live / Replay) and ReplayRunner (zero-GPU) (Spec 0344 R4).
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

        physics3D.BeginTick(world, fixedDeltaTime);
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
