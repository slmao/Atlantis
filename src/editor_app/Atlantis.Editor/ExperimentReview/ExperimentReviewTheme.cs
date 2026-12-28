using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.UiEditor;

namespace Atlantis.Editor.ExperimentReview;

// Semantic protection and candidate-review palette aligned with UiEditorTheme (Spec 0349 R3).
internal static class ExperimentReviewTheme
{
    internal static readonly IBrush LockedFill = new SolidColorBrush(Color.FromRgb(0xE0, 0x52, 0x52));
    internal static readonly IBrush LockedSoft = new SolidColorBrush(Color.FromArgb(0x30, 0xE0, 0x52, 0x52));
    internal static readonly IBrush WritableFill = new SolidColorBrush(Color.FromRgb(0x2E, 0xC4, 0xB6));
    internal static readonly IBrush WritableSoft = new SolidColorBrush(Color.FromArgb(0x30, 0x2E, 0xC4, 0xB6));
    internal static readonly IBrush ChangedFill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    internal static readonly IBrush ChangedSoft = new SolidColorBrush(Color.FromArgb(0x34, 0xF5, 0x9E, 0x0B));
    internal static readonly IBrush VerifiedFill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    internal static readonly IBrush StaleFill = new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16));
    internal static readonly IBrush ReadOnlyFill = new SolidColorBrush(Color.FromRgb(0x7C, 0x84, 0x96));
    internal static readonly IBrush GridStroke = new SolidColorBrush(Color.FromArgb(0x2A, 0x94, 0xA3, 0xB8));
    internal static readonly IBrush GhostStroke = new SolidColorBrush(Color.FromArgb(0xCC, 0xF5, 0x9E, 0x0B));

    internal static Button MakeButton(string text, Action onClick, bool primary = false, string? tooltip = null)
    {
        var btn = new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(10, 2),
            FontSize = 11.5,
            FontFamily = UiEditorTheme.UiFont,
            Background = primary ? UiEditorTheme.Primary : UiEditorTheme.RaisedBg,
            Foreground = UiEditorTheme.Ink,
            BorderBrush = primary ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrEmpty(tooltip)) ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static Border MakePill(string text, IBrush bg, IBrush fg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(7, 1.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = fg,
        },
    };

    internal static TextBlock MakeSectionHeader(string title) => new()
    {
        Text = title.ToUpperInvariant(),
        FontSize = 10.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = UiEditorTheme.Subtle,
        Margin = new Thickness(0, 2, 0, 4),
    };
}
