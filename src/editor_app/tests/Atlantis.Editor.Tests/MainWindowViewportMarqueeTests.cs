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
    [DllImport("user32.dll", EntryPoint = "SetCapture")]
    private static extern nint CaptureForMarqueeTest(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "ReleaseCapture")]
    private static extern bool ReleaseMarqueeTestCapture();

    private static int RunViewportMarqueeUi(string runtime, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new ViewportMarqueeApp(runtime, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class ViewportMarqueeApp(string runtime, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            string? profile = Environment.GetEnvironmentVariable("ATLANTIS_0158_PROFILE");
            var window = new MainWindow(new EditorOptions(runtime, profile is null ? "bistro" : "saved_scene")
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            })
            {
                Title = "Atlantis Editor - Bistro box selection",
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try
                {
                    if (profile is not null) await CheckTerraceMarquee(window, evidence, checks, profile);
                    else
                        await CheckViewportMarquee(window, evidence, checks);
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

    private static async Task CheckTerraceMarquee(MainWindow window, string evidence, List<NameUiCheck> checks,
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
        var document = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            var types = peer.Authoring.Schema;
            TypeId renderable = SceneSchema.TypeOf(types, "Renderable")!.Value;
            var byNode = hierarchyRows.ToDictionary(row => row.Node);
            string Category(EntityGuid node)
            {
                while (byNode.TryGetValue(node, out var row))
                {
                    if (row.Name.StartsWith("Paris_Table_", StringComparison.Ordinal)) return "table";
                    if (row.Name.StartsWith("Paris_Bistro_Chair_", StringComparison.Ordinal)) return "chair";
                    if (row.Parent is not { } parent) break;
                    node = parent;
                }
                return "";
            }
            var points = new List<(EntityGuid Node, string Kind, Vector2 Pixel)>();
            foreach (var group in hierarchyRows.Where(row => row.ComponentTypes.Contains(renderable)).Chunk(64))
            {
                var bounds = peer.Control.ViewportNavigation(group.Select(row => row.Node).ToArray());
                if (bounds.Value is null) throw new InvalidOperationException("Independent bounds: " + bounds.Error);
                foreach (var bound in bounds.Value.Bounds)
                {
                    var center = (bound.Min + bound.Max) * 0.5f;
                    float depth = CameraConvention.ViewDepth(matrices, center);
                    if (bound.Kind != ViewportBoundsKind.Mesh || depth < reference.Lens.NearZ || depth > reference.Lens.FarZ ||
                        CameraConvention.ProjectToNdc(matrices, center) is not Vector2 at ||
                        MathF.Abs(at.X) > 1 || MathF.Abs(at.Y) > 1) continue;
                    points.Add((bound.Entity, Category(bound.Entity), new((at.X + 1) * 256, (at.Y + 1) * 144)));
                }
            }
            return (Points: points, State: peer.Authoring.DocumentState().Value!);
        });
        Verify("the disposable Terrace is a hand-authored document", document.State.Provenance == Provenance.HandAuthored);
        File.WriteAllText(Path.Combine(evidence, "centers.txt"),
            string.Join(Environment.NewLine, document.Points.Select(p => $"{p.Node} {p.Kind} {p.Pixel.X:F3} {p.Pixel.Y:F3}")));
        var rectangle = new ViewportMarquee(202, 178, 224, 201);
        var included = document.Points.Where(p => p.Pixel.X >= rectangle.Left && p.Pixel.X <= rectangle.Right &&
            p.Pixel.Y >= rectangle.Top && p.Pixel.Y <= rectangle.Bottom).ToArray();
        var excluded = included.Where(p => p.Kind.Length == 0).ToArray();
        var wanted = included.Where(p => p.Kind.Length != 0).Select(p => p.Node).ToHashSet();
        Verify("independently projected table, two chairs and two exclusions",
            wanted.Count == 3 && excluded.Length == 2, string.Join(",", wanted));
        File.WriteAllText(Path.Combine(evidence, "expected.txt"), $"Box {rectangle}\n" +
            $"Hidden {excluded[0].Node}\nLocked {excluded[1].Node}\nExpected {string.Join(",", wanted)}\n");

        async Task Policy(EntityGuid node, string button, Func<ViewportPolicy, bool> checkedPolicy)
        {
            Invoke("SetSelection", node, true);
            await NameUiWait(() => selection.Node == node && Field<InspectorSnapshot>("_inspectorShown")?.Subject == node,
                "policy target selection");
            Field<Button>(button).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => Field<ViewportVisibility?>("_viewportVisibility") is { Presented: true, Policy: { } policy } &&
                checkedPolicy(policy), "policy is presented");
        }

        await Policy(excluded[0].Node, "_hideViewportNode", policy => policy.Hidden.Contains(excluded[0].Node));
        await Policy(excluded[1].Node, "_lockViewportPick", policy => policy.Locked.Contains(excluded[1].Node));
        var preselection = excluded[1].Node;
        var hosted = Field<ViewportVisibility>("_viewportVisibility");
        var camera = SceneReader.ToViewportCamera(reference.Pose());
        var probe = new ViewportRectangleRequest(hosted.Stamp, camera, 512, 288,
            new((uint)rectangle.Left, (uint)rectangle.Top, (uint)rectangle.Right, (uint)rectangle.Bottom));
        var refusedPeer = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            return peer.Control.PickViewportRectangle(probe);
        });
        Verify("the second client cannot query the current Editor policy", refusedPeer.Error?.Code == ViewportVisibilityError.NotOwner);


        async Task ButtonClick(Control control)
        {
            var screen = control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
            SetCursorPos(screen.X, screen.Y);
            await Task.Delay(100);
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
            if (Environment.GetEnvironmentVariable("ATLANTIS_0158_CAPTURE") != "1") return;
            var file = Path.Combine(evidence, name);
            File.WriteAllText(file + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(file + ".done"), "native PNG " + name, 100);
        }

        await Begin();
        keybd_event(0x1b, 0, 0, 0);
        await Task.Delay(100);
        keybd_event(0x1b, 0, 2, 0);
        mouse_event(4, 0, 0, 0, 0);
        await NameUiWait(() => Field<ViewportMarqueePreview?>("_marqueePreview") is null, "Esc retires the rectangle");
        Verify("cancellation preserves the preselection and history", selection.Node == preselection && !Field<Button>("_undo").IsEnabled);
        await Begin();
        await Capture(profile + "-preview");
        mouse_event(4, 0, 0, 0, 0);
        await NameUiWait(() => selection.Nodes.ToHashSet().SetEquals(wanted), "expected native selection");
        await NameUiWait(() => Field<BatchInspectorSnapshot?>("_batchView")?.SelectionGeneration == selection.Generation,
            "common Inspector follows the settled selection");
        Verify("hidden and locked centers are both excluded", excluded.All(p => !selection.Nodes.Contains(p.Node)),
            release.Text ?? "");
        Verify("Hierarchy and Inspector use the same document order", selection.Nodes.SequenceEqual(
            hierarchyRows.Where(row => wanted.Contains(row.Node)).Select(row => row.Node)) &&
            Field<BatchInspectorSnapshot>("_batchView").Count == selection.Nodes.Count &&
            hierarchy.SelectedItems!.OfType<HierarchyRow>().Select(row => row.Node).SequenceEqual(selection.Nodes));
        await Capture(profile + "-selection");

        await NameUiWait(() => Field<GizmoSnapshot?>("_gizmoShown")?.Group is not null, "group Gizmo settles");
        var group = Field<GizmoSnapshot>("_gizmoShown").Group!;
        var axes = new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };
        var handles = Gizmo.Handles(matrices, new Atlantis.Editor.Model.PixelRect(0, 0, 512, 288), group.Placement.Pivot, axes)!;
        var handle = handles.Where(h => h.HasValue).Select(h => h!.Value).First(h =>
        {
            var end = h.End + 24 * h.Direction;
            return end.X is > 0 and < 512 && end.Y is > 0 and < 288;
        });
        var before = await ReadPositions();
        var (left, top, _, _) = child.ScreenRect();
        SetCursorPos(left + (int)handle.End.X, top + (int)handle.End.Y);
        await Task.Delay(100);
        mouse_event(2, 0, 0, 0, 0);
        await NameUiWait(() => Field<object?>("_groupGrab") is not null, "native Gizmo handle captured");
        var finish = handle.End + 24 * handle.Direction;
        SetCursorPos(left + (int)finish.X, top + (int)finish.Y);
        await Task.Delay(120);
        mouse_event(4, 0, 0, 0, 0);
        await NameUiWait(() => Field<Button>("_undo").IsEnabled, "one grouped history action");
        var moved = await ReadPositions();
        Verify("one move changes each selected node and leaves excluded nodes unchanged",
            moved.Revision == before.Revision + 1 && wanted.All(n => moved.Values[n] != before.Values[n]) &&
            excluded.All(p => moved.Values[p.Node] == before.Values[p.Node]));
        await ButtonClick(Field<Button>("_undo"));
        await NameUiWait(() => !Field<Button>("_undo").IsEnabled && Field<Button>("_redo").IsEnabled, "one Undo completes");
        var undone = await ReadPositions();
        Verify("one Undo restores all original positions exactly", undone.Revision == moved.Revision + 1 &&
            before.Values.All(p => p.Value == undone.Values[p.Key]));
        File.WriteAllText(Path.Combine(evidence, "movement.txt"), $"Revisions {before.Revision} / {moved.Revision} / {undone.Revision}\n" +
            string.Join(Environment.NewLine, before.Values.Select(p => $"{p.Key} {p.Value} {moved.Values[p.Key]} {undone.Values[p.Key]}")));

        Task<(ulong Revision, Dictionary<EntityGuid, string> Values)> ReadPositions() => Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(sessionInfo);
            var values = included.ToDictionary(p => p.Node, p =>
            {
                var value = peer.Authoring.GetProperty(p.Node, "Transform.localPosition");
                if (!value.IsOk) throw new InvalidOperationException("Fixture position is unreadable.");
                return Json.Write(Codec.Encode(value.Value));
            });
            return (peer.Authoring.DocumentState().Value!.Token.DocumentRevision, values);
        });
    }

    private static async Task CheckViewportMarquee(MainWindow window, string evidence, List<NameUiCheck> checks)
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

        var selection = Field<Selection>("_selection");
        var host = Field<ViewportHost>("_viewport");
        var hierarchy = Field<ListBox>("_entities");
        var button = Field<Button>("_boxSelect");
        var release = Field<TextBlock>("_viewportNavFeedback");
        var awning = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            hierarchy.Items.OfType<HierarchyRow>().Any(row => row.Node == awning), "native Bistro child and tree", 150);
        window.Width = 1400;
        window.Height = 860;
        window.Activate();
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        await NameUiWait(() => window.ClientSize == new Size(1400, 860) && GetForegroundWindow() == hwnd,
            "native reference size and foreground");
        Verify("Windows 100% with an embedded Runtime", GetDpiForWindow(hwnd) == 96 && window.RenderScaling == 1);
        var child = host.Window!;
        var runtime = Field<RuntimeProcess>("_runtime");
        File.WriteAllText(Path.Combine(evidence, "runtime-log.txt"), runtime.LogPath);
        var view = BistroReferenceView.Terrace.Observation with
        {
            Lens = BistroReferenceView.Terrace.Observation.Lens with { FovYRadians = 1.3962634f },
            Extent = new(768, 432),
        };
        Verify("the real viewport accepts the fixed observation", Call("StartFixedView", view, null, null) is true);
        await NameUiWait(() => child.RuntimeChildHasExtent(768, 432) && Call("ViewportProjection", child) is CameraMatrices,
            "fixed drawable and projection settle");
        var (left, top, _, _) = child.ScreenRect();
        Call("SetSelection", awning, true);
        await NameUiWait(() => selection.Node == awning && Field<InspectorSnapshot>("_inspectorShown")?.Subject == awning,
            "known selection settles");
        var baseline = ((CameraMatrices)Call("ViewportProjection", child)!).View;
        var preview = typeof(MainWindow).GetField("_marqueePreview", instance)!;
        uint expectedRelease = 0;
        uint actualRelease = 0;
        child.Pointer += pointer => { if (pointer.Kind == ViewportPointer.LeftUp) ++actualRelease; };

        async Task Move(int x, int y)
        {
            if (!SetCursorPos(x, y)) throw new InvalidOperationException("Pointer unavailable.");
            await Task.Delay(110);
        }
        async Task ButtonPress(Control control)
        {
            var center = control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
            await Move(center.X, center.Y);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(65);
            mouse_event(4, 0, 0, 0, 0);
            await Task.Delay(110);
        }
        async Task BeginBox()
        {
            await ButtonPress(button);
            await Move(left + 185, top + 205);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(110);
            await Move(left + 395, top + 325);
            await NameUiWait(() => preview.GetValue(window) is ViewportMarqueePreview { Handle: not 0 },
                "native press and movement show the private rectangle");
            Verify("preview over the native child preserves the original input target",
                WindowFromPoint(new(left + 394, top + 324)) == child.RuntimeChild && GetForegroundWindow() == hwnd);
        }

        await BeginBox();
        if (Environment.GetEnvironmentVariable("ATLANTIS_0158_CAPTURE") == "1")
        {
            string capture = Path.Combine(evidence, "s2-preview");
            File.WriteAllText(capture + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(capture + ".done"), "original checkpoint capture", 100);
        }
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => (release.Text?.Contains("mesh", StringComparison.Ordinal) == true &&
            !release.Text.StartsWith("Reading", StringComparison.Ordinal)) && preview.GetValue(window) is null &&
            actualRelease == expectedRelease, "forwarded release succeeds and retires the rectangle");
        Verify("native release settles the query and keeps the camera",
            ((CameraMatrices)Call("ViewportProjection", child)!).View.SequenceEqual(baseline), release.Text!);
        Call("SetSelection", awning, true);

        await BeginBox();
        keybd_event(0x1b, 0, 0, 0);
        await Task.Delay(65);
        keybd_event(0x1b, 0, 2, 0);
        await NameUiWait(() => preview.GetValue(window) is null, "Escape retires the running preview");
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => actualRelease == expectedRelease, "Runtime forwards the canceled tail");
        Verify("Escape and the trailing release preserve selection, camera and edit history", selection.Node == awning &&
            ((CameraMatrices)Call("ViewportProjection", child)!).View.SequenceEqual(baseline) &&
            !Field<Button>("_undo").IsEnabled);

        await ButtonPress(button);
        await Move(left + 185, top + 205);
        mouse_event(2, 0, 0, 0, 0);
        await Task.Delay(80);
        await Move(left + 187, top + 206);
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => actualRelease == expectedRelease && release.Text == "Box selection canceled.",
            "short drag tail is forwarded");
        Verify("short drag retains the selection and history", selection.Node == awning &&
            preview.GetValue(window) is null && !Field<Button>("_undo").IsEnabled);

        await BeginBox();
        await Move(left + child.Width + 8, top + 325);
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => actualRelease == expectedRelease && release.Text == "Box selection canceled.",
            "out-of-bounds release is forwarded under native capture");
        Verify("out-of-bounds drop keeps the selection and history", selection.Node == awning &&
            preview.GetValue(window) is null && !Field<Button>("_undo").IsEnabled);

        await BeginBox();
        mouse_event(0x800, 0, 0, 120, 0);
        await NameUiWait(() => preview.GetValue(window) is null, "competing wheel dismisses the rectangle");
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => actualRelease == expectedRelease, "canceled wheel gesture tail is forwarded");
        Verify("competing wheel leaves selection and camera intact", selection.Node == awning &&
            ((CameraMatrices)Call("ViewportProjection", child)!).View.SequenceEqual(baseline) &&
            !Field<Button>("_undo").IsEnabled);

        await BeginBox();
        mouse_event(8, 0, 0, 0, 0);
        await NameUiWait(() => preview.GetValue(window) is null, "competing right press dismisses the rectangle");
        mouse_event(16, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        ++expectedRelease;
        await NameUiWait(() => actualRelease == expectedRelease, "canceled right-button gesture tail is forwarded");
        Verify("competing right press leaves selection and camera intact", selection.Node == awning &&
            ((CameraMatrices)Call("ViewportProjection", child)!).View.SequenceEqual(baseline) &&
            !Field<Button>("_undo").IsEnabled);

        await BeginBox();
        try
        {
            CaptureForMarqueeTest(hwnd);
            await NameUiWait(() => preview.GetValue(window) is null, "capture transfers away before left release", 5);
        }
        finally
        {
            ReleaseMarqueeTestCapture();
            mouse_event(4, 0, 0, 0, 0);
            ++expectedRelease;
        }
        await NameUiWait(() => actualRelease == expectedRelease, "left release after native capture loss");
        Verify("native pre-release capture loss keeps selection and history", selection.Node == awning &&
            !Field<Button>("_undo").IsEnabled);

        await BeginBox();
        host.SetPhysicalSize((736, 414), window.RenderScaling);
        try
        {
            await NameUiWait(() => preview.GetValue(window) is null, "drawable reflow dismisses the rectangle");
        }
        finally
        {
            mouse_event(4, 0, 0, 0, 0);
        }
        Verify("native drawable reflow keeps selection and history", selection.Node == awning &&
            !Field<Button>("_undo").IsEnabled);
        Verify("the fixed view can be restored after reflow", Call("StartFixedView", view, null, null) is true);
        await NameUiWait(() => child.RuntimeChildHasExtent(768, 432) && Call("ViewportProjection", child) is CameraMatrices,
            "restore checkpoint drawable and projection");
        (left, top, _, _) = child.ScreenRect();

        Call("SetSelection", null, false);
        await NameUiWait(() => selection.Node is null && Field<GizmoSnapshot>("_gizmoShown")?.Node is null,
            "selectable surface no longer has an active Gizmo");
        await Move(left + 330, top + 95);
        mouse_event(2, 0, 0, 0, 0);
        await Task.Delay(65);
        mouse_event(4, 0, 0, 0, 0);
        await NameUiWait(() => selection.Node == awning && Field<GizmoSnapshot>("_gizmoShown")?.Node == awning,
            "ordinary native picking and the Gizmo resume");
        Verify("ordinary native click restored the same target and Gizmo", selection.Node == awning);
        var primary = Field<EditorWorker>("_worker");
        bool orbitAcknowledged = false;
        primary.CameraAcked += _ => orbitAcknowledged = true;
        await Move(left + 100, top + 250);
        mouse_event(8, 0, 0, 0, 0);
        await Task.Delay(65);
        await Move(left + 145, top + 270);
        mouse_event(16, 0, 0, 0, 0);
        await NameUiWait(() => Call("ViewportProjection", child) is CameraMatrices orbit && !orbit.View.SequenceEqual(baseline),
            "ordinary orbit still changes the viewport after cancellation");
        Verify("native unarmed orbit keeps the selected target", selection.Node == awning);

        await NameUiWait(() => orbitAcknowledged && child.RuntimeChildHasExtent(child.Width, child.Height),
            "host acknowledges the orbit and presents the current drawable");
        var stamp = Field<ViewportVisibility>("_viewportVisibility").Stamp;
        var pose = Field<EditorCamera>("_camera").Pose();
        var session = SessionFile.Read(runtime.SessionPath);
        var request = new ViewportRectangleRequest(stamp, SceneReader.ToViewportCamera(pose),
            (uint)child.Width, (uint)child.Height, new(0, 0, (uint)child.Width - 1, (uint)child.Height - 1));
        var hostChecks = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(session);
            var moved = pose.WorldMatrix.ToArray();
            moved[12] += 1;
            return (
                Capability: peer.Control.Status().SupportsViewportRectanglePick,
                Limit: peer.Control.PickViewportRectangle(request).Error?.Code,
                StaleCamera: peer.Control.PickViewportRectangle(request with
                {
                    Camera = request.Camera with { WorldMatrix = moved }
                }).Error?.Code,
                StaleExtent: peer.Control.PickViewportRectangle(request with { Width = request.Width + 1 }).Error?.Code,
                StaleStamp: peer.Control.PickViewportRectangle(request with
                {
                    Stamp = stamp with { Revision = stamp.Revision + 1 }
                }).Error?.Code);
        });
        Verify("live host refuses the full result on the 65th match", hostChecks.Capability &&
            hostChecks.Limit == ViewportVisibilityError.TooManyMatches, hostChecks.Limit?.ToString() ?? "");
        Verify("live host rejects a changed camera, drawable or policy revision",
            hostChecks.StaleCamera == ViewportVisibilityError.StaleView &&
            hostChecks.StaleExtent == ViewportVisibilityError.StaleView &&
            hostChecks.StaleStamp == ViewportVisibilityError.StaleRevision,
            hostChecks.ToString());

        var projection = await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(session);
            var apply = peer.Authoring.ApplyTracked();
            if (!apply.IsOk) throw new InvalidOperationException("Fixture Apply refused.");
            return apply.Value.DocumentRevision;
        });
        await NameUiWait(() => Field<ViewportVisibility>("_viewportVisibility") is { Presented: true } sampled &&
            sampled.Stamp.SceneGeneration > stamp.SceneGeneration && primary.NavigationGeneration == sampled.Stamp.SceneGeneration,
            "new Apply generation presented");
        var settledCamera = Field<EditorCamera>("_camera").Pose();
        var small = request with
        {
            Stamp = Field<ViewportVisibility>("_viewportVisibility").Stamp,
            Camera = SceneReader.ToViewportCamera(settledCamera),
            Width = (uint)child.Width,
            Height = (uint)child.Height,
            Rectangle = new(10, 10, 14, 14),
        };
        using var log = new EditorLog(Path.Combine(evidence, "reply-race-worker.log"));
        var dispatch = new ConcurrentQueue<Action>();
        using var probe = new EditorWorker(session, dispatch.Enqueue, log);
        bool opened = false;
        probe.DocumentOpened += _ => opened = true;
        probe.SetViewportExtent(child.Width, child.Height);
        probe.Start();
        probe.ProbeHostedVisibility();
        MarqueeIntent? intent = null;
        void DrainUi()
        {
            while (dispatch.TryDequeue(out var work)) work();
        }
        await NameUiWait(() =>
        {
            DrainUi();
            return opened && (intent = probe.CaptureMarqueeIntent(small, 0, 0)) is not null;
        }, "second Worker opens the confirmed projection");
        bool complete = false, received = false;
        string? refusal = null;
        void CheckReply(IReadOnlyList<(EntityGuid Node, object Identity)>? nodes, string? message)
        {
            received = nodes is not null;
            refusal = message;
            complete = true;
        }
        probe.PickMarquee(intent!, CancellationToken.None, CheckReply);
        await NameUiWait(() =>
        {
            DrainUi();
            return complete;
        }, "ordinary Worker return matches its confirmed projection");
        Verify("Worker accepts a current rectangle reply", received, $"document revision {projection} " + refusal);
        complete = false;
        probe.PickMarquee(intent!, CancellationToken.None, CheckReply);
        await NameUiWait(() => !dispatch.IsEmpty, "a Worker reply is queued without consuming it");
        probe.ShowSelection([awning], 1);
        await NameUiWait(() =>
        {
            DrainUi();
            return complete;
        }, "queued reply consumed after a newer selection intent");
        Verify("late Worker result keeps the newer selection intent", !received &&
            refusal?.Contains("changed", StringComparison.Ordinal) == true, refusal ?? "");

        DrainUi();
        var replacementIntent = probe.CaptureMarqueeIntent(small, 0, 1)!;
        Verify("replacement test begins on a live Worker observation", replacementIntent is not null);
        complete = false;
        probe.PickMarquee(replacementIntent!, CancellationToken.None, CheckReply);
        await NameUiWait(() => !dispatch.IsEmpty, "replacement test holds an already queued Worker reply");
        await Task.Run(() =>
        {
            using var peer = RemoteSession.Connect(session);
            var before = peer.Authoring.DocumentState().Value!.Token;
            peer.Authoring.SubmitTransaction([new DestroyNode(awning), new CreateNode(awning, 0, []),
                new SetNodeName(awning, "Replaced marquee fixture")]);
            var after = peer.Authoring.DocumentState().Value!.Token;
            if (after.DocumentRevision != before.DocumentRevision + 1 ||
                !peer.Authoring.ListNodes().Value.Any(row => row.Node == awning && row.Name == "Replaced marquee fixture"))
                throw new InvalidOperationException("Same-GUID replacement did not settle.");
        });
        await NameUiWait(() => !probe.IsHierarchyObservationCurrent(replacementIntent!.Lifetime, replacementIntent.Observation),
            "Worker sees the replacement while the old UI reply is held");
        await NameUiWait(() =>
        {
            DrainUi();
            return complete;
        }, "old response settles after same-GUID replacement");
        Verify("the old Worker result rejects a replacement with the same GUID", !received &&
            refusal?.Contains("changed", StringComparison.Ordinal) == true, refusal ?? "");




    }
}
