using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Reflection-free per-entity stateful controller layered over SystemScheduler and batched GetEntityStates (Spec 0231 R1).
public abstract class EntityBehaviour
{
    public EntityGuid Entity { get; internal set; }
    public EntityRef EntityRef { get; internal set; }
    public bool Enabled { get; set; } = true;
    public bool IsDestroyed { get; internal set; }
    public virtual int ExecutionOrder => 0;

    internal ulong AttachSequence;
    internal bool HasStarted;
    internal bool IsEffectivelyActive;
    internal bool PendingDetach;
    internal bool Attached;

    public virtual void OnEnable(IGameContext context) { }
    public virtual void OnStart(IGameContext context) { }
    public virtual void OnFixedUpdate(IGameContext context, float fixedDeltaTime) { }
    public virtual void OnUpdate(IGameContext context, float deltaTime) { }
    public virtual void OnDisable(IGameContext context) { }
    public virtual void OnDestroy(IGameContext context) { }

    protected TransformData GetTransform(IGameContext context) => context.World.GetTransform(Entity);
    protected void SetTransform(IGameContext context, in TransformData transform) => context.World.SetTransform(Entity, transform);
    protected bool TryGetComponent<T>(IGameContext context, out T value) where T : unmanaged => context.Components.TryGet(Entity, out value);
    protected ref T GetComponentRef<T>(IGameContext context) where T : unmanaged => ref context.Components.GetRef<T>(Entity);
    protected void SetComponent<T>(IGameContext context, in T value) where T : unmanaged => context.Components.Set(Entity, in value);
}

// Deterministic host driving EntityBehaviour lifecycles via one batched IWorldView.GetEntityStates call per tick (Spec 0231 R1).
public sealed class BehaviourHost
{
    private readonly List<EntityBehaviour> _entries = new(16);
    private readonly List<EntityBehaviour> _pendingAttach = new(8);
    private readonly Dictionary<EntityGuid, int> _entitySlotScratch = new(16);
    private EntityGuid[] _queryGuids = new EntityGuid[16];
    private byte[] _queryFlags = new byte[16];
    private int[] _entryEntitySlot = new int[16];
    private ulong _nextAttachSequence = 1UL;
    private bool _iterating;
    private bool _entriesOrderDirty;
    private bool _hasPendingDetach;

    public int Count => _entries.Count + _pendingAttach.Count;

    public T Attach<T>(EntityGuid entity, T behaviour) where T : EntityBehaviour
    {
        if (entity.IsNil) throw new ArgumentException("Entity GUID must not be nil.", nameof(entity));
        if (behaviour is null) throw new ArgumentNullException(nameof(behaviour));
        if (behaviour.Attached || behaviour.IsDestroyed)
            throw new InvalidOperationException("EntityBehaviour instance cannot be attached twice or reused after destruction.");

        behaviour.Entity = entity;
        behaviour.EntityRef = default;
        behaviour.AttachSequence = _nextAttachSequence++;
        behaviour.HasStarted = false;
        behaviour.IsEffectivelyActive = false;
        behaviour.PendingDetach = false;
        behaviour.IsDestroyed = false;
        behaviour.Attached = true;

        if (_iterating)
        {
            _pendingAttach.Add(behaviour);
        }
        else
        {
            _entries.Add(behaviour);
            _entriesOrderDirty = true;
        }
        return behaviour;
    }

    public bool Detach(EntityBehaviour behaviour)
    {
        if (behaviour is null || !behaviour.Attached || behaviour.PendingDetach) return false;
        behaviour.PendingDetach = true;
        _hasPendingDetach = true;
        return true;
    }

    public int DetachAll(EntityGuid entity)
    {
        int marked = 0;
        for (int i = 0; i < _entries.Count; ++i)
        {
            EntityBehaviour b = _entries[i];
            if (b.Entity == entity && !b.PendingDetach)
            {
                b.PendingDetach = true;
                marked++;
            }
        }
        for (int i = 0; i < _pendingAttach.Count; ++i)
        {
            EntityBehaviour b = _pendingAttach[i];
            if (b.Entity == entity && !b.PendingDetach)
            {
                b.PendingDetach = true;
                marked++;
            }
        }
        if (marked > 0) _hasPendingDetach = true;
        return marked;
    }

    public void GetBehaviours(EntityGuid entity, List<EntityBehaviour> destination)
    {
        if (destination is null) throw new ArgumentNullException(nameof(destination));
        destination.Clear();
        for (int i = 0; i < _entries.Count; ++i)
        {
            EntityBehaviour b = _entries[i];
            if (b.Entity == entity && !b.PendingDetach && !b.IsDestroyed) destination.Add(b);
        }
        for (int i = 0; i < _pendingAttach.Count; ++i)
        {
            EntityBehaviour b = _pendingAttach[i];
            if (b.Entity == entity && !b.PendingDetach && !b.IsDestroyed) destination.Add(b);
        }
    }

    public void StepFixed(IGameContext context, float fixedDeltaTime)
    {
        FlushPendingAttaches();
        if (_entries.Count == 0) return;

        if (_entriesOrderDirty)
        {
            _entries.Sort(CompareBehaviourOrder);
            _entriesOrderDirty = false;
        }

        int entryCount = _entries.Count;
        if (_entryEntitySlot.Length < entryCount)
            Array.Resize(ref _entryEntitySlot, NextPowerOfTwo(entryCount));

        // Deduplicate attached entity GUIDs into scratch buffers and query native Exists|Active in one batched call.
        _entitySlotScratch.Clear();
        int uniqueCount = 0;
        for (int i = 0; i < entryCount; ++i)
        {
            EntityBehaviour b = _entries[i];
            if (b.PendingDetach)
            {
                _entryEntitySlot[i] = -1;
                continue;
            }
            if (!_entitySlotScratch.TryGetValue(b.Entity, out int slot))
            {
                slot = uniqueCount++;
                if (slot >= _queryGuids.Length)
                {
                    int next = NextPowerOfTwo(slot + 1);
                    Array.Resize(ref _queryGuids, next);
                    Array.Resize(ref _queryFlags, next);
                }
                _queryGuids[slot] = b.Entity;
                _entitySlotScratch[b.Entity] = slot;
            }
            _entryEntitySlot[i] = slot;
        }

        if (uniqueCount > 0)
        {
            context.World.GetEntityStates(
                _queryGuids.AsSpan(0, uniqueCount),
                _queryFlags.AsSpan(0, uniqueCount),
                Span<TransformData>.Empty);
        }

        bool needsCompact = false;
        _iterating = true;
        try
        {
            for (int i = 0; i < entryCount; ++i)
            {
                EntityBehaviour b = _entries[i];
                int slot = _entryEntitySlot[i];
                byte flags = slot >= 0 ? _queryFlags[slot] : (byte)0;
                bool exists = slot >= 0 && (flags & EntityStateFlags.Exists) != 0;
                bool nativeActive = exists && (flags & EntityStateFlags.Active) != 0;

                if (b.PendingDetach || !exists)
                {
                    b.PendingDetach = true;
                    TeardownBehaviour(b, context);
                    needsCompact = true;
                    continue;
                }

                if (b.Enabled && nativeActive)
                {
                    if (!b.IsEffectivelyActive)
                    {
                        if (b.EntityRef.Generation == 0UL)
                            b.EntityRef = new EntityRef(b.Entity, Math.Max(1UL, context.World.GetGeneration(b.Entity)));
                        b.IsEffectivelyActive = true;
                        b.OnEnable(context);
                    }
                    if (!b.HasStarted && b.IsEffectivelyActive && b.Enabled && !b.PendingDetach)
                    {
                        b.HasStarted = true;
                        b.OnStart(context);
                    }
                    if (b.IsEffectivelyActive && b.Enabled && !b.PendingDetach)
                        b.OnFixedUpdate(context, fixedDeltaTime);

                    if (b.PendingDetach)
                    {
                        TeardownBehaviour(b, context);
                        needsCompact = true;
                    }
                    else if (!b.Enabled && b.IsEffectivelyActive)
                    {
                        b.IsEffectivelyActive = false;
                        b.OnDisable(context);
                    }
                }
                else if (b.IsEffectivelyActive)
                {
                    b.IsEffectivelyActive = false;
                    b.OnDisable(context);
                }
            }
        }
        finally
        {
            _iterating = false;
            if (needsCompact || _hasPendingDetach)
            {
                _hasPendingDetach = false;
                CompactEntries(context);
            }
            FlushPendingAttaches();
        }
    }

    public void StepUpdate(IGameContext context, float deltaTime)
    {
        if (_entries.Count == 0) return;

        bool needsCompact = false;
        _iterating = true;
        try
        {
            for (int i = 0; i < _entries.Count; ++i)
            {
                EntityBehaviour b = _entries[i];
                if (!b.IsEffectivelyActive || !b.Enabled || b.PendingDetach || b.IsDestroyed) continue;
                b.OnUpdate(context, deltaTime);
                if (b.PendingDetach)
                {
                    TeardownBehaviour(b, context);
                    needsCompact = true;
                }
                else if (!b.Enabled && b.IsEffectivelyActive)
                {
                    b.IsEffectivelyActive = false;
                    b.OnDisable(context);
                }
            }
        }
        finally
        {
            _iterating = false;
            if (needsCompact || _hasPendingDetach)
            {
                _hasPendingDetach = false;
                CompactEntries(context);
            }
            FlushPendingAttaches();
        }
    }

    public void ResetForSceneTransition(IGameContext context) => TeardownAll(context);

    public void Shutdown(IGameContext context) => TeardownAll(context);

    private void TeardownAll(IGameContext context)
    {
        for (int i = _pendingAttach.Count - 1; i >= 0; --i)
        {
            EntityBehaviour p = _pendingAttach[i];
            p.PendingDetach = true;
            p.Attached = false;
            p.IsDestroyed = true;
        }
        _pendingAttach.Clear();

        for (int i = _entries.Count - 1; i >= 0; --i)
            TeardownBehaviour(_entries[i], context);

        _entries.Clear();
        _entitySlotScratch.Clear();
        _entriesOrderDirty = false;
        _hasPendingDetach = false;
    }

    private static void TeardownBehaviour(EntityBehaviour b, IGameContext context)
    {
        if (b.IsEffectivelyActive)
        {
            b.IsEffectivelyActive = false;
            b.OnDisable(context);
        }
        if (!b.IsDestroyed)
        {
            b.IsDestroyed = true;
            b.Attached = false;
            b.OnDestroy(context);
        }
    }

    private void CompactEntries(IGameContext context)
    {
        int write = 0;
        for (int i = 0; i < _entries.Count; ++i)
        {
            EntityBehaviour b = _entries[i];
            if (b.PendingDetach || b.IsDestroyed)
            {
                TeardownBehaviour(b, context);
                continue;
            }
            if (write != i) _entries[write] = b;
            write++;
        }
        if (write < _entries.Count) _entries.RemoveRange(write, _entries.Count - write);
    }

    private void FlushPendingAttaches()
    {
        if (_pendingAttach.Count == 0) return;
        for (int i = 0; i < _pendingAttach.Count; ++i)
        {
            EntityBehaviour b = _pendingAttach[i];
            if (b.PendingDetach)
            {
                b.Attached = false;
                b.IsDestroyed = true;
                continue;
            }
            _entries.Add(b);
            _entriesOrderDirty = true;
        }
        _pendingAttach.Clear();
    }

    private static int CompareBehaviourOrder(EntityBehaviour a, EntityBehaviour b)
    {
        int c = a.ExecutionOrder.CompareTo(b.ExecutionOrder);
        return c != 0 ? c : a.AttachSequence.CompareTo(b.AttachSequence);
    }

    private static int NextPowerOfTwo(int min)
    {
        int n = 16;
        while (n < min) n *= 2;
        return n;
    }
}

internal sealed class BehaviourFixedSystem : IGameSystem
{
    private readonly BehaviourHost _host;

    public BehaviourFixedSystem(BehaviourHost host, int order)
    {
        _host = host;
        Order = order;
    }

    public string Name => "Atlantis.BehaviourFixed";
    public SystemPhase Phase => SystemPhase.FixedSimulation;
    public int Order { get; }

    public void ConfigureAccess(SystemAccessBuilder access) => access.ReadWorld().WriteWorld();
    public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => _host.ResetForSceneTransition(context);
    public void OnTick(IGameContext context, float deltaTime) => _host.StepFixed(context, deltaTime);
    public void OnShutdown(IGameContext context) => _host.Shutdown(context);
}

internal sealed class BehaviourUpdateSystem : IGameSystem
{
    private readonly BehaviourHost _host;

    public BehaviourUpdateSystem(BehaviourHost host, int order)
    {
        _host = host;
        Order = order;
    }

    public string Name => "Atlantis.BehaviourUpdate";
    public SystemPhase Phase => SystemPhase.RenderUpdate;
    public int Order { get; }

    public void ConfigureAccess(SystemAccessBuilder access) => access.ReadWorld().WriteWorld();
    public void OnTick(IGameContext context, float deltaTime) => _host.StepUpdate(context, deltaTime);
}
