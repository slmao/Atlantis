using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using RpgInventory.GameLogic;

namespace RpgInventory.Launcher;

// Standalone Windows launcher driving RpgInventoryModule through Atlantis.Engine (Spec 0267 R1/R4).
public static class Program
{
    public static int Main(string[] args)
    {
        var options = new GameHostOptions
        {
            ApplicationName = "RpgInventory",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            InputActions = RpgInventoryModule.CreateDefaultInputActions(),
        };

        string? projectRoot = FindProjectRoot();
        if (projectRoot is not null) LoadManifestDefaults(projectRoot, options);

        RpgDatasetPreset preset = RpgDatasetPreset.Full1000;
        for (int i = 0; i < args.Length; ++i)
        {
            string arg = args[i];
            if (arg == "--catalog" && i + 1 < args.Length) options.CatalogPath = args[++i];
            else if (arg == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid parsed)) options.SceneGuid = parsed;
            else if (arg == "--sdk-root" && i + 1 < args.Length) options.SdkRoot = args[++i];
            else if (arg == "--shader-manifest" && i + 1 < args.Length) options.ShaderManifestPath = args[++i];
            else if (arg == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) options.MaxFrames = mf;
            else if (arg == "--preset" && i + 1 < args.Length && Enum.TryParse(args[++i], ignoreCase: true, out RpgDatasetPreset p)) preset = p;
            else if (arg == "--no-validation") options.EnableValidationLayers = false;
        }

        return GameHost.Run(new RpgInventoryModule(initialPreset: preset), options);
    }

    private static string? FindProjectRoot()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "package_manifest.json")) &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "atlantis.project.json")))
            return AppContext.BaseDirectory;
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))) return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static void LoadManifestDefaults(string projectRoot, GameHostOptions options)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(projectRoot, "atlantis.project.json")));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String)
            options.ApplicationName = n.GetString() ?? options.ApplicationName;
        if (root.TryGetProperty("entrySceneGuid", out JsonElement sg) && sg.ValueKind == JsonValueKind.String && AssetGuid.TryParse(sg.GetString(), out AssetGuid guid))
            options.SceneGuid = guid;
        string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
        string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
        if (File.Exists(pkgCat)) options.CatalogPath = pkgCat;
        else if (File.Exists(devCat)) options.CatalogPath = devCat;
    }
}
