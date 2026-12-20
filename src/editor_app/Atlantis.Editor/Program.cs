// Spec 0064 Phase 1 (Plan 0064 P4, P5): Atlantis Editor App's entry point.
//
//   Atlantis.Editor [--runtime <atlantis_runtime.exe>] [--scene <name>]
//       The editor shell, embedding the Runtime's Viewport (V-a, route R-a).
//   Atlantis.Editor --smoke [--runtime <exe>] [--scene <name>] [--out <file>]
//   Atlantis.Editor --measure-edit [--runtime <exe>] [--scene <name>] [--out <file>]
//       Plan 0068 M4's edit measurement (headless, measurement-only): Gizmo drags through the editor's own controller and
//       preview path, release -> Applied, an Inspector commit -> Applied, and the Hierarchy's open time.
//       Headless: starts the Runtime without embedding, connects, lists the
//       entities, sets and clears a camera (checking the frame's view), and
//       ray-casts; exit 0 when every check passed.
//   Atlantis.Editor --measure-frames <n> --session <session file> [--out <file>]
//       Attaches to a running Runtime and samples n frame times (P5 U1's
//       standalone baseline, measured as the shell measures embedded).
//   Atlantis.Editor --measure-drag [--runtime <exe>] [--scene <name>] [--attach <session file>]
//                   [--drive <n> [--settle <s>] [--exit-after]]
//       Plan 0066 M1's input investigation (measurement-only): Shift + left
//       drag moves the selected entity in the view plane, timed; --attach
//       drives an already running, unembedded Runtime (the no-attachment
//       control); --drive replays n protocol drags with real OS input (it
//       takes over the mouse), --settle seconds after connecting (default 5),
//       and writes drag-report.json beside editor.log.
//   Atlantis.Editor --measure-overlay [--runtime <exe>] [--scene <name>] [--viewport WxH] [--pick-ndc x,y | --entity <guid>]
//                   [--sends <n>] [--phases <pairs>] [--phase-seconds <s>] [--settle <s>] [--exit-after]
//       Plan 0066 M6's overlay measurement (measurement-only;
//       OverlayMeasurement.cs): the Viewport sized (else maximized), the entity
//       under pick-ndc (default the centre) picked from the scene camera, or
//       the --entity given; the overlay's send-to-frame latency while orbiting
//       (n sends, default 50) and the first send's, then phases without and
//       with it for an external GPU-utilisation sampler; writes
//       overlay-report.json beside editor.log.
//
// --runtime defaults to ATLANTIS_RUNTIME; --scene defaults to the Runtime's
// own default scene, integrated_showcase_demo (src/runtime/cli.h).
using System;
using System.IO;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Atlantis.Editor;

public static class Program
{
    internal sealed record ParsedArgs(
        EditorOptions? Options,
        string? Error,
        string? OutPath = null,
        string? SessionPath = null,
        int MeasureFrames = 0,
        bool Smoke = false,
        bool MeasureEdit = false,
        string SceneName = "integrated_showcase_demo",
        string RuntimePath = "",
        bool UiMode = false,
        bool UiSmoke = false,
        bool UiListen = false,
        string? UiFilePath = null,
        string? UiSessionPath = null,
        string? UiProjectRoot = null);

    internal static ParsedArgs ParseArgs(string[] args, string? defaultRuntime = null, string? processPath = null)
    {
        string? runtime = defaultRuntime;
        string? explicitRuntime = null;
        string? projectArg = null;
        string? projectCliArg = null;
        string scene = "integrated_showcase_demo";
        bool sceneExplicit = false;
        string? catalog = null, sceneGuid = null, catalogSource = null, assetsRoot = null;
        string? outPath = null;
        string? sessionPath = null;
        string? assetBuildProfile = null, assetGeneration = null;
        string? renderPath = null;
        string? savedCheckout = null, savedCMake = null;
        int measureFrames = 0;
        bool allowSceneSaveAs = false;
        bool allowPrefabRegistration = false;
        bool projectAssets = false;
        bool enableRenderDoc = false;
        bool smoke = false;
        bool measureEdit = false;
        bool measureDrag = false;
        bool uiMode = false;
        bool uiSmoke = false;
        bool uiListen = false;
        string? uiFile = null;
        string? uiSessionPath = null;
        string? attach = null;
        int drive = 0;
        bool exitAfter = false;
        int settle = 5;
        bool measureOverlay = false;
        int sends = 50;
        int phasePairs = 3;
        double phaseSeconds = 15.0;
        (float X, float Y) pickNdc = (0.0f, 0.0f);
        (int Width, int Height)? viewport = null;
        Atlantis.Gameplay.EntityGuid? overlayEntity = null;
        ParsedArgs Err(string why) => new(null, why);
        for (int i = 0; i < args.Length; ++i)
        {
            string arg = args[i];
            string? TryNext() => i + 1 < args.Length ? args[++i] : null;
            string Next() => TryNext() ?? throw new ArgumentException(arg + " requires a value");
            switch (arg)
            {
                case "--runtime": explicitRuntime = runtime = Next(); break;
                case "--project":
                    if (projectArg is not null) return Err("--project supplied more than once");
                    if (TryNext() is not { Length: > 0 } projVal || projVal.StartsWith("--", StringComparison.Ordinal))
                        return Err("--project requires a directory or atlantis.project.json path");
                    projectArg = projVal;
                    break;
                case "--project-cli":
                    if (projectCliArg is not null) return Err("--project-cli supplied more than once");
                    if (TryNext() is not { Length: > 0 } cliVal || cliVal.StartsWith("--", StringComparison.Ordinal))
                        return Err("--project-cli requires a path");
                    projectCliArg = cliVal;
                    break;
                case "--scene":
                    if (sceneExplicit) return Err("--scene supplied more than once");
                    if (TryNext() is not { Length: > 0 } sceneVal) return Err("--scene requires a value");
                    scene = sceneVal;
                    sceneExplicit = true;
                    break;
                case "--catalog":
                    if (catalog is not null) return Err("--catalog supplied more than once");
                    if (TryNext() is not { Length: > 0 } catVal || catVal.StartsWith("--", StringComparison.Ordinal))
                        return Err("--catalog requires a path");
                    catalog = catVal;
                    break;
                case "--scene-guid":
                    if (sceneGuid is not null) return Err("--scene-guid supplied more than once");
                    if (TryNext() is not { Length: > 0 } guidVal ||
                        !Atlantis.Gameplay.AssetGuid.TryParse(guidVal, out var parsedSceneGuid) || parsedSceneGuid.IsNil)
                        return Err("--scene-guid requires a non-nil canonical GUID");
                    sceneGuid = parsedSceneGuid.ToString();
                    break;
                case "--catalog-source":
                    if (catalogSource is not null) return Err("--catalog-source supplied more than once");
                    if (TryNext() is not { Length: > 0 } srcVal || srcVal.StartsWith("--", StringComparison.Ordinal))
                        return Err("--catalog-source requires a path");
                    catalogSource = srcVal;
                    break;
                case "--assets-root":
                    if (assetsRoot is not null) return Err("--assets-root supplied more than once");
                    if (TryNext() is not { Length: > 0 } rootVal || rootVal.StartsWith("--", StringComparison.Ordinal))
                        return Err("--assets-root requires a directory path");
                    assetsRoot = rootVal;
                    break;
                case "--render-path":
                    if (renderPath is not null || i + 1 >= args.Length) return Err("--render-path accepts one value");
                    renderPath = Next();
                    if (renderPath is not ("forward" or "deferred")) return Err("--render-path accepts forward or deferred");
                    break;
                case "--allow-scene-save-as": allowSceneSaveAs = true; break;
                case "--project-assets": projectAssets = true; break;
                case "--allow-prefab-registration": allowPrefabRegistration = true; break;
                case "--renderdoc": enableRenderDoc = true; break;
                case "--saved-scene-checkout": savedCheckout = Next(); break;
                case "--saved-scene-cmake": savedCMake = Next(); break;
                case "--asset-build-profile": assetBuildProfile = Next(); break;
                case "--asset-generation": assetGeneration = Next(); break;
                case "--out": outPath = Next(); break;
                case "--session": sessionPath = Next(); break;
                case "--measure-frames": measureFrames = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--smoke": smoke = true; break;
                case "--measure-edit": measureEdit = true; break;
                case "--measure-drag": measureDrag = true; break;
                case "--attach": attach = Next(); break;
                case "--drive": drive = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--exit-after": exitAfter = true; break;
                case "--settle": settle = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--measure-overlay": measureOverlay = true; break;
                case "--sends": sends = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--phases": phasePairs = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--phase-seconds": phaseSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--pick-ndc":
                {
                    string[] xy = Next().Split(',');
                    pickNdc = (float.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture),
                               float.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture));
                    break;
                }
                case "--entity": overlayEntity = Atlantis.Gameplay.EntityGuid.Parse(Next()); break;
                case "--viewport":
                {
                    string[] wh = Next().ToLowerInvariant().Split('x');
                    viewport = (int.Parse(wh[0], System.Globalization.CultureInfo.InvariantCulture),
                                int.Parse(wh[1], System.Globalization.CultureInfo.InvariantCulture));
                    break;
                }
                case "--ui":
                    uiMode = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        uiFile = args[++i];
                    break;
                case "--ui-listen":
                    uiListen = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        uiSessionPath = args[++i];
                    break;
                case "--ui-smoke":
                    uiMode = true;
                    uiSmoke = true;
                    break;
                default: return Err("unknown argument " + arg);
            }
        }

        if (uiMode)
        {
            string? uiProjectRoot = projectArg is null ? null : Path.GetFullPath(File.Exists(projectArg) ? Path.GetDirectoryName(projectArg)! : projectArg);
            return new(null, null, outPath, sessionPath, 0, false, false, scene, "",
                UiMode: true, UiSmoke: uiSmoke, UiListen: uiListen,
                UiFilePath: uiFile is null ? null : Path.GetFullPath(uiFile),
                UiSessionPath: uiSessionPath is null ? null : Path.GetFullPath(uiSessionPath),
                UiProjectRoot: uiProjectRoot);
        }

        bool hasDynamicCatalog = catalog is not null || sceneGuid is not null || catalogSource is not null || assetsRoot is not null;
        if (projectCliArg is not null && projectArg is null)
            return Err("--project-cli requires --project");
        StandaloneProjectManifest? projectManifest = null;
        string? resolvedProjectCli = null;
        if (projectArg is not null)
        {
            if (sceneExplicit || hasDynamicCatalog || assetBuildProfile is not null || assetGeneration is not null ||
                savedCheckout is not null || savedCMake is not null || attach is not null ||
                smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0)
            {
                return Err("--project may not be combined with --scene, --catalog, --scene-guid, --saved-scene-*, --asset-build-profile, or diagnostic modes");
            }
            if (!StandaloneProjectManifest.TryLoad(projectArg, out projectManifest, out string? manifestError))
                return Err(manifestError ?? "invalid --project manifest");
            var (resolvedRuntime, resolvedCli) = StandaloneProjectManifest.ResolveSiblingTools(
                explicitRuntime, defaultRuntime, projectCliArg, processPath);
            runtime = resolvedRuntime;
            resolvedProjectCli = resolvedCli;
            catalog = projectManifest!.CookedCatalogPath;
            sceneGuid = projectManifest.EntrySceneGuid.ToString();
            catalogSource = projectManifest.CatalogSourcePath;
            assetsRoot = projectManifest.AssetsRootPath;
        }
        if (sceneExplicit && (sceneGuid is not null || catalog is not null))
            return Err("--scene may not be combined with --scene-guid or --catalog");
        if (catalog is not null && sceneGuid is null)
            return Err("--catalog requires --scene-guid");
        if ((catalogSource is not null) != (assetsRoot is not null))
            return Err("--catalog-source and --assets-root must be supplied together");
        if ((catalogSource is not null || assetsRoot is not null) && catalog is null)
            return Err("--catalog-source and --assets-root require --catalog");
        if (hasDynamicCatalog && (attach is not null || smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--catalog and --scene-guid require an ordinary Editor-owned Runtime launch");
        if (catalog is not null && (assetBuildProfile is not null || assetGeneration is not null))
            return Err("--catalog may not be combined with --asset-build-profile or --asset-generation");
        if (catalog is not null && catalogSource is null && (allowSceneSaveAs || allowPrefabRegistration || projectAssets))
            return Err("--allow-scene-save-as, --allow-prefab-registration and --project-assets with --catalog require both --catalog-source and --assets-root");

        if (renderPath is not null && (attach is not null || smoke || measureEdit || measureFrames > 0))
            return Err("--render-path requires an Editor-owned Runtime");
        if (assetGeneration is not null && (assetBuildProfile is null ||
            !Atlantis.Gameplay.AssetGuid.TryParse(assetGeneration, out var generation) || generation.IsNil))
            return Err("--asset-generation requires a canonical GUID and --asset-build-profile");
        if (assetBuildProfile is not null && (smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--asset-build-profile is for the ordinary editor launch");
        if (allowSceneSaveAs && (smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--allow-scene-save-as is for the ordinary editor launch");
        if (projectAssets && (attach is not null || smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--project-assets requires an ordinary Editor-owned Runtime.");
        if (allowPrefabRegistration && (attach is not null || smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--allow-prefab-registration requires an ordinary owned Runtime launch");
        if (enableRenderDoc && (attach is not null || smoke || measureEdit || measureDrag || measureOverlay || measureFrames > 0))
            return Err("--renderdoc requires an ordinary Editor-owned Runtime launch");
        if (savedCheckout is not null || savedCMake is not null)
        {
            if (savedCheckout is null || savedCMake is null)
                return Err("saved scene builds require both --saved-scene-checkout and --saved-scene-cmake");
            if (!OperatingSystem.IsWindows() || smoke || measureEdit || measureDrag || measureOverlay ||
                measureFrames > 0 || attach is not null || scene == "saved_scene" || catalog is not null)
                return Err("saved scene builds require the ordinary Windows launcher on a scene other than saved_scene or --catalog");
            if (!string.Equals(Path.GetFileNameWithoutExtension(processPath), "Atlantis.Editor", StringComparison.OrdinalIgnoreCase))
                return Err("saved scene builds require the Atlantis.Editor.exe apphost");
            try
            {
                savedCheckout = SavedSceneWorkspace.CheckoutPath(savedCheckout);
                savedCMake = SavedSceneWorkspace.CMakePath(savedCMake);
            }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { return Err(e.Message); }
        }
        if (measureFrames > 0)
        {
            if (sessionPath is null) return Err("--measure-frames needs --session <session file>");
            return new(null, null, outPath, sessionPath, measureFrames);
        }
        if ((attach is not null || drive > 0) && !measureDrag) return Err("--attach and --drive need --measure-drag");
        if (exitAfter && !measureDrag && !measureOverlay) return Err("--exit-after needs --measure-drag or --measure-overlay");
        if (measureDrag && measureOverlay) return Err("--measure-drag and --measure-overlay are separate runs");
        if (attach is null && runtime is null) return Err("pass --runtime <atlantis_runtime.exe> or set ATLANTIS_RUNTIME");
        runtime = runtime is null ? "" : Path.GetFullPath(runtime);
        if (smoke || measureEdit) return new(null, null, outPath, sessionPath, 0, smoke, measureEdit, scene, runtime);

        var options = new EditorOptions(runtime, sceneGuid is null ? scene : null)
        {
            CatalogPath = catalog is null ? null : Path.GetFullPath(catalog),
            SceneGuid = sceneGuid,
            CatalogSourcePath = catalogSource is null ? null : Path.GetFullPath(catalogSource),
            AssetsRoot = assetsRoot is null ? null : Path.GetFullPath(assetsRoot),
            ProjectManifest = projectManifest,
            ProjectCliPath = resolvedProjectCli,
            RenderPath = renderPath,
            AssetBuildProfile = assetBuildProfile is null ? null : Path.GetFullPath(assetBuildProfile),
            AssetGeneration = assetGeneration,
            AllowSceneSaveAs = allowSceneSaveAs,
            AllowPrefabRegistration = allowPrefabRegistration,
            ProjectAssets = projectAssets,
            EnableRenderDoc = enableRenderDoc,
            SavedSceneCheckout = savedCheckout,
            SavedSceneCMake = savedCMake,
            SavedSceneAppHost = savedCheckout is null ? null : processPath,
            MeasureDrag = measureDrag,
            AttachSession = attach is null ? null : Path.GetFullPath(attach),
            DriveDrags = drive,
            ExitAfterDrive = exitAfter,
            SettleSeconds = settle,
            MeasureOverlay = measureOverlay,
            OverlaySends = sends,
            OverlayPhasePairs = phasePairs,
            OverlayPhaseSeconds = phaseSeconds,
            PickNdc = pickNdc,
            OverlayEntity = overlayEntity,
            ViewportSize = viewport,
        };
        return new(options, null, outPath, sessionPath, 0, false, false, scene, runtime);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        ParsedArgs parsed;
        try
        {
            parsed = ParseArgs(args, Environment.GetEnvironmentVariable("ATLANTIS_RUNTIME"), Environment.ProcessPath);
        }
        catch (ArgumentException e)
        {
            return Usage(e.Message);
        }
        if (parsed.Error is string error) return Usage(error);
        if (parsed.MeasureFrames > 0)
        {
            using RemoteSession session = RemoteSession.Connect(SessionFile.Read(parsed.SessionPath!));
            FrameTimes times = FrameSampler.Measure(session.Control, parsed.MeasureFrames,
                                                    Path.Combine(Path.GetTempPath(), "atlantis_editor_measure.png"));
            return Write(parsed.OutPath, times.ToJson()) ? 0 : 1;
        }
        if (parsed.Smoke) return Smoke.Run(parsed.RuntimePath, parsed.SceneName, parsed.OutPath);
        if (parsed.MeasureEdit) return EditMeasurement.Run(parsed.RuntimePath, parsed.SceneName, parsed.OutPath);  // Plan 0068 M4 (P6)
        if (parsed.UiMode)
        {
            return AppBuilder.Configure(() => new UiEditorApplication(parsed.UiFilePath, parsed.UiProjectRoot, parsed.UiListen, parsed.UiSessionPath, parsed.UiSmoke))
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }

        return AppBuilder.Configure(() => new EditorApplication(parsed.Options!))
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }

    private static int Usage(string why)
    {
        Console.Error.WriteLine("Atlantis.Editor: " + why);
        Console.Error.WriteLine(
            "usage: Atlantis.Editor [--project <dir-or-manifest> [--project-cli <exe>]] [--runtime <exe>]\n" +
            "                       [--scene <name> | --scene-guid <guid> | --catalog <path> --scene-guid <guid> [--catalog-source <path> --assets-root <dir>]]\n" +
            "                       [--render-path forward|deferred] [--renderdoc] [--asset-build-profile <file> [--asset-generation <guid>]] [--allow-scene-save-as]\n" +
            "                       [--saved-scene-checkout <absolute path> --saved-scene-cmake <absolute exe>]\n" +
            "       Atlantis.Editor --smoke [--runtime <exe>] [--scene <name>] [--out <file>]\n" +
            "       Atlantis.Editor --measure-edit [--runtime <exe>] [--scene <name>] [--out <file>]\n" +
            "       Atlantis.Editor --measure-frames <n> --session <session file> [--out <file>]\n" +
            "       Atlantis.Editor --measure-drag [--runtime <exe>] [--scene <name>] [--attach <session file>] [--drive <n> [--settle <s>] [--exit-after]]\n" +
            "       Atlantis.Editor --measure-overlay [--runtime <exe>] [--scene <name>] [--viewport WxH] [--pick-ndc x,y | --entity <guid>]\n" +
            "                       [--sends <n>] [--phases <pairs>] [--phase-seconds <s>] [--settle <s>] [--exit-after]");
        return 2;
    }

    internal static bool Write(string? path, string text)
    {
        if (path is null)
        {
            Console.Out.WriteLine(text);
            return true;
        }
        File.WriteAllText(path, text + "\n");
        return true;
    }
}

public sealed class EditorApplication : Application
{
    private readonly EditorOptions _options;

    public EditorApplication(EditorOptions options) => _options = options;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        EditorVisuals.Install(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new MainWindow(_options);
        base.OnFrameworkInitializationCompleted();
    }
}

// Standalone Avalonia entry for --ui and --ui-smoke without requiring a 3D Vulkan runtime (Spec 0241 R4).
public sealed class UiEditorApplication : Application
{
    private readonly string? _filePath;
    private readonly string? _projectRoot;
    private readonly bool _listen;
    private readonly string? _sessionPath;
    private readonly bool _smoke;

    public UiEditorApplication(string? filePath, string? projectRoot, bool listen, string? sessionPath, bool smoke)
    {
        _filePath = filePath;
        _projectRoot = projectRoot;
        _listen = listen;
        _sessionPath = sessionPath;
        _smoke = smoke;
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        EditorVisuals.Install(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var workspace = new UiEditorWorkspaceModel();
            if (Atlantis.Ui.Core.UiProjectDiscovery.TryFindCatalogDirectory(_filePath, _projectRoot) is { } uiDir)
                workspace.LoadProjectCatalog(uiDir, out _);
            if (!string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath))
                workspace.OpenFile(_filePath, out _);
            else
                workspace.NewDocument("untitled-ui");

            if (_listen) workspace.StartLoopbackServer(_projectRoot, _sessionPath);

            var win = new UiEditorWindow(workspace, suppressClosePrompt: _smoke);
            win.Closed += (_, _) => workspace.Dispose();
            desktop.MainWindow = win;

            if (_smoke)
            {
                win.Opened += (_, _) =>
                {
                    workspace.InsertWidget("root", "Stack");
                    workspace.InsertWidget(workspace.SelectedNodeId ?? "root", "Button");
                    Dispatcher.UIThread.Post(() => win.Close(), DispatcherPriority.Background);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
