using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Atlantis.Editor;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor.Tests;

// Unit tests and relocated-SDK M2B capstone E2E for Spec 0210 (R1-R4).
public static partial class Program
{
    private static void ProjectWorkflowChecks(string repo)
    {
        const string validGuid = "20300000-0000-4000-8000-000000000001";
        string tmp = Path.Combine(Path.GetTempPath(), "atl_0210_unit_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            // R1: Manifest parsing, safe path checks, sibling tool resolution, and --project CLI parsing.
            string projDir = Path.Combine(tmp, "MyGame");
            Directory.CreateDirectory(projDir);
            string manifestPath = Path.Combine(projDir, "atlantis.project.json");
            string validJson = $$"""
            {
              "schemaVersion": 1,
              "name": "MyGame",
              "engineVersion": "0.1.0",
              "entryScene": "assets/scenes/main.scene.txt",
              "entrySceneGuid": "{{validGuid}}",
              "assetsRoot": "assets",
              "catalogSource": "assets/asset_catalog.txt",
              "cookedDir": ".atlantis/cooked",
              "gameplay": {
                "launcherProject": "src/Launcher/MyGame.Launcher.csproj",
                "logicProject": "src/GameLogic/MyGame.GameLogic.csproj",
                "logicAssembly": "MyGame.GameLogic"
              }
            }
            """;
            File.WriteAllText(manifestPath, validJson);

            Check(StandaloneProjectManifest.TryLoad(projDir, out var manifest, out string? err) && manifest is not null && err is null,
                $"project model: loads valid atlantis.project.json ({err ?? "ok"})");
            Check(manifest!.Name == "MyGame" && manifest.EntrySceneGuid.ToString() == validGuid &&
                  manifest.CookedCatalogPath.EndsWith(Path.Combine(".atlantis", "cooked", "asset_catalog.txt"), StringComparison.OrdinalIgnoreCase),
                "project model: resolves canonical manifest paths");

            Check(!StandaloneProjectManifest.IsSafeRelativePath("../escape.txt") &&
                  !StandaloneProjectManifest.IsSafeRelativePath("C:/abs/path.txt") &&
                  StandaloneProjectManifest.IsSafeRelativePath("assets/scenes/main.scene.txt"),
                "project model: safe relative path guard rejects traversal and rooted paths");

            Check(!StandaloneProjectManifest.TryParse(validJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99"), projDir, manifestPath, out _, out _),
                "project model: rejects unsupported schemaVersion");
            Check(!StandaloneProjectManifest.TryParse(validJson.Replace(validGuid, "00000000-0000-0000-0000-000000000000"), projDir, manifestPath, out _, out _),
                "project model: rejects nil entrySceneGuid");
            Check(!StandaloneProjectManifest.TryParse(validJson.Replace("\"assets\"", "\"../escape\""), projDir, manifestPath, out _, out _),
                "project model: rejects traversal in assetsRoot");

            // Fake staged SDK layout: <sdk>/editor/Atlantis.Editor.exe + <sdk>/bin/{atlantis_runtime,atlantis_project}.exe
            string fakeSdk = Path.Combine(tmp, "fake_sdk");
            string fakeEditorDir = Path.Combine(fakeSdk, "editor");
            string fakeBinDir = Path.Combine(fakeSdk, "bin");
            Directory.CreateDirectory(fakeEditorDir);
            Directory.CreateDirectory(fakeBinDir);
            string fakeEditorExe = Path.Combine(fakeEditorDir, "Atlantis.Editor.exe");
            string fakeRuntimeExe = Path.Combine(fakeBinDir, "atlantis_runtime.exe");
            string fakeCliExe = Path.Combine(fakeBinDir, "atlantis_project.exe");
            File.WriteAllText(fakeEditorExe, "");
            File.WriteAllText(fakeRuntimeExe, "");
            File.WriteAllText(fakeCliExe, "");

            var parsed = Atlantis.Editor.Program.ParseArgs(["--project", projDir], defaultRuntime: null, processPath: fakeEditorExe);
            Check(parsed.Error is null && parsed.Options is { ProjectManifest.Name: "MyGame", Scene: null, SceneGuid: validGuid } &&
                  string.Equals(parsed.Options.RuntimePath, fakeRuntimeExe, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(parsed.Options.ProjectCliPath, fakeCliExe, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(parsed.Options.CatalogPath, manifest.CookedCatalogPath, StringComparison.OrdinalIgnoreCase),
                $"editor cli: --project auto-resolves staged SDK runtime, project CLI, and catalog ({parsed.Error ?? "ok"})");

            Check(Atlantis.Editor.Program.ParseArgs(["--project", projDir, "--scene", "bistro"], null, fakeEditorExe).Error is not null,
                "editor cli: --project rejects --scene");
            Check(Atlantis.Editor.Program.ParseArgs(["--project", projDir, "--catalog", "c.txt", "--scene-guid", validGuid], null, fakeEditorExe).Error is not null,
                "editor cli: --project rejects --catalog/--scene-guid");
            Check(Atlantis.Editor.Program.ParseArgs(["--project", projDir, "--smoke"], null, fakeEditorExe).Error is not null,
                "editor cli: --project rejects --smoke");
            Check(Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntimeExe, "--project-cli", fakeCliExe]).Error is not null,
                "editor cli: --project-cli without --project is rejected");

            // R2: Zero-load PE GameplaySchemaInspectorModel checks.
            Check(GameplaySchemaInspectorModel.InspectAssembly(null).Status == GameplaySchemaStatus.NotAProject,
                "gameplay schema: null path returns NotAProject");
            Check(GameplaySchemaInspectorModel.InspectAssembly(Path.Combine(tmp, "missing.dll")).Status == GameplaySchemaStatus.AssemblyNotBuilt,
                "gameplay schema: missing DLL returns AssemblyNotBuilt");
            string selfModelDll = typeof(GameplaySchemaInspectorModel).Assembly.Location;
            Check(GameplaySchemaInspectorModel.InspectAssembly(selfModelDll).Status == GameplaySchemaStatus.NoSchemaMetadata,
                "gameplay schema: assembly without Atlantis.GameplaySchema returns NoSchemaMetadata");

            const string sampleSchema = """{"schema":"atlantis.gameplay_schema/1","components":[{"name":"HealthComponent","typeId":"0x1234abcd","sizeBytes":8,"alignmentBytes":4,"fields":[{"name":"Current","kind":"F32","offsetBytes":0,"sizeBytes":4,"alignmentBytes":4},{"name":"Max","kind":"F32","offsetBytes":4,"sizeBytes":4,"alignmentBytes":4}]}]}""";
            var parsedComps = GameplaySchemaInspectorModel.ParseJson(sampleSchema);
            Check(parsedComps.Count == 1 && parsedComps[0].Name == "HealthComponent" && parsedComps[0].Fields.Count == 2 &&
                  parsedComps[0].Fields[1].OffsetBytes == 4,
                "gameplay schema: ParseJson parses atlantis.gameplay_schema/1 components and field offsets");
            var snapSample = new GameplaySchemaSnapshot(GameplaySchemaStatus.Loaded, "GameLogic.dll", DateTime.UtcNow,
                GameplaySchemaInspectorModel.ExpectedSchemaId, parsedComps, null);
            Check(snapSample.Filter("max").Count == 1 && snapSample.Filter("zzz").Count == 0 &&
                  snapSample.FormatSummary().Contains("HealthComponent", StringComparison.Ordinal),
                "gameplay schema: Filter and FormatSummary work cleanly");

            // Cross-assembly zero-load PE proof against compiled Atlantis.Engine.Tests.dll (built with Atlantis.Engine.Generators).
            string engineTestsDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Atlantis.Engine.Tests", "Atlantis.Engine.Tests.dll"));
            if (File.Exists(engineTestsDll))
            {
                string probeDll = Path.Combine(tmp, "ZeroLoadPeProbe_" + Guid.NewGuid().ToString("N")[..6] + ".dll");
                File.Copy(engineTestsDll, probeDll);
                GameplaySchemaSnapshot peSnap = GameplaySchemaInspectorModel.InspectAssembly(probeDll);
                Check(peSnap.Status == GameplaySchemaStatus.Loaded && peSnap.Components.Count >= 1,
                    $"gameplay schema: real PE metadata read succeeded ({peSnap.Status}, {peSnap.Components.Count} component(s))");
                bool loadedInDomain = AppDomain.CurrentDomain.GetAssemblies()
                    .Any(a => string.Equals(a.GetName().Name, "Atlantis.Engine.Tests", StringComparison.OrdinalIgnoreCase) ||
                              (!a.IsDynamic && string.Equals(a.Location, probeDll, StringComparison.OrdinalIgnoreCase)));
                Check(!loadedInDomain, "gameplay schema: inspected DLL is never loaded into AppDomain");
                File.Delete(probeDll);
                Check(!File.Exists(probeDll), "gameplay schema: Windows File.Delete succeeds immediately (zero file lock)");
            }

            // R3: ProjectDiagnosticsModel parsing & node navigation checks.
            const string nodeGuidStr = "20300000-0000-4000-8000-000000000104";
            EntityGuid nodeGuid = EntityGuid.Parse(nodeGuidStr);
            const string diagJson = $$"""{"schema":"atlantis.project_diagnostics/1","ok":false,"project":"MyGame","missingSources":[{"guid":"d15aaa66-55a0-4163-b66a-740a649c33dd","type":"gltf_import","root":"content","path":"ruin_pillar/ruin_v1.gltf","expectedFile":"C:/proj/content/ruin_pillar/ruin_v1.gltf"}],"brokenReferences":[{"ownerPath":"assets/scenes/main.scene.txt","ownerKind":"scene","nodeId":4,"nodeGuid":"{{nodeGuidStr}}","field":"mesh","targetGuid":"5704a3d9-a0cc-8ff6-abc4-6d533e05ee28","reason":"SourceDeleted","detail":"missing"}],"impactQuery":"d15aaa66-55a0-4163-b66a-740a649c33dd","impactedNodes":[{"ownerPath":"assets/scenes/main.scene.txt","ownerKind":"scene","nodeId":4,"nodeGuid":"{{nodeGuidStr}}","field":"mesh","targetGuid":"5704a3d9-a0cc-8ff6-abc4-6d533e05ee28"}]}""";
            ProjectDiagnosticsReport diag = ProjectDiagnosticsModel.ParseDiagnosticsJson(diagJson);
            Check(!diag.Ok && diag.MissingSources.Count == 1 && diag.BrokenReferences.Count == 1 &&
                  diag.BrokenReferences[0].NodeId == 4 && diag.BrokenReferences[0].NodeGuid == nodeGuid &&
                  diag.ImpactedNodes.Count == 1 && diag.FormatClipboardText().Contains(nodeGuidStr, StringComparison.Ordinal),
                "project diagnostics: parses atlantis.project_diagnostics/1 broken references and impact nodes");

            var liveSet = new HashSet<EntityGuid> { nodeGuid };
            var navOk = ProjectDiagnosticsModel.ResolveHierarchyNavigation(nodeGuid, "assets/scenes/main.scene.txt", projDir,
                Path.Combine(projDir, "assets", "scenes", "main.scene.txt"), liveSet);
            var navOther = ProjectDiagnosticsModel.ResolveHierarchyNavigation(EntityGuid.Parse("20300000-0000-4000-8000-000000000999"),
                "assets/scenes/other.scene.txt", projDir, Path.Combine(projDir, "assets", "scenes", "main.scene.txt"), liveSet);
            Check(navOk.Kind == NodeNavigationKind.SelectInCurrentScene && navOk.Target == nodeGuid &&
                  navOther.Kind == NodeNavigationKind.DifferentSceneFile,
                "project diagnostics: resolves live Hierarchy node selection vs different scene file");

            const string impJson = """{"schema":"atlantis.import_gltf/1","ok":true,"reimport":true,"slug":"ruin_pillar","rootGuid":"d15aaa66-55a0-4163-b66a-740a649c33dd","catalogPath":"content:ruin_pillar/ruin_v1.gltf","assets":[{"guid":"5704a3d9-a0cc-8ff6-abc4-6d533e05ee28","type":"mesh","subKey":"mesh/0/0"}],"keptGuids":["5704a3d9-a0cc-8ff6-abc4-6d533e05ee28"],"addedGuids":[],"removedGuids":[]}""";
            GltfImportReport imp = ProjectDiagnosticsModel.ParseImportGltfJson(impJson);
            Check(imp.Ok && imp.Reimport && imp.KeptGuids.Count == 1 && imp.RemovedGuids.Count == 0,
                "project diagnostics: parses atlantis.import_gltf/1 reimport report");

            // R4: ProjectPlaytestModel EditStateSnapshot verification and C# file:line extraction.
            string sceneFile = Path.Combine(projDir, "main.scene.txt");
            File.WriteAllText(sceneFile, "atlantis_scene_source_version: 7\nnode_count: 1\n");
            string shaBefore = ProjectPlaytestModel.ComputeFileSha256Hex(sceneFile);
            var camPose = new CameraPose([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 2, 5, 1], new CameraLens(1.0f, 0.1f, 100f));
            var before = new EditStateSnapshot(7UL, true, sceneFile, shaBefore, [nodeGuid], nodeGuid, camPose, 1, 1, true, true);
            var afterOk = new EditStatePostCheck(7UL, true, ProjectPlaytestModel.ComputeFileSha256Hex(sceneFile), [nodeGuid], nodeGuid, camPose, 1, 1, true, true);
            var okReceipt = ProjectPlaytestModel.VerifyEditStateRestoration(before, afterOk, 0, true, "");
            Check(okReceipt.AllRestored && okReceipt.SceneSourceUnchanged && okReceipt.DocumentRevisionUnchanged,
                "project playtest: VerifyEditStateRestoration passes when scene SHA-256, revision, camera, selection, and gizmo match");

            var afterTampered = afterOk with { EntrySceneSha256 = "deadbeef", DocumentRevision = 8UL };
            var badReceipt = ProjectPlaytestModel.VerifyEditStateRestoration(before, afterTampered, 1, false,
                "Unhandled exception. System.InvalidOperationException: Crystal boom\n   at GameLogic.OnFixedTick() in C:\\proj\\src\\GameLogic\\GameLogic.cs:line 42");
            Check(!badReceipt.AllRestored && !badReceipt.SceneSourceUnchanged && !badReceipt.DocumentRevisionUnchanged &&
                  badReceipt.ScriptDiagnostics.Any(l => l.Contains("GameLogic.cs:line 42", StringComparison.Ordinal)),
                "project playtest: detects Edit-state mismatch and extracts C# file:line diagnostics");

            // Spec 0223 R3: Structured ScriptDiagnostic, ProjectIterationReport, and safe project source path resolution.
            string sampleRaw =
                "  C:\\proj\\src\\GameLogic\\Hero.cs(18,9): error CS1002: ; expected [C:\\proj\\src\\GameLogic\\GameLogic.csproj]\n" +
                "  C:\\proj\\src\\GameLogic\\Hero.cs(18,9): error CS1002: ; expected [C:\\proj\\src\\GameLogic\\GameLogic.csproj]\n" +
                "[Atlantis] Unhandled exception in OnStart: System.InvalidOperationException: m45_boom\n" +
                "   at Atlantis.Engine.GameHost.Run() in D:\\sdk\\Atlantis.Engine\\GameHost.cs:line 10\n" +
                "   at MyGame.Hero.OnStart() in C:\\proj\\src\\GameLogic\\Hero.cs:line 31\n";
            IReadOnlyList<ScriptDiagnostic> parsedScript = ProjectPlaytestModel.ParseScriptDiagnostics(sampleRaw);
            Check(parsedScript.Count == 2 &&
                  parsedScript[0] is { Kind: "compiler", Severity: "error", Code: "CS1002", Line: 18, Column: 9, Message: "; expected" } &&
                  parsedScript[1] is { Kind: "runtime", Severity: "error", Code: "InvalidOperationException", Line: 31, Message: "m45_boom" } &&
                  parsedScript[1].FilePath!.EndsWith("Hero.cs", StringComparison.OrdinalIgnoreCase),
                "project playtest: ParseScriptDiagnostics extracts deduplicated MSBuild & user runtime frames");

            const string iterJson = """{"schema":"atlantis.iteration_report/1","command":"build","ok":true,"project":"MyGame","config":"Debug","cookMs":1.10,"buildMs":740.00,"componentsMs":2.50,"launchMs":0.00,"totalMs":744.00,"cookCached":true,"buildCached":false,"noRestoreUsed":true,"componentsCached":true,"diagnostics":[{"kind":"compiler","severity":"warning","code":"CS0219","message":"unused","file":"src/GameLogic/Hero.cs","line":12,"column":5,"raw":"raw"}]}""";
            ProjectIterationReport iter = ProjectPlaytestModel.ParseIterationReportJson(iterJson);
            Check(iter.Ok && iter.CookCached && !iter.BuildCached && iter.NoRestoreUsed && iter.ComponentsCached &&
                  iter.Diagnostics.Count == 1 && iter.Diagnostics[0].IsWarning &&
                  iter.FormatTimingSummary().Contains("cook cached", StringComparison.Ordinal) &&
                  iter.FormatTimingSummary().Contains("--no-restore", StringComparison.Ordinal),
                "project playtest: parses atlantis.iteration_report/1 and formats timing summary");

            string safeSrc = Path.Combine(projDir, "src", "GameLogic", "Hero.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(safeSrc)!);
            File.WriteAllText(safeSrc, "// ok\n");
            string outsideSrc = Path.Combine(tmp, "outside.cs");
            File.WriteAllText(outsideSrc, "// outside\n");
            Check(ProjectPlaytestModel.TryResolveProjectSourcePath(safeSrc, projDir, out string resolvedSafe) &&
                  string.Equals(resolvedSafe, safeSrc, StringComparison.OrdinalIgnoreCase) &&
                  !ProjectPlaytestModel.TryResolveProjectSourcePath(outsideSrc, projDir, out _) &&
                  !ProjectPlaytestModel.TryResolveProjectSourcePath("../outside.cs", projDir, out _),
                "project playtest: TryResolveProjectSourcePath restricts Open File strictly inside projectRoot");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // Relocated-SDK M2B capstone E2E verifying Spec 0210 R1-R4 with live Vulkan + Fatal VVL.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int RunProjectWorkflow0210E2E(string sdkRoot)
    {
        sdkRoot = Path.GetFullPath(sdkRoot);
        string editorExe = Path.Combine(sdkRoot, "editor", "Atlantis.Editor.exe");
        string cliExe = Path.Combine(sdkRoot, "bin", "atlantis_project.exe");
        string runtimeExe = Path.Combine(sdkRoot, "bin", "atlantis_runtime.exe");
        Check(File.Exists(cliExe) && File.Exists(runtimeExe) && File.Exists(editorExe),
            $"0210-e2e: relocated SDK contains editor, runtime, and project CLI ({sdkRoot})");
        if (s_failed > 0) return 1;

        string tmp = Path.Combine(Path.GetTempPath(), "atl_0210_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string projDir = Path.Combine(tmp, "M2bEditorDemo");
        Directory.CreateDirectory(tmp);
        try
        {
            // 1. Create standalone project in temp directory outside repo.
            var createProc = Process.Start(new ProcessStartInfo(cliExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { "create", "M2bEditorDemo", "--out", projDir, "--sdk", sdkRoot },
            })!;
            string createOut = createProc.StandardOutput.ReadToEnd() + createProc.StandardError.ReadToEnd();
            createProc.WaitForExit(30000);
            Check(createProc.ExitCode == 0, $"0210-e2e: atlantis_project create succeeded ({createOut.Trim()})");

            // 2. Add a real [AtlantisComponent] struct into GameLogic so Roslyn emits PE AssemblyMetadata.
            string compFile = Path.Combine(projDir, "src", "GameLogic", "RuinMarkerComponent.cs");
            File.WriteAllText(compFile, "namespace M2bEditorDemo;\n[Atlantis.Engine.AtlantisComponent]\npublic partial struct RuinMarkerComponent { public int CrystalCount; public float Height; }\n");

            // 3. Parse --project with zero manual catalog flags from relocated SDK Atlantis.Editor.exe.
            var parsed = Atlantis.Editor.Program.ParseArgs(["--project", projDir], defaultRuntime: null, processPath: editorExe);
            Check(parsed.Error is null && parsed.Options is { ProjectManifest: not null } &&
                  string.Equals(parsed.Options.RuntimePath, runtimeExe, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(parsed.Options.ProjectCliPath, cliExe, StringComparison.OrdinalIgnoreCase),
                $"0210-e2e: --project auto-resolved relocated SDK runtime/CLI/catalog ({parsed.Error ?? "ok"})");
            if (parsed.Options?.ProjectManifest is not { } manifest) return 1;

            // 4. Import glTF v1, wire node_id=4 referencing derived mesh, and build project.
            string v1Gltf = Path.Combine(tmp, "ruin_v1.gltf");
            string v2Gltf = Path.Combine(tmp, "ruin_v2.gltf");
            WriteMinimalGltfForTest(v1Gltf, 1.0f);
            WriteMinimalGltfForTest(v2Gltf, 2.5f);

            ProjectImportOutcome imp1 = ProjectWorkflowRunner.RunImportGltfAsync(manifest, cliExe, v1Gltf, "ruin_pillar", reimport: false).GetAwaiter().GetResult();
            string? meshGuid = imp1.Report?.Assets.FirstOrDefault(a => a.Type == "mesh")?.Guid;
            Check(imp1.ExitCode == 0 && imp1.Report is { Ok: true } && !string.IsNullOrEmpty(meshGuid),
                $"0210-e2e: import-gltf v1 succeeded (root={imp1.Report?.RootGuid}, mesh={meshGuid})");

            const string node4GuidStr = "20300000-0000-4000-8000-000000000104";
            EntityGuid node4Guid = EntityGuid.Parse(node4GuidStr);
            string sceneText = File.ReadAllText(manifest.EntryScenePath).Replace("node_count: 3", "node_count: 4").TrimEnd() +
                $"\nnode: node_id=4 guid={node4GuidStr} parent=none position=1.5 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={meshGuid}\n";
            File.WriteAllText(manifest.EntryScenePath, sceneText, new UTF8Encoding(false));

            ProjectCliResult buildRes = ProjectWorkflowRunner.RunBuildAsync(manifest, cliExe).GetAwaiter().GetResult();
            Check(buildRes.Succeeded && File.Exists(manifest.CookedCatalogPath),
                $"0210-e2e: ProjectWorkflowRunner.RunBuildAsync succeeded ({buildRes.ExitCode}): {buildRes.CombinedOutput.Trim()}");
            if (s_failed > 0) return 1;

            // 5. Zero-load PE Gameplay Schema check on freshly built GameLogic.dll + immediate Windows File.Delete.
            string? logicDll = manifest.ResolveGameplayLogicAssemblyPath();
            Check(logicDll is not null && File.Exists(logicDll), $"0210-e2e: resolved GameLogic.dll ({logicDll})");
            string copiedDll = Path.Combine(tmp, "CopiedGameLogic_0210.dll");
            File.Copy(logicDll!, copiedDll);
            GameplaySchemaSnapshot schema = GameplaySchemaInspectorModel.InspectAssembly(copiedDll);
            Check(schema.Status == GameplaySchemaStatus.Loaded &&
                  schema.Components.Any(c => c.Name == "M2bEditorDemo.RuinMarkerComponent" && c.Fields.Count == 2),
                $"0210-e2e: zero-load PE reader extracted M2bEditorDemo.RuinMarkerComponent ({schema.Status}, {schema.Components.Count} comp(s))");
            Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => !a.IsDynamic && string.Equals(a.Location, copiedDll, StringComparison.OrdinalIgnoreCase)),
                "0210-e2e: GameLogic.dll was NEVER loaded into AppDomain");
            File.Delete(copiedDll);
            Check(!File.Exists(copiedDll), "0210-e2e: GameLogic.dll copy deleted immediately (zero lock)");

            // 6. Launch Edit-mode Runtime from --project options, make an unsaved edit, capture EditStateSnapshot.
            string runtimeLog;
            using (var rt = RuntimeProcess.Start(new(parsed.Options.RuntimePath, null, null, RuntimeProcess.NewWorkDirectory())
            {
                CatalogPath = parsed.Options.CatalogPath,
                SceneGuid = parsed.Options.SceneGuid,
                CatalogSourcePath = parsed.Options.CatalogSourcePath,
                AssetsRoot = parsed.Options.AssetsRoot,
            }))
            {
                runtimeLog = rt.LogPath;
                SessionInfo info = rt.WaitForSession(TimeSpan.FromSeconds(90));
                using var session = RemoteSession.Connect(info);
                Check(session.Authoring.Open() is null, "0210-e2e: Edit Runtime opened standalone project scene for authoring");
                var liveNodes = session.Authoring.ListNodes().Value;
                Check(liveNodes.Any(n => n.Node == node4Guid), "0210-e2e: live Edit Hierarchy contains imported glTF node_id=4");

                // Unsaved Edit-mode rename (proves Playtest never mutates disk or clobbers unsaved document revision).
                session.Authoring.Submit(new SetNodeName(node4Guid, "RuinPillarEditDraft"));
                Check(session.Authoring.DrainFailures().Count == 0 && session.Authoring.ApplyTracked().IsOk,
                    "0210-e2e: unsaved Edit-mode rename applied cleanly");
                bool settled = false;
                for (int i = 0; i < 100; ++i)
                {
                    if (session.Authoring.ApplyStatus().Value?.Request?.State == ApplyState.Applied) { settled = true; break; }
                    Thread.Sleep(50);
                }
                Check(settled, "0210-e2e: Edit-mode Apply settled");

                DocumentState preDoc = session.Authoring.DocumentState().Value!;
                Check(preDoc.Dirty, "0210-e2e: Edit-mode document has unsaved edits before Playtest");
                var editCam = new CameraPose([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0.5f, 2.2f, 6.0f, 1], new CameraLens(1.0f, 0.1f, 100f));
                session.Control.SetViewportCamera(SceneReader.ToViewportCamera(editCam));
                var before = new EditStateSnapshot(
                    preDoc.Token.DocumentRevision,
                    preDoc.Dirty,
                    manifest.EntryScenePath,
                    ProjectPlaytestModel.ComputeFileSha256Hex(manifest.EntryScenePath),
                    [node4Guid],
                    node4Guid,
                    editCam,
                    1, 1, true, true);

                // 7. Pause Edit Runtime, run isolated standalone Playtest (5 live Vulkan frames), restore & verify Edit state.
                session.Control.Pause();
                int playExit;
                string playOut;
                using (var play = ProjectWorkflowRunner.StartIsolatedPlaytest(manifest, cliExe, maxFrames: 5, skipBuild: true))
                {
                    playExit = play.ExitedTask.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
                    playOut = play.CapturedOutput;
                    Check(play.HasExited, "0210-e2e: isolated standalone Playtest process exited cleanly");
                }
                Check(playExit == 0, $"0210-e2e: isolated standalone Playtest exit code == 0 (got {playExit})");

                // 8. Verify forced Stop kills a long-running Playtest child process tree cleanly.
                using (var longPlay = ProjectWorkflowRunner.StartIsolatedPlaytest(manifest, cliExe, maxFrames: null, skipBuild: true))
                {
                    Thread.Sleep(400);
                    _ = longPlay.StopAndWait(TimeSpan.FromMilliseconds(300));
                    Check(longPlay.HasExited, "0210-e2e: StopAndWait terminated isolated Playtest process tree cleanly");
                }

                session.Control.SetViewportCamera(SceneReader.ToViewportCamera(before.CameraPose));
                session.Control.Resume();
                DocumentState postDoc = session.Authoring.DocumentState().Value!;
                var post = new EditStatePostCheck(
                    postDoc.Token.DocumentRevision,
                    postDoc.Dirty,
                    ProjectPlaytestModel.ComputeFileSha256Hex(manifest.EntryScenePath),
                    [node4Guid],
                    node4Guid,
                    editCam,
                    1, 1, true, true);
                PlaytestRestoreReceipt receipt = ProjectPlaytestModel.VerifyEditStateRestoration(before, post, playExit, false, playOut);
                Check(receipt.AllRestored && receipt.SceneSourceUnchanged && receipt.DocumentRevisionUnchanged,
                    $"0210-e2e: Playtest Edit-state restoration verified ({receipt.Summary})");

                // 9. Reimport glTF v2 and verify stable root + child mesh GUIDs preserved.
                ProjectImportOutcome imp2 = ProjectWorkflowRunner.RunImportGltfAsync(manifest, cliExe, v2Gltf, "ruin_pillar", reimport: true).GetAwaiter().GetResult();
                Check(imp2.ExitCode == 0 && imp2.Report is { Ok: true, Reimport: true } &&
                      imp2.Report.RootGuid == imp1.Report!.RootGuid &&
                      imp2.Report.KeptGuids.Contains(meshGuid!) &&
                      imp2.Report.RemovedGuids.Count == 0,
                    $"0210-e2e: glTF reimport preserved root & mesh GUIDs ({imp2.Report?.Summary ?? imp2.Error})");

                // 10. Delete referenced glTF source -> ProjectWorkflowRunner.RunCheckAsync pinpoints exact live Hierarchy node!
                File.Delete(Path.Combine(projDir, "content", "ruin_pillar", "ruin_v1.gltf"));
                ProjectCheckOutcome chk = ProjectWorkflowRunner.RunCheckAsync(manifest, cliExe).GetAwaiter().GetResult();
                BrokenReferenceDiagnostic? hit = chk.Report?.BrokenReferences
                    .FirstOrDefault(b => b.NodeId == 4 && b.NodeGuid == node4Guid && b.Reason == "SourceDeleted");
                Check(chk.ExitCode == 1 && chk.Report is { Ok: false } && hit is not null,
                    $"0210-e2e: deleted glTF pinpointed node_id=4 ({node4GuidStr}) via atlantis_project check");
                var liveSet = new HashSet<EntityGuid>(session.Authoring.ListNodes().Value.Select(n => n.Node));
                var nav = ProjectDiagnosticsModel.ResolveHierarchyNavigation(hit?.NodeGuid, hit?.OwnerPath ?? "", projDir, postDoc.Source, liveSet);
                Check(nav.Kind == NodeNavigationKind.SelectInCurrentScene && nav.Target == node4Guid,
                    $"0210-e2e: click-to-select navigation resolves exact live Hierarchy EntityGuid ({nav.Message})");

                rt.CloseMainWindow();
                Check(rt.WaitForExit(TimeSpan.FromSeconds(30)) == 0, "0210-e2e: Edit Runtime exited cleanly");
            }

            string logText = File.ReadAllText(runtimeLog);
            bool hasVvl = logText.Contains("VUID-", StringComparison.Ordinal) ||
                          logText.Contains("Validation Error", StringComparison.Ordinal) ||
                          logText.Contains("[FATAL]", StringComparison.Ordinal);
            Check(!hasVvl, "0210-e2e: Edit Runtime log has zero Vulkan Validation Layer errors");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }

        Console.WriteLine($"[0210-e2e] {s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }

    private static void WriteMinimalGltfForTest(string path, float height)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            float[] verts = [0f, 0f, 0f, 1f, 0f, 0f, 0f, height, 0f];
            float[] norms = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f];
            float[] uvs = [0f, 0f, 1f, 0f, 0f, 1f];
            foreach (float f in verts) bw.Write(f);
            foreach (float f in norms) bw.Write(f);
            foreach (float f in uvs) bw.Write(f);
            bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)2); bw.Write((ushort)0);
        }
        string b64 = Convert.ToBase64String(ms.ToArray());
        string h = height.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        string gltf = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [{ "nodes": [0] }],
          "nodes": [{ "name": "PillarNode", "mesh": 0 }],
          "meshes": [{ "name": "PillarMesh", "primitives": [{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "indices": 3 }] }],
          "buffers": [{ "uri": "data:application/octet-stream;base64,{{b64}}", "byteLength": 104 }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36, "target": 34962 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 36, "target": 34962 },
            { "buffer": 0, "byteOffset": 72, "byteLength": 24, "target": 34962 },
            { "buffer": 0, "byteOffset": 96, "byteLength": 6, "target": 34963 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0.0, 0.0, 0.0], "max": [1.0, {{h}}, 0.0] },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC2" },
            { "bufferView": 3, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ]
        }
        """;
        File.WriteAllText(path, gltf, new UTF8Encoding(false));
    }
}
