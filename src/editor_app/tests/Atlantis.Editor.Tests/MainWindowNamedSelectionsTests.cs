using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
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
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void NamedSelectionStoreChecks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "atl-named-selection-" + Guid.NewGuid().ToString("N"));
        var store = new NamedSelectionStore("one", root);
        var other = new NamedSelectionStore("another", root);
        var path = Path.Combine(root, "Atlantis", "NamedSelections", "v1", "one.json");
        var nodes = new[] { new EntityGuid(Guid.Parse("14443ce0-a835-4f19-b5cb-2d86a28fda12")),
                            new EntityGuid(Guid.Parse("dd9d405e-dc20-4f33-870a-45990dfc71e1")) };
        var entry = new NamedSelection(Guid.NewGuid(), "Terrasse", new string('a', 64), nodes);
        var document = new FakeDocument();
        var tree = new DocumentTree();
        tree.Apply(new NodeCreated(nodes[0], 0), document);
        tree.Apply(new NodeCreated(nodes[1], 1), document);
        var binding = new NamedSelectionBinding(1, entry.Fingerprint,
            nodes.ToDictionary(node => node, node => tree.IncarnationOf(node)!));
        Check(nodes.All(node => binding.Matches(tree, node)), "named binding matches original live rows");
        tree.Apply(new NodeDestroyed(nodes[1]), document);
        Check(!binding.Matches(tree, nodes[1]), "named binding refuses removed rows");
        tree.Apply(new NodeCreated(nodes[1], 1), document);
        Check(binding.Matches(tree, nodes[0]) && !binding.Matches(tree, nodes[1]),
            "named binding refuses a new row with the same GUID");
        bool Refuses(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }

        try
        {
            Directory.CreateDirectory(root);
            var originalSource = Path.Combine(root, "scene.scene.txt");
            var saveAsSource = Path.Combine(root, "save-as.scene.txt");
            var checkoutSource = Path.Combine(root, "other-checkout", "scene.scene.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(checkoutSource)!);
            foreach (var source in new[] { originalSource, saveAsSource, checkoutSource })
                File.WriteAllText(source, "raw source bytes");
            var scene = new DocumentState(new(new EntityGuid(Guid.NewGuid()), 1), new AssetGuid(Guid.NewGuid()),
                originalSource, Provenance.HandAuthored, 1, false);
            string originalScope = RenderLookStore.ScopeFor(scene, sample: true, out string? proof);
            Check(proof == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(originalSource))) &&
                originalScope == RenderLookStore.ScopeFor(scene with { Source = Path.Combine(root, ".", "scene.scene.txt") }) &&
                originalScope != RenderLookStore.ScopeFor(scene with { Source = saveAsSource }) &&
                originalScope != RenderLookStore.ScopeFor(scene with { Source = checkoutSource }),
                "named selection source identity hashes exact bytes and separates Save As and checkout paths");
            Check(store.Read().Entries.Count == 0, "named selection absent library");
            string saved = store.Write("", null, entry).Revision;
            var original = File.ReadAllBytes(path);
            Check(other.Read().Entries.Count == 0 && store.Read().Entries.Single().Nodes.SequenceEqual(nodes),
                "named selection scope and canonical round trip");
            Check(Refuses(() => store.Write(saved, null, entry with { Id = Guid.NewGuid(), Name = "TERRASSE" })) &&
                original.SequenceEqual(File.ReadAllBytes(path)), "named selection duplicate preserves exact bytes");
            Check(Refuses(() => store.Write("", null, entry with { Id = Guid.NewGuid(), Name = "Stale" })) &&
                original.SequenceEqual(File.ReadAllBytes(path)), "named selection stale writer preserves exact bytes");
            using (File.Open(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(Refuses(() => store.Write(saved, entry.Id, null)) &&
                    original.SequenceEqual(File.ReadAllBytes(path)), "named selection competing writer changes nothing");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(Refuses(() => store.Write(saved, entry.Id, null)) &&
                    original.SequenceEqual(File.ReadAllBytes(path)), "named selection blocked replacement preserves old bytes");
            string renamed = store.Write(saved, entry.Id, entry with { Name = "TERRASSE" }).Revision;
            Check(store.Read().Entries.Single() is { Name: "TERRASSE" } updated && updated.Id == entry.Id &&
                renamed != saved, "named selection case-only rename retains ID");
            Check(NamedSelectionStore.ValidateName("  caf\u00E9  ") == "caf\u00E9" &&
                Refuses(() => NamedSelectionStore.ValidateName(new string('\u00e9', 33))) &&
                Refuses(() => NamedSelectionStore.ValidateName("\ud800")),
                "named selection name validation uses strict UTF-8 bytes");
            string encoded = File.ReadAllText(path);
            foreach (var invalid in new[]
            {
                encoded.Replace("\"one\"", "\"another\""),
                encoded.Replace("\"version\":1", "\"version\":2"),
                encoded.Replace("\"TERRASSE\"", "\"\\ud800\""),
                encoded.Replace(nodes[1].ToString(), nodes[0].ToString()),
                new string('x', 65 * 1024),
            })
            {
                File.WriteAllText(path, invalid);
                Check(Refuses(() => store.Read()) && Refuses(() => store.Write(renamed, entry.Id, null)) &&
                    File.ReadAllText(path) == invalid, "invalid named selection library remains intact");
            }
            byte[] malformedUtf8 = [0x7b, 0xff, 0x7d];
            File.WriteAllBytes(path, malformedUtf8);
            Check(Refuses(() => store.Read()) && malformedUtf8.SequenceEqual(File.ReadAllBytes(path)),
                "malformed UTF-8 library remains intact");
            File.WriteAllText(path, encoded);
            store.Write(renamed, entry.Id, null);
            Check(store.Read().Entries.Count == 0, "confirmed selection deletion commits atomically");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static int RunNamedSelectionUi(string runtime, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new NamedSelectionApp(runtime, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class NamedSelectionApp(string runtime, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var window = new MainWindow(new EditorOptions(runtime, "saved_scene")
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            })
            {
                Title = "Atlantis Editor - Bistro named selections",
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try
                {
                    await CheckNamedSelections(window, evidence, checks,
                        Environment.GetEnvironmentVariable("ATLANTIS_0159_PROFILE") ?? "standard");
                }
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

    private static async Task CheckNamedSelections(MainWindow window, string evidence, List<NameUiCheck> checks,
        string profile)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, instance)!.GetValue(window)!;
        void Set<T>(string name, T value) => typeof(MainWindow).GetField(name, instance)!.SetValue(window, value);
        void Invoke(string method, params object?[] values) => typeof(MainWindow).GetMethod(method, instance)!.Invoke(window, values);
        void Verify(string label, bool condition, string detail = "")
        {
            checks.Add(new(label, condition, detail));
            Console.WriteLine(label + " " + detail);
            if (!condition) throw new InvalidOperationException(label + " " + detail);
        }

        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        var hierarchy = Field<ListBox>("_entities");
        var release = Field<TextBlock>("_viewportNavFeedback");
        var box = Field<Button>("_boxSelect");
        var size = profile == "compact" ? new Size(1060, 700) : new Size(1400, 860);
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 2000, "editable Bistro tree", 150);
        window.Width = size.Width;
        window.Height = size.Height;
        window.Activate();
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        for (int correction = 0; correction < 3; ++correction)
        {
            await Task.Delay(250);
            double dx = size.Width - window.ClientSize.Width, dy = size.Height - window.ClientSize.Height;
            if (Math.Abs(dx) < 0.1 && Math.Abs(dy) < 0.1) break;
            window.Width += dx;
            window.Height += dy;
        }
        File.WriteAllText(Path.Combine(evidence, "window.txt"), $"Client {window.ClientSize} hwnd {hwnd} foreground {GetForegroundWindow()}");
        await NameUiWait(() => window.ClientSize == size && GetForegroundWindow() == hwnd, "native profile and foreground");
        Verify("Windows profile at 100%", window.RenderScaling == 1 && GetDpiForWindow(hwnd) == 96, size.ToString());
        var child = host.Window!;
        var runtime = Field<RuntimeProcess>("_runtime");
        File.WriteAllText(Path.Combine(evidence, "runtime-log.txt"), runtime.LogPath);
        var reference = BistroReferenceView.Terrace.Observation with { Extent = new(512, 288) };
        host.SetPhysicalSize(reference.Size, window.RenderScaling);
        await NameUiWait(() => child.RuntimeChildHasExtent(512, 288) && child.Width == 512 && child.Height == 288,
            "same physical Terrace aspect");
        var worker = Field<EditorWorker>("_worker");
        var sessionInfo = SessionFile.Read(runtime.SessionPath);
        var applied = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            return peer.Authoring.ApplyTracked();
        });
        Verify("fixture apply accepted for visibility authoring", applied.IsOk);
        await NameUiWait(() => Field<ViewportVisibility?>("_viewportVisibility") is { Presented: true } sampled &&
            sampled.Stamp.SceneGeneration > 0 && worker.NavigationGeneration == sampled.Stamp.SceneGeneration,
            "fixture projection present");
        var hierarchyRows = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows");
        Set("_navigationPending", true);
        Set("_viewportCameraIntent", worker.Navigate(null, hierarchyRows, selection.Generation, null, reference));
        await NameUiWait(() => release.Text == reference.Name && !Field<bool>("_navigationPending"), "0131 Terrace pose");
        var matrices = NavigationFraming.Projection(reference.Pose(), 512, 288)!;
        var rectangle = new ViewportMarquee(202, 178, 224, 201);
        EntityGuid GuidOf(string value) => new(Guid.Parse(value));
        // The same pinned saved Bistro source and 0158 rectangle.
        var wanted = new[]
        {
            GuidOf("64f94ec6-4ce3-8c07-bcef-49577cc7a2ca"),
            GuidOf("64f94ec3-c9e3-8c07-bcef-49577cc60f32"),
            GuidOf("64f94eca-d2e3-8c07-bcef-49577cca2c7a"),
        }.ToHashSet();
        var hidden = GuidOf("64f9534e-59e3-8c07-bcef-49577ea2b3dc");
        var locked = GuidOf("64f9534e-57e3-8c07-bcef-49577ea2b166");
        File.WriteAllText(Path.Combine(evidence, "expected.txt"), $"Box {rectangle}\n" +
            $"Hidden {hidden}\nLocked {locked}\nExpected {string.Join(",", wanted)}\n");

        async Task Policy(EntityGuid node, string button, Func<ViewportPolicy, bool> checkedPolicy)
        {
            Invoke("SetSelection", node, true);
            await NameUiWait(() => selection.Node == node && Field<InspectorSnapshot>("_inspectorShown")?.Subject == node,
                "policy target selection");
            Field<Button>(button).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => Field<ViewportVisibility?>("_viewportVisibility") is { Presented: true, Policy: { } policy } &&
                checkedPolicy(policy), "policy is presented");
        }

        await Policy(hidden, "_hideViewportNode", policy => policy.Hidden.Contains(hidden));
        await Policy(locked, "_lockViewportPick", policy => policy.Locked.Contains(locked));
        async Task ButtonClick(Control control)
        {
            await Task.Delay(150);
            window.UpdateLayout();
            var screen = control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
            SetCursorPos(screen.X, screen.Y);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            await Task.Delay(130);
        }
        async Task Arm()
        {
            if (TopLevel.GetTopLevel(box) is null)
            {
                var more = window.GetVisualDescendants().OfType<Button>()
                    .First(b => AutomationProperties.GetName(b) == "More");
                await ButtonClick(more);
            }
            await NameUiWait(() => TopLevel.GetTopLevel(box) is not null && box.IsEffectivelyVisible, "Box Select command is reachable");
            await ButtonClick(box);
            await NameUiWait(() => Field<bool>("_marqueeArmed"), "Box Select is armed");
        }
        async Task Begin()
        {
            await Arm();
            var (x, y, _, _) = child.ScreenRect();
            SetCursorPos(x + rectangle.Left, y + rectangle.Top);
            await Task.Delay(100);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(110);
            SetCursorPos(x + rectangle.Right, y + rectangle.Bottom);
            await NameUiWait(() => Field<ViewportMarqueePreview?>("_marqueePreview")?.Handle != 0 &&
                Field<ViewportMarqueePreview?>("_marqueePreview") is not null, "native rectangle visible");
        }
        async Task Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0159_CAPTURE") != "1") return;
            var file = Path.Combine(evidence, name);
            File.WriteAllText(file + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(file + ".done"), "native PNG " + name, 100);
        }

        var awning = GuidOf("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        var markerRect = new Atlantis.Editor.Model.PixelRect(0, 0, 512, 288);
        var markers = Field<IReadOnlyList<Marker>>("_markers");
        PixelPoint? awningPixel = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            foreach (int yy in new[] { 22, 30, 38, 16, 45, 10 })
            foreach (int xx in new[] { 12, 20, 29, 38, 43, 7, 48 })
            {
                int x = 512 * xx / 100, y = 288 * yy / 100;
                if (Picking.PickMarker(markers, matrices, markerRect, x, y) is not null) continue;
                var ray = CameraConvention.RayThroughNdc(matrices, x / 256f - 1, y / 144f - 1);
                if (peer.Control.Raycast(new Ray(ray.Origin, ray.Direction)).Hit?.Entity == awning) return new PixelPoint(x, y);
            }
            return (PixelPoint?)null;
        });
        Verify("an independent raycast identifies the awning's physical pixel", awningPixel.HasValue, awningPixel.ToString() ?? "");
        string setName = "Terrace table and chairs - " + profile + " " + DateTime.Now.ToString("HHmmss");
        Button InWindow(Window popup, string content) => popup.GetVisualDescendants().OfType<Button>()
            .Single(button => (string?)button.Content == content);
        async Task<Window> OpenSets()
        {
            if (Field<Window?>("_namedSelectionsWindow") is { } opened) return opened;
            var actions = window.GetVisualDescendants().OfType<ToggleButton>().Single(b => (string?)b.Content == "Actions");
            if (actions.IsChecked != true) await ButtonClick(actions);
            await NameUiWait(() => actions.IsChecked == true, "Hierarchy Actions expanded");
            var command = Field<Button>("_namedSelectionsAction");
            await NameUiWait(() => command.IsEffectivelyVisible && command.Bounds.Height > 0, "named action shown");
            await ButtonClick(command);
            try
            {
                await NameUiWait(() => Field<Window?>("_namedSelectionsWindow") is { } popup &&
                    InWindow(popup, "Refresh").IsEnabled && InWindow(popup, "Save Current Selection").IsEnabled, "named library ready");
            }
            catch (TimeoutException)
            {
                var refused = Field<Window?>("_namedSelectionsWindow");
                throw new InvalidOperationException("Named selection opening status: " +
                    (refused is null ? release.Text : string.Join(" / ", refused.GetVisualDescendants().OfType<TextBlock>()
                        .Select(text => text.Text))));
            }
            var openedSets = Field<Window>("_namedSelectionsWindow");
            openedSets.Position = new PixelPoint(window.Position.X + (int)window.ClientSize.Width - 445, window.Position.Y + 60);
            return openedSets;
        }
        async Task ChooseSet(Window popup)
        {
            var sets = popup.GetVisualDescendants().OfType<ListBox>().Single();
            int index = sets.Items.Cast<string>().ToList().FindIndex(item => item.StartsWith(setName + " ", StringComparison.Ordinal));
            Verify("named set listed", index >= 0, setName);
            sets.SelectedIndex = index;
            await NameUiWait(() => InWindow(popup, "Restore").IsEnabled, "Restore available");
        }
        async Task SelectAwning(bool native = false)
        {
            if (native)
            {
                await NameUiWait(() => GetForegroundWindow() == hwnd, "main window foreground before native pick");
                var (left, top, _, _) = child.ScreenRect();
                var pixel = awningPixel!.Value;
                SetCursorPos(left + pixel.X, top + pixel.Y);
                await Task.Delay(100);
                mouse_event(2, 0, 0, 0, 0);
                mouse_event(4, 0, 0, 0, 0);
                await NameUiWait(() => selection.Node == awning, "physical viewport pick settles");
            }
            else Invoke("SetSelection", awning, true);
            await NameUiWait(() => Field<InspectorSnapshot?>("_inspectorShown")?.Subject == awning, "Inspector shows awning");
            Verify("awning is the sole selected Hierarchy row", selection.Node == awning &&
                hierarchy.SelectedItems!.OfType<HierarchyRow>().Single().Node == awning, awning.ToString());
        }
        bool MatchesGroup() => selection.Nodes.ToHashSet().SetEquals(wanted) &&
            Field<BatchInspectorSnapshot?>("_batchView") is { Count: 3 } inspector &&
            inspector.SelectionGeneration == selection.Generation &&
            hierarchy.SelectedItems!.OfType<HierarchyRow>().Select(row => row.Node).ToHashSet().SetEquals(wanted);
        Task<(DocumentState State, ApplySnapshot Apply, RuntimeStatus Status)> Observe() => Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            return (peer.Authoring.DocumentStateWithSourceFingerprint().Value!, peer.Authoring.ApplyStatus().Value,
                peer.Control.Status());
        });

        await Begin();
        mouse_event(4, 0, 0, 0, 0);
        await NameUiWait(MatchesGroup, "native box selects the table and two chairs");
        Verify("native group matches Hierarchy and common Inspector", MatchesGroup(), string.Join(",", selection.Nodes));
        var original = await Observe();
        long cameraIntent = Field<long>("_viewportCameraIntent");
        Verify("clean source witness is available", !original.State.Dirty && original.State.SourceFingerprint?.Length == 64,
            original.State.SourceFingerprint ?? "missing");
        var dialog = await OpenSets();
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = setName;
        await ButtonClick(InWindow(dialog, "Save Current Selection"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<ListBox>().Single().Items.Cast<string>()
            .Any(item => item.StartsWith(setName + " ", StringComparison.Ordinal)), "named set saved");
        var beforePick = worker.CaptureNamedSelectionIntent(selection.Generation);
        Verify("the restore consumption guard retires stale document, row observation, visibility and projection",
            worker.NamedSelectionCurrent(beforePick) &&
            !worker.NamedSelectionCurrent(beforePick with { Lifetime = beforePick.Lifetime - 1 }) &&
            !worker.NamedSelectionCurrent(beforePick with { Observation = beforePick.Observation - 1 }) &&
            !worker.NamedSelectionCurrent(beforePick with { Visibility = beforePick.Visibility + 1 }) &&
            !worker.NamedSelectionCurrent(beforePick with { Projection = beforePick.Projection + 1 }));
        dialog.Close();
        await SelectAwning(native: true);
        await NameUiWait(() => !worker.NamedSelectionCurrent(beforePick), "prior selection intent retired");
        Verify("newer native pick retires the prior selection intent", !worker.NamedSelectionCurrent(beforePick));
        dialog = await OpenSets();
        await ChooseSet(dialog);
        await Capture(profile + "-awning");
        await ButtonClick(InWindow(dialog, "Restore"));
        await NameUiWait(MatchesGroup, "whole set restored");
        await NameUiWait(() => hierarchy.SelectedItems!.OfType<HierarchyRow>().Any(row =>
            hierarchy.ContainerFromItem(row) is ListBoxItem item &&
            item.TranslatePoint(default, hierarchy) is Point offset && offset.Y >= 0 && offset.Y < hierarchy.Bounds.Height),
            "restored selection has a visible Hierarchy row");
        await Task.Delay(500);
        await Capture(profile + "-restored");
        var restored = await Observe();
        Verify("restore keeps document and projection", original.State == restored.State &&
            original.Apply == restored.Apply && original.Status.SceneGeneration == restored.Status.SceneGeneration &&
            Field<long>("_viewportCameraIntent") == cameraIntent &&
            !Field<Button>("_undo").IsEnabled, $"revision {restored.State.Token.DocumentRevision} projection {restored.Status.SceneGeneration}");

        // A filtered set must refuse without clearing the search or replacing the active selection.
        await SelectAwning();
        var search = Field<TextBox>("_hierarchySearch");
        var beforeFilter = worker.CaptureNamedSelectionIntent(selection.Generation);
        search.Text = "Paris_BistroAwning";
        await NameUiWait(() => Field<HierarchyFilter>("_hierarchyFilter").Active &&
            !worker.NamedSelectionCurrent(beforeFilter), "Hierarchy filter applied and older intent retired");
        dialog = await OpenSets();
        await ChooseSet(dialog);
        await ButtonClick(InWindow(dialog, "Restore"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text?.Contains("Reveal filtered", StringComparison.Ordinal) == true), "filtered group refused");
        Verify("filtered restore preserves selection and search", selection.Node == awning && search.Text == "Paris_BistroAwning");
        dialog.Close();
        search.Text = "";
        await NameUiWait(() => !Field<HierarchyFilter>("_hierarchyFilter").Active, "filter cleared");

        var actionsForDraft = Field<ToggleButton>("_hierarchyActions");
        if (actionsForDraft.IsChecked != true) await ButtonClick(actionsForDraft);
        var position = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Position, X Y Z");
        string priorPosition = position.Text ?? "";
        position.Focus();
        position.Text = "0.25 0 0";
        await ButtonClick(Field<Button>("_namedSelectionsAction"));
        Verify("protected draft retains focus, text and selection", Field<Window?>("_namedSelectionsWindow") is null &&
            position.IsFocused && position.Text == "0.25 0 0" && selection.Node == awning);
        actionsForDraft.IsChecked = false;
        position.Text = priorPosition;
        keybd_event(0x1b, 0, 0, 0);
        keybd_event(0x1b, 0, 2, 0);
        await Task.Delay(200);

        long lifetime = worker.MeshDocumentLifetime;
        var files = window.GetVisualDescendants().OfType<Expander>().FirstOrDefault(e => (string?)e.Header == "Scene files");
        if (files is not null) files.IsExpanded = true;
        Field<Button>("_reopen").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await NameUiWait(() => worker.MeshDocumentLifetime > lifetime, "scene reopened");
        await ApplyAndWait();
        await SelectAwning();
        dialog = await OpenSets();
        await ChooseSet(dialog);
        await ButtonClick(InWindow(dialog, "Restore"));
        await NameUiWait(MatchesGroup, "durable proof restores exactly after reopen");
        Verify("reopen restores the persisted set", MatchesGroup(), string.Join(",", selection.Nodes));

        var member = wanted.First();
        await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            peer.Authoring.SubmitTransaction([new DestroyNode(member)]);
            if (peer.Authoring.DrainFailures().Count != 0) throw new InvalidOperationException("Could not delete fixture member.");
        });
        await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").All(row => row.Node != member), "member removed");
        await SelectAwning();
        var beforeStaleProjection = await Observe();
        dialog = await OpenSets();
        await ChooseSet(dialog);
        await ButtonClick(InWindow(dialog, "Restore"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text?.Contains("settled Runtime projection", StringComparison.Ordinal) == true), "stale projection refused");
        var afterStaleProjection = await Observe();
        Verify("unapplied authoring change requires explicit Apply and preserves selection", selection.Node == awning &&
            beforeStaleProjection.State == afterStaleProjection.State && beforeStaleProjection.Apply == afterStaleProjection.Apply);
        dialog.Close();
        await ApplyAndWait();
        var beforeRefusal = await Observe();
        dialog = await OpenSets();
        await ChooseSet(dialog);
        await ButtonClick(InWindow(dialog, "Restore"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text?.Contains("removed or replaced", StringComparison.Ordinal) == true ||
            text.Text?.Contains("missing or replaced", StringComparison.Ordinal) == true), "missing-member diagnostic");
        var afterRefusal = await Observe();
        Verify("a missing member preserves the awning and all edit state", selection.Node == awning &&
            beforeRefusal.State == afterRefusal.State && beforeRefusal.Apply == afterRefusal.Apply &&
            beforeRefusal.Status.SceneGeneration == afterRefusal.Status.SceneGeneration && !Field<Button>("_undo").IsEnabled, member.ToString());
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = setName.ToUpperInvariant();
        await ButtonClick(InWindow(dialog, "Rename"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<ListBox>().Single().Items.Cast<string>()
            .Any(item => item.StartsWith(setName.ToUpperInvariant() + " ", StringComparison.Ordinal)), "case-only rename");
        await ButtonClick(InWindow(dialog, "Delete"));
        Verify("delete requires a separate confirmation", InWindow(dialog, "Confirm delete").IsVisible);
        await ButtonClick(InWindow(dialog, "Confirm delete"));
        await NameUiWait(() => dialog.GetVisualDescendants().OfType<ListBox>().Single().Items.Cast<string>()
            .All(item => !item.StartsWith(setName.ToUpperInvariant() + " ", StringComparison.Ordinal)), "named set deleted");
        dialog.Close();

        async Task ApplyAndWait()
        {
            var previous = worker.NavigationGeneration;
            var requested = await Task.Run(() =>
            {
                using var peer = RemoteSession.Connect(sessionInfo);
                return peer.Authoring.ApplyTracked();
            });
            Verify("fixture Apply accepted", requested.IsOk);
            await NameUiWait(() => worker.NavigationGeneration > previous, "new fixture projection");
        }
    }
}
