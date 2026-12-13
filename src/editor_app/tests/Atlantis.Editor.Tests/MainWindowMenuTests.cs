using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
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
    private static int RunMenuUi(string runtime, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new MenuUiApplication(runtime, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("Windows menu test host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class MenuUiApplication(string runtime, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var options = new EditorOptions(runtime, "bistro")
            {
                SavedSceneCheckout = Environment.GetEnvironmentVariable("ATLANTIS_0155_CHECKOUT"),
                SavedSceneCMake = Environment.GetEnvironmentVariable("ATLANTIS_0155_CMAKE"),
                SavedSceneAppHost = Environment.ProcessPath,
                AllowSceneSaveAs = Environment.GetEnvironmentVariable("ATLANTIS_0155_STAGE") == "commands",
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            };
            var window = new MainWindow(options)
            {
                Title = "Atlantis Editor - Bistro menu verification",
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckMenuUi(window, evidence, checks); }
                catch (Exception e)
                {
                    checks.Add(new("Native menu verification completes", false, e.ToString()));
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

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(MenuScreenPoint point);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct MenuScreenPoint(int X, int Y);

    private static async Task CheckMenuUi(MainWindow window, string evidence, List<NameUiCheck> checks)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        Control Find(string label) => window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == label);
        void Verify(string description, bool value, string details = "")
        {
            checks.Add(new(description, value, details));
            Console.WriteLine(description + " " + details);
            if (!value) throw new InvalidOperationException(description + " " + details);
        }
        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        var selected = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Any(row => row.Node == selected),
            "Bistro hierarchy and native Runtime", 150);
        nint hwnd = window.TryGetPlatformHandle()!.Handle;
        uint dpi = GetDpiForWindow(hwnd);
        uint expected = uint.Parse(Environment.GetEnvironmentVariable("ATLANTIS_0155_DPI") ?? "96");
        Verify("real requested Windows scaling", dpi == expected && Math.Abs(window.RenderScaling - dpi / 96.0) < 0.001, dpi.ToString());
        var runtime = Field<RuntimeProcess>("_runtime");
        using var peer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));
        var viewport = host.Window!;
        var menuTriggers = Field<Button[]>("_mainMenuTriggers");
        Verify("main menu order matches the selected design", menuTriggers.Select(AutomationProperties.GetName)
            .SequenceEqual(new[] { "File", "Edit", "Scene", "View", "Window" }));
        var tabs = Field<TabControl>("_assetTabs");
        tabs.SelectedIndex = 1;
        await NameUiWait(() => Field<AssetBrowser>("_assetBrowser").State == "Ready", "Bistro catalog ready");
        tabs.SelectedIndex = 0;
        async Task<(ulong Generation, ulong? Revision, string? Receipt)> ReadSession() => await Task.Run(() =>
        {
            var status = peer.Authoring.ApplyStatus().Value;
            return (peer.Control.Status().SceneGeneration, status?.CurrentDocumentRevision, status?.Request?.Receipt.Id.ToString());
        });
        string stage = Environment.GetEnvironmentVariable("ATLANTIS_0155_STAGE") ?? "overlap";
        bool screenshot = Environment.GetEnvironmentVariable("ATLANTIS_0155_CAPTURE") == "1";

        static PixelPoint Center(Control control) => control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
        Task Tap(Control control) => TapPixel(Center(control));

        static async Task TapPixel(PixelPoint p)
        {
            if (!SetCursorPos(p.X, p.Y)) throw new InvalidOperationException("Native pointer unavailable.");
            await Task.Delay(65);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(65);
            mouse_event(4, 0, 0, 0, 0);
        }

        static async Task Press(byte value)
        {
            uint flags = value is >= 0x25 and <= 0x28 ? 1u : 0u;
            keybd_event(value, 0, flags, 0);
            await Task.Delay(50);
            keybd_event(value, 0, flags | 2, 0);
        }

        async Task Capture(string name)
        {
            if (!screenshot) return;
            var file = Path.Combine(evidence, name);
            File.WriteAllText(file + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(file + ".done"), "native capture " + name, 100);
        }

        foreach (var profile in new[] { (Name: "standard", Width: 1400, Height: 860, Menu: "Window", W: 768, H: 432),
            (Name: "compact", Width: 1060, Height: 700, Menu: "More", W: 544, H: 306) })
        {
            window.Width = profile.Width;
            window.Height = profile.Height;
            window.Activate();
            await Task.Delay(250);
            // Avalonia can round a non-client edge by one native pixel when the
            // window is first created at 144 DPI. Use the actual client readback.
            for (int correction = 0; correction < 3; ++correction)
            {
                double deltaWidth = profile.Width - window.ClientSize.Width;
                double deltaHeight = profile.Height - window.ClientSize.Height;
                if (Math.Abs(deltaWidth) < 0.1 && Math.Abs(deltaHeight) < 0.1) break;
                window.Width += deltaWidth;
                window.Height += deltaHeight;
                await Task.Delay(250);
            }
            Verify(profile.Name + " has the specified physical client extent",
                Math.Round(window.ClientSize.Width * dpi / 96) == profile.Width * dpi / 96 &&
                Math.Round(window.ClientSize.Height * dpi / 96) == profile.Height * dpi / 96, window.ClientSize.ToString());
            await NameUiWait(() => GetForegroundWindow() == hwnd, "foreground Editor for native input");
            var view = BistroReferenceView.Terrace.Observation with
            {
                Extent = new((uint)(profile.W * dpi / 96), (uint)(profile.H * dpi / 96)),
            };
            if (stage != "overlap")
            {
                var startView = typeof(MainWindow).GetMethod("StartFixedView", instance)!;
                Verify(profile.Name + " terrace view admitted", startView.Invoke(window, [view, null, null]) is true);
                await NameUiWait(() => typeof(MainWindow).GetField("_bistroReady", instance)!.GetValue(window) is true && viewport.Width == view.Extent.Width &&
                    viewport.Height == view.Extent.Height, "settled fixed terrace");
            }
            typeof(MainWindow).GetMethod("SetSelection", instance)!.Invoke(window, [selected, true]);
            var inspector = Field<StackPanel>("_inspectorPanel");
            TextBox? input = null;
            await NameUiWait(() => (input = inspector.GetVisualDescendants().OfType<TextBox>()
                .SingleOrDefault(box => AutomationProperties.GetName(box) == "Position, X Y Z")) is not null &&
                Field<InspectorSnapshot>("_inspectorShown").Subject == selected, "Position is visible for the awning");
            var position = input!;
            position.BringIntoView();
            position.Focus();
            position.SelectAll();
            await Task.Delay(250);
            Verify(profile.Name + " fixture has exact subject and focused Position", position.IsFocused && selection.Node == selected);
            await Capture(profile.Name + "-closed");
            var shell = (Grid)window.Content!;
            double topRows = shell.Children[0].Bounds.Height + shell.Children[1].Bounds.Height;
            Verify(profile.Name + " top rows use the approved 78 DIP budget", Math.Abs(topRows - 78) < 1.5, topRows.ToString());
            var transport = Field<Button>("_pause").GetVisualAncestors().OfType<Border>().First();
            var center = transport.TranslatePoint(new Point(transport.Bounds.Width / 2, 0), window);
            Verify(profile.Name + " playback is centered on the full client",
                center is { } midpoint && Math.Abs(midpoint.X - window.ClientSize.Width / 2) < 1.5);
            if (position.IsReadOnly) throw new InvalidOperationException("Bistro Position is not editable in this fixture.");
            position.Text = "0.25 0 0";
            position.SelectionStart = 1;
            position.SelectionEnd = 4;
            await Task.Delay(150);
            var beforeDraft = (position.Text, position.CaretIndex, position.SelectionStart, position.SelectionEnd);
            var beforeSession = await ReadSession();
            var beforeHistory = (Field<Button>("_undo").IsEnabled, Field<Button>("_redo").IsEnabled);
            var trigger = (Button)Find(profile.Menu);
            var popup = (Flyout)trigger.Flyout!;
            var panel = (Panel)popup.Content!;
            int forwardedReleases = 0;
            void CountRelease(ViewportPointerEvent e)
            {
                if (e.Kind == ViewportPointer.LeftUp) ++forwardedReleases;
            }
            viewport.Pointer += CountRelease;
            var bounds = viewport.ScreenRect();
            await Tap(trigger);
            await NameUiWait(() => popup.IsOpen && panel.IsEffectivelyVisible && panel.IsKeyboardFocusWithin, "mouse opened native popup");
            var root = TopLevel.GetTopLevel(panel);
            Verify(profile.Name + " uses a distinct native popup", root?.TryGetPlatformHandle()?.Handle is nint popupHwnd &&
                popupHwnd != 0 && popupHwnd != hwnd && viewport.RuntimeChildIsHosted() && viewport.ScreenRect() == bounds);
            var positionTopLeft = position.PointToScreen(default);
            var positionBottomRight = position.PointToScreen(new Point(position.Bounds.Width, position.Bounds.Height));
            var popupTopLeft = panel.PointToScreen(default);
            var popupBottomRight = panel.PointToScreen(new Point(panel.Bounds.Width, panel.Bounds.Height));
            Verify(profile.Name + " leaves Position visible while open", popupBottomRight.X <= positionTopLeft.X ||
                popupTopLeft.X >= positionBottomRight.X || popupBottomRight.Y <= positionTopLeft.Y ||
                popupTopLeft.Y >= positionBottomRight.Y);
            await Task.Delay(250);
            var first = panel.Children.SingleOrDefault(item => item.IsKeyboardFocusWithin);
            await Press(0x28);
            await NameUiWait(() => panel.Children.Any(item => !ReferenceEquals(first, item) && item.IsKeyboardFocusWithin),
                "native Down navigates the popup");
            if (stage != "overlap")
            {
                var usable = Field<Grid>("_bistroViewportArea").Bounds.Size;
                var metadata = new
                {
                    scale = window.RenderScaling, dpi, client = new { width = window.ClientSize.Width, height = window.ClientSize.Height },
                    viewport = new { bounds.Left, bounds.Top, bounds.Width, bounds.Height },
                    usableViewportDip = new { usable.Width, usable.Height }, topRows,
                    selected = selected.ToString(), pose = view.Pose(),
                    focus = new { origin = AutomationProperties.GetName(position), draft = position.Text, originFocusedWhileOpen = position.IsFocused,
                        menuItem = panel.Children.FirstOrDefault(item => item.IsKeyboardFocusWithin)?.ToString(),
                        positionTopLeft, positionBottomRight, popupTopLeft, popupBottomRight },
                };
                File.WriteAllText(Path.Combine(evidence, profile.Name + ".json"),
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            }
            await Capture(profile.Name + "-open");
            await Press(0x1b);
            await NameUiWait(() => !popup.IsOpen && position.IsFocused, "native Esc restored the original Position focus");
            var afterSession = await ReadSession();
            Verify(profile.Name + " Esc keeps text, caret, selection, history and projection",
                beforeDraft == (position.Text, position.CaretIndex, position.SelectionStart, position.SelectionEnd) &&
                beforeHistory == (Field<Button>("_undo").IsEnabled, Field<Button>("_redo").IsEnabled) &&
                beforeSession == afterSession && selection.Node == selected);

            if (stage != "overlap")
            {
                if (profile.Menu == "Window")
                {
                    await Press(0xa4);
                    await NameUiWait(() => menuTriggers[0].IsFocused, "bare Alt reaches File from Position", 8);
                    await Press(0x25);
                    await NameUiWait(() => trigger.IsFocused, "Left wraps from File to Window", 8);
                    await Press(0x28);
                }
                else
                {
                    trigger.Focus(NavigationMethod.Tab);
                    await Press(0x0d);
                }
                await NameUiWait(() => popup.IsOpen && panel.IsKeyboardFocusWithin, "native keyboard opened the menu", 8);
                await Press(0x1b);
                await NameUiWait(() => !popup.IsOpen &&
                    (profile.Menu == "Window" ? position.IsFocused : trigger.IsFocused), "keyboard Esc restores the invocation focus", 8);
                Verify(profile.Name + " supports independent mouse and native keyboard routes", position.Text == beforeDraft.Text);

                position.Focus();
                await Tap(trigger);
                await NameUiWait(() => popup.IsOpen && panel.IsKeyboardFocusWithin, "menu opened for further native checks");
                if (profile.Menu == "Window")
                {
                    Verify("Reset layout retains its active-draft guard",
                        !Field<Button>("_resetWorkspaceLayout").IsEffectivelyEnabled);
                    await Tap(position);
                    await NameUiWait(() => !popup.IsOpen && position.IsFocused, "outside click dismissed the main menu");
                }
                else
                {
                    var direction = Field<ComboBox>("_viewDirection");
                    await Tap(direction);
                    await NameUiWait(() => direction.IsDropDownOpen, "nested direction options opened");
                    await Press(0x1b);
                    await NameUiWait(() => !direction.IsDropDownOpen && popup.IsOpen, "first Escape dismisses only the nested choice");
                    window.Width = 1400;
                    await NameUiWait(() => !popup.IsOpen && position.IsFocused, "responsive reflow dismisses the popup with its prior focus");

                    window.Width = profile.Width;
                    await NameUiWait(() => TopLevel.GetTopLevel(trigger) == window, "compact command returns");
                    trigger.Focus(NavigationMethod.Tab);
                    await Press(0x0d);
                    await NameUiWait(() => popup.IsOpen, "keyboard focus is owned by compact menu");
                    window.Width = 1400;
                    await NameUiWait(() => !popup.IsOpen && window.GetVisualDescendants().OfType<Button>().Any(button =>
                        AutomationProperties.GetName(button) == "Viewport View" && button.IsFocused),
                        "reflow returns focus to a visible replacement command");
                }
                Verify(profile.Name + " dismissal retains the document and the draft", position.Text == beforeDraft.Text &&
                    await ReadSession() == beforeSession);
            }

            if (stage == "overlap")
            {
                await Tap(trigger);
                await NameUiWait(() => popup.IsOpen && panel.IsKeyboardFocusWithin, "popup reopened for click-through guard");
                var action = profile.Menu == "More" ? (Control)Field<ToggleButton>("_viewportGuides") :
                    panel.Children.OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Diagnostics");
                PixelPoint centerPoint = Center(action);
                PixelPoint point = new(centerPoint.X, Math.Max(centerPoint.Y, bounds.Top + 2));
                var actionEnd = action.PointToScreen(new Point(action.Bounds.Width, action.Bounds.Height));
                var hit = WindowFromPoint(new(point.X, point.Y));
                Verify(profile.Name + " command overlaps the actual Runtime child",
                    point.X >= bounds.Left && point.X < bounds.Left + bounds.Width &&
                    point.Y >= bounds.Top && point.Y < bounds.Top + bounds.Height && point.Y < actionEnd.Y &&
                    hit != viewport.RuntimeChild && hit != viewport.Handle,
                    $"point={point}, drawable={bounds}, hit HWND={hit:X}");
                var changed = profile.Menu == "More" ? Field<ToggleButton>("_viewportGuides").IsChecked : Diagnostics().IsChecked;
                await TapPixel(point);
                await NameUiWait(() => (profile.Menu == "More" ? Field<ToggleButton>("_viewportGuides").IsChecked : Diagnostics().IsChecked) != changed,
                    "native pointer reached the real control over the Runtime");
                Verify(profile.Name + " popup click did not send a release to the child",
                    selection.Node == selected && forwardedReleases == 0);
                if (popup.IsOpen)
                {
                    await Press(0x1b);
                    await NameUiWait(() => !popup.IsOpen, "popup dismissed after the native action");
                }
                if (profile.Menu == "Window") Diagnostics().IsChecked = changed;
                else Field<ToggleButton>("_viewportGuides").IsChecked = changed;
            }
            viewport.Pointer -= CountRelease;
            position.Focus();
            await Press(0x1b);
            await NameUiWait(() => position.Text != beforeDraft.Text, "ordinary Escape cancels the field draft after menu closes");

            ToggleButton Diagnostics() => window.GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => Equals(button.Content, "Diagnostics"));
        }

        if (stage == "overlap") return;
        var file = menuTriggers[0];
        await Tap(file);
        var filePopup = (Flyout)file.Flyout!;
        var fileItems = (Panel)filePopup.Content!;
        await NameUiWait(() => filePopup.IsOpen && fileItems.IsKeyboardFocusWithin, "File command state displayed");
        Button MenuButton(Panel body, string name) => body.Children.OfType<Button>()
            .Single(item => AutomationProperties.GetName(item) == name);
        Verify("File uses existing authorization and imported-scene guards",
            MenuButton(fileItems, "New scene").IsEffectivelyEnabled == (stage == "commands") &&
            !MenuButton(fileItems, "Save As…").IsEffectivelyEnabled);
        if (tabs.ItemCount == 3)
        {
            await Tap(MenuButton(fileItems, "Saved Scenes"));
            await NameUiWait(() => !filePopup.IsOpen && tabs.SelectedIndex == 2, "File opens the existing Saved Scenes tab");
            var store = new WorkspaceLayoutStore(evidence);
            Verify("explicit authorized tab choice follows the workspace preference contract",
                store.Read().Tab == WorkspaceTab.SavedScenes);
            tabs.SelectedIndex = 0;
        }
        else
        {
            Verify("menu cannot grant Saved Scenes access", !MenuButton(fileItems, "Saved Scenes").IsEffectivelyEnabled);
            await Press(0x1b);
        }

        var edit = menuTriggers[1];
        await Tap(edit);
        var editPopup = (Flyout)edit.Flyout!;
        var editItems = (Panel)editPopup.Content!;
        await NameUiWait(() => editPopup.IsOpen, "Edit command state displayed");
        Verify("Undo, Redo, Duplicate and Delete match their existing button guards",
            MenuButton(editItems, "Undo").IsEffectivelyEnabled == Field<Button>("_undo").IsEffectivelyEnabled &&
            MenuButton(editItems, "Redo").IsEffectivelyEnabled == Field<Button>("_redo").IsEffectivelyEnabled &&
            MenuButton(editItems, "Duplicate").IsEffectivelyEnabled == Field<Button>("_duplicate").IsEffectivelyEnabled &&
            MenuButton(editItems, "Delete").IsEffectivelyEnabled == Field<Button>("_destroy").IsEffectivelyEnabled);
        await Press(0x1b);
        await NameUiWait(() => !editPopup.IsOpen, "Escape closed Edit");

        if (stage != "commands") return;
        async Task<Panel> Open(Button button)
        {
            await Tap(button);
            var flyout = (Flyout)button.Flyout!;
            await NameUiWait(() => flyout.IsOpen, "opens " + AutomationProperties.GetName(button));
            return (Panel)flyout.Content!;
        }

        var prior = await ReadSession();
        await Tap(MenuButton(await Open(file), "New scene"));
        await NameUiWait(() => Field<TextBox>("_newSceneName").IsFocused, "File reveals and focuses the existing scene form");
        Verify("opening the authorized New scene form does not submit a write", await ReadSession() == prior);
        await Tap(MenuButton(await Open(menuTriggers[2]), "Create node"));
        var presets = (MenuFlyout)Field<Button>("_create").Flyout!;
        await NameUiWait(() => presets.IsOpen, "Scene opens the existing guarded preset menu");
        await Press(0x1b);
        await NameUiWait(() => !presets.IsOpen, "closes existing preset menu");
        Verify("opening the Scene preset menu does not create a node", await ReadSession() == prior);

        var inspectorPanel = Field<StackPanel>("_inspectorPanel");
        TextBox Position() => inspectorPanel.GetVisualDescendants().OfType<TextBox>().Single(box =>
            AutomationProperties.GetName(box) == "Position, X Y Z");
        var field = Position();
        string original = field.Text!;
        const string editedVector = "0.125 0 0";
        field.Focus();
        field.Text = editedVector;
        await Press(0x0d);
        await NameUiWait(async () => Field<Button>("_undo").IsEnabled && (await ReadSession()).Revision == prior.Revision + 1,
            "single Position edit is accepted");
        await Tap(MenuButton(await Open(edit), "Undo"));
        await NameUiWait(async () => Field<Button>("_redo").IsEnabled && Position().Text == original &&
            (await ReadSession()).Revision == prior.Revision + 2, "one Edit Undo restores the field");
        await Tap(MenuButton(await Open(edit), "Redo"));
        await NameUiWait(async () => Field<Button>("_undo").IsEnabled && Position().Text == editedVector &&
            (await ReadSession()).Revision == prior.Revision + 3, "one Edit Redo restores the edit");
        Verify("Edit Undo and Redo each dispatch exactly one guarded authoring operation", selection.Node == selected);
        await Tap(MenuButton(await Open(edit), "Undo"));
        await NameUiWait(async () => Position().Text == original && (await ReadSession()).Revision == prior.Revision + 4,
            "verification leaves the Bistro document at its original value");

        var restored = await ReadSession();
        await Tap(MenuButton(await Open(file), "Save"));
        await NameUiWait(() => Field<TextBlock>("_editLine").Text?.Contains("imported", StringComparison.OrdinalIgnoreCase) == true,
            "File Save reports the existing imported-scene refusal");
        Verify("File Save reuses the protected Save route", (await ReadSession()).Revision == restored.Revision);

        var cameraIntent = typeof(MainWindow).GetField("_viewportCameraIntent", instance)!;
        long beforeCamera = (long)cameraIntent.GetValue(window)!;
        await Tap(MenuButton(await Open(menuTriggers[3]), "Scene camera"));
        await NameUiWait(() => (long)cameraIntent.GetValue(window)! > beforeCamera, "View dispatches the Scene camera action");
        Verify("the View command issues one camera intent", (long)cameraIntent.GetValue(window)! == beforeCamera + 1);

        var oldField = Position();
        oldField.Focus();
        oldField.Text = "0.25 0 0";
        var staleAssets = MenuButton(await Open(menuTriggers[4]), "Assets");
        Verify("the disposable imported source can reopen via the shared client",
            await Task.Run(() => peer.Authoring.Open()) is null);
        var windowPopup = (Flyout)menuTriggers[4].Flyout!;
        await NameUiWait(() => !windowPopup.IsOpen && selection.Node is null && TopLevel.GetTopLevel(oldField) is null,
            "document reopen retires the menu and its original focus target");
        staleAssets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Verify("a retired menu action cannot move to another tab", tabs.SelectedIndex == 0);
    }
}
