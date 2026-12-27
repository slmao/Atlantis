using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Tidefront.GameLogic;

namespace Tidefront.Launcher;

// Standalone Windows launcher driving TidefrontModule with strict artifact loading and provenance output.
public static class Program
{
    public static int Main(string[] args)
    {
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Tidefront",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = TidefrontLevel.FixedDeltaTime,
            InputActions = TidefrontModule.CreateDefaultInputActions(),
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };

        string? projectRoot = FindProjectRoot();
        string wavePath = string.Empty;
        string protectionPath = string.Empty;
        string sceneSourcePath = string.Empty;
        string componentsSourcePath = string.Empty;
        string modeLabel = "live";
        if (projectRoot is not null)
        {
            LoadManifestDefaults(projectRoot, hostOpts, out wavePath, out protectionPath, out sceneSourcePath, out componentsSourcePath, out modeLabel);
        }

        var policy = TidefrontPolicyKind.OpenLoopReplay;
        ulong seed = 20261227UL;
        string? provenanceOut = null;
        string? traceOut = null;
        string? windowTimingOut = null;
        string? captureDir = null;
        List<ulong>? captureTicks = null;

        for (int i = 0; i < args.Length; ++i)
        {
            string arg = args[i];
            if (arg == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (arg == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (arg == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (arg == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (arg == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) hostOpts.MaxFrames = mf;
            else if (arg == "--replay" && i + 1 < args.Length) hostOpts.PlaybackReplayPath = args[++i];
            else if (arg == "--timing-json" && i + 1 < args.Length) hostOpts.TimingReportPath = args[++i];
            else if (arg == "--save-dir" && i + 1 < args.Length) hostOpts.SaveDirectory = args[++i];
            else if (arg == "--components-manifest" && i + 1 < args.Length) hostOpts.ComponentsManifestPath = args[++i];
            else if (arg == "--waves" && i + 1 < args.Length) wavePath = args[++i];
            else if (arg == "--protection" && i + 1 < args.Length) protectionPath = args[++i];
            else if (arg == "--scene-source" && i + 1 < args.Length) sceneSourcePath = args[++i];
            else if (arg == "--policy" && i + 1 < args.Length && Enum.TryParse(args[++i], ignoreCase: true, out TidefrontPolicyKind pk)) policy = pk;
            else if (arg == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
            else if (arg == "--provenance-out" && i + 1 < args.Length) provenanceOut = args[++i];
            else if (arg == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (arg == "--window-timing-out" && i + 1 < args.Length) windowTimingOut = args[++i];
            else if (arg == "--capture-dir" && i + 1 < args.Length) captureDir = args[++i];
            else if (arg == "--capture-ticks" && i + 1 < args.Length) captureTicks = ParseTicks(args[++i]);
            else if (arg == "--mode" && i + 1 < args.Length) modeLabel = args[++i];
            else if (arg == "--present-mode" && i + 1 < args.Length && Enum.TryParse(args[++i], ignoreCase: true, out PresentMode pm)) hostOpts.PresentMode = pm;
            else if (arg == "--no-validation") hostOpts.EnableValidationLayers = false;
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{arg}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        // Fail fast before opening Vulkan if wave or protection files are missing or malformed.
        try
        {
            _ = TidefrontWaveSchedule.LoadStrict(wavePath);
            _ = TidefrontProtectionPolicy.LoadStrict(protectionPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Tidefront] Artifact load failed: {ex.Message}");
            return GameHost.ExitInitOrConfigError;
        }

        var module = new TidefrontModule(new TidefrontRunConfig
        {
            WaveFilePath = wavePath,
            ProtectionFilePath = protectionPath,
            SceneSourcePath = sceneSourcePath,
            ComponentsSourcePath = componentsSourcePath,
            HostModeLabel = modeLabel,
            Policy = policy,
            RngSeed = seed,
            RecordSemanticTrace = !string.IsNullOrWhiteSpace(traceOut),
            RecordWindowTiming = !string.IsNullOrWhiteSpace(windowTimingOut),
            ProvenanceOutPath = provenanceOut,
            SemanticTraceOutPath = traceOut,
            WindowTimingOutPath = windowTimingOut,
            CaptureDir = captureDir,
            CaptureTicks = captureTicks,
        });

        return GameHost.Run(module, hostOpts);
    }

    private static List<ulong> ParseTicks(string csv)
    {
        var list = new List<ulong>();
        foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            list.Add(ulong.Parse(part, CultureInfo.InvariantCulture));
        list.Sort();
        return list;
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

    private static void LoadManifestDefaults(
        string projectRoot,
        GameHostOptions options,
        out string wavePath,
        out string protectionPath,
        out string sceneSourcePath,
        out string componentsSourcePath,
        out string modeLabel)
    {
        bool isPackaged = File.Exists(Path.Combine(projectRoot, "package_manifest.json"));
        modeLabel = isPackaged ? "published" : "live";
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(projectRoot, "atlantis.project.json")));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
            options.ApplicationName = nameEl.GetString() ?? options.ApplicationName;
        if (root.TryGetProperty("entrySceneGuid", out JsonElement sceneEl) && AssetGuid.TryParse(sceneEl.GetString(), out AssetGuid sg))
            options.SceneGuid = sg;

        string packagedCatalog = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
        string devCatalog = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
        if (File.Exists(packagedCatalog)) options.CatalogPath = packagedCatalog;
        else if (File.Exists(devCatalog)) options.CatalogPath = devCatalog;

        string packagedComp = Path.Combine(projectRoot, "cooked", "scene_components_manifest.json");
        string devComp = Path.Combine(projectRoot, ".atlantis", "cooked", "scene_components_manifest.json");
        if (File.Exists(packagedComp)) options.ComponentsManifestPath = packagedComp;
        else if (File.Exists(devComp)) options.ComponentsManifestPath = devComp;

        wavePath = Path.Combine(projectRoot, "gameplay", "waves", "baseline.waves.json");
        protectionPath = Path.Combine(projectRoot, "gameplay", "protection", "baseline.protection.json");
        sceneSourcePath = Path.Combine(projectRoot, "assets", "scenes", "tidefront_level.scene.txt");
        componentsSourcePath = Path.Combine(projectRoot, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json");
    }
}
