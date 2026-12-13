using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor;

// Spec 0093 / Spec 0184 R6: presentation resources private to the Windows Editor App.
internal static class EditorVisuals
{
    internal static readonly IBrush Canvas = Brush(0x111113);
    internal static readonly IBrush Pane = Brush(0x19191C);
    internal static readonly IBrush Header = Brush(0x1F1F23);
    internal static readonly IBrush Raised = Brush(0x26262B);
    internal static readonly IBrush RaisedHover = Brush(0x2F2F35);
    internal static readonly IBrush Inset = Brush(0x131316);
    internal static readonly IBrush Line = Brush(0x2A2A30);
    internal static readonly IBrush LineStrong = Brush(0x383840);
    internal static readonly IBrush Edge = Brush(0x4E505B);
    internal static readonly IBrush Ink = Brush(0xECEDF0);
    internal static readonly IBrush Muted = Brush(0xB3B5BC);
    internal static readonly IBrush Subtle = Brush(0x8E9099);
    internal static readonly IBrush AccentFill = Brush(0x2D6FE6);
    internal static readonly IBrush AccentHover = Brush(0x2563D9);
    internal static readonly IBrush AccentPressed = Brush(0x1E55B8);
    internal static readonly IBrush Accent = Brush(0x9DC3FF);
    internal static readonly IBrush AccentSoft = AlphaBrush(0x33, 0x2D6FE6);
    internal static readonly IBrush AccentLine = AlphaBrush(0x99, 0x4687F5);
    internal static readonly IBrush Selected = AlphaBrush(0x33, 0x2D6FE6);
    internal static readonly IBrush Focus = Brush(0x6BA3FF);
    internal static readonly IBrush Success = Brush(0x3DBE7E);
    internal static readonly IBrush SuccessSoft = AlphaBrush(0x24, 0x3DBE7E);
    internal static readonly IBrush SuccessBorder = AlphaBrush(0x80, 0x3DBE7E);
    internal static readonly IBrush Warning = Brush(0xE9A93A);
    internal static readonly IBrush Error = Brush(0xEF5D58);
    internal static readonly IBrush ErrorText = Brush(0xFFB3B0);
    internal static readonly IBrush ApplyFailure = Brush(0x2E1B1C);
    internal static readonly IBrush ApplyFailureBorder = Brush(0x7A3434);
    internal static readonly IBrush ApplyFailureAction = AlphaBrush(0x40, 0xEF5D58);
    internal static readonly IBrush AxisX = Brush(0xE5534B);
    internal static readonly IBrush AxisY = Brush(0x5CBA62);
    internal static readonly IBrush AxisZ = Brush(0x4C8BF5);
    internal static readonly IBrush TypeFolder = Brush(0xC9A35A);
    internal static readonly IBrush TypeMesh = Brush(0x7FA8F0);
    internal static readonly IBrush TypeCamera = Brush(0xB48CF0);
    internal static readonly IBrush TypeLight = Brush(0xE8C552);
    internal static readonly IBrush BrandBlue = Brush(0x4C8BF5);

    private static IBrush Brush(uint rgb) => new SolidColorBrush(Color.FromUInt32(0xff000000 | rgb));
    private static IBrush AlphaBrush(byte alpha, uint rgb) =>
        new SolidColorBrush(Color.FromUInt32(((uint)alpha << 24) | rgb));

    internal static void Install(Application app)
    {
        app.RequestedThemeVariant = ThemeVariant.Dark;
        app.Resources["SystemAccentColor"] = Color.FromUInt32(0xff2d6fe6);
        app.Resources["SystemAccentColorLight1"] = Color.FromUInt32(0xff5592fa);
        app.Resources["SystemAccentColorLight2"] = Color.FromUInt32(0xff9dc3ff);
        app.Resources["SystemAccentColorDark1"] = Color.FromUInt32(0xff2563d9);
        app.Resources["ButtonBackground"] = Raised;
        app.Resources["ButtonBackgroundPointerOver"] = RaisedHover;
        app.Resources["ButtonBackgroundPressed"] = Selected;
        app.Resources["ButtonForeground"] = Ink;
        app.Resources["ButtonBorderBrush"] = LineStrong;
        app.Resources["ToggleButtonBackground"] = Raised;
        app.Resources["ToggleButtonBackgroundPointerOver"] = RaisedHover;
        app.Resources["ToggleButtonBackgroundChecked"] = AccentSoft;
        app.Resources["ToggleButtonBackgroundCheckedPointerOver"] = AccentSoft;
        app.Resources["ToggleButtonForegroundChecked"] = Accent;
        app.Resources["ToggleButtonBorderBrushChecked"] = AccentLine;
        app.Resources["ExpanderHeaderBackground"] = Header;
        app.Resources["ExpanderHeaderBackgroundPointerOver"] = Raised;
        app.Resources["ExpanderContentBackground"] = Pane;
        app.Resources["TextControlBackground"] = Inset;
        app.Resources["TextControlBackgroundPointerOver"] = Inset;
        app.Resources["TextControlBackgroundFocused"] = Inset;
        app.Resources["TextControlBorderBrush"] = Line;
        app.Resources["TextControlBorderBrushPointerOver"] = Edge;
        app.Resources["TextControlBorderBrushFocused"] = AccentFill;
        app.Resources["TextControlForeground"] = Ink;
        app.Resources["TextControlPlaceholderForeground"] = Subtle;
        app.Resources["ComboBoxBackground"] = Inset;
        app.Resources["ComboBoxBackgroundPointerOver"] = Raised;
        app.Resources["ComboBoxBorderBrush"] = Line;
        app.Resources["ComboBoxBorderBrushPointerOver"] = Edge;
        app.Resources["SystemControlHighlightListAccentLowBrush"] = Selected;
        app.Resources["SystemControlHighlightListAccentMediumBrush"] = Selected;
        app.Resources["SystemControlHighlightListLowBrush"] = AlphaBrush(0x14, 0xFFFFFF);
        app.Resources["FocusStrokeColorOuter"] = Color.FromUInt32(0xff6ba3ff);
        app.Resources["FlyoutPresenterBackground"] = Header;
        app.Resources["FlyoutBorderThemeBrush"] = LineStrong;

        app.Styles.Add(new Style(s => s.OfType<Window>())
        {
            Setters =
            {
                new Setter(Window.BackgroundProperty, Canvas),
                new Setter(Window.ForegroundProperty, Ink),
                new Setter(Window.FontFamilyProperty, new FontFamily("Segoe UI, $Default")),
                new Setter(Window.FontSizeProperty, 13d),
            }
        });
        // Spec 0184 R1: suppress Avalonia's default drawn title text and fullscreen
        // button on extended-client windows (secondary windows keep native Win32 chrome).
        app.Styles.Add(new Style(s => s.OfType<Panel>().Name("PART_TitleTextPanel").Child().OfType<TextBlock>())
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Name("PART_FullScreenButton"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) }
        });
        app.Styles.Add(new Style(s => s.OfType<FlyoutPresenter>())
        {
            Setters =
            {
                new Setter(FlyoutPresenter.BackgroundProperty, Header),
                new Setter(FlyoutPresenter.BorderBrushProperty, LineStrong),
                new Setter(FlyoutPresenter.BorderThicknessProperty, new Thickness(1)),
                new Setter(FlyoutPresenter.CornerRadiusProperty, new CornerRadius(7)),
                new Setter(FlyoutPresenter.PaddingProperty, new Thickness(6)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>())
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 28d),
                new Setter(Button.PaddingProperty, new Thickness(8, 4)),
                new Setter(Button.BackgroundProperty, Raised),
                new Setter(Button.ForegroundProperty, Ink),
                new Setter(Button.BorderBrushProperty, LineStrong),
                new Setter(Button.BorderThicknessProperty, new Thickness(1)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(5)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class(":disabled"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.38d) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("editor-primary"))
        {
            Setters =
            {
                new Setter(Button.BackgroundProperty, AccentFill),
                new Setter(Button.ForegroundProperty, Brushes.White),
                new Setter(Button.BorderBrushProperty, AccentFill),
                new Setter(Button.FontWeightProperty, FontWeight.SemiBold),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("editor-primary").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentHover),
                new Setter(ContentPresenter.ForegroundProperty, Brushes.White),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("editor-primary").Class(":pressed")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentPressed),
                new Setter(ContentPresenter.ForegroundProperty, Brushes.White),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>())
        {
            Setters =
            {
                new Setter(ToggleButton.MinHeightProperty, 28d),
                new Setter(ToggleButton.PaddingProperty, new Thickness(8, 4)),
                new Setter(ToggleButton.BackgroundProperty, Raised),
                new Setter(ToggleButton.ForegroundProperty, Ink),
                new Setter(ToggleButton.BorderBrushProperty, LineStrong),
                new Setter(ToggleButton.BorderThicknessProperty, new Thickness(1)),
                new Setter(ToggleButton.CornerRadiusProperty, new CornerRadius(5)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class(":disabled"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.38d) }
        });
        app.Styles.Add(new Style(s => s.OfType<TabItem>())
        {
            Setters =
            {
                new Setter(TabItem.FontSizeProperty, 13d),
                new Setter(TabItem.MinHeightProperty, 36d),
                new Setter(TabItem.HeightProperty, 36d),
                new Setter(TabItem.PaddingProperty, new Thickness(9, 0)),
                new Setter(TabItem.ForegroundProperty, Subtle),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TabItem>().Class(":selected"))
        {
            Setters = { new Setter(TabItem.ForegroundProperty, Ink) }
        });
        app.Styles.Add(new Style(s => s.OfType<TabControl>().Class("workspace-tabs").Template().OfType<ItemsPresenter>())
        {
            Setters = { new Setter(Layoutable.MarginProperty, new Thickness(4, 0, 38, 0)) }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>())
        {
            Setters = { new Setter(TextBox.CornerRadiusProperty, new CornerRadius(5)) }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("editor-search"))
        {
            Setters = { new Setter(TextBox.BorderBrushProperty, Line), new Setter(TextBox.MinHeightProperty, 30d) }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBox>())
        {
            Setters = { new Setter(ListBox.BackgroundProperty, Inset), new Setter(ListBox.BorderBrushProperty, Line),
                        new Setter(ListBox.BorderThicknessProperty, new Thickness(1)) }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ListBoxItem.MinHeightProperty, 28d), new Setter(ListBoxItem.PaddingProperty, new Thickness(7, 3)) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-command"))
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 28d),
                new Setter(Button.PaddingProperty, new Thickness(7, 4)),
                new Setter(Button.BackgroundProperty, Brushes.Transparent),
                new Setter(Button.ForegroundProperty, Muted),
                new Setter(Button.BorderBrushProperty, Brushes.Transparent),
                new Setter(Button.BorderThicknessProperty, new Thickness(1)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(5)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-command").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Raised),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-command").Class(":disabled")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-command"))
        {
            Setters =
            {
                new Setter(ToggleButton.MinHeightProperty, 28d),
                new Setter(ToggleButton.PaddingProperty, new Thickness(7, 4)),
                new Setter(ToggleButton.BackgroundProperty, Brushes.Transparent),
                new Setter(ToggleButton.ForegroundProperty, Muted),
                new Setter(ToggleButton.BorderBrushProperty, Brushes.Transparent),
                new Setter(ToggleButton.BorderThicknessProperty, new Thickness(1)),
                new Setter(ToggleButton.CornerRadiusProperty, new CornerRadius(5)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-command").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Raised),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-command").Class(":checked")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentSoft),
                new Setter(ContentPresenter.BorderBrushProperty, AccentLine),
                new Setter(ContentPresenter.ForegroundProperty, Accent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-command").Class(":disabled")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-toggle-active")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentSoft),
                new Setter(ContentPresenter.BorderBrushProperty, AccentLine),
                new Setter(ContentPresenter.ForegroundProperty, Accent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-play-active")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, SuccessSoft),
                new Setter(ContentPresenter.BorderBrushProperty, SuccessBorder),
                new Setter(ContentPresenter.ForegroundProperty, Success),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("seg-button"))
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 24d),
                new Setter(Button.MinWidthProperty, 26d),
                new Setter(Button.PaddingProperty, new Thickness(7, 2)),
                new Setter(Button.BackgroundProperty, Brushes.Transparent),
                new Setter(Button.ForegroundProperty, Muted),
                new Setter(Button.BorderThicknessProperty, new Thickness(0)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(4)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("seg-button").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Raised),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("seg-button").Class(":disabled")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("seg-active"))
        {
            Setters =
            {
                new Setter(Button.BackgroundProperty, AccentFill),
                new Setter(Button.ForegroundProperty, Brushes.White),
                new Setter(Button.FontWeightProperty, FontWeight.SemiBold),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("seg-active").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentHover),
                new Setter(ContentPresenter.ForegroundProperty, Brushes.White),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-menu-item"))
        {
            Setters = { new Setter(Button.ForegroundProperty, Ink) }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-menu-item"))
        {
            Setters = { new Setter(ToggleButton.ForegroundProperty, Ink) }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("workspace-menu-item").Class(":focus-visible")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Selected) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-menu-item").Class(":focus-visible")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Selected) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("workspace-menu-open")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentSoft),
                new Setter(ContentPresenter.BorderBrushProperty, AccentLine),
                new Setter(ContentPresenter.ForegroundProperty, Accent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("inspector-add-component"))
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 32d),
                new Setter(Button.BackgroundProperty, Brushes.Transparent),
                new Setter(Button.ForegroundProperty, Muted),
                new Setter(Button.BorderBrushProperty, LineStrong),
                new Setter(Button.BorderThicknessProperty, new Thickness(1)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(7)),
                new Setter(Button.HorizontalAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(Button.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("inspector-add-component").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, AccentSoft),
                new Setter(ContentPresenter.BorderBrushProperty, AccentLine),
                new Setter(ContentPresenter.ForegroundProperty, Accent),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("status-error-action"))
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 20d),
                new Setter(Button.HeightProperty, 20d),
                new Setter(Button.PaddingProperty, new Thickness(8, 0)),
                new Setter(Button.FontSizeProperty, 11.5d),
                new Setter(Button.BackgroundProperty, ApplyFailureAction),
                new Setter(Button.ForegroundProperty, ErrorText),
                new Setter(Button.BorderThicknessProperty, new Thickness(0)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(3)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("inspector-link"))
        {
            Setters =
            {
                new Setter(ToggleButton.MinHeightProperty, 24d),
                new Setter(ToggleButton.PaddingProperty, new Thickness(2, 2)),
                new Setter(ToggleButton.BackgroundProperty, Brushes.Transparent),
                new Setter(ToggleButton.BorderThicknessProperty, new Thickness(0)),
                new Setter(ToggleButton.ForegroundProperty, Subtle),
                new Setter(ToggleButton.FontSizeProperty, 12d),
                new Setter(ToggleButton.HorizontalAlignmentProperty, HorizontalAlignment.Left),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("inspector-link").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class("inspector-link").Class(":checked")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Expander>().Class("inspector-disclosure"))
        {
            Setters =
            {
                new Setter(Expander.BackgroundProperty, Brushes.Transparent),
                new Setter(Expander.BorderThicknessProperty, new Thickness(0)),
                new Setter(Expander.PaddingProperty, new Thickness(0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("workspace-input"))
        {
            Setters =
            {
                new Setter(TextBox.MinHeightProperty, 26d),
                new Setter(TextBox.PaddingProperty, new Thickness(7, 3)),
                new Setter(TextBox.BorderBrushProperty, Line),
                new Setter(TextBox.BorderThicknessProperty, new Thickness(1)),
                new Setter(TextBox.CornerRadiusProperty, new CornerRadius(4)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("workspace-search-inner"))
        {
            Setters =
            {
                new Setter(TextBox.MinHeightProperty, 24d),
                new Setter(TextBox.HeightProperty, 26d),
                new Setter(TextBox.PaddingProperty, new Thickness(4, 2)),
                new Setter(TextBox.VerticalAlignmentProperty, VerticalAlignment.Center),
                new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(TextBox.BackgroundProperty, Brushes.Transparent),
                new Setter(TextBox.BorderThicknessProperty, new Thickness(0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("workspace-search-inner").Class(":focus")
            .Template().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("workspace-search-inner").Class(":pointerover")
            .Template().Name("PART_BorderElement"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class("workspace-hierarchy-row"))
        {
            Setters =
            {
                new Setter(ListBoxItem.MinHeightProperty, 26d),
                new Setter(ListBoxItem.PaddingProperty, new Thickness(6, 2)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class(":selected"))
        {
            Setters =
            {
                new Setter(ListBoxItem.BackgroundProperty, Selected),
                new Setter(ListBoxItem.BorderBrushProperty, AccentFill),
                new Setter(ListBoxItem.BorderThicknessProperty, new Thickness(2, 0, 0, 0)),
            }
        });
    }

    internal static TextBlock Heading(string text, double size = 13) =>
        new() { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    internal static TextBlock Secondary(string text) =>
        new() { Text = text, Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    internal static SelectableTextBlock Details(string text) =>
        new() { Text = text, Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    internal static StackPanel Stack(double spacing, params Control[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        foreach (Control child in children) stack.Children.Add(child);
        return stack;
    }

    internal static WrapPanel Actions(params Control[] children)
    {
        var panel = new WrapPanel();
        foreach (Control child in children)
        {
            child.Margin = new Thickness(0, 0, 5, 4);
            panel.Children.Add(child);
        }
        return panel;
    }

    internal static Border Bar(Control content) => new()
    {
        Background = Header, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(9, 4), Child = content
    };

    internal static ScrollViewer Scroll(Control content) => new()
    {
        Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    internal static Border Group(Control header, Control content) => new()
    {
        Background = Pane, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
        ClipToBounds = true,
        Child = Stack(0, Bar(header), new Border { Child = content, Padding = new Thickness(10, 6, 10, 10) }),
    };

    internal static Border Divider(double height = 18) => new()
    {
        Width = 1, Height = height, Background = LineStrong, Margin = new Thickness(5, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal static TextBlock SectionTitle(string text) => new()
    {
        Text = text.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.Bold,
        LetterSpacing = 0.9, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center,
    };

    internal static Avalonia.Controls.Shapes.Ellipse StatusDot(IBrush fill, double size = 7) => new()
    {
        Width = size, Height = size, Fill = fill, VerticalAlignment = VerticalAlignment.Center,
    };

    internal static Expander Disclosure(string title, Control content, bool expanded = false) => new()
    {
        Header = title, Content = content, IsExpanded = expanded, HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4),
    };

    internal static Grid Columns(string columns, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns) };
        for (int index = 0; index < children.Length; ++index)
        {
            Grid.SetColumn(children[index], index);
            grid.Children.Add(children[index]);
        }
        return grid;
    }

    internal static Control TaskIssueLine()
    {
        var outcome = Ellipsis("");
        outcome.Bind(TextBlock.TextProperty, new Binding(nameof(TaskIssueItem.Outcome)));
        outcome.Bind(TextBlock.ForegroundProperty, new Binding(nameof(TaskIssueItem.Tone)));
        var target = Ellipsis("");
        target.Bind(TextBlock.TextProperty, new Binding(nameof(TaskIssueItem.Label)));
        target.Margin = new Thickness(0, 0, 8, 0);
        return Columns("3*,2*", target, outcome);
    }

    internal static TextBlock Ellipsis(string text) => new()
    {
        Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    private static readonly Dictionary<(string Path, double Stroke), Geometry> Icons = new();

    private static PathIcon LineIcon(string path, double stroke = 1.2, IBrush? foreground = null, double size = 16)
    {
        var key = (path, stroke);
        if (!Icons.TryGetValue(key, out Geometry? geometry))
        {
            geometry = stroke <= 0
                ? Geometry.Parse(path)
                : Geometry.Parse(path).GetWidenedGeometry(new Pen(Muted, stroke, lineCap: PenLineCap.Round));
            Icons.Add(key, geometry);
        }
        var icon = new PathIcon
        {
            Data = geometry, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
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

    internal static IDataTemplate LabelTemplate(string path, string? shortLabel = null, bool showIcon = true) =>
        new FuncDataTemplate<string>((text, _) =>
        {
            var label = new TextBlock
            {
                Text = shortLabel ?? text, FontSize = 13,
                Margin = new Thickness(showIcon ? 6 : 0, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            return showIcon ? Columns("Auto,*", LineIcon(path, 1.5), label) : label;
        });

    internal static void Glyph(Button button, string path, string? shortLabel = null) =>
        button.ContentTemplate = LabelTemplate(path, shortLabel);

    internal static PathIcon WorkspaceIcon(string path, IBrush? foreground = null, double size = 16) =>
        LineIcon(path, path == More ? 2.1 : 1.5, foreground, size);

    internal static Control WorkspaceLabel(string path, string text, IBrush? iconForeground = null, double iconSize = 16)
    {
        if (text.Length == 0) return WorkspaceIcon(path, iconForeground, iconSize);
        var label = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0) };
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

    internal static string AssetName(AssetSummary asset) => AssetBrowseProjection.AssetName(asset);
    internal static string? ManagedTextureName(AssetSummary asset, string suffix) =>
        AssetBrowseProjection.ManagedTextureName(asset, suffix);

    internal static void ConfigureAssetList(ListBox list, bool thumbnails = false)
    {
        // Selection and projection have different scroll policies (Spec 0114 R3).
        // Avalonia also scrolls when AutoScrollToSelectedItem is re-enabled, so
        // keep it off and reveal actual selection changes explicitly.
        list.AutoScrollToSelectedItem = false;
        list.SelectionChanged += RevealAssetSelection;
        list.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        list.ItemTemplate = new FuncDataTemplate<object>((value, _) => value switch
        {
            AssetSummary asset => AssetRow(asset, thumbnails),
            AssetGroupHeader group => Heading(group.Label + " (" + group.Count + ")"),
            _ => new TextBlock()
        });
        list.ContainerPrepared += (_, e) =>
        {
            bool asset = list.Items[e.Index] is AssetSummary;
            e.Container.IsEnabled = asset;
            e.Container.Focusable = asset;
            AutomationProperties.SetName(e.Container, list.Items[e.Index] is AssetGroupHeader group
                ? group.Label + ", " + group.Count + " assets" : null);
        };
    }

    private static void RevealAssetSelection(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list && ReferenceEquals(e.Source, list) && list.SelectedItem is AssetSummary asset)
            list.ScrollIntoView(asset);
    }

    internal static void BindAssetList(ListBox list, IReadOnlyList<object> rows, AssetGuid? selected)
    {
        if (ReferenceEquals(list.ItemsSource, rows))
        {
            if ((list.SelectedItem as AssetSummary)?.Guid != selected)
                list.SelectedItem = rows.OfType<AssetSummary>().FirstOrDefault(asset => asset.Guid == selected);
            return;
        }
        var inView = VisibleAssetRows(list).Select(row => row.Asset).ToArray();
        AssetGuid? anchor = inView.FirstOrDefault(asset => asset.Guid == selected)?.Guid ??
            inView.FirstOrDefault()?.Guid;
        if ((list.SelectedItem as AssetSummary)?.Guid != selected && selected is not null) anchor = selected;
        list.SelectionChanged -= RevealAssetSelection;
        try
        {
            list.ItemsSource = rows;
            list.SelectedItem = rows.OfType<AssetSummary>().FirstOrDefault(asset => asset.Guid == selected);
        }
        finally { list.SelectionChanged += RevealAssetSelection; }
        var target = rows.OfType<AssetSummary>().FirstOrDefault(asset => asset.Guid == anchor) ?? rows.OfType<AssetSummary>().FirstOrDefault();
        if (target is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(list.ItemsSource, rows) && (list.SelectedItem as AssetSummary)?.Guid == selected)
                list.ScrollIntoView(target);
        }, DispatcherPriority.Loaded);
    }

    internal static IEnumerable<(ListBoxItem Row, AssetSummary Asset)> VisibleAssetRows(ListBox list)
    {
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is null || scroll.Viewport.Height <= 0 || scroll.Viewport.Width <= 0) yield break;
        var rows = scroll.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(row => row.IsVisible && row.Bounds.Height > 0 && row.DataContext is AssetSummary)
            .Select(row => (Row: row, Point: row.TranslatePoint(default, scroll)))
            .Where(row => row.Point is Point p && p.Y + row.Row.Bounds.Height > 0 && p.Y < scroll.Viewport.Height &&
                p.X + row.Row.Bounds.Width > 0 && p.X < scroll.Viewport.Width)
            .OrderBy(row => row.Point!.Value.Y);
        foreach (var row in rows) yield return (row.Row, (AssetSummary)row.Row.DataContext!);
    }

    internal sealed class AssetThumbnailSlot : Grid
    {
        internal AssetGuid Guid { get; }
        private readonly Control _icon = LineIcon(Cube);
        private readonly Image _image = new() { Stretch = Stretch.Uniform, IsVisible = false };

        internal AssetThumbnailSlot(AssetGuid guid)
        {
            Guid = guid;
            Width = Height = 40;
            IsHitTestVisible = false;
            _icon.HorizontalAlignment = HorizontalAlignment.Center;
            _icon.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(_icon);
            Children.Add(_image);
        }

        internal void Show(Bitmap? image, string? failure)
        {
            _image.Source = image;
            _image.IsVisible = image is not null;
            _icon.IsVisible = image is null;
            AutomationProperties.SetHelpText(this, failure);
            if (Parent is Control row) AutomationProperties.SetHelpText(row, failure);
        }
    }

    internal static Control AssetRow(AssetSummary asset, bool thumbnails = false)
    {
        var label = Ellipsis(AssetName(asset));
        label.Margin = new Thickness(6, 0);
        string kindText = AssetBrowseProjection.AssetKind(asset);
        var kind = Secondary(kindText);
        kind.VerticalAlignment = VerticalAlignment.Center;
        Control icon = thumbnails && asset.Type == AssetType.Mesh
            ? new AssetThumbnailSlot(asset.Guid)
            : LineIcon(asset.Type switch
            {
                AssetType.Mesh => Cube,
                AssetType.Material => Material,
                _ => File
            });
        var row = Columns("Auto,*,Auto", icon, label, kind);
        ToolTip.SetTip(row, asset.Source + "\n" + asset.Guid);
        AutomationProperties.SetName(row, AssetName(asset) + ", " + kindText);
        return row;
    }

    internal static void ConfigureReferenceResults(ListBox list, Action<AssetReferenceRow> locate)
    {
        list.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        list.ItemTemplate = new FuncDataTemplate<AssetReferenceRow>((reference, _) =>
        {
            if (reference is null) return new TextBlock();
            string name = ReferenceMaterialName(reference.Material);
            string location = reference.Material.Source + "\n" + reference.Material.Guid;
            if (reference.Slot is not TextureReferenceSlot slot)
                return Stack(2, Ellipsis(name), Details("Slot unavailable · " + reference.Diagnostic), Details(location));

            string label = AssetReferenceRow.Label(slot);
            var button = new Button { Content = Ellipsis(name + " · " + label), HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(button, "Locate " + name + " · " + label);
            AutomationProperties.SetHelpText(button, location);
            ToolTip.SetTip(button, location);
            button.Click += (_, _) => locate(reference);
            return button;
        });
        list.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source is not ListBoxItem { DataContext: AssetReferenceRow { Slot: not null } row }) return;
            e.Handled = true;
            locate(row);
        }, RoutingStrategies.Tunnel);
    }

    internal static string ReferenceMaterialName(AssetSummary asset)
    {
        const string prefix = "content:material_", suffix = "/source.material.txt";
        return asset.DisplayName is null && asset.Source.StartsWith(prefix, StringComparison.Ordinal) &&
            asset.Source.EndsWith(suffix, StringComparison.Ordinal) && asset.Source.Length > prefix.Length + suffix.Length
            ? asset.Source[prefix.Length..^suffix.Length] : AssetName(asset);
    }

    internal static TextBox ReadOnlyTextureSlot(TextureReferenceSlot slot, string name, AssetGuid texture)
    {
        string label = AssetReferenceRow.Label(slot);
        var row = new TextBox { Text = label + " · " + name, IsReadOnly = true, Tag = slot };
        AutomationProperties.SetName(row, label + " texture slot");
        AutomationProperties.SetHelpText(row, texture.ToString());
        ToolTip.SetTip(row, texture.ToString());
        return row;
    }
}
