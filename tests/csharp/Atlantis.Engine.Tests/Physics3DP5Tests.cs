using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Tests;

// Spec 0361 R5 / Plan 0361 T12d: managed WorkerThreadCount 0T vs 4T parity, APSN v1 snapshot rewind & branching,
// and 32-world Physics3DBatchRunner parallel AI rollout with 0 B/tick steady-state managed allocation.
internal static class Physics3DP5Tests
{
    private const float FixedDt = 1.0f / 60.0f;

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    private static EntityGuid MakeGuid(uint id) => EntityGuid.Parse($"36150000-0000-4000-8000-{id:x12}");

    private static InputReplay BuildEmptyReplay(ulong ticks)
    {
        var writer = new InputReplayWriter(AssetGuid.Parse("36150000-0000-4000-8000-000000000001"), FixedDt);
        InputSnapshot empty = InputSnapshot.Empty;
        for (ulong t = 0UL; t < ticks; ++t) writer.RecordTick(t, in empty);
        return writer.Build();
    }

    private sealed class SnapshotRewindModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        private readonly uint _workers;
        private readonly bool _doCounterfactualAndRewind;
        private Physics3DBodyHandle _box;
        private Physics3DBodyHandle _crate;
        private Physics3DJointHandle _latch;
        private ulong _tick;
        private byte[]? _snapTick50;
        private bool _rewound;
        public ulong FinalDigest { get; private set; }
        public Vector3 FinalBoxPos { get; private set; }
        public Physics3DDeterminismInfo DetInfo { get; private set; }
        public bool CorruptRejected { get; private set; }

        public SnapshotRewindModule(uint workers, bool doCounterfactualAndRewind)
        {
            _workers = workers;
            _doCounterfactualAndRewind = doCounterfactualAndRewind;
        }

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            MaxBodies = 256u,
            MaxBodyPairs = 1024u,
            MaxContactConstraints = 1024u,
            TempAllocatorBytes = 2u * 1024u * 1024u,
            WorkerThreadCount = _workers,
        };

        public void OnStart(IGameContext context)
        {
            DetInfo = context.Physics3D.GetDeterminismInfo();
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0.0f, -0.5f, 0.0f), new Vector3(30.0f, 0.5f, 30.0f));
            floor.Entity = new EntityRef(MakeGuid(1u), 1UL);
            context.Physics3D.CreateBox(in floor);

            var box = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 4.0f, 0.0f), new Vector3(0.5f, 0.5f, 0.5f), mass: 2.0f);
            box.Entity = new EntityRef(MakeGuid(2u), 1UL);
            _box = context.Physics3D.CreateBox(in box);

            var anchor = BoxBodyCreateDesc.CreateStatic(new Vector3(4.0f, 3.0f, 0.0f), new Vector3(0.4f, 0.4f, 0.4f));
            anchor.Entity = new EntityRef(MakeGuid(3u), 1UL);
            var hAnchor = context.Physics3D.CreateBox(in anchor);

            var crate = BoxBodyCreateDesc.CreateDynamic(new Vector3(4.0f, 2.0f, 0.0f), new Vector3(0.35f, 0.35f, 0.35f), mass: 4.0f);
            crate.Entity = new EntityRef(MakeGuid(4u), 1UL);
            _crate = context.Physics3D.CreateBox(in crate);

            var joint = Joint3DCreateDesc.CreateFixed(hAnchor, _crate, new Vector3(0.0f, -0.4f, 0.0f), new Vector3(0.0f, 0.4f, 0.0f));
            joint.BreakForce = 200.0f;
            _latch = context.Physics3D.CreateJoint(in joint);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_doCounterfactualAndRewind && !_rewound && _tick == 75UL)
            {
                // Apply counterfactual wild impulse that breaks the joint and kicks the box sideways.
                context.Physics3D.AddImpulse(_box, new Vector3(25.0f, 15.0f, -12.0f));
                context.Physics3D.AddImpulse(_crate, new Vector3(0.0f, -80.0f, 0.0f));
                return;
            }
            if (_tick == 80UL)
            {
                context.Physics3D.AddImpulse(_box, new Vector3(3.5f, 2.0f, 1.5f));
                context.Physics3D.AddImpulse(_crate, new Vector3(0.0f, -55.0f, 0.0f));
            }
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            if (_doCounterfactualAndRewind && !_rewound && _tick == 50UL)
            {
                int w0 = context.Physics3D.SaveSnapshot(Span<byte>.Empty, out int req);
                Assert(w0 < 0 && req > 64, $"Expected BufferTooSmall size query, got w0={w0} req={req}");
                _snapTick50 = new byte[req];
                int written = context.Physics3D.SaveSnapshot(_snapTick50, out int req2);
                Assert(written == req && req2 == req, $"Snapshot save mismatch: {written}/{req}/{req2}");
            }
            else if (_doCounterfactualAndRewind && !_rewound && _tick == 100UL)
            {
                // Verify corrupted snapshot is rejected atomically.
                byte[] bad = (byte[])_snapTick50!.Clone();
                bad[^1] ^= 0xA5;
                CorruptRejected = !context.Physics3D.TryRestoreSnapshot(bad, out string? err) && !string.IsNullOrEmpty(err);

                // Rewind back to tick 50 and replay ticks 51..120 with original inputs.
                context.Physics3D.RestoreSnapshot(_snapTick50);
                _tick = 50UL;
                _rewound = true;
            }

            if (_tick == 120UL)
            {
                FinalDigest = context.Physics3D.ComputeStateDigest();
                Assert(context.Physics3D.TryGetBodyState(_box, out Physics3DBodyState bs), "TryGetBodyState failed");
                FinalBoxPos = bs.Position;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class Stress1000Module : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        private readonly uint _workers;
        private readonly double[] _stepMs = new double[60];
        private int _tick;
        private long _tickStart;
        public ulong Digest { get; private set; }
        public double P50Ms { get; private set; }
        public double TotalMs { get; private set; }

        public Stress1000Module(uint workers) => _workers = workers;

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            MaxBodies = 2048u,
            MaxBodyPairs = 32768u,
            MaxContactConstraints = 32768u,
            TempAllocatorBytes = 16u * 1024u * 1024u,
            WorkerThreadCount = _workers,
        };

        public void OnStart(IGameContext context)
        {
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0.0f, -0.5f, 0.0f), new Vector3(60.0f, 0.5f, 60.0f));
            floor.Entity = new EntityRef(MakeGuid(1u), 1UL);
            context.Physics3D.CreateBox(in floor);
            for (uint i = 0u; i < 1000u; ++i)
            {
                uint gx = i % 10u;
                uint gz = (i / 10u) % 10u;
                uint gy = i / 100u;
                var box = BoxBodyCreateDesc.CreateDynamic(
                    new Vector3((gx - 4.5f) * 1.15f, 0.6f + gy * 1.08f, (gz - 4.5f) * 1.15f),
                    new Vector3(0.48f, 0.48f, 0.48f), mass: 1.0f);
                box.Entity = new EntityRef(MakeGuid(100u + i), 1UL);
                context.Physics3D.CreateBox(in box);
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => _tickStart = Stopwatch.GetTimestamp();

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            double ms = (Stopwatch.GetTimestamp() - _tickStart) * 1000.0 / Stopwatch.Frequency;
            if (_tick < _stepMs.Length) _stepMs[_tick] = ms;
            _tick++;
            if (_tick >= _stepMs.Length)
            {
                Digest = context.Physics3D.ComputeStateDigest();
                double total = 0.0;
                for (int i = 0; i < _stepMs.Length; ++i) total += _stepMs[i];
                Array.Sort(_stepMs);
                P50Ms = _stepMs[_stepMs.Length / 2];
                TotalMs = total;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private static (double P50Ms, double TotalMs, ulong Digest) Benchmark1000Boxes(uint workers, InputReplay replay)
    {
        var mod = new Stress1000Module(workers);
        ReplayRunner.RunHeadless(mod, new HeadlessWorldView(), replay, new InputActionMap());
        return (mod.P50Ms, mod.TotalMs, mod.Digest);
    }

    public static void TestThreadingSnapshotsAndBatch(Dictionary<string, string> opts)
    {
        _ = opts;
        // 1. C# <-> C ABI v1.45 struct layout parity.
        Physics3DMath.VerifyNativeLayoutParity();

        // 2. Managed 0T vs 4T parity AND counterfactual snapshot rewind parity inside ReplayRunner.
        InputReplay emptyReplay = BuildEmptyReplay(300UL);
        var mod0 = new SnapshotRewindModule(workers: 0u, doCounterfactualAndRewind: false);
        var mod4 = new SnapshotRewindModule(workers: 4u, doCounterfactualAndRewind: false);
        var modRewind = new SnapshotRewindModule(workers: 4u, doCounterfactualAndRewind: true);

        ReplayRunner.RunHeadless(mod0, new HeadlessWorldView(), emptyReplay, new InputActionMap());
        ReplayRunner.RunHeadless(mod4, new HeadlessWorldView(), emptyReplay, new InputActionMap());
        ReplayRunner.RunHeadless(modRewind, new HeadlessWorldView(), emptyReplay, new InputActionMap());

        Assert(mod0.DetInfo.WorkerThreadCount == 0u && mod4.DetInfo.WorkerThreadCount == 4u,
            $"Unexpected worker counts: {mod0.DetInfo.WorkerThreadCount}/{mod4.DetInfo.WorkerThreadCount}");
        Assert(mod0.DetInfo.CrossPlatformDeterministic && mod0.DetInfo.JoltCommitSha == "cf16769bb0ede9c45d57d06068ff0689e9702f5c",
            $"Unexpected determinism info: {mod0.DetInfo}");
        Assert(mod0.FinalDigest != 0UL && mod0.FinalDigest == mod4.FinalDigest,
            $"Managed 0T vs 4T diverged: 0x{mod0.FinalDigest:X16} vs 0x{mod4.FinalDigest:X16}");
        Assert(modRewind.CorruptRejected, "Corrupted snapshot must be rejected atomically.");
        Assert(modRewind.FinalDigest == mod0.FinalDigest && modRewind.FinalBoxPos == mod0.FinalBoxPos,
            $"Snapshot rewind diverged: rewind=0x{modRewind.FinalDigest:X16} ({modRewind.FinalBoxPos}) vs ref=0x{mod0.FinalDigest:X16} ({mod0.FinalBoxPos})");

        // 3. Managed 1,000-box ST vs MT parity + timing telemetry.
        var (p50_0, tot_0, d1000_0) = Benchmark1000Boxes(0u, emptyReplay);
        var (p50_4, tot_4, d1000_4) = Benchmark1000Boxes(4u, emptyReplay);
        Assert(d1000_0 == d1000_4, $"1000-box 0T vs 4T diverged: 0x{d1000_0:X16} vs 0x{d1000_4:X16}");

        // 4. 32-world Physics3DBatchRunner parallel AI rollout, selective mask, broadcast snapshot reset & 0 B/tick alloc.
        const int worldCount = 32;
        static Physics3DBatchConfig MakeBatchCfg(uint workers) => new()
        {
            WorldCount = worldCount,
            BatchWorkerThreads = workers,
            WorldConfig = new Physics3DWorldConfig
            {
                MaxBodies = 256u,
                MaxBodyPairs = 1024u,
                MaxContactConstraints = 1024u,
                TempAllocatorBytes = 1024u * 1024u,
            },
        };

        using var batchSeq = Physics3DBatchRunner.Create(MakeBatchCfg(0u));
        using var batchPar = Physics3DBatchRunner.Create(MakeBatchCfg(4u));
        Assert(batchSeq.WorldCount == worldCount && batchSeq.WorkerThreadCount == 0, "Sequential batch config mismatch");
        Assert(batchPar.WorldCount == worldCount && batchPar.WorkerThreadCount == 4, "Parallel batch config mismatch");

        var seqActors = new Physics3DBodyHandle[worldCount];
        var parActors = new Physics3DBodyHandle[worldCount];
        for (int i = 0; i < worldCount; ++i)
        {
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0.0f, -0.5f, 0.0f), new Vector3(20.0f, 0.5f, 20.0f));
            floor.Entity = new EntityRef(MakeGuid(1u), 1UL);
            var actor = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 2.5f, 0.0f), new Vector3(0.5f, 0.5f, 0.5f), mass: 2.0f);
            actor.Entity = new EntityRef(MakeGuid(2u), 1UL);

            batchSeq.GetWorld(i).CreateBox(in floor);
            seqActors[i] = batchSeq.GetWorld(i).CreateBox(in actor);
            batchPar.GetWorld(i).CreateBox(in floor);
            parActors[i] = batchPar.GetWorld(i).CreateBox(in actor);
        }

        // Capture one tick-0 template snapshot from world 0 for parallel broadcast episode reset.
        _ = batchSeq.GetWorld(0).SaveSnapshot(Span<byte>.Empty, out int snapReq);
        byte[] templateSnap = new byte[snapReq];
        int snapLen = batchSeq.GetWorld(0).SaveSnapshot(templateSnap, out _);
        Assert(snapLen == snapReq, "Template snapshot save failed");

        byte[] mask = new byte[worldCount];
        ulong[] seqDigests1 = new ulong[worldCount];
        ulong[] parDigests1 = new ulong[worldCount];
        ulong[] parDigests2 = new ulong[worldCount];

        long RunBatchEpisode(Physics3DBatchRunner runner, Physics3DBodyHandle[] actors, ulong[] outDigests, out double elapsedMs)
        {
            long t0 = Stopwatch.GetTimestamp();
            long allocStart = GC.GetAllocatedBytesForCurrentThread();
            for (ulong tick = 1UL; tick <= 120UL; ++tick)
            {
                for (int i = 0; i < worldCount; ++i)
                {
                    mask[i] = (tick > 80UL && (i & 1) == 1) ? (byte)0 : (byte)1;
                    if (tick == 10UL)
                    {
                        runner.GetWorld(i).AddImpulse(actors[i], new Vector3((i - 15) * 0.4f, 4.5f, (i % 5) - 2.0f));
                    }
                }
                int stepped = runner.StepBatch(FixedDt, tick, mask);
                int expectedStepped = tick > 80UL ? worldCount / 2 : worldCount;
                if (stepped != expectedStepped)
                    throw new InvalidOperationException($"Expected {expectedStepped} stepped worlds, got {stepped}");
            }
            int dCount = runner.ComputeDigests(outDigests);
            if (dCount != worldCount)
                throw new InvalidOperationException($"Expected {worldCount} digests, got {dCount}");
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
            elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return allocDelta;
        }

        // Warmup 1 episode + reset so JIT and internal scratch buffers are warm before steady-state allocation measurement.
        _ = RunBatchEpisode(batchSeq, seqActors, seqDigests1, out _);
        _ = RunBatchEpisode(batchPar, parActors, parDigests1, out _);
        Assert(batchSeq.RestoreSnapshotAll(templateSnap) == worldCount, "Seq broadcast restore failed");
        Assert(batchPar.RestoreSnapshotAll(templateSnap) == worldCount, "Par broadcast restore failed");

        _ = RunBatchEpisode(batchSeq, seqActors, seqDigests1, out double seqMs);
        long parAlloc = RunBatchEpisode(batchPar, parActors, parDigests1, out double parMs);

        // Broadcast reset + second measured rollout to verify instant reset bit-exact parity & 0 B alloc across reset+step.
        long resetAllocStart = GC.GetAllocatedBytesForCurrentThread();
        int restoredCount = batchPar.RestoreSnapshotAll(templateSnap);
        long resetAlloc = GC.GetAllocatedBytesForCurrentThread() - resetAllocStart;
        Assert(restoredCount == worldCount, $"Expected {worldCount} restored worlds, got {restoredCount}");
        long parAlloc2 = RunBatchEpisode(batchPar, parActors, parDigests2, out _);

        for (int i = 0; i < worldCount; ++i)
        {
            Assert(seqDigests1[i] == parDigests1[i],
                $"Batch world {i} seq vs par diverged: 0x{seqDigests1[i]:X16} vs 0x{parDigests1[i]:X16}");
            Assert(parDigests2[i] == parDigests1[i],
                $"Batch world {i} post-reset rollout diverged: 0x{parDigests2[i]:X16} vs 0x{parDigests1[i]:X16}");
        }
        Assert(seqDigests1[0] != seqDigests1[1], "Distinct per-world impulses must diverge across worlds.");
        Assert(parAlloc == 0L && resetAlloc == 0L && parAlloc2 == 0L,
            $"Expected 0 B steady-state allocation across 32-world rollout & broadcast reset, got step1={parAlloc}B reset={resetAlloc}B step2={parAlloc2}B.");

        Console.WriteLine(
            $"[physics3d-p5] T12d passed: 0T/4T+rewind parity=OK, 1000-box 60t (0T p50={p50_0:F2}ms/{tot_0:F1}ms, 4T p50={p50_4:F2}ms/{tot_4:F1}ms), " +
            $"32-world batch 120t (seq={seqMs:F1}ms, par4T={parMs:F1}ms, alloc={parAlloc}+{resetAlloc} B).");
    }
}
