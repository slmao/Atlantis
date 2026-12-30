using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay;
using PhysicsJointsPlayground.GameLogic;

namespace Atlantis.Engine.Tests;

// Spec 0356 P4-A T10c: FixedJoint3D/HingeJoint3D/DistanceJoint3D atlantis.scene_components/1 (14 built-ins) +
// Atlantis.ComponentsCli + two-pass SyncFromScene (PHYS401/PHYS402 + rollback), PhysicsJointBrokenEvent on
// IEventBus, auto-detachment, 0 B/tick steady-state allocation, and PhysicsJointsPlayground 3x zero-GPU
// ReplayRunner vs Live Vulkan (ATLANTIS_VVL_FATAL=1, VVL=0, DebugDrawFlags.Joints) 0-divergence parity.
internal static class Physics3DP4ATests
{
    internal static void TestJointsAndSync(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");

        // 1. Verify C ABI v1.42 + all 14 BuiltInComponents (incl. FixedJoint3D 56 B, HingeJoint3D 112 B, DistanceJoint3D 68 B).
        Physics3DMath.VerifyNativeLayoutParity();
        Assert(BuiltInComponents.Layouts.Count == 14,
            $"expected 14 BuiltInComponents, got {BuiltInComponents.Layouts.Count}");
        Assert(BuiltInComponents.FixedJoint3DLayout.SizeBytes == 56 &&
               BuiltInComponents.FixedJoint3DLayout.AlignmentBytes == 4,
            "FixedJoint3D C11 layout must be 56 B align 4");
        Assert(BuiltInComponents.HingeJoint3DLayout.SizeBytes == 112 &&
               BuiltInComponents.HingeJoint3DLayout.AlignmentBytes == 4,
            "HingeJoint3D C11 layout must be 112 B align 4");
        Assert(BuiltInComponents.DistanceJoint3DLayout.SizeBytes == 68 &&
               BuiltInComponents.DistanceJoint3DLayout.AlignmentBytes == 4,
            "DistanceJoint3D C11 layout must be 68 B align 4");

        // 2. Verify PHYS401/PHYS402, transactional rollback, auto-detachment on body destroy & DebugDrawFlags.Joints.
        VerifyJointDiagnosticsAndAutoDetach();

        // 3. Cook standalone PhysicsJointsPlayground sample & validate sidecar through Atlantis.ComponentsCli.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p4a_joints_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedJointsP4A cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
            InputReplay replay = InputReplay.Load(Path.Combine(sampleDir, "replays", "joints_p4a_door_and_bridge.atlantis-replay.jsonl"));
            InputActionMap actions = PhysicsJointsPlaygroundModule.CreateDefaultInputActions();

            // 4. Run 3x zero-GPU ReplayRunner and verify 0 divergences + all 4 joint mechanics.
            var runs = new PhysicsJointsPlaygroundModule[3];
            for (int r = 0; r < 3; ++r)
            {
                runs[r] = new PhysicsJointsPlaygroundModule(recordSnapshots: true);
                ulong ticks = ReplayRunner.RunHeadless(
                    runs[r],
                    new HeadlessWorldView(),
                    replay,
                    actions: actions,
                    scenes: new HeadlessSceneManager(PhysicsJointsPlaygroundModule.SceneGuid),
                    componentsManifest: manifest,
                    componentsRootDirectory: cooked.ProjectRoot,
                    componentBinders: binders);
                Assert(ticks == replay.TickCount, $"run {r}: expected {replay.TickCount} ticks, got {ticks}");
                VerifyPlaygroundAssertions(runs[r], $"zero-GPU run {r}");
            }

            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#1", runs[1].RecordedSnapshots!);
            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#2", runs[2].RecordedSnapshots!);

            // 5. Verify 0 B/tick steady-state managed allocation across 180 active ticks (ticks 60..240).
            var zeroAllocMod = new PhysicsJointsPlaygroundModule(recordSnapshots: false, enableDebugDraw: false, measureZeroAlloc: true);
            ulong zTicks = ReplayRunner.RunHeadless(
                zeroAllocMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(PhysicsJointsPlaygroundModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            Assert(zTicks == replay.TickCount, "zero-alloc run tick count mismatch");
            Assert(zeroAllocMod.SteadyAllocBytes == 0,
                $"expected 0 B/tick steady-state managed allocation for P4-A joints/events loop, got {zeroAllocMod.SteadyAllocBytes} B");

            Console.WriteLine(
                $"[physics3d-p4a] T10c layout/PHYS401-PHYS402/rollback/auto-detach + PhysicsJointsPlayground 3x{replay.TickCount}-tick headless parity passed " +
                $"(0 divergences, maxDoorAngle={runs[0].MaxAbsDoorAngle:F2} rad, finalDoor={runs[0].FinalDoorAngle:F2} rad, " +
                $"brokenEvents={runs[0].BrokenEventCount}, crateMinY={runs[0].CrateMinY:F2}, gateMaxX={runs[0].GateMaxX:F2}, steadyAlloc={zeroAllocMod.SteadyAllocBytes} B).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static void TestPlaygroundLive(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");
        string shaderManifest = RequireOpt(opts, "--shader-manifest");
        string envPath = RequireOpt(opts, "--env");
        string envMeta = RequireOpt(opts, "--env-meta");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p4a_joints_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedJointsP4A cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            string replayPath = Path.Combine(sampleDir, "replays", "joints_p4a_door_and_bridge.atlantis-replay.jsonl");
            InputReplay replay = InputReplay.Load(replayPath);
            InputActionMap actions = PhysicsJointsPlaygroundModule.CreateDefaultInputActions();
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();

            // 1. Live Vulkan run (ATLANTIS_VVL_FATAL=1, RenderGraph DebugDrawFlags.Joints enabled).
            var liveMod = new PhysicsJointsPlaygroundModule(recordSnapshots: true, enableDebugDraw: true);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "PhysicsJointsPlaygroundLive",
                CatalogPath = cooked.CatalogPath,
                SceneGuid = PhysicsJointsPlaygroundModule.SceneGuid,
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
            Assert(rc == GameHost.ExitOk, $"Live Vulkan PhysicsJointsPlayground failed rc={rc}: {liveErr}");
            VerifyPlaygroundAssertions(liveMod, "Live Vulkan");

            // 2. Zero-GPU ReplayRunner run over identical cooked manifest & replay.
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            var headlessMod = new PhysicsJointsPlaygroundModule(recordSnapshots: true, enableDebugDraw: true);
            ReplayRunner.RunHeadless(
                headlessMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(PhysicsJointsPlaygroundModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            VerifyPlaygroundAssertions(headlessMod, "zero-GPU ReplayRunner");

            // 3. Exact 0-divergence parity across every single tick.
            CompareSnapshots("Live Vulkan", liveMod.RecordedSnapshots!, "zero-GPU ReplayRunner", headlessMod.RecordedSnapshots!);
            Console.WriteLine(
                $"[physics3d-p4a] T10c PhysicsJointsPlayground Live Vulkan (VVL=0, DebugDrawFlags.Joints) vs zero-GPU {replay.TickCount}-tick parity passed " +
                $"(0 divergences, maxDoorAngle={liveMod.MaxAbsDoorAngle:F2} rad, brokenEvents={liveMod.BrokenEventCount}, gateMaxX={liveMod.GateMaxX:F2}).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyJointDiagnosticsAndAutoDetach()
    {
        var probe = new JointDiagnosticsProbeModule();
        var replay = new InputReplay(PhysicsJointsPlaygroundModule.SceneGuid, 1.0f / 60.0f, 10, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(probe, new HeadlessWorldView(), replay);
        Assert(probe.SawPhys401MissingOwner, "expected PHYS401 when joint owner has no physics body");
        Assert(probe.SawPhys401StaticPair, "expected PHYS401 when joint connects static body to world");
        Assert(probe.SawPhys401SelfLink, "expected PHYS401 when joint connects entity to itself");
        Assert(probe.SawPhys402ZeroAxis, "expected PHYS402 when HingeJoint3D has zero LocalAxis");
        Assert(probe.SawPhys402BadRange, "expected PHYS402 when DistanceJoint3D has MinDistance > MaxDistance");
        Assert(probe.RollbackPreservedPreviousJoint, "failed SyncFromScene must preserve previously synced joint transactionally");
        Assert(probe.AutoDetachedOnBodyDestroy, "destroying connected body must cleanly auto-detach managed joint");
        Assert(probe.SawJointDebugLines, "DebugDrawFlags.Joints must emit joint wireframe segments");
    }

    private static void VerifyPlaygroundAssertions(PhysicsJointsPlaygroundModule mod, string label)
    {
        Assert(mod.MaxAbsDoorAngle > 0.30f,
            $"{label}: hero must push HingedDoor open (maxAbsDoorAngle={mod.MaxAbsDoorAngle:F3} rad)");
        Assert(mod.SawDoorCloseMotor && MathF.Abs(mod.FinalDoorAngle) < 0.25f,
            $"{label}: HingeJoint3D position motor must close door back near 0 (finalDoorAngle={mod.FinalDoorAngle:F3} rad, maxAbs={mod.MaxAbsDoorAngle:F3}, " +
            $"t110={mod.RecordedSnapshots?[109].DoorAngle:F3}, t179={mod.RecordedSnapshots?[178].DoorAngle:F3}, t240={mod.RecordedSnapshots?[239].DoorAngle:F3}, " +
            $"hero179={mod.RecordedSnapshots?[178].HeroPosition}, hero300={mod.RecordedSnapshots?[^1].HeroPosition})");
        Assert(mod.CratePreBreakMinY > 2.75f,
            $"{label}: BreakableCrate must hang intact before latch break (preBreakMinY={mod.CratePreBreakMinY:F3})");
        Assert(mod.BrokenEventCount == 1 && mod.LastBrokenTagId == PhysicsJointsPlaygroundModule.TagBreakableLatch,
            $"{label}: expected 1 PhysicsJointBrokenEvent with tag {PhysicsJointsPlaygroundModule.TagBreakableLatch}, got count={mod.BrokenEventCount}, tag={mod.LastBrokenTagId}");
        Assert(mod.CrateMinY < 1.2f,
            $"{label}: BreakableCrate must drop onto floor after FixedJoint3D snaps (crateMinY={mod.CrateMinY:F3})");
        Assert((mod.PendulumMaxY - mod.PendulumMinY) > 0.20f && mod.PendulumMinY > 1.2f,
            $"{label}: DistanceJoint3D spring pendulum must oscillate above floor (minY={mod.PendulumMinY:F3}, maxY={mod.PendulumMaxY:F3})");
        Assert(mod.GateMaxX > 5.0f && mod.GateMaxLateralDrift < 0.05f,
            $"{label}: SixDOF sliding gate must translate along +X while locked on Y/Z (maxX={mod.GateMaxX:F3}, drift={mod.GateMaxLateralDrift:F4})");
    }

    private static void CompareSnapshots(
        string labelA, IReadOnlyList<JointsP4ATickSnapshot> a,
        string labelB, IReadOnlyList<JointsP4ATickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"snapshot count mismatch ({labelA}={a.Count}, {labelB}={b.Count})");
        for (int i = 0; i < a.Count; ++i)
        {
            JointsP4ATickSnapshot sa = a[i];
            JointsP4ATickSnapshot sb = b[i];
            if (sa.Tick != sb.Tick ||
                sa.HeroPosition != sb.HeroPosition ||
                sa.DoorAngle != sb.DoorAngle ||
                sa.CratePosition != sb.CratePosition ||
                sa.LatchBroken != sb.LatchBroken ||
                sa.PendulumPosition != sb.PendulumPosition ||
                sa.PendulumDistance != sb.PendulumDistance ||
                sa.GatePosition != sb.GatePosition ||
                sa.BrokenEventCount != sb.BrokenEventCount)
            {
                throw new InvalidOperationException(
                    $"P4-A parity divergence at tick {sa.Tick} between {labelA} and {labelB}: " +
                    $"doorAngle {sa.DoorAngle} vs {sb.DoorAngle}, cratePos {sa.CratePosition} vs {sb.CratePosition}, " +
                    $"gatePos {sa.GatePosition} vs {sb.GatePosition}, broken {sa.BrokenEventCount} vs {sb.BrokenEventCount}.");
            }
        }
    }

    private sealed record CookedJointsP4A(string ProjectRoot, string CatalogPath, string ComponentsManifestPath);

    private static CookedJointsP4A CookSampleToTemp(
        string sampleDir, string tmpDir, string cookerExe, string componentsCliDll)
    {
        string projRoot = Path.Combine(tmpDir, "PhysicsJointsPlayground");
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
        RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsDir, "scenes", "joints_p4a_level.scene.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");

        string declPath = Path.Combine(cookedDir, "declarations.txt");
        string fragPath = Path.Combine(cookedDir, "fragments.txt");
        File.WriteAllText(declPath,
            "mesh\tassets\tmeshes/unit_box.mesh.txt\n" +
            "mesh\tassets\tmeshes/hero_body.mesh.txt\n" +
            "scene\tassets\tscenes/joints_p4a_level.scene.txt\n",
            new UTF8Encoding(false));
        string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
        Array.Sort(frags, StringComparer.Ordinal);
        File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
        RunTool(cookerExe,
            $"--kind=assemble-catalog --catalog-source=\"{srcCatalog}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

        string sceneIndexPath = Path.Combine(cookedDir, "scene_entity_index.json");
        WriteSceneEntityIndexFromSource(
            Path.Combine(assetsDir, "scenes", "joints_p4a_level.scene.txt"),
            PhysicsJointsPlaygroundModule.SceneGuid,
            sceneIndexPath);

        string manifestOut = Path.Combine(cookedDir, "scene_components_manifest.json");
        string schemaDll = typeof(BuiltInComponents).Assembly.Location;
        RunTool("dotnet",
            $"\"{componentsCliDll}\" validate --project-root \"{projRoot}\" --scene-index \"{sceneIndexPath}\" " +
            $"--schema-assembly \"{schemaDll}\" --stage-root \"{projRoot}\" --manifest-out \"{manifestOut}\"");
        return new CookedJointsP4A(projRoot, cookedCatalog, manifestOut);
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
        if (!cond) throw new InvalidOperationException($"[Physics3DP4ATests] Assertion failed: {message}");
    }

    private sealed class JointDiagnosticsProbeModule : IGameModule, IPhysics3DModule
    {
        private static readonly EntityGuid E1 = EntityGuid.Parse("35610000-0000-4000-8000-000000000001");
        private static readonly EntityGuid E2 = EntityGuid.Parse("35610000-0000-4000-8000-000000000002");

        private Physics3DBodyHandle _body;
        private Physics3DJointHandle _joint;
        private int _tick;

        public bool SawPhys401MissingOwner { get; private set; }
        public bool SawPhys401StaticPair { get; private set; }
        public bool SawPhys401SelfLink { get; private set; }
        public bool SawPhys402ZeroAxis { get; private set; }
        public bool SawPhys402BadRange { get; private set; }
        public bool RollbackPreservedPreviousJoint { get; private set; }
        public bool AutoDetachedOnBodyDestroy { get; private set; }
        public bool SawJointDebugLines { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 32u };

        public void OnStart(IGameContext context)
        {
            // Establish a valid baseline scene first so failed SyncFromScene calls verify transactional rollback.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E1, new TransformData(new Vector3(0f, 2f, 0f), Vector3.Zero, Vector3.One));
                var cs = new ComponentStore();
                cs.Set(E1, BoxCollider3D.Create(new Vector3(0.5f)));
                cs.Set(E1, Rigidbody3D.CreateDynamic(mass: 2.0f));
                cs.Set(E1, FixedJoint3D.Create(default, Vector3.Zero, new Vector3(0f, 2f, 0f)));
                Physics3DSceneSyncResult ok = context.Physics3D.SyncFromScene(w, cs);
                Assert(ok.IsOk && ok.CreatedJoints == 1 && ok.EntityJoints.TryGetValue(E1, out _joint) && ok.EntityBodies.TryGetValue(E1, out _body),
                    "baseline valid scene sync with world-anchored FixedJoint3D must succeed");
            }

            // DebugDrawFlags.Joints emits joint lines.
            var lines = new Physics3DDebugLine[256];
            int count = context.Physics3D.ExtractDebugLines(lines, out int required, Physics3DDebugDrawFlags.Joints, 256u);
            SawJointDebugLines = count > 0 && required > 0;

            // PHYS401: owner without physics body.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E2, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(E2, FixedJoint3D.Create(default));
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys401MissingOwner = !r.IsOk && r.Diagnostics.Count > 0 &&
                                         r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidJointBodyPairing;
            }
            // PHYS401: static owner attached to static world (no dynamic body).
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E2, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(E2, BoxCollider3D.Create(new Vector3(0.5f)));
                cs.Set(E2, FixedJoint3D.Create(default));
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys401StaticPair = !r.IsOk && r.Diagnostics.Count > 0 &&
                                       r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidJointBodyPairing;
            }
            // PHYS401: self-link ConnectedEntity == owner.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E2, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(E2, BoxCollider3D.Create(new Vector3(0.5f)));
                cs.Set(E2, Rigidbody3D.CreateDynamic());
                cs.Set(E2, FixedJoint3D.Create(E2));
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys401SelfLink = !r.IsOk && r.Diagnostics.Count > 0 &&
                                     r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidJointBodyPairing;
            }
            // PHYS402: HingeJoint3D zero LocalAxis.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E2, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(E2, BoxCollider3D.Create(new Vector3(0.5f)));
                cs.Set(E2, Rigidbody3D.CreateDynamic());
                HingeJoint3D bad = HingeJoint3D.Create(default, localAxis: Vector3.Zero);
                cs.Set(E2, in bad);
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys402ZeroAxis = !r.IsOk && r.Diagnostics.Count > 0 &&
                                     r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidJointParameters;
            }
            // PHYS402: DistanceJoint3D MinDistance > MaxDistance.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(E2, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(E2, BoxCollider3D.Create(new Vector3(0.5f)));
                cs.Set(E2, Rigidbody3D.CreateDynamic());
                DistanceJoint3D bad = DistanceJoint3D.Create(default, minDistance: 3.0f, maxDistance: 1.0f,
                    flags: DistanceJoint3DFlags.Enabled | DistanceJoint3DFlags.DisableConnectedCollision);
                cs.Set(E2, in bad);
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys402BadRange = !r.IsOk && r.Diagnostics.Count > 0 &&
                                     r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidJointParameters;
            }

            // Failed SyncFromScene calls above must have rolled back cleanly without destroying _joint.
            RollbackPreservedPreviousJoint = context.Physics3D.TryGetJointState(_joint, out _);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 3)
            {
                context.Physics3D.DestroyBody(_body);
            }
            else if (_tick == 6)
            {
                AutoDetachedOnBodyDestroy = !context.Physics3D.TryGetJointState(_joint, out _);
            }
        }

        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }
}
