using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Gameplay.Assets;

namespace Atlantis.Editor;

// Spec 0201 R2 / ADR 0242 D1: cached vector line icons and reusable visual primitives
// (menu rows with shortcuts, semantic component headers, asset type chips, CheckBox ToggleSwitch).
internal static partial class EditorVisuals
{
    private static readonly Dictionary<(string Path, double Stroke), Geometry> Icons = new();

    private static PathIcon LineIcon(string path, double stroke = 1.05, IBrush? foreground = null, double size = 14)
    {
        var key = (path, stroke);
        if (!Icons.TryGetValue(key, out Geometry? geometry))
        {
            geometry = stroke <= 0
                ? Geometry.Parse(path)
                : Geometry.Parse(path).GetWidenedGeometry(new Pen(Muted, stroke, lineCap: PenLineCap.Round));
            Icons.Add(key, geometry);
        }
        // PathIcon stretches tight geometry bounds edge-to-edge, whereas HTML's 24x24 Lucide SVGs
        // carry ~22% optical margin inside the icon box; scale line icons optically to match HTML.
        double optical = stroke <= 0 ? size : Math.Round(size * 0.78, 1);
        var icon = new PathIcon
        {
            Data = geometry,
            Width = optical,
            Height = optical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (foreground is not null) icon.Foreground = foreground;
        return icon;
    }

    internal static PathIcon FilledIcon(string path, IBrush foreground, double size = 16) =>
        LineIcon(path, 0, foreground, size);

    internal const string AtlantisMark = "M8,1.5 L1.5,14.5 H4.4 L8,7.2 L11.6,14.5 H14.5 Z";
    internal const string Branch = "M3,6 L8,11 13,6";
    internal const string ChevronRight = "M6,3 L11,8 6,13";
    internal const string Folder = "M2,5 H6 L8,7 H14 V13 H2 Z";
    internal const string FolderOpen = "M2,4.5 H6 L7.5,6 H13 V7.5 M2,13 L3.8,7.5 H14.5 L12.7,13 Z";
    internal const string Camera = "M2,5 H10 V12 H2 Z M10,7 L14,5 V12 L10,10";
    internal const string RenderDocCapture = "M2.5,5.5 V3.5 H5.5 M10.5,3.5 H13.5 V5.5 M13.5,10.5 V12.5 H10.5 M5.5,12.5 H2.5 V10.5 M8,5.2 A2.8,2.8 0 1,0 8,10.8 A2.8,2.8 0 1,0 8,5.2";
    internal const string FocusSelection = "M2,6 V2 H6 M10,2 H14 V6 M14,10 V14 H10 M6,14 H2 V10 M6,8 H10 M8,6 V10";
    internal const string Screen = "M1,3 H15 V12 H1 Z M5,14 H11";
    internal const string Clear = "M4,4 L12,12 M12,4 L4,12";
    internal const string WarningMark = "M8,1.5 L15,14 H1 Z M8,5 V9 M8,11.5 V12";
    internal const string Light = "M8,2 V4 M8,12 V14 M2,8 H4 M12,8 H14 M4,4 L5,5 M11,11 L12,12 M4,12 L5,11 M11,5 L12,4 M8,5 A3,3 0 0,1 8,11 A3,3 0 0,1 8,5";
    internal const string Cube = "M8,2 L14,5.5 14,11 8,14.5 2,11 2,5.5 Z M2,5.5 L8,9 14,5.5 M8,9 L8,14.5";
    internal const string Material = "M8,2 L14,6 8,10 2,6 Z M2,9 L8,13 14,9";
    internal const string File = "M4,2 H9 L13,6 V14 H4 Z M9,2 V6 H13 M6,10 H11";
    internal const string Save = "M3,2 H10.5 L13,4.5 V14 H3 Z M5,2 V6 H11 V2.5 M5,14 V9 H11 V14";
    internal const string Play = "M5,3 L13,8 5,13 Z";
    internal const string Pause = "M5,3 V13 M11,3 V13";
    internal const string Step = "M3,3 L10,8 3,13 Z M13,3 V13";
    internal const string StopSquare = "M4.5,4.5 H11.5 V11.5 H4.5 Z";
    internal const string Undo = "M6,4 L2.5,7.5 6,11 M3,7.5 H9 A4,4 0 0 1 13,11.5";
    internal const string Redo = "M10,4 L13.5,7.5 10,11 M13,7.5 H7 A4,4 0 0 0 3,11.5";
    internal const string Plus = "M8,3 V13 M3,8 H13";
    internal const string Sliders = "M2,4 H14 M2,8 H14 M2,12 H14 M5,2.5 V5.5 M10,6.5 V9.5 M7,10.5 V13.5";
    internal const string Catalog = "M2,4 H14 V13 H2 Z M5,2 V4 M11,2 V4 M2,7 H14";
    internal const string Move = "M8,2 V14 M2,8 H14 M6,4 L8,2 10,4 M6,12 L8,14 10,12 M4,6 L2,8 4,10 M12,6 L14,8 12,10";
    internal const string Rotate = "M13.5,8 A5.5,5.5 0 1,1 11.8,4 M13.5,2.5 V5.5 H10.5";
    internal const string Scale = "M2.5,8 H8 V13.5 H2.5 Z M8.5,7.5 L13.5,2.5 M9.5,2.5 H13.5 V6.5";
    internal const string Globe = "M8,2 A6,6 0 1,0 8,14 A6,6 0 1,0 8,2 M2,8 H14 M8,2 C10.3,4.2 10.3,11.8 8,14 C5.7,11.8 5.7,4.2 8,2";
    internal const string LocalAxes = "M8,9 V2.5 M8,9 L13.5,12 M8,9 L2.5,12";
    internal const string Magnet = "M4,2.5 H6.5 V7.5 A1.5,1.5 0 0,0 9.5,7.5 V2.5 H12 V7.5 A4,4 0 0,1 4,7.5 Z M4,5 H6.5 M9.5,5 H12";
    internal const string BoxSelect = "M2.5,5.5 V2.5 H5.5 M10.5,2.5 H13.5 V5.5 M2.5,10.5 V13.5 H5.5 M9,9 L14,11.5 L11.8,12.2 L11,14.5 Z";
    internal const string Isolate = "M8,5.8 A2.2,2.2 0 1,0 8,10.2 A2.2,2.2 0 1,0 8,5.8 M8,2 A6,6 0 0,1 12.2,3.8 M14,8 A6,6 0 0,1 12.2,12.2 M8,14 A6,6 0 0,1 3.8,12.2 M2,8 A6,6 0 0,1 3.8,3.8";
    internal const string Chart = "M2,13.5 H14 M4,13.5 V8 M8,13.5 V3.5 M12,13.5 V6";
    internal const string Layout = "M2,3 H14 V13 H2 Z M6,3 V13 M10,3 V13";
    internal const string Upload = "M8,11 V3 M5,6 L8,3 11,6 M3,11 V13.5 H13 V11";
    internal const string Back = "M13,8 H3 M7,4 L3,8 7,12";
    internal const string Forward = "M3,8 H13 M9,4 L13,8 9,12";
    internal const string More = "M3.2,8 H4 M7.6,8 H8.4 M12,8 H12.8";
    internal const string Search = "M7,2.5 A4.5,4.5 0 1,0 7,11.5 A4.5,4.5 0 1,0 7,2.5 M10.5,10.5 L13.8,13.8";
    internal const string Filter = "M2.5,3.5 H13.5 L9.5,8.5 V13 L6.5,11.5 V8.5 Z";
    internal const string Check = "M3,8.5 L6.5,12 L13,4.5";
    internal const string Info = "M8,2 A6,6 0 1,0 8,14 A6,6 0 1,0 8,2 M8,7.5 V11.5 M8,5 V5.4";
    internal const string Tasks = "M6.5,4.5 H13.5 M6.5,8 H13.5 M6.5,11.5 H13.5 M2.5,4.5 L3.5,5.5 L5,3.8 M2.5,8 L3.5,9 L5,7.3 M3.5,11.5 H3.6";
    internal const string Terminal = "M2,3.5 H14 V12.5 H2 Z M5,6.5 L7.5,8 L5,9.5 M8.5,9.5 H11.5";

    // Spec 0201 R2: extended 14px semantic icon set.
    internal const string Sparkles = "M8,2 L9.4,6.2 L13.8,8 L9.4,9.8 L8,14 L6.6,9.8 L2.2,8 L6.6,6.2 Z";
    internal const string Eye = "M2,8 C3.6,4.8 5.8,3.8 8,3.8 C10.2,3.8 12.4,4.8 14,8 C12.4,11.2 10.2,12.2 8,12.2 C5.8,12.2 3.6,11.2 2,8 Z M8,6 A2,2 0 1,0 8,10 A2,2 0 1,0 8,6";
    internal const string EyeOff = "M2.5,2.5 L13.5,13.5 M2,8 C3.4,5.3 5.3,4 7.7,3.9 M14,8 C12.8,10.3 11.2,11.6 9.3,12.1 M6.3,6.3 A2,2 0 0,0 9.7,9.7";
    internal const string Duplicate = "M5.5,5.5 H13.5 V13.5 H5.5 Z M3,10.5 V3 H10.5";
    internal const string Trash = "M3,4.5 H13 M6,4.5 V2.8 H10 V4.5 M4.5,4.5 L5.2,13.2 H10.8 L11.5,4.5";
    internal const string Copy = "M5.5,4.5 H13 V13.5 H5.5 Z M3.5,11 V3 H10.5";
    internal const string Edit = "M11,2.5 L13.5,5 L6,12.5 H3.5 V10 Z";
    internal const string Reset = "M3,8 A5,5 0 1,1 4.6,11.6 M3,4.5 V8 H6.5";
    internal const string DropToSurface = "M8,2.5 V10.5 M5,7.5 L8,10.5 11,7.5 M3,13.2 H13";
    internal const string Texture = "M2.5,3 H13.5 V13 H2.5 Z M5.8,6.5 A1.1,1.1 0 1,0 5.8,6.51 M3,12 L6.5,8.5 9.5,11 11.5,9 13.5,11.5";
    internal const string Environment = "M8,2.5 A5.5,5.5 0 1,0 8,13.5 A5.5,5.5 0 1,0 8,2.5 M2.5,8 H13.5 M8,2.5 C10,4.5 10,11.5 8,13.5";
    internal const string Bookmark = "M4,2.5 H12 V13.5 L8,10.5 L4,13.5 Z";
    internal const string Compass = "M8,2 A6,6 0 1,0 8,14 A6,6 0 1,0 8,2 M10.8,5.2 L9,9 L5.2,10.8 L7,7 Z";
    internal const string NewFile = "M3.5,2 H9.5 L13,5.5 V14 H3.5 Z M8,7.5 V11.5 M6,9.5 H10";
    internal const string SaveAs = "M3,2.5 H10.5 L13,5 V13.5 H3 Z M6,9.5 H10 M8,7.5 V11.5";
    internal const string AlignSurface = "M8,2.5 L13.5,6 8,9.5 2.5,6 Z M2.5,12.5 H13.5";
    internal const string Eyedropper = "M11.5,2.5 L13.5,4.5 L6.5,11.5 L3,13 L4.5,9.5 Z";

    internal static IDataTemplate LabelTemplate(string path, string? shortLabel = null, bool showIcon = true) =>
        new FuncDataTemplate<string>((text, _) =>
        {
            var label = new TextBlock
            {
                Text = shortLabel ?? text,
                FontSize = 12,
                Margin = new Thickness(showIcon ? 5 : 0, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            return showIcon ? Columns("Auto,*", WorkspaceIcon(path, null, 13.5), label) : label;
        });

    internal static void Glyph(Button button, string path, string? shortLabel = null) =>
        button.ContentTemplate = LabelTemplate(path, shortLabel);

    internal static PathIcon WorkspaceIcon(string path, IBrush? foreground = null, double size = 14) =>
        LineIcon(path, path == More ? 1.55 : 1.05, foreground, size);

    internal static Control WorkspaceLabel(string path, string text, IBrush? iconForeground = null, double iconSize = 14, double fontSize = 12)
    {
        if (text.Length == 0) return WorkspaceIcon(path, iconForeground, iconSize);
        var label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
        };
        return Columns("Auto,Auto", WorkspaceIcon(path, iconForeground, iconSize), label);
    }

    internal static void WorkspaceGlyph(Button button, string path, string? label = null)
    {
        button.Classes.Add("workspace-command");
        button.ContentTemplate = new FuncDataTemplate<string>((text, _) => WorkspaceLabel(path, label ?? text ?? ""));
    }

    internal static void WorkspaceGlyph(ToggleButton button, string path, string? label = null)
    {
        button.Classes.Add("workspace-command");
        button.ContentTemplate = new FuncDataTemplate<string>((text, _) => WorkspaceLabel(path, label ?? text ?? ""));
    }

    // Spec 0201 R2: 3-column menu row (16px icon | label | right-aligned monospace shortcut).
    internal static Control MenuRow(string? iconPath, string labelText, string? shortcut = null, IBrush? iconForeground = null)
    {
        Control iconSlot = iconPath is not null
            ? WorkspaceIcon(iconPath, iconForeground ?? Muted, 14)
            : new Border { Width = 14, Height = 14 };
        var label = new TextBlock
        {
            Text = labelText,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 12, 0),
        };
        if (string.IsNullOrEmpty(shortcut))
            return Columns("16,*", iconSlot, label);

        var kbd = new Border
        {
            Background = AlphaBrush(0x0D, 0xFFFFFF),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = shortcut,
                FontFamily = MonoFont,
                FontSize = 10.5,
                Foreground = Subtle,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        return Columns("16,*,Auto", iconSlot, label, kbd);
    }

    internal static (string Icon, IBrush Tint) ComponentVisual(string componentName) => componentName switch
    {
        "Transform" => (Move, TypeMesh),
        "Renderable" => (Cube, TypeMesh),
        "Light" => (Light, TypeLight),
        "Camera" => (Camera, TypeCamera),
        _ => (Sliders, Accent),
    };

    internal static (string Icon, IBrush Tint, IBrush SoftBg) AssetVisual(AssetType type) => type switch
    {
        AssetType.Mesh => (Cube, TypeMesh, TypeMeshSoft),
        AssetType.Material => (Material, TypeMaterial, TypeMaterialSoft),
        AssetType.Texture => (Texture, TypeTexture, TypeTextureSoft),
        AssetType.Environment => (Environment, TypeEnvironment, TypeEnvironmentSoft),
        AssetType.Scene => (File, TypeScene, TypeSceneSoft),
        _ => (File, Muted, Raised),
    };

    internal static Border AssetIconBox(AssetType type)
    {
        var (icon, tint, soft) = AssetVisual(type);
        return new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            Background = soft,
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceIcon(icon, tint, 14),
        };
    }

    internal static Border AssetTypeChip(AssetType type, string kindText)
    {
        var (_, tint, soft) = AssetVisual(type);
        return new Border
        {
            Background = soft,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(7, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = kindText,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = tint,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    // Spec 0201 R3 / ADR 0242 D2: modern pill ToggleSwitch template rendered on CheckBox
    // so OfType<CheckBox>() accessibility and UI test selectors remain 100% compatible.
    internal static IControlTemplate SwitchTemplate() => new FuncControlTemplate<CheckBox>((checkBox, scope) =>
    {
        var thumb = new Ellipse
        {
            Name = "PART_SwitchThumb",
            Width = 12,
            Height = 12,
            Fill = Muted,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
        };
        var track = new Border
        {
            Name = "PART_SwitchTrack",
            Width = 34,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = Inset,
            BorderBrush = LineStrong,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = thumb,
        };
        var content = new Avalonia.Controls.Presenters.ContentPresenter
        {
            Name = "PART_ContentPresenter",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            [!Avalonia.Controls.Presenters.ContentPresenter.ContentProperty] = checkBox[!ContentControl.ContentProperty],
            [!Avalonia.Controls.Presenters.ContentPresenter.ContentTemplateProperty] = checkBox[!ContentControl.ContentTemplateProperty],
        };
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { track, content },
        };
        return panel;
    });
}
