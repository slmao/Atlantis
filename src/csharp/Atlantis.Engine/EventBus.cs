using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Atlantis.Engine;

// Pull-based zero-allocation typed event queue for unmanaged value events (Spec 0229 R3).
public interface IEventBus
{
    void Publish<T>(in T evt) where T : unmanaged;
    void PublishDeferred<T>(in T evt) where T : unmanaged;
    ReadOnlySpan<T> Read<T>() where T : unmanaged;
    int Count<T>() where T : unmanaged;
    void Clear<T>() where T : unmanaged;
    void ClearAll();
}

// Host-owned zero-allocation FIFO event bus with active + next-tick deferred buffers (Spec 0229 R3).
public sealed class EventBus : IEventBus
{
    private static int s_nextEventTypeId;

    private static class EventTypeId<T> where T : unmanaged
    {
        public static readonly int Id = Interlocked.Increment(ref s_nextEventTypeId) - 1;
    }

    private IEventQueue?[] _queuesById = new IEventQueue?[16];
    private readonly List<IEventQueue> _queueList = new();

    public void Publish<T>(in T evt) where T : unmanaged => GetOrCreateQueue<T>().Publish(in evt);

    public void PublishDeferred<T>(in T evt) where T : unmanaged => GetOrCreateQueue<T>().PublishDeferred(in evt);

    public ReadOnlySpan<T> Read<T>() where T : unmanaged =>
        TryGetQueue<T>(out EventQueue<T>? q) ? q!.Read() : ReadOnlySpan<T>.Empty;

    public int Count<T>() where T : unmanaged =>
        TryGetQueue<T>(out EventQueue<T>? q) ? q!.ActiveCount : 0;

    public void Clear<T>() where T : unmanaged
    {
        if (TryGetQueue<T>(out EventQueue<T>? q)) q!.Clear();
    }

    public void ClearAll()
    {
        for (int i = 0; i < _queueList.Count; ++i) _queueList[i].Clear();
    }

    // Pre-sizes internal FIFO buffers at startup so high-volume physics event ticks stay 0 B/tick (Spec 0348 R4).
    internal void Reserve<T>(int capacity) where T : unmanaged => GetOrCreateQueue<T>().Reserve(capacity);

    // Clears previous tick active events and promotes deferred events into active FIFO buffers in O(queues).
    public void AdvanceTick()
    {
        for (int i = 0; i < _queueList.Count; ++i) _queueList[i].AdvanceTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EventQueue<T> GetOrCreateQueue<T>() where T : unmanaged
    {
        int id = EventTypeId<T>.Id;
        if (id >= _queuesById.Length)
        {
            int next = _queuesById.Length;
            while (next <= id) next *= 2;
            Array.Resize(ref _queuesById, next);
        }
        IEventQueue? existing = _queuesById[id];
        if (existing is not null) return (EventQueue<T>)existing;
        var created = new EventQueue<T>();
        _queuesById[id] = created;
        _queueList.Add(created);
        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetQueue<T>(out EventQueue<T>? queue) where T : unmanaged
    {
        int id = EventTypeId<T>.Id;
        if ((uint)id < (uint)_queuesById.Length)
        {
            IEventQueue? existing = _queuesById[id];
            if (existing is not null)
            {
                queue = (EventQueue<T>)existing;
                return true;
            }
        }
        queue = null;
        return false;
    }

    private interface IEventQueue
    {
        void AdvanceTick();
        void Clear();
    }

    private sealed class EventQueue<T> : IEventQueue where T : unmanaged
    {
        private T[] _active = new T[16];
        private T[] _deferred = new T[16];
        private int _activeCount;
        private int _deferredCount;

        public int ActiveCount => _activeCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Publish(in T evt)
        {
            if (_activeCount == _active.Length) Array.Resize(ref _active, _active.Length * 2);
            _active[_activeCount++] = evt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PublishDeferred(in T evt)
        {
            if (_deferredCount == _deferred.Length) Array.Resize(ref _deferred, _deferred.Length * 2);
            _deferred[_deferredCount++] = evt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> Read() => _active.AsSpan(0, _activeCount);

        public void AdvanceTick()
        {
            if (_deferredCount == 0)
            {
                _activeCount = 0;
                return;
            }
            (_active, _deferred) = (_deferred, _active);
            _activeCount = _deferredCount;
            _deferredCount = 0;
        }

        public void Clear()
        {
            _activeCount = 0;
            _deferredCount = 0;
        }

        public void Reserve(int capacity)
        {
            if (_active.Length < capacity) Array.Resize(ref _active, capacity);
            if (_deferred.Length < capacity) Array.Resize(ref _deferred, capacity);
        }
    }
}

internal sealed class EmptyEventBus : IEventBus
{
    public static EmptyEventBus Instance { get; } = new();
    private EmptyEventBus() { }

    public void Publish<T>(in T evt) where T : unmanaged =>
        throw new NotSupportedException("This IGameContext implementation does not provide an EventBus.");
    public void PublishDeferred<T>(in T evt) where T : unmanaged =>
        throw new NotSupportedException("This IGameContext implementation does not provide an EventBus.");
    public ReadOnlySpan<T> Read<T>() where T : unmanaged => ReadOnlySpan<T>.Empty;
    public int Count<T>() where T : unmanaged => 0;
    public void Clear<T>() where T : unmanaged { }
    public void ClearAll() { }
}
