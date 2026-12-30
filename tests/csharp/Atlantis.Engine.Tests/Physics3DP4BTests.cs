using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay;
using TimedRacingPhysics3D.GameLogic;

namespace Atlantis.Engine.Tests;

// Spec 0359 P4-B T11c: VehicleChassis3D/VehicleWheel3D atlantis.scene_components/1 (16 built-ins) +
// Atlantis.ComponentsCli + two-pass SyncFromScene (PHYS501/PHYS502 + rollback), auto-detachment on chassis destroy,
// 10-limb Ragdoll preset + 4-wheel Vehicle telemetry + 0 B/tick steady-state allocation, and TimedRacingPhysics3D
// 3x zero-GPU ReplayRunner vs Live Vulkan (ATLANTIS_VVL_FATAL=1, VVL=0, DebugDrawFlags.Vehicles) 0-divergence parity.
internal static class Physics3DP4BTests
{
    internal static void TestRagdollVehicleAndSync(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");

        // 1. Verify C ABI v1.43 + all 16 BuiltInComponents (incl. VehicleChassis3D 84 B, VehicleWheel3D 72 B).
        Physics3DMath.VerifyNativeLayoutParity();
        Assert(BuiltInComponents.Layouts.Count == 16,
            $"expected 16 BuiltInComponents, got {BuiltInComponents.Layouts.Count}");
        Assert(BuiltInComponents.VehicleChassis3DLayout.SizeBytes == 84 &&
               BuiltInComponents.VehicleChassis3DLayout.AlignmentBytes == 4,
            "VehicleChassis3D C11 layout must be 84 B align 4");
        Assert(BuiltInComponents.VehicleWheel3DLayout.SizeBytes == 72 &&
               BuiltInComponents.VehicleWheel3DLayout.AlignmentBytes == 4,
            "VehicleWheel3D C11 layout must be 72 B align 4");

        // 2. Verify PHYS501/PHYS502, transactional rollback, chassis-destroy auto-detachment, Ragdoll modes & DebugDrawFlags.Vehicles.
        VerifyVehicleAndRagdollDiagnostics();

        // 3. Cook standalone TimedRacingPhysics3D sample & validate sidecar through Atlantis.ComponentsCli.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p4b_racing_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedRacingP4B cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();
            InputReplay replay = InputReplay.Load(Path.Combine(sampleDir, "replays", "circuit_p4b_lap_and_ragdoll.atlantis-replay.jsonl"));
            InputActionMap actions = TimedRacingPhysics3DModule.CreateDefaultInputActions();

            // 4. Run 3x zero-GPU ReplayRunner and verify 0 divergences + full 4-gate lap & ragdoll collapse.
            var runs = new TimedRacingPhysics3DModule[3];
            for (int r = 0; r < 3; ++r)
            {
                runs[r] = new TimedRacingPhysics3DModule(recordSnapshots: true);
                ulong ticks = ReplayRunner.RunHeadless(
                    runs[r],
                    new HeadlessWorldView(),
                    replay,
                    actions: actions,
                    scenes: new HeadlessSceneManager(TimedRacingPhysics3DModule.SceneGuid),
                    componentsManifest: manifest,
                    componentsRootDirectory: cooked.ProjectRoot,
                    componentBinders: binders);
                Assert(ticks == replay.TickCount, $"run {r}: expected {replay.TickCount} ticks, got {ticks}");
                VerifyRacingAssertions(runs[r], $"zero-GPU run {r}");
            }

            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#1", runs[1].RecordedSnapshots!);
            CompareSnapshots("zero-GPU#0", runs[0].RecordedSnapshots!, "zero-GPU#2", runs[2].RecordedSnapshots!);

            // 5. Verify 0 B/tick steady-state managed allocation across 180 active ticks (ticks 60..240).
            var zeroAllocMod = new TimedRacingPhysics3DModule(recordSnapshots: false, enableDebugDraw: false, measureZeroAlloc: true);
            ulong zTicks = ReplayRunner.RunHeadless(
                zeroAllocMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(TimedRacingPhysics3DModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            Assert(zTicks == replay.TickCount, "zero-alloc run tick count mismatch");
            Assert(zeroAllocMod.SteadyAllocBytes == 0,
                $"expected 0 B/tick steady-state managed allocation for P4-B vehicle+ragdoll loop, got {zeroAllocMod.SteadyAllocBytes} B");

            Console.WriteLine(
                $"[physics3d-p4b] T11c layout/PHYS501-PHYS502/rollback/auto-detach + TimedRacingPhysics3D 3x{replay.TickCount}-tick headless parity passed " +
                $"(0 divergences, gates={runs[0].GatesCleared}/4, finishTick={runs[0].FinishTick}, maxSpeed={runs[0].MaxForwardSpeed:F1} m/s, " +
                $"ragdollMinY={runs[0].RagdollPelvisMinY:F2}, steadyAlloc={zeroAllocMod.SteadyAllocBytes} B).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static void TestTimedRacingLive(Dictionary<string, string> opts)
    {
        string sampleDir = RequireOpt(opts, "--sample-dir");
        string cookerExe = RequireOpt(opts, "--cooker");
        string componentsCliDll = RequireOpt(opts, "--components-cli");
        string shaderManifest = RequireOpt(opts, "--shader-manifest");
        string envPath = RequireOpt(opts, "--env");
        string envMeta = RequireOpt(opts, "--env-meta");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p4b_racing_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            CookedRacingP4B cooked = CookSampleToTemp(sampleDir, tmpDir, cookerExe, componentsCliDll);
            string replayPath = Path.Combine(sampleDir, "replays", "circuit_p4b_lap_and_ragdoll.atlantis-replay.jsonl");
            InputReplay replay = InputReplay.Load(replayPath);
            InputActionMap actions = TimedRacingPhysics3DModule.CreateDefaultInputActions();
            SceneComponentBinderRegistry binders = BuiltInComponents.CreateDefaultRegistry();

            // 1. Live Vulkan run (ATLANTIS_VVL_FATAL=1, RenderGraph DebugDrawFlags.All incl. Vehicles & Ragdoll joints).
            var liveMod = new TimedRacingPhysics3DModule(recordSnapshots: true, enableDebugDraw: true);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "TimedRacingPhysics3DLive",
                CatalogPath = cooked.CatalogPath,
                SceneGuid = TimedRacingPhysics3DModule.SceneGuid,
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
            Assert(rc == GameHost.ExitOk, $"Live Vulkan TimedRacingPhysics3D failed rc={rc}: {liveErr}");
            VerifyRacingAssertions(liveMod, "Live Vulkan");

            // 2. Zero-GPU ReplayRunner run over identical cooked manifest & replay.
            SceneComponentsManifest manifest = SceneComponents.LoadManifest(cooked.ComponentsManifestPath);
            var headlessMod = new TimedRacingPhysics3DModule(recordSnapshots: true, enableDebugDraw: true);
            ReplayRunner.RunHeadless(
                headlessMod,
                new HeadlessWorldView(),
                replay,
                actions: actions,
                scenes: new HeadlessSceneManager(TimedRacingPhysics3DModule.SceneGuid),
                componentsManifest: manifest,
                componentsRootDirectory: cooked.ProjectRoot,
                componentBinders: binders);
            VerifyRacingAssertions(headlessMod, "zero-GPU ReplayRunner");

            // 3. Exact 0-divergence parity across every single tick.
            CompareSnapshots("Live Vulkan", liveMod.RecordedSnapshots!, "zero-GPU ReplayRunner", headlessMod.RecordedSnapshots!);
            Console.WriteLine(
                $"[physics3d-p4b] T11c TimedRacingPhysics3D Live Vulkan (VVL=0, DebugDrawFlags.Vehicles) vs zero-GPU {replay.TickCount}-tick parity passed " +
                $"(0 divergences, gates={liveMod.GatesCleared}/4, finishTick={liveMod.FinishTick}, maxSpeed={liveMod.MaxForwardSpeed:F1} m/s).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyVehicleAndRagdollDiagnostics()
    {
        var probe = new VehicleRagdollDiagnosticsProbeModule();
        var replay = new InputReplay(TimedRacingPhysics3DModule.SceneGuid, 1.0f / 60.0f, 10, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(probe, new HeadlessWorldView(), replay);
        Assert(probe.SawPhys501StaticChassis, "expected PHYS501 when VehicleChassis3D has Static body");
        Assert(probe.SawPhys501NoWheels, "expected PHYS501 when VehicleChassis3D has zero child wheels");
        Assert(probe.SawPhys502OrphanWheel, "expected PHYS502 when VehicleWheel3D has no VehicleChassis3D parent");
        Assert(probe.SawPhys502BadRadius, "expected PHYS502 when VehicleWheel3D has non-positive radius");
        Assert(probe.RollbackPreservedVehicle, "failed SyncFromScene must preserve previously synced vehicle transactionally");
        Assert(probe.AutoDetachedVehicleOnChassisDestroy, "destroying chassis body must auto-detach managed vehicle");
        Assert(probe.SawVehicleDebugLines, "DebugDrawFlags.Vehicles must emit vehicle suspension/wheel segments");
        Assert(probe.RagdollModeCycleOk, "Ragdoll Powered/Kinematic/Disabled/Dynamic mode transitions must succeed cleanly");
    }

    private static void VerifyRacingAssertions(TimedRacingPhysics3DModule mod, string label)
    {
        Assert(mod.GatesCleared == 4 && mod.LapFinished,
            $"{label}: vehicle must clear all 4 timed gates (gates={mod.GatesCleared}, finished={mod.LapFinished}, " +
            $"finalPos={mod.RecordedSnapshots?[^1].ChassisPosition}, maxSpeed={mod.MaxForwardSpeed:F2})");
        Assert(mod.MaxForwardSpeed > 12.0f,
            $"{label}: vehicle must accelerate above 12 m/s (maxSpeed={mod.MaxForwardSpeed:F2})");
        Assert(mod.MaxAbsSteerRadians > 0.10f && mod.MaxWheelRotationRadians > 2.0f,
            $"{label}: visual wheels must steer and spin (maxSteer={mod.MaxAbsSteerRadians:F3}, maxRot={mod.MaxWheelRotationRadians:F2})");
        Assert(mod.MinChassisUpY > 0.80f,
            $"{label}: vehicle must stay upright without rolling over (minUpY={mod.MinChassisUpY:F3})");
        Assert(mod.RagdollCollapsed && mod.RagdollPelvisMinY < 0.70f && mod.RagdollPelvisMinY > -0.10f,
            $"{label}: roadside 10-limb humanoid ragdoll must collapse cleanly onto ground (collapsed={mod.RagdollCollapsed}, minY={mod.RagdollPelvisMinY:F3})");
        Assert(mod.RagdollRaycastHit,
            $"{label}: 32-bit layer raycast must hit ragdoll limbs");
    }

    private static void CompareSnapshots(
        string labelA, IReadOnlyList<RacingP4BTickSnapshot> a,
        string labelB, IReadOnlyList<RacingP4BTickSnapshot> b)
    {
        Assert(a.Count == b.Count, $"snapshot count mismatch ({labelA}={a.Count}, {labelB}={b.Count})");
        for (int i = 0; i < a.Count; ++i)
        {
            RacingP4BTickSnapshot sa = a[i];
            RacingP4BTickSnapshot sb = b[i];
            if (sa != sb)
            {
                throw new InvalidOperationException(
                    $"P4-B parity divergence at tick {sa.Tick} between {labelA} and {labelB}: {sa} vs {sb}.");
            }
        }
    }

    private sealed record CookedRacingP4B(string ProjectRoot, string CatalogPath, string ComponentsManifestPath);

    private static CookedRacingP4B CookSampleToTemp(
        string sampleDir, string tmpDir, string cookerExe, string componentsCliDll)
    {
        string projRoot = Path.Combine(tmpDir, "TimedRacingPhysics3D");
        CopyDir(Path.Combine(sampleDir, "assets"), Path.Combine(projRoot, "assets"));
        CopyDir(Path.Combine(sampleDir, "gameplay"), Path.Combine(projRoot, "gameplay"));
        File.Copy(Path.Combine(sampleDir, "atlantis.project.json"), Path.Combine(projRoot, "atlantis.project.json"), true);

        string assetsDir = Path.Combine(projRoot, "assets");
        string cookedDir = Path.Combine(projRoot, "cooked");
        Directory.CreateDirectory(cookedDir);
        string srcCatalog = Path.Combine(assetsDir, "asset_catalog.txt");
        string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");

        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "unit_box.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");
        RunTool(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsDir, "meshes", "wheel_box.mesh.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");
        RunTool(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsDir, "scenes", "circuit_p4b.scene.txt")}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{srcCatalog}\"");

        string declPath = Path.Combine(cookedDir, "declarations.txt");
        string fragPath = Path.Combine(cookedDir, "fragments.txt");
        File.WriteAllText(declPath,
            "mesh\tassets\tmeshes/unit_box.mesh.txt\n" +
            "mesh\tassets\tmeshes/wheel_box.mesh.txt\n" +
            "scene\tassets\tscenes/circuit_p4b.scene.txt\n",
            new UTF8Encoding(false));
        string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
        Array.Sort(frags, StringComparer.Ordinal);
        File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
        RunTool(cookerExe,
            $"--kind=assemble-catalog --catalog-source=\"{srcCatalog}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

        string sceneIndexPath = Path.Combine(cookedDir, "scene_entity_index.json");
        WriteSceneEntityIndexWithParentsFromSource(
            Path.Combine(assetsDir, "scenes", "circuit_p4b.scene.txt"),
            TimedRacingPhysics3DModule.SceneGuid,
            sceneIndexPath);

        string manifestOut = Path.Combine(cookedDir, "scene_components_manifest.json");
        string schemaDll = typeof(BuiltInComponents).Assembly.Location;
        RunTool("dotnet",
            $"\"{componentsCliDll}\" validate --project-root \"{projRoot}\" --scene-index \"{sceneIndexPath}\" " +
            $"--schema-assembly \"{schemaDll}\" --stage-root \"{projRoot}\" --manifest-out \"{manifestOut}\"");
        return new CookedRacingP4B(projRoot, cookedCatalog, manifestOut);
    }

    private static void WriteSceneEntityIndexWithParentsFromSource(string scenePath, AssetGuid sceneGuid, string outPath)
    {
        var idToGuid = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new List<(string Guid, string? ParentId, float Px, float Py, float Pz, float Rx, float Ry, float Rz, float Sx, float Sy, float Sz)>();
        foreach (string raw in File.ReadLines(scenePath))
        {
            string line = raw.Trim();
            if (!line.StartsWith("node:", StringComparison.Ordinal)) continue;
            string[] toks = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? nodeId = null, guid = null, parentId = null;
            float px = 0, py = 0, pz = 0, rx = 0, ry = 0, rz = 0, sx = 1, sy = 1, sz = 1;
            for (int i = 0; i < toks.Length; ++i)
            {
                if (toks[i].StartsWith("node_id=", StringComparison.Ordinal)) nodeId = toks[i][8..];
                else if (toks[i].StartsWith("guid=", StringComparison.Ordinal)) guid = toks[i][5..];
                else if (toks[i].StartsWith("parent=", StringComparison.Ordinal))
                {
                    string pv = toks[i][7..];
                    if (pv != "none") parentId = pv;
                }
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
            if (nodeId is not null) idToGuid[nodeId] = guid;
            rows.Add((guid, parentId, px, py, pz, rx, ry, rz, sx, sy, sz));
        }

        var sb = new StringBuilder();
        sb.Append("{\"scenes\":[{\"scene\":\"");
        sb.Append(sceneGuid.ToString().ToLowerInvariant());
        sb.Append("\",\"entities\":[");
        for (int i = 0; i < rows.Count; ++i)
        {
            if (i > 0) sb.Append(',');
            var r = rows[i];
            sb.Append("{\"guid\":\"").Append(r.Guid).Append('"');
            if (r.ParentId is not null && idToGuid.TryGetValue(r.ParentId, out string? pGuid))
            {
                sb.Append(",\"parent\":\"").Append(pGuid).Append('"');
            }
            sb.Append(string.Format(CultureInfo.InvariantCulture,
                ",\"position\":[{0:R},{1:R},{2:R}],\"rotation\":[{3:R},{4:R},{5:R}],\"scale\":[{6:R},{7:R},{8:R}]}}",
                r.Px, r.Py, r.Pz, r.Rx, r.Ry, r.Rz, r.Sx, r.Sy, r.Sz));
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
        if (!cond) throw new InvalidOperationException($"[Physics3DP4BTests] Assertion failed: {message}");
    }

    private sealed class VehicleRagdollDiagnosticsProbeModule : IGameModule, IPhysics3DModule
    {
        private static readonly EntityGuid EChassis = EntityGuid.Parse("35910000-0000-4000-8000-000000000001");
        private static readonly EntityGuid EWheelL = EntityGuid.Parse("35910000-0000-4000-8000-000000000002");
        private static readonly EntityGuid EWheelR = EntityGuid.Parse("35910000-0000-4000-8000-000000000003");
        private static readonly EntityGuid EBad = EntityGuid.Parse("35910000-0000-4000-8000-000000000004");

        private Physics3DBodyHandle _chassisBody;
        private Physics3DVehicleHandle _vehicle;
        private int _tick;

        public bool SawPhys501StaticChassis { get; private set; }
        public bool SawPhys501NoWheels { get; private set; }
        public bool SawPhys502OrphanWheel { get; private set; }
        public bool SawPhys502BadRadius { get; private set; }
        public bool RollbackPreservedVehicle { get; private set; }
        public bool AutoDetachedVehicleOnChassisDestroy { get; private set; }
        public bool SawVehicleDebugLines { get; private set; }
        public bool RagdollModeCycleOk { get; private set; }

        public Physics3DWorldConfig GetPhysics3DConfig() => new() { MaxBodies = 64u };

        public void OnStart(IGameContext context)
        {
            // Baseline valid vehicle scene sync.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EChassis, new TransformData(new Vector3(0f, 1f, 0f), Vector3.Zero, Vector3.One));
                w.SetTransform(EWheelL, new TransformData(new Vector3(-0.9f, -0.15f, 1.4f), Vector3.Zero, Vector3.One));
                w.SetTransform(EWheelR, new TransformData(new Vector3(0.9f, -0.15f, 1.4f), Vector3.Zero, Vector3.One));
                w.SetParent(EWheelL, EChassis);
                w.SetParent(EWheelR, EChassis);
                var cs = new ComponentStore();
                cs.Set(EChassis, BoxCollider3D.Create(new Vector3(0.9f, 0.35f, 2.0f)));
                cs.Set(EChassis, Rigidbody3D.CreateDynamic(mass: 1200f));
                cs.Set(EChassis, VehicleChassis3D.Create());
                cs.Set(EWheelL, VehicleWheel3D.Create(new Vector3(-0.9f, -0.15f, 1.4f), 0, 0));
                cs.Set(EWheelR, VehicleWheel3D.Create(new Vector3(0.9f, -0.15f, 1.4f), 0, 1));
                Physics3DSceneSyncResult ok = context.Physics3D.SyncFromScene(w, cs);
                Assert(ok.IsOk && ok.CreatedVehicles == 1 && ok.EntityVehicles.TryGetValue(EChassis, out _vehicle) &&
                       ok.EntityBodies.TryGetValue(EChassis, out _chassisBody),
                    "baseline valid VehicleChassis3D + 2 child wheels sync must succeed");
            }

            // DebugDrawFlags.Vehicles emits suspension & wheel lines.
            var lines = new Physics3DDebugLine[512];
            int count = context.Physics3D.ExtractDebugLines(lines, out int required, Physics3DDebugDrawFlags.Vehicles, 512u);
            SawVehicleDebugLines = count >= 32 && required >= 32;

            // PHYS501: static chassis refused.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EBad, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(EBad, BoxCollider3D.Create(new Vector3(1f)));
                cs.Set(EBad, VehicleChassis3D.Create());
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys501StaticChassis = !r.IsOk && r.Diagnostics.Count > 0 &&
                                          r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidVehicleChassis;
            }
            // PHYS501: dynamic chassis with zero child wheels refused.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EBad, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(EBad, BoxCollider3D.Create(new Vector3(1f)));
                cs.Set(EBad, Rigidbody3D.CreateDynamic(mass: 1000f));
                cs.Set(EBad, VehicleChassis3D.Create());
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys501NoWheels = !r.IsOk && r.Diagnostics.Count > 0 &&
                                     r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidVehicleChassis;
            }
            // PHYS502: orphan wheel without VehicleChassis3D parent refused.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EBad, TransformData.Identity);
                var cs = new ComponentStore();
                cs.Set(EBad, VehicleWheel3D.Create(Vector3.Zero, 0, 0));
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys502OrphanWheel = !r.IsOk && r.Diagnostics.Count > 0 &&
                                        r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidVehicleWheel;
            }
            // PHYS502: wheel with non-positive radius refused.
            {
                var w = new HeadlessWorldView();
                w.SetTransform(EBad, TransformData.Identity);
                w.SetTransform(EWheelL, TransformData.Identity);
                w.SetParent(EWheelL, EBad);
                var cs = new ComponentStore();
                cs.Set(EBad, BoxCollider3D.Create(new Vector3(1f)));
                cs.Set(EBad, Rigidbody3D.CreateDynamic(mass: 1000f));
                cs.Set(EBad, VehicleChassis3D.Create());
                cs.Set(EWheelL, VehicleWheel3D.Create(new Vector3(-0.9f, -0.15f, 1.4f), 0, 0, radius: 0.0f));
                Physics3DSceneSyncResult r = context.Physics3D.SyncFromScene(w, cs);
                SawPhys502BadRadius = !r.IsOk && r.Diagnostics.Count > 0 &&
                                      r.Diagnostics[0].Code == Physics3DTransformMath.CodeInvalidVehicleWheel;
            }

            // Failed SyncFromScene calls rolled back cleanly without destroying _vehicle.
            RollbackPreservedVehicle = context.Physics3D.TryGetVehicleState(_vehicle, out _);

            // Ragdoll mode cycle (Powered -> Disabled -> Kinematic -> Dynamic -> Destroy).
            Ragdoll3DCreateDesc rd = Ragdoll3DPresets.CreateHumanoid(new Vector3(5f, 1.5f, 0f), initialMode: Physics3DRagdollMode.Powered, syncTransformsToWorld: false);
            Physics3DRagdollHandle rh = context.Physics3D.CreateRagdoll(in rd);
            context.Physics3D.SetRagdollControl(rh, Ragdoll3DControl.SwitchMode(Physics3DRagdollMode.Disabled, wakeBodies: false));
            context.Physics3D.SetRagdollControl(rh, Ragdoll3DControl.SwitchMode(Physics3DRagdollMode.Kinematic, wakeBodies: true));
            context.Physics3D.SetRagdollControl(rh, Ragdoll3DControl.SwitchMode(Physics3DRagdollMode.Dynamic, wakeBodies: true));
            context.Physics3D.AddRagdollImpulse(rh, -1, new Vector3(10f, 0f, 0f));
            var states = new Physics3DRagdollPartState[Ragdoll3DPresets.HumanoidPartCount];
            int pCount = context.Physics3D.ReadRagdollPoses(rh, states, out int pReq);
            context.Physics3D.DestroyRagdoll(rh);
            RagdollModeCycleOk = pCount == Ragdoll3DPresets.HumanoidPartCount && pReq == Ragdoll3DPresets.HumanoidPartCount;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 3) context.Physics3D.DestroyBody(_chassisBody);
            else if (_tick == 6) AutoDetachedVehicleOnChassisDestroy = !context.Physics3D.TryGetVehicleState(_vehicle, out _);
        }

        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }
}
