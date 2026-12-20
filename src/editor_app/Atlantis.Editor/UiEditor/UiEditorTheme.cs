using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor.UiEditor;

// Studio presentation tokens and compact layout helpers aligned with EditorVisuals.cs (Spec 0250).
internal static class UiEditorTheme
{
    internal static readonly FontFamily UiFont = EditorVisuals.UiFont;
    internal static readonly FontFamily MonoFont = EditorVisuals.MonoFont;

    internal static readonly IBrush AppBg = Solid(0x0F1014);
    internal static readonly IBrush TitleBarBg = Solid(0x14151A);
    internal static readonly IBrush ToolbarBg = Solid(0x1D1F26);
    internal static readonly IBrush DockBg = Solid(0x17181D);
    internal static readonly IBrush PaneHeaderBg = Solid(0x1B1D24);
    internal static readonly IBrush CardBg = Solid(0x1A1C22);
    internal static readonly IBrush CardHeaderBg = Solid(0x1E2028);
    internal static readonly IBrush InsetBg = Solid(0x111216);
    internal static readonly IBrush RaisedBg = Solid(0x242731);
    internal static readonly IBrush HoverBg = Solid(0x2D313D);
    internal static readonly IBrush StageBg = Solid(0x0D0E12);
    internal static readonly IBrush RulerBg = Solid(0x14161C);
    internal static readonly IBrush DrawerBg = Solid(0x15161B);
    internal static readonly IBrush StatusBarBg = Solid(0x121318);
    internal static readonly IBrush ChipDarkBg = Solid(0x13151B);

    internal static readonly IBrush Line = Solid(0x272A34);
    internal static readonly IBrush LineSubtle = Solid(0x232630);
    internal static readonly IBrush LineStrong = Solid(0x353947);
    internal static readonly IBrush Edge = Solid(0x4B5163);

    internal static readonly IBrush Ink = Solid(0xEEF0F5);
    internal static readonly IBrush Muted = Solid(0xABB1BE);
    internal static readonly IBrush Subtle = Solid(0x8E95A6);
    internal static readonly IBrush Dim = Solid(0x7C8496);

    internal static readonly IBrush Primary = Solid(0x2867EB);
    internal static readonly IBrush PrimaryBorder = Solid(0x3B82F6);
    internal static readonly IBrush AccentLight = Solid(0x9EC5FF);
    internal static readonly IBrush AccentSoft = Alpha(0x33, 0x3B82F6);
    internal static readonly IBrush AccentBorder = Alpha(0x88, 0x60A5FA);

    internal static readonly IBrush Success = Solid(0x34C77B);
    internal static readonly IBrush SuccessText = Solid(0x6EE7B7);
    internal static readonly IBrush SuccessSoft = Alpha(0x22, 0x34C77B);
    internal static readonly IBrush SuccessBorder = Alpha(0x66, 0x34C77B);

    internal static readonly IBrush Warning = Solid(0xF0B03B);
    internal static readonly IBrush WarningText = Solid(0xFDE68A);
    internal static readonly IBrush WarningSoft = Alpha(0x24, 0xF0B03B);
    internal static readonly IBrush WarningBorder = Alpha(0x80, 0xF0B03B);

    internal static readonly IBrush Error = Solid(0xF05D5E);
    internal static readonly IBrush ErrorText = Solid(0xFCA5A5);
    internal static readonly IBrush ErrorSoft = Alpha(0x2E, 0xF05D5E);
    internal static readonly IBrush ErrorBorder = Alpha(0x88, 0xF05D5E);

    internal static readonly IBrush ComponentAccent = Solid(0xB68BF5);
    internal static readonly IBrush ComponentText = Solid(0xD8B4FE);
    internal static readonly IBrush ComponentSoft = Alpha(0x1C, 0xB68BF5);
    internal static readonly IBrush ComponentBorder = Alpha(0x58, 0xB68BF5);

    internal static readonly IBrush Cyan = Solid(0x38BDF8);
    internal static readonly IBrush CyanText = Solid(0x7DD3FC);
    internal static readonly IBrush CyanSoft = Alpha(0x20, 0x38BDF8);
    internal static readonly IBrush CyanBorder = Alpha(0x58, 0x38BDF8);

    internal static readonly IBrush AxisX = Alpha(0xD4, 0xE5534B);
    internal static readonly IBrush AxisY = Alpha(0xD4, 0x54B861);
    internal static readonly IBrush AxisW = Alpha(0xD4, 0x4C8BF5);
    internal static readonly IBrush AxisH = Alpha(0xD4, 0xB68BF5);

    internal static readonly IBrush PanelDot = Solid(0x38BDF8);
    internal static readonly IBrush StackDot = Solid(0x818CF8);
    internal static readonly IBrush TextDot = Solid(0x4ADE80);
    internal static readonly IBrush ButtonDot = Solid(0x6EA8FE);
    internal static readonly IBrush ImageDot = Solid(0xF472B6);
    internal static readonly IBrush ProgressDot = Solid(0xF0C44D);
    internal static readonly IBrush ScrollDot = Solid(0x2DD4BF);

    // Compact 24x24 Lucide-style SVG path strings for crisp DPI-independent vector icons.
    internal const string IconBrandGrid = "M3 3h7v7H3zM14 3h7v7h-7zM3 14h18v7H3z";
    internal const string IconNewFile = "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z M14 2v6h6 M12 18v-6 M9 15h6";
    internal const string IconFolder = "M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z";
    internal const string IconSave = "M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z M17 21v-8H7v8 M7 3v5h8";
    internal const string IconUndo = "M3 7v6h6 M21 17a9 9 0 0 0-9-9 9 9 0 0 0-6 2.3L3 13";
    internal const string IconRedo = "M21 7v6h-6 M3 17a9 9 0 0 1 9-9 9 9 0 0 1 6 2.3L21 13";
    internal const string IconEdit = "M12 20h9 M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z";
    internal const string IconPlay = "M6 4l14 8-14 8z";
    internal const string IconStop = "M6 6h12v12H6z";

    internal static IBrush Solid(uint rgb) => new SolidColorBrush(Color.FromUInt32(0xFF000000u | rgb));

    internal static IBrush Alpha(byte a, uint rgb) =>
        new SolidColorBrush(Color.FromUInt32(((uint)a << 24) | rgb));

    internal static IBrush WidgetAccent(string? typeOrComponent)
    {
        if (string.IsNullOrEmpty(typeOrComponent)) return PanelDot;
        if (typeOrComponent.Contains('@', StringComparison.Ordinal)) return ComponentAccent;
        return typeOrComponent switch
        {
            "Panel" => PanelDot,
            "Stack" => StackDot,
            "Text" => TextDot,
            "Button" => ButtonDot,
            "Image" => ImageDot,
            "ProgressBar" => ProgressDot,
            "ScrollView" => ScrollDot,
            "Toggle" => Success,
            "Slider" => Cyan,
            "Dropdown" => Warning,
            "InputField" => PrimaryBorder,
            "List" => StackDot,
            "Grid" => ComponentAccent,
            "Window" => Cyan,
            "Popup" => Warning,
            "Modal" => Error,
            "Tooltip" => SuccessText,
            _ => AccentLight,
        };
    }

    internal static Border CreateDot(IBrush color, double size = 7, double radius = 2) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(radius),
        Background = color,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal static Border CreatePill(string text, IBrush bg, IBrush border, IBrush fg, double fontSize = 10.5, bool mono = true, double radius = 5) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius),
        Padding = new Thickness(6, 1.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            Foreground = fg,
            FontSize = fontSize,
            FontFamily = mono ? MonoFont : UiFont,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    internal static Border CreatePaneHeader(string title, Control? right = null)
    {
        var dock = new DockPanel { LastChildFill = true };
        if (right is not null)
        {
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);
        }
        dock.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 0.5,
            Foreground = Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return new Border
        {
            Height = 32,
            Padding = new Thickness(10, 0),
            Background = PaneHeaderBg,
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = dock,
        };
    }

    internal static Border CreateCard(string title, string? rightBadge, IBrush? rightBadgeFg, Control body)
    {
        var headDock = new DockPanel();
        if (!string.IsNullOrEmpty(rightBadge))
        {
            var rText = new TextBlock
            {
                Text = rightBadge,
                FontSize = 10.5,
                FontFamily = MonoFont,
                Foreground = rightBadgeFg ?? CyanText,
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(rText, Dock.Right);
            headDock.Children.Add(rText);
        }
        headDock.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 0.4,
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var header = new Border
        {
            Background = CardHeaderBg,
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6),
            Child = headDock,
        };
        var bodyWrap = new Border
        {
            Padding = new Thickness(10),
            Child = body,
        };
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(bodyWrap);
        return new Border
        {
            Background = CardBg,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = stack,
        };
    }

    internal static Viewbox CreateIcon(string pathData, IBrush stroke, double size = 13, bool filled = false)
    {
        var path = new Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = filled ? null : stroke,
            Fill = filled ? stroke : null,
            StrokeThickness = 2.0,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 24,
            Height = 24,
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Child = path,
        };
    }

    internal static Border CreateAxisField(string axisTag, IBrush axisBrush, TextBox input)
    {
        input.BorderThickness = new Thickness(0);
        input.Background = Brushes.Transparent;
        input.MinHeight = 24;
        input.Height = 24;
        input.FontSize = 11.5;
        input.FontFamily = MonoFont;
        input.Padding = new Thickness(5, 2);
        input.VerticalContentAlignment = VerticalAlignment.Center;

        var tag = new Border
        {
            Width = 18,
            Background = axisBrush,
            Child = new TextBlock
            {
                Text = axisTag,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var dock = new DockPanel();
        DockPanel.SetDock(tag, Dock.Left);
        dock.Children.Add(tag);
        dock.Children.Add(input);
        return new Border
        {
            Height = 26,
            Background = InsetBg,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Child = dock,
        };
    }

    internal static Border CreateSeparatorV() => new()
    {
        Width = 1,
        Height = 18,
        Background = LineStrong,
        Margin = new Thickness(3, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal static bool TryResolveSwatch(string raw, out IBrush brush)
    {
        brush = Brushes.Transparent;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("#", StringComparison.Ordinal) && Color.TryParse(s, out Color parsed))
        {
            brush = new SolidColorBrush(parsed);
            return true;
        }
        if (s.StartsWith("$token:", StringComparison.Ordinal))
        {
            if (s.Contains("Gold", StringComparison.OrdinalIgnoreCase)) { brush = ProgressDot; return true; }
            if (s.Contains("Cyan", StringComparison.OrdinalIgnoreCase)) { brush = Cyan; return true; }
            if (s.Contains("Primary", StringComparison.OrdinalIgnoreCase) || s.Contains("Timer", StringComparison.OrdinalIgnoreCase)) { brush = Ink; return true; }
            if (s.Contains("Muted", StringComparison.OrdinalIgnoreCase)) { brush = Subtle; return true; }
            if (s.Contains("Surface", StringComparison.OrdinalIgnoreCase) || s.Contains("Backdrop", StringComparison.OrdinalIgnoreCase)) { brush = Solid(0x161E2E); return true; }
            if (s.Contains("Border", StringComparison.OrdinalIgnoreCase)) { brush = Cyan; return true; }
            if (s.Contains("Button", StringComparison.OrdinalIgnoreCase)) { brush = Primary; return true; }
        }
        return false;
    }
}
