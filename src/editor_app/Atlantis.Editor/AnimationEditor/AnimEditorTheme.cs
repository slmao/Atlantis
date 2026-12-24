using System;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor.AnimationEditor;

// Animation Editor visual tokens and compact control builders layered directly on UiEditorTheme (Spec 0297 R2).
internal static class AnimEditorTheme
{
    internal static readonly IBrush PurpleSolid = UiEditorTheme.Solid(0x7C3AED);
    internal static readonly IBrush PurpleBannerBg = UiEditorTheme.Solid(0x1B152B);
    internal static readonly IBrush Orange = UiEditorTheme.Solid(0xFB923C);
    internal static readonly IBrush OrangeSoft = UiEditorTheme.Alpha(0x26, 0xFB923C);
    internal static readonly IBrush OrangeBorder = UiEditorTheme.Alpha(0x88, 0xFB923C);
    internal static readonly IBrush Pink = UiEditorTheme.Solid(0xF472B6);
    internal static readonly IBrush Teal = UiEditorTheme.Solid(0x2DD4BF);
    internal static readonly IBrush AxisZ = UiEditorTheme.AxisW;

    // 24x24 Lucide-style vector icon paths.
    internal const string IconFilm = "M4 4h16v16H4z M8 4v16 M16 4v16 M4 9h4 M4 15h4 M16 9h4 M16 15h4";
    internal const string IconGraph = "M5 5h5v5H5z M14 14h5v5h-5z M10 7.5h4a2 2 0 0 1 2 2V14";
    internal const string IconDebug = "M12 8v8 M8 12h8 M5 6l3 2 M19 6l-3 2 M4 13h3 M17 13h3 M6 19l2-2 M18 19l-2-2 M9 7a3 3 0 0 1 6 0v7a3 3 0 0 1-6 0z";
    internal const string IconPause = "M7 5h3v14H7z M14 5h3v14h-3z";
    internal const string IconStepBack = "M6 5v14 M18 6l-8 6 8 6z";
    internal const string IconStepFwd = "M18 5v14 M6 6l8 6-8 6z";
    internal const string IconLoop = "M17 2l4 4-4 4 M3 11v-1a4 4 0 0 1 4-4h14 M7 22l-4-4 4-4 M21 13v1a4 4 0 0 1-4 4H3";
    internal const string IconBone = "M17 10c.7-.7 1.7-1 2.5-.7 1 .3 1.7 1.3 1.5 2.4-.2.9-.9 1.6-1.8 1.8-.3.9-1 1.6-1.9 1.7-1.1.1-2.1-.6-2.4-1.6l-5.5 5.5c.3 1-.3 2.1-1.3 2.5-1 .3-2.1-.1-2.6-1-.9-.2-1.7-.9-1.9-1.9-.2-1 .3-2.1 1.2-2.6l5.5-5.5c-1-.3-1.7-1.3-1.6-2.4.1-.9.8-1.6 1.7-1.9.2-.9.9-1.6 1.8-1.8 1.1-.2 2.1.5 2.4 1.5.3.8 0 1.8-.7 2.5z";
    internal const string IconTrajectory = "M3 18c4-8 8-12 12-6s5-4 6-8 M18 4h3v3";
    internal const string IconSocket = "M12 3v6 M12 15v6 M3 12h6 M15 12h6 M12 9a3 3 0 1 1 0 6 3 3 0 0 1 0-6z";
    internal const string IconLock = "M6 11h12v9H6z M8 11V8a4 4 0 0 1 8 0v3";
    internal const string IconUnlock = "M6 11h12v9H6z M8 11V8a4 4 0 0 1 7.6-1.6";
    internal const string IconPlus = "M12 5v14 M5 12h14";
    internal const string IconTrash = "M3 6h18 M8 6V4h8v2 M6 6l1 14h10l1-14";
    internal const string IconResetCam = "M3 12a9 9 0 1 0 3-6.7L3 8 M3 3v5h5";
    internal const string IconCheck = "M5 13l4 4L19 7";
    internal const string IconAlert = "M12 3L2 20h20z M12 9v5 M12 17h.01";
    internal const string IconSliders = "M4 6h16 M4 12h16 M4 18h16 M9 4v4 M15 10v4 M11 16v4";
    internal const string IconLayers = "M12 2L2 7l10 5 10-5z M2 12l10 5 10-5 M2 17l10 5 10-5";

    internal static IBrush TrackColor(string? trackName)
    {
        if (string.IsNullOrWhiteSpace(trackName)) return UiEditorTheme.AccentLight;
        string t = trackName.ToLowerInvariant();
        if (t.Contains("foot", StringComparison.Ordinal) || t.Contains("step", StringComparison.Ordinal)) return UiEditorTheme.Cyan;
        if (t.Contains("combat", StringComparison.Ordinal) || t.Contains("hit", StringComparison.Ordinal) || t.Contains("attack", StringComparison.Ordinal)) return Orange;
        if (t.Contains("audio", StringComparison.Ordinal) || t.Contains("sfx", StringComparison.Ordinal) || t.Contains("sound", StringComparison.Ordinal)) return UiEditorTheme.ComponentAccent;
        if (t.Contains("vfx", StringComparison.Ordinal) || t.Contains("fx", StringComparison.Ordinal)) return Pink;
        if (t.Contains("cam", StringComparison.Ordinal)) return UiEditorTheme.Success;
        return Teal;
    }

    internal static IBrush StateAccent(string? stateName, bool isBlend1D)
    {
        if (isBlend1D) return UiEditorTheme.ComponentAccent;
        if (string.IsNullOrWhiteSpace(stateName)) return UiEditorTheme.PrimaryBorder;
        string s = stateName.ToLowerInvariant();
        if (s.Contains("idle", StringComparison.Ordinal)) return UiEditorTheme.Cyan;
        if (s.Contains("attack", StringComparison.Ordinal) || s.Contains("hit", StringComparison.Ordinal) || s.Contains("slash", StringComparison.Ordinal)) return Orange;
        if (s.Contains("jump", StringComparison.Ordinal) || s.Contains("air", StringComparison.Ordinal) || s.Contains("fall", StringComparison.Ordinal)) return UiEditorTheme.Success;
        if (s.Contains("death", StringComparison.Ordinal) || s.Contains("dead", StringComparison.Ordinal)) return UiEditorTheme.Error;
        return UiEditorTheme.PrimaryBorder;
    }

    internal static Button MakeToolButton(string? iconPath, string label, Action onClick, bool primary = false, bool filledIcon = false, double height = 27)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, primary ? Brushes.White : UiEditorTheme.Muted, 12.5, filledIcon));
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = primary ? FontWeight.SemiBold : FontWeight.Medium,
            Foreground = primary ? Brushes.White : UiEditorTheme.Ink,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var btn = new Button
        {
            Content = row,
            Height = height,
            MinHeight = height,
            Padding = new Thickness(9, 0),
            Background = primary ? UiEditorTheme.Primary : UiEditorTheme.RaisedBg,
            BorderBrush = primary ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static Button MakeGhostButton(string? iconPath, string label, Action onClick, string? tooltip = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Muted, 13));
        row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = row,
            Height = 27,
            MinHeight = 27,
            Padding = new Thickness(8, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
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
            Content = UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Ink, 13, filled),
            Width = 28,
            Height = 27,
            MinHeight = 27,
            Padding = new Thickness(0),
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static ToggleButton MakeOverlayToggle(string label, bool initial, Action<bool> onChanged, string? iconPath = null)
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
            Padding = new Thickness(8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyToggleStyle(tb);
        tb.IsCheckedChanged += (_, _) =>
        {
            ApplyToggleStyle(tb);
            onChanged(tb.IsChecked == true);
        };
        return tb;
    }

    internal static void ApplyToggleStyle(ToggleButton tb)
    {
        bool on = tb.IsChecked == true;
        tb.Background = on ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg;
        tb.BorderBrush = on ? UiEditorTheme.AccentBorder : UiEditorTheme.LineStrong;
        tb.Foreground = on ? UiEditorTheme.AccentLight : UiEditorTheme.Muted;
    }

    internal static Button MakeSegmentButton(string? iconPath, string label, Action onClick, bool filledIcon = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (iconPath is not null)
            row.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Muted, 12, filledIcon));
        row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = row,
            Height = 23,
            MinHeight = 23,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static void SetSegmentActive(Button btn, bool active, bool isDebugAccent = false)
    {
        btn.Background = active ? (isDebugAccent ? PurpleSolid : UiEditorTheme.Primary) : Brushes.Transparent;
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

    internal static TextBlock MakeSectionHeading(string text) => new()
    {
        Text = text,
        FontSize = 10.5,
        FontWeight = FontWeight.Bold,
        LetterSpacing = 0.5,
        Foreground = UiEditorTheme.Subtle,
        Margin = new Thickness(2, 4, 0, 2),
    };

    internal static Grid MakePropRow(string label, Control editor, double labelWidth = 86)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{labelWidth},*") };
        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = UiEditorTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(editor, 1);
        g.Children.Add(lbl);
        g.Children.Add(editor);
        return g;
    }

    internal static TextBox MakeMonoInput(string text, bool readOnly = false) => new()
    {
        Text = text,
        IsReadOnly = readOnly,
        Height = 26,
        MinHeight = 26,
        FontSize = 11.5,
        FontFamily = UiEditorTheme.MonoFont,
        Background = UiEditorTheme.InsetBg,
        BorderBrush = UiEditorTheme.LineStrong,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(6, 2),
        VerticalContentAlignment = VerticalAlignment.Center,
    };
}
