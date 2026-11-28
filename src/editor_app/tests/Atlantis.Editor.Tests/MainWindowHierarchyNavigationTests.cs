using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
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
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static int RunHierarchyNavigationUi(string runtime, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new HierarchyNavigationApp(runtime, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class HierarchyNavigationApp(string runtime, string evidence, List<NameUiCheck> checks) : Application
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
                Title = "Atlantis Editor - Bistro Hierarchy verification",
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckHierarchyNavigation(window, evidence, checks); }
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

    private static async Task CheckHierarchyNavigation(MainWindow window, string evidence, List<NameUiCheck> checks)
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

        var subjects = new[]
        {
            (Number: "02", Guid: EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f"),
                Parent: "paris_bistroawning_2 / Paris_BistroAwning_02_Fabric_mesh"),
            (Number: "05", Guid: EntityGuid.Parse("3fe35ed5-6a33-8bdf-8475-c9c8339611d9"),
                Parent: "paris_bistroawning_5 / Paris_BistroAwning_05_Fabric_mesh"),
        };
        var hierarchy = Field<ListBox>("_entities");
        var search = Field<TextBox>("_hierarchySearch");
        var selection = Field<Selection>("_selection");
        var host = Field<ViewportHost>("_viewport");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            subjects.All(subject => hierarchy.Items.OfType<HierarchyRow>().Any(row => row.Node == subject.Guid)),
            "the Bistro tree and embedded viewport are ready", 150);
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        Verify("the actual Editor runs at Windows 100%", GetDpiForWindow(hwnd) == 96 && window.RenderScaling == 1);
        var viewport = host.Window!;
        var runtime = Field<RuntimeProcess>("_runtime");
        File.WriteAllText(Path.Combine(evidence, "runtime-log.txt"), runtime.LogPath);
        using var peer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var worker = Field<EditorWorker>("_worker");
        var focus = Field<Button>("_focusSelection");
        var history = (Field<Button>("_undo"), Field<Button>("_redo"));
        var status = Field<TextBlock>("_hierarchyFilterStatus");
        var navigation = Field<TextBlock>("_viewportNavFeedback");
        Task<(ulong? Revision, ulong Generation, EntityGuid? Camera, ApplyRecord? Request)> Observe() => Task.Run(() =>
        {
            var apply = peer.Authoring.ApplyStatus().Value!;
            return (apply.CurrentDocumentRevision, peer.Control.Status().SceneGeneration,
                peer.Authoring.ActiveCamera().Value, apply.Request);
        });

        static async Task Mouse(Control control)
        {
            PixelPoint center = control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
            if (!SetCursorPos(center.X, center.Y)) throw new InvalidOperationException("Native pointer unavailable.");
            await Task.Delay(65);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(65);
            mouse_event(4, 0, 0, 0, 0);
        }

        static async Task Enter()
        {
            keybd_event(0x0D, 0, 0, 0);
            await Task.Delay(65);
            keybd_event(0x0D, 0, 2, 0);
        }

        async Task Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0156_CAPTURE") != "1") return;
            string request = Path.Combine(evidence, name);
            File.WriteAllText(request + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(request + ".done"), "native screenshot " + name, 100);
        }

        HierarchyRow Row(EntityGuid guid) => hierarchy.Items.OfType<HierarchyRow>().Single(row => row.Node == guid);
        async Task<ListBoxItem> MakeVisible(HierarchyRow row)
        {
            await Task.Delay(350); // settle the filter change's queued anchor before scrolling
            hierarchy.ScrollIntoView(row);
            hierarchy.UpdateLayout();
            await NameUiWait(() => hierarchy.ContainerFromItem(row) is ListBoxItem item &&
                ReferenceEquals(item.DataContext, row) && item.TranslatePoint(default, hierarchy) is Point offset &&
                offset.Y >= 0 && offset.Y + item.Bounds.Height <= hierarchy.Bounds.Height,
                "the desired row is inside the visible Hierarchy");
            await Task.Delay(200);
            return (ListBoxItem)hierarchy.ContainerFromItem(row)!;
        }

        var before = await Observe();
        var beforeHistory = (history.Item1.IsEnabled, history.Item2.IsEnabled);
        foreach (var size in new[] { (Name: "standard", Width: 1400, Height: 860, W: 768, H: 432),
            (Name: "compact", Width: 1060, Height: 700, W: 544, H: 306) })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            window.Activate();
            await NameUiWait(() => window.ClientSize == new Size(size.Width, size.Height) && GetForegroundWindow() == hwnd,
                "the Editor has the requested native client size and foreground");
            foreach (var subject in subjects)
            {
                var view = BistroReferenceView.Street.Observation with { Extent = new((uint)size.W, (uint)size.H) };
                Verify(size.Name + " starts from the Street Corner pose", Call("StartFixedView", view, null, null) is true);
                await NameUiWait(() => typeof(MainWindow).GetField("_bistroReady", instance)!.GetValue(window) is true &&
                    viewport.Width == size.W && viewport.Height == size.H, "fixed Street Corner start settles");
                search.Text = "subset_0";
                HierarchyRow match = Row(subject.Guid);
                var container = await MakeVisible(match);
                var trigger = container.GetVisualDescendants().OfType<Button>().Single(button =>
                    AutomationProperties.GetName(button) == "Search result details and Reveal in tree");
                string suffix = subject.Number + "_Fabric_mesh";
                Verify(size.Name + " shows distinct parent context for " + subject.Number,
                    container.GetVisualDescendants().OfType<TextBlock>().Any(line =>
                        line.Text?.EndsWith(suffix, StringComparison.Ordinal) == true) &&
                    AutomationProperties.GetHelpText(trigger)?.Contains(subject.Parent, StringComparison.Ordinal) == true,
                    AutomationProperties.GetHelpText(trigger) ?? "");
                var previous = selection.Node;
                var popup = (Flyout)trigger.Flyout!;
                if (subject.Number == "02") await Mouse(trigger);
                else
                {
                    trigger.Focus();
                    await Enter();
                }
                await NameUiWait(() => popup.IsOpen, "row details are available through native input");
                Verify("opening result details leaves the current selection alone", selection.Node == previous);
                var panel = (Panel)popup.Content!;
                var detail = panel.Children.OfType<SelectableTextBlock>().Select(line => line.Text).ToArray();
                Verify("result details expose the exact path and GUID", detail.Length == 2 &&
                    detail[0]?.EndsWith(subject.Parent, StringComparison.Ordinal) == true && detail[1] == subject.Guid.ToString());
                var reveal = panel.Children.OfType<Button>().Single();
                if (subject.Number == "02") await Mouse(reveal);
                else
                {
                    await NameUiWait(() => reveal.IsFocused, "keyboard reaches Reveal in tree");
                    await Enter();
                }
                await NameUiWait(() => selection.Node == subject.Guid && search.Text == "" &&
                    hierarchy.SelectedItem is HierarchyRow current && current.Node == subject.Guid &&
                    hierarchy.ContainerFromItem(current) is ListBoxItem item && item.IsFocused &&
                    Field<InspectorSnapshot>("_inspectorShown")?.Subject == subject.Guid &&
                    Field<GizmoSnapshot>("_gizmoShown")?.Node == subject.Guid, "readied selection, row focus, Inspector and overlay");
                Verify("reveal uses the expected ordinary tree row and complete Inspector parent path",
                    Field<SelectableTextBlock>("_inspectorParentPath").Text?.EndsWith(subject.Parent, StringComparison.Ordinal) == true &&
                    Field<TextBlock>("_inspectorParentSummary").Text?.EndsWith(suffix, StringComparison.Ordinal) == true,
                    subject.Guid.ToString());
                Verify("reveal did not move the fixed viewport camera",
                    typeof(MainWindow).GetField("_bistroReady", instance)!.GetValue(window) is true);
                var nodeDetails = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<Expander>()
                    .Single(expander => Equals(expander.Header, "Node details"));
                nodeDetails.IsExpanded = true;
                await Mouse(focus);
                await NameUiWait(() => navigation.Text == "Selection framed", "explicit viewport focus settles");
                Verify("the same GUID remains selected and outlined after the focus", selection.Node == subject.Guid &&
                    Field<GizmoSnapshot>("_gizmoShown")?.Node == subject.Guid);
                Verify("scene camera, authoring revision, history and apply receipt are unchanged",
                    await Observe() == before && (history.Item1.IsEnabled, history.Item2.IsEnabled) == beforeHistory);
                await Capture(size.Name + "-" + subject.Number);
            }
        }

        search.Text = "subset_0";
        var staleRow = Row(subjects[0].Guid);
        var index = Field<Dictionary<EntityGuid, HierarchyRow>>("_hierarchyPathRows");
        var stale = HierarchyLocation.Capture(staleRow, index)!;
        EntityGuid parent = staleRow.Parent!.Value;
        string oldName = index[parent].Name;
        var unchanged = selection.Node;
        long camera = (long)typeof(MainWindow).GetField("_viewportCameraIntent", instance)!.GetValue(window)!;
        var enqueue = typeof(EditorWorker).GetMethod("Enqueue", instance)!;
        void WorkerBarrier()
        {
            using var done = new ManualResetEventSlim();
            enqueue.Invoke(worker, [(Action<RemoteSession>)(_ => done.Set())]);
            if (!done.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Hierarchy worker did not reach the verification barrier.");
        }

        // Keep the UI callback queued while the Worker verifies the row, then observes a different path.
        Call("RevealHierarchyResult", stale);
        WorkerBarrier();
        peer.Authoring.Submit(new SetNodeName(parent, "Outside edit to awning parent"));
        Verify("the external ancestor rename was accepted", peer.Authoring.DrainFailures().Count == 0);
        worker.VerifyHierarchyLocation(stale, Field<HierarchyFilter>("_hierarchyFilter"), selection.Generation, _ => { });
        WorkerBarrier();
        await NameUiWait(() => status.Text?.Contains("Search result changed", StringComparison.Ordinal) == true,
            "the pending old result asks the user to refresh");
        Verify("stale result preserved selection, search and camera", selection.Node == unchanged &&
            search.Text == "subset_0" && camera == (long)typeof(MainWindow).GetField("_viewportCameraIntent", instance)!.GetValue(window)!);
        var confirmedCamera = typeof(EditorWorker).GetField("_confirmedEditorCamera", instance)!;
        var pose = ((EditorCamera)confirmedCamera.GetValue(worker)!).Pose();
        focus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => navigation.Text?.Contains("current Runtime projection", StringComparison.Ordinal) == true,
            "explicit framing refuses a document revision missing from the active projection");
        Verify("unverified framing kept the current selection and confirmed editor camera",
            selection.Node == unchanged && ((EditorCamera)confirmedCamera.GetValue(worker)!).Pose().WorldMatrix.SequenceEqual(pose.WorldMatrix));

        peer.Authoring.Submit(new SetNodeName(parent, oldName));
        Verify("the temporary fixture name is restored", peer.Authoring.DrainFailures().Count == 0);
        await NameUiWait(() => Field<Dictionary<EntityGuid, HierarchyRow>>("_hierarchyPathRows")[parent].Name == oldName,
            "the current hierarchy has the restored parent");
        index = Field<Dictionary<EntityGuid, HierarchyRow>>("_hierarchyPathRows");
        var currentLocation = HierarchyLocation.Capture(Row(subjects[0].Guid), index)!;
        var position = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Position, X Y Z");
        position.Focus();
        string previousPosition = position.Text ?? "";
        position.Text = "0.25 0 0";
        var draftBefore = await Observe();
        Call("RevealHierarchyResult", currentLocation);
        Verify("a pending Position draft blocks reveal without writing or changing the selection", selection.Node == unchanged &&
            position.Text == "0.25 0 0" && status.Text?.Contains("current draft", StringComparison.Ordinal) == true &&
            await Observe() == draftBefore);
        position.Text = previousPosition;
    }
}
