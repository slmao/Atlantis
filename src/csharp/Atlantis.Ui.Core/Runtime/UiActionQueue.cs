using System;

namespace Atlantis.Ui.Core.Runtime;

public readonly record struct UiActionEvent(ulong Sequence, string ActionId, string SourceNodeId, ulong FrameIndex, string? ItemKey = null, string? Value = null);

// Bounded zero-allocation FIFO queue bridging UI interaction events to deterministic FixedTick consumption.
public sealed class UiActionQueue
{
    private readonly UiActionEvent[] _ring;
    private int _head;
    private int _count;
    private ulong _nextSeq = 1;

    public UiActionQueue(int capacity = 64)
    {
        _ring = new UiActionEvent[Math.Max(8, capacity)];
    }

    public int Count => _count;

    public bool Enqueue(string actionId, string sourceNodeId, ulong frameIndex, string? itemKey = null, string? value = null)
    {
        if (string.IsNullOrEmpty(actionId)) return false;
        if (_count >= _ring.Length)
        {
            _head = (_head + 1) % _ring.Length;
            _count--;
        }
        int tail = (_head + _count) % _ring.Length;
        _ring[tail] = new UiActionEvent(_nextSeq++, actionId, sourceNodeId, frameIndex, itemKey, value);
        _count++;
        return true;
    }

    public bool TryDequeue(out UiActionEvent ev)
    {
        if (_count == 0)
        {
            ev = default;
            return false;
        }
        ev = _ring[_head];
        _head = (_head + 1) % _ring.Length;
        _count--;
        return true;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }
}
