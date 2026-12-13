using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void EditorShortcutsChecks()
    {
        var idle = new EditorShortcutContext(
            PlaytestActive: false,
            ModalOrLeaveActive: false,
            MenuOpen: false,
            TextInputFocused: false,
            ActiveEditGesture: false,
            FlyNavigationActive: false);

        // Core single-key and Ctrl chord bindings in idle state.
        Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.GizmoMove, "W -> GizmoMove");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.E, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.GizmoRotate, "E -> GizmoRotate");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.R, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.GizmoScale, "R -> GizmoScale");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.X, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.ToggleGizmoSpace, "X -> ToggleGizmoSpace");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.V, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.ToggleGizmoSnap, "V -> ToggleGizmoSnap");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.F, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.FocusSelection, "F -> FocusSelection");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Delete, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.Delete, "Delete -> Delete");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.F2, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.Rename, "F2 -> Rename");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Escape, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.Cancel, "Escape -> Cancel");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.S, EditorShortcutModifiers.Control, idle) == EditorShortcutCommand.Save, "Ctrl+S -> Save");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.D, EditorShortcutModifiers.Control, idle) == EditorShortcutCommand.Duplicate, "Ctrl+D -> Duplicate");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Z, EditorShortcutModifiers.Control, idle) == EditorShortcutCommand.Undo, "Ctrl+Z -> Undo");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Y, EditorShortcutModifiers.Control, idle) == EditorShortcutCommand.Redo, "Ctrl+Y -> Redo");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Z, EditorShortcutModifiers.Control | EditorShortcutModifiers.Shift, idle) == EditorShortcutCommand.Redo, "Ctrl+Shift+Z -> Redo");

        // Unmapped / stray modifiers return None.
        Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.Alt, idle) == EditorShortcutCommand.None, "Alt+W ignored");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.S, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.None, "bare S ignored");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.D, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.None, "bare D ignored");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.Shift, idle) == EditorShortcutCommand.None, "Shift+W ignored");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Y, EditorShortcutModifiers.Control | EditorShortcutModifiers.Shift, idle) == EditorShortcutCommand.None, "Ctrl+Shift+Y ignored");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.D, EditorShortcutModifiers.Control | EditorShortcutModifiers.Shift, idle) == EditorShortcutCommand.None, "Ctrl+Shift+D ignored");

        // Fly navigation suppresses all single-key tool shortcuts (W/E/R/X/V/F/Delete/F2) while allowing Escape.
        var flying = idle with { FlyNavigationActive = true };
        foreach (EditorShortcutKey key in new[]
        {
            EditorShortcutKey.W, EditorShortcutKey.E, EditorShortcutKey.R, EditorShortcutKey.X,
            EditorShortcutKey.V, EditorShortcutKey.F, EditorShortcutKey.Delete, EditorShortcutKey.F2,
        })
        {
            Check(EditorShortcuts.Resolve(key, EditorShortcutModifiers.None, flying) == EditorShortcutCommand.None,
                "Fly suppresses single-key " + key);
        }
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Escape, EditorShortcutModifiers.None, flying) == EditorShortcutCommand.Cancel,
            "Escape still cancels during Fly");

        // TextBox focus blocks single keys, Escape, Undo/Redo, and Duplicate, while allowing Ctrl+S through draft protection.
        var textFocused = idle with { TextInputFocused = true };
        Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.None, textFocused) == EditorShortcutCommand.None, "TextBox blocks W");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Delete, EditorShortcutModifiers.None, textFocused) == EditorShortcutCommand.None, "TextBox blocks Delete");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.F2, EditorShortcutModifiers.None, textFocused) == EditorShortcutCommand.None, "TextBox blocks F2");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Escape, EditorShortcutModifiers.None, textFocused) == EditorShortcutCommand.None, "TextBox keeps Escape");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Z, EditorShortcutModifiers.Control, textFocused) == EditorShortcutCommand.None, "TextBox keeps Ctrl+Z");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.D, EditorShortcutModifiers.Control, textFocused) == EditorShortcutCommand.None, "TextBox keeps Ctrl+D");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.S, EditorShortcutModifiers.Control, textFocused) == EditorShortcutCommand.Save, "Ctrl+S still routes to Save guard from TextBox");

        // Active edit gesture blocks commands except Escape cancel.
        var gesturing = idle with { ActiveEditGesture = true };
        Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.None, gesturing) == EditorShortcutCommand.None, "Active gesture blocks W");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.S, EditorShortcutModifiers.Control, gesturing) == EditorShortcutCommand.None, "Active gesture blocks Ctrl+S");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Z, EditorShortcutModifiers.Control, gesturing) == EditorShortcutCommand.None, "Active gesture blocks Ctrl+Z");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.Escape, EditorShortcutModifiers.None, gesturing) == EditorShortcutCommand.Cancel, "Active gesture keeps Escape cancel");

        // Playtest, modal/leave, and open menus block everything.
        foreach (var blocked in new[]
        {
            idle with { PlaytestActive = true },
            idle with { ModalOrLeaveActive = true },
            idle with { MenuOpen = true },
        })
        {
            Check(EditorShortcuts.Resolve(EditorShortcutKey.W, EditorShortcutModifiers.None, blocked) == EditorShortcutCommand.None, "blocked state ignores W");
            Check(EditorShortcuts.Resolve(EditorShortcutKey.S, EditorShortcutModifiers.Control, blocked) == EditorShortcutCommand.None, "blocked state ignores Ctrl+S");
            Check(EditorShortcuts.Resolve(EditorShortcutKey.Escape, EditorShortcutModifiers.None, blocked) == EditorShortcutCommand.None, "blocked state ignores Escape");
        }

        // Win32 virtual key and fly-key mapping checks.
        Check(EditorShortcuts.FromWin32VirtualKey(0x57) == EditorShortcutKey.W &&
              EditorShortcuts.FromWin32VirtualKey(0x45) == EditorShortcutKey.E &&
              EditorShortcuts.FromWin32VirtualKey(0x52) == EditorShortcutKey.R &&
              EditorShortcuts.FromWin32VirtualKey(0x2E) == EditorShortcutKey.Delete &&
              EditorShortcuts.FromWin32VirtualKey(0x71) == EditorShortcutKey.F2 &&
              EditorShortcuts.FromWin32VirtualKey(0x1B) == EditorShortcutKey.Escape &&
              EditorShortcuts.FromWin32VirtualKey(0xA0) == EditorShortcutKey.Shift,
            "Win32 virtual keys map cleanly");
        Check(EditorShortcuts.ToFlyKey(EditorShortcutKey.W) == ViewportFlyKeys.Forward &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.S) == ViewportFlyKeys.Backward &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.A) == ViewportFlyKeys.Left &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.D) == ViewportFlyKeys.Right &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.E) == ViewportFlyKeys.Up &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.Q) == ViewportFlyKeys.Down &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.Shift) == ViewportFlyKeys.Fast &&
              EditorShortcuts.ToFlyKey(EditorShortcutKey.F) == ViewportFlyKeys.None,
            "fly key conversion matches WASD/QE/Shift");
    }

    private static int RunSceneEditing0186Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new SceneEditing0186Application(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("0186 native verification host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { scene, exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class SceneEditing0186Application(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var options = new EditorOptions(runtime, scene)
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            };
            var window = new MainWindow(options)
            {
                Title = "Atlantis Editor - 0186 Verification",
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await VerifySceneEditing0186(window, scene, checks); }
                catch (Exception e)
                {
                    checks.Add(new("0186 verification completes", false, e.ToString()));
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

    private static async Task VerifySceneEditing0186(MainWindow window, string scene, List<NameUiCheck> checks)
    {
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, priv)!.GetValue(window)!;
        object? Invoke(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, priv)!.Invoke(window, args);
        void Verify(string description, bool ok, string detail = "")
        {
            checks.Add(new(description, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + description + (detail.Length > 0 ? " (" + detail + ")" : ""));
            if (!ok) throw new InvalidOperationException(description + " " + detail);
        }

        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<bool>("_navigationReady") && Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0,
            "Runtime child hosted and scene hierarchy ready", 150);
        await Task.Delay(350);
        if (Field<Window?>("_recoveryWindow") is { } recoveryDialog)
        {
            recoveryDialog.Close(RecoveryChoice.Later);
            await NameUiWait(() => !Field<bool>("_recoveryDecision"), "SceneRecovery dialog dismissed", 20);
        }

        ViewportWindow viewport = host.Window!;
        var navSession = Field<ViewportNavigationSession>("_viewportNav");
        var onPointer = typeof(MainWindow).GetMethod("OnPointer", priv)!;
        var onWheel = typeof(MainWindow).GetMethod("OnWheel", priv)!;
        var onUiTick = typeof(MainWindow).GetMethod("OnUiTick", priv)!;
        void SendPointer(ViewportPointer kind, int x, int y, bool alt = false, bool shift = false, bool control = false) =>
            onPointer.Invoke(window, [new ViewportPointerEvent(kind, x, y, alt, shift, Stopwatch.GetTimestamp()) { Control = control }]);

        // --- R1: Full Edit-Mode Viewport Navigation ---
        var camBeforePan = Field<EditorCamera>("_camera").Copy();
        SendPointer(ViewportPointer.MiddleDown, 200, 200);
        SendPointer(ViewportPointer.Move, 260, 170);
        SendPointer(ViewportPointer.MiddleUp, 260, 170);
        var camAfterPan = Field<EditorCamera>("_camera").Copy();
        Verify("R1 Middle-drag pans eye and pivot parallel to view plane",
            Vector3.Distance(camBeforePan.Eye, camAfterPan.Eye) > 0.01f &&
            MathF.Abs(camBeforePan.Yaw - camAfterPan.Yaw) < 1e-5f &&
            MathF.Abs(camBeforePan.Pitch - camAfterPan.Pitch) < 1e-5f,
            $"eyeDelta={Vector3.Distance(camBeforePan.Eye, camAfterPan.Eye):F3}");

        var gizmoMode = Field<ComboBox>("_gizmoMode");
        var rows = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows");
        var renderableRows = rows.Where(r => r.ComponentKinds.Contains("Renderable", StringComparison.Ordinal)).ToList();
        Verify("scene has at least two renderable nodes for verification", renderableRows.Count >= 2, renderableRows.Count.ToString());
        Invoke("ApplySelection", renderableRows[0].Node, true, true);
        await NameUiWait(() => Field<InspectorSnapshot?>("_inspectorShown")?.Subject == renderableRows[0].Node &&
            gizmoMode.IsEnabled, "first renderable selected and gizmo enabled", 20);
        gizmoMode.SelectedIndex = 2; // Scale

        var camBeforeLook = Field<EditorCamera>("_camera").Copy();
        SendPointer(ViewportPointer.RightDown, 250, 250);
        Verify("R1 Plain Right-down enters Look+Fly", navSession.IsFlyActive,
            $"gesture={navSession.ActiveGesture}, capture={viewport.HasNavigationCapture}, marquee={Field<bool>("_marqueeArmed")}, leave={Field<bool>("_leaveInProgress")}, rec={Field<bool>("_recoveryDecision")}, gizmo={Field<object?>("_gizmoGrab") is not null}, group={Field<object?>("_groupGrab") is not null}");
        SendPointer(ViewportPointer.Move, 290, 230);
        var camAfterLook = Field<EditorCamera>("_camera").Copy();
        Verify("R1 Right-drag rotates Look about eye without moving eye",
            Vector3.Distance(camBeforeLook.Eye, camAfterLook.Eye) < 1e-5f &&
            MathF.Abs(camBeforeLook.Yaw - camAfterLook.Yaw) > 0.05f &&
            MathF.Abs(camBeforeLook.Pitch - camAfterLook.Pitch) > 0.05f);

        // Wheel during Right-hold scales fly speed and displays feedback.
        float speedBefore = Field<EditorCamera>("_camera").FlySpeed;
        onWheel.Invoke(window, [120, Stopwatch.GetTimestamp()]);
        float speedAfter = Field<EditorCamera>("_camera").FlySpeed;
        string flyFeedback = Field<TextBlock>("_viewportNavFeedback").Text ?? "";
        Verify("R1 Wheel during Right-hold scales FlySpeed and updates feedback",
            speedAfter > speedBefore && flyFeedback.Contains("Fly speed", StringComparison.Ordinal),
            $"speed={speedBefore:F2}->{speedAfter:F2}, feedback='{flyFeedback}'");

        // Hold W while flying; check Fly moves eye forward and gizmoMode stays Scale (2).
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, KeyModifiers = KeyModifiers.None });
        Verify("R1/R2 W during Fly sets Forward key and does NOT switch gizmo from Scale to Move",
            (navSession.HeldFlyKeys & ViewportFlyKeys.Forward) != 0 && gizmoMode.SelectedIndex == 2,
            $"isFly={navSession.IsFlyActive}, held={navSession.HeldFlyKeys}, mode={gizmoMode.SelectedIndex}");
        var eyeBeforeFly = Field<EditorCamera>("_camera").Eye;
        await Task.Delay(35);
        onUiTick.Invoke(window, []);
        var eyeAfterFly = Field<EditorCamera>("_camera").Eye;
        Verify("R1 Fly tick advances camera eye forward", Vector3.Distance(eyeBeforeFly, eyeAfterFly) > 0.01f,
            $"moved={Vector3.Distance(eyeBeforeFly, eyeAfterFly):F3}");
        SendPointer(ViewportPointer.RightUp, 290, 230);
        Verify("R1 Right-up ends Fly and clears held fly keys", !navSession.IsFlyActive && navSession.HeldFlyKeys == ViewportFlyKeys.None);

        // Alt+Right DollyDrag cancels _menuAltPressed.
        typeof(MainWindow).GetField("_menuAltPressed", priv)!.SetValue(window, true);
        float pivotBeforeDolly = Field<EditorCamera>("_camera").PivotDistance;
        SendPointer(ViewportPointer.RightDown, 200, 200, alt: true);
        Verify("R1 Alt+Right cancels bare-Alt menu flag and starts AltRightDolly",
            !Field<bool>("_menuAltPressed") && navSession.ActiveGesture == ViewportGestureKind.AltRightDolly);
        SendPointer(ViewportPointer.Move, 200, 240, alt: true);
        SendPointer(ViewportPointer.RightUp, 200, 240, alt: true);
        Verify("R1 Alt+Right drag changes PivotDistance",
            MathF.Abs(Field<EditorCamera>("_camera").PivotDistance - pivotBeforeDolly) > 0.05f);

        // --- R2: Unified Scene-Editing Shortcuts & Edit Menu ---
        window.Focus();
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W });
        Verify("R2 W switches gizmo to Move", gizmoMode.SelectedIndex == 0);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E });
        Verify("R2 E switches gizmo to Rotate", gizmoMode.SelectedIndex == 1);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.R });
        Verify("R2 R switches gizmo to Scale", gizmoMode.SelectedIndex == 2);
        // Also verify Win32 ViewportWindow.Key forwarding switches gizmo mode cleanly.
        var viewportKeyField = typeof(ViewportWindow).GetField("Key", priv)!;
        var viewportKey = (Action<int, bool, long>?)viewportKeyField.GetValue(viewport);
        Verify("R2 ViewportWindow.Key handler is subscribed", viewportKey is not null);
        viewportKey!(0x57, true, Stopwatch.GetTimestamp()); // VK 'W'
        Verify("R2 ViewportWindow.Key W switches gizmo to Move", gizmoMode.SelectedIndex == 0);
        viewportKey(0x52, true, Stopwatch.GetTimestamp()); // VK 'R'
        Verify("R2 ViewportWindow.Key R switches gizmo to Scale", gizmoMode.SelectedIndex == 2);
        var gizmoSpace = Field<ComboBox>("_gizmoSpace");
        int spaceBefore = gizmoSpace.SelectedIndex;
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.X });
        Verify("R2 X toggles World/Local gizmo space", gizmoSpace.SelectedIndex != spaceBefore);
        var gizmoSnap = Field<CheckBox>("_gizmoSnap");
        bool? snapBefore = gizmoSnap.IsChecked;
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.V });
        Verify("R2 V toggles Snap", gizmoSnap.IsChecked != snapBefore);
        long camIntentBeforeF = Field<long>("_viewportCameraIntent");
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F });
        Verify("R2 F triggers Focus Selection", Field<long>("_viewportCameraIntent") > camIntentBeforeF);
        await NameUiWait(() => !Field<bool>("_navigationPending") && Field<bool>("_navigationReady"), "focus settles", 20);

        // F2 focuses _nameBox on single selection; TextBox focus blocks W/E/R; clicking viewport clears clean TextBox focus.
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F2 });
        var nameBox = Field<TextBox?>("_nameBox");
        Verify("R2 F2 focuses Inspector _nameBox", nameBox is not null && nameBox.IsFocused);
        int modeBeforeTextW = gizmoMode.SelectedIndex;
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W });
        Verify("R2 W does not switch gizmo while TextBox is focused", gizmoMode.SelectedIndex == modeBeforeTextW);
        SendPointer(ViewportPointer.MiddleDown, 200, 200);
        SendPointer(ViewportPointer.MiddleUp, 200, 200);
        Verify("R1/R2 Clicking viewport clears clean TextBox focus", !nameBox!.IsFocused);

        // Viewport tooltips and Edit menu Duplicate/Delete presence.
        var editTrigger = Field<Button[]>("_mainMenuTriggers")[1];
        var editPanel = (Panel)((Flyout)editTrigger.Flyout!).Content!;
        bool hasDup = editPanel.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Duplicate");
        bool hasDel = editPanel.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Delete");
        Verify("R2 Edit menu exposes Duplicate and Delete routes", hasDup && hasDel);
        Verify("R2 Viewport tooltips include shortcut hints",
            (ToolTip.GetTip(Field<Button>("_modeMove"))?.ToString()?.Contains("(W)") == true) &&
            (ToolTip.GetTip(Field<Button>("_modeRotate"))?.ToString()?.Contains("(E)") == true) &&
            (ToolTip.GetTip(Field<Button>("_modeScale"))?.ToString()?.Contains("(R)") == true) &&
            (ToolTip.GetTip(Field<ToggleButton>("_snapToggle"))?.ToString()?.Contains("(V)") == true) &&
            (ToolTip.GetTip(Field<Button>("_focusSelection"))?.ToString()?.Contains("(F)") == true));

        // On writable scenes (non-bistro), verify Ctrl+D -> Delete -> Ctrl+Z -> Ctrl+Y -> Ctrl+Z -> Ctrl+Shift+Z -> clean Undo.
        if (scene != "bistro")
        {
            var dupButton = Field<Button>("_duplicate");
            Verify("R2 Duplicate button is enabled on writable selection", dupButton.IsEffectivelyEnabled,
                $"enabled={dupButton.IsEnabled}, tip={ToolTip.GetTip(dupButton)}, focused={window.FocusManager?.GetFocusedElement()?.GetType().Name ?? "null"}");
            int countBefore = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count;
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.D, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > countBefore &&
                !Field<bool>("_duplicating"), "Ctrl+D duplicates selected subtree", 20);
            int countAfterDup = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count;
            Verify("R2 Ctrl+D duplicated node", countAfterDup > countBefore, $"{countBefore}->{countAfterDup}");

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore,
                "Delete destroys duplicated subtree", 20);
            Verify("R2 Delete destroyed duplicated node", Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore);

            // Undo / Redo round-trip (Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z), waiting for HistoryChanged to enable Undo/Redo.
            var undoBtn = Field<Button>("_undo");
            var redoBtn = Field<Button>("_redo");
            await NameUiWait(() => undoBtn.IsEffectivelyEnabled, "Undo becomes enabled after Delete", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countAfterDup &&
                redoBtn.IsEffectivelyEnabled, "Ctrl+Z undid Delete and enabled Redo", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Y, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore &&
                undoBtn.IsEffectivelyEnabled, "Ctrl+Y redid Delete and enabled Undo", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countAfterDup &&
                redoBtn.IsEffectivelyEnabled, "Ctrl+Z undid Delete again", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore, "Ctrl+Shift+Z redid Delete", 20);
            Verify("R2 Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z round-trip cleanly", Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore);
        }

        // --- R3: Viewport Ctrl+Click Multi-Selection ---
        var onPicked = typeof(MainWindow).GetMethod("OnPicked", priv)!;
        ulong NextPick(bool toggle, EntityGuid? hit)
        {
            var pickField = typeof(MainWindow).GetField("_pickRequest", priv)!;
            ulong req = (ulong)pickField.GetValue(window)! + 1;
            pickField.SetValue(window, req);
            var ray = new PickRay(Vector3.Zero, -Vector3.UnitZ);
            var result = hit is EntityGuid id
                ? new RaycastResult(new RayHit(id, 5f), null)
                : new RaycastResult(null, null);
            onPicked.Invoke(window, [new PickResult(result, ray, 1.0)
            {
                Request = req,
                Toggle = toggle,
                SelectionGeneration = selection.Generation,
            }]);
            return req;
        }

        NextPick(toggle: false, renderableRows[0].Node);
        Verify("R3 Plain viewport pick selects first node", selection.Nodes.SequenceEqual([renderableRows[0].Node]));
        NextPick(toggle: true, renderableRows[1].Node);
        Verify("R3 Ctrl+pick adds second node into multi-selection",
            selection.Nodes.SequenceEqual([renderableRows[0].Node, renderableRows[1].Node]));
        NextPick(toggle: true, null);
        Verify("R3 Ctrl+pick miss preserves multi-selection",
            selection.Nodes.SequenceEqual([renderableRows[0].Node, renderableRows[1].Node]));
        NextPick(toggle: true, renderableRows[0].Node);
        Verify("R3 Ctrl+pick on selected node toggles it off",
            selection.Nodes.SequenceEqual([renderableRows[1].Node]));
        NextPick(toggle: false, null);
        Verify("R3 Plain pick miss clears selection", selection.Nodes.Count == 0);
    }
}
