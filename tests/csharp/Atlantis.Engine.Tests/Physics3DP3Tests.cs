using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay;
using RuinsAdventurePhysics3D.GameLogic;

namespace Atlantis.Engine.Tests;

// Spec 0354 P3 T8c: CharacterController3D atlantis.scene_components/1 + Atlantis.ComponentsCli + SyncFromScene
// (PHYS301/PHYS302), CharacterAnimationBridge wall-stop feedback, 0 B/tick steady-state allocation, and
// RuinsAdventurePhysics3D 3x zero-GPU ReplayRunner vs Live Vulkan (ATLANTIS_VVL_FATAL=1, VVL=0) 0-divergence parity.
internal static class Physics3DP3Tests
{
    internal static void TestCharacterAndSync(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");

        // 1. Verify C ABI v1.39 + all 11 BuiltInComponents (including CharacterController3D 72 B).
        Physics3DMath.VerifyNativeLayoutParity();
        Assert(BuiltInComponents.Layouts.Count >= 11,
            $"expected >= 11 BuiltInComponents, got {BuiltInComponents.Layouts.Count}");
        Assert(BuiltInComponents.CharacterController3DLayout.SizeBytes == 72 &&
               BuiltInComponents.CharacterController3DLayout.AlignmentBytes == 4,
            "CharacterController3D C11 layout must be 72 B align 4");

        // 2. Verify PHYS301 (CharacterController3D + Rigidbody3D), PHYS302 (invalid dims / non-unit scale),
        //    and CharacterAnimationBridge wall-stop Idle clamping without moonwalking.
        VerifyCharacterDiagnosticsAndWallStop();

        // 3. Cook standalone RuinsAdventurePhysics3D sample & validate sidecar through Atlantis.ComponentsCli.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p3_ruins_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedRuinsP3 cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
            InputReplay replay = InputReplay.Load(Path.Combine(sampleDir, "replays", "ruins_p3_clear_and_respawn.atlantis-replay.jsonl"));
            InputActionMap actions = RuinsAdventurePhysics3DModule.CreateDefaultInputActions();

            // 4. Run 3x zero-GPU ReplayRunner and verify 0 divergences + all gameplay invariants.
            var runs = new RuinsAdventurePhysics3DModule[3];
            for (int r = 0; r < 3; ++r)
            {
                runs[r] = new RuinsAdventurePhysics3DModule(recordSnapshots: true);
                var world = new HeadlessWorldView();
                ulong ticks = ReplayRunner.RunHeadless(
                    runs[r],
                    world,
                    replay,
                    actions: actions,
                    scenes: new HeadlessSceneManager(RuinsAdventurePhysics3DModule.SceneGuid),
                    componentsManifest: manifest,
                    componentsRootDirectory: cooked.ProjectRoot,
                    componentBinders: binders);
                Assert(ticks == replay.TickCount, $"run {r}: expected {replay.TickCount} ticks, got {ticks}");
                VerifyRuinsAssertions(runs[r], $"zero-GPU run {r}");
            }

            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#1", runs[1].RecordedSnapshots!);
            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#2", runs[2].RecordedSnapshots!);

            // 5. Verify 0 B/tick steady-state managed allocation across 120 active ticks after 60-tick warmup.
            var zeroAllocMod = new RuinsAdventurePhysics3DModule(recordSnapshots: false, enableDebugDraw: false, measureZeroAlloc: true);
            ulong zTicks = ReplayRunner.RunHeadless(
                zeroAllocMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(RuinsAdventurePhysics3DModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            Assert(zTicks == replay.TickCount, "zero-alloc run tick count mismatch");
            Assert(zeroAllocMod.SteadyAllocBytes == 0,
                $"expected 0 B/tick steady-state managed allocation for P3 CharacterVirtual loop, got {zeroAllocMod.SteadyAllocBytes} B");

            Console.WriteLine(
                $"[physics3d-p3] T8c layout/PHYS301-PHYS302/wall-stop + RuinsAdventurePhysics3D 3x{replay.TickCount}-tick headless parity passed " +
                $"(0 divergences, crystals={runs[0].CrystalsCollected}/3, respawns={runs[0].RespawnCount}, crateX={runs[0].CrateMaxX:F2}, " +
                $"rayHits={runs[0].HeroRaycastHits}, steadyAlloc={zeroAllocMod.SteadyAllocBytes} B).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static void TestRuinsLive(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");
        string shaderManifest = RequireOpt(opts, "--shader-manifest");
        string envPath = RequireOpt(opts, "--env");
        string envMeta = RequireOpt(opts, "--env-meta");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p3_ruins_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedRuinsP3 cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            string replayPath = Path.Combine(sampleDir, "replays", "ruins_p3_clear_and_respawn.atlantis-replay.jsonl");
            InputReplay replay = InputReplay.Load(replayPath);
            InputActionMap actions = RuinsAdventurePhysics3DModule.CreateDefaultInputActions();
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();

            // 1. Live Vulkan run (ATLANTIS_VVL_FATAL=1, RenderGraph debug capsule lines enabled).
            var liveMod = new RuinsAdventurePhysics3DModule(recordSnapshots: true, enableDebugDraw: true);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "RuinsAdventurePhysics3DLive",
                CatalogPath = cooked.CatalogPath,
                SceneGuid = RuinsAdventurePhysics3DModule.SceneGuid,
                ShaderManifestPath = shaderManifest,
                DefaultEnvironmentPath = envPath,
                DefaultEnvironmentMetaPath = envMeta,
                ComponentsManifestPath = cooked.ComponentsManifestPath,
                ComponentBinders = binders,
                InputActions = actions,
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
            Assert(rc == GameHost.ExitOk, $"Live Vulkan RuinsAdventurePhysics3D failed rc={rc}: {liveErr}");
            VerifyRuinsAssertions(liveMod, "Live Vulkan");

            // 2. Zero-GPU ReplayRunner run over identical cooked manifest & replay.
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            var headlessMod = new RuinsAdventurePhysics3DModule(recordSnapshots: true, enableDebugDraw: true);
            ReplayRunner.RunHeadless(
                headlessMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(RuinsAdventurePhysics3DModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            VerifyRuinsAssertions(headlessMod, "zero-GPU ReplayRunner");

            // 3. Exact 0-divergence parity across every single tick.
            CompareSnapshots("Live Vulkan", liveMod.RecordedSnapshots!, "zero-GPU ReplayRunner", headlessMod.RecordedSnapshots!);
            Console.WriteLine(
                $"[physics3d-p3] T8c RuinsAdventurePhysics3D Live Vulkan (VVL=0, debug capsule lines) vs zero-GPU {replay.TickCount}-tick parity passed " +
                $"(0 divergences, crystals={liveMod.CrystalsCollected}/3, respawns={liveMod.RespawnCount}, cleared={liveMod.StageCleared}).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyCharacterDiagnosticsAndWallStop()
    {
        var probe = new CharacterDiagnosticsProbeModule();
        var replay = new InputReplay(RuinsAdventurePhysics3DModule.SceneGuid, 1.0f / 60.0f, 90, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(probe, new HeadlessWorldView(), replay);
        Assert(probe.SawPhys301, "expected PHYS301 when entity combines CharacterController3D and Rigidbody3D");
        Assert(probe.SawPhys302Dims, "expected PHYS302 when CharacterController3D has invalid Height < 2*(Radius+0.01)");
        Assert(probe.SawPhys302Scale, "expected PHYS302 when CharacterController3D has non-unit scale");
        Assert(probe.SawWallStopIdle, "expected CharacterAnimationBridge to clamp PlanarSpeed -> Idle against solid wall");
    }

    private static void VerifyRuinsAssertions(RuinsAdventurePhysics3DModule mod, string label)
    {
        Assert(mod.ClimbedRamp, $"{label}: hero must climb walkable 30-degree ramp");
        Assert(mod.ClimbedStairs, $"{label}: hero must climb 0.25m stairs onto upper deck");
        Assert(mod.SawSteppedUp, $"{label}: hero must report SteppedUp flag on stairs");
        Assert(mod.CrateMaxX > 5.8f, $"{label}: hero must push dynamic crate forward (crateMaxX={mod.CrateMaxX:F3})");
        Assert(mod.CheckpointActivated, $"{label}: hero must activate checkpoint trigger");
        string trace = "";
        if (mod.RespawnCount != 1 && mod.RecordedSnapshots is { Count: > 0 } snaps)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < snaps.Count; i += 40)
            {
                var s = snaps[i];
                sb.Append($" [t={s.Tick}:x={s.HeroPosition.X:F2},y={s.HeroPosition.Y:F2},px={s.PlatformPosition.X:F2},r={s.RespawnCount},c={s.CrystalsCollected}]");
            }
            trace = sb.ToString();
        }
        Assert(mod.RespawnCount == 1,
            $"{label}: expected exactly 1 hazard pit respawn, got {mod.RespawnCount} " +
            $"(finalPos={mod.RecordedSnapshots?[^1].HeroPosition}, crystals={mod.CrystalsCollected}, rodePlat={mod.RodeMovingPlatform}, cleared={mod.StageCleared}, wallIdle={mod.SawWallStopIdle}){trace}");
        Assert(mod.RodeMovingPlatform, $"{label}: hero must ride kinematic moving platform with ground velocity inheritance");
        Assert(mod.CrystalsCollected == 3, $"{label}: expected 3/3 collect-once crystals, got {mod.CrystalsCollected}");
        Assert(mod.StageCleared, $"{label}: hero must clear exit portal after collecting all 3 crystals");
        Assert(mod.HeroRaycastHits > 5, $"{label}: expected >5 raycast hits against hero inner rigid-body proxy, got {mod.HeroRaycastHits}");
        Assert(mod.SawRootMotionTick, $"{label}: replay must exercise Root Motion input");
        Assert(mod.SawWallStopIdle, $"{label}: CharacterAnimationBridge must clamp wall-blocked Root Motion to Idle");
        Assert(mod.TriggerEnterCount >= 6, $"{label}: expected >=6 deduplicated trigger enters, got {mod.TriggerEnterCount}");
    }

    private static void CompareSnapshots(
        string labelA, IReadOnlyList<RuinsP3TickSnapshot> a,
        string labelB, IReadOnlyList<RuinsP3TickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"snapshot count mismatch ({labelA}={a.Count}, {labelB}={b.Count})");
        for (int i = 0; i < a.Count; ++i)
        {
            RuinsP3TickSnapshot sa = a[i];
            RuinsP3TickSnapshot sb = b[i];
            if (sa.Tick != sb.Tick ||
                sa.HeroPosition != sb.HeroPosition ||
                sa.HeroVelocity != sb.HeroVelocity ||
                sa.ActualDisplacement != sb.ActualDisplacement ||
                sa.GroundState != sb.GroundState ||
                sa.Flags != sb.Flags ||
                sa.CratePosition != sb.CratePosition ||
                sa.PlatformPosition != sb.PlatformPosition ||
                sa.CrystalsCollected != sb.CrystalsCollected ||
                sa.CheckpointActivated != sb.CheckpointActivated ||
                sa.RespawnCount != sb.RespawnCount ||
                sa.StageCleared != sb.StageCleared ||
                sa.AnimStateIndex != sb.AnimStateIndex)
            {
                throw new InvalidOperationException(
                    $"P3 parity divergence at tick {sa.Tick} between {labelA} and {labelB}: " +
                    $"pos {sa.HeroPosition} vs {sb.HeroPosition}, ground {sa.GroundState} vs {sb.GroundState}, " +
                    $"crystals {sa.CrystalsCollected} vs {sb.CrystalsCollected}, respawns {sa.RespawnCount} vs {sb.RespawnCount}.");
            }
        }
    }

    private sealed record CookedRuinsP3(string ProjectRoot, string CatalogPath, string ComponentsManifestPath);

    private static CookedRuinsP3 CookSampleToTemp(
        string sampleDir, string tmpDir, string cookerExe, string componentsCliDll)
    {
        string projRoot = Path.Combine(tmpDir, "RuinsAdventurePhysics3D");
        CopyDir(Path.Combine(sampleDir, "assets"), Path.Combine(projRoot, "assets"));
        CopyDir(Path.Combine(sampleDir, "gameplay"), Path.Combine(projRoot, "gameplay"));
        File.Copy(Path.Combine(sampleDir, "atlantis.project.json"), Path.Combine(projRoot, "atlantis.project.json"), true);

        string assetsDir = Path.Combine(projRoot, "assets");
        string cookedDir = Path.Combine(projRoot, "cooked");
        Directory.CreateDirectory(cookedDir);
        string srcCatalog = Path.Combine(assetsDir, "asset_catalog.txt");
        string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");

        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "unit_box.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "hero_body.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "crystal.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");
        RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsDir, "scenes", "ruins_p3_level.scene.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");

        string declPath = Path.Combine(cookedDir, "declarations.txt");
        string fragPath = Path.Combine(cookedDir, "fragments.txt");
        File.WriteAllText(declPath,
            "mesh\tassets\tmeshes/unit_box.mesh.txt\n" +
            "mesh\tassets\tmeshes/hero_body.mesh.txt\n" +
            "mesh\tassets\tmeshes/crystal.mesh.txt\n" +
            "scene\tassets\tscenes/ruins_p3_level.scene.txt\n",
            new UTF8Encoding(false));
        string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
        Array.Sort(frags, StringComparer.Ordinal);
        File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
        RunTool(cookerExe,
            $"--kind=assemble-catalog --catalog-source=\"{srcCatalog}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

        // Build scene_entity_index.json from the committed scene source and validate sidecar via Atlantis.ComponentsCli.
        string sceneIndexPath = Path.Combine(cookedDir, "scene_entity_index.json");
        WriteSceneEntityIndexFromSource(
            Path.Combine(assetsDir, "scenes", "ruins_p3_level.scene.txt"),
            RuinsAdventurePhysics3DModule.SceneGuid,
            sceneIndexPath);

        string manifestOut = Path.Combine(cookedDir, "scene_components_manifest.json");
        string schemaDll = typeof(BuiltInComponents).Assembly.Location;
        RunTool("dotnet",
            $"\"{componentsCliDll}\" validate --project-root \"{projRoot}\" --scene-index \"{sceneIndexPath}\" " +
            $"--schema-assembly \"{schemaDll}\" --stage-root \"{projRoot}\" --manifest-out \"{manifestOut}\"");
        return new CookedRuinsP3(projRoot, cookedCatalog, manifestOut);
    }

    private static void WriteSceneEntityIndexFromSource(string scenePath, AssetGuid sceneGuid, string outPath)
    {
        var sb = new StringBuilder();
        sb.Append("{\"scenes\":[{\"scene\":\"");
        sb.Append(sceneGuid.ToString().ToLowerInvariant());
        sb.Append("\",\"entities\":[");
        bool first = true;
        foreach (string raw in File.ReadLines(scenePath))
        {
            string line = raw.Trim();
            if (!line.StartsWith("node:", StringComparison.Ordinal)) continue;
            string[] toks = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? guid = null;
            float px = 0, py = 0, pz = 0, rx = 0, ry = 0, rz = 0, sx = 1, sy = 1, sz = 1;
            for (int i = 0; i < toks.Length; ++i)
            {
                if (toks[i].StartsWith("guid=", StringComparison.Ordinal)) guid = toks[i][5..];
                else if (toks[i].StartsWith("position=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    px = float.Parse(toks[i][9..], CultureInfo.InvariantCulture);
                    py = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    pz = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                }
                else if (toks[i].StartsWith("rotation=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    rx = float.Parse(toks[i][9..], CultureInfo.InvariantCulture);
                    ry = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    rz = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                }
                else if (toks[i].StartsWith("scale=", StringComparison.Ordinal) && i + 2 < toks.Length)
                {
                    sx = float.Parse(toks[i][6..], CultureInfo.InvariantCulture);
                    sy = float.Parse(toks[i + 1], CultureInfo.InvariantCulture);
                    sz = float.Parse(toks[i + 2], CultureInfo.InvariantCulture);
                }
            }
            if (guid is null) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(string.Format(CultureInfo.InvariantCulture,
                "{{\"guid\":\"{0}\",\"position\":[{1:R},{2:R},{3:R}],\"rotation\":[{4:R},{5:R},{6:R}],\"scale\":[{7:R},{8:R},{9:R}]}}",
                guid, px, py, pz, rx, ry, rz, sx, sy, sz));
        }
        sb.Append("]}]}");
        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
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
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exe}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Tool '{exe} {args}' failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
        return stdout;
    }

    private static string RequireOpt(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException($"Missing required test option '{key}'.");

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException($"[Physics3DP3Tests] Assertion failed: {message}");
    }

    private sealed class CharacterDiagnosticsProbeModule : IGameModule, IPhysics3DModule, IPhysics3DPostStep
    {
        private static readonly EntityGuid EChar = EntityGuid.Parse("35410000-0000-4000-8000-000000000001");
        private static readonly EntityGuid EFloor = EntityGuid.Parse("35410000-0000-4000-8000-000000000002");
        private static readonly EntityGuid EWall = EntityGuid.Parse("35410000-0000-4000-8000-000000000003");

        private Physics3DCharacterHandle _hero;
        private AnimatorHost? _animator;
        private CharacterLocomotionParamIds _params;
        private int _idleId;
        private int _ticks;

        public bool SawPhys301 { get; private set; }
        public bool SawPhys302Dims { get; private set; }
        public bool SawPhys302Scale { get; private set; }
        public bool SawWallStopIdle { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 32u };

        public void OnStart(IGameContext context)
        {
            // 1. PHYS301: CharacterController3D + Rigidbody3D on same entity.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EChar, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(EChar, CharacterController3D.Create());
                cs.Set(EChar, Rigidbody3D.CreateDynamic());
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys301 = !r.IsOk && r.Diagnostics.Count > 0 &&
                             r.Diagnostics[0].Code == Physics3DTransformMath.CodeCharacterWithRigidbody;
            }
            // 2. PHYS302: invalid dimensions (Height < 2*(Radius+0.01)).
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EChar, TransformData.Identity);
                var cs = new ComponentStore();
                CharacterController3D bad = CharacterController3D.Create(radius: 0.5f, height: 0.8f);
                cs.Set(EChar, in bad);
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys302Dims = !r.IsOk && r.Diagnostics.Count > 0 &&
                                 r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidCharacterController;
            }
            // 3. PHYS302: non-unit scale on CharacterController3D entity.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EChar, new TransformData(Vector3.Zero, Vector3.Zero, new Vector3(2.0f, 1.0f, 1.0f)));
                var cs = new ComponentStore();
                cs.Set(EChar, CharacterController3D.Create());
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys302Scale = !r.IsOk && r.Diagnostics.Count > 0 &&
                                  r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidCharacterController;
            }

            // 4. Valid wall-stop scene driving CharacterAnimationBridge -> AnimatorHost.
            context.World.SetTransform(EFloor, new TransformData(new Vector3(0.0f, -0.5f, 0.0f), Vector3.Zero, new Vector3(20.0f, 1.0f, 20.0f)));
            context.World.SetTransform(EWall, new TransformData(new Vector3(1.0f, 1.5f, 0.0f), Vector3.Zero, new Vector3(0.5f, 3.0f, 6.0f)));
            context.World.SetTransform(EChar, new TransformData(new Vector3(0.0f, 0.05f, 0.0f), Vector3.Zero, Vector3.One));
            var validStore = new ComponentStore();
            validStore.Set(EFloor, BoxCollider3D.Create(new Vector3(0.5f)));
            validStore.Set(EWall, BoxCollider3D.Create(new Vector3(0.5f)));
            validStore.Set(EChar, CharacterController3D.Create());
            Physics3DSceneSyncResult ok = context.Physics3D.SyncFromScene(context.World, validStore);
            Assert(ok.IsOk && ok.CreatedCharacters == 1, "valid character sync must succeed");
            _hero = ok.EntityCharacters[EChar];

            var gb = new AnimationGraphBuilder();
            AnimationParamId pSpeed = gb.AddFloat("PlanarSpeed", 0.0f);
            AnimationParamId pGrounded = gb.AddBool("IsGrounded", true);
            AnimationParamId pHitWall = gb.AddBool("HitWall", false);
            AnimationStateId sIdle = gb.AddState("Idle", "idle", true, 1.0f, default, true);
            AnimationStateId sRun = gb.AddState("Run", "run", true);
            gb.AddTransition(sIdle, sRun, 0.0f, false, 1.0f, 0, false, AnimationCondition.Greater(pSpeed, 0.35f));
            gb.AddTransition(sRun, sIdle, 0.0f, false, 1.0f, 0, false, AnimationCondition.LessOrEqual(pSpeed, 0.35f));
            _idleId = sIdle.Index;
            _params = new CharacterLocomotionParamIds(pSpeed, null, pGrounded, pHitWall, null);
            _animator = new AnimatorHost();
            _animator.Attach(EChar, gb.Build());
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            var rm = new CharacterRootMotionDelta(new Vector3(5.0f * fixedDeltaTime, 0.0f, 0.0f));
            Character3DMoveInput inp = Character3DMoveInput.Create(Vector3.Zero, rootMotion: rm);
            context.Physics3D.SetCharacterInput(_hero, in inp);
        }

        public void OnPostPhysics(IGameContext context, float fixedDeltaTime)
        {
            _ticks++;
            if (!context.Physics3D.TryGetCharacterState(_hero, out Physics3DCharacterState st)) return;
            CharacterLocomotionFeedback fb = CharacterAnimationBridge.ComputeLocomotionFeedback(in st, fixedDeltaTime);
            CharacterAnimationBridge.ApplyLocomotionFeedback(_animator!, EChar, in fb, in _params);
            _animator!.Step(context, fixedDeltaTime);
            if (_ticks > 40 && st.HitWall && fb.PlanarSpeed < 0.25f &&
                _animator.TryGetState(EChar, out AnimatorSnapshot snap) && snap.StateIndex == _idleId)
            {
                SawWallStopIdle = true;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }
}
