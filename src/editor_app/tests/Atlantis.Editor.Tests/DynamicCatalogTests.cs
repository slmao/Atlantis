using System;
using System.IO;
using System.Linq;
using Atlantis.Editor;
using Atlantis.Editor.Model;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void DynamicCatalogCliChecks()
    {
        const string guid = "19400000-1940-4940-8940-000000000001";
        string fakeRuntime = Path.GetFullPath("fake_runtime.exe");
        string fakeCatalog = Path.GetFullPath("ext/asset_catalog.txt");
        string fakeSource = Path.GetFullPath("ext/assets/saved-catalog-source.txt");
        string fakeAssets = Path.GetFullPath("repo/assets");

        var plain = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime]);
        Check(plain.Error is null && plain.Options is { Scene: "integrated_showcase_demo", CatalogPath: null, SceneGuid: null },
            "editor cli: default launch selects integrated_showcase_demo without dynamic catalog");

        var guidOnly = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--scene-guid", guid, "--render-path", "deferred"]);
        Check(guidOnly.Error is null && guidOnly.Options is { Scene: null, CatalogPath: null, SceneGuid: guid, RenderPath: "deferred" },
            "editor cli: --scene-guid alone selects GUID without --scene");

        var readOnly = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--renderdoc"]);
        Check(readOnly.Error is null && readOnly.Options is { Scene: null, SceneGuid: guid, CatalogSourcePath: null, AssetsRoot: null, EnableRenderDoc: true } &&
            string.Equals(readOnly.Options.CatalogPath, fakeCatalog, StringComparison.OrdinalIgnoreCase),
            "editor cli: --catalog + --scene-guid parses read-only external catalog with --renderdoc");

        var paired = Atlantis.Editor.Program.ParseArgs([
            "--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid,
            "--catalog-source", fakeSource, "--assets-root", fakeAssets,
            "--allow-scene-save-as", "--allow-prefab-registration", "--project-assets", "--render-path", "forward"
        ]);
        Check(paired.Error is null && paired.Options is { Scene: null, SceneGuid: guid, AllowSceneSaveAs: true, AllowPrefabRegistration: true, ProjectAssets: true, RenderPath: "forward" } &&
            string.Equals(paired.Options.CatalogPath, fakeCatalog, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(paired.Options.CatalogSourcePath, fakeSource, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(paired.Options.AssetsRoot, fakeAssets, StringComparison.OrdinalIgnoreCase),
            "editor cli: paired --catalog-source + --assets-root permits authoring and write/project flags");

        void ExpectErr(string[] args, string expected, string label)
        {
            var result = Atlantis.Editor.Program.ParseArgs(args);
            Check(result.Error is not null && result.Error.Contains(expected, StringComparison.Ordinal),
                $"editor cli: {label} (got: {result.Error ?? "<ok>"})");
        }

        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog], "--catalog requires --scene-guid",
            "--catalog without --scene-guid is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--scene-guid", "not-a-guid"], "non-nil canonical GUID",
            "malformed --scene-guid is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--scene-guid", "00000000-0000-0000-0000-000000000000"], "non-nil canonical GUID",
            "nil --scene-guid is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--scene", "bistro", "--scene-guid", guid], "may not be combined",
            "--scene + --scene-guid is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--scene", "bistro", "--catalog", fakeCatalog, "--scene-guid", guid], "may not be combined",
            "--scene + --catalog is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--catalog-source", fakeSource], "supplied together",
            "unpaired --catalog-source is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--assets-root", fakeAssets], "supplied together",
            "unpaired --assets-root is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--scene-guid", guid, "--catalog-source", fakeSource, "--assets-root", fakeAssets], "require --catalog",
            "paired source roots without --catalog are rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--allow-scene-save-as"], "require both --catalog-source and --assets-root",
            "--allow-scene-save-as on read-only --catalog is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--allow-prefab-registration"], "require both --catalog-source and --assets-root",
            "--allow-prefab-registration on read-only --catalog is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--project-assets"], "require both --catalog-source and --assets-root",
            "--project-assets on read-only --catalog is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--asset-build-profile", "p.json"], "may not be combined",
            "--catalog + --asset-build-profile is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--catalog", fakeCatalog, "--scene-guid", guid, "--smoke"], "ordinary Editor-owned Runtime launch",
            "--catalog + --smoke is rejected");

        // RuntimeProcess.BuildArguments checks (and RenderDoc relaunch preservation via `with`).
        var sceneLaunch = new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "deferred" };
        var sceneArgs = RuntimeProcess.BuildArguments(sceneLaunch, "session.json");
        Check(sceneArgs.SequenceEqual(["--scene", "bistro", "--render-path", "deferred", "--listen", "0", "--session-file", "session.json", "--parent-window", "99"]),
            "runtime launch: named scene arguments unchanged");

        var dynamicLaunch = new RuntimeLaunch(fakeRuntime, null, 77UL, "work")
        {
            CatalogPath = fakeCatalog,
            SceneGuid = guid,
            CatalogSourcePath = fakeSource,
            AssetsRoot = fakeAssets,
            RenderPath = "deferred",
            ProjectAssets = true,
            AllowPrefabRegistration = true,
        };
        var relaunched = dynamicLaunch with { ParentWindow = 88UL, EnableRenderDoc = true };
        var dynamicArgs = RuntimeProcess.BuildArguments(relaunched, "session2.json");
        Check(dynamicArgs.SequenceEqual([
            "--catalog", fakeCatalog, "--scene-guid", guid, "--catalog-source", fakeSource, "--assets-root", fakeAssets,
            "--render-path", "deferred", "--listen", "0", "--session-file", "session2.json",
            "--project-assets", "--allow-prefab-registration", "--parent-window", "88"
        ]) && relaunched.EnableRenderDoc,
            "runtime launch: dynamic catalog arguments emit cleanly and survive RenderDoc relaunch copy");

        bool rejectedInvalidLaunch = false;
        try { _ = RuntimeProcess.BuildArguments(new RuntimeLaunch(fakeRuntime, null, null, "work") { CatalogPath = fakeCatalog }, "s.json"); }
        catch (ArgumentException) { rejectedInvalidLaunch = true; }
        Check(rejectedInvalidLaunch, "runtime launch: CatalogPath without SceneGuid throws ArgumentException");

        // Spec 0304 R3: --diffuse-gi CLI parsing, Deferred-only validation, and RuntimeProcess.BuildArguments forwarding.
        var surfelCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--render-path", "deferred", "--diffuse-gi", "probe-surfel"]);
        Check(surfelCli.Error is null && surfelCli.Options is { RenderPath: "deferred", DiffuseGiMode: "probe-surfel" },
            "editor cli: --render-path deferred --diffuse-gi probe-surfel parses cleanly");
        var legacyCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--diffuse-gi", "legacy"]);
        Check(legacyCli.Error is null && legacyCli.Options is { DiffuseGiMode: "legacy" },
            "editor cli: --diffuse-gi legacy parses without --render-path");
        ExpectErr(["--runtime", fakeRuntime, "--diffuse-gi", "probe-surfel"], "requires --render-path deferred",
            "--diffuse-gi probe-surfel without --render-path deferred is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "forward", "--diffuse-gi", "probe-hybrid"], "requires --render-path deferred",
            "--diffuse-gi probe-hybrid with --render-path forward is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--diffuse-gi", "invalid"], "accepts legacy, probe-world, probe-hybrid, or probe-surfel",
            "unrecognized --diffuse-gi value is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--diffuse-gi", "probe-surfel", "--smoke"], "requires an Editor-owned Runtime",
            "--diffuse-gi with --smoke is rejected");

        var surfelLaunch = new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "deferred", DiffuseGiMode = "probe-surfel" };
        var surfelArgs = RuntimeProcess.BuildArguments(surfelLaunch, "session.json");
        Check(surfelArgs.SequenceEqual([
            "--scene", "bistro", "--render-path", "deferred", "--diffuse-gi", "probe-surfel",
            "--listen", "0", "--session-file", "session.json", "--parent-window", "99"
        ]), "runtime launch: --diffuse-gi probe-surfel forwarded alongside --render-path deferred");

        bool rejectedBadGiLaunch = false;
        try { _ = RuntimeProcess.BuildArguments(new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "forward", DiffuseGiMode = "probe-surfel" }, "s.json"); }
        catch (ArgumentException) { rejectedBadGiLaunch = true; }
        Check(rejectedBadGiLaunch, "runtime launch: non-legacy DiffuseGiMode without deferred throws ArgumentException");

        // Spec 0317 R3: --specular-gi CLI parsing, Deferred-only validation, and RuntimeProcess.BuildArguments forwarding.
        var specHybridCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--render-path", "deferred", "--specular-gi", "hybrid"]);
        Check(specHybridCli.Error is null && specHybridCli.Options is { RenderPath: "deferred", SpecularGiMode: "hybrid" },
            "editor cli: --render-path deferred --specular-gi hybrid parses cleanly");
        var specOffCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--specular-gi", "off"]);
        Check(specOffCli.Error is null && specOffCli.Options is { SpecularGiMode: "off" },
            "editor cli: --specular-gi off parses without --render-path");
        ExpectErr(["--runtime", fakeRuntime, "--specular-gi", "hybrid"], "requires --render-path deferred",
            "--specular-gi hybrid without --render-path deferred is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "forward", "--specular-gi", "hybrid"], "requires --render-path deferred",
            "--specular-gi hybrid with --render-path forward is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--specular-gi", "invalid"], "accepts off or hybrid",
            "unrecognized --specular-gi value is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--specular-gi", "hybrid", "--smoke"], "requires an Editor-owned Runtime",
            "--specular-gi with --smoke is rejected");

        var specLaunch = new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work")
        {
            RenderPath = "deferred",
            DiffuseGiMode = "probe-surfel",
            SpecularGiMode = "hybrid",
        };
        var specArgs = RuntimeProcess.BuildArguments(specLaunch, "session.json");
        Check(specArgs.SequenceEqual([
            "--scene", "bistro", "--render-path", "deferred", "--diffuse-gi", "probe-surfel", "--specular-gi", "hybrid",
            "--listen", "0", "--session-file", "session.json", "--parent-window", "99"
        ]), "runtime launch: --specular-gi hybrid forwarded alongside --render-path deferred and --diffuse-gi");

        bool rejectedBadSpecLaunch = false;
        try { _ = RuntimeProcess.BuildArguments(new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "forward", SpecularGiMode = "hybrid" }, "s.json"); }
        catch (ArgumentException) { rejectedBadSpecLaunch = true; }
        Check(rejectedBadSpecLaunch, "runtime launch: SpecularGiMode hybrid without deferred throws ArgumentException");

        bool rejectedInvalidSpecLaunch = false;
        try { _ = RuntimeProcess.BuildArguments(new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "deferred", SpecularGiMode = "bogus" }, "s.json"); }
        catch (ArgumentException) { rejectedInvalidSpecLaunch = true; }
        Check(rejectedInvalidSpecLaunch, "runtime launch: invalid SpecularGiMode throws ArgumentException");

        // Spec 0338 R6: --gi-quality CLI parsing, mutual exclusion, Deferred-only validation, and RuntimeProcess forwarding.
        var giMedCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--render-path", "deferred", "--gi-quality", "medium"]);
        Check(giMedCli.Error is null && giMedCli.Options is { RenderPath: "deferred", GiQualityTier: "medium" },
            "editor cli: --render-path deferred --gi-quality medium parses cleanly");
        var giOffCli = Atlantis.Editor.Program.ParseArgs(["--runtime", fakeRuntime, "--gi-quality", "off"]);
        Check(giOffCli.Error is null && giOffCli.Options is { GiQualityTier: "off" },
            "editor cli: --gi-quality off parses without --render-path");
        ExpectErr(["--runtime", fakeRuntime, "--gi-quality", "low"], "requires --render-path deferred",
            "--gi-quality low without --render-path deferred is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "forward", "--gi-quality", "high"], "requires --render-path deferred",
            "--gi-quality high with --render-path forward is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--gi-quality", "ultra"], "accepts off, low, medium, or high",
            "unrecognized --gi-quality value is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--gi-quality", "high", "--diffuse-gi", "probe-surfel"],
            "may not be combined", "--gi-quality with --diffuse-gi is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--gi-quality", "medium", "--specular-gi", "hybrid"],
            "may not be combined", "--gi-quality with --specular-gi is rejected");
        ExpectErr(["--runtime", fakeRuntime, "--render-path", "deferred", "--gi-quality", "high", "--smoke"],
            "requires an Editor-owned Runtime", "--gi-quality with --smoke is rejected");

        var tierLaunch = new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work")
        {
            RenderPath = "deferred",
            GiQualityTier = "medium",
        };
        var tierArgs = RuntimeProcess.BuildArguments(tierLaunch, "session.json");
        Check(tierArgs.SequenceEqual([
            "--scene", "bistro", "--render-path", "deferred", "--gi-quality", "medium",
            "--listen", "0", "--session-file", "session.json", "--parent-window", "99"
        ]), "runtime launch: --gi-quality medium forwarded cleanly");

        bool rejectedTierConflict = false;
        try { _ = RuntimeProcess.BuildArguments(new RuntimeLaunch(fakeRuntime, "bistro", 99UL, "work") { RenderPath = "deferred", GiQualityTier = "high", DiffuseGiMode = "probe-surfel" }, "s.json"); }
        catch (ArgumentException) { rejectedTierConflict = true; }
        Check(rejectedTierConflict, "runtime launch: GiQualityTier combined with DiffuseGiMode throws ArgumentException");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int RunExternalCatalog0194E2E(string runtimePath, string catalogPath, string sceneGuid,
        string catalogSourcePath, string assetsRoot)
    {
        Console.WriteLine($"[0194-ext] Runtime: {runtimePath}");
        Console.WriteLine($"[0194-ext] Catalog: {catalogPath} ({sceneGuid})");
        // 1. Read-only Deferred launch with RenderDoc enabled (verifies RenderDoc capture works on external catalog).
        string roLogPath;
        using (var ro = RuntimeProcess.Start(new(runtimePath, null, null, RuntimeProcess.NewWorkDirectory())
        {
            CatalogPath = catalogPath,
            SceneGuid = sceneGuid,
            RenderPath = "deferred",
            EnableRenderDoc = true,
        }))
        {
            roLogPath = ro.LogPath;
            var info = ro.WaitForSession(TimeSpan.FromSeconds(180));
            using var session = Atlantis.Gameplay.Remote.RemoteSession.Connect(info);
            var assets = session.Assets.ListAssets();
            Check(assets.IsOk && assets.Value.Count > 100, $"external catalog read-only listed {assets.Value?.Count ?? 0} assets");
            var status = session.Control.Status();
            Check(status.Scene.ToString() == sceneGuid, $"external catalog active scene GUID matches ({status.Scene})");
            if (status.RenderDocAttached)
            {
                string prefix = Path.Combine(ro.Launch.WorkDirectory, "ext_bistro_unity");
                var cap = session.Control.CaptureRenderDoc(new Atlantis.Gameplay.RenderDocCaptureRequest(prefix, "Spec 0194 Bistro-Unity", false));
                Check(cap.IsOk && File.Exists(cap.Report!.Path) && new FileInfo(cap.Report.Path).Length > 0,
                    $"external catalog RenderDoc capture succeeded: {(cap.IsOk ? cap.Report!.Path : cap.Error.ToString())}");
            }
            using (var authoringProbe = Atlantis.Gameplay.Remote.RemoteSession.Connect(info))
            {
                bool authoringRefused = false;
                try { _ = authoringProbe.Authoring.Open(); }
                catch (Atlantis.Gameplay.GameplayException) { authoringRefused = true; }
                Check(authoringRefused, "external catalog read-only refuses authoring.open with NoAuthoring");
            }
            ro.CloseMainWindow();
            int? exit = ro.WaitForExit(TimeSpan.FromSeconds(30));
            Check(exit == 0, $"external catalog read-only exited cleanly ({exit})");
        }
        Check(File.ReadAllText(roLogPath).Contains("effective=deferred", StringComparison.Ordinal),
            "external catalog ran on Windows Deferred path");

        // 2. Paired live authoring Deferred launch.
        using (var rw = RuntimeProcess.Start(new(runtimePath, null, null, RuntimeProcess.NewWorkDirectory())
        {
            CatalogPath = catalogPath,
            SceneGuid = sceneGuid,
            CatalogSourcePath = catalogSourcePath,
            AssetsRoot = assetsRoot,
            RenderPath = "deferred",
        }))
        {
            var info = rw.WaitForSession(TimeSpan.FromSeconds(180));
            using var session = Atlantis.Gameplay.Remote.RemoteSession.Connect(info);
            var openErr = session.Authoring.Open();
            var doc = session.Authoring.Document();
            Check(openErr is null && doc is not null && doc.Scene.ToString() == sceneGuid,
                $"external catalog paired authoring opened {doc?.SourcePath ?? "<null>"}");
            rw.CloseMainWindow();
            int? exit = rw.WaitForExit(TimeSpan.FromSeconds(30));
            Check(exit == 0, $"external catalog paired authoring exited cleanly ({exit})");
        }

        Console.WriteLine($"[0194-ext] {s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int RunSavedScene0194E2E(string runtimePath, string checkout, string cmake)
    {
        checkout = SavedSceneWorkspace.CheckoutPath(checkout);
        cmake = SavedSceneWorkspace.CMakePath(cmake);
        const string name = "verify_0194_e2e";
        const string sceneGuid = "19400000-1940-4940-8940-000000000901";
        string savedDir = Path.Combine(checkout, "assets", "scenes", "saved");
        string unitDir = Path.Combine(savedDir, "save_" + name);
        bool createdSavedDir = !Directory.Exists(savedDir);
        string tempRoot = Path.Combine(Path.GetTempPath(), "atl_0194_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        string receiptRoot = Path.Combine(tempRoot, "rcpt");
        string workDir = Path.Combine(tempRoot, "work");
        Directory.CreateDirectory(workDir);
        try
        {
            Directory.CreateDirectory(unitDir);
            string demoSrc = Path.Combine(checkout, "assets", "scenes", "integrated_showcase_demo.scene.txt");
            File.Copy(demoSrc, Path.Combine(unitDir, "scene.scene.txt"), overwrite: true);
            File.WriteAllText(Path.Combine(unitDir, "catalog-source.txt"),
                "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n" +
                $"asset: guid={sceneGuid} type=scene root=assets path=scenes/saved/save_{name}/scene.scene.txt\n");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var workspace = new SavedSceneWorkspace(checkout, cmake, workDir, receiptRoot, retainForWindow: true);
            try
            {
                var input = new SavedSceneInput(name, null);
                var report = workspace.BuildAsync(input, p => Console.WriteLine($"[0194-saved] {p.Phase}: {p.Detail}")).GetAwaiter().GetResult();
                sw.Stop();
                Console.WriteLine($"[0194-saved] Build finished in {sw.Elapsed.TotalSeconds:F1}s: {report.Phase} — {report.Detail}");
                Check(report.Phase == "Succeeded" && report.Result is { Recorded: true }, $"asset-only Saved Scene build succeeded and recorded v3 receipt ({report.Detail})");
                if (report.Result is not { } built) return 1;

                // Confirm zero atlantis_runtime.exe and zero .spv shaders inside the attempt directory!
                var runtimeExes = Directory.EnumerateFiles(built.Directory, "atlantis_runtime.exe", SearchOption.AllDirectories).ToArray();
                var spvFiles = Directory.EnumerateFiles(built.Directory, "*.spv", SearchOption.AllDirectories).ToArray();
                Check(runtimeExes.Length == 0, $"attempt directory contains 0 atlantis_runtime.exe (found {runtimeExes.Length})");
                Check(spvFiles.Length == 0, $"attempt directory contains 0 compiled .spv shaders (found {spvFiles.Length})");
                Check(File.Exists(built.Catalog) && File.Exists(built.CatalogSource) && built.SceneGuid == sceneGuid,
                    "attempt directory contains verified asset_catalog.txt and saved-catalog-source.txt");

                // Confirm a fresh workspace verifies the durable v3 receipt without running CMake.
                var reopened = new SavedSceneWorkspace(checkout, cmake, workDir, receiptRoot, retainForWindow: true);
                try
                {
                    var stored = reopened.CheckStored(input);
                    Check(stored.Build == built, $"fresh workspace verified durable v3 receipt ({stored.Detail})");
                    var here = reopened.CheckHere(input, System.Threading.CancellationToken.None);
                    Check(here.Build == built && here.Identity?.Scene.ToString("D") == sceneGuid,
                        $"CheckHere verified build & identity ({here.Detail})");

                    // Launch parent Runtime via StartHere's exact RuntimeLaunch shape (headless/unembedded window for automation).
                    using var rt = RuntimeProcess.Start(new(runtimePath, null, null, RuntimeProcess.NewWorkDirectory())
                    {
                        CatalogPath = built.Catalog,
                        SceneGuid = built.SceneGuid,
                        CatalogSourcePath = built.CatalogSource,
                        AssetsRoot = Path.Combine(checkout, "assets"),
                    });
                    var info = rt.WaitForSession(TimeSpan.FromSeconds(90));
                    using var session = Atlantis.Gameplay.Remote.RemoteSession.Connect(info);
                    Check(session.Authoring.Open() is null, "parent Runtime opened asset-only saved scene for authoring");
                    var doc = session.Authoring.Document()!;
                    Check(string.Equals(Path.GetFullPath(doc.SourcePath), Path.GetFullPath(Path.Combine(unitDir, "scene.scene.txt")), StringComparison.OrdinalIgnoreCase),
                        $"authoring bound exact saved scene source ({doc.SourcePath})");
                    var nodes = session.Authoring.ListNodes().Value;
                    session.Authoring.Submit(new Atlantis.Gameplay.Authoring.SetNodeName(nodes[0].Node, "SavedScene0194Verified"));
                    Check(session.Authoring.DrainFailures().Count == 0 && session.Authoring.ApplyTracked().IsOk, "saved scene edit applied cleanly");
                    bool settled = false;
                    for (int i = 0; i < 100; ++i)
                    {
                        if (session.Authoring.ApplyStatus().Value?.Request?.State == Atlantis.Gameplay.Authoring.ApplyState.Applied)
                        { settled = true; break; }
                        System.Threading.Thread.Sleep(50);
                    }
                    Check(settled, "saved scene reload settled as Applied");
                    Check(session.Authoring.Save() is null, "saved scene Save succeeded");
                    Check(File.ReadAllText(Path.Combine(unitDir, "scene.scene.txt")).Contains("SavedScene0194Verified", StringComparison.Ordinal),
                        "saved scene source file persisted edit");
                    rt.CloseMainWindow();
                    Check(rt.WaitForExit(TimeSpan.FromSeconds(30)) == 0, "parent Runtime exited cleanly under Fatal VVL");
                }
                finally { reopened.CloseWindowReuse(); }
            }
            finally { workspace.CloseWindowReuse(); }
        }
        finally
        {
            if (Directory.Exists(unitDir)) Directory.Delete(unitDir, recursive: true);
            if (createdSavedDir && Directory.Exists(savedDir) && !Directory.EnumerateFileSystemEntries(savedDir).Any())
                Directory.Delete(savedDir);
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }

        Console.WriteLine($"[0194-saved] {s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }
}
