using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Studio visual helpers and Lucide-style icons for VFX Editor, reusing UiEditorTheme tokens (Spec 0304 / Spec 0250 / Spec 0297).
internal static class VfxEditorTheme
{
    internal static readonly IBrush VioletSolid = UiEditorTheme.Solid(0x7C3AED);
    internal static readonly IBrush VioletSoft = UiEditorTheme.Alpha(0x34, 0x7C3AED);
    internal static readonly IBrush VioletBorder = UiEditorTheme.Alpha(0x90, 0xB68BF5);
    internal static readonly IBrush VioletText = UiEditorTheme.Solid(0xE9D5FF);

    internal static readonly IBrush OrangeAccent = UiEditorTheme.Solid(0xFB923C);
    internal static readonly IBrush OrangeSoft = UiEditorTheme.Alpha(0x2E, 0xFB923C);
    internal static readonly IBrush OrangeBorder = UiEditorTheme.Alpha(0x99, 0xFB923C);
    internal static readonly IBrush OrangeText = UiEditorTheme.Solid(0xFDBA74);

    internal static readonly IBrush PinkAccent = UiEditorTheme.Solid(0xF472B6);
    internal static readonly IBrush PinkSoft = UiEditorTheme.Alpha(0x28, 0xF472B6);
    internal static readonly IBrush PinkText = UiEditorTheme.Solid(0xF9A8D4);

    internal static readonly IBrush HudBg = UiEditorTheme.Alpha(0xD8, 0x111216);
    internal static readonly IBrush HudBorder = UiEditorTheme.Alpha(0xD0, 0x353947);

    // Compact 24x24 Lucide-style SVG path data.
    internal const string IconFlame = "M12 2c.5 4.2-2.5 6.4-2.5 9.8a4.5 4.5 0 0 0 9 0c0-2.7-1.6-4.7-2.6-6.2-.2 1.8-1.4 3-2.5 3.2.5-2.6.2-5.1-1.4-6.8Z";
    internal const string IconCube = "M12 3l9 4.5v9L12 21l-9-4.5v-9L12 3z M12 12l9-4.5 M12 12v9 M12 12L3 7.5";
    internal const string IconSplit = "M3 4h18v16H3z M12 4v16";
    internal const string IconShield = "M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z M9 12l2 2 4-4";
    internal const string IconSparkles = "M12 3l1.9 5.8 5.8 1.9-5.8 1.9L12 18.4l-1.9-5.8-5.8-1.9 5.8-1.9z";
    internal const string IconPause = "M6 4h4v16H6z M14 4h4v16h-4z";
    internal const string IconStepBack = "M19 20L9 12l10-8v16z M5 19V5";
    internal const string IconStepFwd = "M5 4l10 8-10 8V4z M19 5v14";
    internal const string IconLoop = "M17 2l4 4-4 4 M3 11v-1a4 4 0 0 1 4-4h14 M7 22l-4-4 4-4 M21 13v1a4 4 0 0 1-4 4H3";
    internal const string IconGrid = "M3 3h18v18H3z M3 9h18 M3 15h18 M9 3v18 M15 3v18";
    internal const string IconSun = "M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8z M12 2v2 M12 20v2 M4.9 4.9l1.4 1.4 M17.7 17.7l1.4 1.4 M2 12h2 M20 12h2 M6.3 17.7l-1.4 1.4 M19.1 4.9l-1.4 1.4";
    internal const string IconResetCam = "M3 12a9 9 0 1 0 9-9 9.7 9.7 0 0 0-6.7 2.7L3 8 M3 3v5h5";
    internal const string IconPlus = "M12 5v14 M5 12h14";
    internal const string IconLock = "M5 11h14v10H5z M8 11V7a4 4 0 0 1 8 0v4";
    internal const string IconUnlock = "M5 11h14v10H5z M8 11V7a4 4 0 0 1 7.7-1.5";
    internal const string IconEye = "M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7-10-7-10-7z M12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6z";
    internal const string IconEyeOff = "M3 3l18 18 M10.6 10.6a2 2 0 0 0 2.8 2.8 M9.9 5.2A10.7 10.7 0 0 1 12 5c6.5 0 10 7 10 7a16.8 16.8 0 0 1-3.3 4.3 M6.2 6.2A17.6 17.6 0 0 0 2 12s3.5 7 10 7a10.4 10.4 0 0 0 4.3-.9";
    internal const string IconWrench = "M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.8-3.8a6 6 0 0 1-8 8l-6.9 6.9a2.1 2.1 0 0 1-3-3l6.9-6.9a6 6 0 0 1 8-8z";
    internal const string IconMonitor = "M2 3h20v14H2z M8 21h8 M12 17v4";
    internal const string IconClock = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20z M12 6v6l4 2";
    internal const string IconTerminal = "M4 17l6-6-6-6 M12 19h8";
    internal const string IconChevronDown = "M6 9l6 6 6-6";
    internal const string IconChevronUp = "M18 15l-6-6-6 6";
    internal const string IconCopy = "M8 8h12v12H8z M4 16V4h12";
    internal const string IconTrash = "M3 6h18 M8 6V4h8v2 M6 6l1 14h10l1-14";
    internal const string IconGizmo = "M12 2v20 M2 12h20 M12 12m-6 0a6 6 0 1 0 12 0a6 6 0 1 0-12 0";
    internal const string IconLink = "M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71 M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71";

    internal static IBrush RenderModeBrush(VfxRenderKind mode) => mode switch
    {
        VfxRenderKind.Billboard => UiEditorTheme.Cyan,
        VfxRenderKind.StretchedBillboard => OrangeAccent,
        VfxRenderKind.Ribbon => PinkAccent,
        VfxRenderKind.Mesh => UiEditorTheme.Success,
        _ => UiEditorTheme.AccentLight,
    };

    internal static IBrush TemplateAccent(string docOrTemplateId)
    {
        if (docOrTemplateId.Contains("ember", StringComparison.OrdinalIgnoreCase)) return OrangeAccent;
        if (docOrTemplateId.Contains("firework", StringComparison.OrdinalIgnoreCase)) return PinkAccent;
        if (docOrTemplateId.Contains("arcane", StringComparison.OrdinalIgnoreCase)) return UiEditorTheme.ComponentAccent;
        if (docOrTemplateId.Contains("mesh", StringComparison.OrdinalIgnoreCase)) return UiEditorTheme.Success;
        if (docOrTemplateId.Contains("ribbon", StringComparison.OrdinalIgnoreCase)) return UiEditorTheme.Cyan;
        if (docOrTemplateId.Contains("debris", StringComparison.OrdinalIgnoreCase)) return UiEditorTheme.Warning;
        return OrangeAccent;
    }

    internal static string ShortTemplateLabel(string templateName) => templateName switch
    {
        "impact_metal" => "Impact Metal",
        "gpu_ember_storm" => "GPU Ember Storm",
        "firework_burst" => "Firework Burst",
        "arcane_vortex" => "Arcane Vortex",
        "custom_mesh_barrage" => "3D Mesh Barrage",
        "ribbon_trail" => "Ribbon Trail",
        "debris_shatter" => "Debris Shatter",
        _ => templateName,
    };

    internal static Button MakeToolButton(
        string? iconPath,
        string label,
        Action onClick,
        bool primary = false,
        bool aiAccent = false,
        bool okAccent = false,
        bool dangerAccent = false,
        bool filledIcon = false,
        string? tooltip = null)
    {
        IBrush fg = primary ? Brushes.White
            : aiAccent ? VioletText
            : okAccent ? UiEditorTheme.SuccessText
            : dangerAccent ? UiEditorTheme.ErrorText
            : UiEditorTheme.Ink;
        IBrush bg = primary ? UiEditorTheme.Primary
            : aiAccent ? VioletSoft
            : okAccent ? UiEditorTheme.SuccessSoft
            : dangerAccent ? UiEditorTheme.ErrorSoft
            : UiEditorTheme.RaisedBg;
        IBrush border = primary ? UiEditorTheme.PrimaryBorder
            : aiAccent ? VioletBorder
            : okAccent ? UiEditorTheme.SuccessBorder
            : dangerAccent ? UiEditorTheme.ErrorBorder
            : UiEditorTheme.LineStrong;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, fg, 12, filledIcon));
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = (primary || aiAccent || okAccent) ? FontWeight.SemiBold : FontWeight.Medium,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var btn = new Button
        {
            Content = row,
            Height = 27,
            MinHeight = 27,
            Padding = new Thickness(7, 0),
            CornerRadius = new CornerRadius(6),
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (tooltip is not null) ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static Button MakeIconButton(string iconPath, string tooltip, Action onClick, bool filled = false)
    {
        var btn = new Button
        {
            Content = UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Muted, 12.5, filled),
            Width = 27,
            Height = 27,
            MinWidth = 27,
            MinHeight = 27,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static ToggleButton MakeOverlayToggle(string label, bool initial, Action<bool> onChanged, string? iconPath = null, bool warnAccent = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Subtle, 11.5));
        row.Children.Add(new TextBlock { Text = label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        var tb = new ToggleButton
        {
            Content = row,
            IsChecked = initial,
            Height = 27,
            MinHeight = 27,
            Padding = new Thickness(6.5, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyToggleStyle(tb, warnAccent);
        tb.IsCheckedChanged += (_, _) =>
        {
            ApplyToggleStyle(tb, warnAccent);
            onChanged(tb.IsChecked == true);
        };
        return tb;
    }

    internal static void ApplyToggleStyle(ToggleButton tb, bool warnAccent = false)
    {
        bool on = tb.IsChecked == true;
        if (on && warnAccent)
        {
            tb.Background = OrangeSoft;
            tb.BorderBrush = OrangeBorder;
            tb.Foreground = OrangeText;
        }
        else
        {
            tb.Background = on ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg;
            tb.BorderBrush = on ? UiEditorTheme.AccentBorder : UiEditorTheme.LineStrong;
            tb.Foreground = on ? UiEditorTheme.AccentLight : UiEditorTheme.Muted;
        }
    }

    internal static Button MakeSegmentButton(string? iconPath, string label, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Muted, 11.5));
        row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = row,
            Height = 23,
            MinHeight = 23,
            Padding = new Thickness(7, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static void SetSegmentActive(Button btn, bool active, bool violetAccent = false)
    {
        btn.Background = active ? (violetAccent ? VioletSolid : UiEditorTheme.Primary) : Brushes.Transparent;
        btn.Foreground = active ? Brushes.White : UiEditorTheme.Subtle;
        if (btn.Content is StackPanel sp)
        {
            foreach (Control c in sp.Children)
            {
                if (c is TextBlock tb) tb.Foreground = active ? Brushes.White : UiEditorTheme.Subtle;
            }
        }
    }

    internal static Border WrapSegmented(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (Control b in buttons) row.Children.Add(b);
        return new Border
        {
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row,
        };
    }

    internal static Border CreateHudPill(string text, IBrush? border = null, IBrush? fg = null) => new()
    {
        Background = HudBg,
        BorderBrush = border ?? HudBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(9, 3),
        IsHitTestVisible = false,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontFamily = UiEditorTheme.MonoFont,
            FontWeight = FontWeight.SemiBold,
            Foreground = fg ?? UiEditorTheme.Muted,
        },
    };

    internal static Border CreateStyledCard(string title, string? rightBadge, IBrush? rightFg, Control body, bool violetAccent = false)
    {
        Border card = UiEditorTheme.CreateCard(title, rightBadge, rightFg, body);
        if (violetAccent)
        {
            card.BorderBrush = VioletBorder;
            if (card.Child is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is Border hdr)
            {
                hdr.Background = UiEditorTheme.Alpha(0x28, 0x7C3AED);
                hdr.BorderBrush = UiEditorTheme.Alpha(0x50, 0xB68BF5);
            }
        }
        return card;
    }

    internal static Button MakeMiniChip(string label, Action onClick, bool violet = false)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                Foreground = violet ? VioletText : UiEditorTheme.Muted,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Height = 22,
            MinHeight = 22,
            Padding = new Thickness(7, 0),
            CornerRadius = new CornerRadius(5),
            Background = violet ? VioletSoft : UiEditorTheme.RaisedBg,
            BorderBrush = violet ? VioletBorder : UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static ComboBox MakeCompactCombo(string[] items, int selectedIndex, double width) => new()
    {
        ItemsSource = items,
        SelectedIndex = selectedIndex,
        Width = width,
        Height = 27,
        MinHeight = 27,
        FontSize = 11.5,
        FontFamily = UiEditorTheme.MonoFont,
        Background = UiEditorTheme.InsetBg,
        BorderBrush = UiEditorTheme.LineStrong,
        CornerRadius = new CornerRadius(6),
        VerticalContentAlignment = VerticalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
