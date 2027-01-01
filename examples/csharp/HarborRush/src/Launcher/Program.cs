using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;
using HarborRush.GameLogic;

namespace HarborRush.Launcher;

// Standalone zero-Authoring v2 launcher driving live GameHost or offline --headless-run with non-spoofable provenance, resident soak & workload flags (Specs 0376 / 0384).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        bool exitOnComplete = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        string? scheduleOverride = null;
        string? inputStreamPath = null;
        string? workloadReportPath = null;
        string? workloadName = null;
        int soakCycles = 0;
        double soakSeconds = 0.0;
        string? soakReportPath = null;
        ulong seed = HarborRushSimulation.DefaultSeed;
        var captures = new Dictionary<ulong, string>();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "HarborRush",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / HarborRushSimulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
            InputActions = HarborRushModule.CreateDefaultInputActions(),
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
            else if (a == "--schedule" && i + 1 < args.Length) scheduleOverride = args[++i];
            else if (a == "--workload" && i + 1 < args.Length) workloadName = args[++i];
            else if (a == "--input-stream" && i + 1 < args.Length) inputStreamPath = args[++i];
            else if (a == "--workload-report" && i + 1 < args.Length) workloadReportPath = args[++i];
            else if (a == "--soak-cycles" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sc) && sc > 0) soakCycles = sc;
            else if (a == "--soak-seconds" && i + 1 < args.Length && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double ss) && ss > 0.0) soakSeconds = ss;
            else if (a == "--soak-report" && i + 1 < args.Length) soakReportPath = args[++i];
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
            Console.Error.WriteLine("[HarborRush] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }
        if (string.IsNullOrWhiteSpace(scheduleOverride) && !string.IsNullOrWhiteSpace(workloadName))
        {
            string candidate = Path.Combine(projectRoot, "gameplay", "schedules", $"{workloadName}.schedule.json");
            if (!File.Exists(candidate))
            {
                Console.Error.WriteLine($"[HarborRush] Workload schedule not found: '{candidate}'.");
                return GameHost.ExitInitOrConfigError;
            }
            scheduleOverride = candidate;
        }

        int vpW = (int)(hostOpts.HeadlessWidth > 0 ? hostOpts.HeadlessWidth : 1280u);
        int vpH = (int)(hostOpts.HeadlessHeight > 0 ? hostOpts.HeadlessHeight : 720u);

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    if (soakCycles > 0 || soakSeconds > 0.0)
                    {
                        Console.Error.WriteLine("[HarborRush] --soak-cycles/--soak-seconds cannot be combined with --policy all.");
                        return GameHost.ExitInitOrConfigError;
                    }
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectRoot, HarborRushSimulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    var runs = new List<BehaviorIrRunSummary>(ir.Policies.Count);
                    foreach (string pol in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                    {
                        string polTrace = Path.Combine(outDir, $"{pol}.trace.json");
                        string? polWlReport = ResolvePerPolicyWorkloadReportPath(workloadReportPath, pol);
                        var mod = new HarborRushModule(
                            projectRoot, pol, polTrace, seed, "offline_module",
                            false, null, scheduleOverride, inputStreamPath, polWlReport, workloadName, vpW, vpH);
                        mod.RunHeadlessToCompletion();
                        runs.Add(mod.LastSummary ?? throw new InvalidDataException($"Policy '{pol}' produced no summary."));
                    }
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "HarborRush", workload = workloadName ?? "baseline", runs }));
                }
                else
                {
                    var mod = new HarborRushModule(
                        projectRoot, policy, traceOut, seed, "offline_module",
                        false, null, scheduleOverride, inputStreamPath, workloadReportPath, workloadName, vpW, vpH,
                        soakCycles, soakSeconds, soakReportPath);
                    mod.RunHeadlessToCompletion();
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "HarborRush", summary = mod.LastSummary, soakCyclesCompleted = mod.SoakCyclesCompleted }));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[HarborRush] Headless run failed: {ex.Message}");
                return 1;
            }
        }

        if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("[HarborRush] --policy all is only supported with --headless-run.");
            return GameHost.ExitInitOrConfigError;
        }

        LoadHostDefaults(projectRoot, hostOpts);
        string execSource = hostOpts.Headless ? "gamehost_headless" : "gamehost_windowed";
        var liveMod = new HarborRushModule(
            projectRoot, policy, traceOut, seed, execSource, exitOnComplete, captures,
            scheduleOverride, inputStreamPath, workloadReportPath, workloadName, vpW, vpH,
            soakCycles, soakSeconds, soakReportPath);
        return GameHost.Run(liveMod, hostOpts);
    }

    private static string? ResolvePerPolicyWorkloadReportPath(string? basePath, string policy)
    {
        if (string.IsNullOrWhiteSpace(basePath)) return null;
        if (basePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            string dir = Path.GetDirectoryName(basePath) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(basePath);
            return Path.Combine(dir, $"{stem}.{policy}.json");
        }
        return Path.Combine(basePath, $"{policy}.workload.json");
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
                    && File.Exists(Path.Combine(dir.FullName, "assets/scenes/harborrush_level.scene.txt".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
