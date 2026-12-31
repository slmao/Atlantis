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

        // 5. Verify StepBatch managed cache/event readback (01), pending command rollback on restore (02), and atomic broadcast failure (08).
        VerifyBatchReadbackPendingRollbackAndBroadcastFailure();

        Console.WriteLine(
            $"[physics3d-p5] T12d passed: 0T/4T+rewind parity=OK, 1000-box 60t (0T p50={p50_0:F2}ms/{tot_0:F1}ms, 4T p50={p50_4:F2}ms/{tot_4:F1}ms), " +
            $"32-world batch 120t (seq={seqMs:F1}ms, par4T={parMs:F1}ms, alloc={parAlloc}+{resetAlloc} B).");
    }

    private static void VerifyBatchReadbackPendingRollbackAndBroadcastFailure()
    {
        static float RaycastBoxCenterY(IPhysics3DView w, float halfY = 0.5f)
        {
            var q = Physics3DQueryDesc.Raycast(new Vector3(0.0f, 20.0f, 0.0f), -Vector3.UnitY, 40.0f, closestOnly: true);
            Span<Physics3DQueryHit> hits = stackalloc Physics3DQueryHit[4];
            return w.Raycast(in q, hits, out _) > 0 ? (hits[0].Point.Y - halfY) : float.NaN;
        }
        static byte[] SaveAll(IPhysics3DView w)
        {
            _ = w.SaveSnapshot(Span<byte>.Empty, out int req);
            byte[] buf = new byte[req];
            Assert(w.SaveSnapshot(buf, out _) == req, "SaveSnapshot failed");
            return buf;
        }
        static Physics3DBatchConfig MakeCfg(uint worlds, uint workers) => new()
        {
            WorldCount = worlds,
            BatchWorkerThreads = workers,
            WorldConfig = new Physics3DWorldConfig
            {
                MaxBodies = 64u,
                MaxBodyPairs = 512u,
                MaxContactConstraints = 512u,
                TempAllocatorBytes = 1024u * 1024u,
            },
        };

        // (01) StepBatch refreshes TryGetBodyState, LastChangedBodies, LastContactEvents & respects activeMask pause/resume (0T & 2T).
        foreach (uint workers in new uint[] { 0u, 2u })
        {
            using var batch = Physics3DBatchRunner.Create(MakeCfg(2u, workers));
            IPhysics3DView w0 = batch.GetWorld(0);
            IPhysics3DView w1 = batch.GetWorld(1);
            var floor = BoxBodyCreateDesc.CreateStatic(new Vector3(0.0f, -0.5f, 0.0f), new Vector3(20.0f, 0.5f, 20.0f), new EntityRef(MakeGuid(1u), 1UL));
            var box = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.5f), 2.0f, new EntityRef(MakeGuid(2u), 1UL));
            w0.CreateBox(in floor);
            Physics3DBodyHandle h0 = w0.CreateBox(in box);
            w1.CreateBox(in floor);
            Physics3DBodyHandle h1 = w1.CreateBox(in box);

            for (ulong t = 1UL; t <= 30UL; ++t)
            {
                batch.StepBatch(FixedDt, t);
            }
            Assert(w0.TryGetBodyState(h0, out Physics3DBodyState st30), $"01({workers}T): TryGetBodyState failed");
            float rayY = RaycastBoxCenterY(w0);
            Assert(MathF.Abs(rayY - st30.Position.Y) < 0.0001f && w0.LastChangedBodies.Length == 1,
                $"01({workers}T): cachedY={st30.Position.Y} rayY={rayY} changed={w0.LastChangedBodies.Length}");

            // Pause world 1 via activeMask while world 0 falls onto floor and emits ContactEnter.
            Assert(w1.TryGetBodyState(h1, out Physics3DBodyState w1PausedRef), "01: w1 paused baseline failed");
            ReadOnlySpan<byte> mask = [1, 0];
            bool sawContactEnter = false;
            for (ulong t = 31UL; t <= 90UL; ++t)
            {
                Assert(batch.StepBatch(FixedDt, t, mask) == 1, "01: masked StepBatch count mismatch");
                foreach (ref readonly PhysicsContactEvent ev in w0.LastContactEvents)
                {
                    if (ev.Phase == Physics3DEventPhase.Enter) sawContactEnter = true;
                }
            }
            Assert(sawContactEnter, $"01({workers}T): expected ContactEnter in w0.LastContactEvents during StepBatch");
            Assert(w1.TryGetBodyState(h1, out Physics3DBodyState w1StillPaused) && w1StillPaused.Position == w1PausedRef.Position,
                $"01({workers}T): masked-out world 1 cached state must stay frozen");
            // Resume world 1 cleanly.
            batch.StepBatch(FixedDt, 91UL);
            Assert(w1.TryGetBodyState(h1, out Physics3DBodyState w1Resumed) && w1Resumed.Position.Y < w1PausedRef.Position.Y,
                $"01({workers}T): resumed world 1 must update cached state");
        }

        // (02) RestoreSnapshot reverses uncommitted Create/Destroy on managed tables (and keeps them on failed restore).
        {
            using var batch = Physics3DBatchRunner.Create(MakeCfg(2u, 0u));
            IPhysics3DView w0 = batch.GetWorld(0);
            IPhysics3DView w1 = batch.GetWorld(1);
            var boxA = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.5f), 2.0f, new EntityRef(MakeGuid(10u), 1UL));
            var boxB = BoxBodyCreateDesc.CreateDynamic(new Vector3(2.0f, 9.0f, 0.0f), new Vector3(0.5f), 2.0f, new EntityRef(MakeGuid(11u), 1UL));
            Physics3DBodyHandle a0 = w0.CreateBox(in boxA);
            Physics3DBodyHandle a1 = w1.CreateBox(in boxA);
            batch.StepBatch(FixedDt, 1UL);
            byte[] snap1 = SaveAll(w0);

            // (a) Create-only pending -> restore cancels B, and even after slot reuse B remains permanently invalid.
            Physics3DBodyHandle bCreateOnly = w0.CreateBox(in boxB);
            w0.RestoreSnapshot(snap1);
            Assert(w0.TryGetBodyState(a0, out _) && !w0.TryGetBodyState(bCreateOnly, out _),
                "02a: create-only pending must be cancelled on restore");
            Physics3DBodyHandle reused = w0.CreateBox(in boxB);
            Assert(reused != bCreateOnly && !w0.TryGetBodyState(bCreateOnly, out _),
                "02a: cancelled create handle must remain permanently invalid after slot reuse");
            w0.RestoreSnapshot(snap1);

            // (b) Destroy-only pending -> restore keeps A visible and usable for AddImpulse + step.
            w0.DestroyBody(a0);
            w0.RestoreSnapshot(snap1);
            Assert(w0.TryGetBodyState(a0, out _), "02b: destroy-only pending must be undone on restore");

            // (c) Create-then-destroy same handle -> restore cancels both cleanly.
            Physics3DBodyHandle ephemeral = w0.CreateBox(in boxB);
            w0.DestroyBody(ephemeral);
            w0.RestoreSnapshot(snap1);
            Assert(w0.TryGetBodyState(a0, out _) && !w0.TryGetBodyState(ephemeral, out _),
                "02c: create-then-destroy pending must be undone cleanly on restore");

            // (d) Mixed destroy(A) + create(B), failed restore keeps pending intact, then valid restore undoes both.
            w0.DestroyBody(a0);
            Physics3DBodyHandle phantom = w0.CreateBox(in boxB);
            byte[] badSnap = (byte[])snap1.Clone();
            badSnap[^1] ^= 0xFF;
            Assert(!w0.TryRestoreSnapshot(badSnap, out _), "02d: corrupted snapshot must fail");
            Assert(!w0.TryGetBodyState(a0, out _) && w0.TryGetBodyState(phantom, out _),
                "02d: failed TryRestoreSnapshot must preserve pending commands untouched");
            w0.RestoreSnapshot(snap1);
            Assert(w0.TryGetBodyState(a0, out _) && !w0.TryGetBodyState(phantom, out _),
                "02d: valid RestoreSnapshot must restore A and cancel phantom B");

            // (e) Repeated restore + broadcast restore with pending edits across worlds.
            w0.DestroyBody(a0);
            Physics3DBodyHandle p0 = w0.CreateBox(in boxB);
            Physics3DBodyHandle p1 = w1.CreateBox(in boxB);
            Assert(batch.RestoreSnapshotAll(snap1) == 2, "02e: broadcast restore failed");
            Assert(w0.TryGetBodyState(a0, out _) && !w0.TryGetBodyState(p0, out _) &&
                   w1.TryGetBodyState(a1, out _) && !w1.TryGetBodyState(p1, out _),
                "02e: broadcast restore must undo pending create/destroy on every world");

            // A must accept AddImpulse and step cleanly after restore.
            w0.AddImpulse(a0, new Vector3(5.0f, 0.0f, 0.0f));
            batch.StepBatch(FixedDt, 2UL);
            Assert(w0.TryGetBodyState(a0, out Physics3DBodyState aMoved) && aMoved.Position.X > 0.01f,
                "02: restored original handle A must respond to impulse and step");
        }

        // (08) Broadcast restore failure keeps ALL worlds untouched (native == managed, 0T & 2T, mismatch at index 0 & last).
        foreach (uint workers in new uint[] { 0u, 2u })
        {
            foreach (int badIdx in new[] { 0, 1 })
            {
                int goodIdx = badIdx == 0 ? 1 : 0;
                using var batch = Physics3DBatchRunner.Create(MakeCfg(2u, workers));
                IPhysics3DView wGood = batch.GetWorld(goodIdx);
                var box = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.5f), 2.0f, new EntityRef(MakeGuid(20u), 1UL));
                Physics3DBodyHandle hGood = wGood.CreateBox(in box);

                batch.StepBatch(FixedDt, 1UL);
                byte[] tick1Snap = SaveAll(wGood);
                for (ulong t = 2UL; t <= 30UL; ++t) batch.StepBatch(FixedDt, t);

                Assert(wGood.TryGetBodyState(hGood, out Physics3DBodyState beforeState), "08: pre-check state failed");
                float nativeBefore = RaycastBoxCenterY(wGood);
                Assert(MathF.Abs(nativeBefore - beforeState.Position.Y) < 0.0001f, "08: pre-check parity failed");

                // Also queue a pending create on wGood to verify failed broadcast leaves pending queue intact.
                Physics3DBodyHandle pendingExtra = wGood.CreateBox(
                    BoxBodyCreateDesc.CreateDynamic(new Vector3(4.0f, 8.0f, 0.0f), new Vector3(0.5f), 1.0f, new EntityRef(MakeGuid(21u), 1UL)));

                bool threw = false;
                try { batch.RestoreSnapshotAll(tick1Snap); }
                catch (InvalidOperationException) { threw = true; }
                Assert(threw, $"08({workers}T,bad={badIdx}): incompatible broadcast must throw");

                float nativeAfter = RaycastBoxCenterY(wGood);
                Assert(wGood.GetStats().StepCount == 30UL, $"08({workers}T,bad={badIdx}): stepCount mutated on failed broadcast");
                Assert(wGood.TryGetBodyState(hGood, out Physics3DBodyState afterState) &&
                       MathF.Abs(nativeAfter - afterState.Position.Y) < 0.0001f &&
                       MathF.Abs(nativeAfter - nativeBefore) < 0.0001f,
                    $"08({workers}T,bad={badIdx}): native/managed diverged after failed broadcast ({nativeAfter} vs {afterState.Position.Y})");
                Assert(wGood.TryGetBodyState(pendingExtra, out _),
                    $"08({workers}T,bad={badIdx}): pending command on valid world must remain intact after failed broadcast");

                // Next usable tick must still be 31 and flush pendingExtra cleanly.
                batch.StepBatch(FixedDt, 31UL);
                Assert(wGood.GetStats().StepCount == 31UL && wGood.GetStats().LiveBodies == 2u,
                    $"08({workers}T,bad={badIdx}): subsequent tick 31 failed after rejected broadcast");
            }
        }

        // (03 / Spec 0364 T13c) APSN v2 immutable geometry topology check: differing box extents (0.5m vs 1.5m)
        // and synthetic APSN v1 header must be rejected atomically in single-world and broadcast restores.
        {
            using var batch = Physics3DBatchRunner.Create(MakeCfg(2u, 2u));
            IPhysics3DView wSmall = batch.GetWorld(0);
            IPhysics3DView wLarge = batch.GetWorld(1);
            var smallBox = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.5f), 2.0f, new EntityRef(MakeGuid(30u), 1UL));
            var largeBox = BoxBodyCreateDesc.CreateDynamic(new Vector3(0.0f, 10.0f, 0.0f), new Vector3(1.5f), 2.0f, new EntityRef(MakeGuid(30u), 1UL));
            wSmall.CreateBox(in smallBox);
            wLarge.CreateBox(in largeBox);

            batch.StepBatch(FixedDt, 1UL);
            byte[] snapSmall = SaveAll(wSmall);
            float largeTopBefore = RaycastBoxCenterY(wLarge, halfY: 1.5f) + 1.5f;
            Assert(!wLarge.TryRestoreSnapshot(snapSmall, out string? geomErr) && !string.IsNullOrEmpty(geomErr),
                "03: APSN v2 must reject restoring 0.5m box snapshot into 1.5m box world");
            float largeTopAfter = RaycastBoxCenterY(wLarge, halfY: 1.5f) + 1.5f;
            Assert(MathF.Abs(largeTopAfter - largeTopBefore) < 0.0001f,
                $"03: target world mutated after rejected geometry mismatch ({largeTopBefore} -> {largeTopAfter})");

            // Synthetic v1 header (u16 formatVersion at bytes [4..5]; [6..7] is u16 headerSize=64) must fail explicitly.
            byte[] v1Snap = (byte[])snapSmall.Clone();
            v1Snap[4] = 1;
            v1Snap[5] = 0;
            Assert(!wSmall.TryRestoreSnapshot(v1Snap, out string? verErr) &&
                   verErr is not null && verErr.Contains("formatVersion", StringComparison.Ordinal),
                $"03: expected explicit formatVersion error for APSN v1 blob, got: {verErr}");

            // Batch broadcast must reject atomically when world 1 differs in box extent.
            batch.StepBatch(FixedDt, 2UL);
            ulong smallDigestBefore = wSmall.ComputeStateDigest();
            bool broadcastThrew = false;
            try { batch.RestoreSnapshotAll(snapSmall); }
            catch (InvalidOperationException) { broadcastThrew = true; }
            Assert(broadcastThrew && wSmall.ComputeStateDigest() == smallDigestBefore,
                "03: broadcast RestoreSnapshotAll with mismatched box geometry must fail atomically");
        }
    }
}
