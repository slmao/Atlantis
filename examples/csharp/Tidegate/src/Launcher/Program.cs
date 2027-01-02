#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;
using Tidegate.GameLogic;

namespace Tidegate.Launcher;

// Standalone zero-Authoring v3 gridAction launcher supporting live GameHost, offline --headless-run,
// --trace-json (atlantis.playtest_trace/1), and --fail-on-assertion (Spec 0394 R6-R7).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        bool exitOnComplete = false;
        string policy = "Interactive";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        string? scheduleOverride = null;
        string? inputStreamPath = null;
        ulong seed = TidegateSimulation.DefaultSeed;
        var captures = new Dictionary<ulong, string>();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Tidegate",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / TidegateSimulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
            InputActions = TidegateModule.CreateDefaultInputActions(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--headless") hostOpts.Headless = true;
            else if (a == "--headless-size" && i + 1 < args.Length && TryParseSize(args[++i], out uint hw, out uint hh))
            {
                hostOpts.HeadlessWidth = hw;
                hostOpts.HeadlessHeight = hh;
            }
            else if (a == "--exit-on-complete") exitOnComplete = true;
            else if (a == "--capture-frame" && i + 1 < args.Length && TryParseCaptureSpec(args[++i], out ulong cTick, out string cPath))
                captures[cTick] = cPath;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--trace-json" && i + 1 < args.Length) hostOpts.PlaytestTracePath = args[++i];
            else if (a == "--fail-on-assertion") hostOpts.FailOnAssertionFailure = true;
            else if (a == "--schedule" && i + 1 < args.Length) scheduleOverride = args[++i];
            else if (a == "--input-stream" && i + 1 < args.Length) inputStreamPath = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
            else if (a == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (a == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (a == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (a == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (a == "--replay" && i + 1 < args.Length) hostOpts.PlaybackReplayPath = args[++i];
            else if (a == "--timing-json" && i + 1 < args.Length) hostOpts.TimingReportPath = args[++i];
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
            Console.Error.WriteLine("[Tidegate] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }

        LoadHostDefaults(projectRoot, hostOpts);

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectRoot, TidegateSimulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    var runs = new List<BehaviorIrRunSummary>(ir.Policies.Count);
                    var combinedTrace = new PlaytestTrace();
                    ulong totalTicksSum = 0UL;
                    foreach (string pol in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                    {
                        string polTrace = Path.Combine(outDir, $"{pol}.trace.json");
                        var mod = new TidegateModule(projectRoot, pol, polTrace, seed, "offline_module", false, null, scheduleOverride, inputStreamPath);
                        mod.RunHeadlessToCompletion(combinedTrace);
                        runs.Add(mod.LastSummary ?? throw new InvalidDataException($"Policy '{pol}' produced no summary."));
                        totalTicksSum += mod.LastSummary.TotalTicks;
                    }
                    int exitCode = hostOpts.FailOnAssertionFailure && combinedTrace.FailedAssertionCount > 0 ? GameHost.ExitGameplayError : GameHost.ExitOk;
                    if (!string.IsNullOrWhiteSpace(hostOpts.PlaytestTracePath))
                        combinedTrace.BuildReport(hostOpts.ApplicationName, hostOpts.SceneGuid, totalTicksSum, exitCode).Save(hostOpts.PlaytestTracePath!);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = exitCode == 0, prototype = "Tidegate", runs, failedAssertions = combinedTrace.FailedAssertionCount }));
                    return exitCode;
                }
                else
                {
                    var playtestTrace = new PlaytestTrace();
                    var mod = new TidegateModule(projectRoot, policy, traceOut, seed, "offline_module", false, null, scheduleOverride, inputStreamPath);
                    mod.RunHeadlessToCompletion(playtestTrace);
                    int exitCode = hostOpts.FailOnAssertionFailure && playtestTrace.FailedAssertionCount > 0 ? GameHost.ExitGameplayError : GameHost.ExitOk;
                    if (!string.IsNullOrWhiteSpace(hostOpts.PlaytestTracePath))
                        playtestTrace.BuildReport(hostOpts.ApplicationName, hostOpts.SceneGuid, mod.LastSummary?.TotalTicks ?? 0UL, exitCode).Save(hostOpts.PlaytestTracePath!);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = exitCode == 0, prototype = "Tidegate", summary = mod.LastSummary, failedAssertions = playtestTrace.FailedAssertionCount }));
                    return exitCode;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Tidegate] Headless run failed: {ex.Message}");
                return GameHost.ExitGameplayError;
            }
        }

        if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("[Tidegate] --policy all is only supported with --headless-run.");
            return GameHost.ExitInitOrConfigError;
        }

        string execSource = hostOpts.Headless ? "gamehost_headless" : "gamehost_windowed";
        var liveMod = new TidegateModule(projectRoot, policy, traceOut, seed, execSource, exitOnComplete, captures, scheduleOverride, inputStreamPath);
        return GameHost.Run(liveMod, hostOpts);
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
        string localShaderManifest = Path.Combine(projectRoot, "shaders", "shader_manifest.json");
        if (string.IsNullOrWhiteSpace(opts.ShaderManifestPath) && File.Exists(localShaderManifest))
            opts.ShaderManifestPath = localShaderManifest;
        if (string.IsNullOrWhiteSpace(opts.SdkRoot) && File.Exists(localShaderManifest))
            opts.SdkRoot = projectRoot;
        string envArt = Path.Combine(projectRoot, "assets", "default_environment.aenv");
        string envMeta = Path.Combine(projectRoot, "assets", "default_environment.aenv.meta");
        if (string.IsNullOrWhiteSpace(opts.DefaultEnvironmentPath) && File.Exists(envArt) && File.Exists(envMeta))
        {
            opts.DefaultEnvironmentPath = envArt;
            opts.DefaultEnvironmentMetaPath = envMeta;
        }
    }

    private static bool TryParseSize(string text, out uint w, out uint h)
    {
        w = 0; h = 0;
        int sep = text.IndexOf('x');
        if (sep <= 0) sep = text.IndexOf('X');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        return uint.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out w)
            && uint.TryParse(text[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
    }

    private static bool TryParseCaptureSpec(string text, out ulong tick, out string outPath)
    {
        tick = 0; outPath = "";
        int sep = text.IndexOf(':');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        if (!ulong.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out tick)) return false;
        outPath = text[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(outPath);
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "assets/scenes/tidegate_level.scene.txt".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
