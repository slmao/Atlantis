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
using System.Collections.Generic;
using System.IO;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.AnimationEditor;
using Atlantis.Editor.ExperimentReview;
using Atlantis.Editor.MaterialEditor;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.Model.ExperimentReview;
using Atlantis.Editor.Model.MaterialEditor;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Editor.VfxEditor;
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
        string? UiProjectRoot = null,
        bool AnimMode = false,
        bool AnimSmoke = false,
        bool AnimDemo = false,
        string? AnimPath = null,
        AnimationWorkspaceTab AnimInitialTab = AnimationWorkspaceTab.Clip,
        bool VfxMode = false,
        bool VfxSmoke = false,
        string? VfxTarget = null,
        VfxWorkspaceMode VfxInitialMode = VfxWorkspaceMode.Author,
        bool MaterialMode = false,
        bool MaterialSmoke = false,
        string? MaterialTarget = null,
        bool ExperimentReviewMode = false,
        bool ExperimentReviewSmoke = false,
        string? ExperimentReviewWorkspace = null);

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
        string? diffuseGiMode = null;
        string? specularGiMode = null;
        string? giQualityTier = null;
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
        bool animMode = false;
        bool animSmoke = false;
        bool animDemo = false;
        string? animPath = null;
        AnimationWorkspaceTab animTab = AnimationWorkspaceTab.Clip;
        bool vfxMode = false;
        bool vfxSmoke = false;
        string? vfxTarget = null;
        VfxWorkspaceMode vfxInitialMode = VfxWorkspaceMode.Author;
        bool materialMode = false;
        bool materialSmoke = false;
        string? materialTarget = null;
        bool experimentReviewMode = false;
        bool experimentReviewSmoke = false;
        string? experimentReviewWorkspace = null;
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
                case "--diffuse-gi":
                    if (diffuseGiMode is not null || i + 1 >= args.Length) return Err("--diffuse-gi accepts one value");
                    diffuseGiMode = Next();
                    if (diffuseGiMode is not ("legacy" or "probe-world" or "probe-hybrid" or "probe-surfel"))
                        return Err("--diffuse-gi accepts legacy, probe-world, probe-hybrid, or probe-surfel");
                    break;
                case "--specular-gi":
                    if (specularGiMode is not null || i + 1 >= args.Length) return Err("--specular-gi accepts one value");
                    specularGiMode = Next();
                    if (specularGiMode is not ("off" or "hybrid"))
                        return Err("--specular-gi accepts off or hybrid");
                    break;
                case "--gi-quality":
                    if (giQualityTier is not null || i + 1 >= args.Length) return Err("--gi-quality accepts one value");
                    giQualityTier = Next();
                    if (giQualityTier is not ("off" or "low" or "medium" or "high"))
                        return Err("--gi-quality accepts off, low, medium, or high");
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
                case "--anim":
                    animMode = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        animPath = args[++i];
                    break;
                case "--anim-tab":
                {
                    string tabVal = Next().ToLowerInvariant();
                    animTab = tabVal switch
                    {
                        "clip" => AnimationWorkspaceTab.Clip,
                        "controller" or "ctrl" => AnimationWorkspaceTab.Controller,
                        "debug" => AnimationWorkspaceTab.Debug,
                        _ => throw new ArgumentException("--anim-tab accepts clip, controller, or debug"),
                    };
                    break;
                }
                case "--anim-smoke":
                    animMode = true;
                    animSmoke = true;
                    break;
                case "--anim-demo":
                    animMode = true;
                    animDemo = true;
                    break;
                case "--vfx":
                    vfxMode = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        vfxTarget = args[++i];
                    break;
                case "--vfx-mode":
                {
                    string modeVal = Next().ToLowerInvariant();
                    vfxInitialMode = modeVal switch
                    {
                        "author" => VfxWorkspaceMode.Author,
                        "compare" or "ab" => VfxWorkspaceMode.CompareAB,
                        "audit" => VfxWorkspaceMode.Audit,
                        _ => throw new ArgumentException("--vfx-mode accepts author, compare, or audit"),
                    };
                    break;
                }
                case "--vfx-smoke":
                    vfxMode = true;
                    vfxSmoke = true;
                    break;
                case "--material":
                    materialMode = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        materialTarget = args[++i];
                    break;
                case "--material-smoke":
                    materialMode = true;
                    materialSmoke = true;
                    break;
                case "--experiment-review":
                    experimentReviewMode = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        experimentReviewWorkspace = args[++i];
                    break;
                case "--experiment-review-smoke":
                    experimentReviewMode = true;
                    experimentReviewSmoke = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        experimentReviewWorkspace = args[++i];
                    break;
                default: return Err("unknown argument " + arg);
            }
        }

        if (experimentReviewMode)
        {
            return new(null, null, outPath, sessionPath, 0, false, false, scene, "",
                ExperimentReviewMode: true, ExperimentReviewSmoke: experimentReviewSmoke,
                ExperimentReviewWorkspace: experimentReviewWorkspace is null ? null : Path.GetFullPath(experimentReviewWorkspace));
        }

        if (materialMode)
        {
            return new(null, null, outPath, sessionPath, 0, false, false, scene, "",
                MaterialMode: true, MaterialSmoke: materialSmoke,
                MaterialTarget: materialTarget is null ? null : Path.GetFullPath(materialTarget));
        }

        if (vfxMode)
        {
            return new(null, null, outPath, sessionPath, 0, false, false, scene, "",
                VfxMode: true, VfxSmoke: vfxSmoke,
                VfxTarget: vfxTarget,
                VfxInitialMode: vfxInitialMode);
        }

        if (animMode)
        {
            return new(null, null, outPath, sessionPath, 0, false, false, scene, "",
                AnimMode: true, AnimSmoke: animSmoke, AnimDemo: animDemo,
                AnimPath: animPath is null ? null : Path.GetFullPath(animPath),
                AnimInitialTab: animTab);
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
        if (diffuseGiMode is not null && (attach is not null || smoke || measureEdit || measureFrames > 0))
            return Err("--diffuse-gi requires an Editor-owned Runtime");
        if (diffuseGiMode is not null && diffuseGiMode != "legacy" && renderPath != "deferred")
            return Err("--diffuse-gi " + diffuseGiMode + " requires --render-path deferred");
        if (specularGiMode is not null && (attach is not null || smoke || measureEdit || measureFrames > 0))
            return Err("--specular-gi requires an Editor-owned Runtime");
        if (specularGiMode is not null && specularGiMode != "off" && renderPath != "deferred")
            return Err("--specular-gi " + specularGiMode + " requires --render-path deferred");
        if (giQualityTier is not null && (attach is not null || smoke || measureEdit || measureFrames > 0))
            return Err("--gi-quality requires an Editor-owned Runtime");
        if (giQualityTier is not null && (diffuseGiMode is not null || specularGiMode is not null))
            return Err("--gi-quality may not be combined with --diffuse-gi or --specular-gi");
        if (giQualityTier is not null && giQualityTier != "off" && renderPath != "deferred")
            return Err("--gi-quality " + giQualityTier + " requires --render-path deferred");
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
            DiffuseGiMode = diffuseGiMode,
            SpecularGiMode = specularGiMode,
            GiQualityTier = giQualityTier,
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
        if (parsed.AnimMode)
        {
            return AppBuilder.Configure(() => new AnimEditorApplication(parsed.AnimPath, parsed.AnimInitialTab, parsed.AnimSmoke, parsed.AnimDemo))
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        if (parsed.VfxMode)
        {
            return AppBuilder.Configure(() => new VfxEditorApplication(parsed.VfxTarget, parsed.VfxInitialMode, parsed.VfxSmoke))
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        if (parsed.MaterialMode)
        {
            return AppBuilder.Configure(() => new MaterialStudioApplication(parsed.MaterialTarget, parsed.MaterialSmoke))
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        if (parsed.ExperimentReviewMode)
        {
            return AppBuilder.Configure(() => new ExperimentReviewApplication(parsed.ExperimentReviewWorkspace, parsed.ExperimentReviewSmoke))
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
            "                       [--render-path forward|deferred] [--diffuse-gi legacy|probe-world|probe-hybrid|probe-surfel] [--specular-gi off|hybrid] [--gi-quality off|low|medium|high] [--renderdoc] [--asset-build-profile <file> [--asset-generation <guid>]] [--allow-scene-save-as]\n" +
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

// Standalone Avalonia entry for --anim and --anim-smoke without requiring a 3D Vulkan runtime (Spec 0297 R6).
public sealed class AnimEditorApplication : Application
{
    private readonly string? _path;
    private readonly AnimationWorkspaceTab _initialTab;
    private readonly bool _smoke;
    private readonly bool _demo;

    public AnimEditorApplication(string? path, AnimationWorkspaceTab initialTab, bool smoke, bool demo = false)
    {
        _path = path;
        _initialTab = initialTab;
        _smoke = smoke;
        _demo = demo;
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        EditorVisuals.Install(this);
    }

    // Spec 0308 R3 / ADR 0342 D2: opening a real path never falls back to showcase demo assets or procedural pose math.
    internal static void ConfigureWorkspaces(
        AnimationEditorWorkspaceModel clipWs,
        AnimationControllerWorkspaceModel ctrlWs,
        string? path,
        AnimationWorkspaceTab initialTab,
        bool explicitDemo)
    {
        clipWs.PreviewSocketsProvider = () =>
            (IReadOnlyList<AnimBoneSocketDoc>?)ctrlWs.Document?.Sockets ?? Array.Empty<AnimBoneSocketDoc>();
        clipWs.ClipApplied += meta => ctrlWs.AddOrReplaceClipMetadata(meta);

        bool hasRealPath = !string.IsNullOrWhiteSpace(path);
        if (hasRealPath)
        {
            if (Directory.Exists(path))
            {
                ctrlWs.LoadProjectDirectory(path);
                clipWs.LoadProjectAssets(path);
            }
            else if (File.Exists(path))
            {
                string lower = path.ToLowerInvariant();
                if (lower.EndsWith(".animcontroller.json", StringComparison.Ordinal))
                    ctrlWs.OpenControllerFile(path);
                else if (AnimationProjectIndex.IsClipMetadataFileName(lower))
                    clipWs.OpenClipMetadataFile(path);
                else if (lower.EndsWith(".animlib.json", StringComparison.Ordinal))
                {
                    if (clipWs.LoadLibraryFile(path) is { } lib) ctrlWs.AddOrReplaceLibrary(lib);
                }
            }
            clipWs.RefreshPreviewSourceKind();
            ctrlWs.RefreshPreviewSourceKind();
        }
        else if (explicitDemo || !hasRealPath)
        {
            BootstrapShowcaseWorkspace(clipWs, ctrlWs);
        }

        clipWs.ActiveTab = initialTab;
        if (initialTab == AnimationWorkspaceTab.Debug && ctrlWs.ActiveReport is null && ctrlWs.Document is not null)
            ctrlWs.RunLocalVerification(expectedFinalState: explicitDemo || !hasRealPath ? "Attack" : null);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var clipWs = new AnimationEditorWorkspaceModel();
            var ctrlWs = new AnimationControllerWorkspaceModel();
            ConfigureWorkspaces(clipWs, ctrlWs, _path, _initialTab, _demo);

            var win = new AnimationEditorWindow(clipWs, ctrlWs, suppressClosePrompt: _smoke);
            win.Closed += (_, _) => ctrlWs.Dispose();
            desktop.MainWindow = win;

            if (_smoke)
            {
                win.Opened += (_, _) =>
                {
                    clipWs.ScrubToSeconds(0.45f);
                    clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_smoke", TrackName = "footsteps", TimeSeconds = 0.45f, EventId = 99, Name = "SmokeStep" });
                    win.SwitchTab(AnimationWorkspaceTab.Controller);
                    ctrlWs.SetSimFloat("Speed", 3.2f);
                    ctrlWs.StepSimulation(1.0f / 60.0f);
                    win.SwitchTab(AnimationWorkspaceTab.Debug);
                    ctrlWs.RunLocalVerification();
                    ctrlWs.ExitPlaytestObservation();
                    Dispatcher.UIThread.Post(() => win.Close(), DispatcherPriority.Background);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void BootstrapShowcaseWorkspace(AnimationEditorWorkspaceModel clipWs, AnimationControllerWorkspaceModel ctrlWs)
    {
        var skeleton = AnimationLibraryDocument.BuildSkeletonDescriptor("hero_humanoid", new[]
        {
            new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0.0f, 0.96f, 0.0f } },
            new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0.0f, 0.24f, 0.0f } },
            new SkeletonBoneDoc { Name = "Chest", ParentIndex = 1, BindTranslation = new[] { 0.0f, 0.26f, 0.0f } },
            new SkeletonBoneDoc { Name = "Head", ParentIndex = 2, BindTranslation = new[] { 0.0f, 0.26f, 0.0f } },
            new SkeletonBoneDoc { Name = "LeftShoulder", ParentIndex = 2, BindTranslation = new[] { -0.20f, 0.06f, 0.0f } },
            new SkeletonBoneDoc { Name = "LeftHand", ParentIndex = 4, BindTranslation = new[] { -0.34f, -0.30f, 0.08f } },
            new SkeletonBoneDoc { Name = "RightShoulder", ParentIndex = 2, BindTranslation = new[] { 0.20f, 0.06f, 0.0f } },
            new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 6, BindTranslation = new[] { 0.34f, -0.28f, 0.14f } },
            new SkeletonBoneDoc { Name = "LeftKnee", ParentIndex = 0, BindTranslation = new[] { -0.14f, -0.46f, 0.04f } },
            new SkeletonBoneDoc { Name = "LeftFoot", ParentIndex = 8, BindTranslation = new[] { 0.0f, -0.48f, 0.06f } },
            new SkeletonBoneDoc { Name = "RightKnee", ParentIndex = 0, BindTranslation = new[] { 0.14f, -0.46f, -0.04f } },
            new SkeletonBoneDoc { Name = "RightFoot", ParentIndex = 10, BindTranslation = new[] { 0.0f, -0.48f, -0.04f } },
        });
        string sig = skeleton.Signature;
        var idle = new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.6f, SkeletonSignature = sig, LoopDefault = true };
        var walk = new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 1.0f, SkeletonSignature = sig, LoopDefault = true };
        var run = new AnimationLibraryClipDoc { ClipId = "clip_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.65f, SkeletonSignature = sig, LoopDefault = true };
        var attack = new AnimationLibraryClipDoc { ClipId = "clip_attack", SourceKey = "Attack", Name = "Attack", DurationSeconds = 0.85f, SkeletonSignature = sig, LoopDefault = false };
        var wave = new AnimationLibraryClipDoc { ClipId = "clip_wave", SourceKey = "Wave", Name = "Wave", DurationSeconds = 0.90f, SkeletonSignature = sig, LoopDefault = false };
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "hero_showcase",
            Skeleton = skeleton,
            Clips = { idle, walk, run, attack, wave },
        };
        clipWs.AddOrReplaceLibrary(lib);
        ctrlWs.AddOrReplaceLibrary(lib);

        var evaluator = new ShowcaseProceduralPoseEvaluator();
        clipWs.PoseEvaluator = evaluator;
        ctrlWs.SetPoseEvaluator(evaluator);
        clipWs.MarkShowcaseDemoMode();
        ctrlWs.MarkShowcaseDemoMode();

        if (ctrlWs.Document is null)
        {
            ctrlWs.GenerateFullV1LocomotionTemplate("hero_locomotion", sig, idle, walk, run, attack, "Spine", "RightHand");
            ctrlWs.SetSimFloat("Speed", 2.8f);
            for (int i = 0; i < 8; ++i) ctrlWs.StepSimulation(1.0f / 60.0f);
        }

        if (clipWs.Document is null)
        {
            clipWs.OpenFromLibraryClip(lib, walk, previewFps: 30.0f);
            clipWs.AddSlice(new AnimClipSliceDoc { Id = "sl_stride", Name = "StrideLoop", StartSeconds = 0.15f, EndSeconds = 0.85f, Loop = true });
            clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_l_foot", TrackName = "footsteps", TimeSeconds = 0.20f, EventId = 1, Name = "Foot_L" });
            clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_r_foot", TrackName = "footsteps", TimeSeconds = 0.70f, EventId = 2, Name = "Foot_R" });
            clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_swing", TrackName = "combat", TimeSeconds = 0.45f, EventId = 3, Name = "BladeHit" });
            clipWs.AddEvent(new AnimClipEventDoc { Id = "ev_whoosh", TrackName = "audio", TimeSeconds = 0.42f, EventId = 4, Name = "SfxWhoosh" });
            clipWs.SetTrackLocked("combat", true, "Combat timing locked");
            clipWs.SelectSlice("sl_stride");
            clipWs.ScrubToSeconds(0.45f);
            clipWs.SelectEvent("ev_l_foot");
        }
    }

    // Minimal deterministic procedural FK evaluator for standalone --anim preview when no cooked .aanim file is supplied.
    private sealed class ShowcaseProceduralPoseEvaluator : IAnimPoseEvaluator
    {
        public bool TryEvaluateTick(
            SkeletonDescriptorDoc skeleton,
            IReadOnlyList<AnimPoseEvalSample> baseSamples,
            AnimPoseEvalSample? overlaySample,
            float[]? overlayMaskWeights,
            float overlayWeight,
            out AnimEvaluatedPose basePose,
            out AnimEvaluatedPose finalPose,
            out string? error)
        {
            error = null;
            int n = skeleton.Bones.Count;
            float t = baseSamples.Count > 0 ? baseSamples[0].TimeSeconds : 0.0f;
            float phase = t * MathF.PI * 2.0f;
            float stride = MathF.Sin(phase);
            float lift = MathF.Abs(MathF.Cos(phase));

            var localTrs = new AnimJointTrs[n];
            var localMats = new float[n][];
            for (int i = 0; i < n; ++i)
            {
                SkeletonBoneDoc b = skeleton.Bones[i];
                float tx = b.BindTranslation.Length > 0 ? b.BindTranslation[0] : 0f;
                float ty = b.BindTranslation.Length > 1 ? b.BindTranslation[1] : 0f;
                float tz = b.BindTranslation.Length > 2 ? b.BindTranslation[2] : 0f;

                if (i == 0) { ty += lift * 0.045f; tz += t * 0.45f; }
                else if (b.Name.Contains("LeftKnee", StringComparison.Ordinal)) { tz += stride * 0.22f; ty += MathF.Max(0, stride) * 0.08f; }
                else if (b.Name.Contains("RightKnee", StringComparison.Ordinal)) { tz -= stride * 0.22f; ty += MathF.Max(0, -stride) * 0.08f; }
                else if (b.Name.Contains("LeftHand", StringComparison.Ordinal)) { tz -= stride * 0.20f; }
                else if (b.Name.Contains("RightHand", StringComparison.Ordinal))
                {
                    tz += stride * 0.20f;
                    if (overlayWeight > 0.01f) ty += overlayWeight * 0.42f;
                }
                localTrs[i] = new AnimJointTrs(tx, ty, tz, 0f, 0f, 0f, 1f, 1f, 1f, 1f);
                localMats[i] = AnimPoseMath.TranslationMat4(tx, ty, tz);
            }

            var globals = new float[n][];
            for (int i = 0; i < n; ++i)
            {
                int p = skeleton.Bones[i].ParentIndex;
                globals[i] = (p >= 0 && p < i) ? AnimPoseMath.MulMat4(globals[p], localMats[i]) : localMats[i];
            }

            basePose = new AnimEvaluatedPose { LocalPoses = localTrs, GlobalMatrices = globals };
            finalPose = basePose;
            return true;
        }
    }
}

// Standalone VFX Editor launch (--vfx / --vfx-mode / --vfx-smoke) mirroring AnimEditorApplication (Spec 0304 R6).
public sealed class VfxEditorApplication : Application
{
    private readonly string? _target;
    private readonly VfxWorkspaceMode _initialMode;
    private readonly bool _smoke;

    public VfxEditorApplication(string? target, VfxWorkspaceMode initialMode, bool smoke)
    {
        _target = target;
        _initialMode = initialMode;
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
            var ws = new VfxEditorWorkspaceModel();
            if (!string.IsNullOrWhiteSpace(_target))
            {
                if (File.Exists(_target))
                {
                    ws.OpenFile(Path.GetFullPath(_target));
                }
                else
                {
                    ws.LoadTemplate(_target, stageDefaultMobileProposal: string.Equals(_target, "impact_metal", StringComparison.OrdinalIgnoreCase));
                }
            }

            if (_initialMode == VfxWorkspaceMode.CompareAB)
            {
                if (ws.StagedProposal is null) ws.GenerateMobileProposal();
                ws.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
            }
            ws.SetWorkspaceMode(_initialMode);
            if (_initialMode == VfxWorkspaceMode.Audit)
            {
                ws.RunLocalTemplateAudit();
            }

            var win = new VfxEditorWindow(ws, suppressClosePrompt: _smoke);
            win.Closed += (_, _) => ws.Dispose();
            desktop.MainWindow = win;

            if (_smoke)
            {
                win.Opened += (_, _) =>
                {
                    ws.AddEmitterFromPreset("Mesh");
                    ws.DuplicateSelectedEmitter();
                    ws.CommitRenderMode(ws.SelectedEmitterId, Atlantis.Vfx.Authoring.VfxRenderKind.StretchedBillboard);
                    ws.RemoveSelectedEmitter();
                    ws.Undo();
                    ws.SetShowOverdraw(true);
                    ws.SetShowBounds(true);
                    ws.SetInspectorSubTab(VfxInspectorSubTab.CurvesAndColor);
                    ws.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
                    ws.SetBottomDrawerTab(VfxBottomDrawerTab.Diagnostics);
                    ws.SetBottomDrawerTab(VfxBottomDrawerTab.ProtocolLog);
                    win.SwitchWorkspaceMode(VfxWorkspaceMode.CompareAB);
                    win.SwitchWorkspaceMode(VfxWorkspaceMode.Audit);
                    ws.RunLocalTemplateAudit();
                    win.SwitchWorkspaceMode(VfxWorkspaceMode.Author);
                    Dispatcher.UIThread.Post(() => win.Close(), DispatcherPriority.Background);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

// Standalone Material Studio launch (--material / --material-smoke) without Vulkan runtime (Spec 0337 R3).
public sealed class MaterialStudioApplication : Application
{
    private readonly string? _target;
    private readonly bool _smoke;

    public MaterialStudioApplication(string? target, bool smoke)
    {
        _target = target;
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
            var model = new MaterialStudioWorkspaceModel();
            var root = MaterialStudioWorkspaceModel.DiscoverRoot(null, null, null, _target, _target);
            model.ConfigureWorkspace(root);
            if (!string.IsNullOrWhiteSpace(_target) && File.Exists(_target) &&
                _target.EndsWith(".material.txt", StringComparison.OrdinalIgnoreCase))
                model.OpenFile(_target);
            else
                model.NewMaterial("studio_material");

            var win = new MaterialStudioWindow(model);
            desktop.MainWindow = win;
            if (_smoke)
            {
                win.Opened += (_, _) =>
                {
                    model.ApplyPreset(MaterialPresets.All[1]);
                    model.ApplyPreset(MaterialPresets.All[2]);
                    model.ApplyEdit(d => d.WithAlphaMode(MaterialAlphaState.Mask));
                    model.Undo();
                    model.Redo();
                    Dispatcher.UIThread.Post(() => win.Close(), DispatcherPriority.Background);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

// Standalone Experiment Review Studio launch (--experiment-review / --experiment-review-smoke) without Vulkan runtime (Spec 0349 R3).
public sealed class ExperimentReviewApplication : Application
{
    private readonly string? _workspaceDir;
    private readonly bool _smoke;

    public ExperimentReviewApplication(string? workspaceDir, bool smoke)
    {
        _workspaceDir = workspaceDir;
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
            var model = new ExperimentReviewWorkspaceModel();
            if (!string.IsNullOrWhiteSpace(_workspaceDir))
                model.OpenWorkspace(_workspaceDir);

            var win = new ExperimentReviewWindow(model);
            desktop.MainWindow = win;
            if (_smoke)
            {
                win.Opened += (_, _) =>
                {
                    if (model.Candidates.Count > 0)
                        model.SelectCandidate(model.Candidates[0].Manifest.CandidateId);
                    Dispatcher.UIThread.Post(() => win.Close(), DispatcherPriority.Background);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
