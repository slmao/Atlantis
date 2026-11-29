using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static int RunSelectionHistoryUi(string runtime, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new SelectionHistoryApp(runtime, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class SelectionHistoryApp(string runtime, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var window = new MainWindow(new EditorOptions(runtime, "bistro")
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            })
            {
                Title = "Atlantis Editor - Bistro selection history",
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckSelectionHistory(window, evidence, checks); }
                catch (Exception e)
                {
                    File.WriteAllText(Path.Combine(evidence, "failure.txt"), e.ToString());
                    exit = 1;
                }
                typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(window, true);
                window.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task CheckSelectionHistory(MainWindow window, string evidence, List<NameUiCheck> checks)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        object? Call(string method, params object?[] parameters) =>
            typeof(MainWindow).GetMethod(method, instance)!.Invoke(window, parameters);
        void Verify(string description, bool value, string detail = "")
        {
            checks.Add(new(description, value, detail));
            Console.WriteLine(description + " " + detail);
            if (!value) throw new InvalidOperationException(description + " " + detail);
        }

        var a = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        var b = EntityGuid.Parse("3fe35ed5-6a33-8bdf-8475-c9c8339611d9");
        var temporary = EntityGuid.Parse("ce7fd1e9-b9a5-4da9-b8c4-8ed9f0494ddd");
        var hierarchy = Field<ListBox>("_entities");
        var search = Field<TextBox>("_hierarchySearch");
        var selection = Field<Selection>("_selection");
        var history = Field<SelectionHistory>("_selectionHistory");
        var back = Field<Button>("_selectionBack");
        var forward = Field<Button>("_selectionForward");
        var feedback = Field<TextBlock>("_selectionHistoryStatus");
        var host = Field<ViewportHost>("_viewport");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            hierarchy.Items.OfType<HierarchyRow>().Any(row => row.Node == b),
            "the Bistro tree and embedded viewport are ready", 150);
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        Verify("the native Editor runs at Windows 100%", GetDpiForWindow(hwnd) == 96 && window.RenderScaling == 1);
        var viewport = host.Window!;
        var runtime = Field<RuntimeProcess>("_runtime");
        var worker = Field<EditorWorker>("_worker");
        var workerSelection = typeof(EditorWorker).GetField("_selected", instance)!;
        File.WriteAllText(Path.Combine(evidence, "runtime-log.txt"), runtime.LogPath);
        using var peer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var undo = Field<Button>("_undo");
        var redo = Field<Button>("_redo");
        Task<(ulong? Revision, ulong Generation, EntityGuid? Camera, ApplyRecord? Request)> Observe() => Task.Run(() =>
        {
            var apply = peer.Authoring.ApplyStatus().Value!;
            return (apply.CurrentDocumentRevision, peer.Control.Status().SceneGeneration,
                peer.Authoring.ActiveCamera().Value, apply.Request);
        });

        static async Task TapPixel(PixelPoint point)
        {
            if (!SetCursorPos(point.X, point.Y)) throw new InvalidOperationException("Native pointer unavailable.");
            await Task.Delay(65);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(65);
            mouse_event(4, 0, 0, 0, 0);
        }

        Task Mouse(Control control) =>
            TapPixel(control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2)));

        static async Task Enter()
        {
            keybd_event(0x0D, 0, 0, 0);
            await Task.Delay(65);
            keybd_event(0x0D, 0, 2, 0);
        }

        async Task Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0157_CAPTURE") != "1") return;
            string request = Path.Combine(evidence, name);
            File.WriteAllText(request + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(request + ".done"), "native screenshot " + name, 100);
        }

        async Task SelectRow(EntityGuid guid)
        {
            var row = hierarchy.Items.OfType<HierarchyRow>().Single(item => item.Node == guid);
            await Task.Delay(350);
            hierarchy.ScrollIntoView(row);
            hierarchy.UpdateLayout();
            await NameUiWait(() => hierarchy.ContainerFromItem(row) is ListBoxItem item &&
                ReferenceEquals(item.DataContext, row) && item.TranslatePoint(default, hierarchy) is Point offset &&
                offset.Y >= 0 && offset.Y + item.Bounds.Height <= hierarchy.Bounds.Height, "expected row is visible");
            await Task.Delay(200);
            await Mouse((ListBoxItem)hierarchy.ContainerFromItem(row)!);
            await NameUiWait(() => selection.Node == guid, "native Hierarchy row selects " + guid);
        }

        async Task CheckDestination(EntityGuid node, string name)
        {
            await NameUiWait(() => selection.Node == node &&
                hierarchy.SelectedItem is HierarchyRow row && row.Node == node &&
                hierarchy.ContainerFromItem(row) is ListBoxItem item && item.TranslatePoint(default, hierarchy) is Point offset &&
                offset.Y >= 0 && offset.Y < hierarchy.Bounds.Height &&
                Field<InspectorSnapshot>("_inspectorShown")?.Subject == node &&
                workerSelection.GetValue(worker) is EntityGuid selected && selected == node,
                "selection, row, Inspector and Worker overlay subject agree for " + name);
            string parent = node == a ? "paris_bistroawning_2 / Paris_BistroAwning_02_Fabric_mesh"
                : "paris_bistroawning_5 / Paris_BistroAwning_05_Fabric_mesh";
            Verify("the selected row and highlighted target match the Inspector path and GUID for " + name,
                Field<SelectableTextBlock>("_inspectorParentPath").Text?.EndsWith(parent, StringComparison.Ordinal) == true,
                parent + " / " + node);
            Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<Expander>()
                .Single(expander => Equals(expander.Header, "Node details")).IsExpanded = true;
        }

        async Task ClickAwning()
        {
            var projection = (CameraMatrices)Call("ViewportProjection", viewport)!;
            var rect = new Atlantis.Editor.Model.PixelRect(0, 0, viewport.Width, viewport.Height);
            var markers = Field<IReadOnlyList<Marker>>("_markers");
            PixelPoint? found = null;
            foreach (int yy in new[] { 22, 30, 38, 16, 45, 10 })
            {
                foreach (int xx in new[] { 12, 20, 29, 38, 43, 7, 48 })
                {
                    int x = viewport.Width * xx / 100;
                    int y = viewport.Height * yy / 100;
                    if (Picking.PickMarker(markers, projection, rect, x, y) is not null) continue;
                    var ray = CameraConvention.RayThroughNdc(projection, (float)x / viewport.Width * 2 - 1,
                        (float)y / viewport.Height * 2 - 1);
                    var hit = await Task.Run(() => peer.Control.Raycast(new Ray(ray.Origin, ray.Direction)).Hit);
                    if (hit?.Entity != a) continue;
                    found = new(x, y);
                    break;
                }
                if (found is not null) break;
            }
            Verify("an independent raycast identifies awning 02 at a physical pixel", found is not null, found.ToString() ?? "");
            var (left, top, _, _) = viewport.ScreenRect();
            var p = found!.Value;
            var screen = new PixelPoint(left + p.X, top + p.Y);
            await NameUiWait(() => WindowFromPoint(new(screen.X, screen.Y)) == viewport.RuntimeChild ||
                WindowFromPoint(new(screen.X, screen.Y)) == viewport.Handle, "native surface owns the pick pixel");
            await TapPixel(screen);
            await NameUiWait(() => selection.Node == a && back.IsEnabled, "native viewport click selects awning 02 and records it");
            Verify("native viewport pick settles the independently queried GUID", selection.Node == a, a.ToString());
        }
        foreach (var size in new[] { (Name: "standard", Width: 1400, Height: 860, W: 768, H: 432),
            (Name: "compact", Width: 1060, Height: 700, W: 544, H: 306) })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            window.Activate();
            await NameUiWait(() => window.ClientSize == new Size(size.Width, size.Height) && GetForegroundWindow() == hwnd,
                "Editor has requested client size and foreground");
            var view = BistroReferenceView.Terrace.Observation with
            {
                Lens = BistroReferenceView.Terrace.Observation.Lens with { FovYRadians = 1.3962634f },
                Extent = new((uint)size.W, (uint)size.H),
            };
            Verify(size.Name + " starts from the wide Terrace observation", Call("StartFixedView", view, null, null) is true);
            await NameUiWait(() => typeof(MainWindow).GetField("_bistroReady", instance)!.GetValue(window) is true &&
                viewport.Width == size.W && viewport.Height == size.H && Call("ViewportProjection", viewport) is CameraMatrices,
                "fixed Terrace start settles");
            var before = await Observe();
            var editHistory = (undo.IsEnabled, redo.IsEnabled);
            var camera = (CameraMatrices)Call("ViewportProjection", viewport)!;
            var eye = (EditorCamera)typeof(EditorWorker).GetField("_confirmedEditorCamera", instance)!.GetValue(worker)!;
            var startingPose = eye.Pose();
            var initialIntent = typeof(MainWindow).GetField("_viewportCameraIntent", instance)!.GetValue(window);
            search.Text = "subset_0";
            await SelectRow(b);
            Verify("the first explicit history visit has no Back or Forward destination", !back.IsEnabled && !forward.IsEnabled);
            await ClickAwning();

            async Task Navigate(Button control, EntityGuid subject, string direction)
            {
                if (size.Name == "standard") await Mouse(control);
                else
                {
                    await Mouse(search); // transfer native input from the child HWND to the Editor
                    Verify("keyboard reaches " + direction, control.Focus());
                    await Enter();
                }
                await CheckDestination(subject, size.Name + " " + direction);
                var actual = (CameraMatrices)Call("ViewportProjection", viewport)!;
                var currentPose = ((EditorCamera)typeof(EditorWorker).GetField("_confirmedEditorCamera", instance)!
                    .GetValue(worker)!).Pose();
                Verify("the round trip keeps camera pose, lens, projection, filter and drawable",
                    camera.View.SequenceEqual(actual.View) && camera.Projection.SequenceEqual(actual.Projection) &&
                    currentPose.WorldMatrix.SequenceEqual(startingPose.WorldMatrix) && currentPose.Lens == startingPose.Lens &&
                    viewport.Width == size.W && viewport.Height == size.H && search.Text == "subset_0" &&
                    Equals(initialIntent, typeof(MainWindow).GetField("_viewportCameraIntent", instance)!.GetValue(window)));
                Verify("scene camera, authoring revision, edit history and Apply receipt are unchanged",
                    await Observe() == before && (undo.IsEnabled, redo.IsEnabled) == editHistory);
                await Capture(size.Name + "-" + direction);
            }

            await Navigate(back, b, "back");
            await Navigate(forward, a, "forward");
            if (size.Name == "standard")
            {
                Verify("reset between profiles via the shared confirmed reopen", await Task.Run(() => peer.Authoring.Open()) is null);
                await NameUiWait(() => !back.IsEnabled && !forward.IsEnabled && selection.Node is null &&
                    hierarchy.Items.OfType<HierarchyRow>().Any(row => row.Node == a), "reopen clears old visits");
            }
        }

        var enqueue = typeof(EditorWorker).GetMethod("Enqueue", instance)!;
        void WorkerBarrier()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            enqueue.Invoke(worker, [(Action<RemoteSession>)(_ => done.TrySetResult())]);
            if (!done.Task.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Worker did not settle the queued test observation.");
        }
        bool Pending() => (bool)typeof(MainWindow).GetField("_selectionHistoryPending", instance)!.GetValue(window)!;
        var pickField = typeof(MainWindow).GetField("_pickRequest", instance)!;
        long priorRevision = history.Revision;
        var oldPick = (ulong)pickField.GetValue(window)!;
        Call("NavigateSelectionHistory", false);
        WorkerBarrier();
        Call("OnPicked", new PickResult(new RaycastResult(new RayHit(b, 1f), null), default, 0) { Request = oldPick });
        Verify("history admission retired an older viewport pick reply", selection.Node == a && history.Revision == priorRevision);
        Call("ApplySelection", a, true, true);
        await NameUiWait(() => !Pending(), "newer explicit selection retires pending Back");
        Verify("a newer selection keeps the original cursor and destination", selection.Node == a && history.Revision == priorRevision);

        WorkerBarrier();
        await Task.Delay(200); // consume the prior selection's Inspector refresh before creating the draft
        var draftBox = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Position, X Y Z");
        string baseline = draftBox.Text ?? "";
        draftBox.Focus();
        draftBox.Text = "0.25 0 0";
        long draftRevision = history.Revision;
        var beforeDraft = await Observe();
        await Mouse(back);
        await NameUiWait(() => feedback.Text?.Contains("current draft", StringComparison.Ordinal) == true,
            "pointer navigation refuses the unsubmitted Position draft");
        Verify("draft, cursor, selection and document survive pointer refusal", draftBox.Text == "0.25 0 0" &&
            TopLevel.GetTopLevel(draftBox) == window && history.Revision == draftRevision &&
            selection.Node == a && await Observe() == beforeDraft);
        Call("OnInspectorChanged", Field<InspectorSnapshot>("_inspectorShown"));
        Verify("a repeat Inspector snapshot leaves the protected field attached and editable",
            TopLevel.GetTopLevel(draftBox) == window && draftBox.Text == "0.25 0 0");
        Verify("Position can regain focus for keyboard draft protection", draftBox.Focus());
        Verify("keyboard focus reaches Back without settling the input", back.Focus());
        await Enter();
        await NameUiWait(() => feedback.Text?.Contains("current draft", StringComparison.Ordinal) == true,
            "keyboard navigation refuses the same draft");
        Verify("keyboard navigation also preserves draft, cursor and selection", draftBox.Text == "0.25 0 0" &&
            history.Revision == draftRevision && selection.Node == a);
        draftBox.Text = baseline;
        back.Focus();
        Call("NavigateSelectionHistory", false);
        WorkerBarrier();
        draftBox.Focus();
        draftBox.Text = "0.5 0 0";
        await NameUiWait(() => !Pending(), "a new draft appears before consuming confirmation");
        Verify("a draft begun during validation blocks the accepted target", selection.Node == a &&
            draftBox.Text == "0.5 0 0" && history.Revision == draftRevision);
        draftBox.Text = baseline;

        search.Text = "Awnings_Building_01";
        await Mouse(back);
        await CheckDestination(b, "a hidden Back destination");
        Verify("history clears the filter only to reveal the hidden destination", search.Text == "" && forward.IsEnabled);

        var commandCount = await Task.Run(() => (ulong)peer.Authoring.ListNodes().Value.Count);
        Task Change(params Atlantis.Gameplay.Authoring.Command[] commands) => Task.Run(() =>
        {
            peer.Authoring.SubmitTransaction(commands);
            var failures = peer.Authoring.DrainFailures();
            if (failures.Count != 0)
                throw new InvalidOperationException("Fixture mutation was refused: " + string.Join(", ", failures));
        });
        await Change(new CreateNode(temporary, commandCount, Array.Empty<TypeId>()),
            new SetNodeName(temporary, "Selection history temporary node"));
        await NameUiWait(() => hierarchy.Items.OfType<HierarchyRow>().Any(row => row.Node == temporary), "temporary node published");
        await SelectRow(temporary);
        Verify("a different explicit choice after Back drops Forward", !forward.IsEnabled && back.IsEnabled);
        search.Text = "subset_0";
        await SelectRow(a);
        search.Text = "";
        await Task.Delay(300);
        long beforeRename = history.Revision;
        Call("NavigateSelectionHistory", false);
        WorkerBarrier();
        Change(new SetParent(temporary, b), new SetNodeName(temporary, "Renamed history fixture"))
            .GetAwaiter().GetResult();
        worker.ResolveSelectionHistory([], worker.MeshDocumentLifetime, selection.Generation, (_, _, _) => { });
        WorkerBarrier();
        await NameUiWait(() => feedback.Text?.Contains("could not be verified", StringComparison.Ordinal) == true,
            "new Worker observation cancels the older queued reply");
        Verify("a late observation preserves current selection and cursor for retry",
            selection.Node == a && history.Revision == beforeRename);
        await NameUiWait(() => hierarchy.Items.OfType<HierarchyRow>().Any(row =>
            row.Node == temporary && row.Parent == b && row.Name == "Renamed history fixture"), "new history fixture path is observed");
        await Mouse(back);
        await NameUiWait(() => selection.Node == temporary && Field<InspectorSnapshot>("_inspectorShown")?.Subject == temporary,
            "the live history target follows rename and reparent");
        Verify("a live node follows its new parent path in the Inspector",
            Field<SelectableTextBlock>("_inspectorParentPath").Text?.EndsWith("Paris_BistroAwning_05_Fabric_mesh / subset_0",
                StringComparison.Ordinal) == true);
        await Mouse(forward);
        await CheckDestination(a, "Forward after live path change");
        await Change(new DestroyNode(temporary));
        await NameUiWait(() => hierarchy.Items.OfType<HierarchyRow>().All(row => row.Node != temporary), "Worker publishes deletion");
        await Mouse(back);
        await CheckDestination(b, "Back across the removed entry");
        Verify("Back skips the deleted node and preserves Forward", feedback.Text == "Skipped unavailable selections." && forward.IsEnabled);
        await Mouse(forward);
        await CheckDestination(a, "Forward across the removed entry");
        Verify("Forward skips the same deleted node", feedback.Text == "Skipped unavailable selections.");

        Change(new CreateNode(temporary, commandCount, Array.Empty<TypeId>()),
            new SetNodeName(temporary, "Replacement history fixture")).GetAwaiter().GetResult();
        Call("NavigateSelectionHistory", false);
        await CheckDestination(b, "Back across reused GUID");
        Verify("a replacement using the retired GUID never inherits the entry",
            feedback.Text == "Skipped unavailable selections." && selection.Node != temporary);

        Call("NavigateSelectionHistory", true);
        WorkerBarrier();
        Verify("the shared client confirms reopening the same source", peer.Authoring.Open() is null);
        worker.ResolveSelectionHistory([], worker.MeshDocumentLifetime, selection.Generation, (_, _, _) => { });
        WorkerBarrier();
        await NameUiWait(() => !back.IsEnabled && !forward.IsEnabled && selection.Node is null &&
            !history.Candidates(false, null).Any(), "confirmed document reopen removes every visit");
        Verify("recovery keeps both acceptance nodes in the original scene",
            (await Task.Run(() => peer.Authoring.ListNodes().Value)).Count(row => row.Node == a || row.Node == b) == 2);
    }
}
