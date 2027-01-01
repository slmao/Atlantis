using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;
using PulseCorridor.GameLogic;

namespace PulseCorridor.Launcher;

// Standalone zero-Authoring launcher driving PulseCorridorModule via GameHost or deterministic --headless-run (Spec 0372 R1 / M9).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        ulong seed = PulseCorridorSimulation.DefaultSeed;

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "PulseCorridor",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / PulseCorridorSimulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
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
            Console.Error.WriteLine("[PulseCorridor] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    IReadOnlyList<BehaviorIrRunSummary> runs = PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(projectRoot, outDir, seed);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "PulseCorridor", runs }));
                }
                else
                {
                    var mod = new PulseCorridorModule(projectRoot, policy, traceOut, seed);
                    mod.RunHeadlessToCompletion();
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "PulseCorridor", summary = mod.LastSummary }));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[PulseCorridor] Headless run failed: {ex.Message}");
                return 1;
            }
        }

        LoadHostDefaults(projectRoot, hostOpts);
        return GameHost.Run(new PulseCorridorModule(projectRoot, policy, traceOut, seed), hostOpts);
    }

    private static void LoadHostDefaults(string projectRoot, GameHostOptions opts)
    {
        string projJson = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(projJson))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJson));
            if (opts.SceneGuid == default && doc.RootElement.TryGetProperty("entrySceneGuid", out JsonElement sgEl) && AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sg))
                opts.SceneGuid = sg;
        }
        if (string.IsNullOrWhiteSpace(opts.CatalogPath))
        {
            string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
            string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
            opts.CatalogPath = File.Exists(pkgCat) ? pkgCat : devCat;
        }
        if (string.IsNullOrWhiteSpace(opts.ComponentsManifestPath))
        {
            string pkgComp = Path.Combine(projectRoot, "cooked", "scene_components_manifest.json");
            string devComp = Path.Combine(projectRoot, ".atlantis", "cooked", "scene_components_manifest.json");
            if (File.Exists(pkgComp)) opts.ComponentsManifestPath = pkgComp;
            else if (File.Exists(devComp)) opts.ComponentsManifestPath = devComp;
        }
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "assets/scenes/pulsecorridor_level.scene.txt".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
