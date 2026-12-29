using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Tests;

// Spec 0348 P1 T6d verification: C# v1.35 + component layout parity, spatial queries, kinematic pushing/platform,
// thin-wall LinearCast CCD, sleeping trigger, same-GUID respawn isolation, IEventBus ordering, 0 B/tick alloc,
// and Live Vulkan vs zero-GPU ReplayRunner parity.
internal static class Physics3DP1Tests
{
    internal static void TestLayoutAndQueries(Dictionary<string, string> opts)
    {
        // 1. Verify C ABI v1.34/v1.35 structs and P1 value components (PhysicsMaterial3D, Rigidbody3D, Box/Sphere/CapsuleCollider3D).
        Physics3DMath.VerifyNativeLayoutParity();

        // 2. Run P1 query & visibility verification module via zero-GPU ReplayRunner (no Vulkan initialized).
        var mod = new QueryVisibilityModule();
        var replay = new InputReplay(QueryVisibilityModule.SceneGuid, 1.0f / 60.0f, 5, Array.Empty<InputReplayEvent>());
        ulong ticks = ReplayRunner.RunHeadless(mod, new HeadlessWorldView(), replay);
        Assert(ticks == 5, $"expected 5 ticks, got {ticks}");
        Assert(mod.Tick0PreStepSawInitialBodies, "tick-0 pre-step query must see bodies created in OnStart (FlushInitialCommands)");
        Assert(mod.PostStepSawMovedBody, "post-step query must observe newly stepped pose immediately");
        Assert(mod.EquidistantTieBreakExact, "equidistant Raycast/ShapeCast/Overlap must tie-break deterministically by EntityGuid");
        Assert(mod.RotatedBoxHitExact, "rotated BoxCollider3D raycast must hit true OBB corner");
        Assert(mod.HighBitLayerFilterExact, "32-bit query layerMask upper bits (>=16) must filter accurately");
        Assert(mod.IgnoreBodyAndEntityExact, "IgnoreBody and IgnoreEntity filters must exclude targets cleanly");
        Assert(mod.TriggerToggleExact, "IncludeTriggers flag must toggle Static trigger hits cleanly");
        Assert(mod.BatchResizeExact, "ExecuteQueries must return -1 + totalRequiredHits on undersized hit buffer");

        Console.WriteLine("[physics3d-p1] T6d layout, components, initial-flush, visibility & batched spatial queries passed.");
    }

    internal static void TestGameplayHeadless(Dictionary<string, string> opts)
    {
        // 1. Run 3x zero-GPU ReplayRunner and verify exact determinism across poses + IEventBus contact/trigger events.
        var replay = new InputReplay(P1GameplayModule.SceneGuid, 1.0f / 60.0f, P1GameplayModule.TotalTicks, Array.Empty<InputReplayEvent>());
        P1GameplayModule[] runs = new P1GameplayModule[3];
        for (int r = 0; r < 3; ++r)
        {
            runs[r] = new P1GameplayModule(recordSnapshots: true);
            ulong ticks = ReplayRunner.RunHeadless(runs[r], P1GameplayModule.CreateWorld(), replay);
            Assert(ticks == P1GameplayModule.TotalTicks, $"run {r}: expected {P1GameplayModule.TotalTicks} ticks, got {ticks}");
            runs[r].VerifyAssertions($"headless run {r}");
        }

        CompareP1Snapshots("headless#0", runs[0].Snapshots!, "headless#1", runs[1].Snapshots!);
        CompareP1Snapshots("headless#0", runs[0].Snapshots!, "headless#2", runs[2].Snapshots!);

        // 2. Verify 0 B/tick steady-state managed allocation across MoveKinematic + AddForce + queries + IEventBus events.
        var zeroAllocMod = new P1ZeroAllocModule();
        var zeroReplay = new InputReplay(P1GameplayModule.SceneGuid, 1.0f / 60.0f, 160, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(zeroAllocMod, new HeadlessWorldView(), zeroReplay);
        Assert(zeroAllocMod.SteadyAllocBytes == 0,
            $"expected 0 B/tick steady-state managed allocation in P1 hot path (queries + events + MoveKinematic + AddForce), got {zeroAllocMod.SteadyAllocBytes} B");

        Console.WriteLine(
            $"[physics3d-p1] T6d headless passed (3x {P1GameplayModule.TotalTicks}-tick deterministic match, 0 divergences, " +
            $"contacts={runs[0].ContactEnterCount}, trigEnters={runs[0].TriggerEnterCount}, trigStays={runs[0].TriggerStayCount}, " +
            $"steadyAlloc={zeroAllocMod.SteadyAllocBytes} B).");
    }

    internal static void TestGameplayLive(Dictionary<string, string> opts)
    {
        string catalogPath = RequireOpt(opts, "--catalog");
        string sceneGuidStr = RequireOpt(opts, "--scene-guid");
        string shaderManifest = RequireOpt(opts, "--shader-manifest");
        string envPath = RequireOpt(opts, "--env");
        string envMeta = RequireOpt(opts, "--env-meta");

        AssetGuid sceneGuid = AssetGuid.Parse(sceneGuidStr);
        var replay = new InputReplay(sceneGuid, 1.0f / 60.0f, P1GameplayModule.TotalTicks, Array.Empty<InputReplayEvent>());
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p1_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string replayPath = Path.Combine(tmpDir, "p1_gameplay.atlantis-replay.jsonl");
            replay.Save(replayPath);

            var liveMod = new P1GameplayModule(recordSnapshots: true);
            var hostOpts = new GameHostOptions
            {
                ApplicationName = "Physics3DP1LiveTest",
                CatalogPath = catalogPath,
                SceneGuid = sceneGuid,
                ShaderManifestPath = shaderManifest,
                DefaultEnvironmentPath = envPath,
                DefaultEnvironmentMetaPath = envMeta,
                EnableValidationLayers = true,
                RenderPath = RenderPath.Forward,
                Headless = true,
                HeadlessWidth = 320,
                HeadlessHeight = 180,
                PlaybackReplayPath = replayPath,
                FixedDeltaTime = 1.0f / 60.0f,
            };

            using var errWriter = new StringWriter();
            int rc = GameHost.Run(liveMod, hostOpts, errWriter);
            Assert(rc == GameHost.ExitOk, $"Live Vulkan P1 run failed with code {rc}: {errWriter}");
            liveMod.VerifyAssertions("Live Vulkan");

            var headlessMod = new P1GameplayModule(recordSnapshots: true);
            ReplayRunner.RunHeadless(headlessMod, P1GameplayModule.CreateWorld(), replay);
            headlessMod.VerifyAssertions("zero-GPU ReplayRunner");

            CompareP1Snapshots("Live Vulkan", liveMod.Snapshots!, "zero-GPU ReplayRunner", headlessMod.Snapshots!);
            Console.WriteLine($"[physics3d-p1] T6d Live Vulkan vs zero-GPU {P1GameplayModule.TotalTicks}-tick state & IEventBus parity passed (0 divergences, VVL=0).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class QueryVisibilityModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        public static readonly AssetGuid SceneGuid = AssetGuid.Parse("34800000-0000-4000-8000-000000000001");
        private static readonly EntityGuid BoxHighGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000005");
        private static readonly EntityGuid BoxLowGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000002");
        private static readonly EntityGuid TriggerGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000001");
        private static readonly EntityGuid RotatedGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000009");
        private static readonly EntityGuid MoverGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000010");

        private Physics3DBodyHandle _boxLow;
        private Physics3DBodyHandle _mover;
        private int _tick;

        public bool Tick0PreStepSawInitialBodies { get; private set; }
        public bool PostStepSawMovedBody { get; private set; }
        public bool EquidistantTieBreakExact { get; private set; }
        public bool RotatedBoxHitExact { get; private set; }
        public bool HighBitLayerFilterExact { get; private set; }
        public bool IgnoreBodyAndEntityExact { get; private set; }
        public bool TriggerToggleExact { get; private set; }
        public bool BatchResizeExact { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            Gravity = Vector3.Zero,
            MaxBodies = 32,
            MaxBodyPairs = 256,
            MaxContactConstraints = 256,
            TempAllocatorBytes = 512 * 1024,
        };

        public void OnStart(IGameContext context)
        {
            const uint layerA = 1u << 2;
            const uint layerHigh = 1u << 26;

            // Insert BoxHigh (0x05) before BoxLow (0x02) at identical x=5.0 to test deterministic GUID tie-break.
            var colA = BoxCollider3D.Create(new Vector3(0.5f), layerBits: layerA, collisionMask: PhysicsLayers.All, colliderId: 5u);
            var dHigh = Body3DCreateDesc.FromBox(in colA, new Vector3(5.0f, 0.0f, 0.0f), entity: new EntityRef(BoxHighGuid, 1u));
            context.Physics3D.CreateBody(in dHigh);

            colA.ColliderId = 2u;
            var dLow = Body3DCreateDesc.FromBox(in colA, new Vector3(5.0f, 0.0f, 0.0f), entity: new EntityRef(BoxLowGuid, 1u));
            _boxLow = context.Physics3D.CreateBody(in dLow);

            var trigCol = BoxCollider3D.Create(new Vector3(0.5f), layerBits: layerA, collisionMask: PhysicsLayers.All, isTrigger: true, tagId: 4242u);
            var dTrig = Body3DCreateDesc.FromBox(in trigCol, new Vector3(3.0f, 0.0f, 0.0f), entity: new EntityRef(TriggerGuid, 1u));
            context.Physics3D.CreateBody(in dTrig);

            var rotCol = BoxCollider3D.Create(new Vector3(0.5f), layerBits: layerHigh, collisionMask: PhysicsLayers.All);
            Quaternion rot45 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f);
            var dRot = Body3DCreateDesc.FromBox(in rotCol, new Vector3(0.0f, 0.0f, 5.0f), rot45, entity: new EntityRef(RotatedGuid, 1u));
            context.Physics3D.CreateBody(in dRot);

            var sphereCol = SphereCollider3D.Create(0.5f, layerBits: 1u << 28, collisionMask: PhysicsLayers.All);
            var moverRb = Rigidbody3D.CreateKinematic();
            var dMover = Body3DCreateDesc.FromSphere(in sphereCol, new Vector3(0.0f, 5.0f, 0.0f), rigidbody: moverRb, entity: new EntityRef(MoverGuid, 1u));
            _mover = context.Physics3D.CreateBody(in dMover);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 1)
            {
                const uint layerA = 1u << 2;
                const uint layerHigh = 1u << 26;

                // Initial-scene flush check: bodies from OnStart must be hit BEFORE step 1 runs!
                var ray = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitX, 10.0f, layerMask: layerA);
                Span<Physics3DQueryHit> hits = stackalloc Physics3DQueryHit[4];
                int n = context.Physics3D.Raycast(in ray, hits, out int req);
                Tick0PreStepSawInitialBodies = n == 2 && req == 2;
                EquidistantTieBreakExact = n == 2 && hits[0].Entity.Guid == BoxLowGuid && hits[1].Entity.Guid == BoxHighGuid;

                // ClosestOnly + IgnoreBody + IgnoreEntity
                var qClosest = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitX, 10.0f, layerMask: layerA, closestOnly: true);
                bool ok0 = context.Physics3D.TryRaycastClosest(in qClosest, out Physics3DQueryHit h0);
                var qIgnBody = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitX, 10.0f, layerMask: layerA, closestOnly: true, ignoreBody: _boxLow);
                bool ok1 = context.Physics3D.TryRaycastClosest(in qIgnBody, out Physics3DQueryHit h1);
                var qIgnEnt = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitX, 10.0f, layerMask: layerA, closestOnly: true, ignoreEntity: new EntityRef(BoxLowGuid, 1u));
                bool ok2 = context.Physics3D.TryRaycastClosest(in qIgnEnt, out Physics3DQueryHit h2);
                IgnoreBodyAndEntityExact = ok0 && h0.Entity.Guid == BoxLowGuid &&
                                           ok1 && h1.Entity.Guid == BoxHighGuid &&
                                           ok2 && h2.Entity.Guid == BoxHighGuid;

                // Trigger toggle
                var qTrig = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitX, 10.0f, layerMask: layerA, closestOnly: true, includeTriggers: true);
                TriggerToggleExact = context.Physics3D.TryRaycastClosest(in qTrig, out Physics3DQueryHit hTrig) &&
                                     hTrig.IsTrigger && hTrig.TagId == 4242u && hTrig.Entity.Guid == TriggerGuid;

                // Rotated box on high layer bit 26
                var qRot = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitZ, 10.0f, layerMask: layerHigh, closestOnly: true);
                bool hitRot = context.Physics3D.TryRaycastClosest(in qRot, out Physics3DQueryHit hRot);
                float expectedDist = 5.0f - MathF.Sqrt(2.0f) * 0.5f;
                RotatedBoxHitExact = hitRot && MathF.Abs(hRot.Distance - expectedDist) < 0.02f;

                var qWrongBit = Physics3DQueryDesc.Raycast(Vector3.Zero, Vector3.UnitZ, 10.0f, layerMask: 1u << 25, closestOnly: true);
                HighBitLayerFilterExact = hitRot && !context.Physics3D.TryRaycastClosest(in qWrongBit, out _);

                // Overlap + ShapeCast + batch undersized buffer resize contract
                Span<Physics3DQueryDesc> batch = stackalloc Physics3DQueryDesc[2];
                batch[0] = Physics3DQueryDesc.OverlapSphere(new Vector3(5.0f, 0.0f, 0.0f), 0.25f, layerMask: layerA);
                batch[1] = Physics3DQueryDesc.ShapeCastSphere(Vector3.Zero, 0.25f, Vector3.UnitX, 10.0f, layerMask: layerA, closestOnly: true);
                Span<Physics3DQueryHit> tiny = stackalloc Physics3DQueryHit[1];
                Span<Physics3DQueryRange> ranges = stackalloc Physics3DQueryRange[2];
                int tinyRc = context.Physics3D.ExecuteQueries(batch, tiny, ranges, out int totalReq);
                int fullRc = context.Physics3D.ExecuteQueries(batch, hits, ranges, out int totalReq2);
                BatchResizeExact = tinyRc == -1 && totalReq == 3 &&
                                   fullRc == 3 && totalReq2 == 3 &&
                                   ranges[0].Count == 2 && ranges[1].Count == 1 &&
                                   hits[ranges[0].Offset].Entity.Guid == BoxLowGuid &&
                                   hits[ranges[1].Offset].Entity.Guid == BoxLowGuid;

                // Move kinematic mover from (0,5,0) to (0,6,0) this tick; pre-step still sees y=5, post-step sees y=6.
                var qMoverPre = Physics3DQueryDesc.OverlapSphere(new Vector3(0.0f, 6.0f, 0.0f), 0.1f, layerMask: 1u << 28);
                int preN = context.Physics3D.Overlap(in qMoverPre, hits, out _);
                Assert(preN == 0, $"pre-step query should not see unstepped mover target, got {preN}");
                context.Physics3D.MoveKinematic(_mover, new Vector3(0.0f, 6.0f, 0.0f), Quaternion.Identity);
            }
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            if (_tick == 1)
            {
                Span<Physics3DQueryHit> hits = stackalloc Physics3DQueryHit[2];
                var qMoverPost = Physics3DQueryDesc.OverlapSphere(new Vector3(0.0f, 6.0f, 0.0f), 0.1f, layerMask: 1u << 28);
                int postN = context.Physics3D.Overlap(in qMoverPost, hits, out _);
                PostStepSawMovedBody = postN == 1 && hits[0].Entity.Guid == MoverGuid;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed record P1TickSnapshot(
        int Tick,
        Physics3DBodyState[] States,
        PhysicsContactEvent[] Contacts,
        PhysicsTriggerEvent[] Triggers);

    private sealed class P1GameplayModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        public const int TotalTicks = 280;
        public static readonly AssetGuid SceneGuid = AssetGuid.Parse("34800000-0000-4000-8000-000000000100");
        private static readonly EntityGuid FloorGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000101");
        private static readonly EntityGuid PusherGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000102");
        private static readonly EntityGuid PushedBoxGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000103");
        private static readonly EntityGuid PlatformGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000104");
        private static readonly EntityGuid RiderBoxGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000105");
        private static readonly EntityGuid ThinWallGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000106");
        private static readonly EntityGuid CcdBulletGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000107");
        private static readonly EntityGuid TriggerZoneGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000108");
        private static readonly EntityGuid TriggerVisitorGuid = EntityGuid.Parse("34800000-0000-4000-8000-000000000109");
        private static readonly EntityGuid ForceCapsuleGuid = EntityGuid.Parse("34800000-0000-4000-8000-00000000010a");

        private readonly bool _recordSnapshots;
        private Physics3DBodyHandle _pusher;
        private Physics3DBodyHandle _pushedBox;
        private Physics3DBodyHandle _platform;
        private Physics3DBodyHandle _riderBox;
        private Physics3DBodyHandle _ccdBullet;
        private Physics3DBodyHandle _triggerVisitor;
        private Physics3DBodyHandle _forceCapsule;
        private int _tick;

        public List<P1TickSnapshot>? Snapshots { get; }
        public int ContactEnterCount { get; private set; }
        public int TriggerEnterCount { get; private set; }
        public int TriggerStayCount { get; private set; }
        public bool BulletHitWall { get; private set; }
        public float BulletFinalX { get; private set; }
        public float PushedBoxFinalX { get; private set; }
        public float RiderBoxFinalX { get; private set; }
        public bool VisitorSleptInTrigger { get; private set; }
        public bool SawFalseTriggerExitBeforeRespawn { get; private set; }
        public bool RespawnExitBeforeEnterExact { get; private set; }
        public bool DisableEmittedGen2Exit { get; private set; }
        public float ForceCapsuleVelTick1 { get; private set; }
        public float ForceCapsuleVelTick2 { get; private set; }

        public P1GameplayModule(bool recordSnapshots)
        {
            _recordSnapshots = recordSnapshots;
            if (recordSnapshots) Snapshots = new List<P1TickSnapshot>(TotalTicks);
        }

        public static HeadlessWorldView CreateWorld()
        {
            var w = new HeadlessWorldView();
            w.SetTransform(FloorGuid, TransformData.Identity);
            w.SetTransform(PusherGuid, TransformData.Identity);
            w.SetTransform(PushedBoxGuid, TransformData.Identity);
            w.SetTransform(PlatformGuid, TransformData.Identity);
            w.SetTransform(RiderBoxGuid, TransformData.Identity);
            w.SetTransform(ThinWallGuid, TransformData.Identity);
            w.SetTransform(CcdBulletGuid, TransformData.Identity);
            w.SetTransform(TriggerZoneGuid, TransformData.Identity);
            w.SetTransform(TriggerVisitorGuid, TransformData.Identity);
            w.SetTransform(ForceCapsuleGuid, TransformData.Identity);
            return w;
        }

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            Gravity = new Vector3(0.0f, -9.81f, 0.0f),
            MaxBodies = 64,
            MaxBodyPairs = 512,
            MaxContactConstraints = 512,
            TempAllocatorBytes = 2 * 1024 * 1024,
        };

        public void OnStart(IGameContext context)
        {
            // Lane 0: Static floor (y=0 top)
            var floorCol = BoxCollider3D.Create(new Vector3(40.0f, 0.5f, 40.0f));
            var floorDesc = Body3DCreateDesc.FromBox(in floorCol, new Vector3(0.0f, -0.5f, 0.0f), entity: new EntityRef(FloorGuid, 1u));
            context.Physics3D.CreateBody(in floorDesc);

            // Lane 1 (z = 0): Kinematic pusher pushes Dynamic box along +X
            var pusherCol = BoxCollider3D.Create(new Vector3(0.5f, 0.5f, 0.5f));
            var pusherDesc = Body3DCreateDesc.FromBox(in pusherCol, new Vector3(-2.0f, 0.5f, 0.0f), rigidbody: Rigidbody3D.CreateKinematic(syncTransformToWorld: false), entity: new EntityRef(PusherGuid, 1u));
            _pusher = context.Physics3D.CreateBody(in pusherDesc);

            var pushedCol = BoxCollider3D.Create(new Vector3(0.5f, 0.5f, 0.5f));
            var pushedDesc = Body3DCreateDesc.FromBox(in pushedCol, new Vector3(0.0f, 0.51f, 0.0f), rigidbody: Rigidbody3D.CreateDynamic(1.0f, syncTransformToWorld: false), entity: new EntityRef(PushedBoxGuid, 1u));
            _pushedBox = context.Physics3D.CreateBody(in pushedDesc);

            // Lane 2 (z = 6): Kinematic moving platform carries Dynamic rider box
            var highFriction = PhysicsMaterial3D.Default;
            highFriction.Friction = 0.9f;
            var platCol = BoxCollider3D.Create(new Vector3(2.0f, 0.5f, 2.0f));
            var platDesc = Body3DCreateDesc.FromBox(in platCol, new Vector3(0.0f, 0.5f, 6.0f), rigidbody: Rigidbody3D.CreateKinematic(highFriction, syncTransformToWorld: false), entity: new EntityRef(PlatformGuid, 1u));
            _platform = context.Physics3D.CreateBody(in platDesc);

            var riderCol = BoxCollider3D.Create(new Vector3(0.5f, 0.5f, 0.5f));
            var riderDesc = Body3DCreateDesc.FromBox(in riderCol, new Vector3(0.0f, 1.52f, 6.0f), rigidbody: Rigidbody3D.CreateDynamic(1.0f, material: highFriction, syncTransformToWorld: false), entity: new EntityRef(RiderBoxGuid, 1u));
            _riderBox = context.Physics3D.CreateBody(in riderDesc);

            // Lane 3 (z = -6): Thin 0.04m wall at x=2.0 + 120 m/s LinearCast CCD sphere
            var wallCol = BoxCollider3D.Create(new Vector3(0.02f, 3.0f, 3.0f), layerBits: 1u << 5, collisionMask: 1u << 6);
            var wallDesc = Body3DCreateDesc.FromBox(in wallCol, new Vector3(2.0f, 3.0f, -6.0f), entity: new EntityRef(ThinWallGuid, 1u));
            context.Physics3D.CreateBody(in wallDesc);

            var noGrav = new PhysicsMaterial3D { Friction = 0.0f, Restitution = 0.0f, LinearDamping = 0.0f, AngularDamping = 0.0f, GravityFactor = 0.0f };
            var bulletCol = SphereCollider3D.Create(0.1f, layerBits: 1u << 6, collisionMask: 1u << 5);
            var bulletDesc = Body3DCreateDesc.FromSphere(
                in bulletCol,
                new Vector3(0.0f, 3.0f, -6.0f),
                rigidbody: Rigidbody3D.CreateDynamic(1.0f, Physics3DMotionQuality.LinearCast, noGrav, allowSleep: false, syncTransformToWorld: false),
                entity: new EntityRef(CcdBulletGuid, 1u));
            bulletDesc.LinearVelocity = new Vector3(120.0f, 0.0f, 0.0f);
            _ccdBullet = context.Physics3D.CreateBody(in bulletDesc);

            // Lane 4 (z = 14): Static trigger zone (TagId=7001) + dropping box that sleeps inside, then respawns with gen=2
            var trigCol = BoxCollider3D.Create(new Vector3(2.0f, 1.5f, 2.0f), layerBits: PhysicsLayers.Trigger, collisionMask: PhysicsLayers.Player, isTrigger: true, tagId: 7001u);
            var trigDesc = Body3DCreateDesc.FromBox(in trigCol, new Vector3(0.0f, 1.5f, 14.0f), entity: new EntityRef(TriggerZoneGuid, 1u));
            context.Physics3D.CreateBody(in trigDesc);

            var visCol = BoxCollider3D.Create(new Vector3(0.5f, 0.5f, 0.5f), layerBits: PhysicsLayers.Player, collisionMask: PhysicsLayers.World | PhysicsLayers.Trigger);
            var visDesc = Body3DCreateDesc.FromBox(in visCol, new Vector3(0.0f, 3.5f, 14.0f), rigidbody: Rigidbody3D.CreateDynamic(1.0f, allowSleep: true, syncTransformToWorld: false), entity: new EntityRef(TriggerVisitorGuid, 1u));
            _triggerVisitor = context.Physics3D.CreateBody(in visDesc);

            // Lane 5 (z = -14): Zero-gravity capsule verifying 1-step AddForce duration
            var capCol = CapsuleCollider3D.Create(0.3f, 0.5f, layerBits: 1u << 10, collisionMask: 1u << 10);
            var capDesc = Body3DCreateDesc.FromCapsule(in capCol, new Vector3(0.0f, 5.0f, -14.0f), rigidbody: Rigidbody3D.CreateDynamic(2.0f, material: noGrav, allowSleep: false, syncTransformToWorld: false), entity: new EntityRef(ForceCapsuleGuid, 1u));
            _forceCapsule = context.Physics3D.CreateBody(in capDesc);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;

            // Tick 1: single-step 120 N force on 2 kg capsule -> dv = +1.0 m/s for tick 1 only
            if (_tick == 1)
            {
                context.Physics3D.AddForce(_forceCapsule, new Vector3(120.0f, 0.0f, 0.0f));
            }

            // Ticks 20..110: Move kinematic pusher +4.0m and kinematic platform +3.0m
            if (_tick >= 20 && _tick <= 110)
            {
                float f = (_tick - 19) / 91.0f;
                context.Physics3D.MoveKinematic(_pusher, new Vector3(-2.0f + 4.0f * f, 0.5f, 0.0f), Quaternion.Identity);
                context.Physics3D.MoveKinematic(_platform, new Vector3(3.0f * f, 0.5f, 6.0f), Quaternion.Identity);
            }

            // Tick 250: Destroy gen=1 trigger visitor and respawn SAME GUID gen=2 inside trigger in the SAME tick!
            if (_tick == 250)
            {
                context.Physics3D.DestroyBody(_triggerVisitor);
                var visCol = BoxCollider3D.Create(new Vector3(0.5f, 0.5f, 0.5f), layerBits: PhysicsLayers.Player, collisionMask: PhysicsLayers.World | PhysicsLayers.Trigger);
                var visDesc = Body3DCreateDesc.FromBox(in visCol, new Vector3(0.0f, 1.0f, 14.0f), rigidbody: Rigidbody3D.CreateDynamic(1.0f, syncTransformToWorld: false), entity: new EntityRef(TriggerVisitorGuid, 2u));
                _triggerVisitor = context.Physics3D.CreateBody(in visDesc);
            }

            // Tick 260: Disable gen=2 visitor -> must emit TriggerExit(gen=2)
            if (_tick == 260)
            {
                context.Physics3D.SetBodyEnabled(_triggerVisitor, false);
            }
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            // Verify IEventBus published unmanaged PhysicsContactEvent & PhysicsTriggerEvent match Last* spans identically.
            ReadOnlySpan<PhysicsContactEvent> busContacts = context.Events.Read<PhysicsContactEvent>();
            ReadOnlySpan<PhysicsTriggerEvent> busTriggers = context.Events.Read<PhysicsTriggerEvent>();
            Assert(busContacts.Length == context.Physics3D.LastContactEvents.Length, "IEventBus contact count mismatch");
            Assert(busTriggers.Length == context.Physics3D.LastTriggerEvents.Length, "IEventBus trigger count mismatch");

            for (int i = 0; i < busContacts.Length; ++i)
            {
                ref readonly PhysicsContactEvent ev = ref busContacts[i];
                if (ev.Phase == Physics3DEventPhase.Enter)
                {
                    ContactEnterCount++;
                    if (ev.EntityA.Guid == CcdBulletGuid || ev.EntityB.Guid == CcdBulletGuid) BulletHitWall = true;
                }
            }

            int respawnExitIdx = -1;
            int respawnEnterIdx = -1;
            for (int i = 0; i < busTriggers.Length; ++i)
            {
                ref readonly PhysicsTriggerEvent ev = ref busTriggers[i];
                if (ev.Phase == Physics3DEventPhase.Enter)
                {
                    TriggerEnterCount++;
                    if (_tick == 250 && ev.VisitorEntity == new EntityRef(TriggerVisitorGuid, 2u)) respawnEnterIdx = i;
                }
                else if (ev.Phase == Physics3DEventPhase.Stay)
                {
                    TriggerStayCount++;
                }
                else if (ev.Phase == Physics3DEventPhase.Exit)
                {
                    if (_tick < 250) SawFalseTriggerExitBeforeRespawn = true;
                    if (_tick == 250 && ev.VisitorEntity == new EntityRef(TriggerVisitorGuid, 1u)) respawnExitIdx = i;
                    if (_tick == 260 && ev.VisitorEntity == new EntityRef(TriggerVisitorGuid, 2u)) DisableEmittedGen2Exit = true;
                }
            }
            if (_tick == 250)
            {
                RespawnExitBeforeEnterExact = respawnExitIdx >= 0 && respawnEnterIdx >= 0 && respawnExitIdx < respawnEnterIdx;
            }

            if (_tick == 1 && context.Physics3D.TryGetBodyState(_forceCapsule, out Physics3DBodyState cap1))
                ForceCapsuleVelTick1 = cap1.LinearVelocity.X;
            if (_tick == 2 && context.Physics3D.TryGetBodyState(_forceCapsule, out Physics3DBodyState cap2))
                ForceCapsuleVelTick2 = cap2.LinearVelocity.X;

            if (_tick < 250 && context.Physics3D.TryGetBodyState(_triggerVisitor, out Physics3DBodyState visSt) &&
                (visSt.Flags & Physics3DBodyStateFlags.IsSleeping) != 0)
            {
                VisitorSleptInTrigger = true;
            }

            if (_tick == TotalTicks)
            {
                if (context.Physics3D.TryGetBodyState(_ccdBullet, out Physics3DBodyState bSt)) BulletFinalX = bSt.Position.X;
                if (context.Physics3D.TryGetBodyState(_pushedBox, out Physics3DBodyState pSt)) PushedBoxFinalX = pSt.Position.X;
                if (context.Physics3D.TryGetBodyState(_riderBox, out Physics3DBodyState rSt)) RiderBoxFinalX = rSt.Position.X;
            }

            if (_recordSnapshots)
            {
                Physics3DBodyHandle[] tracked = { _pusher, _pushedBox, _platform, _riderBox, _ccdBullet, _triggerVisitor, _forceCapsule };
                var states = new Physics3DBodyState[tracked.Length];
                for (int i = 0; i < tracked.Length; ++i)
                    context.Physics3D.TryGetBodyState(tracked[i], out states[i]);
                Snapshots!.Add(new P1TickSnapshot(_tick, states, busContacts.ToArray(), busTriggers.ToArray()));
            }
        }

        public void VerifyAssertions(string label)
        {
            Assert(MathF.Abs(ForceCapsuleVelTick1 - 1.0f) < 0.03f, $"{label}: tick 1 1-step AddForce vel={ForceCapsuleVelTick1}");
            Assert(MathF.Abs(ForceCapsuleVelTick2 - 1.0f) < 0.03f, $"{label}: tick 2 force persisted beyond 1 step: vel={ForceCapsuleVelTick2}");
            Assert(PushedBoxFinalX > 2.2f, $"{label}: kinematic pusher failed to push box (finalX={PushedBoxFinalX})");
            Assert(RiderBoxFinalX > 2.4f, $"{label}: moving platform failed to carry rider (finalX={RiderBoxFinalX})");
            Assert(BulletHitWall && BulletFinalX < 2.0f, $"{label}: LinearCast CCD bullet tunneled (hit={BulletHitWall}, finalX={BulletFinalX})");
            Assert(VisitorSleptInTrigger, $"{label}: visitor never slept inside trigger");
            Assert(!SawFalseTriggerExitBeforeRespawn, $"{label}: sleeping visitor emitted spurious TriggerExit");
            Assert(RespawnExitBeforeEnterExact, $"{label}: same-GUID respawn did not emit Exit(gen=1) before Enter(gen=2)");
            Assert(DisableEmittedGen2Exit, $"{label}: SetBodyEnabled(false) did not emit TriggerExit(gen=2)");
            Assert(ContactEnterCount >= 2, $"{label}: expected >=2 ContactEnter events on IEventBus, got {ContactEnterCount}");
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class P1ZeroAllocModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        private Physics3DBodyHandle _kin;
        private Physics3DBodyHandle _dyn;
        private readonly Physics3DQueryHit[] _hitBuf = new Physics3DQueryHit[8];
        private readonly Physics3DQueryDesc[] _qBuf = new Physics3DQueryDesc[2];
        private readonly Physics3DQueryRange[] _rBuf = new Physics3DQueryRange[2];
        private int _tick;
        private long _allocStart;
        public long SteadyAllocBytes { get; private set; } = -1;

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 32, MaxBodyPairs = 256, MaxContactConstraints = 256, TempAllocatorBytes = 1024 * 1024 };

        public void OnStart(IGameContext context)
        {
            var floor = BoxCollider3D.Create(new Vector3(20.0f, 0.5f, 20.0f));
            var dFloor = Body3DCreateDesc.FromBox(in floor, new Vector3(0.0f, -0.5f, 0.0f));
            context.Physics3D.CreateBody(in dFloor);

            var trig = BoxCollider3D.Create(new Vector3(5.0f, 2.0f, 5.0f), isTrigger: true, tagId: 1u);
            var dTrig = Body3DCreateDesc.FromBox(in trig, new Vector3(0.0f, 1.0f, 0.0f));
            context.Physics3D.CreateBody(in dTrig);

            var kinCol = BoxCollider3D.Create(new Vector3(0.5f));
            var dKin = Body3DCreateDesc.FromBox(in kinCol, new Vector3(-2.0f, 0.5f, 0.0f), rigidbody: Rigidbody3D.CreateKinematic());
            _kin = context.Physics3D.CreateBody(in dKin);

            var dynCol = SphereCollider3D.Create(0.5f);
            var dDyn = Body3DCreateDesc.FromSphere(in dynCol, new Vector3(0.0f, 1.0f, 0.0f), rigidbody: Rigidbody3D.CreateDynamic(1.0f, allowSleep: false));
            _dyn = context.Physics3D.CreateBody(in dDyn);

            _qBuf[0] = Physics3DQueryDesc.Raycast(new Vector3(0.0f, 5.0f, 0.0f), -Vector3.UnitY, 10.0f, closestOnly: true);
            _qBuf[1] = Physics3DQueryDesc.OverlapSphere(new Vector3(0.0f, 1.0f, 0.0f), 1.0f, includeTriggers: true);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 40) _allocStart = GC.GetAllocatedBytesForCurrentThread();

            float x = -2.0f + MathF.Sin(_tick * 0.05f) * 0.5f;
            context.Physics3D.MoveKinematic(_kin, new Vector3(x, 0.5f, 0.0f), Quaternion.Identity);
            context.Physics3D.AddForce(_dyn, new Vector3(0.5f, 0.0f, 0.0f));
            context.Physics3D.ExecuteQueries(_qBuf, _hitBuf, _rBuf, out _);
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            _ = context.Events.Read<PhysicsContactEvent>().Length;
            _ = context.Events.Read<PhysicsTriggerEvent>().Length;
            if (_tick == 140) SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocStart;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private static void CompareP1Snapshots(string labelA, List<P1TickSnapshot> a, string labelB, List<P1TickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"snapshot count mismatch: {labelA}={a.Count}, {labelB}={b.Count}");
        for (int t = 0; t < a.Count; ++t)
        {
            Assert(a[t].Tick == b[t].Tick, $"tick mismatch at index {t}");
            Assert(a[t].States.Length == b[t].States.Length, $"state count mismatch at tick {a[t].Tick}");
            for (int i = 0; i < a[t].States.Length; ++i)
            {
                Physics3DBodyState sa = a[t].States[i];
                Physics3DBodyState sb = b[t].States[i];
                if (sa.Entity != sb.Entity || sa.Position != sb.Position || sa.Rotation != sb.Rotation ||
                    sa.LinearVelocity != sb.LinearVelocity || sa.AngularVelocity != sb.AngularVelocity ||
                    sa.Flags != sb.Flags)
                {
                    throw new InvalidOperationException($"State diverged between {labelA} and {labelB} at tick={a[t].Tick} body[{i}]: {sa} vs {sb}");
                }
            }
            Assert(a[t].Contacts.Length == b[t].Contacts.Length,
                $"ContactEvent count diverged between {labelA} and {labelB} at tick={a[t].Tick}: {a[t].Contacts.Length} vs {b[t].Contacts.Length}");
            for (int i = 0; i < a[t].Contacts.Length; ++i)
            {
                PhysicsContactEvent ca = a[t].Contacts[i];
                PhysicsContactEvent cb = b[t].Contacts[i];
                if (ca.Phase != cb.Phase || ca.EntityA != cb.EntityA || ca.EntityB != cb.EntityB ||
                    ca.ContactPoint != cb.ContactPoint || ca.ContactNormal != cb.ContactNormal ||
                    ca.PenetrationDepth != cb.PenetrationDepth)
                {
                    throw new InvalidOperationException($"ContactEvent[{i}] diverged at tick={a[t].Tick}");
                }
            }
            Assert(a[t].Triggers.Length == b[t].Triggers.Length,
                $"TriggerEvent count diverged between {labelA} and {labelB} at tick={a[t].Tick}: {a[t].Triggers.Length} vs {b[t].Triggers.Length}");
            for (int i = 0; i < a[t].Triggers.Length; ++i)
            {
                PhysicsTriggerEvent ta = a[t].Triggers[i];
                PhysicsTriggerEvent tb = b[t].Triggers[i];
                if (ta.Phase != tb.Phase || ta.TriggerEntity != tb.TriggerEntity || ta.VisitorEntity != tb.VisitorEntity ||
                    ta.TriggerTagId != tb.TriggerTagId)
                {
                    throw new InvalidOperationException($"TriggerEvent[{i}] diverged at tick={a[t].Tick}");
                }
            }
        }
    }

    private static string RequireOpt(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException($"Missing required option {key}");

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }
}
