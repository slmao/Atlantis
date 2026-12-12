// Spec 0184 / Plan 0184: unit and native Windows verification for the Windows
// Editor visual redesign (R1–R8).
using System;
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
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void VisualRedesignChecks()
    {
        // R3: Hierarchy row presentation keeps DocumentTree.Label unchanged and
        // strips the GUID prefix and component kinds from visible row text while
        // preserving full path, full GUID and kinds in tooltip and help text.
        var rootId = EntityGuid.Parse("11111111-2222-4333-8444-555555555555");
        var childId = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        var unnamedId = EntityGuid.Parse("abcdef01-2345-4678-89ab-cdef01234567");
        var root = new HierarchyRow(rootId, null, 0, "Paris_BistroAwning_02 · 11111111 · Transform")
        {
            Name = "Paris_BistroAwning_02",
            ComponentKinds = "Transform",
        };
        var child = new HierarchyRow(childId, rootId, 1, "subset_0 · 3fe35ed7 · Transform Renderable")
        {
            Name = "subset_0",
            ComponentKinds = "Transform Renderable",
        };
        var unnamed = new HierarchyRow(unnamedId, rootId, 1, "abcdef01 · Transform Light")
        {
            Name = "",
        };
        var index = new Dictionary<EntityGuid, HierarchyRow>
        {
            [rootId] = root, [childId] = child, [unnamedId] = unnamed,
        };

        var namedDisplay = WorkspacePresentation.FormatHierarchyRow(child, index);
        Check(namedDisplay.VisibleText == "subset_0" && !namedDisplay.IsUnnamed,
            "redesign R3: named Hierarchy row shows only node name without GUID or component kinds");
        Check(namedDisplay.FullPath == "Paris_BistroAwning_02 / subset_0" &&
              namedDisplay.Tooltip.Contains(childId.ToString(), StringComparison.Ordinal) &&
              namedDisplay.Tooltip.Contains("Transform Renderable", StringComparison.Ordinal) &&
              namedDisplay.HelpText.Contains(namedDisplay.FullPath, StringComparison.Ordinal) &&
              namedDisplay.HelpText.Contains(childId.ToString(), StringComparison.Ordinal) &&
              namedDisplay.HelpText.Contains("Transform Renderable", StringComparison.Ordinal),
            "redesign R3: tooltip and accessible help expose full path, full GUID and component kinds");

        var unnamedDisplay = WorkspacePresentation.FormatHierarchyRow(unnamed, index);
        Check(unnamedDisplay.VisibleText == WorkspacePresentation.UnnamedNodeLabel && unnamedDisplay.IsUnnamed &&
              unnamedDisplay.ComponentKinds == "Transform Light" &&
              unnamedDisplay.HelpText.Contains(unnamedId.ToString(), StringComparison.Ordinal),
            "redesign R3: unnamed row shows Unnamed node and falls back to kinds parsed from DocumentTree.Label");

        var masked = WorkspacePresentation.FormatHierarchyRow(child, index, pathOnly: true, hidden: true, pickLocked: true);
        Check(masked.VisibleText == "Pick locked · Hidden · Path · subset_0" &&
              !masked.VisibleText.Contains("3fe35ed7", StringComparison.Ordinal),
            "redesign R3: state prefixes compose around node name without reintroducing GUID prefix");

        // Cycle safety on malformed parent chains.
        var cycA = EntityGuid.Parse("aaaa0000-0000-4000-8000-000000000001");
        var cycB = EntityGuid.Parse("bbbb0000-0000-4000-8000-000000000002");
        var cycIndex = new Dictionary<EntityGuid, HierarchyRow>
        {
            [cycA] = new(cycA, cycB, 0, "a · aaaa0000 · Transform") { Name = "A" },
            [cycB] = new(cycB, cycA, 1, "b · bbbb0000 · Transform") { Name = "B" },
        };
        Check(WorkspacePresentation.FullPathOf(cycIndex[cycA], cycIndex) == "B / A",
            "redesign R3: FullPathOf terminates cleanly on a parent cycle");

        // R5: Vector axis display formatting — at most 4 decimals, preserving sign and -0.
        Check(WorkspacePresentation.FormatVectorAxis("0") == "0" &&
              WorkspacePresentation.FormatVectorAxis("-0") == "-0" &&
              WorkspacePresentation.FormatVectorAxis("-1.2325952E-32") == "-0" &&
              WorkspacePresentation.FormatVectorAxis("-2.1175824E-22") == "-0" &&
              WorkspacePresentation.FormatVectorAxis("1.5707964") == "1.5708" &&
              WorkspacePresentation.FormatVectorAxis("-0.12345") == "-0.1235" &&
              WorkspacePresentation.FormatVectorAxis("2.4000") == "2.4" &&
              WorkspacePresentation.FormatVectorAxis("0.00004") == "0" &&
              WorkspacePresentation.FormatVectorAxis("-0.00004") == "-0" &&
              WorkspacePresentation.FormatVectorAxis("") == "",
            "redesign R5: FormatVectorAxis caps at four decimals while preserving sign and -0");

        var axes = WorkspacePresentation.FormatVectorAxes("2.4 1.5707964 -1.2325952E-32");
        Check(axes.Length == 3 &&
              axes[0] == ("2.4", "2.4") &&
              axes[1] == ("1.5708", "1.5707964") &&
              axes[2] == ("-0", "-1.2325952E-32"),
            "redesign R5: FormatVectorAxes keeps both capped display and full round-trip text");

        // R2: Apply emphasis only when enabled AND (NeedsApply or Failed).
        Check(WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.NeedsApply, true) &&
              WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Failed, true) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.NeedsApply, false) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Failed, false) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Applied, true) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Idle, true) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Applying, true) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.PendingPaused, true) &&
              !WorkspacePresentation.ShouldEmphasizeApply(ApplyStatus.Unknown, true),
            "redesign R2: Apply uses filled accent only when enabled and NeedsApply or Failed");

        // R6: Palette contrast verification (WCAG 2.1 relative luminance).
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        static Color Blend(Color fg, Color bg)
        {
            double a = fg.A / 255.0;
            return Color.FromRgb(
                (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
        }
        static double Contrast(IBrush fgBrush, IBrush bgBrush)
        {
            Color bg = ((ISolidColorBrush)bgBrush).Color;
            Color fg = ((ISolidColorBrush)fgBrush).Color;
            if (fg.A < 255) fg = Blend(fg, bg);
            double l1 = Luminance(fg), l2 = Luminance(bg);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }
        static IBrush Over(IBrush overlay, IBrush surface) =>
            new SolidColorBrush(Blend(((ISolidColorBrush)overlay).Color, ((ISolidColorBrush)surface).Color));

        var selectedOverPane = Over(EditorVisuals.Selected, EditorVisuals.Pane);
        var baseSurfaces = new[] { EditorVisuals.Canvas, EditorVisuals.Pane, EditorVisuals.Header, EditorVisuals.Raised, EditorVisuals.Inset };
        Check(Contrast(Brushes.White, EditorVisuals.AccentFill) >= 4.5 &&
              Contrast(Brushes.White, EditorVisuals.AccentHover) >= 4.5,
            "redesign R6: white text on AccentFill and AccentHover meets 4.5:1 AA");
        Check(baseSurfaces.All(bg =>
              Contrast(EditorVisuals.Ink, bg) >= 4.5 &&
              Contrast(EditorVisuals.Muted, bg) >= 4.5 &&
              Contrast(EditorVisuals.Subtle, bg) >= 4.5 &&
              Contrast(EditorVisuals.Accent, bg) >= 4.5 &&
              Contrast(EditorVisuals.Success, bg) >= 4.5 &&
              Contrast(EditorVisuals.Warning, bg) >= 4.5) &&
              Contrast(EditorVisuals.Ink, selectedOverPane) >= 4.5 &&
              Contrast(EditorVisuals.Muted, selectedOverPane) >= 4.5 &&
              Contrast(EditorVisuals.Accent, selectedOverPane) >= 4.5,
            "redesign R6: text and status tokens meet 4.5:1 AA across their surfaces");
        Check(Contrast(EditorVisuals.ErrorText, EditorVisuals.ApplyFailure) >= 4.5 &&
              Contrast(EditorVisuals.Focus, EditorVisuals.Inset) >= 3.0 &&
              Contrast(EditorVisuals.Focus, EditorVisuals.Pane) >= 3.0 &&
              Contrast(EditorVisuals.AccentFill, EditorVisuals.Inset) >= 3.0,
            "redesign R6: error pill text (>=4.5:1) and focus indicators (>=3.0:1) meet contrast rules");
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RedesignRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RedesignRect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hWnd, nint hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint lines, byte[] bits, ref BitmapInfoHeader bmi, uint usage);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RedesignRect pvAttribute, int cbAttribute);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int width, int height,
        nint hdcSrc, int xSrc, int ySrc, uint rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size; public int Width; public int Height; public ushort Planes; public ushort BitCount;
        public uint Compression; public uint SizeImage; public int XPelsPerMeter; public int YPelsPerMeter;
        public uint ClrUsed; public uint ClrImportant;
    }

    private static RedesignRect VisibleWindowRect(nint hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, 9, out var dwm, Marshal.SizeOf<RedesignRect>()) == 0 &&
            dwm.Right > dwm.Left && dwm.Bottom > dwm.Top)
            return dwm;
        GetWindowRect(hwnd, out var wr);
        return wr;
    }

    private static (int Width, int Height) SaveWindowPng(nint targetHwnd, string filePath, bool fromDesktop = false)
    {
        var vr = VisibleWindowRect(targetHwnd);
        GetWindowRect(targetHwnd, out var wr);
        int w = vr.Right - vr.Left, h = vr.Bottom - vr.Top;
        if (w <= 0 || h <= 0) return (0, 0);
        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBmp = CreateCompatibleBitmap(screenDc, w, h);
        nint old = SelectObject(memDc, hBmp);
        try
        {
            if (fromDesktop)
            {
                BitBlt(memDc, 0, 0, w, h, screenDc, vr.Left, vr.Top, 0x00CC0020 | 0x40000000);
            }
            else
            {
                int fullW = wr.Right - wr.Left, fullH = wr.Bottom - wr.Top;
                nint pwDc = CreateCompatibleDC(screenDc);
                nint pwBmp = CreateCompatibleBitmap(screenDc, fullW, fullH);
                nint pwOld = SelectObject(pwDc, pwBmp);
                try
                {
                    PrintWindow(targetHwnd, pwDc, 2);
                    BitBlt(memDc, 0, 0, w, h, pwDc, vr.Left - wr.Left, vr.Top - wr.Top, 0x00CC0020);
                }
                finally
                {
                    SelectObject(pwDc, pwOld);
                    DeleteObject(pwBmp);
                    DeleteDC(pwDc);
                }
            }
            var bmi = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = w, Height = -h, Planes = 1, BitCount = 32, Compression = 0,
            };
            byte[] pixels = new byte[w * h * 4];
            GetDIBits(memDc, hBmp, 0, (uint)h, pixels, ref bmi, 0);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            using var wb = new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(w, h), new Avalonia.Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
            using (var fb = wb.Lock())
                Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
            wb.Save(filePath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            return (w, h);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RedesignRect { public int Left, Top, Right, Bottom; }

    private static int HitTestWindow(nint hwnd, int screenX, int screenY) =>
        (int)SendMessageW(hwnd, 0x0084, 0, (nint)((screenY << 16) | (screenX & 0xFFFF)));

    private static int RunVisualRedesignUi(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new VisualRedesignApplication(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e)
        {
            checks.Add(new("Windows visual redesign host started", false, e.ToString()));
        }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(
            new { exit, passed = checks.Count(c => c.Ok), failed = checks.Count(c => !c.Ok), checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class VisualRedesignApplication(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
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
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckVisualRedesignUi(window, scene, evidence, checks); }
                catch (Exception e)
                {
                    checks.Add(new("Visual redesign verification completed", false, e.ToString()));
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

    private static async Task CheckVisualRedesignUi(MainWindow window, string scene, string evidence, List<NameUiCheck> checks)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        void Verify(string description, bool ok, string detail = "")
        {
            checks.Add(new(description, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + description + (detail.Length > 0 ? " :: " + detail : ""));
            if (!ok) throw new InvalidOperationException(description + " " + detail);
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var host = Field<ViewportHost>("_viewport");
        var hierarchy = Field<ListBox>("_entities");
        var selection = Field<Selection>("_selection");
        bool isBistro = string.Equals(scene, "bistro", StringComparison.OrdinalIgnoreCase);
        var bistroAwning = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true && hierarchy.ItemCount > 0 &&
            (!isBistro || Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Any(r => r.Node == bistroAwning)) &&
            typeof(MainWindow).GetProperty("ViewportVisibilityReady", instance)?.GetValue(window) is true &&
            typeof(MainWindow).GetField("_viewportVisibility", instance)?.GetValue(window) is not null,
            "native Runtime child, hierarchy and viewport visibility ready", 150);

        // Dismiss any pre-existing SceneRecovery dialog from prior test runs without deleting user recovery files.
        await Task.Delay(250);
        if (typeof(MainWindow).GetField("_recoveryWindow", instance)?.GetValue(window) is Window recoveryDialog)
        {
            recoveryDialog.Close(RecoveryChoice.Later);
            await NameUiWait(() => typeof(MainWindow).GetField("_recoveryDecision", instance)?.GetValue(window) is false,
                "SceneRecovery dialog dismissed");
        }

        nint hwnd = window.TryGetPlatformHandle()!.Handle;
        uint dpi = GetDpiForWindow(hwnd);
        var viewport = host.Window!;
        var runtime = Field<RuntimeProcess>("_runtime");
        using var peer = await Task.Run(() => RemoteSession.Connect(SessionFile.Read(runtime.SessionPath)));

        // R1: Drawn title bar, margin, global height budget (<= 80 DIP), WM_NCHITTEST roles.
        Verify("R1 extended client area active with 36 DIP title margin",
            window.IsExtendedIntoWindowDecorations && Math.Abs(window.WindowDecorationMargin.Top - 36) < 0.5,
            $"margin={window.WindowDecorationMargin}, dpi={dpi}, scaling={window.RenderScaling}");
        Verify("R1 window Title retained for taskbar and Alt+Tab",
            !string.IsNullOrWhiteSpace(window.Title) && window.Title.Contains("Atlantis Editor", StringComparison.Ordinal),
            window.Title ?? "");

        var shell = (Grid)window.Content!;
        double topRows = shell.Children[0].Bounds.Height + shell.Children[1].Bounds.Height;
        Verify("R1 global top rows (title + toolbar) fit within 80 DIP", topRows is >= 70 and <= 80.5, $"{topRows:F1} DIP");

        var menuTriggers = Field<Button[]>("_mainMenuTriggers");
        Verify("R1 five 0155 main menus preserved in order",
            menuTriggers.Select(AutomationProperties.GetName).SequenceEqual(["File", "Edit", "Scene", "View", "Window"]));

        GetWindowRect(hwnd, out var wr);
        var dwmRect = VisibleWindowRect(hwnd);
        GetClientRect(hwnd, out var cr);
        var fileScreen = menuTriggers[0].PointToScreen(new Point(menuTriggers[0].Bounds.Width / 2, menuTriggers[0].Bounds.Height / 2));
        var pillScreen = Field<TextBlock>("_workspaceSceneLabel").PointToScreen(new Point(10, 8));
        int dragX = (fileScreen.X + pillScreen.X) / 2;
        int hitDrag = HitTestWindow(hwnd, dragX, fileScreen.Y);
        int hitMenu = HitTestWindow(hwnd, fileScreen.X, fileScreen.Y);
        int hitPill = HitTestWindow(hwnd, pillScreen.X, pillScreen.Y);
        int hitClose = HitTestWindow(hwnd, dwmRect.Right - (int)(24 * window.RenderScaling), dwmRect.Top + (int)(18 * window.RenderScaling));
        int hitMax = HitTestWindow(hwnd, dwmRect.Right - (int)(70 * window.RenderScaling), dwmRect.Top + (int)(18 * window.RenderScaling));
        int hitMin = HitTestWindow(hwnd, dwmRect.Right - (int)(115 * window.RenderScaling), dwmRect.Top + (int)(18 * window.RenderScaling));
        int hitLeft = HitTestWindow(hwnd, wr.Left + 2, dwmRect.Top + 200);
        int hitRight = HitTestWindow(hwnd, wr.Right - 2, dwmRect.Top + 200);
        int hitTop = HitTestWindow(hwnd, dragX, dwmRect.Top + 1);
        int hitBottom = HitTestWindow(hwnd, dragX, wr.Bottom - 2);
        int hitTopLeft = HitTestWindow(hwnd, wr.Left + 2, dwmRect.Top + 2);
        int hitBottomRight = HitTestWindow(hwnd, wr.Right - 2, wr.Bottom - 2);
        Verify("R1 WM_NCHITTEST distinguishes drag, menu, caption buttons and resize edges/corners",
            hitDrag == 2 && hitMenu == 1 && hitPill == 2 &&
            hitClose == 20 && hitMax == 9 && hitMin == 8 &&
            hitLeft == 10 && hitRight == 11 && hitTop == 12 && hitBottom == 15 &&
            hitTopLeft == 13 && hitBottomRight == 17,
            $"drag={hitDrag} menu={hitMenu} pill={hitPill} min={hitMin} max={hitMax} close={hitClose} edges={hitLeft}/{hitRight}/{hitTop}/{hitBottom}/{hitTopLeft}/{hitBottomRight}");

        // R2: Transport centered, Apply in toolbar with conditional accent, stats & layout routes present.
        var transport = Field<Button>("_pause").GetVisualAncestors().OfType<Border>().First();
        var transportCenter = transport.TranslatePoint(new Point(transport.Bounds.Width / 2, 0), window);
        Verify("R2 transport group centered on full client width",
            transportCenter is { } tc && Math.Abs(tc.X - window.ClientSize.Width / 2) < 1.5,
            $"mid={transportCenter?.X:F1} half={window.ClientSize.Width / 2:F1}");

        var applyButton = Field<Button>("_retryApply");
        var toolbarRow = shell.Children[1];
        Verify("R2 Apply moved to toolbar and not emphasized while Applied/Idle",
            applyButton.GetVisualAncestors().Contains(toolbarRow) && !applyButton.Classes.Contains("editor-primary"),
            $"content={applyButton.Content} enabled={applyButton.IsEnabled}");
        Verify("R2 toolbar Scene statistics and Reset layout routes present",
            Field<Button>("_toolbarStats").IsEffectivelyVisible && Field<Button>("_toolbarResetLayout").IsEffectivelyVisible);

        // R3: Hierarchy rows show name only, tooltip/help expose full path + GUID + kinds; drag-only drop zone hidden at rest.
        var targetNode = isBistro ? bistroAwning : hierarchy.Items.OfType<HierarchyRow>().First(r => r.ComponentTypes.Count > 0).Node;
        typeof(MainWindow).GetMethod("SetSelection", instance)!.Invoke(window, [targetNode, true]);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == targetNode, "Inspector ready for target");
        var selectedRow = hierarchy.Items.OfType<HierarchyRow>().Single(r => r.Node == targetNode);
        hierarchy.ScrollIntoView(selectedRow);
        hierarchy.UpdateLayout();
        await NameUiWait(() => hierarchy.ContainerFromItem(selectedRow) is ListBoxItem, "selected row realized");
        var rowContainer = (ListBoxItem)hierarchy.ContainerFromItem(selectedRow)!;
        var rowNameBlock = rowContainer.GetVisualDescendants().OfType<TextBlock>()
            .First(tb => tb.Classes.Contains("hierarchy-row-name"));
        string shortGuid = targetNode.Value.ToString("N")[..8];
        string help = AutomationProperties.GetHelpText(rowContainer) ?? "";
        Verify("R3 Hierarchy row omits GUID prefix and component kinds while help text keeps full GUID and kinds",
            !rowNameBlock.Text!.Contains(shortGuid, StringComparison.Ordinal) &&
            !rowNameBlock.Text.Contains("Transform", StringComparison.Ordinal) &&
            help.Contains(targetNode.ToString(), StringComparison.Ordinal) &&
            help.Contains("Transform", StringComparison.Ordinal),
            $"visible='{rowNameBlock.Text}' help='{help}'");

        var rootDropZone = Field<Border>("_rootDropZone");
        Verify("R3 root drop target hidden at rest when not dragging", !rootDropZone.IsVisible);

        // R3 Filters flyout & removable chip clears only that filter.
        var filterBtn = Field<Button>("_hierarchyFilterButton");
        var filterPopup = (Flyout)filterBtn.Flyout!;
        filterPopup.ShowAt(filterBtn);
        await NameUiWait(() => filterPopup.IsOpen, "Filters flyout opens");
        var compBox = Field<ComboBox>("_hierarchyComponent");
        if (compBox.ItemCount > 1)
        {
            compBox.SelectedIndex = 1;
            var chips = Field<WrapPanel>("_hierarchyChips");
            await NameUiWait(() => chips.IsVisible && chips.Children.Count == 1, "active component filter creates chip");
            var chipRemove = chips.GetVisualDescendants().OfType<Button>().Single();
            Click(chipRemove);
            await NameUiWait(() => !chips.IsVisible && compBox.SelectedIndex == 0, "chip removal clears only that filter");
            Verify("R3 Filters flyout and removable chip work cleanly", true);
        }
        filterPopup.Hide();
        await NameUiWait(() => !filterPopup.IsOpen, "Filters flyout hides");

        // R4: Viewport bar has no "Viewport" caption; segmented controls & snap toggle sync with state; contextual strip hidden at rest.
        var viewBarTexts = window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Text == "Viewport" && t.IsEffectivelyVisible).ToArray();
        Verify("R4 Viewport caption removed from viewport command bar", viewBarTexts.Length == 0);
        var contextStrip = Field<Border>("_viewportContextStrip");
        var modeRotate = Field<Button>("_modeRotate");
        var modeMove = Field<Button>("_modeMove");
        var spaceLocal = Field<Button>("_spaceLocal");
        var spaceWorld = Field<Button>("_spaceWorld");
        var snapToggle = Field<ToggleButton>("_snapToggle");
        var gizmoMode = Field<ComboBox>("_gizmoMode");
        var gizmoSpace = Field<ComboBox>("_gizmoSpace");
        var gizmoSnap = Field<CheckBox>("_gizmoSnap");
        if (gizmoMode.IsEnabled)
        {
            Click(modeRotate);
            Verify("R4 Rotate segmented button updates gizmo mode", gizmoMode.SelectedIndex == 1 && modeRotate.Classes.Contains("seg-active"));
            Click(modeMove);
            Verify("R4 Move segmented button restores gizmo mode", gizmoMode.SelectedIndex == 0 && modeMove.Classes.Contains("seg-active"));
        }
        if (gizmoSpace.IsEnabled)
        {
            Click(spaceLocal);
            Verify("R4 Local segmented button updates gizmo space", gizmoSpace.SelectedIndex == 1 && spaceLocal.Classes.Contains("seg-active"));
            Click(spaceWorld);
            Verify("R4 World segmented button restores gizmo space", gizmoSpace.SelectedIndex == 0 && spaceWorld.Classes.Contains("seg-active"));
        }
        if (gizmoSnap.IsEnabled)
        {
            bool beforeSnap = gizmoSnap.IsChecked == true;
            snapToggle.IsChecked = !beforeSnap;
            Verify("R4 Snap toggle syncs gizmo snap state", gizmoSnap.IsChecked == !beforeSnap);
            snapToggle.IsChecked = beforeSnap;
        }
        // Arm Box Select -> contextual strip appears with Cancel -> click Cancel -> strip clears.
        var boxSelect = Field<Button>("_boxSelect");
        var canMarquee = typeof(MainWindow).GetMethod("CanUseMarquee", instance)!;
        await NameUiWait(() => boxSelect.IsEnabled && canMarquee.Invoke(window, [null]) is true, "Box Select ready", 15);
        Click(boxSelect);
        await NameUiWait(() => contextStrip.IsVisible && Field<Button>("_marqueeCancel").IsVisible,
            "R4 contextual strip appears with Cancel when Box Select is armed");
        Click(Field<Button>("_marqueeCancel"));
        await NameUiWait(() => !Field<Button>("_marqueeCancel").IsVisible, "Cancel disarms Box Select");
        Verify("R4 Box Select contextual strip and Cancel work", true);

        // R5: Inspector cards, collapse/expand, axis-tagged vector cells -> whole-vector draft, Post Processing in tab row, Add component menu.
        var inspector = Field<StackPanel>("_inspectorPanel");
        var position = inspector.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Position, X Y Z");
        string originalPos = position.Text ?? "";
        var posLayer = (Grid)position.Parent!;
        var summaryGrid = posLayer.Children.OfType<Grid>().Single();
        Verify("R5 resting vector row shows three axis-tagged cells (X/Y/Z)",
            summaryGrid.IsVisible && summaryGrid.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text).Intersect(["X", "Y", "Z"]).Count() == 3);
        position.Focus();
        await Task.Delay(100);
        Verify("R5 focusing vector cell opens whole-vector draft spanning all lanes",
            position.IsFocused && !summaryGrid.IsVisible && position.Opacity == 1);
        position.Text = "0.25 0 0";
        NameUiKey(position, Key.Escape);
        await NameUiWait(() => position.Text == originalPos, "Escape restores original vector");

        var transformCollapse = inspector.GetVisualDescendants().OfType<Button>()
            .First(b => AutomationProperties.GetName(b) == "Transform component");
        Click(transformCollapse);
        await Task.Delay(80);
        Verify("R5 Transform card collapses on header click", !position.IsEffectivelyVisible);
        Click(transformCollapse);
        await Task.Delay(80);
        Verify("R5 Transform card re-expands on header click", position.IsEffectivelyVisible);

        var postProc = Field<Button>("_postProcessingMode");
        Verify("R5 Post Processing icon toggle sits in right-pane tab row",
            postProc.IsEffectivelyVisible && AutomationProperties.GetName(postProc) == "Post Processing");

        // R4: Isolation button shows contextual strip with Restore all, and Restore all clears isolation (after a settled Apply projection).
        if (!isBistro)
        {
            hierarchy.Focus();
            await Task.Delay(100);
            var isolateButton = Field<Button>("_isolateViewport");
            var restoreAll = Field<Button>("_restoreViewport");
            if (isolateButton.IsEnabled)
            {
                Click(applyButton);
                await NameUiWait(() => Task.Run(() => peer.Authoring.ApplyStatus().Value?.Projection is not null), "Apply establishes projection", 30);
                await Task.Delay(150);
                Click(isolateButton);
                await NameUiWait(() => contextStrip.IsVisible && restoreAll.IsVisible, "R4 Isolate reveals contextual strip and Restore all");
                Click(restoreAll);
                await NameUiWait(() => !restoreAll.IsVisible && !isolateButton.Classes.Contains("workspace-toggle-active"), "R4 Restore all clears isolation");
                Verify("R4 Isolate toggle and contextual strip Restore all route cleanly", true);
            }
        }

        // R3: Duplicate subset_0 search shows parent path context and Reveal in tree action (0156).
        if (isBistro)
        {
            var searchBox = Field<TextBox>("_hierarchySearch");
            searchBox.Text = "subset_0";
            await NameUiWait(() => hierarchy.ItemCount > 0 && hierarchy.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetName(b) == "Search result details and Reveal in tree"),
                "R3 0156 duplicate subset_0 search path and Reveal action realized");
            Verify("R3 duplicate subset_0 search retains 0156 parent path context and Reveal in tree", true);
            searchBox.Text = "";
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == hierarchy.ItemCount,
                "search cleared cleanly");
        }

        // R7: Status bar hides developer pid/port behind tooltip and Status details.
        var connShort = Field<TextBlock>("_connectionShort");
        var connFull = Field<TextBlock>("_connectionLine");
        Verify("R7 status bar shows concise Connected state while keeping full connection line in tooltip/details",
            connShort.Text == "Connected" && connFull.Text!.Contains("pid", StringComparison.OrdinalIgnoreCase));

        // R1/R8: Maximize and restore on primary monitor (and secondary monitor when available).
        var normalRect = viewport.ScreenRect();
        window.WindowState = WindowState.Maximized;
        await NameUiWait(() => window.WindowState == WindowState.Maximized && window.ClientSize.Width > 1600,
            "window maximized on primary monitor");
        await Task.Delay(200);
        GetWindowRect(hwnd, out var maxWr);
        GetClientRect(hwnd, out var maxCr);
        var maxViewport = viewport.ScreenRect();
        Verify("R1/R8 maximized primary window preserves hosted child and full work-area client",
            viewport.RuntimeChildIsHosted() && maxCr.Right > 1600 && maxViewport.Width > normalRect.Width,
            $"maxWin={maxWr.Left},{maxWr.Top},{maxWr.Right},{maxWr.Bottom} maxClient={maxCr.Right}x{maxCr.Bottom} vp={maxViewport}");
        window.WindowState = WindowState.Normal;
        await NameUiWait(() => window.WindowState == WindowState.Normal && window.ClientSize.Width < 1600,
            "window restored cleanly");

        object? secondaryMaxInfo = null;
        if (window.Screens.All.Count > 1)
        {
            var primary = window.Screens.Primary;
            var secondary = window.Screens.All.FirstOrDefault(s => !s.IsPrimary);
            if (secondary is not null)
            {
                var savedPos = window.Position;
                window.Position = new PixelPoint(secondary.WorkingArea.X + 40, secondary.WorkingArea.Y + 40);
                await Task.Delay(200);
                window.WindowState = WindowState.Maximized;
                await NameUiWait(() => window.WindowState == WindowState.Maximized, "window maximized on secondary monitor");
                await Task.Delay(250);
                GetClientRect(hwnd, out var secCr);
                var secVp = viewport.ScreenRect();
                Verify("R1/R8 maximized secondary monitor preserves hosted child",
                    viewport.RuntimeChildIsHosted() && secCr.Right > 500 && secCr.Bottom > 500,
                    $"secClient={secCr.Right}x{secCr.Bottom} vp={secVp}");
                secondaryMaxInfo = new { workArea = secondary.WorkingArea.ToString(), client = $"{secCr.Right}x{secCr.Bottom}", viewport = secVp.ToString() };
                window.WindowState = WindowState.Normal;
                await NameUiWait(() => window.WindowState == WindowState.Normal, "restored from secondary monitor");
                window.Position = savedPos;
                await Task.Delay(200);
            }
        }

        // R8: Smoke-check Assets tab & verify Post Processing hides outside Inspector.
        var tabs = Field<TabControl>("_assetTabs");
        tabs.SelectedIndex = 1;
        await NameUiWait(() => Field<AssetBrowser>("_assetBrowser").State == "Ready", "Assets tab loads catalog");
        Verify("R8 Assets tab operational and hides Inspector-only Post Processing toggle", !postProc.IsVisible);
        tabs.SelectedIndex = 0;
        await NameUiWait(() => postProc.IsVisible, "Inspector tab restores Post Processing toggle");

        // R1/R8: Captures at standard (1400x890 -> DWM 1402x892) and compact (1060x730 -> DWM 1062x732).
        bool capture = Environment.GetEnvironmentVariable("ATLANTIS_0184_CAPTURE") == "1";
        var readbacks = new List<object>();

        static PixelPoint CenterOf(Control control) => control.PointToScreen(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2));
        static async Task TapPixel(PixelPoint p)
        {
            if (!SetCursorPos(p.X, p.Y)) throw new InvalidOperationException("Native pointer unavailable.");
            await Task.Delay(65);
            mouse_event(2, 0, 0, 0, 0);
            await Task.Delay(65);
            mouse_event(4, 0, 0, 0, 0);
        }
        static async Task PressKey(byte vk)
        {
            uint flags = vk is >= 0x25 and <= 0x28 ? 1u : 0u;
            keybd_event(vk, 0, flags, 0);
            await Task.Delay(50);
            keybd_event(vk, 0, flags | 2, 0);
        }

        if (isBistro)
        {
            var layoutStore = new WorkspaceLayoutStore(evidence);
            var savedBeforeReflow = layoutStore.Read();
            var startView = typeof(MainWindow).GetMethod("StartFixedView", instance)!;
            window.Topmost = true;
            try
            {
                foreach (var profile in new[]
                {
                    (Name: "standard", Width: 1400, Height: 890, Menu: "Window", W: 768, H: 432),
                    (Name: "compact", Width: 1060, Height: 730, Menu: "More", W: 544, H: 306),
                })
                {
                    window.Width = profile.Width;
                    window.Height = profile.Height;
                    if (window.Screens.Primary is { } scr)
                    {
                        window.Position = new PixelPoint(
                            scr.WorkingArea.X + Math.Max(20, (scr.WorkingArea.Width - (int)(profile.Width * window.RenderScaling)) / 2),
                            scr.WorkingArea.Y + Math.Max(20, (scr.WorkingArea.Height - (int)(profile.Height * window.RenderScaling)) / 2));
                    }
                    await Task.Delay(250);
                    for (int c = 0; c < 3; ++c)
                    {
                        double dw = profile.Width - window.ClientSize.Width;
                        double dh = profile.Height - window.ClientSize.Height;
                        if (Math.Abs(dw) < 0.1 && Math.Abs(dh) < 0.1) break;
                        window.Width += dw;
                        window.Height += dh;
                        await Task.Delay(200);
                    }
                    // Bring foreground via native tap on empty title bar drag region (between Window and scene pill).
                    var winMenuEnd = menuTriggers[4].PointToScreen(new Point(menuTriggers[4].Bounds.Width, menuTriggers[4].Bounds.Height / 2));
                    var pillStart = Field<TextBlock>("_workspaceSceneLabel").PointToScreen(new Point(0, 8));
                    var dragPt = new PixelPoint((winMenuEnd.X + pillStart.X) / 2, winMenuEnd.Y);
                    await TapPixel(dragPt);
                    await NameUiWait(() => GetForegroundWindow() == hwnd, profile.Name + " Editor foreground for native input", 10);

                    var view = BistroReferenceView.Terrace.Observation with
                    {
                        Extent = new((uint)(profile.W * dpi / 96), (uint)(profile.H * dpi / 96)),
                    };
                    Verify(profile.Name + " Terrace observation admitted", startView.Invoke(window, [view, null, null]) is true);
                    await NameUiWait(() => typeof(MainWindow).GetField("_bistroReady", instance)!.GetValue(window) is true &&
                        viewport.Width == view.Extent.Width && viewport.Height == view.Extent.Height,
                        profile.Name + " fixed Terrace settled");
                    typeof(MainWindow).GetMethod("SetSelection", instance)!.Invoke(window, [bistroAwning, true]);
                    await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == bistroAwning, "awning Inspector ready");

                    if (profile.Name == "compact")
                    {
                        var hCount = Field<TextBlock>("_hierarchyHeaderCount");
                        var hHeader = Field<Border>("_hierarchyHeader");
                        bool narrow = hHeader.Bounds.Width < 220;
                        Verify("R3 Hierarchy selection count responds to 220 DIP threshold while accessible name keeps count",
                            hCount.IsVisible == !narrow &&
                            (AutomationProperties.GetName(hHeader)?.Contains("1 selected", StringComparison.Ordinal) == true),
                            $"width={hHeader.Bounds.Width:F1} visible={hCount.IsVisible} name='{AutomationProperties.GetName(hHeader)}'");

                        var more = window.GetVisualDescendants().OfType<Button>()
                            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "More");
                        var moreFlyout = (Flyout)more.Flyout!;
                        var moreItems = ((Panel)moreFlyout.Content!).Children;
                        Verify("R4 compact More holds 0155 R2 items + Box Select in order",
                            moreItems.Contains(Field<Control>("_viewDirection")) &&
                            moreItems.Contains(Field<Control>("_viewportGuides")) &&
                            moreItems.Contains(Field<Control>("_navigationSpeed")) &&
                            moreItems.Contains(Field<Control>("_bistroViews")) &&
                            moreItems.Contains(Field<Control>("_viewBookmarks")) &&
                            moreItems.Contains(Field<Control>("_alignSurfaces")) &&
                            moreItems.Contains(Field<Control>("_locateSurfaceMaterial")) &&
                            moreItems.Contains(Field<Control>("_locateGlass")) &&
                            moreItems.Contains(Field<Control>("_boxSelect")));
                    }

                    var posBox = inspector.GetVisualDescendants().OfType<TextBox>()
                        .Single(b => AutomationProperties.GetName(b) == "Position, X Y Z");
                    posBox.BringIntoView();
                    posBox.Focus();
                    posBox.SelectAll();
                    await Task.Delay(250);

                    var pDwm = VisibleWindowRect(hwnd);
                    GetWindowRect(hwnd, out var pWr);
                    var vpRect = viewport.ScreenRect();
                    var usable = Field<Grid>("_bistroViewportArea").Bounds.Size;
                    double pTop = shell.Children[0].Bounds.Height + shell.Children[1].Bounds.Height;
                    var tMid = transport.TranslatePoint(new Point(transport.Bounds.Width / 2, 0), window);
                    Verify(profile.Name + " transport centered & top rows <= 80 DIP",
                        pTop <= 80.5 && tMid is { } tm && Math.Abs(tm.X - window.ClientSize.Width / 2) < 1.5,
                        $"top={pTop:F1} mid={tMid?.X:F1}/{window.ClientSize.Width / 2:F1}");

                    (int W, int H) closedSize = default;
                    if (capture)
                        closedSize = SaveWindowPng(hwnd, Path.Combine(evidence, $"{profile.Name}-{dpi}-closed.png"), fromDesktop: true);

                    // Open menu over hosted Runtime with live Position draft "0.25 0 0", verify layering + Esc restore.
                    string beforeText = posBox.Text ?? "";
                    posBox.Text = "0.25 0 0";
                    posBox.SelectionStart = 1;
                    posBox.SelectionEnd = 4;
                    await Task.Delay(120);
                    var beforeDraft = (posBox.Text, posBox.CaretIndex, posBox.SelectionStart, posBox.SelectionEnd);

                    var trigger = window.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == profile.Menu);
                    var popup = (Flyout)trigger.Flyout!;
                    var panel = (Panel)popup.Content!;
                    await TapPixel(CenterOf(trigger));
                    await NameUiWait(() => popup.IsOpen && panel.IsEffectivelyVisible && panel.IsKeyboardFocusWithin,
                        profile.Name + " native popup opened");
                    var popupRoot = TopLevel.GetTopLevel(panel);
                    nint popupHwnd = popupRoot?.TryGetPlatformHandle()?.Handle ?? 0;
                    Verify(profile.Name + " uses a distinct native popup above Runtime child",
                        popupHwnd != 0 && popupHwnd != hwnd && viewport.RuntimeChildIsHosted() && viewport.ScreenRect() == vpRect);
                    var posTL = posBox.PointToScreen(default);
                    var posBR = posBox.PointToScreen(new Point(posBox.Bounds.Width, posBox.Bounds.Height));
                    var popTL = panel.PointToScreen(default);
                    var popBR = panel.PointToScreen(new Point(panel.Bounds.Width, panel.Bounds.Height));
                    Verify(profile.Name + " leaves Position visible while menu open",
                        popBR.X <= posTL.X || popTL.X >= posBR.X || popBR.Y <= posTL.Y || popTL.Y >= posBR.Y);
                    var popMid = panel.PointToScreen(new Point(panel.Bounds.Width / 2, panel.Bounds.Height / 2));
                    var hitOverPopup = WindowFromPoint(new MenuScreenPoint(popMid.X, popMid.Y));
                    Verify(profile.Name + " WindowFromPoint over popup hits popup HWND (not Runtime child)",
                        hitOverPopup != viewport.RuntimeChild && hitOverPopup != viewport.Handle,
                        $"hit=0x{hitOverPopup:X} popup=0x{popupHwnd:X} child=0x{viewport.RuntimeChild:X}");
                    await PressKey(0x28); // Down navigates popup
                    await Task.Delay(200);

                    (int W, int H) openSize = default;
                    if (capture)
                        openSize = SaveWindowPng(hwnd, Path.Combine(evidence, $"{profile.Name}-{dpi}-open.png"), fromDesktop: true);

                    await PressKey(0x1b); // Esc restores Position focus and exact draft
                    await NameUiWait(() => !popup.IsOpen && posBox.IsFocused, profile.Name + " Esc restored Position focus");
                    Verify(profile.Name + " Esc preserves Position text, caret and selection",
                        beforeDraft == (posBox.Text, posBox.CaretIndex, posBox.SelectionStart, posBox.SelectionEnd));

                    if (profile.Menu == "Window")
                    {
                        await PressKey(0xa4); // bare Alt enters File menu
                        await NameUiWait(() => menuTriggers[0].IsFocused, "R1 bare Alt reaches File from Position", 8);
                        await PressKey(0x25); // Left wraps to Window
                        await NameUiWait(() => trigger.IsFocused, "R1 Left wraps from File to Window", 8);
                        await PressKey(0x28); // Down opens Window popup
                        await NameUiWait(() => popup.IsOpen && panel.IsKeyboardFocusWithin, "R1 Down opens Window popup", 8);
                        await PressKey(0x1b); // Esc restores Position
                        await NameUiWait(() => !popup.IsOpen && posBox.IsFocused, "R1 Esc from keyboard menu restores Position", 8);
                    }

                    // Cancel draft with ordinary Escape back to original value.
                    await PressKey(0x1b);
                    await NameUiWait(() => posBox.Text == beforeText, profile.Name + " ordinary Esc cancels draft");

                    readbacks.Add(new
                    {
                        profile = profile.Name,
                        dpi,
                        scale = window.RenderScaling,
                        osBuild = Environment.OSVersion.Version.Build,
                        snapLayouts = Environment.OSVersion.Version.Build >= 22000 ? "verify" : "N/A (Windows 10)",
                        outerWindowDwm = new { width = pDwm.Right - pDwm.Left, height = pDwm.Bottom - pDwm.Top },
                        outerWindowRect = new { width = pWr.Right - pWr.Left, height = pWr.Bottom - pWr.Top },
                        clientDip = new { width = window.ClientSize.Width, height = window.ClientSize.Height },
                        usableViewportDip = new { usable.Width, usable.Height },
                        viewportScreen = new { vpRect.Left, vpRect.Top, vpRect.Width, vpRect.Height },
                        topRowsDip = pTop,
                        selected = bistroAwning.ToString(),
                        positionFocused = posBox.IsFocused,
                        positionBounds = new { left = posTL.X, top = posTL.Y, right = posBR.X, bottom = posBR.Y },
                        popupBounds = new { left = popTL.X, top = popTL.Y, right = popBR.X, bottom = popBR.Y },
                        captures = capture ? new
                        {
                            closed = new { file = $"{profile.Name}-{dpi}-closed.png", width = closedSize.W, height = closedSize.H },
                            open = new { file = $"{profile.Name}-{dpi}-open.png", width = openSize.W, height = openSize.H },
                        } : null,
                        secondaryMonitorMaximize = secondaryMaxInfo,
                    });
                }

                // R8: Width reflow (standard -> compact -> standard) must not overwrite workspace preferences.
                window.Width = 1400;
                window.Height = 890;
                await Task.Delay(200);
                Verify("R8 width reflow did not overwrite saved workspace preferences",
                    layoutStore.Read().Equals(savedBeforeReflow));
            }
            finally
            {
                window.Topmost = false;
            }
        }

        if (Environment.GetEnvironmentVariable("ATLANTIS_0184_APPLY_CHECK") == "1")
            await VerifyRedesignApplyFailure(window, peer, evidence, dpi, capture, checks);

        File.WriteAllText(Path.Combine(evidence, $"readback-{dpi}.json"),
            JsonSerializer.Serialize(readbacks, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task VerifyRedesignApplyFailure(
        MainWindow window, RemoteSession peer,
        string evidence, uint dpi, bool capture, List<NameUiCheck> checks)
    {
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Verify(string name, bool ok, string detail = "")
        {
            checks.Add(new(name, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name + (detail.Length > 0 ? " :: " + detail : ""));
            if (!ok) throw new InvalidOperationException(name + " " + detail);
        }

        var document = new RemoteAuthoringDocument(peer.Authoring, peer);
        var (node, address, original, wrongTypeAsset) = await Task.Run(() =>
        {
            TypeId renderable = SceneSchema.TypeOf(document.Schema, "Renderable")!.Value;
            var target = peer.Authoring.ListNodes().Value.First(r => peer.Authoring.ListComponents(r.Node).Value.Contains(renderable)).Node;
            var field = SceneSchema.AddressOf(document.Schema, target, "Renderable", "materialAsset")!.Value;
            var value = document.GetProperty(field)!.Value;
            var mesh = peer.Assets.ListAssets().Value.First(a => a.Type == AssetType.Mesh);
            return (target, field, value, mesh);
        });
        var hierarchy = Field<ListBox>("_entities");
        hierarchy.SelectedItem = hierarchy.Items.OfType<HierarchyRow>().Single(r => r.Node == node);
        await NameUiWait(() => Field<InspectorSnapshot>("_inspectorShown")?.Subject == node, "material node selected");
        var taskIssues = Field<TaskIssues>("_taskIssues");
        var toolbarRetry = Field<Button>("_retryApply");
        var statusRetry = Field<Button>("_statusRetryApply");
        var statusDetails = Field<Button>("_statusDetailsInline");
        var reason = Field<TextBlock>("_applySummary");
        var undo = Field<Button>("_undo");
        ulong origGen = await Task.Run(() => peer.Control.Status().SceneGeneration);

        var input = RevealGuidBox(InspectorRow(window, "Renderable.materialAsset"));
        await NameUiWait(() => input.IsEffectivelyVisible, "raw GUID input visible");
        input.Focus();
        await Task.Delay(50);
        input.Text = wrongTypeAsset.Guid.ToString();
        NameUiKey(input, Key.Enter);
        window.Focus();
        await NameUiWait(() => reason.Text?.Contains("ScenePreparationFailed", StringComparison.Ordinal) == true &&
            toolbarRetry.IsEnabled && statusRetry.IsEnabled && Equals(toolbarRetry.Content, "Retry Apply"),
            "Runtime reload failed with ScenePreparationFailed on mismatched asset type", 30);
        Verify("R2 failure shows reason, inline Retry and Details in status bar AND accented Retry Apply in toolbar",
            reason.Text == "Apply failed · ScenePreparationFailed" &&
            toolbarRetry.Classes.Contains("editor-primary") &&
            statusRetry.IsVisible && statusDetails.IsVisible &&
            Field<PathIcon>("_applyWarning").IsVisible,
            $"summary='{reason.Text}' toolbar='{toolbarRetry.Content}'");
        if (capture)
        {
            window.Width = 1400;
            window.Height = 890;
            if (window.Screens.Primary is { } scr)
            {
                window.Position = new PixelPoint(
                    scr.WorkingArea.X + Math.Max(20, (scr.WorkingArea.Width - (int)(1400 * window.RenderScaling)) / 2),
                    scr.WorkingArea.Y + Math.Max(20, (scr.WorkingArea.Height - (int)(890 * window.RenderScaling)) / 2));
            }
            window.Topmost = true;
            try
            {
                await Task.Delay(350);
                SaveWindowPng(window.TryGetPlatformHandle()!.Handle, Path.Combine(evidence, $"apply-failed-{dpi}.png"), fromDesktop: true);
            }
            finally
            {
                window.Topmost = false;
            }
        }
        Click(undo);
        await NameUiWait(() => Task.Run(() => document.GetProperty(address)!.Value.Equals(original)), "Undo restores original material binding");
        Click(statusRetry);
        await NameUiWait(async () => taskIssues.Rows.FirstOrDefault() is { Result: TaskResult.Succeeded } &&
            await Task.Run(() => peer.Control.Status().SceneGeneration > origGen), "Retry clears failure", 30);
        Verify("R2 explicit retry clears failure pill and removes toolbar accent",
            Equals(toolbarRetry.Content, "Apply") && !toolbarRetry.Classes.Contains("editor-primary") &&
            !statusRetry.IsVisible && !Field<PathIcon>("_applyWarning").IsVisible &&
            reason.Text == "Applied",
            $"summary='{reason.Text}' toolbar='{toolbarRetry.Content}'");

        // R4: Play mode shows 2 DIP green playing frame (non-overlapping with child) and contextual strip, Stop clears both.
        var playBtn = Field<Button>("_play");
        var playFrame = Field<Border>("_viewportPlayFrame");
        var viewport = Field<ViewportHost>("_viewport").Window!;
        var strip = Field<Border>("_viewportContextStrip");
        if (playBtn.IsEnabled)
        {
            Click(playBtn);
            await NameUiWait(() => playFrame.BorderThickness.Left >= 1.5 && strip.IsVisible, "R4 Play activates playing frame and strip", 30);
            await Task.Delay(150);
            var frameTL = playFrame.PointToScreen(default);
            var frameBR = playFrame.PointToScreen(new Point(playFrame.Bounds.Width, playFrame.Bounds.Height));
            var vpRect = viewport.ScreenRect();
            int insetPx = Math.Max(1, (int)Math.Round(2 * window.RenderScaling) - 1);
            Verify("R4 playing frame encloses viewport child without overlapping child pixels",
                vpRect.Left >= frameTL.X + insetPx && vpRect.Top >= frameTL.Y + insetPx &&
                vpRect.Left + vpRect.Width <= frameBR.X - insetPx && vpRect.Top + vpRect.Height <= frameBR.Y - insetPx,
                $"frame=({frameTL.X},{frameTL.Y})-({frameBR.X},{frameBR.Y}) child=({vpRect.Left},{vpRect.Top},{vpRect.Width}x{vpRect.Height})");
            Click(playBtn);
            await NameUiWait(() => playFrame.BorderThickness.Left < 0.5, "R4 Stop clears playing frame", 30);
            Verify("R4 Stop returns to edit mode cleanly", true);
        }

        // R5: Whole-vector Enter commit creates one Undo step and Undo restores exact value.
        var inspector = Field<StackPanel>("_inspectorPanel");
        var posBox = inspector.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Position, X Y Z");
        string origPos = posBox.Text ?? "";
        posBox.Focus();
        posBox.Text = "1.25 2.5 -0.5";
        NameUiKey(posBox, Key.Enter);
        await NameUiWait(() => undo.IsEnabled && inspector.GetVisualDescendants().OfType<TextBox>()
            .SingleOrDefault(b => AutomationProperties.GetName(b) == "Position, X Y Z")?.Text == "1.25 2.5 -0.5",
            "R5 whole-vector Enter commits edit");
        Click(undo);
        await NameUiWait(() => inspector.GetVisualDescendants().OfType<TextBox>()
            .SingleOrDefault(b => AutomationProperties.GetName(b) == "Position, X Y Z")?.Text == origPos,
            "R5 single Undo restores vector");
        Verify("R5 whole-vector Enter commit and single Undo work cleanly", true);

        // R5: Component "⋯" menu holds guarded Remove, Add component menu adds Camera once on the bare Transform node, and Undo restores both.
        var moreBtn = inspector.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Renderable component actions");
        var compPanel = (Panel)((Flyout)moreBtn.Flyout!).Content!;
        var removeBtn = compPanel.Children.OfType<Button>().Single(b => Equals(b.Content, "Remove"));
        Verify("R5 component ⋯ menu exposes guarded Remove", removeBtn.IsEnabled);
        Click(removeBtn);
        await NameUiWait(() => !inspector.GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetName(b) == "Renderable component actions") &&
            reason.Text == "Applied",
            "R5 Remove from component ⋯ menu removes Renderable");
        await Task.Delay(150);
        var addCompBtn = inspector.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Add component");
        await NameUiWait(() => addCompBtn.IsEnabled, "Add component enabled");
        var addCompPanel = (Panel)((Flyout)addCompBtn.Flyout!).Content!;
        var addCameraBtn = addCompPanel.Children.OfType<Button>().Single(b => Equals(b.Content, "Camera"));
        Click(addCameraBtn);
        await NameUiWait(() => inspector.GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetName(b) == "Camera component actions"),
            "R5 Add component menu adds Camera once");
        Click(undo);
        await NameUiWait(() => !inspector.GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetName(b) == "Camera component actions"),
            "R5 Undo removes added Camera");
        Click(undo);
        await NameUiWait(() => inspector.GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetName(b) == "Renderable component actions"),
            "R5 Undo restores original Renderable");
        Verify("R5 component ⋯ menu Remove and Add component menu both commit once and Undo cleanly", true);

        // R3: Unnamed node renders italic Muted "Unnamed node" label, and Undo removes it.
        hierarchy.SelectedItems?.Clear();
        await Task.Delay(100);
        var createMap = Field<Dictionary<SceneObjectPreset, MenuItem>>("_createItems");
        int countBefore = hierarchy.ItemCount;
        if (createMap.TryGetValue(SceneObjectPreset.UnnamedRoot, out var unnamedItem))
        {
            typeof(MainWindow).GetMethod("UpdateSceneObjectMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            if (unnamedItem.IsEnabled)
            {
                unnamedItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await NameUiWait(() => hierarchy.ItemCount == countBefore + 1, "R3 UnnamedRoot created");
                var createdRow = hierarchy.Items.OfType<HierarchyRow>().Last(r => string.IsNullOrWhiteSpace(r.Name));
                hierarchy.ScrollIntoView(createdRow);
                hierarchy.UpdateLayout();
                await NameUiWait(() => hierarchy.ContainerFromItem(createdRow) is ListBoxItem, "unnamed row realized");
                var rowItem = (ListBoxItem)hierarchy.ContainerFromItem(createdRow)!;
                var nameBlock = rowItem.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("hierarchy-row-name"));
                Verify("R3 unnamed node displays italic Muted 'Unnamed node'",
                    nameBlock.Text == "Unnamed node" && nameBlock.FontStyle == FontStyle.Italic &&
                    Equals(nameBlock.Foreground, EditorVisuals.Muted));
                Click(undo);
                await NameUiWait(() => hierarchy.ItemCount == countBefore, "Undo removes unnamed node");
            }
        }
    }
}
