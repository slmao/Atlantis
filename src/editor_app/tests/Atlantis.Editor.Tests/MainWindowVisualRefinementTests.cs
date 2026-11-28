using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static int RunVisualRefinementUi(string runtime, string scene, string report)
    {
        var checks = new List<NameUiCheck>();
        int exitCode = 1;
        try
        {
            exitCode = AppBuilder.Configure(() => new VisualRefinementApplication(runtime, scene, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception exception)
        {
            checks.Add(new("Windows test host started", false, exception.ToString()));
        }
        File.WriteAllText(report, JsonSerializer.Serialize(new { passed = checks.Count(c => c.Ok), exitCode, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exitCode;
    }

    private sealed class VisualRefinementApplication(string runtime, string scene, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var window = new MainWindow(new EditorOptions(runtime, scene) { DisableWorkspaceSettings = true });
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exitCode = 0;
                try { await CheckVisualRefinementUi(window, checks); }
                catch (Exception ex)
                {
                    checks.Add(new("Visual refinement UI completed", false, ex.ToString()));
                    exitCode = 1;
                }
                window.GetType().GetField("_leaveCloseApproved", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(window, true);
                window.Close();
                desktop.Shutdown(exitCode);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task CheckVisualRefinementUi(MainWindow window, List<NameUiCheck> checks)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        T Visible<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(control => control.IsEffectivelyVisible && AutomationProperties.GetName(control) == name);
        void Verify(string name, bool result, string detail = "")
        {
            if (!result) throw new InvalidOperationException(name + " " + detail);
            checks.Add(new(name, true, detail));
            Console.WriteLine(name + " " + detail);
        }
        var hierarchy = Field<ListBox>("_entities");
        var selection = Field<Selection>("_selection");
        var host = Field<ViewportHost>("_viewport");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true && hierarchy.ItemCount > 0,
            "native child and hierarchy ready", 90);
        nint hwnd = window.TryGetPlatformHandle()!.Handle;
        uint dpi = GetDpiForWindow(hwnd);
        Verify("real Windows DPI agrees with logical scaling",
            (dpi == 96 || dpi == 144) && Math.Abs(window.RenderScaling - dpi / 96.0) < 0.001, dpi.ToString());
        var runtime = Field<RuntimeProcess>("_runtime");
        using var peer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var reported = Field<TextBlock>("_transportState");
        bool initiallyPaused = await Task.Run(() => peer.Control.Status().Paused);
        Verify("initial transport state agrees with the Runtime", reported.Text == (initiallyPaused ? "Paused" : "Running"));
        var pause = Field<Button>("_pause");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => reported.Text == "Paused", "the existing Pause route settles before displaying Paused");
        var play = Field<Button>("_play");
        var step = Field<Button>("_step");
        Verify("paused guard exposes Play and Step", play.IsEnabled && step.IsEnabled && !pause.IsEnabled);
        step.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => reported.Text == "Running", "the existing Play route restores Running");
        Verify("running guard disables Play and Step", !play.IsEnabled && !step.IsEnabled && pause.IsEnabled);

        var subject = hierarchy.Items.OfType<HierarchyRow>().First(row => row.ComponentTypes.Count > 0).Node;
        hierarchy.SelectedItem = hierarchy.Items.OfType<HierarchyRow>().Single(row => row.Node == subject);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == subject, "Inspector for the selected node");
        var position = Visible<TextBox>("Position, X Y Z");
        string original = position.Text!;
        position.Focus();
        await Task.Delay(150);
        Console.WriteLine("Editing the populated Position vector.");
        position.Text = "0.125 1.25 2.5";
        await Task.Delay(150);
        Console.WriteLine("Resizing to the minimum with a focused Position draft.");
        window.Width = 960;
        window.Height = 600;
        await NameUiWait(() => window.ClientSize.Width < 1000 && window.ClientSize.Height < 650, "minimum compact window arranged");
        Verify("compact reflow retains the same selected node, field and uncommitted vector",
            selection.Node == subject && position.IsFocused && position.Text == "0.125 1.25 2.5");
        var transport = pause.GetVisualAncestors().OfType<Border>().First();
        var midpoint = transport.TranslatePoint(new Point(transport.Bounds.Width / 2, 0), window);
        Verify("transport stays horizontally centered", midpoint is { } center && Math.Abs(center.X - window.ClientSize.Width / 2) < 1.5);
        foreach (Control control in new Control[] { Field<Button>("_save"), Field<Button>("_undo"), Field<Button>("_redo"), play, pause, step,
            Field<ComboBox>("_gizmoMode"), Field<ComboBox>("_gizmoSpace"), Field<CheckBox>("_gizmoSnap"),
            Field<Button>("_focusSelection"), Field<Button>("_resetCamera") })
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
            Verify("compact direct control stays arranged", control.IsEffectivelyVisible && point is { } p &&
                p.X > 0 && p.X < window.ClientSize.Width && p.Y > 0 && p.Y < 160, AutomationProperties.GetName(control) ?? control.ToString()!);
        }
        var more = Visible<Button>("More");
        var flyout = (Flyout)more.Flyout!;
        var actions = ((Panel)flyout.Content!).Children;
        foreach (string name in new[] { "_viewDirection", "_navigationSpeed", "_viewportGuides", "_bistroViews",
            "_viewBookmarks", "_alignSurfaces", "_locateSurfaceMaterial", "_locateGlass" })
            Verify("overflow owns the existing guarded command", actions.Contains(Field<Control>(name)), name);
        more.Focus();
        flyout.ShowAt(more);
        await NameUiWait(() => flyout.IsOpen, "compacted viewport overflow opens");
        flyout.Hide();
        await NameUiWait(() => more.IsKeyboardFocusWithin, "overflow dismissal returns focus");
        Verify("overflow did not submit the Inspector vector", selection.Node == subject && position.Text == "0.125 1.25 2.5");
        position.Focus();
        NameUiKey(position, Key.Escape);
        await NameUiWait(() => position.Text == original, "Escape restores the original complete vector");

        var search = Field<TextBox>("_hierarchySearch");
        var rows = hierarchy.ItemCount;
        search.Text = "0154-no-matching-node";
        await NameUiWait(() => hierarchy.ItemCount == 0, "Hierarchy search hides nonmatching rows");
        Verify("filtering retains the selected identity but hides its row", selection.Node == subject);
        search.Text = "";
        await NameUiWait(() => hierarchy.ItemCount == rows && hierarchy.SelectedItems!.Count == 1, "clearing the filter restores the selected row");
        window.Width = 1400;
        window.Height = 860;
        await Task.Delay(250);
        await NameUiWait(() => window.ClientSize.Width > 1300, "standard layout is restored");
        Verify("standard view and surface commands return", Visible<Button>("Viewport View") is { } && Visible<Button>("Viewport Surface") is { });

        // Independently query the Runtime for a geometry hit using physical child pixels,
        // then use actual Windows pointer input at exactly that screen coordinate.
        var viewport = host.Window!;
        var projection = typeof(MainWindow).GetMethod("ViewportProjection", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task<(PixelPoint Pixel, EntityGuid Surface)> VerifyPick(string profile)
        {
            hierarchy.SelectedItems!.Clear();
            await NameUiWait(() => selection.Node is null && Field<GizmoSnapshot>("_gizmoShown")?.Node is null,
                "selection and the previous Gizmo snapshot settle before checking a geometry pick");
            var revision = await Task.Run(() => peer.Control.Status().SceneGeneration);
            CameraMatrices? camera = null;
            await NameUiWait(() => viewport.RuntimeChildHasExtent(viewport.Width, viewport.Height) &&
                (camera = (CameraMatrices?)projection.Invoke(window, [viewport])) is not null,
                "the settled native child has the current picking projection");
            var rect = new Atlantis.Editor.Model.PixelRect(0, 0, viewport.Width, viewport.Height);
            EntityGuid? expected = null;
            PixelPoint click = default;
            foreach (int y in new[] { viewport.Height / 2, viewport.Height * 3 / 5, viewport.Height * 7 / 10 })
            {
                foreach (int x in new[] { viewport.Width / 2, viewport.Width / 3, viewport.Width * 2 / 3 })
                {
                    if (Picking.PickMarker(Field<IReadOnlyList<Marker>>("_markers"), camera!, rect, x, y) is not null) continue;
                    var ray = CameraConvention.RayThroughNdc(camera!, (float)x / viewport.Width * 2 - 1,
                        (float)y / viewport.Height * 2 - 1);
                    var hit = await Task.Run(() => peer.Control.Raycast(new Ray(ray.Origin, ray.Direction)).Hit);
                    if (hit is null) continue;
                    expected = hit.Entity;
                    var (left, top, _, _) = viewport.ScreenRect();
                    click = new(left + x, top + y);
                    break;
                }
                if (expected is not null) break;
            }
            Verify("a distinct geometry hit exists for " + profile, expected is not null);
            window.Activate();
            await NameUiWait(() => GetForegroundWindow() == hwnd, "Editor is foreground for the pointer check");
            if (!SetCursorPos(click.X, click.Y)) throw new InvalidOperationException("Native pointer unavailable.");
            nint Hit() => WindowFromPoint(new(click.X, click.Y));
            await NameUiWait(() => Hit() == viewport.RuntimeChild || Hit() == viewport.Handle,
                "the target pixel is owned by the viewport and clear for native input");
            ViewportPointerEvent? release = null;
            void CaptureRelease(ViewportPointerEvent e)
            {
                if (e.Kind == ViewportPointer.LeftUp) release = e;
            }
            viewport.Pointer += CaptureRelease;
            try
            {
                await Task.Delay(60);
                mouse_event(2, 0, 0, 0, 0);
                await Task.Delay(60);
                mouse_event(4, 0, 0, 0, 0);
                await NameUiWait(() => release is not null, "the child forwarded the native pick release");
                await NameUiWait(() => selection.Node == expected,
                    $"native release {release} selects independently queried geometry {expected}");
            }
            finally { viewport.Pointer -= CaptureRelease; }
            var generation = await Task.Run(() => peer.Control.Status().SceneGeneration);
            Verify("real viewport click remains aligned in " + profile,
                selection.Node == expected && generation == revision, $"{dpi} DPI, {click}, {expected}");

            await NameUiWait(() => Field<GizmoSnapshot>("_gizmoShown") is { World: not null } gizmo &&
                gizmo.Node == expected, "the selected geometry's Move handles are ready");
            var world = Field<GizmoSnapshot>("_gizmoShown").World!;
            var axes = GizmoLayout.Directions(world, GizmoMode.Translate, GizmoSpace.World);
            var handles = Gizmo.Handles(camera!, rect, new Vector3(world[12], world[13], world[14]), axes)!;
            var onHandle = handles.Where(item => item.HasValue).Select(item => item!.Value.End)
                .First(point => point.X >= 0 && point.X < viewport.Width && point.Y >= 0 && point.Y < viewport.Height);
            var (originX, originY, _, _) = viewport.ScreenRect();
            if (!SetCursorPos(originX + (int)MathF.Round(onHandle.X), originY + (int)MathF.Round(onHandle.Y)))
                throw new InvalidOperationException("Native Gizmo pointer unavailable.");
            await Task.Delay(60);
            mouse_event(2, 0, 0, 0, 0);
            var grab = typeof(MainWindow).GetField("_gizmoGrab", BindingFlags.NonPublic | BindingFlags.Instance)!;
            try
            {
                await NameUiWait(() => grab.GetValue(window) is GizmoGrab, "press hits the expected visible Move Gizmo");
                Verify("native Move handle aligns in " + profile, selection.Node == expected);
            }
            finally { mouse_event(4, 0, 0, 0, 0); }
            await NameUiWait(() => grab.GetValue(window) is null, "Gizmo release observed");
            return (click, expected!.Value);
        }
        await VerifyPick("standard layout");
        window.Width = 1060;
        window.Height = 700;
        await NameUiWait(() => window.ClientSize.Width is > 1000 and < 1100, "compact comparison window arranged");
        var (dropPixel, dropSurface) = await VerifyPick("compact layout");

        var tabs = Field<TabControl>("_assetTabs");
        tabs.SelectedIndex = 1;
        var browser = Field<AssetBrowser>("_assetBrowser");
        await NameUiWait(() => browser.State == "Ready", "Assets is available in the compact layout");
        var mesh = browser.Items.First(asset => asset.Type == AssetType.Mesh);
        Field<TextBox>("_assetSearch").Text = mesh.Guid.ToString();
        var list = Field<ListBox>("_assetsList");
        ListBoxItem? meshRow = null;
        await NameUiWait(() => (meshRow = list.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(item =>
            item.IsEffectivelyVisible && item.DataContext is AssetSummary asset && asset.Guid == mesh.Guid)) is not null,
            "mesh row is visible for the native drag");
        var target = viewport.ScreenRect();
        var visibleMeshRow = meshRow ?? throw new InvalidOperationException("The mesh row was recycled.");
        var origin = visibleMeshRow.PointToScreen(new Point(visibleMeshRow.Bounds.Width / 2, visibleMeshRow.Bounds.Height / 2));
        var placement = typeof(MainWindow).GetField("_viewportPlacementHit", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var prior = await Task.Run(() => peer.Authoring.ApplyStatus().Value!.CurrentDocumentRevision);
        try
        {
            await Task.Run(() =>
            {
                if (GetForegroundWindow() != hwnd || !SetCursorPos(origin.X, origin.Y))
                    throw new InvalidOperationException("Native asset pointer unavailable.");
                Thread.Sleep(80);
                mouse_event(2, 0, 0, 0, 0);
                SetCursorPos(origin.X + 12, origin.Y);
                Thread.Sleep(145);
                for (int i = 1; i <= 16; ++i)
                {
                    SetCursorPos(origin.X + (dropPixel.X - origin.X) * i / 16,
                        origin.Y + (dropPixel.Y - origin.Y) * i / 16);
                    Thread.Sleep(43);
                }
            });
            await NameUiWait(() => placement.GetValue(window) is MeshPlacementHit hit && hit.Surface == dropSurface &&
                hit.Sample.X == dropPixel.X - target.Left && hit.Sample.Y == dropPixel.Y - target.Top,
                "native drag advertises the same geometry hit and physical child pixel", 35);
            Verify("native asset placement preview aligns after reflow", placement.GetValue(window) is MeshPlacementHit,
                $"{dpi} DPI, {dropPixel}, {dropSurface}");
        }
        finally
        {
            SetCursorPos(origin.X, origin.Y);
            await Task.Delay(150);
            mouse_event(4, 0, 0, 0, 0);
        }
        await NameUiWait(() => placement.GetValue(window) is null, "leaving the viewport clears the drop preview");
        Verify("cancelling native drag preserves the document revision",
            await Task.Run(() => peer.Authoring.ApplyStatus().Value!.CurrentDocumentRevision) == prior);
        tabs.SelectedIndex = 0;

        if (Environment.GetEnvironmentVariable("ATLANTIS_0154_DISPOSABLE_CATALOG") is { } catalog)
            await VerifyVisualApply(window, peer, runtime, catalog, checks);
    }

    private static async Task VerifyVisualApply(MainWindow window, RemoteSession peer, RuntimeProcess runtime, string catalog,
        List<NameUiCheck> checks)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        void Verify(string name, bool result)
        {
            if (!result) throw new InvalidOperationException(name);
            checks.Add(new(name, true));
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(runtime.Launch.RuntimePath)!, "..", "..", ".."));
        Verify("the failure fixture uses the explicitly named disposable catalog",
            StringComparer.OrdinalIgnoreCase.Equals(Path.Combine(root, "asset_catalog.txt"), Path.GetFullPath(catalog)));
        var document = new RemoteAuthoringDocument(peer.Authoring, peer);
        var (node, address, original, candidate) = await Task.Run(() =>
        {
            var scene = document.Info()!;
            TypeId renderable = SceneSchema.TypeOf(document.Schema, "Renderable")!.Value;
            var target = peer.Authoring.ListNodes().Value.First(row => peer.Authoring.ListComponents(row.Node).Value.Contains(renderable)).Node;
            var field = SceneSchema.AddressOf(document.Schema, target, "Renderable", "materialAsset")!.Value;
            var value = document.GetProperty(field)!.Value;
            var dependencies = peer.Assets.GetAsset(scene.Scene).Value.Dependencies;
            var material = peer.Assets.ListAssets().Value.First(asset => asset.Type == AssetType.Material &&
                asset.Source.StartsWith("assets:", StringComparison.Ordinal) && !dependencies.Contains(asset.Guid) &&
                (value.IsAbsent || asset.Guid != value.AsAsset()));
            return (target, field, value, material);
        });
        string artifact = File.ReadLines(catalog).Single(line => line.StartsWith("record: guid=" + candidate.Guid + " ", StringComparison.Ordinal))
            .Split(' ').Single(part => part.StartsWith("artifact=", StringComparison.Ordinal))[9..];
        string disposable = Path.GetFullPath(Path.Combine(root, artifact));
        Verify("the chosen artifact is within the disposable build",
            disposable.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        byte[] originalBytes = File.ReadAllBytes(disposable);
        var hierarchy = Field<ListBox>("_entities");
        hierarchy.SelectedItem = hierarchy.Items.OfType<HierarchyRow>().Single(row => row.Node == node);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == node, "material field is current");
        var taskIssues = Field<TaskIssues>("_taskIssues");
        var reason = Field<TextBlock>("_applySummary");
        var retry = Field<Button>("_retryApply");
        var undo = Field<Button>("_undo");
        var originalGeneration = await Task.Run(() => peer.Control.Status().SceneGeneration);
        try
        {
            File.WriteAllBytes(disposable, []);
            var input = RevealGuidBox(InspectorRow(window, "Renderable.materialAsset"));
            input.Focus();
            input.Text = candidate.Guid.ToString();
            NameUiKey(input, Key.Enter);
            await NameUiWait(() => taskIssues.Rows.FirstOrDefault() is { Result: TaskResult.Failed, EditCommitted: true },
                "real Runtime reload rejected the invalid artifact", 60);
            await NameUiWait(() => retry.IsEnabled && Equals(retry.Content, "Retry Apply"), "adjacent Retry Apply is enabled");
            Verify("failed reload is shown with its reason and the existing retry in one status group",
                reason.Text?.Contains("ScenePreparationFailed", StringComparison.Ordinal) == true &&
                reason.GetVisualParent() == retry.GetVisualParent() && reason.IsEffectivelyVisible && retry.IsEffectivelyVisible);
            Verify("accepted edit stayed undoable while the previous projection remained active",
                await Task.Run(() => document.GetProperty(address)!.Value.AsAsset() == candidate.Guid &&
                    peer.Control.Status().SceneGeneration == originalGeneration) && undo.IsEnabled);

            if (Environment.GetEnvironmentVariable("ATLANTIS_0154_APPLY_EVIDENCE") is { } evidence)
            {
                window.Activate();
                File.WriteAllText(evidence + ".ready", Environment.ProcessId.ToString());
                await NameUiWait(() => File.Exists(evidence + ".done"), "native Apply failure capture", 100);
            }
            Click(undo);
            await NameUiWait(() => Task.Run(() => document.GetProperty(address)!.Value.Equals(original)), "one Undo restores the source binding");
            Verify("repairing the document does not retry the failed projection",
                await Task.Run(() => peer.Control.Status().SceneGeneration == originalGeneration));
            File.WriteAllBytes(disposable, originalBytes);
            Click(retry);
            await NameUiWait(async () => taskIssues.Rows.FirstOrDefault() is { Result: TaskResult.Succeeded } &&
                await Task.Run(() => peer.Control.Status().SceneGeneration > originalGeneration), "explicit Apply is settled", 60);
            Verify("successful explicit retry clears the failure treatment", Equals(retry.Content, "Apply") &&
                !Field<PathIcon>("_applyWarning").IsVisible);
        }
        finally
        {
            File.WriteAllBytes(disposable, originalBytes);
        }
    }
}
