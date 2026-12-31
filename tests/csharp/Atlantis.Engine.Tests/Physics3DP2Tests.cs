using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Tests;

// Spec 0350 P2 T7c: Distributable collision-level fixture verifying built-in atlantis.scene_components/1 round-trip,
// Atlantis.ComponentsCli + cook-physics cache reuse/invalidation/pruning, PHYS201-PHYS206 diagnostics,
// StaticCompound child folding, parent-local write-back, transactional scene-switch rollback, explicit legacy migration,
// runtime RenderGraph debug wireframes (ATLANTIS_VVL_FATAL=1, VVL=0), 0 B/tick steady-state alloc,
// and Live Vulkan vs zero-GPU ReplayRunner parity.
internal static class Physics3DP2Tests
{
    internal static readonly AssetGuid P2SceneGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000001");
    internal static readonly AssetGuid BadSceneGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000002");
    internal static readonly AssetGuid RampMeshGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000011");
    internal static readonly AssetGuid PrismMeshGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000012");
    internal static readonly AssetGuid BoxMeshGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000013");
    internal static readonly AssetGuid HeightMapTexGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000014");

    internal static readonly EntityGuid RampEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000101");
    internal static readonly EntityGuid TerrainEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000102");
    internal static readonly EntityGuid ConvexPropEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000103");
    internal static readonly EntityGuid CartRootEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000104");
    internal static readonly EntityGuid CartBumperEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000105");
    internal static readonly EntityGuid CartOrbEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000106");
    internal static readonly EntityGuid OffsetBoxEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000107");
    internal static readonly EntityGuid TriggerZoneEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000108");
    internal static readonly EntityGuid ParentHolderEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000109");
    internal static readonly EntityGuid ChildDynamicEntity = EntityGuid.Parse("35000000-0000-4000-8000-00000000010a");
    internal static readonly EntityGuid CameraEntity = EntityGuid.Parse("35000000-0000-4000-8000-00000000010f");
    internal static readonly EntityGuid BadEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000201");

    private const int TotalTicks = 180;
    private const uint RampTriggerTagId = 7777u;

    internal static void TestSceneAndCooking(Dictionary<string, string> opts)
    {
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");

        // 1. Verify C ABI v1.37 + all 10 BuiltInComponents (including all 7 P2 3D physics components).
        Physics3DMath.VerifyNativeLayoutParity();

        // 2. Verify PHYS201-PHYS206 entity-level diagnostics & failed-sync rollback preservation.
        VerifyDiagnosticsAndSyncRollback();

        // 2b. Verify SyncFromScene commit-stage capacity pre-check (1->3 fail, 1->2 succeed) & mid-commit fault rollback.
        VerifyCommitCapacityAndFaultRollback();

        // 3. Verify explicit opt-in legacy migration (BoxCollider/TriggerBox -> BoxCollider3D).
        VerifyExplicitLegacyMigration();

        // 4. Build & cook distributable P2 collision level through real asset_cooker + ComponentsCli + cook-physics.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p2_level_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedP2Level cooked = BuildAndCookP2Level(tmpDir, cookerExe, componentsCliDll, simplifyRatio: 1.0f);

            // 4a. Verify incremental cache hit on repeated cook-physics (0 cooked, 3 cached).
            string secondCookOut = RunTool(cookerExe,
                $"--kind=cook-physics --catalog=\"{cooked.CatalogPath}\" --components-manifest=\"{cooked.ComponentsManifestPath}\" " +
                $"--stage-root=\"{cooked.ProjectRoot}\" --project-root=\"{cooked.ProjectRoot}\" " +
                $"--output-dir=\"{cooked.PhysicsShapesDir}\" --manifest-out=\"{cooked.PhysicsShapesManifestPath}\"");
            Assert(secondCookOut.Contains("0 cooked, 3 cached", StringComparison.Ordinal),
                $"expected incremental cook-physics cache hit (0 cooked, 3 cached), got: {secondCookOut}");

            // 4b. Verify config change cooks a new derived blob (1 cooked, 3 cached alongside bad_scene's 1.0 ramp),
            // then restoring 1.0 prunes the stale 0.75 blob back down to 3 blobs!
            string[] beforeBlobs = Directory.GetFiles(cooked.PhysicsShapesDir, "*.aphysshape");
            Assert(beforeBlobs.Length == 3, $"expected 3 .aphysshape blobs, got {beforeBlobs.Length}");
            WriteP2Sidecar(cooked.ProjectRoot, simplifyRatio: 0.75f);
            RunComponentsCliValidate(componentsCliDll, cooked.ProjectRoot, cooked.SceneIndexPath, cooked.ComponentsManifestPath);
            string recookOut = RunTool(cookerExe,
                $"--kind=cook-physics --catalog=\"{cooked.CatalogPath}\" --components-manifest=\"{cooked.ComponentsManifestPath}\" " +
                $"--stage-root=\"{cooked.ProjectRoot}\" --project-root=\"{cooked.ProjectRoot}\" " +
                $"--output-dir=\"{cooked.PhysicsShapesDir}\" --manifest-out=\"{cooked.PhysicsShapesManifestPath}\"");
            Assert(recookOut.Contains("1 cooked, 3 cached", StringComparison.Ordinal),
                $"expected config change to cook 1 new shape & cache 3, got: {recookOut}");
            string[] midBlobs = Directory.GetFiles(cooked.PhysicsShapesDir, "*.aphysshape");
            Assert(midBlobs.Length == 4, $"expected 4 .aphysshape blobs with 0.75 variant active, got {midBlobs.Length}");

            WriteP2Sidecar(cooked.ProjectRoot, simplifyRatio: 1.0f);
            RunComponentsCliValidate(componentsCliDll, cooked.ProjectRoot, cooked.SceneIndexPath, cooked.ComponentsManifestPath);
            string pruneOut = RunTool(cookerExe,
                $"--kind=cook-physics --catalog=\"{cooked.CatalogPath}\" --components-manifest=\"{cooked.ComponentsManifestPath}\" " +
                $"--stage-root=\"{cooked.ProjectRoot}\" --project-root=\"{cooked.ProjectRoot}\" " +
                $"--output-dir=\"{cooked.PhysicsShapesDir}\" --manifest-out=\"{cooked.PhysicsShapesManifestPath}\"");
            Assert(pruneOut.Contains("0 cooked, 3 cached", StringComparison.Ordinal),
                $"expected restore to hit 3 cached shapes, got: {pruneOut}");
            string[] afterBlobs = Directory.GetFiles(cooked.PhysicsShapesDir, "*.aphysshape");
            Assert(afterBlobs.Length == 3 && afterBlobs.OrderBy(x => x).SequenceEqual(beforeBlobs.OrderBy(x => x)),
                "expected stale 0.75 .aphysshape blob to be pruned automatically");

            // 5. Run 3x zero-GPU ReplayRunner over full cooked P2 level with transactional bad-scene rollback at tick 60.
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            Assert(manifest.TryGetScene(P2SceneGuid, out SceneComponentsManifestScene? p2Scene) &&
                   p2Scene.Entities.Any(e => e.Guid == CartBumperEntity && e.Parent == CartRootEntity) &&
                   p2Scene.Entities.Any(e => e.Guid == ChildDynamicEntity && e.Parent == ParentHolderEntity),
                "scene_components_manifest.json must persist optional parent hierarchy links");

            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
            var replay = new InputReplay(P2SceneGuid, 1.0f / 60.0f, TotalTicks, Array.Empty<InputReplayEvent>());
            var runs = new P2LevelModule[3];
            for (int r = 0; r < 3; ++r)
            {
                runs[r] = new P2LevelModule(recordSnapshots: true, attemptBadSceneRollback: true, enableDebugDraw: true);
                var scenes = new HeadlessSceneManager(P2SceneGuid, new[] { BadSceneGuid });
                using var err = new StringWriter();
                ulong ticks = ReplayRunner.RunHeadless(
                    runs[r],
                    new HeadlessWorldView(),
                    replay,
                    scenes: scenes,
                    componentsManifest: manifest,
                    componentsRootDirectory: cooked.ProjectRoot,
                    componentBinders: binders,
                    errorWriter: err);
                Assert(ticks == TotalTicks, $"run {r}: expected {TotalTicks} ticks, got {ticks}");
                Assert(err.ToString().Contains(Physics3DTransformMath.CodeConcaveNonStatic, StringComparison.Ordinal),
                    $"run {r}: expected PHYS202 diagnostic on aborted bad-scene swap, got: {err}");
                runs[r].VerifyAssertions($"headless run {r}");
            }

            CompareSnapshots("headless#0", runs[0].Snapshots!, "headless#1", runs[1].Snapshots!);
            CompareSnapshots("headless#0", runs[0].Snapshots!, "headless#2", runs[2].Snapshots!);

            // 6. Verify 0 B/tick steady-state managed allocation on P2 complex/compound simulation loop.
            var zeroAllocMod = new P2LevelModule(recordSnapshots: false, attemptBadSceneRollback: false, enableDebugDraw: false, measureZeroAlloc: true);
            ulong zTicks = ReplayRunner.RunHeadless(
                zeroAllocMod,
                new HeadlessWorldView(),
                replay,
                scenes: new HeadlessSceneManager(P2SceneGuid, new[] { BadSceneGuid }),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            Assert(zTicks == TotalTicks, $"zero-alloc run: expected {TotalTicks} ticks");
            Assert(zeroAllocMod.SteadyAllocBytes == 0,
                $"expected 0 B/tick steady-state managed allocation on P2 complex/compound level, got {zeroAllocMod.SteadyAllocBytes} B");

            Console.WriteLine(
                $"[physics3d-p2] T7c scene sync, cook-physics cache/invalidation, PHYS201-PHYS206, rollback, migration & 3x{TotalTicks}-tick headless parity passed " +
                $"(0 divergences, bodies={runs[0].SyncedBodyCount}, shapes={runs[0].LoadedShapeCount}, debugLines={runs[0].DebugLineCount}, steadyAlloc={zeroAllocMod.SteadyAllocBytes} B).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static void TestLevelLive(Dictionary<string, string> opts)
    {
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");
        string shaderManifest = RequireOpt(opts, "--shader-manifest");
        string envPath = RequireOpt(opts, "--env");
        string envMeta = RequireOpt(opts, "--env-meta");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p2_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedP2Level cooked = BuildAndCookP2Level(tmpDir, cookerExe, componentsCliDll, simplifyRatio: 1.0f);
            var replay = new InputReplay(P2SceneGuid, 1.0f / 60.0f, TotalTicks, Array.Empty<InputReplayEvent>());
            string replayPath = Path.Combine(tmpDir, "p2_level.atlantis-replay.jsonl");
            replay.Save(replayPath);

            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();

            // 1. Live Vulkan run with Fatal VVL + RenderGraph runtime debug lines enabled (atlantis_rt_set_debug_lines).
            var liveMod = new P2LevelModule(recordSnapshots: true, attemptBadSceneRollback: true, enableDebugDraw: true);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "Physics3DP2LevelLive",
                CatalogPath = cooked.CatalogPath,
                SceneGuid = P2SceneGuid,
                ShaderManifestPath = shaderManifest,
                DefaultEnvironmentPath = envPath,
                DefaultEnvironmentMetaPath = envMeta,
                ComponentsManifestPath = cooked.ComponentsManifestPath,
                ComponentBinders = binders,
                EnableValidationLayers = true,
                RenderPath = RenderPath.Forward,
                Headless = true,
                HeadlessWidth = 320u,
                HeadlessHeight = 180u,
                PlaybackReplayPath = replayPath,
                FixedDeltaTime = 1.0f / 60.0f,
            };

            using var liveErr = new StringWriter();
            int rc = GameHost.Run(liveMod, liveOpts, liveErr);
            Assert(rc == GameHost.ExitOk, $"Live Vulkan P2 level failed rc={rc}: {liveErr}");
            Assert(liveErr.ToString().Contains(Physics3DTransformMath.CodeConcaveNonStatic, StringComparison.Ordinal),
                $"Live Vulkan bad-scene rollback must report PHYS202: {liveErr}");
            liveMod.VerifyAssertions("Live Vulkan");

            // 2. Zero-GPU ReplayRunner run over identical cooked manifest + .aphysshape cache.
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            var headlessMod = new P2LevelModule(recordSnapshots: true, attemptBadSceneRollback: true, enableDebugDraw: true);
            using var headlessErr = new StringWriter();
            ReplayRunner.RunHeadless(
                headlessMod,
                new HeadlessWorldView(),
                replay,
                scenes: new HeadlessSceneManager(P2SceneGuid, new[] { BadSceneGuid }),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders,
                errorWriter: headlessErr);
            headlessMod.VerifyAssertions("zero-GPU ReplayRunner");

            // 3. Exact parity across Live Vulkan and zero-GPU ReplayRunner (poses, parent-local write-back, events, debug line counts).
            CompareSnapshots("Live Vulkan", liveMod.Snapshots!, "zero-GPU ReplayRunner", headlessMod.Snapshots!);
            Console.WriteLine(
                $"[physics3d-p2] T7c Live Vulkan (RenderGraph debug lines, VVL=0) vs zero-GPU {TotalTicks}-tick parity passed " +
                $"(0 divergences, bodies={liveMod.SyncedBodyCount}, debugLines={liveMod.DebugLineCount}).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyDiagnosticsAndSyncRollback()
    {
        var mod = new DiagnosticsProbeModule();
        var replay = new InputReplay(P2SceneGuid, 1.0f / 60.0f, 1, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(mod, new HeadlessWorldView(), replay);
        Assert(mod.SawPhys201, "expected PHYS201 diagnostic for Dynamic rigidbody under Dynamic ancestor");
        Assert(mod.SawPhys202, "expected PHYS202 diagnostic for StaticTriangleMesh / HeightField on Dynamic body");
        Assert(mod.SawPhys203, "expected PHYS203 diagnostic for sheared world transform");
        Assert(mod.SawPhys204, "expected PHYS204 diagnostic for negative/zero scale");
        Assert(mod.SawPhys205, "expected PHYS205 diagnostic for non-uniform Sphere/Capsule scale");
        Assert(mod.SawPhys206, "expected PHYS206 diagnostic for missing/corrupt .aphysshape");
        Assert(mod.RollbackPreservedPriorBody, "failed SyncFromScene must preserve previously synced bodies intact");
    }

    private static void VerifyExplicitLegacyMigration()
    {
        var world = new HeadlessWorldView();
        var eSolid = EntityGuid.Parse("35000000-0000-4000-8000-000000000901");
        var eTrig = EntityGuid.Parse("35000000-0000-4000-8000-000000000902");
        world.SeedEntity(eSolid, new TransformData(new Vector3(1, 2, 3), Vector3.Zero, new Vector3(2, 4, 2)));
        world.SeedEntity(eTrig, new TransformData(new Vector3(5, 0, 0), Vector3.Zero, Vector3.One));

        var store = new ComponentStore();
        var legacyBox = new BoxCollider
        {
            LocalCenter = new Vector3(0, 2, 0),
            LocalHalfExtents = new Vector3(2, 4, 2),
            LayerMask = PhysicsLayers.World,
            InheritScale = 0, // Must counter-scale so world extents remain (2,4,2) under entity scale (2,4,2)!
            InheritRotation = 1,
            Enabled = 1,
        };
        var legacyTrig = new TriggerBox
        {
            LocalCenter = new Vector3(0, 0.5f, 0),
            LocalHalfExtents = new Vector3(1, 1, 1),
            LayerMask = PhysicsLayers.Player,
            TagId = 9001u,
            InheritScale = 1,
            InheritRotation = 1,
            Enabled = 1,
        };
        store.Set(eSolid, in legacyBox);
        store.Set(eTrig, in legacyTrig);

        // Must never run automatically; only converts when caller invokes Physics3DMigration explicitly.
        Assert(!store.Has<BoxCollider3D>(eSolid) && !store.Has<BoxCollider3D>(eTrig),
            "legacy colliders must never auto-convert without explicit migration call");

        var convertedList = new List<EntityGuid>();
        int count = Physics3DMigration.ConvertLegacyColliders(store, world, removeLegacy: true, convertedEntities: convertedList);
        Assert(count == 2 && convertedList.Count == 2, $"expected 2 migrated entities, got {count}");
        Assert(!store.Has<BoxCollider>(eSolid) && !store.Has<TriggerBox>(eTrig), "removeLegacy=true must remove legacy components");
        Assert(store.TryGet(eSolid, out BoxCollider3D b3d) &&
               Vector3.Distance(b3d.HalfExtents, new Vector3(1, 1, 1)) < 1e-4f &&
               Vector3.Distance(b3d.LocalCenter, new Vector3(0, 0.5f, 0)) < 1e-4f &&
               b3d.IsTrigger == 0,
            "migrated BoxCollider with InheritScale=0 must counter-scale local extents & center cleanly");
        Assert(store.TryGet(eTrig, out BoxCollider3D t3d) &&
               t3d.IsTrigger == 1 && t3d.TagId == 9001u &&
               t3d.LayerBits == PhysicsLayers.Trigger && t3d.CollisionMask == PhysicsLayers.Player,
            "migrated TriggerBox must preserve IsTrigger=1, TagId, and masks");
    }

    private sealed class DiagnosticsProbeModule : IGameModule, IPhysics3DModule
    {
        public bool SawPhys201 { get; private set; }
        public bool SawPhys202 { get; private set; }
        public bool SawPhys203 { get; private set; }
        public bool SawPhys204 { get; private set; }
        public bool SawPhys205 { get; private set; }
        public bool SawPhys206 { get; private set; }
        public bool RollbackPreservedPriorBody { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 64, TempAllocatorBytes = 512 * 1024 };

        public void OnStart(IGameContext context)
        {
            // Seed a valid initial scene and sync it successfully.
            var goodWorld = new HeadlessWorldView();
            var goodEntity = EntityGuid.Parse("35000000-0000-4000-8000-000000000801");
            goodWorld.SeedEntity(goodEntity, new TransformData(new Vector3(0, 1, 0), Vector3.Zero, Vector3.One));
            var goodStore = new ComponentStore();
            var goodBox = BoxCollider3D.Create(new Vector3(0.5f));
            goodStore.Set(goodEntity, in goodBox);
            Physics3DSceneSyncResult goodRes = context.Physics3D.SyncFromScene(goodWorld, goodStore);
            Assert(goodRes.IsOk && goodRes.CreatedBodies == 1, "initial valid SyncFromScene must succeed");
            Physics3DBodyHandle goodHandle = goodRes.EntityBodies[goodEntity];

            // Now build an invalid scene triggering PHYS201, PHYS202, PHYS203, PHYS204, PHYS205, and PHYS206 simultaneously.
            var badWorld = new HeadlessWorldView();
            var badStore = new ComponentStore();

            var dynParent = EntityGuid.Parse("35000000-0000-4000-8000-000000000811");
            var dynChild = EntityGuid.Parse("35000000-0000-4000-8000-000000000812");
            badWorld.SeedEntity(dynParent, TransformData.Identity);
            badWorld.SeedEntity(dynChild, new TransformData(new Vector3(0, 1, 0), Vector3.Zero, Vector3.One), parent: dynParent);
            var dynRb = Rigidbody3D.CreateDynamic(1.0f);
            badStore.Set(dynParent, in dynRb);
            badStore.Set(dynChild, in dynRb);
            badStore.Set(dynParent, in goodBox);
            badStore.Set(dynChild, in goodBox);

            var concaveDyn = EntityGuid.Parse("35000000-0000-4000-8000-000000000813");
            badWorld.SeedEntity(concaveDyn, TransformData.Identity);
            badStore.Set(concaveDyn, in dynRb);
            var triMesh = MeshCollider3D.Create(RampMeshGuid, MeshColliderShapeMode.StaticTriangleMesh);
            badStore.Set(concaveDyn, in triMesh);

            var shearParent = EntityGuid.Parse("35000000-0000-4000-8000-000000000814");
            var shearChild = EntityGuid.Parse("35000000-0000-4000-8000-000000000815");
            badWorld.SeedEntity(shearParent, new TransformData(Vector3.Zero, Vector3.Zero, new Vector3(2, 1, 1)));
            badWorld.SeedEntity(shearChild, new TransformData(Vector3.Zero, new Vector3(0, 0, MathF.PI * 0.25f), Vector3.One), parent: shearParent);
            var shearGrandChild = EntityGuid.Parse("35000000-0000-4000-8000-000000000816");
            badWorld.SeedEntity(shearGrandChild, new TransformData(Vector3.Zero, Vector3.Zero, new Vector3(1, 2, 1)), parent: shearChild);
            badStore.Set(shearGrandChild, in goodBox);

            var negScale = EntityGuid.Parse("35000000-0000-4000-8000-000000000817");
            badWorld.SeedEntity(negScale, new TransformData(Vector3.Zero, Vector3.Zero, new Vector3(-1, 1, 1)));
            badStore.Set(negScale, in goodBox);

            var nonUniformSphere = EntityGuid.Parse("35000000-0000-4000-8000-000000000818");
            badWorld.SeedEntity(nonUniformSphere, new TransformData(Vector3.Zero, Vector3.Zero, new Vector3(1, 2, 1)));
            var sph = SphereCollider3D.Create(0.5f);
            badStore.Set(nonUniformSphere, in sph);

            var missingBlobMesh = EntityGuid.Parse("35000000-0000-4000-8000-000000000819");
            badWorld.SeedEntity(missingBlobMesh, TransformData.Identity);
            var convex = MeshCollider3D.Create(PrismMeshGuid, MeshColliderShapeMode.ConvexHull);
            badStore.Set(missingBlobMesh, in convex);

            Physics3DSceneSyncResult badRes = context.Physics3D.SyncFromScene(badWorld, badStore, physicsShapesManifestPath: "nonexistent_manifest.json");
            Assert(!badRes.IsOk, "invalid SyncFromScene must return IsOk=false");
            SawPhys201 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeDynamicUnderDynamic && d.Entity == dynChild);
            SawPhys202 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeConcaveNonStatic && d.Entity == concaveDyn);
            SawPhys203 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeShearedTransform && d.Entity == shearGrandChild);
            SawPhys204 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeInvalidScale && d.Entity == negScale);
            SawPhys205 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeNonUniformScale && d.Entity == nonUniformSphere);
            SawPhys206 = badRes.Diagnostics.Any(d => d.Code == Physics3DTransformMath.CodeCookedShapeError && d.Entity == missingBlobMesh);

            // Prior synced body must remain alive and hittable after failed SyncFromScene!
            RollbackPreservedPriorBody = context.Physics3D.TryGetBodyState(goodHandle, out _) &&
                                         context.Physics3D.GetStats().LiveBodies == 1u;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }

    private static void VerifyCommitCapacityAndFaultRollback()
    {
        static EntityGuid MakeId(int i) => EntityGuid.Parse($"35000000-0000-4000-8000-000000009{i:d3}");
        static (HeadlessWorldView World, ComponentStore Components) MakeBoxScene(int count, bool dynamic = false)
        {
            var w = new HeadlessWorldView();
            var c = new ComponentStore();
            var box = BoxCollider3D.Create(new Vector3(0.5f));
            var rb = Rigidbody3D.CreateDynamic(2.0f);
            for (int i = 1; i <= count; ++i)
            {
                EntityGuid id = MakeId(i);
                w.SeedEntity(id, new TransformData(new Vector3(i * 2.0f, 3.0f, 0.0f), Vector3.Zero, Vector3.One));
                c.Set(id, in box);
                if (dynamic) c.Set(id, in rb);
            }
            return (w, c);
        }

        // 1. MaxBodies=2: 1->3 rejected cleanly while old handle stays valid & steppable; then 1->2 succeeds!
        using (var batch = Physics3DBatchRunner.Create(new Physics3DBatchConfig
        {
            WorldCount = 1,
            BatchWorkerThreads = 0,
            WorldConfig = new Physics3DWorldConfig { MaxBodies = 2, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 512 * 1024 },
        }))
        {
            IPhysics3DView w = batch.GetWorld(0);
            var (s1, c1) = MakeBoxScene(1, dynamic: true);
            Physics3DSceneSyncResult r1 = w.SyncFromScene(s1, c1);
            Assert(r1.IsOk && r1.CreatedBodies == 1, "Initial Sync(1) on MaxBodies=2 must succeed");
            Physics3DBodyHandle orig = r1.EntityBodies[MakeId(1)];

            var (s3, c3) = MakeBoxScene(3);
            Physics3DSceneSyncResult r3 = w.SyncFromScene(s3, c3);
            Assert(!r3.IsOk && r3.Diagnostics.Count > 0, "Sync(3) on MaxBodies=2 must return IsOk=false with diagnostic");
            Assert(w.TryGetBodyState(orig, out Physics3DBodyState beforeStep) && w.GetStats().LiveBodies == 1u,
                "Failed Sync(3) must preserve original synced body handle and live count");

            // Original scene must remain fully steppable after failed Sync(3).
            batch.StepBatch(1.0f / 60.0f, 1UL);
            Assert(w.TryGetBodyState(orig, out Physics3DBodyState afterStep) && afterStep.Position.Y < beforeStep.Position.Y,
                "Preserved scene body must continue stepping after failed Sync(3)");

            // Replacing 1 synced body with 2 synced bodies on MaxBodies=2 must succeed (net capacity = 2 <= 2)!
            var (s2, c2) = MakeBoxScene(2);
            Physics3DSceneSyncResult r2 = w.SyncFromScene(s2, c2);
            Assert(r2.IsOk && r2.CreatedBodies == 2 && w.GetStats().LiveBodies == 2u,
                "Sync(2) replacing Sync(1) on MaxBodies=2 must succeed (no false old+new sum rejection)");
            Assert(!w.TryGetBodyState(orig, out _), "Replaced old body handle must become invalid after successful Sync(2)");
        }

        // 2. Retained manual body + synced scene capacity check (MaxBodies=2: 1 manual + 1 synced -> Sync(2) rejected!).
        using (var batch = Physics3DBatchRunner.Create(new Physics3DBatchConfig
        {
            WorldCount = 1,
            BatchWorkerThreads = 0,
            WorldConfig = new Physics3DWorldConfig { MaxBodies = 2, MaxBodyPairs = 64, MaxContactConstraints = 64, TempAllocatorBytes = 512 * 1024 },
        }))
        {
            IPhysics3DView w = batch.GetWorld(0);
            Physics3DBodyHandle manual = w.CreateBox(BoxBodyCreateDesc.CreateStatic(new Vector3(0, -1, 0), new Vector3(10, 0.5f, 10)));
            var (s1, c1) = MakeBoxScene(1);
            Physics3DSceneSyncResult r1 = w.SyncFromScene(s1, c1);
            Assert(r1.IsOk && w.GetStats().LiveBodies == 2u, "1 manual + 1 synced on MaxBodies=2 must succeed");
            Physics3DBodyHandle origSynced = r1.EntityBodies[MakeId(1)];

            var (s2, c2) = MakeBoxScene(2);
            Physics3DSceneSyncResult r2 = w.SyncFromScene(s2, c2);
            Assert(!r2.IsOk, "1 retained manual + 2 new synced on MaxBodies=2 must be rejected");
            Assert(w.TryGetBodyState(manual, out _) && w.TryGetBodyState(origSynced, out _) && w.GetStats().LiveBodies == 2u,
                "Rejected sync must keep both manual and prior synced bodies alive");
        }

        // 3. Downstream mid-commit failure: bodies commit first, then native CreateCharacter rejects unknown flag bits;
        //    newly created bodies must be rolled back and the original synced handle + raycast hit must remain intact!
        using (var batch = Physics3DBatchRunner.Create(new Physics3DBatchConfig
        {
            WorldCount = 1,
            BatchWorkerThreads = 0,
            WorldConfig = new Physics3DWorldConfig { MaxBodies = 16, MaxBodyPairs = 128, MaxContactConstraints = 128, TempAllocatorBytes = 1024 * 1024 },
        }))
        {
            IPhysics3DView w = batch.GetWorld(0);
            var (s1, c1) = MakeBoxScene(1);
            Physics3DSceneSyncResult r1 = w.SyncFromScene(s1, c1);
            Assert(r1.IsOk, "Initial Sync(1) for downstream commit failure test must succeed");
            Physics3DBodyHandle orig = r1.EntityBodies[MakeId(1)];

            var (sFail, cFail) = MakeBoxScene(3);
            EntityGuid badCharEntity = MakeId(99);
            sFail.SeedEntity(badCharEntity, new TransformData(new Vector3(0.0f, 1.0f, 0.0f), Vector3.Zero, Vector3.One));
            CharacterController3D badChar = CharacterController3D.Create(radius: 0.35f, height: 0.719995f);
            // Passes managed prepare (-1e-5f tolerance), rejected by native validateCharacterCreateDesc after bodies commit.
            cFail.Set(badCharEntity, in badChar);

            Physics3DSceneSyncResult rf = w.SyncFromScene(sFail, cFail);
            Assert(!rf.IsOk && rf.Diagnostics.Count > 0,
                "Downstream CreateCharacter commit failure must return IsOk=false with diagnostic");
            Assert(w.TryGetBodyState(orig, out _) && w.GetStats().LiveBodies == 1u,
                "Downstream commit failure must roll back all newly created bodies and preserve original body handle");
            var ray = Physics3DQueryDesc.Raycast(new Vector3(2.0f, 10.0f, 0.0f), -Vector3.UnitY, 20.0f, closestOnly: true);
            Span<Physics3DQueryHit> hits = stackalloc Physics3DQueryHit[2];
            Assert(w.Raycast(in ray, hits, out _) == 1 && hits[0].Body == orig,
                "Original body must remain hittable by raycast after downstream mid-commit rollback");
        }
    }

    private sealed record P2TickSnapshot(
        int Tick,
        Physics3DBodyState[] Bodies,
        TransformData ChildDynamicLocalTransform,
        PhysicsContactEvent[] Contacts,
        PhysicsTriggerEvent[] Triggers,
        int DebugLines);

    private sealed class P2LevelModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        private readonly bool _recordSnapshots;
        private readonly bool _attemptBadSceneRollback;
        private readonly bool _enableDebugDraw;
        private readonly bool _measureZeroAlloc;

        private Physics3DBodyHandle _convexProp;
        private Physics3DBodyHandle _cartRoot;
        private Physics3DBodyHandle _childDynamic;
        private Physics3DDebugLine[] _debugBuf = new Physics3DDebugLine[4096];
        private int _tick;
        private long _allocStart;

        public List<P2TickSnapshot>? Snapshots { get; }
        public int SyncedBodyCount { get; private set; }
        public int LoadedShapeCount { get; private set; }
        public int DebugLineCount { get; private set; }
        public bool TriggerEnteredWithExpectedTag { get; private set; }
        public bool RollbackKeptP2Scene { get; private set; }
        public float ConvexFinalX { get; private set; }
        public float CartFinalY { get; private set; }
        public TransformData ChildFinalLocal { get; private set; }
        public Vector3 ChildFinalWorldPos { get; private set; }
        public long SteadyAllocBytes { get; private set; }

        public P2LevelModule(bool recordSnapshots, bool attemptBadSceneRollback, bool enableDebugDraw, bool measureZeroAlloc = false)
        {
            _recordSnapshots = recordSnapshots;
            _attemptBadSceneRollback = attemptBadSceneRollback;
            _enableDebugDraw = enableDebugDraw;
            _measureZeroAlloc = measureZeroAlloc;
            if (recordSnapshots) Snapshots = new List<P2TickSnapshot>(TotalTicks);
        }

        public Physics3DWorldConfig GetPhysics3DConfig() => new()
        {
            Gravity = new Vector3(0.0f, -9.81f, 0.0f),
            MaxBodies = 128,
            MaxBodyPairs = 1024,
            MaxContactConstraints = 1024,
            TempAllocatorBytes = 2 * 1024 * 1024,
        };

        public void OnStart(IGameContext context)
        {
            context.Physics3D.DebugDrawEnabled = _enableDebugDraw;
            Physics3DSceneSyncResult sync = context.Physics3D.SyncFromScene(context.World, context.Components);
            if (!sync.IsOk)
            {
                string errs = string.Join("; ", sync.Diagnostics.Select(d => $"{d.Code}({d.Entity}): {d.Message}"));
                throw new InvalidOperationException($"P2 SyncFromScene failed: {errs}");
            }
            SyncedBodyCount = sync.CreatedBodies;
            LoadedShapeCount = sync.LoadedShapes;
            _convexProp = sync.EntityBodies[ConvexPropEntity];
            _cartRoot = sync.EntityBodies[CartRootEntity];
            _childDynamic = sync.EntityBodies[ChildDynamicEntity];

            if (_enableDebugDraw)
            {
                DebugLineCount = context.Physics3D.ExtractDebugLines(_debugBuf, out _);
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_measureZeroAlloc && _tick == 30)
                _allocStart = GC.GetTotalAllocatedBytes(false);
            if (_attemptBadSceneRollback && _tick == 60)
                context.Scenes.LoadScene(BadSceneGuid);
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            if (_attemptBadSceneRollback && _tick == 61)
                RollbackKeptP2Scene = context.Scenes.CurrentSceneGuid == P2SceneGuid && context.Physics3D.TryGetBodyState(_convexProp, out _);

            ReadOnlySpan<PhysicsTriggerEvent> trigs = context.Physics3D.LastTriggerEvents;
            for (int i = 0; i < trigs.Length; ++i)
            {
                if (trigs[i].Phase == Physics3DEventPhase.Enter && trigs[i].TriggerTagId == RampTriggerTagId)
                    TriggerEnteredWithExpectedTag = true;
            }

            if (_measureZeroAlloc && _tick == 160)
                SteadyAllocBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocStart);

            if (_tick == TotalTicks)
            {
                if (context.Physics3D.TryGetBodyState(_convexProp, out var cs)) ConvexFinalX = cs.Position.X;
                if (context.Physics3D.TryGetBodyState(_cartRoot, out var ks)) CartFinalY = ks.Position.Y;
                if (context.Physics3D.TryGetBodyState(_childDynamic, out var ds)) ChildFinalWorldPos = ds.Position;
                ChildFinalLocal = context.World.GetTransform(ChildDynamicEntity);
            }

            if (_recordSnapshots)
            {
                int lines = _enableDebugDraw ? context.Physics3D.ExtractDebugLines(_debugBuf, out _) : 0;
                var states = new Physics3DBodyState[3];
                context.Physics3D.TryGetBodyState(_convexProp, out states[0]);
                context.Physics3D.TryGetBodyState(_cartRoot, out states[1]);
                context.Physics3D.TryGetBodyState(_childDynamic, out states[2]);
                Snapshots!.Add(new P2TickSnapshot(
                    _tick,
                    states,
                    context.World.GetTransform(ChildDynamicEntity),
                    context.Physics3D.LastContactEvents.ToArray(),
                    context.Physics3D.LastTriggerEvents.ToArray(),
                    lines));
            }
        }

        public void OnShutdown(IGameContext context) { }

        public void VerifyAssertions(string label)
        {
            Assert(SyncedBodyCount == 7, $"{label}: expected 7 synced bodies (CartBumper & CartOrb folded into CartRoot compound), got {SyncedBodyCount}");
            Assert(LoadedShapeCount >= 4, $"{label}: expected >= 4 loaded shapes (ramp+prism+terrain+compound), got {LoadedShapeCount}");
            Assert(ConvexFinalX > 0.2f, $"{label}: dynamic ConvexHull prop should slide down TriangleMesh ramp toward +X (finalX={ConvexFinalX:F3})");
            Assert(TriggerEnteredWithExpectedTag, $"{label}: sliding ConvexHull prop must enter TriggerZone (TagId={RampTriggerTagId})");
            Assert(CartFinalY > -0.5f && CartFinalY < 3.5f, $"{label}: StaticCompound cart should settle cleanly on HeightField terrain (finalY={CartFinalY:F3})");
            // ParentHolder is at (0, 2, -6) rotated +90 deg around Y; verify ChildDynamic's parent-local transform maps back to world pos!
            Matrix4x4 parentMat = Physics3DTransformMath.BuildLocalMatrix(new TransformData(new Vector3(0, 2, -6), new Vector3(0, MathF.PI * 0.5f, 0), Vector3.One));
            Vector3 reconstructedWorld = Vector3.Transform(ChildFinalLocal.Position, parentMat);
            Assert(Vector3.Distance(reconstructedWorld, ChildFinalWorldPos) < 1e-3f,
                $"{label}: ChildDynamic parent-local write-back mismatch (reconstructed={reconstructedWorld}, world={ChildFinalWorldPos})");
            if (_attemptBadSceneRollback)
                Assert(RollbackKeptP2Scene, $"{label}: aborted bad-scene swap must preserve P2SceneGuid & live bodies");
            if (_enableDebugDraw)
                Assert(DebugLineCount > 40, $"{label}: expected > 40 extracted debug wireframe lines, got {DebugLineCount}");
        }
    }

    private sealed record CookedP2Level(
        string ProjectRoot,
        string CatalogPath,
        string SceneIndexPath,
        string ComponentsManifestPath,
        string PhysicsShapesDir,
        string PhysicsShapesManifestPath);

    private static CookedP2Level BuildAndCookP2Level(string rootDir, string cookerExe, string componentsCliDll, float simplifyRatio)
    {
        string assetsDir = Path.Combine(rootDir, "assets");
        string cookedDir = Path.Combine(rootDir, "cooked");
        Directory.CreateDirectory(Path.Combine(assetsDir, "meshes"));
        Directory.CreateDirectory(Path.Combine(assetsDir, "textures"));
        Directory.CreateDirectory(Path.Combine(assetsDir, "scenes"));
        Directory.CreateDirectory(Path.Combine(rootDir, "gameplay", "scenes"));
        Directory.CreateDirectory(cookedDir);

        WriteUtf8(Path.Combine(assetsDir, "meshes", "ramp.mesh.txt"), MakeRampMeshTxt());
        WriteUtf8(Path.Combine(assetsDir, "meshes", "prism.mesh.txt"), MakePrismMeshTxt());
        WriteUtf8(Path.Combine(assetsDir, "meshes", "box.mesh.txt"), MakeUnitBoxMeshTxt());
        WriteGrayscalePng16x16(Path.Combine(assetsDir, "textures", "terrain_hm.png"));
        WriteUtf8(Path.Combine(assetsDir, "scenes", "p2_level.scene.txt"), MakeP2LevelSceneTxt());
        WriteUtf8(Path.Combine(assetsDir, "scenes", "bad_scene.scene.txt"), MakeBadSceneTxt());

        string catalogSrc = Path.Combine(assetsDir, "asset_catalog.txt");
        WriteUtf8(catalogSrc,
            "atlantis_asset_catalog_source_version: 1\n" +
            "entry_count: 6\n" +
            $"asset: guid={BoxMeshGuid} type=mesh root=assets path=meshes/box.mesh.txt\n" +
            $"asset: guid={PrismMeshGuid} type=mesh root=assets path=meshes/prism.mesh.txt\n" +
            $"asset: guid={RampMeshGuid} type=mesh root=assets path=meshes/ramp.mesh.txt\n" +
            $"asset: guid={BadSceneGuid} type=scene root=assets path=scenes/bad_scene.scene.txt\n" +
            $"asset: guid={P2SceneGuid} type=scene root=assets path=scenes/p2_level.scene.txt\n" +
            $"asset: guid={HeightMapTexGuid} type=texture root=assets path=textures/terrain_hm.png\n");

        // Cook meshes, heightmap texture, and both scenes.
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "ramp.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "prism.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "box.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");
        RunTool(cookerExe, $"--kind=texture --color-space=unorm --source=\"{Path.Combine(assetsDir, "textures", "terrain_hm.png")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");
        RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsDir, "scenes", "p2_level.scene.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");
        RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsDir, "scenes", "bad_scene.scene.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSrc}\"");

        string declPath = Path.Combine(cookedDir, "declarations.txt");
        string fragPath = Path.Combine(cookedDir, "fragments.txt");
        string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
        WriteUtf8(declPath,
            "mesh\tassets\tmeshes/ramp.mesh.txt\n" +
            "mesh\tassets\tmeshes/prism.mesh.txt\n" +
            "mesh\tassets\tmeshes/box.mesh.txt\n" +
            "texture\tassets\ttextures/terrain_hm.png\n" +
            "scene\tassets\tscenes/p2_level.scene.txt\n" +
            "scene\tassets\tscenes/bad_scene.scene.txt\n");
        string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
        Array.Sort(frags, StringComparer.Ordinal);
        WriteUtf8(fragPath, string.Join("\n", frags) + "\n");
        RunTool(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSrc}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

        WriteP2Sidecar(rootDir, simplifyRatio);
        WriteBadSidecar(rootDir);

        string sceneIndexPath = Path.Combine(cookedDir, "scene_index.json");
        WriteUtf8(sceneIndexPath, MakeSceneIndexJson());

        string compManifest = Path.Combine(cookedDir, "scene_components_manifest.json");
        RunComponentsCliValidate(componentsCliDll, rootDir, sceneIndexPath, compManifest);

        string physShapesDir = Path.Combine(cookedDir, "physics_shapes");
        string physShapesManifest = Path.Combine(cookedDir, "physics_shapes_manifest.json");
        RunTool(cookerExe,
            $"--kind=cook-physics --catalog=\"{cookedCatalog}\" --components-manifest=\"{compManifest}\" " +
            $"--stage-root=\"{rootDir}\" --project-root=\"{rootDir}\" " +
            $"--output-dir=\"{physShapesDir}\" --manifest-out=\"{physShapesManifest}\"");

        return new CookedP2Level(rootDir, cookedCatalog, sceneIndexPath, compManifest, physShapesDir, physShapesManifest);
    }

    private static void RunComponentsCliValidate(string componentsCliDll, string projectRoot, string sceneIndexPath, string manifestOut)
    {
        string schemaDll = typeof(BuiltInComponents).Assembly.Location;
        RunTool("dotnet",
            $"\"{componentsCliDll}\" validate --project-root \"{projectRoot}\" --scene-index \"{sceneIndexPath}\" " +
            $"--schema-assembly \"{schemaDll}\" --stage-root \"{projectRoot}\" --manifest-out \"{manifestOut}\"");
    }

    private static void WriteP2Sidecar(string projectRoot, float simplifyRatio)
    {
        string path = Path.Combine(projectRoot, "gameplay", "scenes", $"{P2SceneGuid.ToString().ToLowerInvariant()}.components.json");
        string simp = simplifyRatio.ToString("G", CultureInfo.InvariantCulture);
        WriteUtf8(path,
            "{\n" +
            "  \"schema\": \"atlantis.scene_components/1\",\n" +
            $"  \"scene\": \"{P2SceneGuid}\",\n" +
            "  \"entities\": [\n" +
            "    {\n" +
            $"      \"entity\": \"{RampEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.MeshCollider3D\", \"fields\": {\n" +
            $"          \"ColliderId\": 1, \"CollisionMask\": 4294967295, \"ConvexHullMaxError\": 0.05, \"Enabled\": 1, \"IsTrigger\": 0, \"LayerBits\": 1, \"LocalCenter\": [0, 0, 0], \"ShapeMode\": 0, \"SimplifyTargetRatio\": {simp}, \"SourceMeshAsset\": \"{RampMeshGuid}\", \"TagId\": 10\n" +
            "        }},\n" +
            "        {\"type\": \"Atlantis.Engine.PhysicsMaterial3D\", \"fields\": {\n" +
            "          \"AngularDamping\": 0.05, \"Friction\": 0.12, \"GravityFactor\": 1, \"LinearDamping\": 0.02, \"Restitution\": 0.05\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{TerrainEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.HeightFieldCollider3D\", \"fields\": {\n" +
            $"          \"BlockSize\": 2, \"ColliderId\": 2, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HeightMapAsset\": \"{HeightMapTexGuid}\", \"LayerBits\": 1, \"LocalCenter\": [0, 0, 0], \"SampleCount\": 16, \"Scale\": [12, 2, 12], \"TagId\": 20\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{ConvexPropEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.MeshCollider3D\", \"fields\": {\n" +
            $"          \"ColliderId\": 3, \"CollisionMask\": 4294967295, \"ConvexHullMaxError\": 0.05, \"Enabled\": 1, \"IsTrigger\": 0, \"LayerBits\": 2, \"LocalCenter\": [0, 0, 0], \"ShapeMode\": 1, \"SimplifyTargetRatio\": 1, \"SourceMeshAsset\": \"{PrismMeshGuid}\", \"TagId\": 30\n" +
            "        }},\n" +
            "        {\"type\": \"Atlantis.Engine.Rigidbody3D\", \"fields\": {\n" +
            "          \"AllowSleep\": 1, \"AngularDamping\": 0.05, \"Friction\": 0.1, \"GravityFactor\": 1, \"LinearDamping\": 0.01, \"Mass\": 2, \"MotionQuality\": 0, \"MotionType\": 1, \"Restitution\": 0.05, \"SyncTransformToWorld\": 1\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{CartRootEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.BoxCollider3D\", \"fields\": {\n" +
            "          \"ColliderId\": 4, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HalfExtents\": [0.6, 0.25, 0.4], \"IsTrigger\": 0, \"LayerBits\": 2, \"LocalCenter\": [0, 0, 0], \"TagId\": 40\n" +
            "        }},\n" +
            "        {\"type\": \"Atlantis.Engine.Rigidbody3D\", \"fields\": {\n" +
            "          \"AllowSleep\": 1, \"AngularDamping\": 0.08, \"Friction\": 0.5, \"GravityFactor\": 1, \"LinearDamping\": 0.05, \"Mass\": 4, \"MotionQuality\": 0, \"MotionType\": 1, \"Restitution\": 0, \"SyncTransformToWorld\": 1\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{CartBumperEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.BoxCollider3D\", \"fields\": {\n" +
            "          \"ColliderId\": 5, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HalfExtents\": [0.15, 0.15, 0.35], \"IsTrigger\": 0, \"LayerBits\": 2, \"LocalCenter\": [0, 0.1, 0], \"TagId\": 41\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{CartOrbEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.SphereCollider3D\", \"fields\": {\n" +
            "          \"ColliderId\": 6, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"IsTrigger\": 0, \"LayerBits\": 2, \"LocalCenter\": [0, 0, 0], \"Radius\": 0.2, \"TagId\": 42\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{OffsetBoxEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.BoxCollider3D\", \"fields\": {\n" +
            "          \"ColliderId\": 7, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HalfExtents\": [0.5, 0.5, 0.5], \"IsTrigger\": 0, \"LayerBits\": 1, \"LocalCenter\": [0, 0.5, 0], \"TagId\": 70\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{TriggerZoneEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.BoxCollider3D\", \"fields\": {\n" +
            $"          \"ColliderId\": 8, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HalfExtents\": [2.5, 2.0, 2.5], \"IsTrigger\": 1, \"LayerBits\": 4, \"LocalCenter\": [0, 0, 0], \"TagId\": {RampTriggerTagId}\n" +
            "        }}\n" +
            "      ]\n" +
            "    },\n" +
            "    {\n" +
            $"      \"entity\": \"{ChildDynamicEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.CapsuleCollider3D\", \"fields\": {\n" +
            "          \"ColliderId\": 9, \"CollisionMask\": 4294967295, \"Enabled\": 1, \"HalfHeight\": 0.3, \"IsTrigger\": 0, \"LayerBits\": 2, \"LocalCenter\": [0, 0, 0], \"Radius\": 0.25, \"TagId\": 90\n" +
            "        }},\n" +
            "        {\"type\": \"Atlantis.Engine.Rigidbody3D\", \"fields\": {\n" +
            "          \"AllowSleep\": 1, \"AngularDamping\": 0.05, \"Friction\": 0.4, \"GravityFactor\": 1, \"LinearDamping\": 0.05, \"Mass\": 1, \"MotionQuality\": 0, \"MotionType\": 1, \"Restitution\": 0, \"SyncTransformToWorld\": 1\n" +
            "        }}\n" +
            "      ]\n" +
            "    }\n" +
            "  ]\n" +
            "}\n");
    }

    private static void WriteBadSidecar(string projectRoot)
    {
        string path = Path.Combine(projectRoot, "gameplay", "scenes", $"{BadSceneGuid.ToString().ToLowerInvariant()}.components.json");
        WriteUtf8(path,
            "{\n" +
            "  \"schema\": \"atlantis.scene_components/1\",\n" +
            $"  \"scene\": \"{BadSceneGuid}\",\n" +
            "  \"entities\": [\n" +
            "    {\n" +
            $"      \"entity\": \"{BadEntity}\",\n" +
            "      \"components\": [\n" +
            "        {\"type\": \"Atlantis.Engine.MeshCollider3D\", \"fields\": {\n" +
            $"          \"ColliderId\": 1, \"CollisionMask\": 4294967295, \"ConvexHullMaxError\": 0.05, \"Enabled\": 1, \"IsTrigger\": 0, \"LayerBits\": 1, \"LocalCenter\": [0, 0, 0], \"ShapeMode\": 0, \"SimplifyTargetRatio\": 1, \"SourceMeshAsset\": \"{RampMeshGuid}\", \"TagId\": 1\n" +
            "        }},\n" +
            "        {\"type\": \"Atlantis.Engine.Rigidbody3D\", \"fields\": {\n" +
            "          \"AllowSleep\": 1, \"AngularDamping\": 0.05, \"Friction\": 0.5, \"GravityFactor\": 1, \"LinearDamping\": 0.05, \"Mass\": 1, \"MotionQuality\": 0, \"MotionType\": 1, \"Restitution\": 0, \"SyncTransformToWorld\": 1\n" +
            "        }}\n" +
            "      ]\n" +
            "    }\n" +
            "  ]\n" +
            "}\n");
    }

    private static string MakeP2LevelSceneTxt() =>
        "atlantis_scene_source_version: 7\n" +
        "node_count: 11\n" +
        "active_camera: 11\n" +
        $"node: node_id=1 guid={RampEntity} parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.5 1.0 1.2 mesh={RampMeshGuid}\n" +
        $"node: node_id=2 guid={TerrainEntity} parent=none position=0.0 -0.4 8.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=3 guid={ConvexPropEntity} parent=none position=-1.8 2.8 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={PrismMeshGuid}\n" +
        $"node: node_id=4 guid={CartRootEntity} parent=none position=0.0 2.5 8.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=5 guid={CartBumperEntity} parent=4 position=0.75 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=6 guid={CartOrbEntity} parent=4 position=-0.4 0.45 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=7 guid={OffsetBoxEntity} parent=none position=0.0 0.0 -6.0 rotation=0.0 0.0 0.0 scale=2.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=8 guid={TriggerZoneEntity} parent=none position=2.5 1.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=9 guid={ParentHolderEntity} parent=none position=0.0 2.0 -6.0 rotation=0.0 1.57079637 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=10 guid={ChildDynamicEntity} parent=9 position=0.0 1.5 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={BoxMeshGuid}\n" +
        $"node: node_id=11 guid={CameraEntity} parent=none position=0.0 6.0 16.0 rotation=-0.3 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";

    private static string MakeBadSceneTxt() =>
        "atlantis_scene_source_version: 7\n" +
        "node_count: 2\n" +
        "active_camera: 2\n" +
        $"node: node_id=1 guid={BadEntity} parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={RampMeshGuid}\n" +
        $"node: node_id=2 guid={CameraEntity} parent=none position=0.0 4.0 10.0 rotation=-0.2 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";

    private static string MakeSceneIndexJson() =>
        "{\n" +
        "  \"scenes\": [\n" +
        "    {\n" +
        $"      \"scene\": \"{P2SceneGuid}\",\n" +
        "      \"entities\": [\n" +
        $"        {{\"guid\": \"{RampEntity}\", \"position\": [0, 0, 0], \"rotation\": [0, 0, 0], \"scale\": [1.5, 1, 1.2]}},\n" +
        $"        {{\"guid\": \"{TerrainEntity}\", \"position\": [0, -0.4, 8], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{ConvexPropEntity}\", \"position\": [-1.8, 2.8, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{CartRootEntity}\", \"position\": [0, 2.5, 8], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{CartBumperEntity}\", \"parent\": \"{CartRootEntity}\", \"position\": [0.75, 0, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{CartOrbEntity}\", \"parent\": \"{CartRootEntity}\", \"position\": [-0.4, 0.45, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{OffsetBoxEntity}\", \"position\": [0, 0, -6], \"rotation\": [0, 0, 0], \"scale\": [2, 1, 1]}},\n" +
        $"        {{\"guid\": \"{TriggerZoneEntity}\", \"position\": [2.5, 1, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{ParentHolderEntity}\", \"position\": [0, 2, -6], \"rotation\": [0, 1.57079637, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{ChildDynamicEntity}\", \"parent\": \"{ParentHolderEntity}\", \"position\": [0, 1.5, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{CameraEntity}\", \"position\": [0, 6, 16], \"rotation\": [-0.3, 0, 0], \"scale\": [1, 1, 1]}}\n" +
        "      ]\n" +
        "    },\n" +
        "    {\n" +
        $"      \"scene\": \"{BadSceneGuid}\",\n" +
        "      \"entities\": [\n" +
        $"        {{\"guid\": \"{BadEntity}\", \"position\": [0, 0, 0], \"rotation\": [0, 0, 0], \"scale\": [1, 1, 1]}},\n" +
        $"        {{\"guid\": \"{CameraEntity}\", \"position\": [0, 4, 10], \"rotation\": [-0.2, 0, 0], \"scale\": [1, 1, 1]}}\n" +
        "      ]\n" +
        "    }\n" +
        "  ]\n" +
        "}\n";

    // Sloped ramp descending from x=-2 (y=2.0) to x=+2 (y=0.0) across z=[-1.5..+1.5].
    private static string MakeRampMeshTxt() =>
        "atlantis_static_mesh_source_version: 3\n" +
        "vertex_count: 6\n" +
        "index_count: 24\n" +
        "vertex: -2.0 0.0 -1.5 0.5 0.5 0.5 0.0 0.0 0.0 1.0 0.0\n" +
        "vertex: 2.0 0.0 -1.5 0.5 0.5 0.5 0.0 0.0 0.0 1.0 0.0\n" +
        "vertex: -2.0 2.0 -1.5 0.7 0.7 0.7 0.0 0.0 0.4472136 0.8944272 0.0\n" +
        "vertex: -2.0 0.0 1.5 0.5 0.5 0.5 0.0 0.0 0.0 1.0 0.0\n" +
        "vertex: 2.0 0.0 1.5 0.5 0.5 0.5 0.0 0.0 0.0 1.0 0.0\n" +
        "vertex: -2.0 2.0 1.5 0.7 0.7 0.7 0.0 0.0 0.4472136 0.8944272 0.0\n" +
        "index: 2 5 4\nindex: 4 1 2\n" +
        "index: 0 1 4\nindex: 4 3 0\n" +
        "index: 0 3 5\nindex: 5 2 0\n" +
        "index: 0 2 1\nindex: 3 4 5\n";

    // Convex octahedron/prism prop for dynamic ConvexHull test.
    private static string MakePrismMeshTxt() =>
        "atlantis_static_mesh_source_version: 3\n" +
        "vertex_count: 6\n" +
        "index_count: 24\n" +
        "vertex: 0.0 0.5 0.0 0.9 0.4 0.2 0.0 0.0 0.0 1.0 0.0\n" +
        "vertex: 0.45 0.0 0.0 0.9 0.4 0.2 0.0 0.0 1.0 0.0 0.0\n" +
        "vertex: 0.0 0.0 0.45 0.9 0.4 0.2 0.0 0.0 0.0 0.0 1.0\n" +
        "vertex: -0.45 0.0 0.0 0.9 0.4 0.2 0.0 0.0 -1.0 0.0 0.0\n" +
        "vertex: 0.0 0.0 -0.45 0.9 0.4 0.2 0.0 0.0 0.0 0.0 -1.0\n" +
        "vertex: 0.0 -0.5 0.0 0.9 0.4 0.2 0.0 0.0 0.0 -1.0 0.0\n" +
        "index: 0 2 1\nindex: 0 3 2\nindex: 0 4 3\nindex: 0 1 4\n" +
        "index: 5 1 2\nindex: 5 2 3\nindex: 5 3 4\nindex: 5 4 1\n";

    private static string MakeUnitBoxMeshTxt() =>
        "atlantis_static_mesh_source_version: 3\n" +
        "vertex_count: 8\n" +
        "index_count: 36\n" +
        "vertex: -0.5 -0.5 -0.5 0.6 0.6 0.6 0.0 0.0 -0.577350269 -0.577350269 -0.577350269\n" +
        "vertex: 0.5 -0.5 -0.5 0.6 0.6 0.6 0.0 0.0 0.577350269 -0.577350269 -0.577350269\n" +
        "vertex: 0.5 0.5 -0.5 0.6 0.6 0.6 0.0 0.0 0.577350269 0.577350269 -0.577350269\n" +
        "vertex: -0.5 0.5 -0.5 0.6 0.6 0.6 0.0 0.0 -0.577350269 0.577350269 -0.577350269\n" +
        "vertex: -0.5 -0.5 0.5 0.6 0.6 0.6 0.0 0.0 -0.577350269 -0.577350269 0.577350269\n" +
        "vertex: 0.5 -0.5 0.5 0.6 0.6 0.6 0.0 0.0 0.577350269 -0.577350269 0.577350269\n" +
        "vertex: 0.5 0.5 0.5 0.6 0.6 0.6 0.0 0.0 0.577350269 0.577350269 0.577350269\n" +
        "vertex: -0.5 0.5 0.5 0.6 0.6 0.6 0.0 0.0 -0.577350269 0.577350269 0.577350269\n" +
        "index: 0 1 2\nindex: 2 3 0\nindex: 5 4 7\nindex: 7 6 5\n" +
        "index: 4 0 3\nindex: 3 7 4\nindex: 1 5 6\nindex: 6 2 1\n" +
        "index: 4 5 1\nindex: 1 0 4\nindex: 3 2 6\nindex: 6 7 3\n";

    // Generates a valid 16x16 RGBA8 PNG heightmap (bowl-shaped terrain) using pure BCL ZLibStream + CRC32.
    private static void WriteGrayscalePng16x16(string path)
    {
        const int w = 16;
        const int h = 16;
        byte[] raw = new byte[h * (1 + w * 4)];
        for (int y = 0; y < h; ++y)
        {
            int rowStart = y * (1 + w * 4);
            raw[rowStart] = 0; // filter None
            float fy = (y - 7.5f) / 7.5f;
            for (int x = 0; x < w; ++x)
            {
                float fx = (x - 7.5f) / 7.5f;
                float r2 = MathF.Min(1.0f, (fx * fx + fy * fy) * 0.5f);
                byte val = (byte)Math.Clamp((int)MathF.Round((0.25f + 0.5f * r2) * 255.0f), 0, 255);
                int px = rowStart + 1 + x * 4;
                raw[px] = val;
                raw[px + 1] = val;
                raw[px + 2] = val;
                raw[px + 3] = 255;
            }
        }

        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            idat = ms.ToArray();
        }

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA

        using var outMs = new MemoryStream();
        outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(outMs, "IHDR", ihdr);
        WritePngChunk(outMs, "IDAT", idat);
        WritePngChunk(outMs, "IEND", Array.Empty<byte>());
        File.WriteAllBytes(path, outMs.ToArray());
    }

    private static void WritePngChunk(MemoryStream s, string type, byte[] data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        uint crc = Crc32(typeBytes, data);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        s.Write(crcBuf);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFFu;
        static uint Step(uint cur, byte[] buf)
        {
            for (int i = 0; i < buf.Length; ++i)
            {
                cur ^= buf[i];
                for (int k = 0; k < 8; ++k) cur = (cur & 1u) != 0u ? (cur >> 1) ^ 0xEDB88320u : (cur >> 1);
            }
            return cur;
        }
        return Step(Step(c, a), b) ^ 0xFFFFFFFFu;
    }

    private static void CompareSnapshots(string labelA, List<P2TickSnapshot> a, string labelB, List<P2TickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"{labelA} vs {labelB}: snapshot count mismatch ({a.Count} vs {b.Count})");
        for (int i = 0; i < a.Count; ++i)
        {
            P2TickSnapshot sa = a[i];
            P2TickSnapshot sb = b[i];
            Assert(sa.Tick == sb.Tick && sa.Bodies.Length == sb.Bodies.Length, $"{labelA} vs {labelB} tick {i}: header mismatch");
            Assert(sa.DebugLines == sb.DebugLines, $"{labelA} vs {labelB} tick {sa.Tick}: debug line count mismatch ({sa.DebugLines} vs {sb.DebugLines})");
            for (int bi = 0; bi < sa.Bodies.Length; ++bi)
            {
                Physics3DBodyState ba = sa.Bodies[bi];
                Physics3DBodyState bb = sb.Bodies[bi];
                Assert(ba.Position == bb.Position && ba.Rotation == bb.Rotation &&
                       ba.LinearVelocity == bb.LinearVelocity && ba.AngularVelocity == bb.AngularVelocity &&
                       ba.Flags == bb.Flags,
                    $"{labelA} vs {labelB} tick {sa.Tick} body[{bi}] mismatch: ({ba.Position},{ba.Rotation}) vs ({bb.Position},{bb.Rotation})");
            }
            Assert(sa.ChildDynamicLocalTransform == sb.ChildDynamicLocalTransform,
                $"{labelA} vs {labelB} tick {sa.Tick}: child parent-local write-back mismatch");
            Assert(sa.Contacts.Length == sb.Contacts.Length && sa.Triggers.Length == sb.Triggers.Length,
                $"{labelA} vs {labelB} tick {sa.Tick}: event count mismatch");
        }
    }

    private static string RunTool(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{exe}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Tool '{exe} {args}' exited with {proc.ExitCode}:\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        return stdout;
    }

    private static void WriteUtf8(string path, string text) =>
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    private static string RequireOpt(Dictionary<string, string> opts, string key)
    {
        if (!opts.TryGetValue(key, out string? v) || string.IsNullOrWhiteSpace(v))
            throw new ArgumentException($"Missing required option '{key}'.");
        return v;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("Physics3DP2Tests assertion failed: " + msg);
    }
}
