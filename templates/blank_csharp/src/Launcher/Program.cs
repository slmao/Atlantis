using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using BlankProject.GameLogic;

namespace BlankProject.Launcher;

// Thin platform host entrypoint driving GameLogic through Atlantis.Engine (Spec 0205 / ADR 0246).
public static class Program
{
    public static int Main(string[] args)
    {
        var options = new GameHostOptions
        {
            ApplicationName = "BlankProject",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            InputActions = GameModule.CreateDefaultInputActions(),
        };

        string? projectRoot = FindProjectRoot();
        if (projectRoot is not null) LoadManifestDefaults(projectRoot, options);

        for (int i = 0; i < args.Length; ++i)
        {
            string arg = args[i];
            if (arg == "--catalog" && i + 1 < args.Length)
            {
                options.CatalogPath = args[++i];
            }
            else if (arg == "--scene-guid" && i + 1 < args.Length)
            {
                if (!AssetGuid.TryParse(args[++i], out AssetGuid parsed))
                {
                    Console.Error.WriteLine($"Invalid --scene-guid: '{args[i]}'");
                    return GameHost.ExitInitOrConfigError;
                }
                options.SceneGuid = parsed;
            }
            else if (arg == "--sdk-root" && i + 1 < args.Length)
            {
                options.SdkRoot = args[++i];
            }
            else if (arg == "--shader-manifest" && i + 1 < args.Length)
            {
                options.ShaderManifestPath = args[++i];
            }
            else if (arg == "--max-frames" && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxFrames) || maxFrames < 0)
                {
                    Console.Error.WriteLine($"Invalid --max-frames: '{args[i]}'");
                    return GameHost.ExitInitOrConfigError;
                }
                options.MaxFrames = maxFrames;
            }
            else if (arg == "--parent-window" && i + 1 < args.Length)
            {
                if (!ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong hwnd))
                {
                    Console.Error.WriteLine($"Invalid --parent-window: '{args[i]}'");
                    return GameHost.ExitInitOrConfigError;
                }
                options.ParentWindowHandle = hwnd;
            }
            else if (arg == "--remote-port" && i + 1 < args.Length)
            {
                if (!ushort.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort port))
                {
                    Console.Error.WriteLine($"Invalid --remote-port: '{args[i]}'");
                    return GameHost.ExitInitOrConfigError;
                }
                options.RemotePort = port;
            }
            else if (arg == "--session-file" && i + 1 < args.Length)
            {
                options.SessionFilePath = args[++i];
            }
            else if (arg == "--record-replay" && i + 1 < args.Length)
            {
                options.RecordReplayPath = args[++i];
            }
            else if (arg == "--replay" && i + 1 < args.Length)
            {
                options.PlaybackReplayPath = args[++i];
            }
            else if (arg == "--timing-json" && i + 1 < args.Length)
            {
                options.TimingReportPath = args[++i];
            }
            else if (arg == "--profile-json" && i + 1 < args.Length)
            {
                options.ProfileReportPath = args[++i];
            }
            else if (arg == "--trace-json" && i + 1 < args.Length)
            {
                options.PlaytestTracePath = args[++i];
            }
            else if (arg == "--fail-on-assertion")
            {
                options.FailOnAssertionFailure = true;
            }
            else if (arg == "--save-dir" && i + 1 < args.Length)
            {
                options.SaveDirectory = args[++i];
            }
            else if (arg == "--components-manifest" && i + 1 < args.Length)
            {
                options.ComponentsManifestPath = args[++i];
            }
            else if (arg == "--input-actions" && i + 1 < args.Length)
            {
                options.InputActions = null;
                options.InputActionsPath = args[++i];
            }
            else if (arg == "--no-validation")
            {
                options.EnableValidationLayers = false;
            }
            else if (arg == "--present-mode" && i + 1 < args.Length)
            {
                string modeArg = args[++i];
                if (string.Equals(modeArg, "fifo", StringComparison.OrdinalIgnoreCase))
                    options.PresentMode = PresentMode.Fifo;
                else if (string.Equals(modeArg, "mailbox", StringComparison.OrdinalIgnoreCase))
                    options.PresentMode = PresentMode.Mailbox;
                else if (string.Equals(modeArg, "immediate", StringComparison.OrdinalIgnoreCase))
                    options.PresentMode = PresentMode.Immediate;
                else
                {
                    Console.Error.WriteLine($"Invalid --present-mode '{modeArg}' (expected fifo, mailbox, or immediate).");
                    return GameHost.ExitInitOrConfigError;
                }
            }
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{arg}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        return GameHost.Run(new GameModule(), options);
    }

    private static string? FindProjectRoot()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "package_manifest.json")) &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "atlantis.project.json")))
        {
            return AppContext.BaseDirectory;
        }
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
        string manifestPath = Path.Combine(projectRoot, "atlantis.project.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
            options.ApplicationName = nameEl.GetString() ?? options.ApplicationName;
        if (root.TryGetProperty("entrySceneGuid", out JsonElement sceneEl) &&
            sceneEl.ValueKind == JsonValueKind.String &&
            AssetGuid.TryParse(sceneEl.GetString(), out AssetGuid sceneGuid))
        {
            options.SceneGuid = sceneGuid;
        }
        string packagedCatalog = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
        string devCatalog = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
        if (File.Exists(packagedCatalog)) options.CatalogPath = packagedCatalog;
        else if (File.Exists(devCatalog)) options.CatalogPath = devCatalog;
        string packagedComponents = Path.Combine(projectRoot, "cooked", "scene_components_manifest.json");
        string devComponents = Path.Combine(projectRoot, ".atlantis", "cooked", "scene_components_manifest.json");
        if (File.Exists(packagedComponents)) options.ComponentsManifestPath = packagedComponents;
        else if (File.Exists(devComponents)) options.ComponentsManifestPath = devComponents;
    }
}
