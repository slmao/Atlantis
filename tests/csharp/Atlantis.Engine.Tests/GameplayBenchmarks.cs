using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Tests;

// Pure-value benchmark components verified by Atlantis.Engine.Generators (Spec 0225 R2).
[AtlantisComponent]
public partial struct BenchVelocity
{
    public Vector3 Velocity;
    public float Lifetime;
}

[AtlantisComponent]
public partial struct BenchHealth
{
    public float Current;
    public float Max;
    public int Team;
}

[AtlantisComponent]
public partial struct BenchDecision
{
    public int State;
    public float Cooldown;
    public Vector3 Target;
}

internal readonly struct BenchEvent
{
    public readonly EntityGuid Source;
    public readonly EntityGuid Target;
    public readonly uint Kind;
    public readonly float Value;

    public BenchEvent(EntityGuid source, EntityGuid target, uint kind, float value)
    {
        Source = source;
        Target = target;
        Kind = kind;
        Value = value;
    }
}

// Reproducible gameplay scale stress benchmark harness emitting atlantis.gameplay_benchmark/1 (Spec 0225 R2-R4, ADR 0266).
internal static class GameplayBenchmarks
{
    public const string SchemaId = "atlantis.gameplay_benchmark/1";
    private const float FixedDt = 1.0f / 60.0f;

    public sealed record EnvironmentMetadata(
        string Cpu,
        int Cores,
        long RamBytes,
        string Os,
        string Gpu,
        string Driver,
        string DotnetVersion,
        string Configuration,
        int DisplayRefreshHz,
        string SyncMode,
        string GitCommit);

    public sealed record BenchmarkCaseResult(
        string Name,
        string Category,
        int Scale,
        ulong Frames,
        double TickP50Ms,
        double TickP95Ms,
        double TickP99Ms,
        double TickMaxMs,
        double ManagedTickMs,
        double BoundaryMs,
        long BoundaryCrossings,
        double NativeFrameMs,
        double AllocatedBytesPerFrame,
        int GcGen0,
        int GcGen1,
        int GcGen2,
        long PeakWorkingSetBytes,
        long? JsonBytes = null,
        double? ParseMs = null,
        double? BindMs = null,
        long? SwapPeakManagedBytes = null,
        double? FirstFrameMs = null,
        long? NetHeapDeltaBytes = null);

    public sealed record SoakSample(
        double ElapsedSec,
        ulong Ticks,
        int Swaps,
        int GcGen0,
        int GcGen1,
        int GcGen2,
        long ManagedHeapBytes,
        long WorkingSetBytes);

    public sealed record BenchmarkReport(
        string Schema,
        string Mode,
        uint Seed,
        int WarmupFrames,
        int MeasuredFrames,
        EnvironmentMetadata Environment,
        IReadOnlyList<BenchmarkCaseResult> Cases,
        IReadOnlyList<SoakSample> SoakSamples);

    public static void Run(Dictionary<string, string> opts)
    {
        string mode = GetStr(opts, "--mode", "smoke").ToLowerInvariant();
        if (mode is not ("smoke" or "full" or "live" or "soak" or "all" or "live-case"))
            throw new ArgumentException($"Unsupported --mode '{mode}' (expected smoke|full|live|soak|all|live-case).");

        uint seed = GetUInt(opts, "--seed", 20260225u);
        int warmup = GetInt(opts, "--warmup", mode == "smoke" ? 4 : (mode == "live" ? 4 : 8));
        int frames = GetInt(opts, "--frames", mode == "smoke" ? 12 : (mode == "live" ? 15 : 40));
        int soakSeconds = GetInt(opts, "--soak-seconds", mode == "soak" ? 30 : 0);
        string? outJson = opts.TryGetValue("--out", out string? o) ? o : null;
        string? outSummary = opts.TryGetValue("--summary", out string? s) ? s : null;

        EnvironmentMetadata env = CaptureEnvironment(opts, mode);
        var cases = new List<BenchmarkCaseResult>();
        var soakSamples = new List<SoakSample>();

        if (mode is "smoke" or "full" or "all")
        {
            int[] entityScales = mode == "smoke" ? new[] { 256 } : new[] { 1000, 10000, 100000 };
            foreach (int n in entityScales)
            {
                int caseFrames = n >= 100000 ? Math.Min(frames, 12) : frames;
                int caseWarmup = n >= 100000 ? Math.Min(warmup, 3) : warmup;
                cases.Add(RunHeadlessTransformAccess(n, batched: false, caseWarmup, caseFrames, seed));
                cases.Add(RunHeadlessTransformAccess(n, batched: true, caseWarmup, caseFrames, seed));
                cases.Add(RunHeadlessMultiComponentQuery(n, caseWarmup, caseFrames, seed));
            }

            int projCount = mode == "smoke" ? 256 : 10000;
            cases.Add(RunHeadlessProjectiles(projCount, warmup, frames, seed));

            int[] triggerScales = mode == "smoke" ? new[] { 64, 256 } : new[] { 1000, 10000 };
            foreach (int t in triggerScales)
            {
                int tFrames = t >= 10000 ? Math.Min(frames, 15) : frames;
                cases.Add(RunHeadlessTriggers(t, actorCount: 16, warmup, tFrames, seed));
            }

            int churnCount = mode == "smoke" ? 128 : 1000;
            cases.Add(RunHeadlessSpawnDestroy(churnCount, warmup, Math.Min(frames, 25), seed));

            int eventCount = mode == "smoke" ? 256 : 10000;
            BenchmarkCaseResult evRes = RunHeadlessEvents(eventCount, warmup, frames, seed);
            if (evRes.AllocatedBytesPerFrame > 0.0)
                throw new InvalidOperationException($"Expected zero steady-state allocations in {evRes.Name}, got {evRes.AllocatedBytesPerFrame:F2} B/frame.");
            cases.Add(evRes);

            int[] scScales = mode == "smoke" ? new[] { 128, 256 } : new[] { 1000, 10000 };
            foreach (int sc in scScales)
                cases.Add(RunSceneComponentsScale(sc, seed));

            int soakTicks = mode == "smoke" ? 200 : 1000;
            int soakSwaps = mode == "smoke" ? 20 : 100;
            cases.Add(RunMemorySoak(soakTicks, soakSwaps, soakSeconds: mode == "all" ? soakSeconds : 0, seed, soakSamples));
        }
        else if (mode == "soak")
        {
            cases.Add(RunMemorySoak(targetTicks: 1000, targetSwaps: 100, soakSeconds: Math.Max(5, soakSeconds), seed, soakSamples));
        }

        if (mode == "live-case")
        {
            string caseName = RequireOpt(opts, "--live-case");
            int liveFrames = Math.Max(4, frames);
            BenchmarkCaseResult single = caseName switch
            {
                "live_single_transform_1k" => RunLiveTransformAccess(opts, 1000, batched: false, liveFrames, seed),
                "live_batch_transform_1k" => RunLiveTransformAccess(opts, 1000, batched: true, liveFrames, seed),
                "live_single_transform_10k" => RunLiveTransformAccess(opts, 10000, batched: false, liveFrames, seed),
                "live_batch_transform_10k" => RunLiveTransformAccess(opts, 10000, batched: true, liveFrames, seed),
                "live_projectiles_1k" => RunLiveProjectiles(opts, 1000, liveFrames, seed),
                "live_projectiles_10k" => RunLiveProjectiles(opts, 10000, liveFrames, seed),
                "live_spawn_destroy_1k" => RunLiveSpawnDestroy(opts, 1000, liveFrames, seed),
                _ => throw new ArgumentException($"Unknown --live-case '{caseName}'."),
            };
            cases.Add(single);
        }
        else if (mode is "live" or "all")
        {
            int live1kFrames = Math.Max(5, mode == "all" ? 15 : frames);
            int live10kFrames = Math.Max(5, Math.Min(live1kFrames, 10));
            var plan = new (string Name, int Frames)[]
            {
                ("live_single_transform_1k", live1kFrames),
                ("live_batch_transform_1k", live1kFrames),
                ("live_single_transform_10k", Math.Min(live10kFrames, 5)),
                ("live_batch_transform_10k", live10kFrames),
                ("live_projectiles_1k", live1kFrames),
                ("live_projectiles_10k", live10kFrames),
                ("live_spawn_destroy_1k", live10kFrames),
            };
            foreach (var (name, caseFrames) in plan)
                cases.Add(RunLiveCaseInChildProcess(opts, name, caseFrames, seed));
        }

        var report = new BenchmarkReport(SchemaId, mode, seed, warmup, frames, env, cases, soakSamples);
        string json = SerializeReportJson(report);
        ValidateReportJson(json, cases.Count);
        string summary = FormatMarkdownSummary(report);

        if (!string.IsNullOrWhiteSpace(outJson))
        {
            SaveAtomic(outJson!, json);
        }
        if (!string.IsNullOrWhiteSpace(outSummary))
        {
            SaveAtomic(outSummary!, summary);
        }

        Console.WriteLine(summary);
    }

    private static BenchmarkCaseResult RunHeadlessTransformAccess(int count, bool batched, int warmup, int frames, uint seed)
    {
        var world = new HeadlessWorldView();
        var guids = new EntityGuid[count];
        var transforms = new TransformData[count];
        var rng = new XorShift32(seed ^ (uint)(batched ? 0x1111 : 0x2222));
        for (int i = 0; i < count; ++i)
        {
            guids[i] = MakeBenchGuid(1u, (uint)(i + 1));
            var t = new TransformData(new Vector3(rng.NextFloat(-50f, 50f), rng.NextFloat(0f, 10f), rng.NextFloat(-50f, 50f)), Vector3.Zero, Vector3.One);
            world.SeedEntity(guids[i], t);
            transforms[i] = t;
        }

        IWorldView worldView = world;
        void Step()
        {
            if (batched)
            {
                worldView.GetTransforms(guids, transforms);
                for (int i = 0; i < count; ++i)
                {
                    Vector3 p = transforms[i].Position;
                    transforms[i] = new TransformData(new Vector3(p.X + 0.01f, p.Y, p.Z), transforms[i].EulerAnglesRadians, transforms[i].Scale);
                }
                worldView.SetTransforms(guids, transforms);
            }
            else
            {
                for (int i = 0; i < count; ++i)
                {
                    TransformData t = world.GetTransform(guids[i]);
                    world.SetTransform(guids[i], new TransformData(new Vector3(t.Position.X + 0.01f, t.Position.Y, t.Position.Z), t.EulerAnglesRadians, t.Scale));
                }
            }
        }

        string label = $"headless_{(batched ? "batch" : "single")}_transform_{FormatScale(count)}";
        return MeasureLoop(label, "headless_logic", count, warmup, frames, Step);
    }

    private static BenchmarkCaseResult RunHeadlessMultiComponentQuery(int count, int warmup, int frames, uint seed)
    {
        var store = new ComponentStore();
        var rng = new XorShift32(seed ^ 0x3333u);
        for (int i = 0; i < count; ++i)
        {
            EntityGuid g = MakeBenchGuid(2u, (uint)(i + 1));
            store.Set(g, new BenchVelocity { Velocity = new Vector3(rng.NextFloat(-5f, 5f), 0f, rng.NextFloat(-5f, 5f)), Lifetime = 60f });
            store.Set(g, new BenchHealth { Current = 100f, Max = 100f, Team = i & 3 });
            store.Set(g, new BenchDecision { State = i % 3, Cooldown = 1.0f, Target = new Vector3(1f, 0f, 2f) });
        }

        float checksum = 0f;
        void Step()
        {
            foreach (ComponentRow<BenchVelocity, BenchHealth, BenchDecision> row in store.Query<BenchVelocity, BenchHealth, BenchDecision>())
            {
                row.First.Lifetime -= FixedDt;
                row.First.Velocity += (row.Third.Target - row.First.Velocity) * (0.05f * FixedDt);
                if (row.Second.Current > 0f) checksum += row.First.Velocity.X;
            }
        }
        BenchmarkCaseResult res = MeasureLoop($"headless_multicomp_query_{FormatScale(count)}", "headless_logic", count, warmup, frames, Step);
        if (float.IsNaN(checksum)) throw new InvalidOperationException("NaN in multicomp query");
        return res;
    }

    private static BenchmarkCaseResult RunHeadlessProjectiles(int count, int warmup, int frames, uint seed)
    {
        var world = new HeadlessWorldView();
        var store = new ComponentStore();
        var guids = new EntityGuid[count];
        var transforms = new TransformData[count];
        var rng = new XorShift32(seed ^ 0x4444u);
        for (int i = 0; i < count; ++i)
        {
            EntityGuid g = MakeBenchGuid(3u, (uint)(i + 1));
            guids[i] = g;
            var t = new TransformData(new Vector3(rng.NextFloat(-20f, 20f), 1.5f, rng.NextFloat(-20f, 20f)), Vector3.Zero, Vector3.One);
            world.SeedEntity(g, t);
            transforms[i] = t;
            store.Set(g, new BenchVelocity { Velocity = new Vector3(rng.NextFloat(-12f, 12f), 0.2f, rng.NextFloat(-12f, 12f)), Lifetime = 10f });
        }

        int cursor = 0;
        ComponentVisitor<BenchVelocity> integrate = (EntityGuid entity, ref BenchVelocity v) =>
        {
            v.Lifetime -= FixedDt;
            if (v.Lifetime <= 0f) v.Lifetime = 10f;
            int idx = cursor++;
            Vector3 p = transforms[idx].Position + v.Velocity * FixedDt;
            transforms[idx] = new TransformData(p, transforms[idx].EulerAnglesRadians, transforms[idx].Scale);
        };

        IWorldView worldView = world;
        void Step()
        {
            worldView.GetTransforms(guids, transforms);
            cursor = 0;
            store.ForEach(integrate);
            worldView.SetTransforms(guids, transforms);
        }

        return MeasureLoop($"headless_projectiles_{FormatScale(count)}", "headless_logic", count, warmup, frames, Step);
    }

    private static BenchmarkCaseResult RunHeadlessTriggers(int triggerCount, int actorCount, int warmup, int frames, uint seed)
    {
        var physics = new PhysicsWorld();
        var store = new ComponentStore();
        var rng = new XorShift32(seed ^ 0x5555u);
        for (int i = 0; i < triggerCount; ++i)
        {
            EntityGuid g = MakeBenchGuid(4u, (uint)(i + 1));
            float x = (i % 64) * 2.5f;
            float z = (i / 64) * 2.5f;
            physics.AddTriggerBox(g, Aabb.FromCenterHalfExtents(new Vector3(x, 1f, z), new Vector3(0.9f, 1f, 0.9f)), "zone", PhysicsLayers.Player);
            if ((i & 7) == 0)
                physics.AddStaticBox(MakeBenchGuid(5u, (uint)(i + 1)), Aabb.FromCenterHalfExtents(new Vector3(x, 0f, z), new Vector3(1.1f, 0.2f, 1.1f)));
        }

        var actors = new EntityGuid[actorCount];
        var actorPos = new Vector3[actorCount];
        var eventsScratch = new List<TriggerEvent>(32);
        for (int a = 0; a < actorCount; ++a)
        {
            actors[a] = MakeBenchGuid(6u, (uint)(a + 1));
            actorPos[a] = new Vector3(rng.NextFloat(0f, 32f), 1f, rng.NextFloat(0f, 32f));
            store.Set(actors[a], new BenchDecision { State = 0, Cooldown = 0.5f, Target = Vector3.Zero });
        }

        int totalEvents = 0;
        void Step()
        {
            for (int a = 0; a < actorCount; ++a)
            {
                Vector3 p = actorPos[a] + new Vector3(0.35f, 0f, 0.15f);
                if (p.X > 150f) p.X -= 150f;
                if (p.Z > 150f) p.Z -= 150f;
                actorPos[a] = p;
                Aabb box = Aabb.FromCenterHalfExtents(p, new Vector3(0.4f, 0.9f, 0.4f));
                totalEvents += physics.EvaluateTriggers(actors[a], in box, PhysicsLayers.Player, eventsScratch);
                _ = physics.Raycast(p + new Vector3(0f, 1f, 0f), -Vector3.UnitY, 4.0f, PhysicsLayers.World, out _);
                if (store.TryGet(actors[a], out BenchDecision dec))
                {
                    dec.State = eventsScratch.Count;
                    dec.Cooldown = MathF.Max(0f, dec.Cooldown - FixedDt);
                    store.Set(actors[a], in dec);
                }
            }
        }

        BenchmarkCaseResult res = MeasureLoop($"headless_triggers_{FormatScale(triggerCount)}", "headless_logic", triggerCount, warmup, frames, Step);
        if (totalEvents < 0) throw new InvalidOperationException("invalid trigger count");
        return res;
    }

    private static BenchmarkCaseResult RunHeadlessSpawnDestroy(int churnCount, int warmup, int frames, uint seed)
    {
        var world = new HeadlessWorldView();
        var components = new ComponentStore();
        var module = new HeadlessChurnModule(churnCount, warmup);
        var replay = new InputReplay(AssetGuid.Parse("22500000-0000-4000-8000-000000000001"), FixedDt, (ulong)(warmup + frames), Array.Empty<InputReplayEvent>());
        ulong ticks = ReplayRunner.RunHeadless(module, world, replay, out FrameTimingSummary timing, components: components);
        if (ticks != (ulong)(warmup + frames))
            throw new InvalidOperationException($"Expected {warmup + frames} ticks, got {ticks}");
        if (components.Count<BenchVelocity>() != 0)
            throw new InvalidOperationException($"Expected 0 lingering BenchVelocity components after destroy, got {components.Count<BenchVelocity>()}");

        return BuildResultFromSamples(
            $"headless_spawn_destroy_{FormatScale(churnCount)}",
            "headless_logic",
            churnCount,
            module.Samples,
            module.MeasuredAllocatedBytes,
            module.MeasuredGc0,
            module.MeasuredGc1,
            module.MeasuredGc2,
            boundaryMs: 0.0,
            boundaryCrossings: 0,
            nativeFrameMs: 0.0,
            peakWs: timing.PeakWorkingSetBytes);
    }

    private static BenchmarkCaseResult RunHeadlessEvents(int eventCount, int warmup, int frames, uint seed)
    {
        var bus = new EventBus();
        EntityGuid src = MakeBenchGuid(7u, 1u);
        EntityGuid dst = MakeBenchGuid(7u, 2u);
        double accum = 0.0;

        void Step()
        {
            bus.AdvanceTick();
            for (int i = 0; i < eventCount; ++i)
            {
                var ev = new BenchEvent(src, dst, (uint)(i & 7), i * 0.001f);
                bus.Publish(in ev);
            }
            ReadOnlySpan<BenchEvent> events = bus.Read<BenchEvent>();
            for (int i = 0; i < events.Length; ++i)
            {
                ref readonly BenchEvent ev = ref events[i];
                if ((ev.Kind & 1u) == 0u) accum += ev.Value;
                else accum -= ev.Value * 0.5;
            }
        }

        BenchmarkCaseResult res = MeasureLoop($"headless_events_{FormatScale(eventCount)}", "headless_logic", eventCount, warmup, frames, Step);
        if (double.IsNaN(accum)) throw new InvalidOperationException("NaN in event loop");
        return res;
    }

    private static BenchmarkCaseResult RunSceneComponentsScale(int instanceCount, uint seed)
    {
        AssetGuid sceneGuid = AssetGuid.Parse("22500000-0000-4000-8000-000000000010");
        var entities = new HashSet<EntityGuid>(instanceCount);
        var world = new HeadlessWorldView();
        var sb = new StringBuilder(instanceCount * 220);
        sb.Append("{\n  \"schema\": \"atlantis.scene_components/1\",\n  \"scene\": \"").Append(sceneGuid).Append("\",\n  \"entities\": [\n");
        for (int i = 0; i < instanceCount; ++i)
        {
            EntityGuid g = MakeBenchGuid(8u, (uint)(i + 1));
            entities.Add(g);
            float x = (i % 100) * 1.5f;
            float z = (i / 100) * 1.5f;
            world.SeedEntity(g, new TransformData(new Vector3(x, 0f, z), Vector3.Zero, Vector3.One));
            bool isTrigger = (i & 1) == 1;
            sb.Append("    {\"entity\": \"").Append(g).Append("\", \"components\": [{\"type\": \"")
              .Append(isTrigger ? BuiltInComponents.TriggerBoxTypeName : BuiltInComponents.BoxColliderTypeName)
              .Append("\", \"fields\": {\"Enabled\": 1, \"InheritRotation\": 0, \"InheritScale\": 1, \"LayerMask\": 1, \"LocalCenter\": [0, 0, 0], \"LocalHalfExtents\": [0.5, 0.5, 0.5]");
            if (isTrigger) sb.Append(", \"TagId\": 1");
            sb.Append(i + 1 < instanceCount ? "}}]},\n" : "}}]}\n");
        }
        sb.Append("  ]\n}\n");
        string jsonText = sb.ToString();
        long jsonBytes = Encoding.UTF8.GetByteCount(jsonText);

        SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
        GameplaySchemaDocument schema = BuiltInComponents.SchemaDocument;

        // Warm JIT on tiny parse before measuring exact scale load.
        var activeStore = new ComponentStore();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        long heapBefore = GC.GetTotalMemory(false);
        long allocBefore = GC.GetTotalAllocatedBytes(false);
        int gc0Before = GC.CollectionCount(0), gc1Before = GC.CollectionCount(1), gc2Before = GC.CollectionCount(2);

        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        long tParse0 = Stopwatch.GetTimestamp();
        SceneComponentParseResult parsed = SceneComponents.ParseAndValidate(jsonText, "bench.components.json", schema, entities, sceneGuid);
        double parseMs = (Stopwatch.GetTimestamp() - tParse0) * ticksToMs;
        if (!parsed.IsOk || parsed.Document is null)
            throw new InvalidOperationException($"SceneComponents parse failed for {instanceCount}: {parsed.Diagnostics[0].Message}");

        long tBind0 = Stopwatch.GetTimestamp();
        PreparedSceneComponents prep = SceneComponents.PrepareFromDocument(parsed.Document, binders);
        double bindMs = (Stopwatch.GetTimestamp() - tBind0) * ticksToMs;
        if (!prep.IsOk || prep.ComponentCount != instanceCount)
            throw new InvalidOperationException($"SceneComponents bind failed for {instanceCount}");

        long swapPeakManaged = Math.Max(0L, GC.GetTotalMemory(false) - heapBefore);
        prep.CommitTo(activeStore);

        var physics = new PhysicsWorld();
        long tFirst0 = Stopwatch.GetTimestamp();
        physics.SyncFromScene(world, activeStore);
        double firstFrameMs = (Stopwatch.GetTimestamp() - tFirst0) * ticksToMs;

        long totalAlloc = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocBefore);
        int gc0 = Math.Max(0, GC.CollectionCount(0) - gc0Before);
        int gc1 = Math.Max(0, GC.CollectionCount(1) - gc1Before);
        int gc2 = Math.Max(0, GC.CollectionCount(2) - gc2Before);
        double totalMs = parseMs + bindMs + firstFrameMs;

        return new BenchmarkCaseResult(
            Name: $"scene_components_{FormatScale(instanceCount)}",
            Category: "scene_load",
            Scale: instanceCount,
            Frames: 1,
            TickP50Ms: totalMs,
            TickP95Ms: totalMs,
            TickP99Ms: totalMs,
            TickMaxMs: totalMs,
            ManagedTickMs: totalMs,
            BoundaryMs: 0.0,
            BoundaryCrossings: 0,
            NativeFrameMs: 0.0,
            AllocatedBytesPerFrame: totalAlloc,
            GcGen0: gc0,
            GcGen1: gc1,
            GcGen2: gc2,
            PeakWorkingSetBytes: ReadPeakWorkingSet(),
            JsonBytes: jsonBytes,
            ParseMs: parseMs,
            BindMs: bindMs,
            SwapPeakManagedBytes: swapPeakManaged,
            FirstFrameMs: firstFrameMs);
    }

    private static BenchmarkCaseResult RunMemorySoak(
        int targetTicks, int targetSwaps, int soakSeconds, uint seed, List<SoakSample> samplesOut)
    {
        const int poolEntities = 256;
        var world = new HeadlessWorldView();
        var store = new ComponentStore();
        var guids = new EntityGuid[poolEntities];
        var transforms = new TransformData[poolEntities];
        var rng = new XorShift32(seed ^ 0x7777u);
        var entitySet = new HashSet<EntityGuid>(poolEntities);
        AssetGuid sceneGuid = AssetGuid.Parse("22500000-0000-4000-8000-000000000020");

        var sb = new StringBuilder();
        sb.Append("{\n  \"schema\": \"atlantis.scene_components/1\",\n  \"scene\": \"").Append(sceneGuid).Append("\",\n  \"entities\": [\n");
        for (int i = 0; i < poolEntities; ++i)
        {
            EntityGuid g = MakeBenchGuid(9u, (uint)(i + 1));
            guids[i] = g;
            entitySet.Add(g);
            transforms[i] = new TransformData(new Vector3(rng.NextFloat(-10f, 10f), 0f, rng.NextFloat(-10f, 10f)), Vector3.Zero, Vector3.One);
            world.SeedEntity(g, transforms[i]);
            sb.Append("    {\"entity\": \"").Append(g).Append("\", \"components\": [{\"type\": \"")
              .Append(BuiltInComponents.BoxColliderTypeName)
              .Append("\", \"fields\": {\"Enabled\": 1, \"InheritRotation\": 0, \"InheritScale\": 1, \"LayerMask\": 1, \"LocalCenter\": [0, 0, 0], \"LocalHalfExtents\": [0.5, 0.5, 0.5]}}]}")
              .Append(i + 1 < poolEntities ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        SceneComponentsDocument doc = SceneComponents.ParseAndValidate(sb.ToString(), "soak.components.json", BuiltInComponents.SchemaDocument, entitySet, sceneGuid).Document!;
        SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
        var events = new BenchEvent[1024];

        // Establish post-GC baseline before soak begins.
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long baselineHeap = GC.GetTotalMemory(true);
        int gc0Start = GC.CollectionCount(0), gc1Start = GC.CollectionCount(1), gc2Start = GC.CollectionCount(2);
        long allocStart = GC.GetTotalAllocatedBytes(false);

        var sw = Stopwatch.StartNew();
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        var tickSamples = new List<double>(Math.Max(targetTicks, 256));
        ulong ticks = 0;
        int swaps = 0;
        int swapEvery = Math.Max(1, targetTicks / Math.Max(1, targetSwaps));
        double nextSampleSec = soakSeconds > 0 ? Math.Max(1.0, soakSeconds / 10.0) : 0.0;
        int sampleEveryTicks = Math.Max(1, targetTicks / 10);

        IWorldView worldView = world;
        while (true)
        {
            if (soakSeconds > 0)
            {
                if (sw.Elapsed.TotalSeconds >= soakSeconds && swaps >= targetSwaps) break;
            }
            else if (ticks >= (ulong)targetTicks && swaps >= targetSwaps)
            {
                break;
            }

            long t0 = Stopwatch.GetTimestamp();
            worldView.GetTransforms(guids, transforms);
            for (int i = 0; i < poolEntities; ++i)
            {
                Vector3 p = transforms[i].Position;
                transforms[i] = new TransformData(new Vector3(p.X + 0.01f, p.Y, p.Z), transforms[i].EulerAnglesRadians, transforms[i].Scale);
            }
            worldView.SetTransforms(guids, transforms);
            for (int e = 0; e < events.Length; ++e) events[e] = new BenchEvent(guids[0], guids[1], (uint)e, 1.0f);

            if ((int)(ticks % (ulong)swapEvery) == 0 && (soakSeconds > 0 || swaps < targetSwaps))
            {
                PreparedSceneComponents prep = SceneComponents.PrepareFromDocument(doc, binders);
                prep.CommitTo(store);
                swaps++;
            }
            ticks++;
            if (tickSamples.Count < 8192)
                tickSamples.Add((Stopwatch.GetTimestamp() - t0) * ticksToMs);

            bool shouldSample = soakSeconds > 0
                ? sw.Elapsed.TotalSeconds >= nextSampleSec
                : (ticks % (ulong)sampleEveryTicks == 0);
            if (shouldSample)
            {
                samplesOut.Add(new SoakSample(
                    ElapsedSec: Math.Round(sw.Elapsed.TotalSeconds, 3),
                    Ticks: ticks,
                    Swaps: swaps,
                    GcGen0: Math.Max(0, GC.CollectionCount(0) - gc0Start),
                    GcGen1: Math.Max(0, GC.CollectionCount(1) - gc1Start),
                    GcGen2: Math.Max(0, GC.CollectionCount(2) - gc2Start),
                    ManagedHeapBytes: GC.GetTotalMemory(false),
                    WorkingSetBytes: ReadCurrentWorkingSet()));
                if (soakSeconds > 0) nextSampleSec += Math.Max(1.0, soakSeconds / 10.0);
            }
        }

        long totalAlloc = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocStart);
        int gc0 = Math.Max(0, GC.CollectionCount(0) - gc0Start);
        int gc1 = Math.Max(0, GC.CollectionCount(1) - gc1Start);
        int gc2 = Math.Max(0, GC.CollectionCount(2) - gc2Start);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long postHeap = GC.GetTotalMemory(true);
        long netHeapDelta = postHeap - baselineHeap;

        double[] arr = tickSamples.ToArray();
        BenchmarkCaseResult res = BuildResultFromSamples(
            "memory_soak", "soak", swaps, arr, totalAlloc, gc0, gc1, gc2, 0.0, 0, 0.0, ReadPeakWorkingSet());
        return res with { Frames = ticks, NetHeapDeltaBytes = netHeapDelta };
    }

    // Runs one live Vulkan case in a clean child process so WindowsPlatform initializes once per process.
    private static BenchmarkCaseResult RunLiveCaseInChildProcess(
        Dictionary<string, string> opts, string caseName, int frames, uint seed)
    {
        string selfDll = typeof(GameplayBenchmarks).Assembly.Location;
        string tmpJson = Path.Combine(Path.GetTempPath(), $"atlantis_bench_{caseName}_{Environment.ProcessId}_{Guid.NewGuid():N}.json");
        try
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(selfDll);
            psi.ArgumentList.Add("gameplay-bench");
            psi.ArgumentList.Add("--mode");
            psi.ArgumentList.Add("live-case");
            psi.ArgumentList.Add("--live-case");
            psi.ArgumentList.Add(caseName);
            psi.ArgumentList.Add("--frames");
            psi.ArgumentList.Add(frames.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--seed");
            psi.ArgumentList.Add(seed.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(tmpJson);
            foreach (string key in new[] { "--catalog", "--scene-guid", "--shader-manifest", "--env", "--env-meta" })
            {
                psi.ArgumentList.Add(key);
                psi.ArgumentList.Add(RequireOpt(opts, key));
            }

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch child for {caseName}.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(180000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"Live benchmark child '{caseName}' timed out.");
            }
            string combined = stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Live benchmark child '{caseName}' failed (exit {proc.ExitCode}): {combined}");
            if (combined.Contains("VUID-", StringComparison.Ordinal) ||
                combined.Contains("Validation Error", StringComparison.Ordinal) ||
                combined.Contains("[FATAL]", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Vulkan validation/fatal error in '{caseName}': {combined}");
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(tmpJson, Encoding.UTF8));
            JsonElement c = doc.RootElement.GetProperty("cases")[0];
            return new BenchmarkCaseResult(
                Name: c.GetProperty("name").GetString()!,
                Category: c.GetProperty("category").GetString()!,
                Scale: c.GetProperty("scale").GetInt32(),
                Frames: c.GetProperty("frames").GetUInt64(),
                TickP50Ms: c.GetProperty("tickP50Ms").GetDouble(),
                TickP95Ms: c.GetProperty("tickP95Ms").GetDouble(),
                TickP99Ms: c.GetProperty("tickP99Ms").GetDouble(),
                TickMaxMs: c.GetProperty("tickMaxMs").GetDouble(),
                ManagedTickMs: c.GetProperty("managedTickMs").GetDouble(),
                BoundaryMs: c.GetProperty("boundaryMs").GetDouble(),
                BoundaryCrossings: c.GetProperty("boundaryCrossings").GetInt64(),
                NativeFrameMs: c.GetProperty("nativeFrameMs").GetDouble(),
                AllocatedBytesPerFrame: c.GetProperty("allocatedBytesPerFrame").GetDouble(),
                GcGen0: c.GetProperty("gcGen0").GetInt32(),
                GcGen1: c.GetProperty("gcGen1").GetInt32(),
                GcGen2: c.GetProperty("gcGen2").GetInt32(),
                PeakWorkingSetBytes: c.GetProperty("peakWorkingSetBytes").GetInt64());
        }
        finally
        {
            try { if (File.Exists(tmpJson)) File.Delete(tmpJson); } catch { }
        }
    }

    private static BenchmarkCaseResult RunLiveTransformAccess(
        Dictionary<string, string> opts, int count, bool batched, int frames, uint seed)
    {
        var mod = new LiveTransformBenchModule(count, batched, seed);
        FrameTimingSummary timing = RunLiveHostModule(opts, mod, maxFrames: frames + 2);
        string name = $"live_{(batched ? "batch" : "single")}_transform_{FormatScale(count)}";
        return FromLiveTiming(name, count, timing, mod.TickSamples);
    }

    private static BenchmarkCaseResult RunLiveProjectiles(
        Dictionary<string, string> opts, int count, int frames, uint seed)
    {
        var mod = new LiveProjectilesBenchModule(count, seed);
        FrameTimingSummary timing = RunLiveHostModule(opts, mod, maxFrames: frames + 2);
        return FromLiveTiming($"live_projectiles_{FormatScale(count)}", count, timing, mod.TickSamples);
    }

    private static BenchmarkCaseResult RunLiveSpawnDestroy(
        Dictionary<string, string> opts, int churnCount, int frames, uint seed)
    {
        var mod = new LiveChurnBenchModule(churnCount);
        FrameTimingSummary timing = RunLiveHostModule(opts, mod, maxFrames: frames + 2);
        if (!mod.VerifiedZeroCleanup)
            throw new InvalidOperationException("Live spawn/destroy benchmark did not verify ComponentStore cleanup.");
        return FromLiveTiming($"live_spawn_destroy_{FormatScale(churnCount)}", churnCount, timing, mod.TickSamples);
    }

    private static FrameTimingSummary RunLiveHostModule(Dictionary<string, string> opts, IGameModule module, int maxFrames)
    {
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis M4-6 Gameplay Benchmark",
            CatalogPath = RequireOpt(opts, "--catalog"),
            SceneGuid = AssetGuid.Parse(RequireOpt(opts, "--scene-guid")),
            ShaderManifestPath = RequireOpt(opts, "--shader-manifest"),
            DefaultEnvironmentPath = RequireOpt(opts, "--env"),
            DefaultEnvironmentMetaPath = RequireOpt(opts, "--env-meta"),
            EnableValidationLayers = true,
            FixedDeltaTime = FixedDt,
            MaxFrames = maxFrames,
        };
        var err = new StringWriter();
        int exit = GameHost.Run(module, hostOpts, out FrameTimingSummary timing, err);
        string errText = err.ToString();
        if (exit != GameHost.ExitOk)
            throw new InvalidOperationException($"Live benchmark failed (exit {exit}): {errText}");
        if (errText.Contains("VUID-", StringComparison.Ordinal) || errText.Contains("Validation Error", StringComparison.Ordinal))
            throw new InvalidOperationException($"Vulkan validation error in live benchmark: {errText}");
        return timing;
    }

    private static BenchmarkCaseResult FromLiveTiming(string name, int scale, FrameTimingSummary timing, List<double> tickSamples)
    {
        double[] arr = tickSamples.Count > 0 ? tickSamples.ToArray() : new[] { timing.FrameP50Ms };
        Array.Sort(arr);
        double perFrameAlloc = timing.Frames > 0 ? timing.TotalAllocatedBytes / (double)timing.Frames : 0.0;
        return new BenchmarkCaseResult(
            Name: name,
            Category: "live_boundary",
            Scale: scale,
            Frames: timing.Frames,
            TickP50Ms: PercentileSorted(arr, 0.50),
            TickP95Ms: PercentileSorted(arr, 0.95),
            TickP99Ms: PercentileSorted(arr, 0.99),
            TickMaxMs: arr[arr.Length - 1],
            ManagedTickMs: timing.ManagedTickMs,
            BoundaryMs: timing.BoundaryMs,
            BoundaryCrossings: timing.BoundaryCrossings,
            NativeFrameMs: timing.NativeFrameMs,
            AllocatedBytesPerFrame: perFrameAlloc,
            GcGen0: timing.GcGen0,
            GcGen1: timing.GcGen1,
            GcGen2: timing.GcGen2,
            PeakWorkingSetBytes: timing.PeakWorkingSetBytes);
    }

    private static BenchmarkCaseResult MeasureLoop(
        string name, string category, int scale, int warmup, int frames, Action step)
    {
        for (int i = 0; i < warmup; ++i) step();

        var samples = new double[frames];
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        int gc0Before = GC.CollectionCount(0), gc1Before = GC.CollectionCount(1), gc2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(false);
        for (int i = 0; i < frames; ++i)
        {
            long t0 = Stopwatch.GetTimestamp();
            step();
            samples[i] = (Stopwatch.GetTimestamp() - t0) * ticksToMs;
        }
        long allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocBefore);
        int gc0 = Math.Max(0, GC.CollectionCount(0) - gc0Before);
        int gc1 = Math.Max(0, GC.CollectionCount(1) - gc1Before);
        int gc2 = Math.Max(0, GC.CollectionCount(2) - gc2Before);
        return BuildResultFromSamples(name, category, scale, samples, allocDelta, gc0, gc1, gc2, 0.0, 0, 0.0, ReadPeakWorkingSet());
    }

    private static BenchmarkCaseResult BuildResultFromSamples(
        string name, string category, int scale, double[] samples, long totalAlloc, int gc0, int gc1, int gc2,
        double boundaryMs, long boundaryCrossings, double nativeFrameMs, long peakWs)
    {
        double totalMs = 0.0;
        for (int i = 0; i < samples.Length; ++i) totalMs += samples[i];
        Array.Sort(samples);
        double perFrameAlloc = samples.Length > 0 ? totalAlloc / (double)samples.Length : 0.0;
        return new BenchmarkCaseResult(
            Name: name,
            Category: category,
            Scale: scale,
            Frames: (ulong)samples.Length,
            TickP50Ms: samples.Length > 0 ? PercentileSorted(samples, 0.50) : 0.0,
            TickP95Ms: samples.Length > 0 ? PercentileSorted(samples, 0.95) : 0.0,
            TickP99Ms: samples.Length > 0 ? PercentileSorted(samples, 0.99) : 0.0,
            TickMaxMs: samples.Length > 0 ? samples[samples.Length - 1] : 0.0,
            ManagedTickMs: totalMs,
            BoundaryMs: boundaryMs,
            BoundaryCrossings: boundaryCrossings,
            NativeFrameMs: nativeFrameMs,
            AllocatedBytesPerFrame: perFrameAlloc,
            GcGen0: gc0,
            GcGen1: gc1,
            GcGen2: gc2,
            PeakWorkingSetBytes: peakWs);
    }

    private static double PercentileSorted(double[] sorted, double q)
    {
        if (sorted.Length == 0) return 0.0;
        int idx = Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static EnvironmentMetadata CaptureEnvironment(Dictionary<string, string> opts, string mode)
    {
        long ramBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        string config = GetStr(opts, "--config",
#if DEBUG
            "Debug"
#else
            "Release"
#endif
        );
        return new EnvironmentMetadata(
            Cpu: GetStr(opts, "--cpu", Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown"),
            Cores: Environment.ProcessorCount,
            RamBytes: ramBytes,
            Os: RuntimeInformation.OSDescription,
            Gpu: GetStr(opts, "--gpu", mode is "live" or "all" ? "Vulkan GPU" : "N/A (headless)"),
            Driver: GetStr(opts, "--driver", mode is "live" or "all" ? "unspecified" : "N/A"),
            DotnetVersion: RuntimeInformation.FrameworkDescription,
            Configuration: config,
            DisplayRefreshHz: GetInt(opts, "--refresh-hz", mode is "live" or "all" ? 60 : 0),
            SyncMode: GetStr(opts, "--sync-mode", mode is "live" or "all" ? "FIFO" : "Headless"),
            GitCommit: GetStr(opts, "--git-commit", "unknown"));
    }

    private static string SerializeReportJson(BenchmarkReport report)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", report.Schema);
            w.WriteString("mode", report.Mode);
            w.WriteNumber("seed", report.Seed);
            w.WriteNumber("warmupFrames", report.WarmupFrames);
            w.WriteNumber("measuredFrames", report.MeasuredFrames);

            w.WriteStartObject("environment");
            w.WriteString("cpu", report.Environment.Cpu);
            w.WriteNumber("cores", report.Environment.Cores);
            w.WriteNumber("ramBytes", report.Environment.RamBytes);
            w.WriteString("os", report.Environment.Os);
            w.WriteString("gpu", report.Environment.Gpu);
            w.WriteString("driver", report.Environment.Driver);
            w.WriteString("dotnetVersion", report.Environment.DotnetVersion);
            w.WriteString("configuration", report.Environment.Configuration);
            w.WriteNumber("displayRefreshHz", report.Environment.DisplayRefreshHz);
            w.WriteString("syncMode", report.Environment.SyncMode);
            w.WriteString("gitCommit", report.Environment.GitCommit);
            w.WriteEndObject();

            w.WriteStartArray("cases");
            foreach (BenchmarkCaseResult c in report.Cases)
            {
                w.WriteStartObject();
                w.WriteString("name", c.Name);
                w.WriteString("category", c.Category);
                w.WriteNumber("scale", c.Scale);
                w.WriteNumber("frames", c.Frames);
                w.WriteNumber("tickP50Ms", Math.Round(c.TickP50Ms, 4));
                w.WriteNumber("tickP95Ms", Math.Round(c.TickP95Ms, 4));
                w.WriteNumber("tickP99Ms", Math.Round(c.TickP99Ms, 4));
                w.WriteNumber("tickMaxMs", Math.Round(c.TickMaxMs, 4));
                w.WriteNumber("managedTickMs", Math.Round(c.ManagedTickMs, 4));
                w.WriteNumber("boundaryMs", Math.Round(c.BoundaryMs, 4));
                w.WriteNumber("boundaryCrossings", c.BoundaryCrossings);
                w.WriteNumber("nativeFrameMs", Math.Round(c.NativeFrameMs, 4));
                w.WriteNumber("allocatedBytesPerFrame", Math.Round(c.AllocatedBytesPerFrame, 2));
                w.WriteNumber("gcGen0", c.GcGen0);
                w.WriteNumber("gcGen1", c.GcGen1);
                w.WriteNumber("gcGen2", c.GcGen2);
                w.WriteNumber("peakWorkingSetBytes", c.PeakWorkingSetBytes);
                if (c.JsonBytes.HasValue) w.WriteNumber("jsonBytes", c.JsonBytes.Value);
                if (c.ParseMs.HasValue) w.WriteNumber("parseMs", Math.Round(c.ParseMs.Value, 4));
                if (c.BindMs.HasValue) w.WriteNumber("bindMs", Math.Round(c.BindMs.Value, 4));
                if (c.SwapPeakManagedBytes.HasValue) w.WriteNumber("swapPeakManagedBytes", c.SwapPeakManagedBytes.Value);
                if (c.FirstFrameMs.HasValue) w.WriteNumber("firstFrameMs", Math.Round(c.FirstFrameMs.Value, 4));
                if (c.NetHeapDeltaBytes.HasValue) w.WriteNumber("netHeapDeltaBytes", c.NetHeapDeltaBytes.Value);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            if (report.SoakSamples.Count > 0)
            {
                w.WriteStartArray("soakSamples");
                foreach (SoakSample s in report.SoakSamples)
                {
                    w.WriteStartObject();
                    w.WriteNumber("elapsedSec", s.ElapsedSec);
                    w.WriteNumber("ticks", s.Ticks);
                    w.WriteNumber("swaps", s.Swaps);
                    w.WriteNumber("gcGen0", s.GcGen0);
                    w.WriteNumber("gcGen1", s.GcGen1);
                    w.WriteNumber("gcGen2", s.GcGen2);
                    w.WriteNumber("managedHeapBytes", s.ManagedHeapBytes);
                    w.WriteNumber("workingSetBytes", s.WorkingSetBytes);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void ValidateReportJson(string json, int expectedCases)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.GetProperty("schema").GetString() != SchemaId)
            throw new InvalidOperationException("Unexpected gameplay benchmark schema.");
        if (root.GetProperty("cases").GetArrayLength() != expectedCases)
            throw new InvalidOperationException("Benchmark case count mismatch.");
    }

    private static string FormatMarkdownSummary(BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Atlantis Gameplay Benchmark ({report.Mode}, {report.Environment.Configuration}, {report.Environment.DotnetVersion})");
        sb.AppendLine($"CPU: `{report.Environment.Cpu}` ({report.Environment.Cores}T) | GPU: `{report.Environment.Gpu}` ({report.Environment.Driver}) | Sync: `{report.Environment.SyncMode}` | Seed: `{report.Seed}`");
        sb.AppendLine();
        sb.AppendLine("| Case | Category | Scale | P50 (ms) | P95 (ms) | Max (ms) | Boundary (ms / calls) | Alloc/Frame (B) | GC (0/1/2) | Extra |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");
        foreach (BenchmarkCaseResult c in report.Cases)
        {
            string extra = "";
            if (c.JsonBytes.HasValue)
                extra = $"json={c.JsonBytes.Value / 1024.0:F1}KB parse={c.ParseMs:F2}ms bind={c.BindMs:F2}ms first={c.FirstFrameMs:F2}ms swapPeak={c.SwapPeakManagedBytes / 1024.0:F1}KB";
            else if (c.NetHeapDeltaBytes.HasValue)
                extra = $"netHeapDelta={c.NetHeapDeltaBytes.Value / 1024.0:F1}KB";
            else if (c.NativeFrameMs > 0.0)
            {
                double invFrames = c.Frames > 0 ? 1.0 / c.Frames : 0.0;
                extra = $"boundary/f={c.BoundaryMs * invFrames:F2}ms native/f={c.NativeFrameMs * invFrames:F2}ms";
            }

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2} | {3:F3} | {4:F3} | {5:F3} | {6:F3} / {7} | {8:F0} | {9}/{10}/{11} | {12} |",
                c.Name, c.Category, c.Scale, c.TickP50Ms, c.TickP95Ms, c.TickMaxMs,
                c.BoundaryMs, c.BoundaryCrossings, c.AllocatedBytesPerFrame, c.GcGen0, c.GcGen1, c.GcGen2, extra));
        }
        return sb.ToString();
    }

    private static void SaveAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static EntityGuid MakeBenchGuid(uint bucket, uint index)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = 0x22; bytes[1] = 0x50;
        bytes[2] = (byte)(bucket >> 8); bytes[3] = (byte)bucket;
        bytes[6] = 0x40; bytes[8] = 0x80;
        bytes[12] = (byte)(index >> 24);
        bytes[13] = (byte)(index >> 16);
        bytes[14] = (byte)(index >> 8);
        bytes[15] = (byte)index;
        return new EntityGuid(new Guid(bytes, bigEndian: true));
    }

    private static string FormatScale(int n) => n >= 1000 && n % 1000 == 0 ? $"{n / 1000}k" : n.ToString(CultureInfo.InvariantCulture);
    private static string GetStr(Dictionary<string, string> opts, string key, string fallback) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;
    private static int GetInt(Dictionary<string, string> opts, string key, int fallback) =>
        opts.TryGetValue(key, out string? v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : fallback;
    private static uint GetUInt(Dictionary<string, string> opts, string key, uint fallback) =>
        opts.TryGetValue(key, out string? v) && uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint n) ? n : fallback;
    private static string RequireOpt(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : throw new ArgumentException($"Missing required option {key}");

    private static long ReadPeakWorkingSet()
    {
        try { using Process p = Process.GetCurrentProcess(); p.Refresh(); return p.PeakWorkingSet64; }
        catch { return 0; }
    }

    private static long ReadCurrentWorkingSet()
    {
        try { using Process p = Process.GetCurrentProcess(); p.Refresh(); return p.WorkingSet64; }
        catch { return 0; }
    }

    private struct XorShift32
    {
        private uint _state;
        public XorShift32(uint seed) => _state = seed == 0u ? 1u : seed;
        public uint Next() { uint x = _state; x ^= x << 13; x ^= x >> 17; x ^= x << 5; _state = x; return x; }
        public float NextFloat(float min, float max) => min + (Next() / (float)uint.MaxValue) * (max - min);
    }

    private sealed class HeadlessChurnModule : IGameModule
    {
        private readonly int _churnCount;
        private readonly int _warmup;
        private readonly EntityGuid[] _alive;
        private readonly List<double> _samples = new();
        private readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;
        private int _tick;
        private long _lastTickStart;
        private long _allocBefore;
        private int _gc0Before, _gc1Before, _gc2Before;

        public HeadlessChurnModule(int churnCount, int warmup)
        {
            _churnCount = churnCount;
            _warmup = warmup;
            _alive = new EntityGuid[churnCount];
        }

        public double[] Samples => _samples.ToArray();
        public long MeasuredAllocatedBytes { get; private set; }
        public int MeasuredGc0 { get; private set; }
        public int MeasuredGc1 { get; private set; }
        public int MeasuredGc2 { get; private set; }

        public void OnStart(IGameContext context) { }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            long now = Stopwatch.GetTimestamp();
            if (_tick > _warmup)
                _samples.Add((now - _lastTickStart) * _ticksToMs);
            if (_tick == _warmup)
            {
                _allocBefore = GC.GetTotalAllocatedBytes(false);
                _gc0Before = GC.CollectionCount(0);
                _gc1Before = GC.CollectionCount(1);
                _gc2Before = GC.CollectionCount(2);
            }
            _lastTickStart = now;

            for (int i = 0; i < _churnCount; ++i)
            {
                if (!_alive[i].IsNil) context.Commands.Destroy(_alive[i]);
                EntityGuid g = context.Commands.Spawn(new TransformData(new Vector3(i * 0.1f, 0f, 0f), Vector3.Zero, Vector3.One));
                context.Commands.SetComponent(g, new BenchVelocity { Velocity = Vector3.UnitX, Lifetime = 1f });
                _alive[i] = g;
            }
            _tick++;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            for (int i = 0; i < _churnCount; ++i)
            {
                if (!_alive[i].IsNil)
                {
                    context.Commands.Destroy(_alive[i]);
                    _alive[i] = default;
                }
            }
        }

        public void OnShutdown(IGameContext context)
        {
            if (_tick > _warmup)
                _samples.Add((Stopwatch.GetTimestamp() - _lastTickStart) * _ticksToMs);
            MeasuredAllocatedBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocBefore);
            MeasuredGc0 = Math.Max(0, GC.CollectionCount(0) - _gc0Before);
            MeasuredGc1 = Math.Max(0, GC.CollectionCount(1) - _gc1Before);
            MeasuredGc2 = Math.Max(0, GC.CollectionCount(2) - _gc2Before);
        }
    }

    private sealed class LiveTransformBenchModule : IGameModule
    {
        private readonly int _count;
        private readonly bool _batched;
        private readonly uint _seed;
        private readonly EntityGuid[] _guids;
        private readonly TransformData[] _transforms;
        private readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;
        private bool _initialized;

        public LiveTransformBenchModule(int count, bool batched, uint seed)
        {
            _count = count;
            _batched = batched;
            _seed = seed;
            _guids = new EntityGuid[count];
            _transforms = new TransformData[count];
        }

        public List<double> TickSamples { get; } = new();

        public void OnStart(IGameContext context)
        {
            var rng = new XorShift32(_seed);
            for (int i = 0; i < _count; ++i)
            {
                var t = new TransformData(new Vector3(rng.NextFloat(-50f, 50f), rng.NextFloat(0f, 10f), rng.NextFloat(-50f, 50f)), Vector3.Zero, Vector3.One);
                _guids[i] = context.Commands.Spawn(t, meshAsset: null, materialAsset: null, active: true);
                _transforms[i] = t;
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (!_initialized) { _initialized = true; return; }
            long t0 = Stopwatch.GetTimestamp();
            if (_batched)
            {
                context.World.GetTransforms(_guids, _transforms);
                for (int i = 0; i < _count; ++i)
                {
                    Vector3 p = _transforms[i].Position;
                    _transforms[i] = new TransformData(new Vector3(p.X + 0.01f, p.Y, p.Z), _transforms[i].EulerAnglesRadians, _transforms[i].Scale);
                }
                context.World.SetTransforms(_guids, _transforms);
            }
            else
            {
                for (int i = 0; i < _count; ++i)
                {
                    TransformData t = context.World.GetTransform(_guids[i]);
                    context.World.SetTransform(_guids[i], new TransformData(new Vector3(t.Position.X + 0.01f, t.Position.Y, t.Position.Z), t.EulerAnglesRadians, t.Scale));
                }
            }
            TickSamples.Add((Stopwatch.GetTimestamp() - t0) * _ticksToMs);
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveProjectilesBenchModule : IGameModule
    {
        private readonly int _count;
        private readonly uint _seed;
        private readonly EntityGuid[] _guids;
        private readonly TransformData[] _transforms;
        private readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;
        private readonly ComponentVisitor<BenchVelocity> _visitor;
        private int _cursor;
        private bool _initialized;

        public LiveProjectilesBenchModule(int count, uint seed)
        {
            _count = count;
            _seed = seed;
            _guids = new EntityGuid[count];
            _transforms = new TransformData[count];
            _visitor = Integrate;
        }

        public List<double> TickSamples { get; } = new();

        public void OnStart(IGameContext context)
        {
            var rng = new XorShift32(_seed ^ 0x4444u);
            for (int i = 0; i < _count; ++i)
            {
                var t = new TransformData(new Vector3(rng.NextFloat(-20f, 20f), 1.5f, rng.NextFloat(-20f, 20f)), Vector3.Zero, Vector3.One);
                EntityGuid g = context.Commands.Spawn(t, meshAsset: null, materialAsset: null, active: true);
                context.Commands.SetComponent(g, new BenchVelocity { Velocity = new Vector3(rng.NextFloat(-12f, 12f), 0.2f, rng.NextFloat(-12f, 12f)), Lifetime = 10f });
                _guids[i] = g;
                _transforms[i] = t;
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (!_initialized) { _initialized = true; return; }
            long t0 = Stopwatch.GetTimestamp();
            context.World.GetTransforms(_guids, _transforms);
            _cursor = 0;
            context.Components.ForEach(_visitor);
            context.World.SetTransforms(_guids, _transforms);
            TickSamples.Add((Stopwatch.GetTimestamp() - t0) * _ticksToMs);
        }

        private void Integrate(EntityGuid entity, ref BenchVelocity v)
        {
            v.Lifetime -= FixedDt;
            if (v.Lifetime <= 0f) v.Lifetime = 10f;
            int idx = _cursor++;
            Vector3 p = _transforms[idx].Position + v.Velocity * FixedDt;
            _transforms[idx] = new TransformData(p, _transforms[idx].EulerAnglesRadians, _transforms[idx].Scale);
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveChurnBenchModule : IGameModule
    {
        private readonly int _churnCount;
        private readonly EntityGuid[] _alive;
        private readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;
        private bool _hadPrevious;

        public LiveChurnBenchModule(int churnCount)
        {
            _churnCount = churnCount;
            _alive = new EntityGuid[churnCount];
        }

        public List<double> TickSamples { get; } = new();
        public bool VerifiedZeroCleanup { get; private set; }

        public void OnStart(IGameContext context) { }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (_hadPrevious && context.Components.Count<BenchVelocity>() == 0)
                VerifiedZeroCleanup = true;

            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < _churnCount; ++i)
            {
                EntityGuid g = context.Commands.Spawn(new TransformData(new Vector3(i * 0.1f, 0f, 0f), Vector3.Zero, Vector3.One));
                context.Commands.SetComponent(g, new BenchVelocity { Velocity = Vector3.UnitX, Lifetime = 1f });
                _alive[i] = g;
            }
            TickSamples.Add((Stopwatch.GetTimestamp() - t0) * _ticksToMs);
            _hadPrevious = true;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            for (int i = 0; i < _churnCount; ++i)
            {
                if (!_alive[i].IsNil)
                {
                    context.Commands.Destroy(_alive[i]);
                    _alive[i] = default;
                }
            }
        }

        public void OnShutdown(IGameContext context)
        {
            if (context.Components.Count<BenchVelocity>() == 0) VerifiedZeroCleanup = true;
        }
    }
}
