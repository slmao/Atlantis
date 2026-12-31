using System;
using Atlantis.Engine.Native;

namespace Atlantis.Engine;

// Pure-managed zero-GPU parallel multi-world runner for headless AI playtest & RL rollouts (Spec 0361 R4-R5 / ADR 0395 D4-D5).
public sealed class Physics3DBatchRunner : IDisposable
{
    private NativePhysicsBatchBridge? _batch;
    private readonly Physics3DHost[] _worlds;
    private bool _disposed;

    private Physics3DBatchRunner(NativePhysicsBatchBridge batch, Physics3DWorldConfig perWorldCfg)
    {
        _batch = batch;
        _worlds = new Physics3DHost[batch.WorldCount];
        for (int i = 0; i < _worlds.Length; ++i)
        {
            _worlds[i] = Physics3DHost.CreateBorrowed(batch.BorrowWorld(i), perWorldCfg);
        }
    }

    public static Physics3DBatchRunner Create(Physics3DBatchConfig config, string? sdkRoot = null)
    {
        var (bridge, error) = NativePhysicsBatchBridge.Create(config, sdkRoot);
        if (bridge is null)
            throw new InvalidOperationException(error ?? "Failed to create Physics3DBatchRunner.");
        return new Physics3DBatchRunner(bridge, config.WorldConfig ?? new Physics3DWorldConfig());
    }

    public int WorldCount => _worlds.Length;
    public int WorkerThreadCount => _batch?.WorkerThreadCount ?? 0;

    // Returns the IPhysics3DView for world[index] (borrowed; valid for the lifetime of this batch).
    public IPhysics3DView GetWorld(int index)
    {
        EnsureLive();
        if ((uint)index >= (uint)_worlds.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        return _worlds[index];
    }

    // Flushes pending commands on active worlds, advances them in parallel, and refreshes managed caches on owner thread (0 B/tick steady-state).
    public int StepBatch(float fixedDeltaTime, ulong tickIndex, ReadOnlySpan<byte> activeMask = default)
    {
        EnsureLive();
        bool hasMask = !activeMask.IsEmpty;
        if (hasMask && activeMask.Length != _worlds.Length)
            throw new ArgumentException("activeMask length must be 0 or equal to WorldCount.", nameof(activeMask));

        for (int i = 0; i < _worlds.Length; ++i)
        {
            if (hasMask && activeMask[i] == 0) continue;
            _worlds[i].FlushPendingBeforeBatchStep();
        }
        int stepped = _batch!.StepBatch(fixedDeltaTime, tickIndex, activeMask);
        for (int i = 0; i < _worlds.Length; ++i)
        {
            if (hasMask && activeMask[i] == 0) continue;
            _worlds[i].RefreshAfterBatchStep(tickIndex);
        }
        return stepped;
    }

    // Computes canonical 64-bit FNV-1a state digests for all worlds into caller-owned outDigests.
    public int ComputeDigests(Span<ulong> outDigests)
    {
        EnsureLive();
        for (int i = 0; i < _worlds.Length; ++i)
        {
            _worlds[i].FlushPendingBeforeBatchStep();
        }
        return _batch!.ComputeDigests(outDigests);
    }

    // Broadcast-restores one template APSN v1 snapshot across all worlds in parallel (instant episode reset, 0 B alloc).
    public int RestoreSnapshotAll(ReadOnlySpan<byte> templateSnapshot)
    {
        EnsureLive();
        int restored = _batch!.RestoreSnapshotBroadcast(templateSnapshot);
        for (int i = 0; i < _worlds.Length; ++i)
        {
            _worlds[i].OnExternalSnapshotRestored(templateSnapshot);
        }
        return restored;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _worlds.Length; ++i)
        {
            _worlds[i].Dispose();
        }
        _batch?.Dispose();
        _batch = null;
    }

    private void EnsureLive()
    {
        if (_disposed || _batch is null) throw new ObjectDisposedException(nameof(Physics3DBatchRunner));
    }
}
