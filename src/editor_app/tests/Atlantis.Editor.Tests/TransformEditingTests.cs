using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void TransformEditingChecks()
    {
        // --- Spec 0188 R1: InspectorModel.CommitTransform (Reset & Copy/Paste in one atomic Undo step) ---
        {
            var h = new HistoryHarness();
            var initial = new LocalTransform(new Vector3(2, 3, 4), new Vector3(0.5f, 1.0f, 0.25f), new Vector3(2, 2, 2));
            EntityGuid node = h.Document.Add(30, null, initial);
            EntityGuid target = h.Document.Add(31, null, LocalTransform.Identity);
            h.Tree.Rebuild(h.Document);

            var inspector = new InspectorModel(h.Document);
            inspector.Refresh(node);

            // Reset Transform writes all 3 changed fields in one transaction.
            EditPlan reset = inspector.CommitTransform(LocalTransform.Identity, "reset Transform");
            Check(reset.Refusal is null && reset.Label == "reset Transform" && reset.Commands.Count == 3,
                "transform actions: Reset Transform plans all 3 changed fields in one transaction");

            int submissions = h.Document.Submissions;
            Check(h.Commit(reset) is null && h.Document.Submissions == submissions + 1 &&
                  TransformMath.LocalOf(h.Document, node) == LocalTransform.Identity,
                "transform actions: Reset Transform commits identity in one transaction");

            // Re-running Reset Transform on already-identity node is refused as unchanged.
            inspector.Refresh(node);
            Check(inspector.CommitTransform(LocalTransform.Identity, "reset Transform").Refusal == "unchanged",
                "transform actions: Reset Transform refuses when already identity");

            // Non-finite values are refused cleanly.
            Check(inspector.CommitTransform(new LocalTransform(new Vector3(float.NaN, 0, 0), Vector3.Zero, Vector3.One), "paste Transform").Refusal is not null,
                "transform actions: CommitTransform refuses non-finite values");

            // Single Undo restores all 3 fields simultaneously; single Redo resets them again.
            submissions = h.Document.Submissions;
            Check(h.Step(undo: true) == HistoryResult.Submitted && h.Document.Submissions == submissions + 1 &&
                  TransformMath.LocalOf(h.Document, node) == initial,
                "transform actions: single Undo restores Position, Rotation and Scale together");
            submissions = h.Document.Submissions;
            Check(h.Step(undo: false) == HistoryResult.Submitted && h.Document.Submissions == submissions + 1 &&
                  TransformMath.LocalOf(h.Document, node) == LocalTransform.Identity,
                "transform actions: single Redo reapplies Reset Transform together");

            // Partial Paste Transform only writes fields that differ (Scale stays (1,1,1) -> only 2 writes).
            inspector.Refresh(target);
            var partial = new LocalTransform(new Vector3(5, 6, 7), new Vector3(0.25f, 0, 0), Vector3.One);
            EditPlan paste = inspector.CommitTransform(partial, "paste Transform");
            Check(paste.Refusal is null && paste.Commands.Count == 2 &&
                  h.Commit(paste) is null && TransformMath.LocalOf(h.Document, target) == partial,
                "transform actions: Paste Transform emits SetProperty only for changed fields");
        }

        // --- Spec 0188 R2: TransformAxisScrub ---
        {
            var start = new LocalTransform(new Vector3(1, 2, 3), new Vector3(0.1f, 0.2f, 0.3f), new Vector3(1, 1, 1));

            // Below drag threshold (< 3 px) stays inactive (plain click fallback).
            var posScrub = new TransformAxisScrub(TransformAxisScrub.PositionPath, axisIndex: 0, start, startPointerX: 100.0);
            var sub = posScrub.Update(102.5, fine: false, snap: false);
            Check(!sub.Activated && !posScrub.IsDragging && sub.Vector == start.Position && !posScrub.HasChangedFromStart,
                "axis scrub: movement below 3px threshold stays inactive");

            // Crossing threshold activates scrub with 0.02 u/px base sensitivity.
            var active = posScrub.Update(150.0, fine: false, snap: false); // +50px * 0.02 = +1.0 -> X=2.0
            Check(active.Activated && posScrub.IsDragging && active.Changed &&
                  MathF.Abs(active.Vector.X - 2.0f) < 1e-5f && active.Vector.Y == 2.0f && active.Vector.Z == 3.0f &&
                  posScrub.HasChangedFromStart,
                "axis scrub: Position X drag applies 0.02 u/px sensitivity cleanly");

            // Shift fine mode applies 0.1x sensitivity (+50px * 0.002 = +0.1 -> X=1.1).
            var fine = posScrub.Update(150.0, fine: true, snap: false);
            Check(MathF.Abs(fine.Vector.X - 1.1f) < 1e-5f,
                "axis scrub: Shift fine mode applies 0.1x precision");

            // Ctrl snap rounds to Gizmo.TranslateSnap (0.5f): +35px * 0.02 = +0.7 -> 1.7 -> snaps to 1.5.
            var snapped = posScrub.Update(135.0, fine: false, snap: true);
            Check(MathF.Abs(snapped.Vector.X - 1.5f) < 1e-5f,
                "axis scrub: Ctrl snap rounds Position to Gizmo.TranslateSnap (0.5)");

            // Cancel restores start state cleanly.
            posScrub.Cancel();
            Check(!posScrub.IsDragging && posScrub.CurrentVector == start.Position && !posScrub.HasChangedFromStart,
                "axis scrub: Cancel restores exact StartVector");

            // Rotation Ctrl snap uses Gizmo.RotateSnapRadians (15 deg).
            var rotScrub = new TransformAxisScrub(TransformAxisScrub.RotationPath, axisIndex: 1, start, startPointerX: 200.0);
            var rotSnap = rotScrub.Update(230.0, fine: false, snap: true); // 0.2 + 0.3 = 0.5 -> nearest 15deg multiple = 2*0.2617994
            Check(MathF.Abs(rotSnap.Vector.Y - 2.0f * Gizmo.RotateSnapRadians) < 1e-5f,
                "axis scrub: Rotation Ctrl snap rounds to 15-degree steps");

            // Scale Ctrl snap refuses to collapse to 0 (clamps to +ScaleSnap when starting positive).
            var scaleScrub = new TransformAxisScrub(TransformAxisScrub.ScalePath, axisIndex: 2, start, startPointerX: 200.0);
            var scaleZero = scaleScrub.Update(100.0, fine: false, snap: true); // 1.0 - 1.0 = 0.0 -> clamped to +0.1
            Check(MathF.Abs(scaleZero.Vector.Z - Gizmo.ScaleSnap) < 1e-5f,
                "axis scrub: Scale Ctrl snap never collapses through 0");

            // Non-finite pointer X is ignored safely.
            var beforeNan = scaleScrub.CurrentVector;
            var nanUpdate = scaleScrub.Update(double.NaN, fine: false, snap: false);
            Check(!nanUpdate.Changed && scaleScrub.CurrentVector == beforeNan,
                "axis scrub: non-finite pointer input is ignored safely");
        }

        // --- Spec 0188 R3: InspectorColor ---
        {
            var dummyField = new SchemaField(new FieldId(1), "color", TypeKind.Primitive, PrimitiveKind.Vec3Float32, default, FieldFlags.Serializable);
            var lightColor = new InspectorField(new TypeId(1), "Light", "Light.color", "color", dummyField, FieldControl.Float3, true, false, Array.Empty<SchemaConstant>(), PropertyValue.FromVec3(Vector3.One));
            var fogColor = lightColor with { ComponentName = "Camera", Path = "Camera.fog.color", Label = "fog.color" };
            var posField = lightColor with { ComponentName = "Transform", Path = "Transform.localPosition", Label = "localPosition" };

            Check(InspectorColor.IsColorField(lightColor) && InspectorColor.IsColorField(fogColor) && !InspectorColor.IsColorField(posField),
                "inspector color: recognizes Light.color and Camera.fog.color only");

            // Pure black & pure white exact endpoints.
            Check(InspectorColor.ToHex(Vector3.Zero) == "#000000" && InspectorColor.ToHex(Vector3.One) == "#FFFFFF",
                "inspector color: black and white map to #000000 and #FFFFFF");

            // Linear <-> sRGB IEC 61966-2-1 round-trip through #RRGGBB hex.
            Check(InspectorColor.TryParseHex("#FF8040", out Vector3 parsed) &&
                  InspectorColor.ToHex(parsed) == "#FF8040" &&
                  parsed.X > 0.99f && parsed.Y > 0.21f && parsed.Y < 0.22f && parsed.Z > 0.05f && parsed.Z < 0.055f,
                "inspector color: #FF8040 round-trips accurately via IEC 61966-2-1 linear<->sRGB");

            // Accepts bare 6-digit lowercase hex without '#'; rejects malformed hex.
            Check(InspectorColor.TryParseHex("  3b82f6 ", out Vector3 accent) && InspectorColor.ToHex(accent) == "#3B82F6" &&
                  !InspectorColor.TryParseHex("#FFF", out _) &&
                  !InspectorColor.TryParseHex("#GGGGGG", out _) &&
                  !InspectorColor.TryParseHex("", out _),
                "inspector color: parses bare hex and rejects malformed strings");

            // HDR > 1.0 detection and clamped preview swatch.
            var hdr = new Vector3(2.5f, 0.5f, -0.2f);
            Check(InspectorColor.HasHdrComponents(hdr) && !InspectorColor.HasHdrComponents(Vector3.One) &&
                  InspectorColor.ToPreviewSrgb(hdr).R == 255 && InspectorColor.ToPreviewSrgb(hdr).B == 0,
                "inspector color: detects HDR >1.0 and clamps preview bytes safely to [0, 255]");
        }
    }

    private static int RunInspectorErgonomics0188Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new InspectorErgonomics0188Application(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("0188 native verification host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { scene, exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class InspectorErgonomics0188Application(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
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
                Title = "Atlantis Editor - 0188 Verification",
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await VerifyInspectorErgonomics0188(window, scene, checks); }
                catch (Exception e)
                {
                    checks.Add(new("0188 verification completes", false, e.ToString()));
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

    private static async Task VerifyInspectorErgonomics0188(MainWindow window, string scene, List<NameUiCheck> checks)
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
        var inspectorPanel = Field<StackPanel>("_inspectorPanel");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<bool>("_navigationReady") && Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0,
            "Runtime child hosted and scene hierarchy ready", 150);
        await Task.Delay(350);
        if (Field<Window?>("_recoveryWindow") is { } recoveryDialog)
        {
            recoveryDialog.Close(RecoveryChoice.Later);
            await NameUiWait(() => !Field<bool>("_recoveryDecision"), "SceneRecovery dialog dismissed", 20);
        }

        LocalTransform CurrentTransform()
        {
            var snap = Field<InspectorSnapshot?>("_inspectorShown")!;
            Vector3 Vec(string path)
            {
                snap.Fields.First(f => f.Path == path).Value!.Value.TryGetVec3(out Vector3 v);
                return v;
            }
            return new LocalTransform(Vec(TransformAxisScrub.PositionPath), Vec(TransformAxisScrub.RotationPath), Vec(TransformAxisScrub.ScalePath));
        }

        var rows = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows");
        var renderable = rows.First(r => r.ComponentKinds.Contains("Renderable", StringComparison.Ordinal));
        Invoke("ApplySelection", renderable.Node, true, true);
        await NameUiWait(() => Field<InspectorSnapshot?>("_inspectorShown")?.Subject == renderable.Node,
            "Inspector loaded for first renderable", 20);

        // --- R1: Transform ⋯ menu (Reset Transform / Copy & Paste Transform) ---
        var transformMenuBtn = inspectorPanel.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Transform component actions");
        var transformFlyout = (Flyout)transformMenuBtn.Flyout!;
        transformFlyout.ShowAt(transformMenuBtn);
        var transformPanel = (Panel)transformFlyout.Content!;
        var menuButtons = transformPanel.Children.OfType<Button>().ToDictionary(b => AutomationProperties.GetName(b) ?? "", b => b);
        Verify("R1 Transform ⋯ menu exposes Reset/Copy/Paste actions and sets MenuOpen",
            menuButtons.ContainsKey("Reset Transform") &&
            menuButtons.ContainsKey("Reset Position") &&
            menuButtons.ContainsKey("Reset Rotation") &&
            menuButtons.ContainsKey("Reset Scale") &&
            menuButtons.ContainsKey("Copy Transform") &&
            menuButtons.ContainsKey("Paste Transform") &&
            ReferenceEquals(Field<Flyout?>("_activeInspectorFlyout"), transformFlyout));

        var copiedExpected = CurrentTransform();
        menuButtons["Copy Transform"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Verify("R1 Copy Transform captures current LocalTransform",
            Field<LocalTransform?>("_copiedTransform") == copiedExpected && !transformFlyout.IsOpen);

        if (scene != "bistro")
        {
            var worker = Field<EditorWorker>("_worker");
            var nonIdentity = new LocalTransform(new Vector3(3.5f, 1.25f, -2.0f), new Vector3(0.25f, 0.5f, 0.0f), new Vector3(1.5f, 1.5f, 1.5f));
            worker.CommitTransform(renderable.Node, nonIdentity, "test setup");
            await NameUiWait(() => CurrentTransform() == nonIdentity, "non-identity transform settled", 20);

            // Re-acquire Transform menu button after Inspector rebuild and click Reset Transform.
            transformMenuBtn = inspectorPanel.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Transform component actions");
            transformFlyout = (Flyout)transformMenuBtn.Flyout!;
            transformFlyout.ShowAt(transformMenuBtn);
            menuButtons = ((Panel)transformFlyout.Content!).Children.OfType<Button>().ToDictionary(b => AutomationProperties.GetName(b) ?? "", b => b);
            Verify("R1 Reset Transform and Paste Transform are enabled when Transform differs",
                menuButtons["Reset Transform"].IsEnabled && menuButtons["Paste Transform"].IsEnabled);
            menuButtons["Reset Transform"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => CurrentTransform() == LocalTransform.Identity, "Reset Transform settled to identity", 20);
            Verify("R1 Reset Transform reset Position, Rotation and Scale to identity in one transaction",
                CurrentTransform() == LocalTransform.Identity);

            // Single Ctrl+Z restores all 3 fields at once; single Ctrl+Y reapplies identity.
            var undoBtn = Field<Button>("_undo");
            var redoBtn = Field<Button>("_redo");
            await NameUiWait(() => undoBtn.IsEffectivelyEnabled, "Undo enabled after Reset Transform", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => CurrentTransform() == nonIdentity && redoBtn.IsEffectivelyEnabled,
                "Single Ctrl+Z restored full Transform", 20);
            Verify("R1 Single Ctrl+Z restored all 3 Transform fields simultaneously", CurrentTransform() == nonIdentity);

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Y, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => CurrentTransform() == LocalTransform.Identity && undoBtn.IsEffectivelyEnabled,
                "Single Ctrl+Y redid Reset Transform", 20);

            // Paste Transform pastes _copiedTransform in one atomic transaction.
            typeof(MainWindow).GetField("_copiedTransform", priv)!.SetValue(window, nonIdentity);
            transformMenuBtn = inspectorPanel.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Transform component actions");
            transformFlyout = (Flyout)transformMenuBtn.Flyout!;
            transformFlyout.ShowAt(transformMenuBtn);
            menuButtons = ((Panel)transformFlyout.Content!).Children.OfType<Button>().ToDictionary(b => AutomationProperties.GetName(b) ?? "", b => b);
            menuButtons["Paste Transform"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await NameUiWait(() => CurrentTransform() == nonIdentity, "Paste Transform settled", 20);
            Verify("R1 Paste Transform applied copied LocalTransform in one transaction", CurrentTransform() == nonIdentity);
        }

        // --- R2: X/Y/Z axis tag drag-scrubbing + plain click fallback ---
        Border FindAxisTag(string autoName) => inspectorPanel.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == autoName);
        var posXTag = FindAxisTag("Position X scrub");
        var posBox = inspectorPanel.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Position, X Y Z");

        // Plain click (<3 px) focuses existing "Position, X Y Z" TextBox.
        var clickPtr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        posXTag.RaiseEvent(new PointerPressedEventArgs(posXTag, clickPtr, window, new Point(100, 100), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        posXTag.RaiseEvent(new PointerReleasedEventArgs(posXTag, clickPtr, window, new Point(101, 100), 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        Verify("R2 Plain click (<3px) on X axis tag focuses existing Position TextBox without scrubbing",
            posBox.IsFocused && Field<object?>("_axisScrub") is null);
        window.FocusManager?.Focus(null);

        // Drag >=3 px activates live scrub; Escape cancels cleanly with zero commit.
        var beforeCancel = CurrentTransform();
        var scrubPtr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        posXTag.RaiseEvent(new PointerPressedEventArgs(posXTag, scrubPtr, window, new Point(100, 100), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        posXTag.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, posXTag, scrubPtr, window, new Point(160, 100), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
        Verify("R2 Dragging X axis tag >=3px activates live scrub", Field<object?>("_axisScrub") is not null);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Verify("R2 Escape cancels active scrub without committing",
            Field<object?>("_axisScrub") is null && CurrentTransform() == beforeCancel);

        // On writable scene, Ctrl-snapped drag release commits ONE undoable edit.
        if (scene != "bistro")
        {
            var beforeCommit = CurrentTransform();
            posXTag = FindAxisTag("Position X scrub");
            var commitPtr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            posXTag.RaiseEvent(new PointerPressedEventArgs(posXTag, commitPtr, window, new Point(100, 100), 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
            posXTag.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, posXTag, commitPtr, window, new Point(150, 100), 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.Control));
            posXTag.RaiseEvent(new PointerReleasedEventArgs(posXTag, commitPtr, window, new Point(150, 100), 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.Control, MouseButton.Left));
            await NameUiWait(() => MathF.Abs(CurrentTransform().Position.X - (beforeCommit.Position.X + 1.0f)) < 0.01f,
                "Ctrl-snapped axis scrub committed", 20);
            Verify("R2 Releasing Ctrl-snapped X scrub commits one snapped edit",
                MathF.Abs(CurrentTransform().Position.X - (beforeCommit.Position.X + 1.0f)) < 0.01f);

            var undoBtn = Field<Button>("_undo");
            await NameUiWait(() => undoBtn.IsEffectivelyEnabled, "Undo enabled after scrub commit", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => CurrentTransform() == beforeCommit, "Single Ctrl+Z reverted axis scrub", 20);
            Verify("R2 Single Ctrl+Z reverts scrubbed Transform cleanly", CurrentTransform() == beforeCommit);
        }

        // --- R3: Inline RGB Color Swatch & Quick Picker (Light.color) ---
        var lightRow = rows.FirstOrDefault(r => r.ComponentKinds.Contains("Light", StringComparison.Ordinal));
        if (lightRow is not null)
        {
            Invoke("ApplySelection", lightRow.Node, true, true);
            await NameUiWait(() => Field<InspectorSnapshot?>("_inspectorShown")?.Subject == lightRow.Node,
                "Inspector loaded for Light node", 20);

            var swatch = inspectorPanel.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "color color swatch");
            var colorFlyout = (Flyout)swatch.Flyout!;
            colorFlyout.ShowAt(swatch);
            var pickerPanel = (Panel)colorFlyout.Content!;
            var hexBox = pickerPanel.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == "color hex");
            var sliderR = pickerPanel.GetVisualDescendants().OfType<Slider>()
                .Single(s => AutomationProperties.GetName(s) == "color R slider");
            var sliderG = pickerPanel.GetVisualDescendants().OfType<Slider>()
                .Single(s => AutomationProperties.GetName(s) == "color G slider");
            var applyColor = pickerPanel.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Apply color color");
            Verify("R3 Light.color swatch opens RGB picker popover and sets MenuOpen",
                colorFlyout.IsOpen && ReferenceEquals(Field<Flyout?>("_activeInspectorFlyout"), colorFlyout));

            hexBox.Text = "#FF8040";
            Verify("R3 Entering #FF8040 synchronizes linear RGB sliders accurately",
                sliderR.Value > 0.99 && sliderG.Value > 0.21 && sliderG.Value < 0.22 && applyColor.IsEnabled,
                $"R={sliderR.Value:F3}, G={sliderG.Value:F3}");

            if (scene != "bistro")
            {
                Vector3 ColorOf()
                {
                    Field<InspectorSnapshot?>("_inspectorShown")!.Fields.First(f => f.Path == InspectorColor.LightColorPath)
                        .Value!.Value.TryGetVec3(out Vector3 c);
                    return c;
                }
                Vector3 colorBefore = ColorOf();
                applyColor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await NameUiWait(() => Vector3.Distance(ColorOf(), colorBefore) > 0.05f, "Color picker Apply committed", 20);
                Verify("R3 Color picker Apply committed linear RGB for #FF8040",
                    InspectorColor.ToHex(ColorOf()) == "#FF8040", $"hex={InspectorColor.ToHex(ColorOf())}");

                var undoBtn = Field<Button>("_undo");
                await NameUiWait(() => undoBtn.IsEffectivelyEnabled, "Undo enabled after color Apply", 20);
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
                await NameUiWait(() => Vector3.Distance(ColorOf(), colorBefore) < 1e-4f, "Single Ctrl+Z reverted Light.color", 20);
                Verify("R3 Single Ctrl+Z reverted Light.color cleanly", Vector3.Distance(ColorOf(), colorBefore) < 1e-4f);
            }
            else
            {
                colorFlyout.Hide();
                Verify("R3 Closing color picker clears MenuOpen cleanly", Field<Flyout?>("_activeInspectorFlyout") is null);
            }
        }
    }
}
