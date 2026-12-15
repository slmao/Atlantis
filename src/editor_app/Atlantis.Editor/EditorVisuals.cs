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

// Spec 0093 / Spec 0184 R6 / Spec 0201 R1-R3: presentation resources private to the Windows Editor App.
internal static partial class EditorVisuals
{
    internal static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, $Default");
    internal static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, $Default");

    internal static readonly IBrush Canvas = Brush(0x0F1014);
    internal static readonly IBrush Pane = Brush(0x17181D);
    internal static readonly IBrush Header = Brush(0x1D1F26);
    internal static readonly IBrush Card = Brush(0x1A1C22);
    internal static readonly IBrush Raised = Brush(0x242731);
    internal static readonly IBrush RaisedHover = Brush(0x2D313D);
    internal static readonly IBrush Inset = Brush(0x111216);
    internal static readonly IBrush Line = Brush(0x272A34);
    internal static readonly IBrush LineStrong = Brush(0x353947);
    internal static readonly IBrush Edge = Brush(0x4B5163);
    internal static readonly IBrush Ink = Brush(0xEEF0F5);
    internal static readonly IBrush Muted = Brush(0xABB1BE);
    internal static readonly IBrush Subtle = Brush(0x8E95A6);
    internal static readonly IBrush AccentFill = Brush(0x2867EB);
    internal static readonly IBrush AccentHover = Brush(0x2158D6);
    internal static readonly IBrush AccentPressed = Brush(0x1B4BC0);
    internal static readonly IBrush Accent = Brush(0x9EC5FF);
    internal static readonly IBrush AccentSoft = AlphaBrush(0x29, 0x3B82F6);
    internal static readonly IBrush AccentLine = AlphaBrush(0x73, 0x60A5FA);
    internal static readonly IBrush Selected = AlphaBrush(0x29, 0x3B82F6);
    internal static readonly IBrush Focus = Brush(0x60A5FA);
    internal static readonly IBrush Success = Brush(0x34C77B);
    internal static readonly IBrush SuccessSoft = AlphaBrush(0x26, 0x34C77B);
    internal static readonly IBrush SuccessBorder = AlphaBrush(0x80, 0x34C77B);
    internal static readonly IBrush Warning = Brush(0xF0B03B);
    internal static readonly IBrush Error = Brush(0xF05D5E);
    internal static readonly IBrush ErrorText = Brush(0xFFB3B0);
    internal static readonly IBrush ApplyFailure = Brush(0x2E1B1C);
    internal static readonly IBrush ApplyFailureBorder = Brush(0x7A3434);
    internal static readonly IBrush ApplyFailureAction = AlphaBrush(0x40, 0xF05D5E);
    internal static readonly IBrush AxisX = Brush(0xE5534B);
    internal static readonly IBrush AxisY = Brush(0x54B861);
    internal static readonly IBrush AxisZ = Brush(0x4C8BF5);
    internal static readonly IBrush AxisXTag = AlphaBrush(0xD9, 0xE5534B);
    internal static readonly IBrush AxisYTag = AlphaBrush(0xD9, 0x54B861);
    internal static readonly IBrush AxisZTag = AlphaBrush(0xD9, 0x4C8BF5);
    internal static readonly IBrush TypeFolder = Brush(0xD9A84E);
    internal static readonly IBrush TypeMesh = Brush(0x6EA8FE);
    internal static readonly IBrush TypeMeshSoft = AlphaBrush(0x24, 0x6EA8FE);
    internal static readonly IBrush TypeCamera = Brush(0xB68BF5);
    internal static readonly IBrush TypeCameraSoft = AlphaBrush(0x24, 0xB68BF5);
    internal static readonly IBrush TypeLight = Brush(0xF0C44D);
    internal static readonly IBrush TypeLightSoft = AlphaBrush(0x24, 0xF0C44D);
    internal static readonly IBrush TypeMaterial = Brush(0xC084FC);
    internal static readonly IBrush TypeMaterialSoft = AlphaBrush(0x24, 0xC084FC);
    internal static readonly IBrush TypeTexture = Brush(0x4ADE80);
    internal static readonly IBrush TypeTextureSoft = AlphaBrush(0x24, 0x4ADE80);
    internal static readonly IBrush TypeEnvironment = Brush(0xFBBF24);
    internal static readonly IBrush TypeEnvironmentSoft = AlphaBrush(0x24, 0xFBBF24);
    internal static readonly IBrush TypeScene = Brush(0x38BDF8);
    internal static readonly IBrush TypeSceneSoft = AlphaBrush(0x24, 0x38BDF8);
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
        app.Resources["ControlContentThemeFontSize"] = 12.0;

        app.Styles.Add(new Style(s => s.OfType<Window>())
        {
            Setters =
            {
                new Setter(Window.BackgroundProperty, Canvas),
                new Setter(Window.ForegroundProperty, Ink),
                new Setter(Window.FontFamilyProperty, UiFont),
                new Setter(Window.FontSizeProperty, 12.5d),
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
                new Setter(Button.FontSizeProperty, 12d),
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
                new Setter(ToggleButton.FontSizeProperty, 12d),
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
                new Setter(TabItem.FontSizeProperty, 12d),
                new Setter(TabItem.FontWeightProperty, FontWeight.Medium),
                new Setter(TabItem.MinHeightProperty, 36d),
                new Setter(TabItem.HeightProperty, 36d),
                new Setter(TabItem.PaddingProperty, new Thickness(9, 0)),
                new Setter(TabItem.ForegroundProperty, Subtle),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TabItem>().Class(":selected"))
        {
            Setters =
            {
                new Setter(TabItem.ForegroundProperty, Ink),
                new Setter(TabItem.FontWeightProperty, FontWeight.SemiBold),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<TabControl>().Class("workspace-tabs").Template().OfType<ItemsPresenter>())
        {
            Setters = { new Setter(Layoutable.MarginProperty, new Thickness(4, 0, 96, 0)) }
        });
        app.Styles.Add(new Style(s => s.OfType<TextBox>())
        {
            Setters =
            {
                new Setter(TextBox.FontSizeProperty, 12d),
                new Setter(TextBox.CornerRadiusProperty, new CornerRadius(5)),
            }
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
            Setters =
            {
                new Setter(ListBoxItem.FontSizeProperty, 12.5d),
                new Setter(ListBoxItem.MinHeightProperty, 28d),
                new Setter(ListBoxItem.PaddingProperty, new Thickness(7, 3)),
            }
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
        // Spec 0201 R1/R3: monospace numeric inputs, CheckBox ToggleSwitch template, and Hierarchy inline actions.
        app.Styles.Add(new Style(s => s.OfType<TextBox>().Class("mono-input"))
        {
            Setters =
            {
                new Setter(TextBox.FontFamilyProperty, MonoFont),
                new Setter(TextBox.FontSizeProperty, 11.5d),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<CheckBox>().Class("editor-switch"))
        {
            Setters =
            {
                new Setter(CheckBox.TemplateProperty, SwitchTemplate()),
                new Setter(CheckBox.MinHeightProperty, 22d),
                new Setter(CheckBox.MinWidthProperty, 34d),
                new Setter(CheckBox.PaddingProperty, new Thickness(0)),
                new Setter(CheckBox.CursorProperty, new Cursor(StandardCursorType.Hand)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<CheckBox>().Class("editor-switch").Class(":checked")
            .Template().Name("PART_SwitchTrack"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, AccentFill),
                new Setter(Border.BorderBrushProperty, Focus),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<CheckBox>().Class("editor-switch").Class(":checked")
            .Template().Name("PART_SwitchThumb"))
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Shapes.Shape.FillProperty, Brushes.White),
                new Setter(Layoutable.MarginProperty, new Thickness(18, 0, 0, 0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<CheckBox>().Class("editor-switch").Class(":pointerover")
            .Template().Name("PART_SwitchTrack"))
        {
            Setters = { new Setter(Border.BorderBrushProperty, Edge) }
        });
        app.Styles.Add(new Style(s => s.OfType<CheckBox>().Class("editor-switch").Class(":disabled"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.42d) }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("hierarchy-inline-action"))
        {
            Setters =
            {
                new Setter(Button.MinHeightProperty, 20d),
                new Setter(Button.MinWidthProperty, 20d),
                new Setter(Button.WidthProperty, 22d),
                new Setter(Button.HeightProperty, 22d),
                new Setter(Button.PaddingProperty, new Thickness(2)),
                new Setter(Button.BackgroundProperty, Brushes.Transparent),
                new Setter(Button.BorderThicknessProperty, new Thickness(0)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(4)),
                new Setter(Button.ForegroundProperty, Subtle),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Button>().Class("hierarchy-inline-action").Class(":pointerover")
            .Template().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, RaisedHover),
                new Setter(ContentPresenter.ForegroundProperty, Ink),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Border>().Class("hierarchy-inline-actions"))
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, 0d),
                new Setter(InputElement.IsHitTestVisibleProperty, false),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class("workspace-hierarchy-row").Class(":pointerover")
            .Descendant().OfType<Border>().Class("hierarchy-inline-actions"))
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, 1d),
                new Setter(InputElement.IsHitTestVisibleProperty, true),
                new Setter(Border.BackgroundProperty, Brush(0x21232B)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class("workspace-hierarchy-row").Class(":selected")
            .Descendant().OfType<Border>().Class("hierarchy-inline-actions"))
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, 1d),
                new Setter(InputElement.IsHitTestVisibleProperty, true),
                new Setter(Border.BackgroundProperty, Brush(0x1D2940)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Expander>().Class("inspector-disclosure").Template().OfType<ToggleButton>())
        {
            Setters =
            {
                new Setter(ToggleButton.BackgroundProperty, Brushes.Transparent),
                new Setter(ToggleButton.BorderThicknessProperty, new Thickness(0)),
                new Setter(ToggleButton.MinHeightProperty, 22d),
                new Setter(ToggleButton.PaddingProperty, new Thickness(2, 2)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Expander>().Class("inspector-disclosure").Template().OfType<ToggleButton>().Class(":pointerover"))
        {
            Setters =
            {
                new Setter(ToggleButton.BackgroundProperty, Brushes.Transparent),
                new Setter(ToggleButton.BorderThicknessProperty, new Thickness(0)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Expander>().Class("inspector-disclosure").Template().OfType<Border>().Name("ExpanderContent"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0)),
                new Setter(Border.PaddingProperty, new Thickness(0, 2, 0, 2)),
            }
        });
        app.Styles.Add(new Style(s => s.OfType<Border>().Class("hierarchy-inline-actions").Class("always-visible"))
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, 1d),
                new Setter(InputElement.IsHitTestVisibleProperty, true),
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
        Background = Card, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
        ClipToBounds = true,
        Child = Stack(0, Bar(header), new Border { Child = content, Padding = new Thickness(10, 8, 10, 10) }),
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
        label.Margin = new Thickness(8, 0, 6, 0);
        string kindText = AssetBrowseProjection.AssetKind(asset);
        Control icon = thumbnails && asset.Type == AssetType.Mesh
            ? new AssetThumbnailSlot(asset.Guid)
            : AssetIconBox(asset.Type);
        var row = Columns("Auto,*,Auto", icon, label, AssetTypeChip(asset.Type, kindText));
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
