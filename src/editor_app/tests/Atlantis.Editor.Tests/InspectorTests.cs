// Plan 0068 M3 (Spec 0068 R4; ADR-0135 D2): the Inspector's model against the
// fake document -- reflection from the schema (nested structs expanded,
// descriptor order, Transform first), the editor kind of each field, an
// optional field, one transaction per commit, refusals with their reasons,
// outside changes, and add / remove component.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Command = Atlantis.Gameplay.Authoring.Command;
using SetProperty = Atlantis.Gameplay.Authoring.SetProperty;
using AddComponent = Atlantis.Gameplay.Authoring.AddComponent;
using RemoveComponent = Atlantis.Gameplay.Authoring.RemoveComponent;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private sealed record NameUiCheck(string Name, bool Ok, string Detail = "");

    /// <summary>
    /// Runs the product MainWindow on Windows, with actual Avalonia controls,
    /// focus and routed keys. It does not inject OS input or capture a screen.
    /// A separate runner invokes this method so normal model tests stay headless.
    /// </summary>
    public static int RunNameUiSmoke(string runtimePath, string outputFile, string scene = "integrated_showcase_demo")
    {
        var checks = new List<NameUiCheck>();
        int exit = 1;
        string? work = null;
        var thread = new Thread(() =>
        {
            try
            {
                exit = AppBuilder.Configure(() => new NameUiApplication(runtimePath, scene, checks, path => work = path))
                                 .UsePlatformDetect().StartWithClassicDesktopLifetime(Array.Empty<string>());
            }
            catch (Exception e)
            {
                checks.Add(new NameUiCheck("UI lifetime completed", false, e.ToString()));
            }
        }) { Name = "Atlantis name UI smoke", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(scene == "--saved-scene-workflow" ? 20 : 6)))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is IControlledApplicationLifetime desktop) desktop.Shutdown(1);
            });
            thread.Join(TimeSpan.FromSeconds(30));
            checks.Add(new NameUiCheck("bounded UI lifetime", false, "fixture timed out"));
            exit = 1;
        }
        bool meshPreview = scene is "--mesh-preview" or "--mesh-material-preview" or "--texture-reimport" or "--texture-rename";
        if ((meshPreview || scene is "--texture-references" or "--texture-move" or "--tasks-ui" or "--scene-recovery-ui") && work is not null) CheckMeshPreviewValidation(work, checks);
        if (scene == "--static-group-ui" && work is not null) CheckMeshPreviewValidation(work, checks);
        if (checks.Any(c => !c.Ok) || checks.Count == 0) exit = 1;
        var report = new
        {
            kind = scene == "--static-group-ui" ? "static-group-windows" : scene == "--viewport-placement" ? "viewport-placement-windows" : scene == "--workspace-layout-ui" ? "workspace-layout-windows" : scene == "--scene-recovery-ui" ? "scene-recovery-windows" : scene == "--tasks-ui" ? "session-task-issues-windows" : scene == "--texture-move" ? "registered-texture-move-visual-ui" : scene == "--texture-references" ? "direct-texture-reference-navigation" : scene == "--texture-rename" ? "registered-texture-rename-visual-ui" : scene == "--texture-reimport" ? "registered-texture-reimport-visual-ui" : scene == "--mesh-material-preview" ? "product-mesh-material-preview-ui-smoke"
                : meshPreview ? "product-mesh-preview-ui-smoke" : "product-name-asset-and-apply-ui-smoke",
            boundary = scene == "--viewport-placement" && Environment.GetEnvironmentVariable("ATLANTIS_0129_TEST_SOURCE") == "1"
                ? "Hosted Editor and Runtime, actual native target lifetime and a controlled source result."
                : scene == "--viewport-placement" ? "Native 96-DPI Editor and hosted Runtime, physical OLE gestures and shared authoring readback."
                : scene == "--static-group-ui" ? "Native Windows 96-DPI Editor and hosted Runtime, Assets controls, the product Move Gizmo worker, shared readback and native captures."
                : scene == "--workspace-layout-ui" ? "Native Windows 96-DPI Editor and hosted Runtime, native pointer input and routed keyboard controls, isolated local settings and native screenshots."
                : scene == "--scene-recovery-ui" ? "Native Windows 96-DPI Editor, hosted saved-scene Runtime and guarded recovery controls."
                : scene == "--tasks-ui" ? "Native Windows 96-DPI Editor, hosted Runtime, routed controls, native clipboard and captures."
                : scene == "--texture-move" ? "Windows 96-DPI Editor, native hosted Runtime, routed controls, shared readback and native captures."
                : scene == "--texture-references" ? "Windows 96-DPI Editor, native hosted Runtime, routed controls and controlled read callbacks."
                : scene is "--texture-reimport" or "--texture-rename"
                ? "Actual 96-DPI Windows MainWindow and hosted Runtime; routed controls, shared preview PNG and optional native window captures."
                : scene is "--asset-drag" or "--asset-drag-compact"
                ? "Actual 96-DPI Windows MainWindow and Runtime; native mouse drag plus shared document and projection readback."
                : "Actual Windows MainWindow/worker/native Runtime; Avalonia focus and routed key/button/pointer events, plus controlled callback and Gizmo inputs. No OS scancode injection, UIAutomation, screenshots, timing or performance verdict.",
            runtime = Path.GetFullPath(runtimePath), workDirectory = work,
            passed = checks.Count(c => c.Ok), failed = checks.Count(c => !c.Ok), exitCode = exit, checks,
        };
        string json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFile))!);
        File.WriteAllText(outputFile, json + "\n");
        Console.WriteLine(json);
        return exit;
    }

    private sealed class NameUiApplication : Application
    {
        private readonly string _runtime;
        private readonly string _scene;
        private readonly List<NameUiCheck> _checks;
        private readonly Action<string> _work;

        public NameUiApplication(string runtime, string scene, List<NameUiCheck> checks, Action<string> work)
        {
            _runtime = runtime; _scene = scene;
            _checks = checks;
            _work = work;
        }

        public override void Initialize() => Styles.Add(new FluentTheme());

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                bool savedWorkflow = _scene == "--saved-scene-workflow";
                bool savedOwnership = _scene == "--saved-scene-ownership";
                bool workspaceLayout = _scene == "--workspace-layout-ui";
                bool viewportPlacement = _scene == "--viewport-placement";
                bool staticGroup = _scene == "--static-group-ui";
                bool savedPanel = savedWorkflow || savedOwnership || workspaceLayout;
                bool legacyReadiness = _scene == "--legacy-readiness";
                bool rebuild = _scene == "--asset-rebuild";
                bool reimport = _scene is "--texture-reimport" or "--texture-rename";
                bool references = _scene == "--texture-references";
                bool tasks = _scene == "--tasks-ui";
                bool recovery = _scene == "--scene-recovery-ui";
                bool moveTexture = _scene == "--texture-move";
                bool browse = _scene == "--assets-browse";
                bool assetDrag = _scene is "--asset-drag" or "--asset-drag-compact";
                bool meshPreview = _scene == "--mesh-preview";
                bool meshMaterialPreview = _scene == "--mesh-material-preview";
                bool lostCreation = _scene == "--new-scene-lost-reply";
                bool newScene = _scene is "--new-scene" or "--new-scene-no-opt-in" || lostCreation;
                bool addToNew = _scene == "--edit-new-scene";
                bool addMesh = _scene == "--mesh-add" || addToNew;
                bool saveAs = _scene == "--save-as";
                bool import = _scene == "--asset-import" || addMesh;
                var window = new MainWindow(new EditorOptions(_runtime,
                    staticGroup ? Environment.GetEnvironmentVariable("ATLANTIS_0130_SCENE") ?? "integrated_showcase_demo" :
                    viewportPlacement ? Environment.GetEnvironmentVariable("ATLANTIS_0128_SCENE") ?? "integrated_showcase_demo" :
                    addToNew || recovery ? "saved_scene" : legacyReadiness || rebuild || reimport || references || moveTexture || tasks || import || newScene || savedPanel || meshPreview || meshMaterialPreview || browse || assetDrag
                        ? "integrated_showcase_demo" : _scene)
                {
                    AllowSceneSaveAs = _scene == "--new-scene" || lostCreation || savedWorkflow ||
                        staticGroup && Environment.GetEnvironmentVariable("ATLANTIS_0130_PHASE") == "reimport-place",
                    SavedSceneCheckout = savedPanel ? Environment.GetEnvironmentVariable("ATLANTIS_0090_CHECKOUT") : null,
                    SavedSceneCMake = savedPanel ? Environment.GetEnvironmentVariable("ATLANTIS_0090_CMAKE") : null,
                    SavedSceneAppHost = savedPanel ? Environment.GetEnvironmentVariable("ATLANTIS_0090_APPHOST") : null,
                    DisableWorkspaceSettings = !workspaceLayout,
                    WorkspaceSettings = workspaceLayout ? new WorkspaceLayoutStore(WorkspaceFixtureDirectory()) : null,
                    AssetBuildProfile = staticGroup ? Environment.GetEnvironmentVariable("ATLANTIS_0130_PROFILE") :
                        tasks ? Environment.GetEnvironmentVariable("ATLANTIS_0121_PROFILE") : savedWorkflow ? Environment.GetEnvironmentVariable("ATLANTIS_0090_PROFILE") :
                        import && !addToNew ? Environment.GetEnvironmentVariable("ATLANTIS_0086_UI_PROFILE") :
                        reimport ? Environment.GetEnvironmentVariable("ATLANTIS_0116_PROFILE") :
                        references ? Environment.GetEnvironmentVariable("ATLANTIS_0119_PROFILE") :
                        moveTexture ? Environment.GetEnvironmentVariable("ATLANTIS_0120_PROFILE") :
                        rebuild ? Environment.GetEnvironmentVariable("ATLANTIS_0085_UI_PROFILE") : null,
                    AssetGeneration = staticGroup ? Environment.GetEnvironmentVariable("ATLANTIS_0130_GENERATION") :
                        tasks ? Environment.GetEnvironmentVariable("ATLANTIS_0121_GENERATION") : savedWorkflow ? Environment.GetEnvironmentVariable("ATLANTIS_0090_GENERATION") :
                        import && !addToNew ? Environment.GetEnvironmentVariable("ATLANTIS_0086_UI_GENERATION") :
                        reimport ? Environment.GetEnvironmentVariable("ATLANTIS_0116_GENERATION") :
                        references ? Environment.GetEnvironmentVariable("ATLANTIS_0119_GENERATION") :
                        moveTexture ? Environment.GetEnvironmentVariable("ATLANTIS_0120_GENERATION") :
                        rebuild ? Environment.GetEnvironmentVariable("ATLANTIS_0085_UI_GENERATION") : null,
                    AttachSession = saveAs ? Environment.GetEnvironmentVariable("ATLANTIS_0088_UI_SESSION") :
                        lostCreation ? Environment.GetEnvironmentVariable("ATLANTIS_0089_UI_PROXY") : null,
                });
                if (tasks || recovery || workspaceLayout || viewportPlacement || staticGroup)
                {
                    EditorVisuals.Install(this);
                    if (staticGroup)
                    {
                        window.Width = 1250;
                        window.Height = 780;
                        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    }
                    if (Environment.GetEnvironmentVariable("ATLANTIS_0121_COMPACT") == "1")
                    {
                        window.Width = 1050;
                        window.Height = 700;
                    }
                }
                desktop.MainWindow = window;
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        if (viewportPlacement) await CheckViewportPlacementUi(window, _checks, _work);
                        else if (staticGroup) await CheckStaticGroupUi(window, _checks, _work);
                        else if (workspaceLayout) await CheckWorkspaceLayoutUi(window, _checks, _work);
                        else if (savedWorkflow) await CheckSavedSceneWorkflow(window, _checks, _work);
                        else if (savedOwnership) await CheckSavedSceneOwnership(window, _checks);
                        else if (legacyReadiness) await CheckLegacyReadiness(window, _checks, _work);
                        else if (newScene) await CheckNewSceneUi(window, _checks, _scene == "--new-scene" || lostCreation);
                        else if (addMesh) await CheckAddMeshUi(window, _checks, _work, addToNew);
                        else if (saveAs) await CheckSaveAsUi(window, _checks);
                        else if (import) await CheckImportedMeshUi(window, _checks, _work);
                        else if (rebuild) await CheckAssetRebuildUi(window, _checks, _work);
                        else if (reimport) await CheckTextureReimportUi(window, _checks, _work);
                        else if (references) await CheckTextureReferenceUi(window, _checks, _work);
                        else if (moveTexture) await CheckTextureMoveUi(window, _checks, _work);
                        else if (tasks) await CheckTaskIssuesUi(window, _checks, _work);
                        else if (recovery) await CheckSceneRecoveryUi(window, _checks, _work);
                        else if (browse) await CheckAssetBrowseUi(window, _checks, _work);
                        else if (assetDrag) await CheckAssetDragUi(window, _checks, _work, _scene == "--asset-drag-compact");
                        else if (meshPreview) await CheckMeshPreviewUi(window, _checks, _work);
                        else if (meshMaterialPreview) await CheckMeshMaterialPreviewUi(window, _checks, _work);
                        else
                        {
                            await CheckNameUi(window, _checks, _work);
                            await CheckVectorLayout(window, _checks);
                            await CheckAssetsUi(window, _checks);
                            await CheckAssetPickerUi(window, _checks);
                        }
                    }
                    catch (Exception e) { _checks.Add(new NameUiCheck("actual Name UI checks completed", false, e.ToString())); }
                    finally
                    {
                        // The disposable fixture has finished its assertions. Close
                        // through the normal teardown before scanning Runtime logs.
                        typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(window, true);
                        window.Close();
                        desktop.Shutdown(_checks.Count > 0 && _checks.All(c => c.Ok) ? 0 : 1);
                    }
                };
            }
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static Grid InspectorRow(MainWindow window, string path) =>
        NameUiField<StackPanel>(window, "_inspectorPanel")!.GetVisualDescendants().OfType<Grid>()
            .Single(row => Equals(row.Tag, path));

    private static TextBox RevealGuidBox(Grid row)
    {
        ((StackPanel)row.Parent!).Children.OfType<ToggleButton>()
            .Single(button => button.Content?.ToString() == "Reference details").IsChecked = true;
        return row.Children.OfType<TextBox>().Single();
    }

    private static async Task CheckSceneRecoveryUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Verify(string name, bool ok)
        {
            checks.Add(new(name, ok));
            if (!ok) throw new InvalidOperationException(name);
        }
        string phase = Environment.GetEnvironmentVariable("ATLANTIS_0122_PHASE") ?? throw new InvalidOperationException("Missing phase.");
        string evidence = Environment.GetEnvironmentVariable("ATLANTIS_0122_EVIDENCE") ?? throw new InvalidOperationException("Missing evidence path.");
        string expectedSource = Environment.GetEnvironmentVariable("ATLANTIS_0122_DISPOSABLE_SOURCE") ??
            throw new InvalidOperationException("Missing disposable source path.");
        await NameUiWait(() => Field<RuntimeProcess>("_runtime") is { } child && File.Exists(child.SessionPath) &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "native saved scene and authoring ready", 90);
        var runtime = Field<RuntimeProcess>("_runtime");
        work(runtime.Launch.WorkDirectory);
        Verify("Windows Editor at 100% hosts the normal saved-scene Runtime",
            window.IsVisible && GetDpiForWindow(window.TryGetPlatformHandle()!.Handle) == 96 && runtime.Launch.ParentWindow is not null);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var opening = observer.Authoring.DocumentState().Value!;
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(opening.Source), expectedSource))
            throw new InvalidOperationException("Wrong disposable scene source.");
        var beforeBytes = File.ReadAllBytes(expectedSource);
        var document = new RemoteAuthoringDocument(observer.Authoring, observer);
        TypeId renderable = SceneSchema.TypeOf(document.Schema, "Renderable")!.Value;
        var node = observer.Authoring.ListNodes().Value.First(n => observer.Authoring.ListComponents(n.Node).Value.Contains(renderable)).Node;
        SceneAddress material = SceneSchema.AddressOf(document.Schema, node, "Renderable", "materialAsset")!.Value;
        Field<ListBox>("_entities").SelectedItem = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Single(row => row.Node == node);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == node, "selected scene object");
        var file = Path.Combine(evidence, "recovered-material.guid");
        ulong projection = observer.Control.Status().SceneGeneration;
        var undo = Field<Button>("_undo");

        async Task Capture(Window target, string name)
        {
            target.Activate();
            Verify("Native capture target is at 100% · " + name, GetDpiForWindow(target.TryGetPlatformHandle()!.Handle) == 96);
            string path = Path.Combine(evidence, name);
            File.Delete(path + ".done");
            File.WriteAllText(path + ".ready", runtime.Launch.WorkDirectory);
            await NameUiWait(() => File.Exists(path + ".done"), "native screenshot " + name, 60);
        }
        async Task<RecoveryCopy> Durable()
        {
            RecoveryCopy? copy = null;
            await NameUiWait(() =>
            {
                var current = observer.Authoring.DocumentState().Value;
                var status = observer.Authoring.RecoveryStatus().Value;
                if (current is not { Dirty: true } || status.ProtectedRevision != current.Token.DocumentRevision ||
                    status.Copy is not { Pending: false } ready) return false;
                copy = ready;
                return true;
            }, "exact committed revision is durably protected");
            return copy!;
        }
        async Task Crash(RecoveryCopy copy)
        {
            var marker = new { runtime = runtime.Pid, copy, checks, workDirectory = runtime.Launch.WorkDirectory };
            File.WriteAllText(Path.Combine(evidence, phase + ".kill.json"), System.Text.Json.JsonSerializer.Serialize(marker));
            await NameUiWait(() => false, "test supervisor abruptly terminates these two owned processes", 45);
        }
        if (phase == "crash")
        {
            var oldMaterial = document.GetProperty(material)!.Value.AsAsset();
            var deps = observer.Assets.GetAsset(opening.Scene).Value.Dependencies;
            var candidate = observer.Assets.ListAssets().Value.First(asset => asset.Type == AssetType.Material &&
                asset.Source.StartsWith("assets:", StringComparison.Ordinal) && asset.Guid != oldMaterial && !deps.Contains(asset.Guid));
            string catalog = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(runtime.Launch.RuntimePath)!, "..", "..", "..", "asset_catalog.txt"));
            if (catalog != Environment.GetEnvironmentVariable("ATLANTIS_0122_DISPOSABLE_CATALOG"))
                throw new InvalidOperationException("Missing explicit disposable asset catalog.");
            string relative = File.ReadLines(catalog).Single(line => line.StartsWith("record: guid=" + candidate.Guid + " ", StringComparison.Ordinal))
                .Split(' ').Single(part => part.StartsWith("artifact=", StringComparison.Ordinal))[9..];
            string root = Path.GetDirectoryName(catalog)! + Path.DirectorySeparatorChar;
            string artifact = Path.GetFullPath(Path.Combine(root, relative));
            if (!artifact.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Artifact outside fixture.");
            var bytes = File.ReadAllBytes(artifact);
            try
            {
                File.WriteAllBytes(artifact, Array.Empty<byte>());
                var editor = RevealGuidBox(InspectorRow(window, "Renderable.materialAsset"));
                editor.Focus();
                editor.Text = candidate.Guid.ToString();
                NameUiKey(editor, Key.Enter);
                await NameUiWait(() => observer.Authoring.ApplyStatus().Value?.Request is
                    { State: ApplyState.Failed, Error: ReloadError.ScenePreparationFailed }, "real Apply reload fails");
                await NameUiWait(() => undo.IsEnabled && Field<TextBlock>("_applyLine").Text?
                    .Contains(nameof(ReloadError.ScenePreparationFailed), StringComparison.Ordinal) == true,
                    "Editor receives the failed Apply and committed history");
                Verify("Failed reload keeps the authored material and old projection",
                    undo.IsEnabled && document.GetProperty(material)!.Value.AsAsset() == candidate.Guid &&
                    observer.Control.Status().SceneGeneration == projection);
                File.WriteAllText(file, candidate.Guid.ToString());
            }
            finally { File.WriteAllBytes(artifact, bytes); }
            var durable = await Durable();
            Verify("Apply failure still leaves the exact dirty revision protected and formal file unchanged",
                beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)));
            await Crash(durable);
            return;
        }
        if (phase == "conflict-seed")
        {
            var name = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.PlaceholderText == "Unnamed" || box.PlaceholderText == "Node name");
            name.Focus();
            name.Text = "Local unsaved recovery";
            NameUiKey(name, Key.Enter);
            var durable = await Durable();
            using var second = RuntimeProcess.Start(runtime.Launch with { ParentWindow = null, WorkDirectory = RuntimeProcess.NewWorkDirectory() });
            using var outside = await Task.Run(() => RemoteSession.Connect(second.WaitForSession(TimeSpan.FromSeconds(60))));
            var external = outside.Authoring.ReopenIfCurrent(null).Value;
            outside.Authoring.SubmitTransaction(new Command[] { new Atlantis.Gameplay.Authoring.SetNodeName(node, "External saved version") });
            Verify("The second Runtime edits and explicitly saves while the first owns recovery",
                outside.Authoring.DrainFailures().Count == 0 && outside.Authoring.Save() is null);
            second.CloseMainWindow();
            second.WaitForExit(TimeSpan.FromSeconds(10));
            File.Copy(expectedSource, Path.Combine(evidence, "externally-saved.scene.txt"), overwrite: true);
            Verify("External Save changed formal bytes and preserved the first Runtime's checkpoint",
                !beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)) &&
                observer.Authoring.RecoveryStatus().Value.Copy?.Id == durable.Id && external.Scene == opening.Scene);
            await Crash(durable);
            return;
        }
        if (phase == "reopen")
        {
            Verify("The external edit remains after reopening and no old recovery copy returns",
                observer.Authoring.ListNodes().Value.Any(row => row.Node == node && row.Name == "External saved version") &&
                observer.Authoring.RecoveryStatus().Value.Copy is null && Field<SceneRecoveryWindow>("_recoveryWindow") is null);
            return;
        }

        // Decisions are offered by the ordinary Editor after guarded open.
        await NameUiWait(() => Field<SceneRecoveryWindow>("_recoveryWindow") is { IsVisible: true }, "recovery dialog offered");
        var dialog = Field<SceneRecoveryWindow>("_recoveryWindow");
        T Dialog<T>(string name) where T : class =>
            (T)typeof(SceneRecoveryWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        Verify("Decide Later is the focused safe default",
            Dialog<Button>("_later").IsDefault && !Dialog<Button>("_restore").IsEnabled);
        Click(Dialog<Button>("_load"));
        await NameUiWait(() => Dialog<StackPanel>("_comparison").IsVisible, "read-only source comparison ready");
        var notice = Dialog<TextBlock>("_notice");
        var restore = Dialog<Button>("_restore");
        var discard = Dialog<Button>("_discard");
        var copyText = Dialog<TextBox>("_after").Text!;
        var before = observer.Authoring.DocumentState().Value!;
        if (phase == "restore")
        {
            var recovered = AssetGuid.Parse(File.ReadAllText(file));
            Verify("Preview shows the real committed material edit while formal bytes and projection stay unchanged",
                copyText.Contains(recovered.ToString(), StringComparison.Ordinal) && restore.IsEnabled &&
                beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)) &&
                observer.Control.Status().SceneGeneration == projection);
            await Capture(dialog, "restore-preview");
            Click(restore);
            await NameUiWait(() => observer.Authoring.DocumentState().Value is { Dirty: true } restored &&
                restored.Token.DocumentId != before.Token.DocumentId && Field<Button>("_retryApply").IsEnabled &&
                Field<TextBlock>("_documentLine").Text?.Contains("unsaved changes", StringComparison.Ordinal) == true &&
                Field<TextBlock>("_applyLine").Text?.Contains("apply current document", StringComparison.Ordinal) == true,
                "restore displays a fresh dirty document with explicit Apply available");
            Verify("Restored selection identities, copy and value without auto Apply or Save or inherited Undo",
                document.GetProperty(material)!.Value.AsAsset() == recovered && observer.Authoring.ListNodes().Value.Any(row => row.Node == node) &&
                beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)) && observer.Authoring.ApplyStatus().Value!.Request is null &&
                observer.Control.Status().SceneGeneration == projection && !undo.IsEnabled &&
                observer.Authoring.RecoveryStatus().Value.Copy is { Pending: false });
            await Capture(window, "restore-needs-apply");
            Click(Field<Button>("_retryApply"));
            await NameUiWait(() => observer.Authoring.ApplyStatus().Value!.Request?.State == ApplyState.Applied, "explicit Apply succeeds");
            Click(Field<Button>("_save"));
            await NameUiWait(() => observer.Authoring.DocumentState().Value is { Dirty: false } &&
                observer.Authoring.RecoveryStatus().Value.Copy is null, "explicit Save writes the edit and retires its copy");
            Verify("Only explicit Save wrote the recovered material into the formal scene",
                File.ReadAllText(expectedSource).Contains(recovered.ToString(), StringComparison.Ordinal));
            return;
        }

        Verify("The external Save is visible, and conflict blocks Restore while keeping a useful preview",
            !restore.IsEnabled && discard.IsEnabled && notice.Text!.Contains("official source changed", StringComparison.OrdinalIgnoreCase) &&
            copyText.Contains("Local unsaved recovery", StringComparison.Ordinal) &&
            Dialog<TextBox>("_before").Text!.Contains("External saved version", StringComparison.Ordinal));
        await Capture(dialog, "source-conflict");
        Click(discard);
        Verify("Discard requires explicit confirmation while the source remains intact",
            Equals(discard.Content, "Confirm Discard") && beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)));
        Click(discard);
        await NameUiWait(() => observer.Authoring.RecoveryStatus().Value.Copy is null, "only the reviewed copy was removed");
        Verify("Discard preserves external source, open document and projection exactly",
            beforeBytes.SequenceEqual(File.ReadAllBytes(expectedSource)) && observer.Authoring.DocumentState().Value == before &&
            observer.Control.Status().SceneGeneration == projection && observer.Authoring.ApplyStatus().Value!.Request is null);
    }

    private static async Task CheckTaskIssuesUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Verify(string name, bool ok)
        {
            checks.Add(new(name, ok));
            if (!ok) throw new InvalidOperationException(name);
        }
        string phase = Environment.GetEnvironmentVariable("ATLANTIS_0121_PHASE") ?? "apply";
        string evidence = Environment.GetEnvironmentVariable("ATLANTIS_0121_EVIDENCE") ?? throw new InvalidOperationException("Missing evidence path.");
        await NameUiWait(() => Field<RuntimeProcess>("_runtime") is { } running && File.Exists(running.SessionPath) &&
            Field<Button>("_pause").IsEnabled, "native Editor attached", 90);
        var runtime = Field<RuntimeProcess>("_runtime");
        work(runtime.Launch.WorkDirectory);
        Verify("Native Windows Editor at 100% with hosted Runtime",
            window.IsVisible && GetDpiForWindow(window.TryGetPlatformHandle()!.Handle) == 96 && runtime.Launch.ParentWindow is not null);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var toggle = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => Equals(button.Content, "Tasks & Issues"));
        var panel = Field<TaskIssuesPanel>("_tasksPanel");
        T PanelField<T>(string name) where T : class =>
            (T)typeof(TaskIssuesPanel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
        var tasks = Field<TaskIssues>("_taskIssues");
        var list = PanelField<ListBox>("_list");
        var locate = PanelField<Button>("_locate");
        var copy = PanelField<Button>("_copy");
        var details = PanelField<SelectableTextBlock>("_details");
        var notice = PanelField<TextBlock>("_notice");
        var tabs = Field<TabControl>("_assetTabs");
        var browser = Field<AssetBrowser>("_assetBrowser");
        var search = Field<TextBox>("_assetSearch");
        var assetList = Field<ListBox>("_assetsList");
        Verify("Panel is initially closed with no local rows", !panel.IsVisible && tasks.Rows.Count == 0);

        void Show() { toggle.IsChecked = true; window.UpdateLayout(); }
        async Task Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0121_CAPTURE") != "1") return;
            window.Activate();
            string path = Path.Combine(evidence, name);
            File.WriteAllText(path + ".ready", runtime.Launch.WorkDirectory);
            await NameUiWait(() => File.Exists(path + ".done"), "native capture " + name, 60);
        }
        async Task<string> Copy(TaskIssue row)
        {
            Click(copy);
            string expected = row.Details(tasks.ActivationKnown, tasks.ActiveGeneration);
            await NameUiWait(async () => (await window.Clipboard!.TryGetTextAsync()) == expected, "native clipboard contains selected diagnostics");
            return expected;
        }
        string textureName = Environment.GetEnvironmentVariable("ATLANTIS_0121_TEXTURE_NAME") ?? "task_issue_color";
        if (phase is "import" or "reopen")
        {
            tabs.SelectedIndex = 1;
            await NameUiWait(() => browser.State == "Ready", "Assets catalog ready");
            if (phase == "reopen")
            {
                var guid = AssetGuid.Parse(File.ReadAllText(Path.Combine(evidence, "texture.guid")).Trim());
                search.Text = textureName;
                await NameUiWait(() => browser.Visible.Any(item => item.Guid == guid), "published texture found after explicit restart");
                Verify("Explicit named generation activates the same GUID in a clean session",
                    tasks.Rows.Count == 0 && tasks.ActivationKnown &&
                    tasks.ActiveGeneration?.ToString() == runtime.Launch.AssetGeneration);
                assetList.SelectedItem = browser.Visible.Single(item => item.Guid == guid);
                await NameUiWait(() => browser.Details?.Guid == guid, "activated asset details available");
                Show();
                await Capture("texture-activated");
                // Controlled panel inputs exercise same-label navigation and the real clipboard
                // without changing the newly activated project or sending another asset operation.
                var alternative = browser.Items.First(item => item.Type == AssetType.Texture && item.Guid != guid);
                long intended = tasks.Begin("Rebuild asset", "Same label", guid);
                string longDiagnostic = new string('x', 1400) + " diagnostic end";
                var jobId = new RebuildId(new AssetGuid(Guid.NewGuid()));
                tasks.Admit(intended, AssetTaskReceipt.From(new RebuildJob(jobId, guid, RebuildState.Failed,
                    Failure: new RebuildFailure(RebuildStage.Pipeline, RebuildFailureCode.BuildFailed, longDiagnostic, 1))));
                long otherAttempt = tasks.Begin("Rebuild asset", "Same label", alternative.Guid);
                tasks.Admit(otherAttempt, null, "Unrelated refusal");
                search.Text = alternative.Guid.ToString();
                await NameUiWait(() => browser.Visible.Any(item => item.Guid == alternative.Guid), "unrelated asset filter applied");
                assetList.SelectedItem = browser.Visible.Single(item => item.Guid == alternative.Guid);
                list.SelectedItem = list.Items.OfType<TaskIssueItem>().Single(item => item.Row.Sequence == otherAttempt);
                window.UpdateLayout();
                var firstRow = list.ContainerFromIndex(0)!;
                firstRow.Focus();
                firstRow.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = firstRow, Key = Key.Down });
                await NameUiWait(() => list.SelectedItem is TaskIssueItem item && item.Row.Sequence == intended,
                    "keyboard selects the intended same-label row");
                var beforeJobs = observer.Assets.RebuildStatus().Value;
                string diagnostic = await Copy(tasks.Find(intended)!);
                Verify("Long diagnostics copy in full for only the selected operation",
                    diagnostic.Contains(longDiagnostic, StringComparison.Ordinal) && !diagnostic.Contains("Unrelated refusal", StringComparison.Ordinal));
                Click(locate);
                await NameUiWait(() => browser.Selected == guid && browser.Details?.Guid == guid, "exact GUID reveal under a different active filter");
                Verify("Same-label Locate and Copy do not submit a task",
                    browser.SelectionVisible && observer.Assets.RebuildStatus().Value == beforeJobs);
                return;
            }

            var other = browser.Items.First(asset => asset.Type == AssetType.Texture);
            search.Text = other.Guid.ToString();
            await NameUiWait(() => browser.Visible.Any(asset => asset.Guid == other.Guid), "existing selected texture remains visible");
            assetList.SelectedItem = browser.Visible.First(asset => asset.Guid == other.Guid);
            var basis = (browser.Search, browser.Selected);
            var input = Field<TextBox>("_textureName");
            input.Text = textureName;
            var register = Field<Button>("_textureRegister");
            await NameUiWait(() => register.IsEnabled, "registered import available");
            Click(register);
            await NameUiWait(() => tasks.Rows.FirstOrDefault() is { Result: TaskResult.Succeeded, Published: not null }, "texture publication settles", 180);
            var row = tasks.Rows[0];
            Show();
            Verify("Published generation differs from the active catalog",
                details.Text!.Contains("Published · restart required", StringComparison.Ordinal) && tasks.ActivationKnown &&
                row.Published != tasks.ActiveGeneration && row.Asset is not null && row.Receipt is TextureImportId);
            Click(locate);
            Verify("Locate cannot reveal an unpublished-in-this-catalog GUID and keeps current state",
                notice.Text!.Contains("explicitly restart", StringComparison.Ordinal) && (browser.Search, browser.Selected) == basis);
            string diagnosis = await Copy(row);
            Verify("Copy contains only selected job, texture and generation identities",
                diagnosis.Contains(row.Asset!.Value.ToString(), StringComparison.Ordinal) &&
                diagnosis.Contains(row.Receipt!.ToString()!, StringComparison.Ordinal) &&
                diagnosis.Contains(row.Published!.Value.ToString(), StringComparison.Ordinal) &&
                !diagnosis.Contains("SessionToken", StringComparison.OrdinalIgnoreCase));
            toggle.IsChecked = false;
            Show();
            Verify("Reopening the panel retains the same settled job", tasks.Rows.Count == 1 && list.SelectedItem is TaskIssueItem item && item.Row.Sequence == row.Sequence);
            File.WriteAllText(Path.Combine(evidence, "texture.guid"), row.Asset.Value.ToString());
            File.WriteAllText(Path.Combine(evidence, "texture.generation"), row.Published!.Value.ToString());
            await Capture("texture-published");
            return;
        }

        await NameUiWait(() => observer.Authoring.Document() is not null, "authoring document opened by Editor");
        var document = new RemoteAuthoringDocument(observer.Authoring, observer);
        TypeId renderable = SceneSchema.TypeOf(document.Schema, "Renderable")!.Value;
        var node = observer.Authoring.ListNodes().Value.First(n => observer.Authoring.ListComponents(n.Node).Value.Contains(renderable)).Node;
        SceneAddress address = SceneSchema.AddressOf(document.Schema, node, "Renderable", "materialAsset")!.Value;
        var original = document.GetProperty(address)!.Value;
        var info = document.Info()!;
        var dependencies = observer.Assets.GetAsset(info.Scene).Value.Dependencies;
        var candidate = observer.Assets.ListAssets().Value.First(a => a.Type == AssetType.Material &&
            a.Source.StartsWith("assets:", StringComparison.Ordinal) && !dependencies.Contains(a.Guid) &&
            (original.IsAbsent || a.Guid != original.AsAsset()));

        string catalog = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(runtime.Launch.RuntimePath)!, "..", "..", "..", "asset_catalog.txt"));
        if (!StringComparer.OrdinalIgnoreCase.Equals(catalog, Environment.GetEnvironmentVariable("ATLANTIS_0121_DISPOSABLE_CATALOG")))
            throw new InvalidOperationException("Apply failure requires the explicit disposable Runtime catalog.");
        string artifact = File.ReadLines(catalog).Single(line => line.StartsWith("record: guid=" + candidate.Guid + " ", StringComparison.Ordinal))
            .Split(' ').Single(part => part.StartsWith("artifact=", StringComparison.Ordinal))[9..];
        string root = Path.GetDirectoryName(catalog)! + Path.DirectorySeparatorChar;
        string broken = Path.GetFullPath(Path.Combine(root, artifact));
        if (!broken.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test artifact is outside the disposable build.");

        var before = observer.Authoring.ApplyStatus().Value!;
        ulong generation = observer.Control.Status().SceneGeneration;
        var undo = Field<Button>("_undo");
        var retry = Field<Button>("_retryApply");
        var entityList = Field<ListBox>("_entities");
        await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Any(row => row.Node == node), "Hierarchy row available");
        entityList.SelectedItem = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Single(row => row.Node == node);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == node, "material Inspector ready");
        byte[] originalBytes = File.ReadAllBytes(broken);
        try
        {
            File.WriteAllBytes(broken, Array.Empty<byte>());
            Click(Field<Button>("_pause"));
            await NameUiWait(() => Field<Button>("_step").IsEnabled, "pause before committed edit");
            TextBox input = RevealGuidBox(InspectorRow(window, "Renderable.materialAsset"));
            input.Focus();
            input.Text = candidate.Guid.ToString();
            NameUiKey(input, Key.Enter);
            await NameUiWait(() => tasks.Rows.FirstOrDefault() is { Result: TaskResult.Paused, EditCommitted: true }, "edit committed with paused Apply");
            var pending = observer.Authoring.ApplyStatus().Value!.Request!.Receipt;
            Show();
            var focused = list.SelectedItem;
            toggle.Focus();
            Click(Field<Button>("_step"));
            await NameUiWait(() => tasks.Rows.FirstOrDefault() is { Result: TaskResult.Failed }, "real reload refuses the invalid artifact", 60);
            var failed = observer.Authoring.ApplyStatus(pending.Id).Value!;
            var row = tasks.Rows[0];
            Verify("Failed Apply retains committed revision, prior projection and Undo history",
                failed.Request?.Error == ReloadError.ScenePreparationFailed && Equals(row.Receipt, pending.Id) &&
                row.Revision == pending.DocumentRevision && failed.CurrentDocumentRevision > before.CurrentDocumentRevision &&
                document.GetProperty(address)!.Value.AsAsset() == candidate.Guid && undo.IsEnabled &&
                observer.Control.Status().SceneGeneration == generation && details.Text!.Contains("Edit committed · Apply failed", StringComparison.Ordinal));
            Verify("Receipt updates preserve panel selection and focus",
                ReferenceEquals(focused, list.SelectedItem) && toggle.IsFocused &&
                PanelField<TextBlock>("_nextStep").Text!.Contains("existing Apply control", StringComparison.Ordinal));
            await NameUiWait(() => retry.IsEnabled, "existing Apply control reflects the settled reload");
            Click(locate);
            await NameUiWait(() => retry.IsFocused, "Locate focuses the current Apply surface");
            Verify("Locate focuses the current Apply surface", retry.IsFocused);
            string diagnostic = await Copy(row);
            Verify("Copy contains the document, exact receipt and typed error without transport data",
                diagnostic.Contains(info.SourcePath, StringComparison.Ordinal) &&
                diagnostic.Contains(pending.Id.ToString(), StringComparison.Ordinal) &&
                diagnostic.Contains(nameof(ReloadError.ScenePreparationFailed), StringComparison.Ordinal) &&
                !diagnostic.Contains("SessionToken", StringComparison.OrdinalIgnoreCase));
            await Capture(Environment.GetEnvironmentVariable("ATLANTIS_0121_COMPACT") == "1" ? "apply-failed-compact" : "apply-failed");

            Click(undo);
            await NameUiWait(() => document.GetProperty(address)!.Value.Equals(original), "suspended Undo repairs the document");
            Verify("Undo does not auto-retry after the reload failure",
                observer.Authoring.ApplyStatus().Value!.Request!.Receipt == pending);
            File.WriteAllBytes(broken, originalBytes);
            Click(retry);
            await NameUiWait(() => tasks.Rows[0].Result == TaskResult.Paused, "one explicit Apply after repair");
            Click(Field<Button>("_step"));
            await NameUiWait(() => tasks.Rows[0].Result == TaskResult.Succeeded, "explicit Apply succeeds after correction", 60);
            Verify("Explicit Apply settles a new row and preserves the failed record",
                tasks.Rows.Count == 2 && tasks.Rows[1] == row && observer.Control.Status().SceneGeneration > generation);
            list.SelectedItem = list.Items.OfType<TaskIssueItem>().Single(item => item.Row.Sequence == row.Sequence);
            Verify("The old row is locatable before reopening the document", locate.IsEnabled);
            if (observer.Authoring.Open() is not null) throw new InvalidOperationException("Fixture refused same-source reopen.");
            await NameUiWait(() => !locate.IsEnabled, "stale document row cannot navigate");
            Verify("Stale row remains copyable and neither identifies a replacement document nor sends a write",
                copy.IsEnabled && (await Copy(row)).Contains(pending.Id.ToString(), StringComparison.Ordinal) &&
                tasks.Rows.Count == 2);
        }
        finally { File.WriteAllBytes(broken, originalBytes); }
    }

    private static async Task CheckTextureMoveUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Verify(string name, bool ok)
        {
            checks.Add(new(name, ok));
            if (!ok) throw new InvalidOperationException(name);
        }
        const string oldPath = "textures/probe_color.png", newPath = "textures/exterior/brick.png";
        string phase = Environment.GetEnvironmentVariable("ATLANTIS_0120_PHASE") ?? throw new InvalidOperationException();
        string folder = Environment.GetEnvironmentVariable("ATLANTIS_0120_EVIDENCE") ?? throw new InvalidOperationException();
        var texture = AssetGuid.Parse("01160116-0001-4116-8116-011601160001");
        var material = AssetGuid.Parse("01160116-0002-4116-8116-011601160002");
        var other = AssetGuid.Parse("f25220de-aee8-4e9b-b5ab-edbae1de5a36");
        var mesh = AssetGuid.Parse("58e57a64-ad60-4925-b6d6-6561540e8476");
        await NameUiWait(() => Field<RuntimeProcess>("_runtime") is { } running && File.Exists(running.SessionPath) &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "move Runtime", 90);
        var runtime = Field<RuntimeProcess>("_runtime");
        work(runtime.Launch.WorkDirectory);
        Verify("Windows 100% hosted Runtime", window.IsVisible &&
            GetDpiForWindow(window.TryGetPlatformHandle()!.Handle) == 96 && runtime.Launch.ParentWindow is not null);
        using var peer = RemoteSession.Connect(SessionFile.Read(runtime.SessionPath));
        var active = peer.Assets.RebuildStatus().Value.ActiveGeneration!.Value;
        Verify("explicit named generation", active.ToString() == Environment.GetEnvironmentVariable("ATLANTIS_0120_GENERATION"));
        var scene = peer.Authoring.DocumentState().Value;
        var recipe = peer.Assets.MaterialReadWithCombinedMaps(material).Value.Recipe;
        Verify("shared base and emissive slots retain their GUID", recipe.Values.Texture == texture && recipe.Values.EmissiveTexture == texture);
        var browser = Field<AssetBrowser>("_assetBrowser");
        var list = Field<ListBox>("_assetsList");
        var search = Field<TextBox>("_assetSearch");
        var state = Field<TextBlock>("_rebuildState");
        var details = peer.Assets.GetAsset(texture).Value;
        bool SameDetails() => Json.Write(Codec.Encode(peer.Assets.GetAsset(texture).Value)) == Json.Write(Codec.Encode(details));
        string activePath = phase == "move" ? oldPath : newPath;
        Verify("list/get agree on location and preserve source identity", details.LogicalPath == (phase == "move" ? null : newPath) &&
            details.Source == "content:texture_probe_color/source.png" &&
            peer.Assets.ListAssets().Value.Single(row => row.Guid == texture).LogicalPath == details.LogicalPath);
        Field<TabControl>("_assetTabs").SelectedIndex = 1;
        await NameUiWait(() => browser.State == "Ready", "Assets ready");
        void Select(string path, AssetGuid guid)
        {
            search.Text = path;
            list.SelectedItem = browser.Visible.Single(row => row.Guid == guid);
        }
        Select(activePath, texture);
        if (phase == "move")
        {
            var move = Field<Button>("_moveTexture");
            Click(move);
            var submit = Field<Button>("_movePublish");
            var destination = Field<TextBox>("_moveDestination");
            await NameUiWait(() => submit.IsEnabled, "move form ready");
            Verify("move form shows original inbox", destination.Text == oldPath &&
                Field<SelectableTextBlock>("_movePaths").Text!.Contains("inbox/probe_color/source.png", StringComparison.Ordinal));
            destination.Text = newPath;
            await Capture("move-form", destination);
            Click(submit);
            var job = await WaitJob();
            WriteId("moved", job);
            Verify("old window keeps its location after successful publication", SameDetails() &&
                browser.Visible.Single().Guid == texture && state.Text!.Contains("Restart Runtime explicitly"));
            await Capture("move-published", state);
        }
        else
        {
            search.Text = oldPath;
            Verify("old logical path is absent after explicit restart", browser.Visible.Count == 0);
            Select(newPath, texture);
            await Capture("found-at-new-path", list);
            if (phase == "reimport")
            {
                var conflict = peer.Assets.MoveTexture(other, active, "textures/probe_other.png", newPath);
                var stale = peer.Assets.MoveTexture(texture, active, oldPath, "textures/elsewhere/brick.png");
                Verify("target conflict and stale path refuse without changing either asset", !conflict.IsOk &&
                    conflict.Error == MoveTextureError.PathConflict && !stale.IsOk && stale.Error == MoveTextureError.StaleSnapshot &&
                    SameDetails() && peer.Assets.GetAsset(other).Value.LogicalPath is null &&
                    peer.Assets.RebuildStatus().Value.Job is null);
            }
            foreach (var slot in new[] { TextureReferenceSlot.BaseColor, TextureReferenceSlot.Emissive })
            {
                Select(newPath, texture);
                var view = Field<Button>("_viewReferences");
                await NameUiWait(() => view.IsEnabled, "reference action ready");
                Click(view);
                await NameUiWait(() => browser.DependentResult is not null, "direct references complete");
                var results = Field<ListBox>("_referenceResults");
                var row = browser.DependentResult!.Matches.Single(r => r.Material.Guid == material && r.Slot == slot);
                results.ScrollIntoView(row);
                await NameUiWait(() => results.ContainerFromItem(row) is ListBoxItem, "reference result realized");
                Click(((ListBoxItem)results.ContainerFromItem(row)!).GetVisualDescendants().OfType<Button>().Single());
                await NameUiWait(() => browser.LocatedReference?.Slot == slot &&
                    Field<StackPanel>("_locatedSlots").Children.OfType<TextBox>().Any(b => b.IsFocused && Equals(b.Tag, slot)), "slot focused");
                Verify("View References focuses original " + slot, browser.Selected == material);
                if (phase == "reimport") await Capture("located-" + slot, Field<StackPanel>("_locatedSlots"));
            }
            var preview = peer.Assets.PreviewMeshMaterial(mesh, material);
            Verify("shared material preview succeeded", preview.IsOk);
            File.WriteAllBytes(Path.Combine(folder, phase + "-preview.png"), preview.Value.PngBytes);
            if (phase == "reimport")
            {
                Select(newPath, texture);
                var source = Field<TextBlock>("_reimportInput");
                Verify("Reimport PNG still shows the original inbox", source.Text!.Contains("inbox/probe_color/source.png"));
                File.Copy(Path.Combine(folder, "replacement.png"), Path.Combine(
                    Environment.GetEnvironmentVariable("ATLANTIS_0120_PROJECT")!, "inbox", "probe_color", "source.png"), overwrite: true);
                Click(Field<Button>("_rebuildStart"));
                var job = await WaitJob();
                Verify("reimport retains the old active view until restart", peer.Assets.GetAsset(texture).Value.LogicalPath == newPath);
                WriteId("reimported", job);
                await Capture("reimport-published", state);
            }
            else
                Verify("reopened preview changed after original inbox reimport", !preview.Value.PngBytes.SequenceEqual(
                    File.ReadAllBytes(Path.Combine(folder, "reimport-preview.png"))));
        }
        Verify("scene and material authoring stay unchanged", peer.Authoring.DocumentState().Value == scene &&
            peer.Assets.MaterialReadWithCombinedMaps(material).Value.Recipe == recipe);

        async Task<RebuildJob> WaitJob()
        {
            await NameUiWait(() => state.Text?.Contains("Succeeded") == true || state.Text?.Contains("Failed") == true ||
                state.Text?.Contains("refused", StringComparison.OrdinalIgnoreCase) == true, "publication settled", 180);
            if (state.Text!.Contains("Failed") || state.Text.Contains("refused", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(state.Text);
            var job = peer.Assets.RebuildStatus().Value.Job!;
            Verify("one successful job for the target GUID", job.State == RebuildState.Succeeded && job.Asset == texture && job.Generation is not null);
            return job;
        }
        void WriteId(string name, RebuildJob job) => File.WriteAllText(Path.Combine(folder, name + ".generation"), job.Generation!.Value.ToString());
        async Task Capture(string name, Control surface)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0120_CAPTURE") != "1") return;
            window.Activate();
            surface.BringIntoView();
            string path = Path.Combine(folder, phase + "-" + name);
            File.WriteAllText(path + ".ready", runtime.Launch.WorkDirectory);
            await NameUiWait(() => File.Exists(path + ".done"), "native capture " + name, 180);
        }
    }

    private static async Task CheckTextureReferenceUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        void Check(string name, bool ok, string detail = "") => checks.Add(new(name, ok, detail));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool changed = Environment.GetEnvironmentVariable("ATLANTIS_0119_PHASE") == "changed";
        var texture = AssetGuid.Parse("01160116-0001-4116-8116-011601160001");
        var material = AssetGuid.Parse("01160116-0002-4116-8116-011601160002");
        var unused = AssetGuid.Parse(Environment.GetEnvironmentVariable("ATLANTIS_0119_UNUSED") ??
            "01170117-0001-4117-8117-011701170001");
        await NameUiWait(() => Field<RuntimeProcess>("_runtime") is { } running && File.Exists(running.SessionPath) &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "reference Runtime", 90);
        var runtime = Field<RuntimeProcess>("_runtime");
        work(runtime.Launch.WorkDirectory);
        Check("actual 100% Windows window with hosted Runtime", window.IsVisible &&
            GetDpiForWindow(window.TryGetPlatformHandle()!.Handle) == 96 && runtime.Launch.ParentWindow is not null);
        using var peer = RemoteSession.Connect(SessionFile.Read(runtime.SessionPath));
        var generation = peer.Assets.RebuildStatus().Value.ActiveGeneration;
        Check("named generation active", generation?.ToString() == Environment.GetEnvironmentVariable("ATLANTIS_0119_GENERATION"),
            generation?.ToString() ?? "missing");
        var before = peer.Authoring.DocumentState().Value;
        var beforeRuntime = peer.Control.Status();
        var recipe = peer.Assets.MaterialReadWithCombinedMaps(material).Value;
        var catalog = peer.Assets.ListAssets().Value;
        var selection = Field<Selection>("_selection").Nodes.ToArray();
        var browser = Field<AssetBrowser>("_assetBrowser");
        var list = Field<ListBox>("_assetsList");
        var search = Field<TextBox>("_assetSearch");
        var type = Field<ComboBox>("_assetTypes");
        var group = Field<ComboBox>("_assetGroup");
        var sort = Field<ComboBox>("_assetSort");
        var view = Field<Button>("_viewReferences");
        var results = Field<ListBox>("_referenceResults");
        var status = Field<SelectableTextBlock>("_referenceStatus");
        var slotPanel = Field<StackPanel>("_locatedSlots");
        Field<TabControl>("_assetTabs").SelectedIndex = 1;
        await NameUiWait(() => browser.State == "Ready", "assets catalog");
        sort.SelectedIndex = 1;
        group.SelectedIndex = 1;

        void SelectTexture(AssetGuid guid)
        {
            search.Text = guid.ToString();
            type.SelectedIndex = (int)AssetType.Texture + 1;
            list.SelectedItem = browser.Visible.Single(row => row.Guid == guid);
        }
        async Task Scan(AssetGuid guid)
        {
            SelectTexture(guid);
            await NameUiWait(() => view.IsEnabled && view.IsVisible, "View References");
            Click(view);
            await NameUiWait(() => browser.DependentScan is null && browser.DependentResult is not null, "reference scan");
        }
        async Task Locate(TextureReferenceSlot slot)
        {
            var row = results.Items.OfType<AssetReferenceRow>().Single(r => r.Material.Guid == material && r.Slot == slot);
            results.ScrollIntoView(row);
            results.SelectedItem = row;
            await NameUiWait(() => results.ContainerFromItem(row) is ListBoxItem, "reference row realized");
            var item = (ListBoxItem)results.ContainerFromItem(row)!;
            item.Focus();
            item.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await NameUiWait(() => browser.LocatedReference?.Slot == slot &&
                slotPanel.Children.OfType<TextBox>().Any(box => box.IsFocused && Equals(box.Tag, slot)), "exact slot focus");
            Check("focused " + slot + " on exact material guid, preserving sort/group",
                browser.Selected == material && search.Text == "" && type.SelectedIndex == 0 && sort.SelectedIndex == 1 &&
                group.SelectedIndex == 1 && slotPanel.Children.OfType<TextBox>().All(box => box.IsReadOnly));
            await Capture("locate-" + slot, slotPanel);
        }

        await Scan(texture);
        var matching = browser.DependentResult!.Matches.Where(row => row.Material.Guid == material).ToArray();
        var expected = changed ? new[] { TextureReferenceSlot.BaseColor } :
            new[] { TextureReferenceSlot.BaseColor, TextureReferenceSlot.Emissive };
        Check("catalog dependency deduplication still yields one row per current slot", browser.DependentResult.Complete &&
            peer.Assets.GetAsset(material).Value.Dependencies.SequenceEqual(new[] { texture }) &&
            matching.Select(row => row.Slot!.Value).SequenceEqual(expected));
        await Capture(changed ? "current-slots-after-restart" : "both-slots", results);

        if (changed)
        {
            // Give the live worker a row from the previous generation. The
            // current catalog still has the Base Color edge and cannot prove Emissive.
            var old = new AssetReferenceRow(matching[0].Material, TextureReferenceSlot.Emissive);
            var staleScan = browser.BeginDependents(generation)!;
            browser.CompleteDependents(staleScan, new(new[] { old }, true));
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetMethod("UpdateReferences", flags)!.Invoke(window, null);
            search.Focus();
            typeof(MainWindow).GetMethod("LocateReference", flags)!.Invoke(window, new object[] { old });
            await NameUiWait(() => status.Text?.Contains("Refresh references", StringComparison.Ordinal) == true, "stale slot refused");
            Check("old Emissive row cannot reveal the surviving Base Color binding", browser.Selected == texture &&
                browser.LocatedReference is null && search.Text == texture.ToString() && type.SelectedIndex != 0 && search.IsFocused);
            await Capture("stale-slot-refused", status);
        }
        else
        {
            var worker = Field<EditorWorker>("_worker");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var enqueue = typeof(EditorWorker).GetMethod("Enqueue", privateInstance)!;
            void Queue(Action<RemoteSession> action) => enqueue.Invoke(worker, new object[] { action });
            Queue(_ => { entered.SetResult(); release.Task.Wait(TimeSpan.FromSeconds(10)); });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                typeof(MainWindow).GetMethod("LocateReference", privateInstance)!.Invoke(window, new object[] { matching[0] });
                var retired = browser.ReferenceLocate!;
                SelectTexture(unused);
                SelectTexture(texture);
                Check("selection away and back retires the queued locate", !retired.Intent.Current && browser.ReferenceLocate is null);
                Queue(_ => settled.SetResult());
            }
            finally { release.TrySetResult(); }
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check("the retired locate cannot move focus or select the material", browser.Selected == texture && browser.LocatedReference is null);
            await Scan(texture);
            await Locate(TextureReferenceSlot.BaseColor);
            await Scan(texture);
            await Locate(TextureReferenceSlot.Emissive);
            await Scan(unused);
            Check("complete empty is explicit", browser.DependentResult is { Complete: true, Matches.Count: 0 } &&
                status.Text == "No direct material references in this catalog.");
            await Capture("complete-empty", status);

            // Inject a missing material in the accepted list while leaving the
            // Runtime/SDK read path real. Other verified matches must survive.
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var missing = new AssetSummary(new AssetGuid(Guid.NewGuid()), AssetType.Material, "assets:missing.material.txt");
            browser.CompleteList(browser.BeginList(), Outcome<IReadOnlyList<AssetSummary>, AssetError>.Ok(catalog.Append(missing).ToArray()));
            typeof(MainWindow).GetMethod("RenderAssets", flags)!.Invoke(window, null);
            await Scan(unused);
            Check("incomplete empty cannot claim zero references", browser.DependentResult is { Complete: false, Matches.Count: 0 } &&
                status.Text!.StartsWith("Check incomplete", StringComparison.Ordinal));
            await Capture("incomplete-empty", status);
            await Scan(texture);
            Check("incomplete scan retains verified rows", browser.DependentResult is { Complete: false, Matches.Count: > 0 } &&
                status.Text!.StartsWith("Check incomplete", StringComparison.Ordinal));
            await Capture("incomplete-with-matches", results);

            var materialRow = matching[0].Material;
            var unresolved = new AssetReferenceRow(materialRow, null, "Unsupported");
            var largeResult = Enumerable.Range(1, 3000).Select(index => new AssetReferenceRow(
                materialRow with { Guid = new AssetGuid(new Guid(index, 119, 0, new byte[8])), DisplayName = "Material " + index },
                TextureReferenceSlot.BaseColor)).Prepend(unresolved).ToArray();
            var testScan = browser.BeginDependents(generation)!;
            browser.CompleteDependents(testScan, new(largeResult, false));
            typeof(MainWindow).GetMethod("UpdateReferences", flags)!.Invoke(window, null);
            results.BringIntoView();
            await NameUiWait(() => results.ContainerFromItem(unresolved) is ListBoxItem, "unsupported slot row realized");
            var unsupportedRow = (ListBoxItem)results.ContainerFromItem(unresolved)!;
            Check("host without a complete material projection keeps a non-navigable unresolved edge",
                !unsupportedRow.GetVisualDescendants().OfType<Button>().Any() &&
                unsupportedRow.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("Slot unavailable") == true) &&
                status.Text!.StartsWith("Check incomplete", StringComparison.Ordinal));
            results.ScrollIntoView(largeResult[^1]);
            await NameUiWait(() => results.ContainerFromItem(largeResult[^1]) is ListBoxItem, "last reference row realized");
            Check("reference result list virtualizes thousands of rows", results.ItemCount == largeResult.Length &&
                results.GetVisualDescendants().OfType<ListBoxItem>().Count() < 50);
        }

        Check("navigation did not change material or scene, history or Runtime generation", peer.Authoring.DocumentState().Value == before &&
            peer.Control.Status().SceneGeneration == beforeRuntime.SceneGeneration && peer.Assets.MaterialReadWithCombinedMaps(material).Value == recipe &&
            Field<Selection>("_selection").Nodes.SequenceEqual(selection) && !Field<Button>("_undo").IsEnabled &&
            !Field<Button>("_redo").IsEnabled && NameUiField<Window>(window, "_materialWindow") is null);

        async Task Capture(string name, Control control)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0119_CAPTURE_DIR") is not string folder) return;
            Directory.CreateDirectory(folder);
            window.Activate();
            control.BringIntoView();
            File.WriteAllText(Path.Combine(folder, name + ".ready"), runtime.Launch.WorkDirectory);
            await NameUiWait(() => File.Exists(Path.Combine(folder, name + ".done")), "native capture " + name, 180);
        }
    }

    private static async Task CheckTextureReimportUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        void Check(string label, bool ok, string detail = "") => checks.Add(new(label, ok, detail));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var mode = Environment.GetEnvironmentVariable("ATLANTIS_0116_MODE");
        if (mode is not ("valid" or "invalid" or "preview" or "rename" or "rename-reimport" or "rename-final"))
            throw new InvalidOperationException("Invalid UI fixture mode.");
        bool renamedGeneration = mode is "rename-reimport" or "rename-final";
        const string alias = "harbor_blue";
        await NameUiWait(() => Field<RuntimeProcess>("_runtime") is { } runtime && File.Exists(runtime.SessionPath) &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count != 0, "texture Runtime", 90);
        var launch = Field<RuntimeProcess>("_runtime");
        work(launch.Launch.WorkDirectory);
        Check("real hosted Windows Editor at 100%", window.IsVisible && GetDpiForWindow(window.TryGetPlatformHandle()!.Handle) == 96 &&
            launch.Launch.ParentWindow is not null);
        using var observer = RemoteSession.Connect(SessionFile.Read(launch.SessionPath));
        var generation = observer.Assets.RebuildStatus().Value!.ActiveGeneration;
        Check("explicitly selected named generation", generation is GenerationId active &&
            active.ToString() == Environment.GetEnvironmentVariable("ATLANTIS_0116_GENERATION"), generation?.ToString() ?? "");
        var texture = AssetGuid.Parse("01160116-0001-4116-8116-011601160001");
        var material = AssetGuid.Parse("01160116-0002-4116-8116-011601160002");
        var otherMaterial = AssetGuid.Parse("01160116-0003-4116-8116-011601160003");
        var mesh = AssetGuid.Parse("58e57a64-ad60-4925-b6d6-6561540e8476");
        var catalog = observer.Assets.ListAssets().Value;
        Check("same registered texture GUID and material bindings",
            observer.Assets.GetAsset(texture).Value!.Source == "content:texture_probe_color/source.png" &&
            observer.Assets.GetAsset(material).Value!.Dependencies.SequenceEqual(new[] { texture }) &&
            observer.Assets.GetAsset(otherMaterial).Value!.Dependencies.SequenceEqual(new[] { texture }));
        var list = Field<ListBox>("_assetsList");
        Field<TabControl>("_assetTabs").SelectedIndex = 1;
        await NameUiWait(() => Field<AssetBrowser>("_assetBrowser").State == "Ready", "catalog ready");
        var search = Field<TextBox>("_assetSearch");

        async Task RevealAsset(AssetGuid id)
        {
            search.Text = id.ToString();
            await NameUiWait(() => list.Items.OfType<AssetSummary>().Any(item => item.Guid == id), "asset visible");
            list.SelectedItem = list.Items.OfType<AssetSummary>().Single(item => item.Guid == id);
        }
        async Task Capture(string label, Control surface)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0116_CAPTURE") is not { } helper) return;
            surface.BringIntoView();
            await Task.Delay(400);
            var start = new System.Diagnostics.ProcessStartInfo("python") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(helper);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(Path.Combine(launch.Launch.WorkDirectory, label + "-window.png"));
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Check(label + " native capture", process.ExitCode == 0);
        }
        async Task<byte[]> Preview(string label)
        {
            await RevealAsset(mesh);
            var choice = Field<ComboBox>("_previewMaterial");
            choice.SelectedItem = choice.Items.OfType<AssetSummary>().Single(item => item.Guid == material);
            var preview = Field<Button>("_previewPair");
            await NameUiWait(() => preview.IsEnabled, "paired preview available");
            Click(preview);
            var view = Field<Image>("_previewImage");
            var state = Field<TextBlock>("_previewState");
            await NameUiWait(() => view.Source is not null && view.IsVisible &&
                state.Text?.Contains(material.ToString()) == true, "existing paired preview", 45);
            var png = observer.Assets.PreviewMeshMaterial(mesh, material).Value!.PngBytes;
            File.WriteAllBytes(Path.Combine(launch.Launch.WorkDirectory, label + ".png"), png);
            Check(label + " shows the originally bound material", png.Length > 0);
            await Capture(label, view);
            return png;
        }

        window.Activate();
        if (renamedGeneration)
        {
            search.Text = alias;
            await NameUiWait(() => list.Items.OfType<AssetSummary>().Any(item => item.Guid == texture), "search by new label");
            var found = list.Items.OfType<AssetSummary>().Single(item => item.Guid == texture);
            list.SelectedItem = found;
            Check("search resolves same GUID; name and original source are separate", found.DisplayName == alias &&
                found.Source == "content:texture_probe_color/source.png" &&
                observer.Assets.GetAsset(texture).Value?.DisplayName == alias &&
                Field<TextBlock>("_assetTitle").Text == alias);
            await Capture("search-by-new-name", list);
            search.Text = "texture_probe_color/source.png";
            await NameUiWait(() => list.Items.OfType<AssetSummary>().Any(item => item.Guid == texture), "search by original path");
            Check("original path search stays usable", list.Items.OfType<AssetSummary>().Single().Guid == texture);
            await RevealAsset(texture);
            Check("GUID search stays usable", list.SelectedItem is AssetSummary row && row.Guid == texture);
        }
        var before = await Preview("before");
        if (mode is "preview" or "rename-final") return;
        await RevealAsset(texture);
        if (mode == "rename")
        {
            var rename = Field<Button>("_renameTexture");
            var confirmRename = Field<Button>("_renamePublish");
            var label = Field<TextBox>("_renameLabel");
            var status = Field<TextBlock>("_rebuildState");
            async Task EditName(string proposed)
            {
                await NameUiWait(() => rename.IsEnabled && rename.IsEffectivelyVisible, "rename action ready");
                Click(rename);
                await NameUiWait(() => label.IsEffectivelyVisible && label.IsFocused, "rename input focus");
                label.Text = proposed;
                Check("rename draft shows stable original inbox path",
                    Field<SelectableTextBlock>("_renamePath").Text?.Contains("inbox/probe_color/source.png") == true);
                await NameUiWait(() => confirmRename.IsEnabled, "rename confirmation ready");
            }

            await EditName("probe_other");
            Click(confirmRename);
            await NameUiWait(() => status.Text?.Contains("NameConflict") == true, "rename collision");
            Check("duplicate refusal leaves name unchanged", observer.Assets.GetAsset(texture).Value!.DisplayName is null);
            await Capture("duplicate-refused", status);

            await EditName(alias);
            var worker = Field<EditorWorker>("_worker");
            using var entered = new System.Threading.ManualResetEventSlim();
            using var release = new System.Threading.ManualResetEventSlim();
            var enqueue = typeof(EditorWorker).GetMethod("Enqueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            enqueue.Invoke(worker, [new Action<RemoteSession>(_ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(8)); })]);
            try
            {
                await NameUiWait(() => entered.IsSet, "worker operation latched");
                Click(confirmRename);
                search.Text = "probe_other";
            }
            finally { release.Set(); }
            await NameUiWait(() => status.Text?.Contains("canceled before sending", StringComparison.OrdinalIgnoreCase) == true,
                "queued rename canceled before wire send");
            Check("canceled rename leaves no job in the Runtime", observer.Assets.RebuildStatus().Value!.Job is null);

            await RevealAsset(texture);
            await EditName(alias);
            await Capture("rename-original-inbox", label);
            Click(confirmRename);
            await NameUiWait(() => status.Text?.Contains(" · Succeeded") == true, "rename published", 140);
            var receipt = observer.Assets.RebuildStatus().Value!;
            Check("rename publishes a distinct generation for the original GUID",
                receipt.Job?.Asset == texture && receipt.Job.Generation is GenerationId renamed && renamed != generation &&
                receipt.ActiveGeneration == generation && status.Text?.Contains("--asset-generation " + renamed) == true);
            File.WriteAllText(Path.Combine(launch.Launch.WorkDirectory, "published-generation.txt"), receipt.Job!.Generation!.Value.ToString());
            search.Text = alias;
            Check("attached Runtime cannot search for the new name", list.Items.OfType<AssetSummary>().All(item => item.Guid != texture) &&
                observer.Assets.GetAsset(texture).Value!.DisplayName is null);
            await Capture("published-awaiting-restart", status);
            var afterRename = await Preview("attached-after");
            Check("same attached Runtime still draws original pixels", before.SequenceEqual(afterRename));
            return;
        }
        var build = window.GetVisualDescendants().OfType<Expander>()
            .Single(expander => Equals(expander.Header, "Rebuild / Reimport"));
        build.IsExpanded = true;
        var affect = Field<Button>("_affectedMaterials");
        await NameUiWait(() => affect.IsEffectivelyVisible && affect.IsEnabled, "affected material action ready");
        Click(affect);
        var impact = Field<TextBlock>("_affectedMaterialsState");
        await NameUiWait(() => impact.Text?.StartsWith("Complete:") == true, "complete direct dependency scan", 90);
        Check("complete result lists exactly the two known materials once",
            impact.Text!.Split('\n').Length == 3 && impact.Text!.Contains(material.ToString()) &&
            impact.Text.Contains(otherMaterial.ToString()), impact.Text);
        var action = Field<Button>("_rebuildStart");
        Check("reimport action uses original inbox path", Equals(action.Content, "Reimport PNG") &&
            Field<TextBlock>("_reimportInput").Text?.Contains("inbox/probe_color/source.png") == true);
        Click(action);
        Check("pending job blocks another submission", !action.IsEnabled);
        var state = Field<TextBlock>("_rebuildState");
        await NameUiWait(() => state.Text?.Contains(mode == "invalid" ? " · Failed" : " · Succeeded") == true,
            "Editor job settles", 140);
        var terminal = observer.Assets.RebuildStatus().Value!;
        Check("settled named job matches input and active generation is unchanged", terminal.Job?.Asset == texture &&
            terminal.ActiveGeneration == generation, state.Text ?? "");
        if (mode == "invalid")
        {
            Check("bad PNG fails cleanly with correction and retry guidance", terminal.Job?.State == RebuildState.Failed &&
                terminal.Job.Generation is null && state.Text?.Contains("Correct inbox/probe_color/source.png and retry") == true);
        }
        else
        {
            Check("successful job reports explicit restart and a distinct named generation", terminal.Job?.State == RebuildState.Succeeded &&
                terminal.Job.Generation is GenerationId generated && generated != generation &&
                state.Text?.Contains("--asset-generation " + generated) == true);
            File.WriteAllText(Path.Combine(launch.Launch.WorkDirectory, "published-generation.txt"), terminal.Job!.Generation!.Value.ToString());
        }
        await Capture("settled", state);
        var after = await Preview("attached-after");
        Check("same attached Runtime still previews the old version", before.SequenceEqual(after));
    }

    private static async Task CheckAssetRebuildUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        await NameUiWait(() => NameUiField<RuntimeProcess>(window, "_runtime") is { } process &&
            File.Exists(process.SessionPath), "managed Runtime session");
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        work(Path.GetDirectoryName(runtime.SessionPath)!);
        var tabs = NameUiField<TabControl>(window, "_assetTabs")!;
        tabs.SelectedIndex = 1;
        var browser = NameUiField<AssetBrowser>(window, "_assetBrowser")!;
        await NameUiWait(() => browser.State == "Ready", "managed asset catalog", 60);
        var row = browser.Visible.First(a => a.Source == "assets:materials/pbr_dielectric_rough.material.txt");
        NameUiField<ListBox>(window, "_assetsList")!.SelectedItem = row;
        var start = NameUiField<Button>(window, "_rebuildStart")!;
        var state = NameUiField<TextBlock>(window, "_rebuildState")!;
        await NameUiWait(() => start.IsEnabled, "selected producer is actionable");
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Add(new("pending request disables duplicate rebuild", !start.IsEnabled));
        await NameUiWait(() => state.Text?.Contains(" · Running", StringComparison.Ordinal) == true, "running receipt", 30);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var running = await Task.Run(() => observer.Assets.RebuildStatus());
        checks.Add(new("SDK observes the same admitted job as Assets",
            running.IsOk && running.Value?.Job is { } known && known.Asset == row.Guid &&
            state.Text!.Contains(known.Id.ToString(), StringComparison.Ordinal)));
        await NameUiWait(() => state.Text?.Contains(" · Succeeded", StringComparison.Ordinal) == true,
            "Assets observes published generation", 180);
        var terminal = await Task.Run(() => observer.Assets.RebuildStatus(running.Value!.Job!.Id));
        checks.Add(new("publication includes explicit restart guidance",
            terminal.Value?.Job?.Generation is GenerationId generation &&
            state.Text!.Contains("--asset-generation " + generation, StringComparison.Ordinal)));
        checks.Add(new("publication does not select active generation or replace Assets selection",
            terminal.IsOk && terminal.Value?.ActiveGeneration?.ToString() == runtime.Launch.AssetGeneration &&
            browser.Selected == row.Guid));
    }

    private static async Task CheckSaveAsUi(MainWindow window, List<NameUiCheck> checks)
    {
        string session = Environment.GetEnvironmentVariable("ATLANTIS_0088_UI_SESSION") ?? throw new InvalidOperationException("An opt-in Runtime session is required.");
        string name = Environment.GetEnvironmentVariable("ATLANTIS_0088_UI_NAME") ?? "editorcopy";
        await NameUiWait(() => NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")?.Count > 0, "Save As authoring ready");
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(session)));
        DocumentInfo original = (await Task.Run(() => observer.Authoring.Document()))!;
        if (Environment.GetEnvironmentVariable("ATLANTIS_0088_UI_REOPENED_GUID") is { } expected)
        {
            checks.Add(new("copied scene opens with its own identity and fresh history",
                original.Scene.ToString() == expected && !NameUiField<Button>(window, "_undo")!.IsEnabled &&
                !NameUiField<Button>(window, "_redo")!.IsEnabled));
            return;
        }
        byte[] beforeSource = File.ReadAllBytes(original.SourcePath);
        var nodes = (await Task.Run(() => observer.Authoring.ListNodes())).Value;
        var subject = nodes.First();
        var row = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.First(x => x.Node == subject.Node);
        NameUiField<ListBox>(window, "_entities")!.SelectedItem = row;
        var worker = NameUiField<EditorWorker>(window, "_worker")!;
        await Task.Run(() => observer.Control.Pause());
        worker.CommitName(subject.Node, subject.Name, "Unsaved Save As fixture");
        var undo = NameUiField<Button>(window, "_undo")!;
        await NameUiWait(() => undo.IsEnabled, "fixture edit recorded");
        var before = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value;
        var nameBox = NameUiField<TextBox>(window, "_saveAsName")!;
        var action = NameUiField<Button>(window, "_saveAs")!;
        var notice = NameUiField<TextBlock>(window, "_saveAsState")!;
        await NameUiWait(() => NameUiField<TextBox>(window, "_nameBox") is not null, "Inspector name field ready");
        var draft = NameUiField<TextBox>(window, "_nameBox")!;
        const string unacceptedName = "Discarded Save As name draft";
        bool focusedDraft = draft.Focus() && draft.IsFocused;
        draft.Text = unacceptedName;
        bool movedFocus = nameBox.Focus() && nameBox.IsFocused;
        nameBox.Text = name;
        await NameUiWait(() => action.IsEnabled, "Save As ready");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Add(new("Save As disables duplicate activation while pending", !action.IsEnabled));
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string savedRoot = Path.Combine(Path.GetDirectoryName(original.SourcePath)!, "saved");
        if (Environment.GetEnvironmentVariable("ATLANTIS_0088_UI_LOSS_MARKER") is { } lossMarker)
        {
            await NameUiWait(() => notice.Text?.Contains("outcome unknown", StringComparison.Ordinal) == true, "Save As lost receipt");
            checks.Add(new("lost receipt tells the operator to inspect and wait for settlement before retrying",
                notice.Text!.Contains(name, StringComparison.Ordinal) && notice.Text.Contains("confirm settlement", StringComparison.Ordinal) &&
                !Directory.Exists(Path.Combine(savedRoot, "save_" + name))));
            File.WriteAllText(lossMarker, "observed");
            return;
        }
        await NameUiWait(() => notice.Text?.StartsWith("Saved copy ", StringComparison.Ordinal) == true, "Save As result");
        checks.Add(new("Save As reports the expected copy and launch", notice.Text!.Contains(Codec.SaveAsSource(name), StringComparison.Ordinal) &&
            notice.Text.Contains("--scene saved_scene", StringComparison.Ordinal)));
        string copy = File.ReadAllText(Path.Combine(savedRoot, "save_" + name, "scene.scene.txt"));
        checks.Add(new("normal focus loss discards the unaccepted name and preserves the accepted edit in the copy",
            focusedDraft && movedFocus && copy.Contains("Unsaved Save As fixture", StringComparison.Ordinal) &&
            !copy.Contains(unacceptedName, StringComparison.Ordinal)));
        checks.Add(new("Save As preserves the original source, history and paused apply", undo.IsEnabled &&
            before?.Request?.State == ApplyState.Pending && (await Task.Run(() => observer.Authoring.ApplyStatus())).Value == before &&
            await Task.Run(() => observer.Authoring.Document()) == original && File.ReadAllBytes(original.SourcePath).SequenceEqual(beforeSource)));
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => notice.Text?.Contains("NameConflict", StringComparison.Ordinal) == true, "duplicate name refused");
        checks.Add(new("conflict leaves the current document and history", undo.IsEnabled &&
            await Task.Run(() => observer.Authoring.Document()) == original && File.ReadAllBytes(original.SourcePath).SequenceEqual(beforeSource)));

        long lifetime = worker.MeshDocumentLifetime;
        if (await Task.Run(() => observer.Authoring.Open()) is not null) throw new InvalidOperationException("Fixture reopen refused.");
        await NameUiWait(() => worker.MeshDocumentLifetime != lifetime, "source reopened");
        string? stale = null;
        worker.SaveAs(name + "_stale", lifetime, (result, _) => stale = result);
        await NameUiWait(() => stale is not null, "stale copy settled");
        checks.Add(new("old document lifetime refuses Save As before sending", stale!.StartsWith("Save As refused", StringComparison.Ordinal) &&
            !Directory.Exists(Path.Combine(savedRoot, "save_" + name + "_stale"))));

        nameBox.Text = name + "_late";
        await NameUiWait(() => action.IsEnabled, "Save As after reopen");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var workerField = typeof(MainWindow).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        workerField.SetValue(window, null);
        const string replacementStatus = "Replacement session feedback";
        notice.Text = replacementStatus;
        try
        {
            bool drained = false;
            worker.QueryImport(null, _ => drained = true);
            await NameUiWait(() => drained, "old worker copy callback drained");
            checks.Add(new("late Save As feedback cannot replace current session state", notice.Text == replacementStatus &&
                File.Exists(Path.Combine(savedRoot, "save_" + name + "_late", "scene.scene.txt"))));
        }
        finally { workerField.SetValue(window, worker); }
    }

    private static async Task CheckNewSceneUi(MainWindow window, List<NameUiCheck> checks, bool enabled)
    {
        await NameUiWait(() => NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")?.Count > 0,
            "original authoring document ready", 60);
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime");
        string? lossMarker = Environment.GetEnvironmentVariable("ATLANTIS_0089_UI_LOSS_MARKER");
        string session = lossMarker is null ? runtime!.SessionPath :
            Environment.GetEnvironmentVariable("ATLANTIS_0089_UI_UPSTREAM")!;
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(session)));
        var original = (await Task.Run(() => observer.Authoring.Document()))!;
        string name = Environment.GetEnvironmentVariable("ATLANTIS_0089_UI_NAME") ?? "editorstarter";
        var box = NameUiField<TextBox>(window, "_newSceneName")!;
        var action = NameUiField<Button>(window, "_newScene")!;
        var notice = NameUiField<TextBlock>(window, "_newSceneState")!;
        var worker = NameUiField<EditorWorker>(window, "_worker")!;
        box.Text = name;
        string saved = Path.Combine(Path.GetDirectoryName(original.SourcePath)!, "saved", "save_" + name);
        if (!enabled)
        {
            var direct = await Task.Run(() => observer.Authoring.CreateScene(name));
            checks.Add(new("ordinary launch leaves creation disabled at both Editor and Runtime",
                !action.IsEnabled && !runtime!.Launch.AllowSceneSaveAs &&
                direct.Error == CreateSceneError.Unavailable && !Directory.Exists(saved)));
            return;
        }

        byte[] source = File.ReadAllBytes(original.SourcePath);
        var subject = (await Task.Run(() => observer.Authoring.ListNodes())).Value.First();
        await Task.Run(() => observer.Control.Pause());
        var selection = NameUiField<ListBox>(window, "_entities")!;
        selection.SelectedItem = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.First(r => r.Node == subject.Node);
        worker.CommitName(subject.Node, subject.Name, "Unsaved original 0089");
        var undo = NameUiField<Button>(window, "_undo")!;
        await NameUiWait(() => undo.IsEnabled && action.IsEnabled, "unsaved edit and creation action ready");
        var pending = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value;
        await NameUiWait(() => NameUiField<TextBox>(window, "_nameBox") is not null, "name draft control ready");
        var draft = NameUiField<TextBox>(window, "_nameBox")!;
        const string draftText = "Unsubmitted original 0089 draft";
        draft.Text = draftText;
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Add(new("in-flight creation disables a duplicate click", !action.IsEnabled));
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (lossMarker is not null)
        {
            await NameUiWait(() => notice.Text?.Contains("outcome unknown", StringComparison.Ordinal) == true,
                "Editor lost creation reply");
            checks.Add(new("loss reports the attempted path and settlement guidance, without claiming creation or opening",
                notice.Text!.Contains(name, StringComparison.Ordinal) &&
                notice.Text.Contains(Codec.SaveAsSource(name), StringComparison.Ordinal) &&
                notice.Text.Contains("confirm the previous request can no longer commit", StringComparison.Ordinal) &&
                !notice.Text.Contains("--scene saved_scene", StringComparison.Ordinal) && !Directory.Exists(saved)));
            checks.Add(new("lost reply preserves draft, accepted edit, history, source and pending apply",
                draft.Text == draftText && undo.IsEnabled && source.SequenceEqual(File.ReadAllBytes(original.SourcePath)) &&
                (await Task.Run(() => observer.Authoring.Document())) == original &&
                (await Task.Run(() => observer.Authoring.ListNodes())).Value.Any(n =>
                    n.Node == subject.Node && n.Name == "Unsaved original 0089") &&
                pending?.Request?.State == ApplyState.Pending &&
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value == pending));
            File.WriteAllText(lossMarker, "observed");
            return;
        }
        await NameUiWait(() => notice.Text?.StartsWith("Created ", StringComparison.Ordinal) == true, "creation receipt");
        string starter = File.ReadAllText(Path.Combine(saved, "scene.scene.txt"));
        checks.Add(new("explicit opt-in reaches the Runtime and result explains separate startup",
            runtime!.Launch.AllowSceneSaveAs && notice.Text!.Contains(Codec.SaveAsSource(name), StringComparison.Ordinal) &&
            notice.Text.Contains("--scene saved_scene", StringComparison.Ordinal) &&
            Directory.GetFiles(saved).Length == 2 && !starter.Contains("Unsaved original 0089", StringComparison.Ordinal)));
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => notice.Text?.Contains("NameConflict", StringComparison.Ordinal) == true, "creation conflict");
        checks.Add(new("success and refusal leave draft, source, history, document and pending projection intact",
            draft.Text == draftText && undo.IsEnabled && (selection.SelectedItem as HierarchyRow)?.Node == subject.Node &&
            source.SequenceEqual(File.ReadAllBytes(original.SourcePath)) &&
            await Task.Run(() => observer.Authoring.Document()) == original &&
            pending?.Request?.State == ApplyState.Pending &&
            (await Task.Run(() => observer.Authoring.ApplyStatus())).Value == pending));

        if (Environment.GetEnvironmentVariable("ATLANTIS_0089_UI_RELEASE") is { } release)
        {
            File.WriteAllText(release + ".ready", runtime!.SessionPath);
            await NameUiWait(() => File.Exists(release), "independent saved-slot workflow", 600);
            checks.Add(new("original source, unsaved edit and history survive the other Editor's workflow",
                undo.IsEnabled && source.SequenceEqual(File.ReadAllBytes(original.SourcePath)) &&
                (await Task.Run(() => observer.Authoring.Document())) == original &&
                (await Task.Run(() => observer.Authoring.ListNodes())).Value.Any(n =>
                    n.Node == subject.Node && n.Name == "Unsaved original 0089") &&
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value == pending));
        }

        long lifetime = worker.MeshDocumentLifetime;
        if (await Task.Run(() => observer.Authoring.Open()) is not null)
            throw new InvalidOperationException("Original fixture reopen refused.");
        await NameUiWait(() => worker.MeshDocumentLifetime != lifetime, "original document reopened");
        box.Text = name + "_late";
        await NameUiWait(() => action.IsEnabled, "creation remains eligible after document reopen");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var field = typeof(MainWindow).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(window, null);
        const string replacement = "Replacement session feedback";
        notice.Text = replacement;
        try
        {
            bool drained = false;
            worker.QueryImport(null, _ => drained = true);
            await NameUiWait(() => drained, "old worker creation callback drained");
            checks.Add(new("document reopen keeps creation valid; a late callback cannot overwrite a replacement session",
                notice.Text == replacement && File.Exists(Path.Combine(Path.GetDirectoryName(saved)!,
                    "save_" + name + "_late", "scene.scene.txt"))));
        }
        finally { field.SetValue(window, worker); }

        // Park the old worker before send, then exercise the replacement's Stop path.
        using var releaseWork = new System.Threading.ManualResetEventSlim(false);
        var parked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueue = typeof(EditorWorker).GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(worker, [new Action<RemoteSession>(_ =>
        {
            parked.TrySetResult(true);
            releaseWork.Wait(TimeSpan.FromSeconds(10));
        })]);
        try
        {
            await parked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            worker.CreateScene(name + "_unsent", (_, _) => { });
            worker.Stop();
        }
        finally { releaseWork.Set(); }
        worker.Dispose();
        checks.Add(new("replacing a parked session discards queued creation before it can publish",
            !Directory.Exists(Path.Combine(Path.GetDirectoryName(saved)!, "save_" + name + "_unsent"))));
    }

    private static async Task CheckAddMeshUi(MainWindow window, List<NameUiCheck> checks, Action<string> work, bool newScene = false)
    {
        await NameUiWait(() => NameUiField<RuntimeProcess>(window, "_runtime") is { } process &&
            File.Exists(process.SessionPath) && NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")?.Count > 0,
            "activated Runtime and authoring document", 60);
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        work(runtime.Launch.WorkDirectory);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var info = (await Task.Run(() => observer.Authoring.Document()))!;
        var allowed = Environment.GetEnvironmentVariable("ATLANTIS_0086_DISPOSABLE_SCENE");
        if (allowed is null || info.Provenance != Provenance.HandAuthored ||
            !Path.GetFullPath(allowed).Equals(Path.GetFullPath(info.SourcePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An explicit disposable scene is required.");
        byte[] originalSource = File.ReadAllBytes(info.SourcePath);
        bool retainDisposableSave = false;
        var assets = (await Task.Run(() => observer.Assets.ListAssets())).Value;
        string meshSource = Environment.GetEnvironmentVariable("ATLANTIS_0087_MESH_SOURCE") ?? "content:managed_sample/source.gltf#mesh/0/0";
        var mesh = assets.Single(a => a.Source == meshSource);
        var original = (await Task.Run(() => observer.Authoring.ListNodes())).Value.Select(n => n.Node).ToHashSet();
        var tabs = NameUiField<TabControl>(window, "_assetTabs")!;
        var list = NameUiField<ListBox>(window, "_assetsList")!;
        var add = NameUiField<Button>(window, "_addMesh")!;
        var state = NameUiField<TextBlock>(window, "_addMeshState")!;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Check(string label, bool ok) => checks.Add(new(label, ok));
        Task<ApplySnapshot> ApplyView() => Task.Run(() => observer.Authoring.ApplyStatus().Value!);
        Task<(ulong Count, byte[] Image)> Capture(string label) => Task.Run(() =>
        {
            string path = Path.Combine(runtime.Launch.WorkDirectory, label + ".png");
            var result = observer.Control.Step(new StepRequest(1, path));
            var data = result.Report?.Data ?? throw new InvalidOperationException("Capture failed.");
            return ((ulong)data.DrawItemCount, File.ReadAllBytes(path));
        });
        string? withheld = Environment.GetEnvironmentVariable("ATLANTIS_0087_WITHHOLD_MESH");
        string? backup = withheld is null ? null : withheld + ".0087-test";
        try
        {
            tabs.SelectedIndex = 1;
            await NameUiWait(() => NameUiField<AssetBrowser>(window, "_assetBrowser")?.State == "Ready", "catalog ready");
            var visible = NameUiField<AssetBrowser>(window, "_assetBrowser")!.Visible;
            list.SelectedItem = visible.First(a => a.Type != AssetType.Mesh);
            Check("non-mesh is ineligible", !add.IsEnabled);
            list.SelectedItem = visible.Single(a => a.Guid == mesh.Guid);
            await NameUiWait(() => add.IsEnabled, "selected mesh eligible");
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Search name, path or GUID");
            search.Text = "no mesh matches this fixture";
            var browser = NameUiField<AssetBrowser>(window, "_assetBrowser")!;
            await NameUiWait(() => browser.Visible.Count == 0, "search filter observed");
            Check("filtering out the mesh disables Add", !add.IsEnabled);
            search.Text = "";
            await NameUiWait(() => browser.Visible.Any(a => a.Guid == mesh.Guid), "search cleared");
            list.SelectedItem = browser.Visible.Single(a => a.Guid == mesh.Guid);
            list.SelectedItem = null;
            Check("deselection disables Add", !add.IsEnabled);
            list.SelectedItem = visible.Single(a => a.Guid == mesh.Guid);
            await NameUiWait(() => add.IsEnabled, "mesh reselected");
            await Task.Run(() => observer.Control.Pause());
            var before = await Capture("mesh-add-before");
            if (newScene) Check("new Editor opened a camera-only scene with fresh history and no selection",
                original.Count == 1 && before.Count == 0 &&
                NameUiField<ListBox>(window, "_entities")!.SelectedItem is null &&
                !NameUiField<Button>(window, "_undo")!.IsEnabled && !NameUiField<Button>(window, "_redo")!.IsEnabled);
            var initial = await ApplyView();
            if (withheld is not null) File.Move(withheld, backup!);
            Click(add);
            Check("duplicate click while submitting is disabled", !add.IsEnabled);
            Click(add);
            await NameUiWait(() => state.Text?.StartsWith("Added ", StringComparison.Ordinal) == true, "document commit");
            var nodes = (await Task.Run(() => observer.Authoring.ListNodes())).Value;
            var node = nodes.Single(n => !original.Contains(n.Node));
            var schema = await Task.Run(() => observer.Authoring.Schema);
            var doc = await Task.Run(() => new RemoteAuthoringDocument(observer.Authoring, observer));
            var meshAddress = SceneSchema.AddressOf(schema, node.Node, "Renderable", "meshAsset")!.Value;
            var material = SceneSchema.AddressOf(schema, node.Node, "Renderable", "materialAsset")!.Value;
            Check("one unnamed root, identity Transform and absent material", nodes.Count == original.Count + 1 &&
                node.Parent is null && node.Name == "" && (await Task.Run(() => TransformMath.LocalOf(doc, node.Node))) == LocalTransform.Identity &&
                (await Task.Run(() => doc.GetProperty(meshAddress)))?.AsAsset() == mesh.Guid &&
                (await Task.Run(() => doc.GetProperty(material)))?.IsAbsent == true);
            await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node.Node, "new node selected");
            Check("Assets tab and mesh selection retained", tabs.SelectedIndex == 1 && (list.SelectedItem as AssetSummary)?.Guid == mesh.Guid);
            var pending = await ApplyView();
            Check("commit precedes paused Runtime swap", pending.Request?.State == ApplyState.Pending && pending.Projection == initial.Projection);
            var rendered = await Capture("mesh-add-applied");
            if (withheld is not null)
            {
                await NameUiWait(async () => (await ApplyView()).Request?.State == ApplyState.Failed, "correlated reload failure");
                Check("failed reload preserves projection, node and Undo", (await ApplyView()).Projection == initial.Projection &&
                    rendered.Count == before.Count && (await Task.Run(() => doc.GetProperty(meshAddress)))?.AsAsset() == mesh.Guid &&
                    NameUiField<Button>(window, "_undo")!.IsEnabled);
                File.Move(backup!, withheld);
                var retry = NameUiField<Button>(window, "_retryApply")!;
                await NameUiWait(() => retry.IsEnabled, "Retry available");
                Click(retry);
                await NameUiWait(async () => (await ApplyView()).Request is { State: ApplyState.Pending } request &&
                    request.Receipt != pending.Request?.Receipt, "new retry receipt");
                rendered = await Capture("mesh-add-retried");
            }
            await NameUiWait(async () => (await ApplyView()).Request?.State == ApplyState.Applied, "applied receipt");
            Check("one new rendered mesh", rendered.Count == before.Count + 1 && !rendered.Image.SequenceEqual(before.Image));
            await Task.Run(() => observer.Control.Resume());
            Click(NameUiField<Button>(window, "_undo")!);
            await NameUiWait(async () => !(await Task.Run(() => observer.Authoring.ListNodes())).Value.Any(n => n.Node == node.Node) &&
                (await ApplyView()).Request is { State: ApplyState.Applied } undo && undo.Receipt.DocumentRevision == (await ApplyView()).CurrentDocumentRevision,
                "Undo removed node and applied");
            await Task.Run(() => observer.Control.Pause());
            Check("Undo removes the draw", (await Capture("mesh-add-undo")).Count == before.Count);
            await Task.Run(() => observer.Control.Resume());
            Click(NameUiField<Button>(window, "_redo")!);
            await NameUiWait(async () => (await Task.Run(() => doc.GetProperty(meshAddress)))?.AsAsset() == mesh.Guid &&
                (await ApplyView()).Request is { State: ApplyState.Applied } redo && redo.Receipt.DocumentRevision == (await ApplyView()).CurrentDocumentRevision,
                "Redo restores same GUID and applies");
            await Task.Run(() => observer.Control.Pause());
            Check("Redo restores the draw and material absence", (await Capture("mesh-add-redo")).Count == rendered.Count &&
                (await Task.Run(() => doc.GetProperty(material)))?.IsAbsent == true);
            if (newScene)
            {
                var newWorker = NameUiField<EditorWorker>(window, "_worker")!;
                var entityList = NameUiField<ListBox>(window, "_entities")!;
                entityList.SelectedItem = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.First(r => r.Node == node.Node);
                newWorker.CommitName(node.Node, "", "Mesh after new scene");
                await NameUiWait(async () => (await Task.Run(() => observer.Authoring.ListNodes())).Value
                    .Any(n => n.Node == node.Node && n.Name == "Mesh after new scene"), "restored object edited");
                await NameUiWait(async () => (await ApplyView()).Request?.State == ApplyState.Pending,
                    "edited object awaiting apply");
                await Capture("new-scene-edited");
                await NameUiWait(async () => (await ApplyView()).Request?.State == ApplyState.Applied, "edit applied");
                Click(NameUiField<Button>(window, "_save")!);
                await NameUiWait(() => File.ReadAllText(info.SourcePath).Contains("Mesh after new scene", StringComparison.Ordinal),
                    "edited object saved");
                if (await Task.Run(() => observer.Authoring.Open()) is not null) throw new InvalidOperationException("Saved source reopen refused.");
                await NameUiWait(() => !NameUiField<Button>(window, "_undo")!.IsEnabled &&
                    !NameUiField<Button>(window, "_redo")!.IsEnabled, "reopen clears local history");
                var reopenedNodes = (await Task.Run(() => observer.Authoring.ListNodes())).Value;
                Check("saved source reopens with the same camera and edited mesh identities",
                    reopenedNodes.Any(n => original.Contains(n.Node)) &&
                    reopenedNodes.Any(n => n.Node == node.Node && n.Name == "Mesh after new scene") &&
                    (await Task.Run(() => doc.GetProperty(meshAddress)))?.AsAsset() == mesh.Guid);
                retainDisposableSave = checks.All(c => c.Ok);
                return;
            }
            Click(NameUiField<Button>(window, "_save")!);
            await NameUiWait(() => File.ReadAllText(info.SourcePath).Contains(node.Node.ToString(), StringComparison.Ordinal), "Save writes node GUID");
            Check("saved source contains both GUIDs", File.ReadAllText(info.SourcePath).Contains(mesh.Guid.ToString(), StringComparison.Ordinal));
            using var restarted = RuntimeProcess.Start(runtime.Launch with { ParentWindow = null, WorkDirectory = RuntimeProcess.NewWorkDirectory() });
            using var reopened = await Task.Run(() => RemoteSession.Connect(restarted.WaitForSession(TimeSpan.FromSeconds(60))));
            Check("fresh Runtime opens the saved node and mesh", await Task.Run(() => reopened.Authoring.Open() is null &&
                reopened.Authoring.GetProperty(meshAddress).Value.AsAsset() == mesh.Guid));
            await Task.Run(() => reopened.Control.Pause());
            var savedApply = await Task.Run(() => reopened.Authoring.ApplyTracked());
            var fresh = await Task.Run(() => reopened.Control.Step(new StepRequest(1, Path.Combine(runtime.Launch.WorkDirectory, "mesh-add-reopened.png"))));
            Check("fresh Runtime applies saved source and renders the same extra draw", savedApply.IsOk &&
                (await Task.Run(() => reopened.Authoring.ApplyStatus(savedApply.Value!.Id))).Value?.Request?.State == ApplyState.Applied &&
                (ulong?)fresh.Report?.Data.DrawItemCount == rendered.Count);
            restarted.CloseMainWindow();
            async Task Rename(string name)
            {
                await Task.Run(() =>
                {
                    observer.Authoring.Submit(new SetNodeName(node.Node, name));
                    if (observer.Authoring.DrainFailures().Count != 0) throw new InvalidOperationException("External rename refused.");
                });
                await NameUiWait(() => NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!
                    .Any(row => row.Node == node.Node && row.Label.Contains(name, StringComparison.Ordinal)), "external rename observed");
            }
            await Rename("Mesh add external edit");
            Click(NameUiField<Button>(window, "_undo")!);
            var editNotice = NameUiField<TextBlock>(window, "_editLine")!;
            await NameUiWait(() => editNotice.Text?.Contains("changed elsewhere", StringComparison.OrdinalIgnoreCase) == true,
                "external edit blocks Undo");
            Check("conflicted Undo keeps the mesh", (await Task.Run(() => doc.GetProperty(meshAddress)))?.AsAsset() == mesh.Guid);
            await Rename("");
            var worker = NameUiField<EditorWorker>(window, "_worker")!;
            long lifetime = worker.MeshDocumentLifetime;
            byte[] saved = File.ReadAllBytes(info.SourcePath);
            try
            {
                File.WriteAllText(info.SourcePath, "invalid disposable scene");
                Check("refused reopen leaves the document lifetime intact", await Task.Run(() => observer.Authoring.Open()) is not null &&
                    worker.MeshDocumentLifetime == lifetime);
            }
            finally { File.WriteAllBytes(info.SourcePath, saved); }
            Check("same source reopened", await Task.Run(() => observer.Authoring.Open()) is null);
            await NameUiWait(() => worker.MeshDocumentLifetime != lifetime, "same-source reopen invalidates lifetime");
            string? stale = null;
            worker.AddMesh(mesh.Guid, lifetime, (_, notice) => stale = notice);
            await NameUiWait(() => stale is not null, "stale add settled");
            Check("old lifetime refuses before submission", stale!.StartsWith("Add refused", StringComparison.Ordinal) &&
                (await Task.Run(() => observer.Authoring.ListNodes())).Value.Count == original.Count + 1 &&
                !NameUiField<Button>(window, "_undo")!.IsEnabled);

            await NameUiWait(() => add.IsEnabled, "add eligible after reopen");
            Click(add);
            var workerField = typeof(MainWindow).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!;
            workerField.SetValue(window, null);
            const string replacementStatus = "Replacement session feedback";
            state.Text = replacementStatus;
            EntityGuid? previousSelection = NameUiField<Selection>(window, "_selection")?.Node;
            try
            {
                bool drained = false;
                worker.QueryImport(null, _ => drained = true);
                await NameUiWait(() => drained, "old worker add callback drained");
                Check("late add feedback cannot replace the current action state", state.Text == replacementStatus &&
                    NameUiField<Selection>(window, "_selection")?.Node == previousSelection &&
                    (await Task.Run(() => observer.Authoring.ListNodes())).Value.Count == original.Count + 2);
            }
            finally { workerField.SetValue(window, worker); }
        }
        finally
        {
            if (backup is not null && File.Exists(backup)) File.Move(backup, withheld!);
            if (!retainDisposableSave) File.WriteAllBytes(info.SourcePath, originalSource);
        }
    }

    private static async Task CheckImportedMeshUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        await NameUiWait(() => NameUiField<RuntimeProcess>(window, "_runtime") is { } process &&
            File.Exists(process.SessionPath) && NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")?.Count > 0,
            "imported generation and Hierarchy", 60);
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        work(Path.GetDirectoryName(runtime.SessionPath)!);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var status = await Task.Run(() => observer.Assets.ImportStatus());
        checks.Add(new("SDK reads the selected import generation",
            status.IsOk && status.Value?.ActiveGeneration?.ToString() == runtime.Launch.AssetGeneration));
        if (Environment.GetEnvironmentVariable("ATLANTIS_0086_UI_INBOX_NAME") is string inbox)
        {
            var tabs = NameUiField<TabControl>(window, "_assetTabs")!;
            tabs.SelectedIndex = 1;
            NameUiField<TextBox>(window, "_importName")!.Text = inbox;
            var register = NameUiField<Button>(window, "_importRegister")!;
            await NameUiWait(() => register.IsEnabled, "import action is available");
            register.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var display = NameUiField<TextBlock>(window, "_importState")!;
            await NameUiWait(() => display.Text?.Contains(" · Succeeded", StringComparison.Ordinal) == true,
                "Assets panel observes the published import", 150);
            var observed = await Task.Run(() => observer.Assets.ImportStatus());
            checks.Add(new("Assets panel and SDK agree on the job and published generation",
                observed.IsOk && observed.Value?.Job is { Generation: GenerationId published } job && job.Name == inbox &&
                display.Text!.Contains(job.Id.ToString(), StringComparison.Ordinal) &&
                display.Text.Contains("--asset-generation " + published, StringComparison.Ordinal) &&
                observed.Value.ActiveGeneration?.ToString() == runtime.Launch.AssetGeneration));
            tabs.SelectedIndex = 0;
        }
        var assets = (await Task.Run(() => observer.Assets.ListAssets())).Value;
        var mesh = assets.Single(a => a.Source == "content:managed_sample/source.gltf#mesh/0/0");
        var schema = await Task.Run(() => observer.Authoring.Schema);
        TypeId renderable = SceneSchema.TypeOf(schema, "Renderable")!.Value;
        var subject = await Task.Run(() => observer.Authoring.ListNodes().Value
            .First(n => observer.Authoring.ListComponents(n.Node).Value.Contains(renderable)).Node);
        var rows = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!;
        NameUiField<ListBox>(window, "_entities")!.SelectedItem = rows.First(r => r.Node == subject);
        await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == subject,
            "renderable Inspector");
        var address = SceneSchema.AddressOf(schema, subject, "Renderable", "meshAsset")!.Value;
        var document = await Task.Run(() => new RemoteAuthoringDocument(observer.Authoring, observer));
        AssetGuid Read() => document.GetProperty(address)!.Value.AsAsset();
        var original = await Task.Run(Read);
        var info = (await Task.Run(() => observer.Authoring.Document()))!;
        var allowed = Environment.GetEnvironmentVariable("ATLANTIS_0086_DISPOSABLE_SCENE");
        if (allowed is null || info.Provenance != Provenance.HandAuthored ||
            !Path.GetFullPath(allowed).Equals(Path.GetFullPath(info.SourcePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test requires an explicitly named disposable hand-authored scene");
        byte[] source = File.ReadAllBytes(info.SourcePath);
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Task<ulong> Generation() => Task.Run(() => observer.Control.Status().SceneGeneration);
        Task<byte[]> Capture(string name) => Task.Run(() =>
        {
            string path = Path.Combine(runtime.Launch.WorkDirectory, name + ".png");
            observer.Control.Pause();
            try
            {
                var step = observer.Control.Step(new StepRequest(1, path));
                if (step.Report?.Image is null || step.Report.Data.DrawItemCount == 0)
                    throw new InvalidOperationException("No rendered capture for " + name);
                return File.ReadAllBytes(path);
            }
            finally { observer.Control.Resume(); }
        });
        async Task WaitEdit(AssetGuid expected, ulong before, string label)
        {
            await NameUiWait(async () => await Task.Run(Read) == expected && await Generation() > before, label, 60);
            checks.Add(new(label, true));
        }

        try
        {
            var renderedBefore = await Capture("original-mesh");
            var row = InspectorRow(window, "Renderable.meshAsset");
            Click(row.Children.OfType<Button>().Single(b => b.Content?.ToString() == "Choose…"));
            AssetReferencePickerWindow? Picker() => NameUiField<AssetReferencePickerWindow>(window, "_referenceWindow");
            await NameUiWait(() => Picker() is { } p && PickerField<AssetBrowser>(p, "_browser").State == "Ready",
                "mesh picker uses activated catalog");
            var picker = Picker()!;
            var browser = PickerField<AssetBrowser>(picker, "_browser");
            PickerField<ListBox>(picker, "_list").SelectedItem = browser.Visible.Single(a => a.Guid == mesh.Guid);
            await NameUiWait(() => browser.Details?.Guid == mesh.Guid, "imported mesh detail");
            ulong before = await Generation();
            Click(PickerField<Button>(picker, "_confirm"));
            await WaitEdit(mesh.Guid, before, "typed picker commits the imported GUID and reloads");
            checks.Add(new("imported mesh produces a distinct rendered capture",
                !(await Capture("imported-mesh")).SequenceEqual(renderedBefore)));
            before = await Generation();
            Click(NameUiField<Button>(window, "_undo")!);
            await WaitEdit(original, before, "Undo restores the prior mesh and reloads");
            before = await Generation();
            Click(NameUiField<Button>(window, "_redo")!);
            await WaitEdit(mesh.Guid, before, "Redo restores the imported mesh and reloads");
            Click(NameUiField<Button>(window, "_save")!);
            await NameUiWait(() => File.ReadAllText(info.SourcePath).Contains(mesh.Guid.ToString(), StringComparison.Ordinal),
                "Save writes imported GUID");
            checks.Add(new("Save persists the literal derived mesh GUID", true));

            using var restarted = RuntimeProcess.Start(runtime.Launch with
                { ParentWindow = null, WorkDirectory = RuntimeProcess.NewWorkDirectory() });
            using var reopened = await Task.Run(() => RemoteSession.Connect(restarted.WaitForSession(TimeSpan.FromSeconds(60))));
            var opened = await Task.Run(() => reopened.Authoring.Open());
            var reopenedDoc = await Task.Run(() => new RemoteAuthoringDocument(reopened.Authoring, reopened));
            checks.Add(new("fresh Runtime authoring opens the saved reference",
                opened is null && (await Task.Run(() => reopenedDoc.GetProperty(address)))?.AsAsset() == mesh.Guid));
            ulong prior = (await Task.Run(() => reopened.Control.Status())).SceneGeneration;
            var applied = await Task.Run(() => reopened.Authoring.ApplyTracked());
            if (!applied.IsOk) throw new InvalidOperationException("Saved scene apply refused: " + applied.Error);
            await NameUiWait(async () => (await Task.Run(() => reopened.Control.Status())).SceneGeneration > prior,
                "saved imported reference reloads in the fresh Runtime", 60);
            checks.Add(new("saved reference applies under the same generation", true));
            restarted.CloseMainWindow();
        }
        finally { File.WriteAllBytes(info.SourcePath, source); }

        var workerField = typeof(MainWindow).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var worker = (EditorWorker)workerField.GetValue(window)!;
        NameUiField<TabControl>(window, "_assetTabs")!.SelectedIndex = 1;
        var refresh = NameUiField<Button>(window, "_importRefresh")!;
        var importState = NameUiField<TextBlock>(window, "_importState")!;
        var previousImportState = importState.Text;
        await NameUiWait(() => refresh.IsEnabled, "import status refresh is available");
        Click(refresh);
        workerField.SetValue(window, null);
        try
        {
            // The following query is queued after the panel's status query on the old worker.
            bool drained = false;
            worker.QueryImport(null, _ => drained = true);
            await NameUiWait(() => drained, "old import status callback drained");
            checks.Add(new("late import status from the old session leaves the panel unchanged",
                importState.Text == previousImportState && !refresh.IsEnabled));
        }
        finally { workerField.SetValue(window, worker); }
    }

    private static async Task CheckVectorLayout(MainWindow window, List<NameUiCheck> checks)
    {
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var document = new RemoteAuthoringDocument(observer.Authoring, observer);
        var selected = NameUiField<InspectorSnapshot>(window, "_inspectorShown")!.Subject!.Value;
        const string path = "Transform.localPosition";
        var address = SceneSchema.AddressOf(document.Schema, selected, "Transform", "localPosition")!.Value;
        PropertyValue original = await Task.Run(() => document.GetProperty(address)!.Value);
        TextBox Box() => InspectorRow(window, path).GetVisualDescendants().OfType<TextBox>().Single();
        Button ActionButton(string field) => NameUiField<Button>(window, field)!;
        void Check(string name, bool passed) => checks.Add(new NameUiCheck("vector layout: " + name, passed, ""));
        async Task WaitValue(PropertyValue value, string purpose) =>
            await NameUiWait(async () => (await Task.Run(() => document.GetProperty(address))) == value, purpose);

        double standardWidth = window.Width, standardHeight = window.Height;
        try
        {
            TextBox draft = Box();
            Check("one focusable editor per vector", draft.Focus() && draft.IsFocused);
            draft.Text = "1.2345678 2 -3";
            window.Width = 960;
            window.Height = 600;
            await NameUiWait(() => window.ClientSize.Width <= 970, "compact window arranged");
            Check("reflow retains the same editor, focus and exact draft",
                ReferenceEquals(draft, Box()) && draft.IsFocused && draft.Text == "1.2345678 2 -3");
            NameUiKey(draft, Key.Escape);
            Check("Escape restores full vector", draft.Text == InspectorModel.Format(
                NameUiField<InspectorSnapshot>(window, "_inspectorShown")!.Fields.Single(f => f.Path == path), original));
            draft.Text = "1.2345678 2 -3";
            NameUiKey(draft, Key.Enter);
            ActionButton("_save").Focus();
            PropertyValue edited = PropertyValue.FromVec3(new System.Numerics.Vector3(1.2345678f, 2, -3));
            await WaitValue(edited, "vector edit committed");
            await NameUiWait(() => ActionButton("_undo").IsEnabled &&
                ActionButton("_undo").Content?.ToString() == "Undo edit " + path, "one vector history action");
            ActionButton("_undo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitValue(original, "one Undo restores every axis");
            Check("one Undo restores every axis", true);
            await NameUiWait(() => ActionButton("_redo").IsEnabled, "vector redo ready");
            ActionButton("_redo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitValue(edited, "one Redo restores every axis");
            Check("one Redo restores every axis", true);
            await NameUiWait(() => ActionButton("_undo").IsEnabled, "vector cleanup undo ready");
            ActionButton("_undo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitValue(original, "restore fixture vector");
            await NameUiWait(() => NameUiField<TextBlock>(window, "_applyLine")!.Text?.StartsWith(
                "apply: applied", StringComparison.Ordinal) == true && ActionButton("_redo").IsEnabled,
                "restore vector apply settles");
        }
        finally
        {
            window.Width = standardWidth;
            window.Height = standardHeight;
        }
    }

    private static async Task CheckLegacyReadiness(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        var edit = NameUiField<TextBlock>(window, "_editLine")!;
        await NameUiWait(() => edit.Text?.Contains("BadRequest", StringComparison.Ordinal) == true,
            "legacy Runtime refusal at read-only readiness");
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        work(Path.GetDirectoryName(runtime.SessionPath)!);
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        bool unopened = await Task.Run(() => observer.Authoring.Document() is null);
        checks.Add(new NameUiCheck("legacy Runtime refused before open or history", unopened &&
            !NameUiField<Button>(window, "_undo")!.IsEnabled &&
            !NameUiField<Button>(window, "_retryApply")!.IsEnabled, edit.Text!));
    }

    private static T PickerField<T>(AssetReferencePickerWindow window, string name) where T : class =>
        (T)typeof(AssetReferencePickerWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static async Task CheckAssetPickerUi(MainWindow window, List<NameUiCheck> checks)
    {
        void Check(string name, bool ok, string detail = "") => checks.Add(new NameUiCheck("picker UI: " + name, ok, detail));
        var runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        using var observer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var document = await Task.Run(() => new RemoteAuthoringDocument(observer.Authoring, observer));
        NameUiField<Button>(window, "_save")!.Focus();
        await Task.Delay(100);
        var snapshot = NameUiField<InspectorSnapshot>(window, "_inspectorShown")!;
        EntityGuid node = snapshot.Subject!.Value;
        SceneAddress address = SceneSchema.AddressOf(document.Schema, node, "Renderable", "materialAsset")!.Value;
        async Task<PropertyValue> ReadValue() => await Task.Run(() => document.GetProperty(address)!.Value);
        PropertyValue original = await ReadValue();
        DocumentInfo info = (await Task.Run(() => observer.Authoring.Document()))!;
        byte[]? sourceBefore = info.Provenance == Provenance.HandAuthored ? File.ReadAllBytes(info.SourcePath) : null;
        string? brokenArtifact = null;
        byte[]? artifactBefore = null;
        AssetGuid replacement = (await Task.Run(() => observer.Assets.ListAssets())).Value.First(a => a.Type == Atlantis.Gameplay.Assets.AssetType.Material &&
            a.Source.StartsWith("assets:", StringComparison.Ordinal) && a.Guid != original.AsAsset()).Guid;
        var undo = NameUiField<Button>(window, "_undo")!;
        var redo = NameUiField<Button>(window, "_redo")!;
        Grid Row() => InspectorRow(window, "Renderable.materialAsset");
        TextBox Box() => RevealGuidBox(Row());
        Button Choose() => Row().Children.OfType<Button>().Single(b => b.Content?.ToString() == "Choose…");
        AssetReferencePickerWindow? Picker() => NameUiField<AssetReferencePickerWindow>(window, "_referenceWindow");
        bool Busy() => (bool)typeof(MainWindow).GetField("_referenceBusy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        bool Applied() => NameUiField<TextBlock>(window, "_applyLine")!.Text!.StartsWith("apply: applied", StringComparison.Ordinal);
        string ApplyText() => NameUiField<TextBlock>(window, "_applyLine")!.Text ?? "";
        Button Retry() => NameUiField<Button>(window, "_retryApply")!;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task ApplyCurrent(string stage)
        {
            ulong before = (await Task.Run(() => observer.Control.Status())).SceneGeneration;
            await NameUiWait(() => Retry().IsEnabled, stage + " Retry enabled"); Click(Retry());
            await NameUiWait(async () => Applied() && (await Task.Run(() => observer.Control.Status())).SceneGeneration > before, stage, 60);
        }
        async Task Reselect()
        {
            await NameUiWait(() => NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.Any(row => row.Node == node),
                "reopened node returned to Hierarchy");
            var rows = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!;
            NameUiField<ListBox>(window, "_entities")!.SelectedItem = rows.Single(row => row.Node == node);
            await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node &&
                NameUiField<StackPanel>(window, "_inspectorPanel")!.GetVisualDescendants().OfType<Grid>()
                    .Any(row => Equals(row.Tag, "Renderable.materialAsset")),
                "reselect after document reopen");
        }
        async Task Refreshed() => await NameUiWait(async () => !Busy() && window.IsEffectivelyEnabled &&
            NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node && Box().Text ==
            ((await ReadValue()).IsAbsent ? "" : (await ReadValue()).AsAsset().ToString()), "picker target Inspector refreshed");
        async Task<AssetReferencePickerWindow> Open()
        {
            Box().Focus();
            Check("F4 handled", NameUiKey(Box(), Key.F4));
            await NameUiWait(() => Picker() is not null && PickerField<AssetBrowser>(Picker()!, "_browser").State == "Ready", "chooser opens and lists", 60);
            return Picker()!;
        }
        async Task Cancel(AssetReferencePickerWindow p)
        { p.Close(); await Refreshed(); }
        async Task Select(AssetReferencePickerWindow p, AssetGuid guid)
        {
            var browser = PickerField<AssetBrowser>(p, "_browser");
            PickerField<ListBox>(p, "_list").SelectedItem = browser.Visible.First(a => a.Guid == guid);
            await NameUiWait(() => browser.Details?.Guid == guid && browser.DetailState == "Ready", "chooser selected detail");
        }
        async Task Confirm(AssetReferencePickerWindow p)
        { PickerField<Button>(p, "_confirm").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Refreshed(); }
        try
        {
            await Refreshed();
            await NameUiWait(Applied, "previous Assets UI apply settles before picker baseline");
            ulong generation = (await Task.Run(() => observer.Control.Status())).SceneGeneration;
            var history = (undo.Content?.ToString(), redo.Content?.ToString(), undo.IsEnabled, redo.IsEnabled);
            var assetTab = NameUiField<AssetBrowser>(window, "_assetBrowser")!;
            var tabState = (assetTab.Selected, assetTab.Search, assetTab.Type);
            TextBox box = Box(); Button button = Choose(); box.Focus();
            var modifiedF4 = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = box, Key = Key.F4, KeyModifiers = KeyModifiers.Control };
            box.RaiseEvent(modifiedF4);
            Check("modified F4 is not captured by chooser", !modifiedF4.Handled && !Busy() && Picker() is null);
            box.Text = replacement.ToString();
            var order = new List<string>();
            box.LostFocus += (_, _) => order.Add("lost-focus"); button.Click += (_, _) => order.Add("click");
            var pointer = new Avalonia.Input.Pointer(82, PointerType.Mouse, true);
            Point point = button.TranslatePoint(new Point(3, 3), window)!.Value;
            button.RaiseEvent(new PointerPressedEventArgs(button, pointer, window, point, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1) { Source = button });
            button.RaiseEvent(new PointerReleasedEventArgs(button, pointer, window, point, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left) { Source = button });
            await NameUiWait(() => Picker() is not null && PickerField<AssetBrowser>(Picker()!, "_browser").State == "Ready", "pointer chooser launch");
            var chooser = Picker()!;
            Check("pointer LostFocus precedes actual Click", order.SequenceEqual(new[] { "lost-focus", "click" }), string.Join(",", order));
            Check("pointer launch discarded uncommitted draft", chooser.Target.Before.Equals(original) && (await ReadValue()).Equals(original));
            Check("single owner-modal window", chooser.Owner == window && chooser.IsVisible);
            await Cancel(chooser);
            Check("cancel adds no edit/history/apply", (await ReadValue()).Equals(original) && (await Task.Run(() => observer.Control.Status())).SceneGeneration == generation &&
                history == (undo.Content?.ToString(), redo.Content?.ToString(), undo.IsEnabled, redo.IsEnabled),
                $"generation {generation}/{(await Task.Run(() => observer.Control.Status())).SceneGeneration}; history {history}/{(undo.Content?.ToString(), redo.Content?.ToString(), undo.IsEnabled, redo.IsEnabled)}");
            Check("Assets tab state independent", tabState == (assetTab.Selected, assetTab.Search, assetTab.Type));

            Box().Focus(); Box().Text = replacement.ToString();
            chooser = await Open();
            Check("F4 launch discards draft", chooser.Target.Before.Equals(original));
            var deselectBrowser = PickerField<AssetBrowser>(chooser, "_browser");
            var deselectList = PickerField<ListBox>(chooser, "_list");
            var cancelledCandidate = deselectBrowser.Visible.First(a => a.Guid != original.AsAsset());
            await Select(chooser, cancelledCandidate.Guid);
            var cancelledDetails = deselectBrowser.Details!;
            // No dispatcher yield between starting a real pending request and Ctrl-deselect.
            deselectList.SelectedItem = null;
            deselectList.SelectedItem = deselectBrowser.Visible.First(a => a.Guid == cancelledCandidate.Guid);
            long cancelledRequest = (long)typeof(AssetBrowser).GetField("_detailRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(deselectBrowser)!;
            Check("different candidate detail pending before Ctrl-deselect", cancelledCandidate.Guid != original.AsAsset() && deselectBrowser.DetailState == "Loading");
            chooser.UpdateLayout();
            var selectedRow = (ListBoxItem)deselectList.ContainerFromIndex(deselectList.SelectedIndex)!;
            Point rowPoint = selectedRow.TranslatePoint(new Point(5, 5), chooser)!.Value;
            var ctrlPointer = new Avalonia.Input.Pointer(328, PointerType.Mouse, true);
            selectedRow.RaiseEvent(new PointerPressedEventArgs(selectedRow, ctrlPointer, chooser, rowPoint, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton | RawInputModifiers.Control, PointerUpdateKind.LeftButtonPressed), KeyModifiers.Control, 1));
            selectedRow.RaiseEvent(new PointerReleasedEventArgs(selectedRow, ctrlPointer, chooser, rowPoint, 2,
                new PointerPointProperties(RawInputModifiers.Control, PointerUpdateKind.LeftButtonReleased), KeyModifiers.Control, MouseButton.Left));
            var deselectConfirm = PickerField<Button>(chooser, "_confirm");
            Check("Ctrl-deselect clears control/model/details and disables Confirm", deselectList.SelectedItem is null &&
                deselectBrowser.Selected is null && deselectBrowser.Details is null && !deselectConfirm.IsEnabled);
            deselectConfirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("Confirm after deselection cannot submit or close", chooser.IsVisible && ReferenceEquals(Picker(), chooser) && (await ReadValue()).Equals(original));
            bool priorCallbackDrained = false;
            NameUiField<EditorWorker>(window, "_worker")!.ReadAsset(cancelledCandidate.Guid, _ => priorCallbackDrained = true);
            await NameUiWait(() => priorCallbackDrained, "actual earlier detail callback drained after deselection");
            bool? cancelledAccepted = null;
            Dispatcher.UIThread.Post(() =>
            {
                cancelledAccepted = deselectBrowser.CompleteDetail(cancelledRequest, cancelledCandidate.Guid,
                    Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>.Ok(cancelledDetails with { Tool = "late cancelled detail" }));
                typeof(AssetReferencePickerWindow).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(chooser, null);
            });
            await NameUiWait(() => cancelledAccepted is not null, "controlled old detail arrives after deselection");
            Check("late real/controlled detail cannot revive candidate or Confirm", cancelledAccepted == false &&
                deselectList.SelectedItem is null && deselectBrowser.Selected is null && deselectBrowser.Details is null && !deselectConfirm.IsEnabled &&
                PickerField<StackPanel>(chooser, "_details").Children.OfType<TextBlock>().All(b => b.Text?.Contains("late cancelled detail", StringComparison.Ordinal) != true));
            deselectConfirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("Confirm after old callback leaves target and generation unchanged", chooser.IsVisible &&
                (await ReadValue()).Equals(original) && (await Task.Run(() => observer.Control.Status())).SceneGeneration == generation);
            var search = chooser.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Search name, path or GUID");
            search.Text = "no-match-0082";
            await NameUiWait(() => PickerField<AssetBrowser>(chooser, "_browser").ViewState == "No matching assets", "picker local filter");
            Check("hidden candidate cannot confirm", !PickerField<Button>(chooser, "_confirm").IsEnabled);
            search.Text = "";
            await NameUiWait(() => PickerField<AssetBrowser>(chooser, "_browser").Search == "", "picker reset filter");
            await Select(chooser, original.AsAsset());
            await Confirm(chooser);
            Check("same-value Confirm is no-op", (await Task.Run(() => observer.Control.Status())).SceneGeneration == generation && history == (undo.Content?.ToString(), redo.Content?.ToString(), undo.IsEnabled, redo.IsEnabled),
                $"generation {generation}/{(await Task.Run(() => observer.Control.Status())).SceneGeneration}; history {history}/{(undo.Content?.ToString(), redo.Content?.ToString(), undo.IsEnabled, redo.IsEnabled)}");

            // The button gained keyboard focus only after ordinary field LostFocus.
            Box().Focus(); Box().Text = replacement.ToString(); Choose().Focus(NavigationMethod.Tab);
            await NameUiWait(async () => (await ReadValue()).AsAsset() == replacement && Applied(), "ordinary Tab commit");
            Check("prior Tab commit remains ordinary edit", (await ReadValue()).AsAsset() == replacement);
            Choose().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => Picker() is not null, "keyboard button activation after Tab");
            chooser = Picker()!;
            Check("button activation captures post-Tab worker value", chooser.Target.Before.AsAsset() == replacement);
            await Cancel(chooser);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "undo prior Tab commit"); await Refreshed();

            chooser = await Open();
            var browser = PickerField<AssetBrowser>(chooser, "_browser");
            var list = PickerField<ListBox>(chooser, "_list");
            list.SelectedItem = null; list.SelectedItem = browser.Visible.First(a => a.Guid == replacement);
            long oldDetail = (long)typeof(AssetBrowser).GetField("_detailRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
            chooser.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Reload view").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => browser.State == "Ready" && browser.Details?.Guid == replacement && browser.DetailState == "Ready", "chooser pending-detail Reload");
            Check("Reload queries same snapshot and settles selected detail", browser.Details == (await Task.Run(() => observer.Assets.GetAsset(replacement))).Value ||
                Json.Write(Codec.Encode(browser.Details!)) == Json.Write(Codec.Encode((await Task.Run(() => observer.Assets.GetAsset(replacement))).Value)));
            Check("late detail refused after Reload", !browser.CompleteDetail(oldDetail, replacement,
                Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>.Ok(browser.Details! with { Tool = "late" })));
            long staleList = browser.BeginList(); await Cancel(chooser);
            chooser = await Open();
            Check("closed chooser callbacks rejected after reopen", !browser.CompleteList(staleList, (await Task.Run(() => observer.Assets.ListAssets()))));
            await Select(chooser, replacement);
            // Close on Confirm must not cancel the worker request; duplicate button input cannot submit twice.
            var confirm = PickerField<Button>(chooser, "_confirm");
            generation = (await Task.Run(() => observer.Control.Status())).SceneGeneration;
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("Confirm closes while request is pending", !chooser.IsVisible && Busy() && !Choose().IsEnabled);
            await NameUiWait(async () => !Busy() && (await ReadValue()).AsAsset() == replacement && Applied() && (await Task.Run(() => observer.Control.Status())).SceneGeneration > generation, "chooser transaction and apply settle");
            Check("shared SDK observes actual chooser edit", (await ReadValue()).AsAsset() == replacement);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "picker Undo");
            Check("one Undo restores original", (await ReadValue()).Equals(original));
            redo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).AsAsset() == replacement && Applied(), "picker Redo");
            Check("Redo restores chosen GUID", (await ReadValue()).AsAsset() == replacement);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "picker restore"); await Refreshed();

            chooser = await Open();
            await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, PropertyValue.FromAsset(replacement)) }); });
            _ = observer.Authoring.DrainFailures();
            await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, original) }); _ = observer.Authoring.DrainFailures(); });
            await NameUiWait(() => !PickerField<Button>(chooser, "_confirm").IsEnabled, "change-and-restore invalidates target");
            Check("observed target restoration cannot revive chooser", !PickerField<Button>(chooser, "_confirm").IsEnabled);
            await Cancel(chooser);
            chooser = await Open();
            EntityGuid other = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.First(r => r.Node != node).Node;
            var worker = NameUiField<EditorWorker>(window, "_worker")!;
            worker.ShowSelection(other); worker.ShowSelection(node);
            await NameUiWait(() => !PickerField<Button>(chooser, "_confirm").IsEnabled, "worker selection changes invalidate");
            Check("selection away and back remains stale", !PickerField<Button>(chooser, "_confirm").IsEnabled);
            await Cancel(chooser);
            chooser = await Open(); await Select(chooser, replacement); await Confirm(chooser);
            await NameUiWait(Applied, "chooser edit before persistence check");
            if (sourceBefore is not null)
            {
                Check("chosen reference Save accepted", (await Task.Run(() => observer.Authoring.Save())) is null);
                Check("chosen reference reopen accepted", (await Task.Run(() => observer.Authoring.Open())) is null);
                await NameUiWait(async () => (await ReadValue()).AsAsset() == replacement, "saved chooser reference reopened");
                Check("Save and reopen preserve chosen GUID", (await ReadValue()).AsAsset() == replacement);
                File.WriteAllBytes(info.SourcePath, sourceBefore);
                await Task.Run(() => observer.Authoring.Open());
                await NameUiWait(() => ApplyText().Contains("reopened", StringComparison.Ordinal), "source restore reopen observed");
                await ApplyCurrent("explicit apply after restoring source");
            }
            else
            {
                Check("imported Save retains refusal", (await Task.Run(() => observer.Authoring.Save())) == SaveError.ImportedSceneNotSavable);
                await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, original) }); _ = observer.Authoring.DrainFailures(); observer.Authoring.Apply(); });
            }
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "persistence fixture restored"); await Reselect(); await Refreshed();

            // A removed Inspector row cannot redirect its launch to the new node.
            var entities = NameUiField<ListBox>(window, "_entities")!;
            Button staleChoose = Choose();
            var rowsNow = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!;
            entities.SelectedItem = rowsNow.First(r => r.Node != node);
            staleChoose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("stale Inspector row cannot launch on another node", !Busy() && Picker() is null);
            entities.SelectedItem = rowsNow.First(r => r.Node == node);
            await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node, "selection restored for launch failure");
            worker.ShowSelection(other);
            Box().Focus(); Box().Text = replacement.ToString(); NameUiKey(Box(), Key.F4);
            await NameUiWait(() => !Busy(), "worker refuses outdated capture");
            Check("launch failure cannot submit replaced draft", Picker() is null && (await ReadValue()).Equals(original));
            worker.ShowSelection(node);
            await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node, "worker selection restored after refusal");

            // Optional absence is a value state, not a failed read.
            Row().Children.OfType<Button>().Single(b => b.Content?.ToString() == "Clear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).IsAbsent && Applied(), "clear optional material"); await Refreshed();
            chooser = await Open();
            Check("optional absent target captured", chooser.Target.Before.IsAbsent);
            await Select(chooser, original.AsAsset()); await Confirm(chooser);
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "assign absent material");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).IsAbsent && Applied(), "undo absent assignment");
            Check("Undo preserves optional absence", (await ReadValue()).IsAbsent);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "undo optional clear"); await Refreshed();

            NameUiField<Button>(window, "_pause")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => NameUiField<Button>(window, "_play")!.IsEnabled, "Runtime paused");
            chooser = await Open(); await Select(chooser, replacement); await Confirm(chooser);
            await NameUiWait(() => NameUiField<TextBlock>(window, "_applyLine")!.Text!.Contains("paused", StringComparison.Ordinal), "chooser apply held while paused");
            Check("paused confirmation commits document and holds apply", (await ReadValue()).AsAsset() == replacement);
            NameUiField<Button>(window, "_step")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(Applied, "Step applies chooser edit");
            Check("Step releases held apply", Applied());
            NameUiField<Button>(window, "_play")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => NameUiField<Button>(window, "_pause")!.IsEnabled, "Runtime resumed");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "restore paused choice"); await Refreshed();

            chooser = await Open(); await Select(chooser, replacement); await Confirm(chooser);
            await NameUiWait(Applied, "edit before outside overwrite");
            await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, original) }); _ = observer.Authoring.DrainFailures(); observer.Authoring.Apply(); });
            await NameUiWait(() => Box().Text == original.AsAsset().ToString(), "outside overwrite observed");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => NameUiField<TextBlock>(window, "_editLine")!.Text!.Contains("changed elsewhere", StringComparison.Ordinal), "conflicting Undo refused");
            Check("outside overwrite refuses picker history replay", (await ReadValue()).Equals(original));
            await NameUiWait(Applied, "outside apply settles"); await Refreshed();

            chooser = await Open();
            Check("document reopen accepted", (await Task.Run(() => observer.Authoring.Open())) is null);
            await NameUiWait(() => !PickerField<Button>(chooser, "_confirm").IsEnabled, "identical-value document reopen invalidates");
            Check("reopen with same GUID invalidates chooser", !PickerField<Button>(chooser, "_confirm").IsEnabled);
            chooser.Close();
            await Reselect();
            await Refreshed();
            await NameUiWait(() => ApplyText().Contains("reopened", StringComparison.Ordinal), "same-value reopen suspends automatic apply");
            await ApplyCurrent("apply current document after same-value reopen");
            await Reselect();
            await Refreshed();

            // Normal text editing after chooser cancellation must still commit.
            Box().Focus(); Box().Text = replacement.ToString(); NameUiKey(Box(), Key.Enter); window.Focus();
            await NameUiWait(async () => (await ReadValue()).AsAsset() == replacement && Applied(), "normal text edit after cancel");
            Check("launch suppression does not leak into text editing", (await ReadValue()).AsAsset() == replacement);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(async () => (await ReadValue()).Equals(original) && Applied(), "normal edit restored");

            AssetGuid wrongType = (await Task.Run(() => observer.Assets.ListAssets())).Value
                .First(x => x.Type == Atlantis.Gameplay.Assets.AssetType.Mesh).Guid;
            AssetGuid incompatible = wrongType;
            Click(NameUiField<Button>(window, "_pause")!);
            var stepButton = NameUiField<Button>(window, "_step")!;
            await NameUiWait(() => stepButton.IsEnabled, "pause before incompatible apply");
            ulong oldGeneration = (await Task.Run(() => observer.Control.Status())).SceneGeneration;
            chooser = await Open();
            if (chooser.Target.TargetAssetType is Atlantis.Gameplay.Assets.AssetType.Material)
            {
                var typed = PickerField<AssetBrowser>(chooser, "_browser");
                Check("material picker excludes meshes without losing the fixed catalog", typed.Items.Any(a => a.Guid == wrongType) &&
                    typed.Visible.Count != 0 && typed.Visible.All(a => a.Type == Atlantis.Gameplay.Assets.AssetType.Material));
                Check("eligible current GUID is preselected", typed.Selected == original.AsAsset());
                await Select(chooser, replacement);
                var typedDetail = typed.Details!;
                var render = typeof(AssetReferencePickerWindow).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var details = PickerField<StackPanel>(chooser, "_details");
                var typedConfirm = PickerField<Button>(chooser, "_confirm");
                // Drive the view's existing response boundary with synthetic facts to cover
                // states the immutable, populated catalog cannot return during this run.
                typed.CompleteDetail(typed.Select(replacement), replacement,
                    Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>.Ok(
                        typedDetail with { Dependencies = new[] { wrongType, original.AsAsset() } }));
                render.Invoke(chooser, null);
                var sameType = details.Children.OfType<Button>().Single(b => b.Content?.ToString() == original.AsAsset().ToString());
                Check("out-of-type dependency is readable without navigation", details.Children.OfType<TextBlock>().Any(t => t.Text == wrongType.ToString()));
                Click(sameType);
                await NameUiWait(() => typed.Details?.Guid == original.AsAsset(), "same-type dependency opens detail");
                Check("visible matching dependency becomes the candidate", typed.Selected == original.AsAsset() && typedConfirm.IsEnabled);
                typed.CompleteDetail(typed.Select(original.AsAsset()), original.AsAsset(),
                    Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>.Err(Atlantis.Gameplay.Assets.AssetError.UnknownAsset));
                render.Invoke(chooser, null);
                Check("detail refusal preserves eligible selection", typed.DetailState == "UnknownAsset" && typedConfirm.IsEnabled);
                typed.CompleteList(typed.BeginList(), Outcome<IReadOnlyList<Atlantis.Gameplay.Assets.AssetSummary>, Atlantis.Gameplay.Assets.AssetError>.Ok(
                    typed.Items.Where(a => a.Guid == wrongType).ToArray()));
                render.Invoke(chooser, null);
                var listState = PickerField<TextBlock>(chooser, "_state");
                Check("populated catalog with no typed match is distinct", listState.Text == "No assets of type Material" && !typedConfirm.IsEnabled);
                typed.CompleteList(typed.BeginList(), Outcome<IReadOnlyList<Atlantis.Gameplay.Assets.AssetSummary>, Atlantis.Gameplay.Assets.AssetError>.Ok(
                    Array.Empty<Atlantis.Gameplay.Assets.AssetSummary>()));
                render.Invoke(chooser, null);
                Check("empty catalog is distinct from no typed match", listState.Text == "Catalog empty" && !typedConfirm.IsEnabled);
                typed.CompleteList(typed.BeginList(), Outcome<IReadOnlyList<Atlantis.Gameplay.Assets.AssetSummary>, Atlantis.Gameplay.Assets.AssetError>.Err(
                    Atlantis.Gameplay.Assets.AssetError.CatalogUnavailable));
                render.Invoke(chooser, null);
                Check("catalog refusal disables confirmation", listState.Text == "CatalogUnavailable" && !typedConfirm.IsEnabled);
                await Cancel(chooser);
                var meshRow = InspectorRow(window, "Renderable.meshAsset");
                var meshBox = RevealGuidBox(meshRow);
                meshBox.Focus();
                Check("mesh field opens chooser", NameUiKey(meshBox, Key.F4));
                await NameUiWait(() => Picker() is not null && PickerField<AssetBrowser>(Picker()!, "_browser").State == "Ready", "mesh chooser lists");
                var meshPicker = Picker()!;
                var meshBrowser = PickerField<AssetBrowser>(meshPicker, "_browser");
                Check("mesh picker excludes materials", meshPicker.Target.TargetAssetType == Atlantis.Gameplay.Assets.AssetType.Mesh &&
                    meshBrowser.Visible.Count != 0 && meshBrowser.Visible.All(a => a.Type == Atlantis.Gameplay.Assets.AssetType.Mesh));
                await Cancel(meshPicker);

                var unlisted = AssetGuid.Parse("00840084-0084-4084-8084-008400840001");
                await Task.Run(() => observer.Authoring.Submit(new SetProperty(address, PropertyValue.FromAsset(unlisted))));
                Check("shared unlisted GUID remains authorable", (await Task.Run(() => observer.Authoring.DrainFailures())).Count == 0);
                await Refreshed();
                chooser = await Open();
                Check("unlisted current GUID stays visible without preselection",
                    PickerField<TextBlock>(chooser, "_current").Text == "Current: " + unlisted + " (outside this snapshot)" &&
                    !PickerField<Button>(chooser, "_confirm").IsEnabled);
                await Cancel(chooser);

                await Task.Run(() => observer.Authoring.Submit(new SetProperty(address, PropertyValue.FromAsset(wrongType))));
                Check("manual/shared wrong-type value remains authorable", (await Task.Run(() => observer.Authoring.DrainFailures())).Count == 0);
                await Refreshed();
                chooser = await Open();
                Check("wrong-type current GUID stays visible as text but is not preselected",
                    PickerField<TextBlock>(chooser, "_current").Text!.Contains("listed as Mesh", StringComparison.Ordinal) &&
                    !PickerField<Button>(chooser, "_confirm").IsEnabled && (await ReadValue()).AsAsset() == wrongType);
                await Cancel(chooser);
                await Task.Run(() => observer.Authoring.Submit(new SetProperty(address, original)));
                Check("shared setup restores the original reference", (await Task.Run(() => observer.Authoring.DrainFailures())).Count == 0);
                await Refreshed();

                // Only the explicitly supplied disposable build catalog may be used for mutation.
                string? catalog = Environment.GetEnvironmentVariable("ATLANTIS_0084_DISPOSABLE_CATALOG");
                string buildRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(runtime.Launch.RuntimePath)!, "..", "..", ".."));
                string expectedCatalog = Path.Combine(buildRoot, "asset_catalog.txt");
                if (catalog is null || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(catalog), expectedCatalog))
                    throw new InvalidOperationException("typed UI recovery requires the disposable Runtime catalog");
                chooser = await Open();
                typed = PickerField<AssetBrowser>(chooser, "_browser");
                var initialDependencies = (await Task.Run(() => observer.Assets.GetAsset(info.Scene))).Value.Dependencies;
                incompatible = typed.Visible.First(a => a.Guid != replacement && a.Guid != original.AsAsset() &&
                    !initialDependencies.Contains(a.Guid)).Guid;
                await Select(chooser, incompatible);
                string record = File.ReadLines(expectedCatalog).Single(line =>
                    line.StartsWith("record: guid=" + incompatible + " ", StringComparison.Ordinal));
                string relative = record.Split(' ').Single(part => part.StartsWith("artifact=", StringComparison.Ordinal))[9..];
                brokenArtifact = Path.GetFullPath(Path.Combine(buildRoot, relative));
                if (!brokenArtifact.StartsWith(buildRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("fixture artifact is outside the disposable build");
                artifactBefore = File.ReadAllBytes(brokenArtifact);
                File.WriteAllBytes(brokenArtifact, Array.Empty<byte>());
                Check("type-matching broken artifact remains a valid catalog candidate",
                    typed.Details?.Type == Atlantis.Gameplay.Assets.AssetType.Material && PickerField<Button>(chooser, "_confirm").IsEnabled);
            }
            else
            {
                Check("0083 host retains generic picker without target metadata", chooser.Target.TargetAssetType is null &&
                    PickerField<AssetBrowser>(chooser, "_browser").Visible.Any(a => a.Guid == wrongType));
                await Select(chooser, incompatible);
            }
            await Confirm(chooser);
            await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal), "incompatible edit accepted and held");
            var pending = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            Check("incompatible document edit accepted before Runtime result", pending.State == ApplyState.Pending &&
                (await ReadValue()).AsAsset() == incompatible && undo.IsEnabled);

            worker.BeginGizmoDrag(GizmoAxis.X);
            var drag = typeof(EditorWorker).GetField("_gizmo", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker) as GizmoDragController;
            await NameUiWait(() => drag?.Dragging == true, "uncommitted gesture active before failed Step");
            SceneAddress position = SceneSchema.AddressOf(document.Schema, node, "Transform", "localPosition")!.Value;
            var oldPosition = await Task.Run(() => document.GetProperty(position));
            Click(stepButton); worker.EndGizmoDrag(1, System.Diagnostics.Stopwatch.GetTimestamp());
            await NameUiWait(() => ApplyText().Contains("ScenePreparationFailed", StringComparison.Ordinal) && Retry().IsEnabled,
                "failure reaches UI even with no Applied event", 60);
            var failed = (await Task.Run(() => observer.Authoring.ApplyStatus(pending.Receipt.Id))).Value!;
            Check("typed failure retains document, history and old World generation", failed.Request?.State == ApplyState.Failed &&
                failed.Request.Error == ReloadError.ScenePreparationFailed && (await ReadValue()).AsAsset() == incompatible && undo.IsEnabled &&
                (await Task.Run(() => observer.Control.Status())).SceneGeneration == oldGeneration);
            bool drained = false; worker.ReadAsset(incompatible, _ => drained = true);
            await NameUiWait(() => drained, "late release drained after recovery invalidation");
            Check("recovery abandons gesture and its late release without a document edit", drag?.Dragging == false &&
                !NameUiField<ComboBox>(window, "_gizmoMode")!.IsEnabled && (await Task.Run(() => document.GetProperty(position))).Equals(oldPosition) &&
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.CurrentDocumentRevision == failed.CurrentDocumentRevision);

            string runtimeDir = Path.GetDirectoryName(runtime.Launch.RuntimePath)!;
            string cli = Path.GetFullPath(Path.Combine(runtimeDir, "..", "..", "cli", Path.GetFileName(runtimeDir), "atlantis.exe"));
            int cliExit = await Task.Run(() => IntegrationTest.Cli(cli, runtime.SessionPath, "--json", "scene", "apply-status", pending.Receipt.Id.ToString()));
            string cliLog = File.ReadAllText(Path.Combine(Path.GetDirectoryName(runtime.SessionPath)!, "name-cli.log"));
            Check("CLI sees the same failed receipt with nonzero exit", cliExit != 0 && cliLog.Contains(pending.Receipt.Id.ToString(), StringComparison.Ordinal) &&
                cliLog.Contains("ScenePreparationFailed", StringComparison.Ordinal));

            Click(undo); await NameUiWait(async () => (await ReadValue()).Equals(original), "Undo repair while suspended");
            Check("suspended Undo sends no apply", (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!.Receipt.Id == pending.Receipt.Id);
            Click(redo); await NameUiWait(async () => (await ReadValue()).AsAsset() == incompatible, "Redo while suspended");
            Check("suspended Redo sends no apply", (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!.Receipt.Id == pending.Receipt.Id);
            Click(Retry());
            await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal), "retry of still-invalid document");
            var repeated = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            Click(stepButton);
            await NameUiWait(() => ApplyText().Contains("ScenePreparationFailed", StringComparison.Ordinal) && Retry().IsEnabled,
                "repeated failure returns to recovery", 60);
            Check("repeated failure is correlated and retains history", repeated.Receipt.Id != pending.Receipt.Id &&
                (await Task.Run(() => observer.Authoring.ApplyStatus(repeated.Receipt.Id))).Value!.Request!.State == ApplyState.Failed && undo.IsEnabled);
            if (artifactBefore is not null)
            {
                chooser = await Open();
                await Select(chooser, replacement);
                await Confirm(chooser);
                Check("filtered repair submits the document only while suspended", (await ReadValue()).AsAsset() == replacement &&
                    (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!.Receipt == repeated.Receipt);
                Click(undo);
                await NameUiWait(async () => (await ReadValue()).AsAsset() == incompatible, "Undo of suspended chooser repair");
            }
            Click(undo); await NameUiWait(async () => (await ReadValue()).Equals(original), "repair again before retry");
            var beforeSave = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!;
            Click(NameUiField<Button>(window, "_save")!);
            var saveNotice = NameUiField<TextBlock>(window, "_editLine")!;
            await NameUiWait(() => saveNotice.Text?.StartsWith(
                info.Provenance == Provenance.Imported ? "save refused" : "saved ", StringComparison.OrdinalIgnoreCase) == true,
                "save during recovery");
            var afterSave = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!;
            Check("Save during recovery keeps revision, receipt and Runtime projection",
                afterSave == beforeSave && (await Task.Run(() => observer.Control.Status())).SceneGeneration == oldGeneration);
            Click(Retry()); Click(Retry());
            await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal) && !Retry().IsEnabled, "one explicit retry held");
            var repair = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            Check("retry has a new receipt for the repaired revision", repair.Receipt.Id != pending.Receipt.Id && repair.State == ApplyState.Pending &&
                repair.Receipt.DocumentRevision > pending.Receipt.DocumentRevision);
            Click(redo); await NameUiWait(async () => (await ReadValue()).AsAsset() == incompatible, "local Redo during pending recovery");
            Click(undo); await NameUiWait(async () => (await ReadValue()).Equals(original), "local Undo during pending recovery");
            Check("local commits do not replace a pending recovery attempt",
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!.Receipt == repair.Receipt);
            Click(stepButton);
            await NameUiWait(async () => (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request is
                { State: ApplyState.Pending } next && next.Receipt.Id != repair.Receipt.Id, "one coalesced latest recovery after Step", 60);
            var coalesced = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            Check("coalesced recovery waits for its own Step and leaves previews blocked",
                coalesced.Receipt.DocumentRevision > repair.Receipt.DocumentRevision &&
                !NameUiField<ComboBox>(window, "_gizmoMode")!.IsEnabled && !Retry().IsEnabled);
            Click(stepButton); await NameUiWait(Applied, "second Step settles coalesced recovery", 60);
            var repaired = (await Task.Run(() => observer.Authoring.ApplyStatus(coalesced.Receipt.Id))).Value!;
            Check("repair succeeds, restores preview and retains redo history", repaired.Request?.State == ApplyState.Applied &&
                repaired.Projection?.Receipt == coalesced.Receipt && repaired.CurrentDocumentRevision == coalesced.Receipt.DocumentRevision &&
                NameUiField<ComboBox>(window, "_gizmoMode")!.IsEnabled && redo.IsEnabled);

            Click(Retry());
            await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal), "local request before external replacement");
            var displaced = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            var outsideApply = (await Task.Run(() => observer.Authoring.ApplyTracked())).Value!;
            await NameUiWait(() => ApplyText().Contains("superseded", StringComparison.OrdinalIgnoreCase) && Retry().IsEnabled, "external replacement observed");
            Check("external replacement is reported for the local receipt",
                (await Task.Run(() => observer.Authoring.ApplyStatus(displaced.Receipt.Id))).Value!.Request!.SupersededBy == outsideApply.Id);
            Click(Retry());
            await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal), "recovery request before external edit");
            var staleRevision = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            Click(redo);
            await NameUiWait(async () => (await ReadValue()).AsAsset() == incompatible, "queue local Redo before external edit");
            Click(undo);
            await NameUiWait(async () => (await ReadValue()).Equals(original), "queue local Undo before external edit");
            await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, original) }); });
            Check("external equal-value edit still advances revision", (await Task.Run(() => observer.Authoring.DrainFailures())).Count == 0 &&
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.CurrentDocumentRevision > staleRevision.Receipt.DocumentRevision);
            Click(stepButton);
            await NameUiWait(() => ApplyText().Contains("document/projection changed", StringComparison.Ordinal) && Retry().IsEnabled,
                "historical success keeps recovery suspended", 60);
            Check("external edit prevents queued recovery apply and keeps previews blocked",
                (await Task.Run(() => observer.Authoring.ApplyStatus(staleRevision.Receipt.Id))).Value!.Request!.State == ApplyState.Applied &&
                (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!.Receipt == staleRevision.Receipt &&
                !NameUiField<ComboBox>(window, "_gizmoMode")!.IsEnabled);

            Click(Retry()); await NameUiWait(() => ApplyText().Contains("pending: paused", StringComparison.Ordinal), "old snapshot held before shared reopen");
            var oldRequest = (await Task.Run(() => observer.Authoring.ApplyStatus())).Value!.Request!;
            byte[] reopenBackup = File.ReadAllBytes(info.SourcePath);
            try
            {
                File.WriteAllText(info.SourcePath, "invalid disposable scene source");
                Check("refused shared reopen preserves document, history and recovery",
                    (await Task.Run(() => observer.Authoring.Open())) == OpenError.SourceParseFailed &&
                    (await Task.Run(() => observer.Authoring.ApplyStatus(oldRequest.Receipt.Id))).Value!.Request!.State == ApplyState.Pending &&
                    (await ReadValue()).Equals(original) && redo.IsEnabled && !Retry().IsEnabled);
            }
            finally { File.WriteAllBytes(info.SourcePath, reopenBackup); }
            Check("shared reopen succeeds with older request pending", (await Task.Run(() => observer.Authoring.Open())) is null);
            await NameUiWait(() => ApplyText().Contains("reopened", StringComparison.Ordinal) && !undo.IsEnabled && !redo.IsEnabled,
                "reopen clears history and invalidates local waiter");
            Check("shared reopen does not cancel the accepted snapshot", (await Task.Run(() => observer.Authoring.ApplyStatus(oldRequest.Receipt.Id))).Value!.Request!.State == ApplyState.Pending);
            Click(stepButton);
            await NameUiWait(async () => (await Task.Run(() => observer.Authoring.ApplyStatus(oldRequest.Receipt.Id))).Value!.Request!.State == ApplyState.Applied,
                "older snapshot can still swap after shared reopen", 60);
            Check("old successful snapshot cannot settle reopened document", !Applied() && !NameUiField<ComboBox>(window, "_gizmoMode")!.IsEnabled &&
                ApplyText().Contains("reopened", StringComparison.Ordinal) && !undo.IsEnabled);
            Click(NameUiField<Button>(window, "_play")!);
            await NameUiWait(() => !stepButton.IsEnabled, "resume before final explicit apply");
            await ApplyCurrent("reopened document explicitly projected"); await Reselect(); await Refreshed();
        }
        finally
        {
            Picker()?.Close();
            if (brokenArtifact is not null && artifactBefore is not null)
            {
                File.WriteAllBytes(brokenArtifact, artifactBefore);
                Check("disposable artifact bytes restored", File.ReadAllBytes(brokenArtifact).SequenceEqual(artifactBefore));
            }
            if (sourceBefore is not null) File.WriteAllBytes(info.SourcePath, sourceBefore);
            await Task.Run(() => { observer.Authoring.SubmitTransaction(new Command[] { new SetProperty(address, original) }); _ = observer.Authoring.DrainFailures(); observer.Authoring.Apply(); });
        }
        var disconnectedChooser = await Open();
        using (var process = System.Diagnostics.Process.GetProcessById(runtime.Pid))
        { process.Kill(entireProcessTree: true); process.WaitForExit(); }
        await NameUiWait(() => !PickerField<Button>(disconnectedChooser, "_confirm").IsEnabled, "cached-list chooser invalidates on real session failure");
        Check("real transport failure disables cached-list Confirm", !PickerField<Button>(disconnectedChooser, "_confirm").IsEnabled);
        disconnectedChooser.Close();
    }



    private static T? NameUiField<T>(MainWindow window, string field) where T : class =>
        typeof(MainWindow).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) as T;

    private static void NameUiSnapshot(MainWindow window, InspectorSnapshot snapshot) =>
        typeof(MainWindow).GetMethod("OnInspectorChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                          .Invoke(window, new object[] { snapshot });

    // Wire calls of the independent observer must not block the Windows dispatcher,
    // particularly while a dialog disables the owner of the native child window.
    private static async Task NameUiWait(Func<Task<bool>> ready, string purpose, int seconds = 30)
    {
        long deadline = Environment.TickCount64 + seconds * 1000L;
        while (!await ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(purpose);
            await Task.Delay(25);
        }
    }

    private static async Task NameUiWait(Func<bool> ready, string purpose, int seconds = 30)
    {
        long deadline = Environment.TickCount64 + seconds * 1000L;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(purpose);
            await Task.Delay(25);
        }
    }

    private static bool NameUiKey(TextBox box, Key key)
    {
        var input = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = box, Key = key };
        box.RaiseEvent(input);
        return input.Handled;
    }

    private static async Task CheckNameUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        void Check(string name, bool ok, string detail = "") => checks.Add(new NameUiCheck(name, ok, detail));
        await NameUiWait(() => NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")?.Count > 0 &&
                               NameUiField<EditorWorker>(window, "_worker") is not null, "the actual editor connects", 120);
        RuntimeProcess runtime = NameUiField<RuntimeProcess>(window, "_runtime") ?? throw new InvalidOperationException("no hosted Runtime");
        work(runtime.Launch.WorkDirectory);
        Check("actual Windows MainWindow is visible", window.IsVisible && window.ClientSize.Width > 0 && window.ClientSize.Height > 0);
        var rows = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!;
        HierarchyRow row = rows[0];
        NameUiField<ListBox>(window, "_entities")!.SelectedItem = row;
        await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == row.Node &&
                               NameUiField<TextBox>(window, "_nameBox") is not null, "the actual Name field appears");

        using RemoteSession observer = RemoteSession.Connect(SessionFile.Read(runtime.SessionPath));
        SubscriptionId names = observer.Authoring.Subscribe(new Atlantis.Gameplay.Authoring.EventFilter(
            Atlantis.Gameplay.Authoring.EventKind.NodeNameChanged, row.Node));
        string ReadName() => observer.Authoring.ListNodes().Value!.First(n => n.Node == row.Node).Name;
        int DrainNames() => observer.Authoring.DrainEvents(names).Value!.Count;
        TextBox NameBox() => NameUiField<TextBox>(window, "_nameBox") ?? throw new InvalidOperationException("no Name TextBox");
        TextBox notes = NameUiField<TextBox>(window, "_notes")!;
        string original = ReadName();
        bool Applied() => NameUiField<TextBlock>(window, "_applyLine")?.Text?.StartsWith("apply: applied", StringComparison.Ordinal) == true;

        async Task Enter(string name, string check)
        {
            ulong beforeGeneration = observer.Control.Status().SceneGeneration;
            TextBox box = NameBox();
            Check(check + ": focus", box.Focus() && box.IsFocused);
            box.Text = name;
            Check(check + ": routed Enter handled", NameUiKey(box, Key.Enter));
            string prefix = name.Length > 0 ? name + " · " : row.Node.Value.ToString("N")[..8] + " · ";
            await NameUiWait(() => ReadName() == name && NameBox().Text == name && Applied() &&
                                   observer.Control.Status().SceneGeneration > beforeGeneration &&
                                   NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!
                                   .First(r => r.Node == row.Node).Label.StartsWith(prefix, StringComparison.Ordinal), check + " settles");
            Check(check + ": backend and actual field", ReadName() == name && NameBox().Text == name);
            Check(check + ": one name event", DrainNames() == 1);
        }

        async Task NoChange(string check, string expected, ulong generation)
        {
            // Ordinary functional settling, not a latency/performance threshold.
            await Task.Delay(250);
            Check(check + ": no mutation/event/apply", ReadName() == expected && DrainNames() == 0 &&
                  observer.Control.Status().SceneGeneration == generation);
        }

        void Outside(string name)
        {
            observer.Authoring.SubmitTransaction(new Command[] { new SetNodeName(row.Node, name) });
            if (observer.Authoring.DrainFailures().Count != 0) throw new InvalidOperationException("external rename refused");
        }

        try
        {
            Check("Name field starts at observed source value", NameBox().Text == original);
            _ = DrainNames();
            await Enter("UI smoke 灯", "Enter rename");
            Check("actual Hierarchy label follows rename", NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!
                  .First(r => r.Node == row.Node).Label.StartsWith("UI smoke 灯 · ", StringComparison.Ordinal));

            ulong generation = observer.Control.Status().SceneGeneration;
            TextBox same = NameBox();
            same.Focus();
            same.Text = "UI smoke 灯";
            Check("same-value Enter handled", NameUiKey(same, Key.Enter));
            await NoChange("same-value Enter", "UI smoke 灯", generation);

            TextBox escape = NameBox();
            Check("Escape focus", escape.Focus() && escape.IsFocused);
            escape.Text = "cancel this draft";
            Check("Escape routed key handled", NameUiKey(escape, Key.Escape));
            Check("Escape restores actual text", escape.Text == "UI smoke 灯");
            await NoChange("Escape", "UI smoke 灯", generation);

            TextBox unfocus = NameBox();
            Check("lost-focus draft focus", unfocus.Focus() && unfocus.IsFocused);
            unfocus.Text = "leave this draft";
            var diagnostics = window.GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.Content?.ToString() == "Diagnostics");
            diagnostics.IsChecked = true;
            await NameUiWait(() => notes.IsEffectivelyVisible && notes.Bounds.Width > 0, "Diagnostics is arranged");
            Check("focus moves to another real TextBox", notes.Focus() && notes.IsFocused);
            diagnostics.IsChecked = false;
            await NameUiWait(() => NameBox().Text == "UI smoke 灯", "deferred blur restores the displayed name draft");
            Check("LostFocus restores actual text", NameBox().Text == "UI smoke 灯");
            await NoChange("LostFocus", "UI smoke 灯", generation);

            TextBox invalid = NameBox();
            invalid.Focus();
            invalid.Text = new string('x', 256);
            NameUiKey(invalid, Key.Enter);
            await NameUiWait(() => NameUiField<TextBlock>(window, "_editLine")?.Text?.Contains("InvalidNodeName", StringComparison.Ordinal) == true,
                             "invalid name refusal is displayed");
            Check("invalid name refusal is displayed", NameUiField<TextBlock>(window, "_editLine")!.Text!.Contains("InvalidNodeName", StringComparison.Ordinal));
            await NoChange("invalid draft", "UI smoke 灯", generation);

            await Enter("", "clear name");
            Check("empty name uses actual fallback label", NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!
                  .First(r => r.Node == row.Node).Label.StartsWith(row.Node.Value.ToString("N")[..8] + " · ", StringComparison.Ordinal));
            generation = observer.Control.Status().SceneGeneration;
            NameUiField<Button>(window, "_undo")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => ReadName() == "UI smoke 灯" && NameBox().Text == "UI smoke 灯" && Applied() &&
                                   observer.Control.Status().SceneGeneration > generation, "actual Undo button settles");
            Check("actual Undo button restores name", ReadName() == "UI smoke 灯" && DrainNames() == 1);
            generation = observer.Control.Status().SceneGeneration;
            NameUiField<Button>(window, "_redo")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => ReadName() == "" && NameBox().Text == "" && Applied() &&
                                   observer.Control.Status().SceneGeneration > generation, "actual Redo button settles");
            Check("actual Redo button clears name", ReadName() == "" && DrainNames() == 1);

            TextBox old = NameBox();
            old.Focus();
            old.Text = "stale typed draft";
            Outside("external UI smoke");
            await NameUiWait(() => !ReferenceEquals(old, NameBox()) && NameBox().Text == "external UI smoke", "external rename cancels actual draft");
            Check("observed external rename cancels actual draft", !ReferenceEquals(old, NameBox()) && NameBox().Text == "external UI smoke");
            _ = DrainNames();
            generation = observer.Control.Status().SceneGeneration;
            TextBox external = NameBox();
            external.Focus();
            NameUiKey(external, Key.Enter);
            await NoChange("Enter after external refresh", "external UI smoke", generation);

            // Deterministic dispatcher ordering: an old deferred callback must
            // not overwrite a newer snapshot that arrived before it was run.
            InspectorSnapshot shown = NameUiField<InspectorSnapshot>(window, "_inspectorShown")!;
            TextBox queued = NameBox();
            queued.Focus();
            queued.Text = "queued draft";
            NameUiSnapshot(window, shown with { });
            Check("queued-race setup deferred a real snapshot", NameUiField<InspectorSnapshot>(window, "_inspectorDeferred") is not null);
            notes.Focus();
            NameUiSnapshot(window, shown with { Name = "newer queued snapshot" });
            await Task.Delay(50);
            Check("old deferred callback cannot overwrite newer actual field", NameBox().Text == "newer queued snapshot", NameBox().Text ?? "");
            NameUiSnapshot(window, shown);
        }
        finally
        {
            Outside(original);
            await NameUiWait(() => ReadName() == original && NameBox().Text == original, "original observed name restored");
            Check("original name restored without Save", ReadName() == original);
        }
    }

    private static async Task CheckAssetBrowseUi(MainWindow window, List<NameUiCheck> checks, Action<string> work)
    {
        void Check(string name, bool ok) => checks.Add(new(name, ok));
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        void Invoke(string method) => typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => NameUiField<RuntimeProcess>(window, "_runtime") is { } runtime &&
            File.Exists(runtime.SessionPath) && Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "hosted Editor ready", 90);
        var runtime = Field<RuntimeProcess>("_runtime");
        work(runtime.Launch.WorkDirectory);
        using var peer = RemoteSession.Connect(SessionFile.Read(runtime.SessionPath));
        var originalDocument = peer.Authoring.DocumentState().Value!;
        Field<TabControl>("_assetTabs").SelectedIndex = 1;
        var browser = Field<AssetBrowser>("_assetBrowser");
        var list = Field<ListBox>("_assetsList");
        var search = Field<TextBox>("_assetSearch");
        var sort = Field<ComboBox>("_assetSort");
        var group = Field<ComboBox>("_assetGroup");
        var clear = Field<Button>("_assetClearFilters");
        var image = Field<Image>("_previewImage");
        var preview = Field<Button>("_previewMesh");
        await NameUiWait(() => browser.State == "Ready" && list.ItemCount > 0, "catalog ready");
        var mesh = browser.Visible.First(asset => asset.Type == AssetType.Mesh);
        var worker = Field<EditorWorker>("_worker");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(EditorWorker).GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(worker,
            new object[] { (Action<RemoteSession>)(_ => { held.SetResult(); release.Task.GetAwaiter().GetResult(); }) });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            foreach (AssetSummary next in browser.Visible.Take(24)) list.SelectedItem = next;
            list.SelectedItem = mesh;
            var pending = (System.Collections.IDictionary)typeof(EditorWorker).GetField("_assetDetailWork",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)!;
            Check("rapid selection keeps one queued detail for the surface", pending.Count == 1);
        }
        finally { release.SetResult(); }
        list.SelectedItem = mesh;
        await NameUiWait(() => browser.Details?.Guid == mesh.Guid && preview.IsEnabled, "mesh details");
        Click(preview);
        await NameUiWait(() => image.Source is not null && image.IsVisible, "explicit mesh preview", 90);
        object? png = image.Source;
        var details = browser.Details;
        object rows = list.ItemsSource!;
        sort.SelectedIndex = 1; group.SelectedIndex = 1;
        await NameUiWait(() => list.Items.OfType<AssetGroupHeader>().Any(), "type grouping");
        Check("sort and grouping retain the selected GUID, details and preview", browser.Selected == mesh.Guid &&
            browser.Details == details && ReferenceEquals(image.Source, png));
        bool AssetInView(AssetGuid guid)
        {
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            var item = list.GetVisualDescendants().OfType<ListBoxItem>()
                .SingleOrDefault(row => row.DataContext is AssetSummary asset && asset.Guid == guid);
            return item?.TranslatePoint(default, scroll) is Point point &&
                point.Y + item.Bounds.Height > 0 && point.Y < scroll.Viewport.Height;
        }
        async Task SettleAssetLayout()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            // Let deferred layout and selection scrolling finish before checking
            // the final viewport, rather than a transient anchor restoration.
            await Task.Delay(120);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        async Task<AssetGuid> ScrollAwayFromSelection()
        {
            await SettleAssetLayout();
            var assets = list.Items.OfType<AssetSummary>().ToArray();
            int selectedIndex = Array.FindIndex(assets, asset => asset.Guid == mesh.Guid);
            var far = assets[selectedIndex < assets.Length / 2 ? ^1 : 0];
            list.ScrollIntoView(far);
            await SettleAssetLayout();
            Check("anchor regression starts with selected asset outside viewport", !AssetInView(mesh.Guid));
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            return list.GetVisualDescendants().OfType<ListBoxItem>()
                .Where(row => row.DataContext is AssetSummary asset && AssetInView(asset.Guid))
                .OrderBy(row => row.TranslatePoint(default, scroll)!.Value.Y)
                .Select(row => ((AssetSummary)row.DataContext!).Guid).First();
        }
        AssetGuid sortAnchor = await ScrollAwayFromSelection();
        sort.SelectedIndex = 0;
        await SettleAssetLayout();
        Check("sorting preserves top GUID anchor with offscreen selection and unchanged details/PNG",
            AssetInView(sortAnchor) && browser.Selected == mesh.Guid && browser.Details == details && ReferenceEquals(image.Source, png));
        AssetGuid groupAnchor = await ScrollAwayFromSelection();
        group.SelectedIndex = 2;
        await SettleAssetLayout();
        Check("grouping preserves top GUID anchor with offscreen selection and unchanged details/PNG",
            AssetInView(groupAnchor) && browser.Selected == mesh.Guid && browser.Details == details && ReferenceEquals(image.Source, png));

        var material = browser.Items.First(asset => asset.Type == AssetType.Material &&
            peer.Assets.GetAsset(asset.Guid).Value.Dependencies.Any(guid => browser.Items.Any(item => item.Guid == guid)));
        list.SelectedItem = browser.Visible.Single(asset => asset.Guid == material.Guid);
        await NameUiWait(() => browser.Details?.Guid == material.Guid, "actively selected material details");
        await SettleAssetLayout();
        Check("active selection still reveals the selected asset", AssetInView(material.Guid));
        search.Text = material.Guid.ToString();
        await NameUiWait(() => list.ItemCount == 2, "single material plus group header");
        AssetGuid dependency = browser.Details!.Dependencies.First(guid => browser.Items.Any(asset => asset.Guid == guid));
        Click(Field<StackPanel>("_assetDetails").Children.OfType<Button>().Single(button => button.Content?.ToString() == dependency.ToString()));
        await NameUiWait(() => browser.Selected == dependency && browser.Details?.Guid == dependency, "dependency navigation settles");
        await SettleAssetLayout();
        Check("dependency navigation clears filters and reveals target after queued anchor restoration",
            search.Text == "" && Field<ComboBox>("_assetTypes").SelectedIndex == 0 && AssetInView(dependency));
        sort.SelectedIndex = 1; group.SelectedIndex = 1;
        list.SelectedItem = browser.Visible.Single(asset => asset.Guid == mesh.Guid);
        await NameUiWait(() => browser.Details?.Guid == mesh.Guid, "restore mesh after anchor regressions");
        await SettleAssetLayout();
        Check("group headers are disabled and keyboard cannot select them",
            list.GetVisualDescendants().OfType<ListBoxItem>().Where(item => item.DataContext is AssetGroupHeader)
                .All(item => !item.IsEnabled && !item.Focusable));
        await NameUiWait(() => list.ContainerFromItem(mesh) is ListBoxItem, "selected row remains in view after grouping");
        var selectedRow = (ListBoxItem)list.ContainerFromItem(mesh)!;
        selectedRow.Focus();
        selectedRow.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
        await NameUiWait(() => list.SelectedItem is AssetSummary next && next.Guid != mesh.Guid, "keyboard crosses group boundary");
        Check("Down skips the intervening group header", list.SelectedItem is AssetSummary { Type: AssetType.Texture });
        list.SelectedItem = mesh;
        await NameUiWait(() => browser.Details?.Guid == mesh.Guid, "restore selected mesh after keyboard navigation");
        var keptRows = list.ItemsSource;
        long obsolete = browser.Select(mesh.Guid);
        Invoke("RenderAssets");
        Check("detail render keeps the list surface", ReferenceEquals(keptRows, list.ItemsSource));
        search.Focus(); search.Text = "no assets match this query";
        await NameUiWait(() => list.ItemCount == 0 && browser.DetailIntent is null, "selection hidden");
        Check("hidden selection keeps GUID and disables asset actions", browser.Selected == mesh.Guid && browser.Details is null &&
            !preview.IsEnabled && !Field<Button>("_addMesh").IsEnabled && !Field<Button>("_rebuildStart").IsEnabled &&
            !Field<Button>("_assetCopyGuid").IsEnabled && image.Source is null &&
            Field<TextBlock>("_assetsState").Text!.Contains("Selected asset is hidden", StringComparison.Ordinal));
        Check("late detail cannot restore a hidden asset", !browser.CompleteDetail(obsolete, mesh.Guid,
            Outcome<AssetDetails, AssetError>.Ok(details!)));
        Click(clear);
        await NameUiWait(() => browser.Details?.Guid == mesh.Guid && list.SelectedItem is AssetSummary, "reveal selected asset");
        Check("Clear filters restores selected GUID and search focus", search.IsFocused && browser.Selected == mesh.Guid &&
            sort.SelectedIndex == 1 && group.SelectedIndex == 1);
        Click(Field<Button>("_assetCopyGuid"));
        await NameUiWait(async () => await window.Clipboard!.TryGetTextAsync() == mesh.Guid.ToString(), "GUID clipboard write");
        Check("selected GUID copies exactly", await window.Clipboard!.TryGetTextAsync() == mesh.Guid.ToString());
        var source = Field<StackPanel>("_assetDetails").Children.OfType<SelectableTextBlock>()
            .First(text => text.Text?.Contains(mesh.Source, StringComparison.Ordinal) == true);
        Check("full source and GUID are selectable", source.Text!.Contains(mesh.Guid.ToString(), StringComparison.Ordinal));
        Click(preview);
        await NameUiWait(() => image.Source is not null && image.IsVisible, "preview after reveal", 90);
        await Capture("100-assets-standard");
        window.Width = 960; window.Height = 650;
        group.SelectedIndex = 2;
        await NameUiWait(() => list.Items.OfType<AssetGroupHeader>().Any(), "source grouping at compact size");
        Check("source grouping keeps current asset", browser.Selected == mesh.Guid && browser.SelectionVisible);
        await Capture("100-assets-compact");

        browser.ClearSelection();
        AssetGuid Id(int n) => new(new Guid(n, 114, 4114, new byte[] { 0x81, 0x14, 0, 0, 0, 0, 0, 1 }));
        var synthetic = Enumerable.Range(1, 10000).Select(n => new AssetSummary(Id(n), (AssetType)(n % 5),
            (n % 2 == 0 ? "assets:" : "content:") + string.Concat(Enumerable.Repeat("long_source_directory/", 10)) +
            "item_" + n.ToString("D5") + ".png")).ToArray();
        browser.CompleteList(browser.BeginList(), Outcome<IReadOnlyList<AssetSummary>, AssetError>.Ok(synthetic));
        sort.SelectedIndex = 0; group.SelectedIndex = 0;
        Invoke("RenderAssets");
        await NameUiWait(() => list.ItemCount == 10000 && list.GetVisualDescendants().OfType<ListBoxItem>().Any(), "long list layout");
        int firstRealized = list.GetVisualDescendants().OfType<ListBoxItem>().Count();
        Check("ten thousand summaries realize a bounded row buffer", firstRealized > 0 && firstRealized < 100);
        list.ScrollIntoView(synthetic[^1]);
        await NameUiWait(() => list.ContainerFromItem(synthetic[^1]) is ListBoxItem, "last result reachable");
        Check("the final long-list asset is reachable with bounded realization",
            list.GetVisualDescendants().OfType<ListBoxItem>().Count() < 100);
        list.SelectedItem = synthetic[^1];
        await NameUiWait(() => browser.DetailState == nameof(AssetError.UnknownAsset), "unlisted synthetic detail diagnostic");
        Check("detail failure retains searchable results and full selectable source",
            browser.State == "Ready" && browser.Visible.Count == 10000 &&
            Field<StackPanel>("_assetDetails").Children.OfType<SelectableTextBlock>()
                .Any(text => text.Text?.Contains(synthetic[^1].Source, StringComparison.Ordinal) == true));
        await Capture("100-assets-long-list");
        Invoke("LoadAssets");
        await NameUiWait(() => browser.State == "Ready" && browser.Items.Count == peer.Assets.ListAssets().Value.Count &&
            browser.Items.Count != 10000, "restore Runtime catalog");
        var target = browser.Visible.First(asset => asset.Type == AssetType.Mesh);
        list.SelectedItem = target;
        await NameUiWait(() => Field<Button>("_addMesh").IsEnabled, "Add to Scene");
        var before = peer.Authoring.ListNodes().Value.Select(node => node.Node).ToHashSet();
        Click(Field<Button>("_addMesh"));
        search.Text = "no assets match this query";
        await NameUiWait(() => Field<Button>("_undo").IsEnabled && peer.Authoring.ListNodes().Value.Count == before.Count + 1 &&
            Field<Selection>("_selection").Node is EntityGuid added && !before.Contains(added),
            "admitted Add to Scene settles despite changed browser", 45);
        EntityGuid created = Field<Selection>("_selection").Node!.Value;
        SceneAddress meshAddress = SceneSchema.AddressOf(peer.Authoring.Schema, created, "Renderable", "meshAsset")!.Value;
        Check("Add to Scene uses the admitted visible mesh",
            peer.Authoring.GetProperty(meshAddress).Value.TryGetAsset(out AssetGuid referenced) && referenced == target.Guid);
        Click(Field<Button>("_undo"));
        await NameUiWait(() => peer.Authoring.ListNodes().Value.Count == before.Count && Field<Button>("_redo").IsEnabled,
            "Undo restores scene");
        Check("browse preserves the document and existing history contract",
            peer.Authoring.ListNodes().Value.Select(node => node.Node).ToHashSet().SetEquals(before));
        Click(clear);

        async Task Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0114_CAPTURE_DIR") is not string folder) return;
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name + ".ready"), runtime.Launch.WorkDirectory);
            await NameUiWait(() => File.Exists(Path.Combine(folder, name + ".done")), "native capture " + name, 180);
        }
    }

    private static async Task CheckAssetsUi(MainWindow window, List<NameUiCheck> checks)
    {
        void Check(string name, bool ok, string detail = "") => checks.Add(new NameUiCheck(name, ok, detail));
        RuntimeProcess runtime = NameUiField<RuntimeProcess>(window, "_runtime")!;
        using RemoteSession observer = RemoteSession.Connect(SessionFile.Read(runtime.SessionPath));
        var tabs = NameUiField<TabControl>(window, "_assetTabs")!;
        var browser = NameUiField<AssetBrowser>(window, "_assetBrowser")!;
        var selection = NameUiField<Selection>(window, "_selection")!;
        var undo = NameUiField<Button>(window, "_undo")!;
        var redo = NameUiField<Button>(window, "_redo")!;
        EntityGuid? selected = selection.Node;
        var history = (undo.Content, redo.Content, undo.IsEnabled, redo.IsEnabled);
        ulong generation = observer.Control.Status().SceneGeneration;
        tabs.SelectedIndex = 1;
        await NameUiWait(() => browser.State == "Ready" && browser.Items.Count > 0, "Assets tab loads through actual worker");
        Check("assets UI: full shared list", browser.Items.SequenceEqual(observer.Assets.ListAssets().Value));
        long ListRequests() => (long)typeof(AssetBrowser).GetField("_listRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
        long listRequests = ListRequests();
        var controls = window.GetVisualDescendants().OfType<Control>().ToArray();
        Check("assets UI: fixed snapshot recovery note", controls.OfType<TextBlock>().Any(b => b.Text?.Contains("restart Runtime", StringComparison.Ordinal) == true && b.Text.Contains("does not reread disk", StringComparison.Ordinal)));
        TextBox search = controls.OfType<TextBox>().Single(b => b.PlaceholderText == "Search name, path or GUID");
        ComboBox types = controls.OfType<ComboBox>().Single(b => b.Items.Cast<object>().Any(v => v?.ToString() == "All types"));
        ListBox list = NameUiField<ListBox>(window, "_assetsList")!;
        var material = browser.Items.First(v => v.Type == Atlantis.Gameplay.Assets.AssetType.Material && v.Source.StartsWith("assets:", StringComparison.Ordinal));
        types.SelectedIndex = 3;
        search.Text = "no-such-asset-0081";
        await NameUiWait(() => browser.Search == "no-such-asset-0081", "text filter dispatches");
        Check("assets UI: no matching state", browser.ViewState == "No matching assets");
        search.Text = material.Guid.ToString();
        await NameUiWait(() => browser.Search == material.Guid.ToString(), "GUID filter dispatches");
        Check("assets UI: type and GUID filters are local", browser.Visible.Count == 1 && browser.Visible[0] == material);
        search.Text = material.Source.ToUpperInvariant();
        await NameUiWait(() => browser.Search == material.Source.ToUpperInvariant(), "source filter dispatches");
        Check("assets UI: source filter", browser.Visible.Any(v => v.Guid == material.Guid));
        list.SelectedItem = browser.Visible.First(v => v.Guid == material.Guid);
        await NameUiWait(() => browser.Details?.Guid == material.Guid, "actual detail query");
        Check("assets UI: displayed metadata", NameUiField<StackPanel>(window, "_assetDetails")!.Children.OfType<TextBlock>().Any(b => b.Text?.Contains("artifact schema:", StringComparison.Ordinal) == true));
        var details = controls.OfType<Expander>().Single(e => e.Header?.ToString() == "Asset details");
        details.IsExpanded = true;
        await NameUiWait(() => details.GetVisualDescendants().OfType<Button>().Any(b => b.Content?.ToString() == "Copy GUID"),
            "copy control is reachable in Asset details");
        var copy = details.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Copy GUID");
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => browser.DetailState == "Ready", "copy after detail");
        string? copied = await window.Clipboard!.TryGetTextAsync();
        Check("assets UI: actual clipboard GUID", copied == material.Guid.ToString(), copied ?? "");
        Check("assets UI: filters selection and copy do not reload", ListRequests() == listRequests);
        var reload = controls.OfType<Button>().Single(b => b.Content?.ToString() == "Reload view");
        // No dispatcher yield between selection and Reload: the real worker's
        // old completion cannot be consumed before the view invalidates it.
        var oldDetails = browser.Details!;
        list.SelectedItem = null;
        list.SelectedItem = browser.Visible.First(v => v.Guid == material.Guid);
        long pendingDetail = (long)typeof(AssetBrowser).GetField("_detailRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
        Check("assets UI: detail is pending before Reload", browser.Details is null && browser.DetailState == "Loading");
        reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => browser.State == "Ready" && browser.Details?.Guid == material.Guid && browser.DetailState == "Ready",
                         "pending detail is requested again after Reload");
        var reloadedDetails = browser.Details!;
        Check("assets UI: pending-detail Reload resolves from current Runtime snapshot",
              Json.Write(Codec.Encode(reloadedDetails)) == Json.Write(Codec.Encode(observer.Assets.GetAsset(material.Guid).Value)));
        bool? lateAccepted = null;
        Dispatcher.UIThread.Post(() =>
        {
            lateAccepted = browser.CompleteDetail(pendingDetail, material.Guid,
                Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>.Ok(oldDetails with { Tool = "late stale callback" }));
            if (lateAccepted == true)
                typeof(MainWindow).GetMethod("RenderAssets", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        });
        await NameUiWait(() => lateAccepted is not null, "old detail callback arrives after refreshed result");
        Check("assets UI: late old callback cannot overwrite refreshed model or panel", lateAccepted == false &&
              ReferenceEquals(browser.Details, reloadedDetails) && NameUiField<StackPanel>(window, "_assetDetails")!.Children.OfType<TextBlock>()
                  .Any(b => b.Text?.Contains("tool: " + reloadedDetails.Tool, StringComparison.Ordinal) == true && !b.Text.Contains("late stale callback", StringComparison.Ordinal)));
        for (int i = 0; i < 3; ++i)
        {
            reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => browser.State == "Ready" && browser.Details?.Guid == material.Guid && browser.DetailState == "Ready",
                             "actual Reload view and selected detail");
            Check("assets UI: Reload preserves selection " + i, browser.Selected == material.Guid);
        }
        Check("assets UI: browsing leaves Hierarchy history and generation intact", selection.Node == selected &&
            history == (undo.Content, redo.Content, undo.IsEnabled, redo.IsEnabled) && observer.Control.Status().SceneGeneration == generation);
        if (browser.Details!.Dependencies.Count > 0)
        {
            AssetGuid dependency = browser.Details.Dependencies[0];
            var button = NameUiField<StackPanel>(window, "_assetDetails")!.Children.OfType<Button>().First();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => browser.Details?.Guid == dependency, "actual dependency navigation");
            Check("assets UI: dependency navigation", browser.Selected == dependency && selection.Node == selected);
        }
        tabs.SelectedIndex = 0;
        var document = new RemoteAuthoringDocument(observer.Authoring, observer);
        TypeId renderable = SceneSchema.TypeOf(document.Schema, "Renderable")!.Value;
        EntityGuid node = observer.Authoring.ListNodes().Value.First(n => observer.Authoring.ListComponents(n.Node).Value.Contains(renderable)).Node;
        var rows = NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!;
        NameUiField<ListBox>(window, "_entities")!.SelectedItem = rows.First(r => r.Node == node);
        await NameUiWait(() => NameUiField<InspectorSnapshot>(window, "_inspectorShown")?.Subject == node, "actual Renderable Inspector");
        TextBox MaterialBox() => RevealGuidBox(InspectorRow(window, "Renderable.materialAsset"));
        SceneAddress address = SceneSchema.AddressOf(document.Schema, node, "Renderable", "materialAsset")!.Value;
        AssetGuid original = document.GetProperty(address)!.Value.AsAsset();
        var replacement = browser.Items.First(v => v.Type == Atlantis.Gameplay.Assets.AssetType.Material && v.Guid != original && v.Source.StartsWith("assets:", StringComparison.Ordinal));
        tabs.SelectedIndex = 1; types.SelectedIndex = 0; search.Text = replacement.Guid.ToString();
        await NameUiWait(() => browser.Search == replacement.Guid.ToString(), "replacement filter dispatches");
        list.SelectedItem = browser.Visible.Single();
        await NameUiWait(() => browser.Details?.Guid == replacement.Guid, "replacement selected");
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(async () => (copied = await window.Clipboard!.TryGetTextAsync()) == replacement.Guid.ToString(),
            "replacement clipboard write");
        tabs.SelectedIndex = 0;
        TextBox field = MaterialBox(); field.Focus(); field.Text = copied;
        NameUiKey(field, Key.Enter); window.Focus();
        await NameUiWait(() => document.GetProperty(address)!.Value.AsAsset() == replacement.Guid && observer.Control.Status().SceneGeneration > generation, "pasted GUID commits and applies");
        Check("assets UI: clipboard pasted through existing Inspector", document.GetProperty(address)!.Value.AsAsset() == replacement.Guid);
        undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => document.GetProperty(address)!.Value.AsAsset() == original, "actual material Undo");
        Check("assets UI: actual Undo restores GUID", document.GetProperty(address)!.Value.AsAsset() == original);
        redo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => document.GetProperty(address)!.Value.AsAsset() == replacement.Guid, "actual material Redo");
        Check("assets UI: actual Redo restores GUID", document.GetProperty(address)!.Value.AsAsset() == replacement.Guid);
        undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => document.GetProperty(address)!.Value.AsAsset() == original && redo.IsEnabled &&
            redo.Content?.ToString() == "Redo edit Renderable.materialAsset" &&
            NameUiField<TextBlock>(window, "_applyLine")!.Text!.StartsWith("apply: applied", StringComparison.Ordinal), "restore original material and settle history/apply");
    }

    private static void MeshAddModelChecks()
    {
        var doc = new FakeDocument();
        var node = FakeDocument.Guid(87);
        var mesh = AssetGuid.Parse("00000000-0000-4000-8000-000000000087");
        TypeId renderable = new(870);
        FieldId meshField = new(871), materialField = new(872);
        var schema = doc.Schema.Append(new SchemaType(renderable, "asset_system::scene::Renderable", TypeKind.Struct, 1,
            new[] {
                new SchemaField(meshField, "meshAsset", TypeKind.Primitive, PrimitiveKind.AssetGuid, default, FieldFlags.Serializable),
                new SchemaField(materialField, "materialAsset", TypeKind.Primitive, PrimitiveKind.AssetGuid, default, FieldFlags.Serializable | FieldFlags.Optional)
            }, Array.Empty<SchemaConstant>())).ToList();
        var plan = HierarchyCommands.AddMesh(schema, 3, node, mesh);
        Check(plan.Commands is [CreateNode create, SetProperty set] && create.Node == node && create.Position == 3 &&
              create.Components.SequenceEqual(new[] { renderable }) && set.Address == new SceneAddress(node, renderable, meshField) &&
              set.Value.AsAsset() == mesh, "mesh add plans one initialized Renderable");
        Check(HierarchyCommands.AddMesh(doc.Schema, 0, node, mesh).Refusal is not null, "mesh add requires the authoring schema field");
        var state = new NodeState(node, 3, null, Array.Empty<EntityGuid>(), new ComponentState[] {
            new(FakeDocument.Transform, new[] {
                (new SceneAddress(node, FakeDocument.Transform, FakeDocument.Position), PropertyValue.FromVec3(Vector3.Zero)),
                (new SceneAddress(node, FakeDocument.Transform, FakeDocument.Euler), PropertyValue.FromVec3(Vector3.Zero)),
                (new SceneAddress(node, FakeDocument.Transform, FakeDocument.ScaleField), PropertyValue.FromVec3(Vector3.One))
            }),
            new(renderable, new[] {
                (new SceneAddress(node, renderable, meshField), PropertyValue.FromAsset(mesh)),
                (new SceneAddress(node, renderable, materialField), PropertyValue.Absent)
            })
        });
        var edit = HierarchyCommands.AddedMeshHistory(schema, state, mesh);
        Check(edit?.Structure is [NodeLife { Created: true }] && StructuralSteps.Commands(edit, false, schema) is [DestroyNode destroy] &&
              destroy.Node == node && StructuralSteps.Commands(edit, true, schema)[0] is CreateNode { Node: var restored } && restored == node,
              "mesh add is one structural step restoring the same GUID");
        Check(HierarchyCommands.AddedMeshHistory(schema, state with { Name = "external" }, mesh) is null,
              "mesh add does not capture externally changed state as its own");
        doc.Add(87, null, LocalTransform.Identity);
        var tree = new DocumentTree();
        tree.Rebuild(doc);
        Check(edit is not null && StructuralSteps.Check(edit, true, new DocumentView(doc, tree)) == HistoryResult.ChangedElsewhere,
              "mesh add redo refuses an external node with the same GUID");
        var apply = new ApplyController(doc);
        apply.AfterLocalEdit(true);
        apply.AfterLocalEdit(true);
        Check(doc.Applies == 1, "settled mesh edits coalesce during pending apply");
        apply.LostApplyAcceptance();
        apply.AfterLocalEdit(true);
        Check(doc.Applies == 1 && apply.Suspended && apply.Status == ApplyStatus.Unknown, "settled mesh edit waits during apply suspension");
        apply.Retry();
        Check(doc.Applies == 2, "explicit Retry applies without creating another node");
    }

    private static void InspectorChecks()
    {
        MeshAddModelChecks();
        var document = new FakeDocument();
        EntityGuid light = document.Add(1, null, LocalTransform.Identity, FakeDocument.Light);
        EntityGuid camera = document.Add(2, null, LocalTransform.Identity, FakeDocument.CameraType);
        var tree = new DocumentTree();
        tree.Rebuild(document);
        var selection = new Selection();
        var inspector = new InspectorModel(document);

        inspector.Refresh(light);
        Check(inspector.Fields.Select(f => f.Path).SequenceEqual(new[]
              {
                  "Transform.localPosition", "Transform.localEulerAnglesRadians", "Transform.localScale",
                  "Light.intensity", "Light.color", "Light.kind", "Light.range",
              }), "inspector: every field of every component, Transform first, in descriptor order");
        Check(inspector.Find("Light.intensity") is { Control: FieldControl.Float, Text: "1" } &&
              inspector.Find("Light.color") is { Control: FieldControl.Float3, Text: "1 1 1" } &&
              inspector.Find("Light.kind") is { Control: FieldControl.Enum, Text: "Directional" } &&
              inspector.Find("Transform.localScale") is { Control: FieldControl.Float3, Text: "1 1 1" },
              "inspector: each field's editor kind and the value as it shows it (enums by name)");
        Check(inspector.Find("Light.range") is { Optional: true, Present: false, Text: "" }, "inspector: an absent optional field shows empty");

        inspector.Refresh(camera);
        Check(inspector.Find("Camera.fog.density") is { Label: "fog.density", Text: "0.5" } && inspector.Find("Camera.fog") is null,
              "inspector: a nested struct is expanded in place, its leaf labelled by its path");
        Check(inspector.Find("Camera.exposureCompensationEv") is { Editable: false }, "inspector: a read-only field is not editable");

        // Commits: one transaction (one SetProperty) each.
        inspector.Refresh(light);
        EditPlan set = inspector.Commit("Light.intensity", " 2.5 ");
        Check(set.Refusal is null && set.Commands.Count == 1 && set.Commands[0] is SetProperty { Value: var v } && v.Equals(PropertyValue.FromFloat32(2.5f)),
              "inspector: a commit is one SetProperty of the parsed value");
        Check(Submit(document, tree, selection, set) is null, "inspector: the document accepts it");
        inspector.Refresh(light);
        Check(inspector.Find("Light.intensity")!.Text == "2.5", "inspector: the refreshed field shows the committed value");
        Check(inspector.Commit("Light.intensity", "2.5").Refusal == "unchanged", "inspector: a value equal to the current one is not a commit");
        Check(inspector.Commit("Light.intensity", "abc").Refusal == "not a number" && inspector.Commit("Light.intensity", "").Refusal == "not a number" &&
              inspector.Commit("Light.intensity", "NaN").Refusal == "not a number", "inspector: text that is not a number is refused with its reason");
        Check(inspector.Commit("Light.color", "1 2").Refusal == "expected three numbers", "inspector: a vector with the wrong count is refused");
        Check(Submit(document, tree, selection, inspector.Commit("Light.color", "0.5, 0.25 1")) is null &&
              document.GetProperty(new SceneAddress(light, FakeDocument.Light, FakeDocument.Color)) is { } color && color.Equals(PropertyValue.FromVec3(new Vector3(0.5f, 0.25f, 1))),
              "inspector: a vector commits (spaces or commas)");
        Check(Submit(document, tree, selection, inspector.Commit("Light.kind", "Point")) is null &&
              document.GetProperty(new SceneAddress(light, FakeDocument.Light, FakeDocument.Kind)) is { } kind && kind.Equals(PropertyValue.FromEnum(1)),
              "inspector: an enum commits by name");
        inspector.Refresh(light);
        Check(inspector.Find("Light.kind")!.Text == "Point" && inspector.Commit("Light.kind", "1").Refusal == "unchanged" &&
              inspector.Commit("Light.kind", "Sun").Refusal == "one of Directional, Point, Area", "inspector: an enum shows its name, accepts its number, and lists its choices on a bad name");
        inspector.Refresh(camera);
        Check(inspector.Commit("Camera.exposureCompensationEv", "1").Refusal == "the field is read-only", "inspector: a read-only field cannot be committed");
        Check(inspector.Commit("Light.missing", "1").Refusal == "no such field", "inspector: an unknown field is refused");

        // An optional field: set, then cleared; empty text clears it.
        inspector.Refresh(light);
        Check(Submit(document, tree, selection, inspector.Commit("Light.range", "12")) is null, "inspector: an optional field is set");
        inspector.Refresh(light);
        Check(inspector.Find("Light.range") is { Present: true, Text: "12" } && inspector.Clear("Light.range").Commands.Count == 1,
              "inspector: it shows present, and offers its clear");
        Check(Submit(document, tree, selection, inspector.Commit("Light.range", "")) is null, "inspector: empty text clears an optional field");
        inspector.Refresh(light);
        Check(inspector.Find("Light.range") is { Present: false } && inspector.Clear("Light.range").Refusal == "unchanged" &&
              inspector.Clear("Light.intensity").Refusal == "the field is not optional", "inspector: cleared, and a clear of a non-optional field is refused");

        // An outside change (another client) is seen by a refresh: the field follows the document.
        document.SubmitTransaction(new Command[] { new SetProperty(new SceneAddress(light, FakeDocument.Light, FakeDocument.Intensity), PropertyValue.FromFloat32(9.0f)) });
        document.DrainEvents();
        inspector.Refresh(light);
        Check(inspector.Find("Light.intensity")!.Text == "9", "inspector: a value changed elsewhere shows after a refresh (the field reverts to the document)");

        // Components: addable ones exclude what the node has and nested structs; add and remove are commands.
        Check(inspector.Addable().Select(t => t.ShortName).SequenceEqual(new[] { "Camera" }), "inspector: the addable components are the schema's top-level ones the node lacks");
        EditPlan add = inspector.AddComponent(FakeDocument.CameraType);
        Check(add.Commands.Single() is AddComponent && Submit(document, tree, selection, add) is null, "inspector: add component is one command");
        inspector.Refresh(light);
        Check(inspector.Find("Camera.fog.density") is not null && inspector.Addable().Count == 0 && inspector.AddComponent(FakeDocument.CameraType).Refusal == "the node has it",
              "inspector: the new component's fields appear");
        Check(inspector.RemoveComponent(FakeDocument.Transform).Refusal == "the Transform is required", "inspector: the Transform cannot be removed");
        Check(Submit(document, tree, selection, inspector.RemoveComponent(FakeDocument.Light)) is null, "inspector: remove component is one command");
        inspector.Refresh(light);
        Check(inspector.Find("Light.intensity") is null && inspector.RemoveComponent(FakeDocument.Light).Refusal == "the node does not have it",
              "inspector: the removed component's fields are gone");
        inspector.Refresh(null);
        Check(inspector.Fields.Count == 0 && inspector.Commit("Light.intensity", "1").Refusal == "no such field", "inspector: nothing selected shows nothing");
    }
}
