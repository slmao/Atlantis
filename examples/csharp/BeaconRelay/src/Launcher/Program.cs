using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using BeaconRelay.GameLogic;

namespace BeaconRelay.Launcher;

// Standalone zero-Authoring launcher for Path A prototype 'BeaconRelay' (Spec 0372 R1 / M9).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "BeaconRelay",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / BeaconRelaySimulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (a == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (a == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (a == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (a == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) hostOpts.MaxFrames = mf;
            else if (a == "--no-validation") hostOpts.EnableValidationLayers = false;
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{a}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            Console.Error.WriteLine("[BeaconRelay] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }

        if (headlessRun)
        {
            string outFile = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces", $"{policy}.trace.json");
            var res = BeaconRelaySimulation.RunPolicyAndWriteTrace(projectRoot, policy, outFile);
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "BeaconRelay", policy, result = res }));
            return 0;
        }

        string projJson = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(projJson))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJson));
            if (hostOpts.SceneGuid == default && doc.RootElement.TryGetProperty("entrySceneGuid", out JsonElement sgEl) && AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sg))
                hostOpts.SceneGuid = sg;
        }
        if (string.IsNullOrWhiteSpace(hostOpts.CatalogPath))
        {
            string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
            string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
            hostOpts.CatalogPath = File.Exists(pkgCat) ? pkgCat : devCat;
        }
        return GameHost.Run(new BeaconRelayModule(projectRoot, policy), hostOpts);
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "assets/scenes/beaconrelay_level.scene.txt".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
