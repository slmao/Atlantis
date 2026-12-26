using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// 3-subtab grouped card Inspector (Properties | Curves & Color | AI Review) + Studio JSON Trial Modal (Spec 0304 R5).
internal sealed class VfxInspectorPanel : DockPanel
{
    private readonly VfxEditorWorkspaceModel _model;
    private readonly Func<Window> _ownerProvider;
    private readonly Action _stopPlayback;

    private readonly Button _segPropsBtn;
    private readonly Button _segCurvesBtn;
    private readonly Button _segAiBtn;
    private readonly Border _aiBadge;
    private readonly TextBlock _aiBadgeText = new() { FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brushes.White };

    private readonly StackPanel _propsHost = new() { Spacing = 10 };
    private readonly StackPanel _curvesHost = new() { Spacing = 10 };
    private readonly StackPanel _aiHost = new() { Spacing = 10 };

    // Persistent interactive controls for Properties subtab.
    private readonly Border _heroDot = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _heroName = new() { FontSize = 13.5, FontWeight = FontWeight.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _heroBadges = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Button _heroVisBtn;
    private readonly Button _heroLockBtn;
    private readonly Border _lockBanner;

    private readonly ComboBox _renderModeCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 26, FontSize = 11.5, ItemsSource = new[] { "Billboard", "StretchedBillboard", "Ribbon", "Mesh" } };
    private readonly ComboBox _blendModeCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 26, FontSize = 11.5, ItemsSource = new[] { "PremultipliedAlpha", "Additive" } };
    private readonly ComboBox _simTierCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 26, FontSize = 11.5, ItemsSource = new[] { "CpuDeterministic", "GpuCompute" } };

    // Spec 0316 R4: Texture & Flipbook Atlas Inspector controls + live WriteableBitmap thumbnail preview.
    private readonly ComboBox _proceduralShapeCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 26, FontSize = 11.5, ItemsSource = new[] { "Texture", "SoftRadialGlow", "SparkStreak", "SoftSmokePuff" } };
    private readonly ComboBox _texturePickerCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 27, FontSize = 11.5 };
    private readonly List<(string? Path, string? Guid)> _textureChoices = [];
    private readonly Image _texPreviewImage = new() { Width = 92, Height = 92, Stretch = Stretch.Uniform };
    private readonly Canvas _texGridCanvas = new() { Width = 92, Height = 92, IsHitTestVisible = false, ClipToBounds = true };
    private readonly TextBlock _texPlaceholderText = new() { Text = "1×1\nWhite", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _texInfoText = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.CyanText, TextWrapping = TextWrapping.Wrap };
    private readonly Slider _flipColsSlider = new() { Minimum = 1, Maximum = 16 };
    private readonly TextBlock _flipColsValue = new();
    private readonly Slider _flipRowsSlider = new() { Minimum = 1, Maximum = 16 };
    private readonly TextBlock _flipRowsValue = new();
    private readonly Slider _flipFpsSlider = new() { Minimum = 0, Maximum = 60 };
    private readonly TextBlock _flipFpsValue = new();
    private readonly CheckBox _flipBlendCheck = new() { Content = "Flipbook Cross-Fade", FontSize = 11, Foreground = UiEditorTheme.Ink };
    private readonly CheckBox _texNearestCheck = new() { Content = "Nearest Filter", FontSize = 11, Foreground = UiEditorTheme.Ink };
    private readonly Slider _softFadeSlider = new() { Minimum = 0.0, Maximum = 4.0 };
    private readonly TextBlock _softFadeValue = new();
    private string? _cachedTexPreviewKey;
    private WriteableBitmap? _cachedTexBitmap;
    private int _cachedTexWidth;
    private int _cachedTexHeight;

    private readonly Slider _countSlider = new() { Minimum = 0, Maximum = 96 };
    private readonly TextBlock _countValue = new();
    private readonly Slider _rateSlider = new() { Minimum = 0, Maximum = 600 };
    private readonly TextBlock _rateValue = new();
    private readonly Slider _emitDurSlider = new() { Minimum = 0, Maximum = 180 };
    private readonly TextBlock _emitDurValue = new();
    private readonly Slider _lifeMinSlider = new() { Minimum = 1, Maximum = 72 };
    private readonly TextBlock _lifeMinValue = new();
    private readonly Slider _lifeSlider = new() { Minimum = 1, Maximum = 72 };
    private readonly TextBlock _lifeValue = new();
    private readonly Slider _sizeMinSlider = new() { Minimum = 0.02, Maximum = 3.0 };
    private readonly TextBlock _sizeMinValue = new();
    private readonly Slider _sizeMaxSlider = new() { Minimum = 0.02, Maximum = 3.0 };
    private readonly TextBlock _sizeMaxValue = new();
    private readonly Slider _speedMaxSlider = new() { Minimum = 0.0, Maximum = 20.0 };
    private readonly TextBlock _speedMaxValue = new();
    private readonly Slider _gravityYSlider = new() { Minimum = -25.0, Maximum = 15.0 };
    private readonly TextBlock _gravityYValue = new();
    private readonly Slider _dragSlider = new() { Minimum = 0.0, Maximum = 10.0 };
    private readonly TextBlock _dragValue = new();
    private readonly Slider _intensitySlider = new() { Minimum = 0.2, Maximum = 8.0 };
    private readonly TextBlock _intensityValue = new();
    private readonly Slider _lightingSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _lightingValue = new();
    private readonly Slider _fogSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _fogValue = new();
    private readonly Slider _turbulenceSlider = new() { Minimum = 0.0, Maximum = 12.0 };
    private readonly TextBlock _turbulenceValue = new();
    private readonly Slider _vortexSlider = new() { Minimum = -15.0, Maximum = 15.0 };
    private readonly TextBlock _vortexValue = new();
    private readonly Slider _bounceSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _bounceValue = new();
    private readonly Slider _depthThicknessSlider = new() { Minimum = 0.05, Maximum = 2.5 };
    private readonly TextBlock _depthThicknessValue = new();

    private readonly TextBlock _meshInfoText = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.CyanText, TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _customMeshCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 27, FontSize = 11.5 };
    private readonly List<string?> _customMeshGuids = [];
    private readonly TextBlock _moduleStackText = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted, TextWrapping = TextWrapping.Wrap };

    // Persistent interactive controls for Curves & Color subtab (Spec 0324 R4: 2-8 keyframe curve + Alpha-overlaid gradient).
    private readonly Canvas _curveCanvas = new() { Height = 156, ClipToBounds = true, Background = UiEditorTheme.InsetBg };
    private readonly ComboBox _sizeKeyCombo = new() { Width = 128, Height = 25, FontSize = 11 };
    private readonly Slider _sizeKeyTimeSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _sizeKeyTimeVal = new();
    private readonly Slider _sizeKeyScaleSlider = new() { Minimum = 0.02, Maximum = 3.0 };
    private readonly TextBlock _sizeKeyScaleVal = new();
    private List<VfxCurveKey> _sizeKeys =
    [
        new(0.0f, 0.6f),
        new(0.25f, 1.0f),
        new(0.75f, 0.8f),
        new(1.0f, 0.25f),
    ];
    private int _selectedSizeKeyIdx;
    private int _draggingSizeKeyIdx = -1;
    private int _hoveredSizeKeyIdx = -1;
    private bool _draggedSizeKeyMoved;

    private readonly Canvas _gradCanvas = new() { Height = 44, ClipToBounds = true, Background = UiEditorTheme.InsetBg };
    private readonly ComboBox _stopCombo = new() { Width = 120, Height = 25, FontSize = 11 };
    private readonly Border _stopSwatch = new() { Width = 22, Height = 22, CornerRadius = new CornerRadius(4), BorderBrush = UiEditorTheme.Edge, BorderThickness = new Thickness(1) };
    private readonly Slider _stopPosSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopPosVal = new();
    private readonly Slider _stopRSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopRVal = new();
    private readonly Slider _stopGSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopGVal = new();
    private readonly Slider _stopBSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopBVal = new();
    private readonly Slider _stopASlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopAVal = new();
    private List<VfxColorStop> _stops = [];
    private int _selectedStopIdx;
    private int _draggingStopIdx = -1;
    private bool _draggedStopMoved;

    private bool _syncing;

    internal VfxInspectorPanel(VfxEditorWorkspaceModel model, Func<Window> ownerProvider, Action stopPlayback)
    {
        _model = model;
        _ownerProvider = ownerProvider;
        _stopPlayback = stopPlayback;
        LastChildFill = true;

        _segPropsBtn = VfxEditorTheme.MakeSegmentButton(null, "Properties", () => _model.SetInspectorSubTab(VfxInspectorSubTab.Properties));
        _segCurvesBtn = VfxEditorTheme.MakeSegmentButton(null, "Curves & Color", () => _model.SetInspectorSubTab(VfxInspectorSubTab.CurvesAndColor));

        _aiBadge = new Border
        {
            Background = VfxEditorTheme.VioletSoft,
            BorderBrush = VfxEditorTheme.VioletBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 0),
            Child = _aiBadgeText,
        };
        var aiSegRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "AI Review", FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                _aiBadge,
            },
        };
        _segAiBtn = new Button
        {
            Content = aiSegRow,
            Height = 23,
            MinHeight = 23,
            Padding = new Thickness(8, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _segAiBtn.Click += (_, _) => _model.SetInspectorSubTab(VfxInspectorSubTab.AiReview);

        var segGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1.15*,*"), ColumnSpacing = 2 };
        Grid.SetColumn(_segPropsBtn, 0);
        Grid.SetColumn(_segCurvesBtn, 1);
        Grid.SetColumn(_segAiBtn, 2);
        _segPropsBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _segCurvesBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _segAiBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        segGrid.Children.Add(_segPropsBtn);
        segGrid.Children.Add(_segCurvesBtn);
        segGrid.Children.Add(_segAiBtn);

        var tabBar = new Border
        {
            Padding = new Thickness(10, 7),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new Border
            {
                Background = UiEditorTheme.InsetBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(2),
                Child = segGrid,
            },
        };
        DockPanel.SetDock(tabBar, Dock.Top);
        Children.Add(tabBar);

        _heroVisBtn = MakeHeroButton("Visible", () => _model.ToggleEmitterVisibility(_model.SelectedEmitterId));
        _heroLockBtn = MakeHeroButton("AI Lock", () => _model.ToggleEmitterLock(_model.SelectedEmitterId));
        _lockBanner = new Border
        {
            Background = UiEditorTheme.WarningSoft,
            BorderBrush = UiEditorTheme.WarningBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 7),
            Child = new TextBlock
            {
                Text = "AI Edit Lock active: MCP vfx.propose cannot modify this emitter track, keeping authored trajectories bit-identical.",
                FontSize = 11,
                Foreground = UiEditorTheme.WarningText,
                TextWrapping = TextWrapping.Wrap,
            },
        };

        BuildPropertiesTab();
        BuildCurvesTab();
        WireControlEvents();

        var bodyStack = new StackPanel
        {
            Margin = new Thickness(10),
            Children = { _propsHost, _curvesHost, _aiHost },
        };
        Children.Add(new ScrollViewer { Content = bodyStack });
    }

    private void BuildPropertiesTab()
    {
        // Emitter Hero Card.
        var heroTop = new DockPanel();
        DockPanel.SetDock(_heroBadges, Dock.Right);
        heroTop.Children.Add(_heroBadges);
        heroTop.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children = { _heroDot, _heroName },
        });

        var heroBtns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 5, Margin = new Thickness(0, 8, 0, 0) };
        Button curvesJump = MakeHeroButton("Curves →", () => _model.SetInspectorSubTab(VfxInspectorSubTab.CurvesAndColor));
        curvesJump.Background = UiEditorTheme.AccentSoft;
        curvesJump.BorderBrush = UiEditorTheme.AccentBorder;
        curvesJump.Foreground = UiEditorTheme.AccentLight;
        Grid.SetColumn(_heroVisBtn, 0);
        Grid.SetColumn(_heroLockBtn, 1);
        Grid.SetColumn(curvesJump, 2);
        heroBtns.Children.Add(_heroVisBtn);
        heroBtns.Children.Add(_heroLockBtn);
        heroBtns.Children.Add(curvesJump);

        _propsHost.Children.Add(new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10),
            Child = new StackPanel { Children = { heroTop, heroBtns } },
        });
        _propsHost.Children.Add(_lockBanner);

        // Rendering & Simulation Tier Card (Spec 0307 R5).
        var modeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6 };
        var renderBox = new StackPanel
        {
            Spacing = 3,
            Children = { new TextBlock { Text = "Render Mode", FontSize = 10.5, Foreground = UiEditorTheme.Subtle }, _renderModeCombo },
        };
        var blendBox = new StackPanel
        {
            Spacing = 3,
            Children = { new TextBlock { Text = "Blend Mode", FontSize = 10.5, Foreground = UiEditorTheme.Subtle }, _blendModeCombo },
        };
        Grid.SetColumn(renderBox, 0);
        Grid.SetColumn(blendBox, 1);
        modeGrid.Children.Add(renderBox);
        modeGrid.Children.Add(blendBox);
        var tierRow = new StackPanel
        {
            Spacing = 3,
            Children = { new TextBlock { Text = "Simulation Tier", FontSize = 10.5, Foreground = UiEditorTheme.Subtle }, _simTierCombo },
        };
        _propsHost.Children.Add(UiEditorTheme.CreateCard("RENDERING & SIMULATION TIER", "Output", UiEditorTheme.CyanText,
            new StackPanel { Spacing = 8, Children = { modeGrid, tierRow } }));

        // Spec 0316 R4: Texture & Flipbook Atlas Card (project .png/.atex picker + live thumbnail + grid overlay + soft fade).
        var shapeRow = new StackPanel
        {
            Spacing = 3,
            Children = { new TextBlock { Text = "Sprite Shape Mode", FontSize = 10.5, Foreground = UiEditorTheme.Subtle }, _proceduralShapeCombo },
        };
        var texHeaderRow = new DockPanel();
        var texBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children =
            {
                VfxEditorTheme.MakeMiniChip("Refresh", () => _model.RefreshProjectTextures()),
                VfxEditorTheme.MakeMiniChip("Clear", () => _model.CommitTextureBinding(_model.SelectedEmitterId, null, null, autoSetTextureMode: false)),
            },
        };
        DockPanel.SetDock(texBtns, Dock.Right);
        texHeaderRow.Children.Add(texBtns);
        texHeaderRow.Children.Add(new TextBlock
        {
            Text = "Project Texture (.png / .atex)",
            FontSize = 10.5,
            Foreground = UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var previewHost = new Grid
        {
            Width = 92,
            Height = 92,
            Children =
            {
                BuildCheckerboardCanvas(92, 92, 8),
                _texPlaceholderText,
                _texPreviewImage,
                _texGridCanvas,
            },
        };
        var previewFrame = new Border
        {
            Width = 96,
            Height = 96,
            Padding = new Thickness(1),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Top,
            Child = previewHost,
        };
        var previewRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(previewFrame, Dock.Left);
        previewRow.Children.Add(previewFrame);
        previewRow.Children.Add(new Border
        {
            Margin = new Thickness(8, 0, 0, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7),
            Child = _texInfoText,
        });

        var texToggleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6 };
        Grid.SetColumn(_flipBlendCheck, 0);
        Grid.SetColumn(_texNearestCheck, 1);
        texToggleRow.Children.Add(_flipBlendCheck);
        texToggleRow.Children.Add(_texNearestCheck);

        var texBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                shapeRow,
                texHeaderRow,
                _texturePickerCombo,
                previewRow,
                BuildSliderRow("Flipbook Cols", _flipColsSlider, _flipColsValue),
                BuildSliderRow("Flipbook Rows", _flipRowsSlider, _flipRowsValue),
                BuildSliderRow("Flipbook FPS (0 = Lifetime)", _flipFpsSlider, _flipFpsValue),
                texToggleRow,
                BuildSliderRow("Soft Depth Fade (m)", _softFadeSlider, _softFadeValue),
            },
        };
        _propsHost.Children.Add(UiEditorTheme.CreateCard("TEXTURE & FLIPBOOK ATLAS", "PNG / ATEX", UiEditorTheme.CyanText, texBody));

        // Spawn & Timing Card.
        var spawnBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                BuildSliderRow("Burst Count", _countSlider, _countValue),
                BuildSliderRow("Emit Rate / s", _rateSlider, _rateValue),
                BuildSliderRow("Emit Duration (0 = Burst Only)", _emitDurSlider, _emitDurValue),
                BuildSliderRow("Life Min (60 Hz ticks)", _lifeMinSlider, _lifeMinValue),
                BuildSliderRow("Life Max (60 Hz ticks)", _lifeSlider, _lifeValue),
                BuildSliderRow("Size Min (m)", _sizeMinSlider, _sizeMinValue),
                BuildSliderRow("Size Max (m)", _sizeMaxSlider, _sizeMaxValue),
            },
        };
        _propsHost.Children.Add(UiEditorTheme.CreateCard("SPAWN & TIMING (60 HZ)", "Deterministic", UiEditorTheme.AccentLight, spawnBody));

        // Motion, Forces & Shading Card.
        var forcesBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                BuildSliderRow("Speed Max (m/s)", _speedMaxSlider, _speedMaxValue),
                BuildSliderRow("Gravity Y (m/s²)", _gravityYSlider, _gravityYValue),
                BuildSliderRow("Drag (1/s)", _dragSlider, _dragValue),
                BuildSliderRow("HDR Intensity", _intensitySlider, _intensityValue),
                BuildSliderRow("Scene Lighting Influence", _lightingSlider, _lightingValue),
                BuildSliderRow("Height Fog Influence", _fogSlider, _fogValue),
                BuildSliderRow("Curl Turbulence (m/s²)", _turbulenceSlider, _turbulenceValue),
                BuildSliderRow("Vortex Swirl (m/s²)", _vortexSlider, _vortexValue),
                BuildSliderRow("Collision Bounce", _bounceSlider, _bounceValue),
                BuildSliderRow("Depth Collision Slab (m)", _depthThicknessSlider, _depthThicknessValue),
            },
        };
        _propsHost.Children.Add(UiEditorTheme.CreateCard("MOTION, FORCES & SHADING", "V1-R2", UiEditorTheme.Subtle, forcesBody));

        // Catalog StaticMesh Picker Card.
        var meshBody = new StackPanel
        {
            Spacing = 6,
            Children = { _meshInfoText, _customMeshCombo },
        };
        _propsHost.Children.Add(UiEditorTheme.CreateCard("CATALOG STATICMESH & TIER", "GUID Binding", UiEditorTheme.SuccessText, meshBody));

        // Module Stack Summary Card.
        _propsHost.Children.Add(UiEditorTheme.CreateCard("MODULE STACK SUMMARY", "Readout", UiEditorTheme.Dim,
            new Border
            {
                Background = UiEditorTheme.InsetBg,
                BorderBrush = UiEditorTheme.LineSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
                Child = _moduleStackText,
            }));
    }

    private void BuildCurvesTab()
    {
        // Size-over-Life Interactive 2-8 Keyframe 2D Curve Card (Spec 0324 R4).
        var keyTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        keyTools.Children.Add(_sizeKeyCombo);
        keyTools.Children.Add(VfxEditorTheme.MakeMiniChip("+ Key", AddSizeKey));
        keyTools.Children.Add(VfxEditorTheme.MakeMiniChip("− Key", RemoveSelectedSizeKey));
        Button applyKeysBtn = VfxEditorTheme.MakeToolButton(null, "Apply", () => _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys), primary: true);
        applyKeysBtn.Height = 24;
        applyKeysBtn.MinHeight = 24;
        keyTools.Children.Add(applyKeysBtn);

        var curvePresets = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddCurvePreset(string label, VfxCurveKey[] pts)
        {
            Button b = VfxEditorTheme.MakeMiniChip(label, () =>
            {
                _sizeKeys = pts.Select(static k => k with { }).ToList();
                _selectedSizeKeyIdx = 0;
                SyncSizeKeyCombo();
                SyncSizeKeySliders();
                RenderCurveCanvas();
                _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys);
            });
            b.Margin = new Thickness(0, 0, 4, 4);
            curvePresets.Children.Add(b);
        }
        AddCurvePreset("Bell", [new(0.0f, 0.25f), new(0.32f, 1.05f), new(0.55f, 1.22f), new(0.82f, 0.65f), new(1.0f, 0.08f)]);
        AddCurvePreset("FadeOut", [new(0.0f, 1.15f), new(0.35f, 0.88f), new(0.75f, 0.35f), new(1.0f, 0.04f)]);
        AddCurvePreset("Pop", [new(0.0f, 0.14f), new(0.18f, 1.42f), new(0.55f, 0.88f), new(1.0f, 0.05f)]);
        AddCurvePreset("Grow", [new(0.0f, 0.28f), new(0.50f, 0.96f), new(1.0f, 1.45f)]);
        AddCurvePreset("Reset 1.0", [new(0.0f, 1.0f), new(1.0f, 1.0f)]);

        var curveBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new Border
                {
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.LineStrong,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(2),
                    Child = _curveCanvas,
                },
                new TextBlock { Text = "Drag keys in 2D (t, scale) · Click canvas to insert · Right-click key to delete (1 Drag = 1 Undo).", FontSize = 10.5, Foreground = UiEditorTheme.Subtle, TextWrapping = TextWrapping.Wrap },
                keyTools,
                BuildSliderRow("Key Time (t)", _sizeKeyTimeSlider, _sizeKeyTimeVal),
                BuildSliderRow("Key Scale (×)", _sizeKeyScaleSlider, _sizeKeyScaleVal),
                curvePresets,
            },
        };
        _curvesHost.Children.Add(UiEditorTheme.CreateCard("SIZE OVER LIFE · LOSSLESS KEYS", "2–8 Keys · 16-LUT", UiEditorTheme.CyanText, curveBody));

        // Color-over-Life Lossless Multi-Stop Gradient Card.
        var stopTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        stopTools.Children.Add(_stopSwatch);
        stopTools.Children.Add(_stopCombo);
        stopTools.Children.Add(VfxEditorTheme.MakeMiniChip("+ Stop", AddGradientStop));
        stopTools.Children.Add(VfxEditorTheme.MakeMiniChip("− Stop", RemoveGradientStop));
        Button applyStopsBtn = VfxEditorTheme.MakeToolButton(null, "Apply", () => _model.CommitColorStops(_model.SelectedEmitterId, _stops), primary: true);
        applyStopsBtn.Height = 24;
        applyStopsBtn.MinHeight = 24;
        stopTools.Children.Add(applyStopsBtn);

        var gradPresets = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddGradPreset(string label, VfxColorStop[] preset)
        {
            Button b = VfxEditorTheme.MakeMiniChip(label, () =>
            {
                _stops = preset.ToList();
                _selectedStopIdx = 0;
                _model.CommitColorStops(_model.SelectedEmitterId, _stops);
            });
            b.Margin = new Thickness(0, 0, 4, 4);
            gradPresets.Children.Add(b);
        }
        AddGradPreset("Fire", [new(0f, 1f, 0.96f, 0.78f, 1f), new(0.38f, 1f, 0.56f, 0.16f, 0.95f), new(0.8f, 0.82f, 0.18f, 0.08f, 0.6f), new(1f, 0.25f, 0.06f, 0.04f, 0f)]);
        AddGradPreset("Arcane", [new(0f, 0.94f, 0.88f, 1f, 1f), new(0.42f, 0.71f, 0.54f, 0.96f, 0.9f), new(0.78f, 0.22f, 0.74f, 0.97f, 0.55f), new(1f, 0.12f, 0.22f, 0.54f, 0f)]);
        AddGradPreset("Cyan", [new(0f, 0.92f, 0.99f, 1f, 1f), new(0.45f, 0.22f, 0.74f, 0.97f, 0.85f), new(1f, 0.14f, 0.38f, 0.92f, 0f)]);
        AddGradPreset("Smoke", [new(0f, 0.84f, 0.87f, 0.92f, 0.52f), new(0.55f, 0.52f, 0.56f, 0.64f, 0.34f), new(1f, 0.24f, 0.26f, 0.32f, 0f)]);
        AddGradPreset("Jade", [new(0f, 0.86f, 1f, 0.94f, 1f), new(0.45f, 0.20f, 0.78f, 0.48f, 0.9f), new(1f, 0.05f, 0.37f, 0.29f, 0f)]);

        var gradBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new Border
                {
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.LineStrong,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(2),
                    Child = _gradCanvas,
                },
                stopTools,
                BuildSliderRow("Stop Position (t)", _stopPosSlider, _stopPosVal),
                BuildSliderRow("Red (R)", _stopRSlider, _stopRVal),
                BuildSliderRow("Green (G)", _stopGSlider, _stopGVal),
                BuildSliderRow("Blue (B)", _stopBSlider, _stopBVal),
                BuildSliderRow("Alpha (A)", _stopASlider, _stopAVal),
                new TextBlock { Text = "Quick Lossless Presets", FontSize = 10.5, Foreground = UiEditorTheme.Subtle, Margin = new Thickness(0, 2, 0, 0) },
                gradPresets,
            },
        };
        _curvesHost.Children.Add(UiEditorTheme.CreateCard("COLOR OVER LIFE · LOSSLESS RGBA", "2–8 Stops", UiEditorTheme.AccentLight, gradBody));
    }

    private void WireControlEvents()
    {
        void BindSlider(Slider sl, string field, bool roundInt)
        {
            sl.PropertyChanged += (_, e) =>
            {
                if (_syncing || e.Property != Slider.ValueProperty) return;
                double v = roundInt ? Math.Round(sl.Value) : Math.Round(sl.Value, 2);
                _model.CommitHumanFieldEdit(_model.SelectedEmitterId, field, v);
            };
        }

        _renderModeCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || _renderModeCombo.SelectedIndex < 0) return;
            _model.CommitRenderMode(_model.SelectedEmitterId, (VfxRenderKind)_renderModeCombo.SelectedIndex);
        };
        _blendModeCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || _blendModeCombo.SelectedIndex < 0) return;
            _model.CommitBlendMode(_model.SelectedEmitterId, (VfxBlendKind)_blendModeCombo.SelectedIndex);
        };
        _simTierCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || _simTierCombo.SelectedIndex < 0) return;
            _model.CommitSimulationTier(_model.SelectedEmitterId, (VfxSimulationTierKind)_simTierCombo.SelectedIndex);
        };
        _proceduralShapeCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || _proceduralShapeCombo.SelectedIndex < 0) return;
            _model.CommitProceduralShape(_model.SelectedEmitterId, (VfxProceduralKind)_proceduralShapeCombo.SelectedIndex);
        };
        _texturePickerCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            int idx = _texturePickerCombo.SelectedIndex;
            if (idx >= 0 && idx < _textureChoices.Count)
            {
                (string? path, string? guid) = _textureChoices[idx];
                _model.CommitTextureBinding(_model.SelectedEmitterId, path, guid, autoSetTextureMode: path is not null || guid is not null);
            }
        };
        _flipBlendCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "flipbookBlend", _flipBlendCheck.IsChecked == true ? 1.0 : 0.0);
        };
        _texNearestCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _model.CommitTextureNearestFilter(_model.SelectedEmitterId, _texNearestCheck.IsChecked == true);
        };
        BindSlider(_flipColsSlider, "flipbookCols", roundInt: true);
        BindSlider(_flipRowsSlider, "flipbookRows", roundInt: true);
        BindSlider(_flipFpsSlider, "flipbookFps", roundInt: false);
        BindSlider(_softFadeSlider, "softFadeMeters", roundInt: false);

        BindSlider(_countSlider, "count", roundInt: true);
        BindSlider(_rateSlider, "ratePerSecond", roundInt: false);
        BindSlider(_emitDurSlider, "emitDurationTicks", roundInt: true);
        BindSlider(_lifeMinSlider, "lifeTicksMin", roundInt: true);
        BindSlider(_lifeSlider, "lifeTicksMax", roundInt: true);
        BindSlider(_sizeMinSlider, "sizeMin", roundInt: false);
        BindSlider(_sizeMaxSlider, "sizeMax", roundInt: false);
        BindSlider(_speedMaxSlider, "speedMax", roundInt: false);
        BindSlider(_gravityYSlider, "gravityY", roundInt: false);
        BindSlider(_dragSlider, "drag", roundInt: false);
        BindSlider(_intensitySlider, "hdrIntensity", roundInt: false);
        BindSlider(_lightingSlider, "lightingInfluence", roundInt: false);
        BindSlider(_fogSlider, "fogInfluence", roundInt: false);
        BindSlider(_turbulenceSlider, "turbulenceStrength", roundInt: false);
        BindSlider(_vortexSlider, "vortexStrength", roundInt: false);
        BindSlider(_bounceSlider, "collisionBounce", roundInt: false);
        BindSlider(_depthThicknessSlider, "depthCollisionThickness", roundInt: false);

        _customMeshCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            int idx = _customMeshCombo.SelectedIndex;
            if (idx >= 0 && idx < _customMeshGuids.Count)
                _model.CommitCustomMeshGuid(_model.SelectedEmitterId, _customMeshGuids[idx]);
        };

        _curveCanvas.PointerPressed += OnCurvePressed;
        _curveCanvas.PointerMoved += OnCurveMoved;
        _curveCanvas.PointerReleased += OnCurveReleased;
        _curveCanvas.PointerExited += OnCurveExited;
        _curveCanvas.SizeChanged += (_, _) => RenderCurveCanvas();
        _gradCanvas.PointerPressed += OnGradCanvasPressed;
        _gradCanvas.PointerMoved += OnGradCanvasMoved;
        _gradCanvas.PointerReleased += OnGradCanvasReleased;
        _gradCanvas.SizeChanged += (_, _) => RenderGradientCanvas();

        _sizeKeyCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_sizeKeyCombo.SelectedIndex >= 0 && _sizeKeyCombo.SelectedIndex < _sizeKeys.Count)
            {
                _selectedSizeKeyIdx = _sizeKeyCombo.SelectedIndex;
                SyncSizeKeySliders();
                RenderCurveCanvas();
            }
        };

        void OnSizeKeySliderChanged(AvaloniaPropertyChangedEventArgs e)
        {
            if (_syncing || e.Property != Slider.ValueProperty) return;
            if (_selectedSizeKeyIdx < 0 || _selectedSizeKeyIdx >= _sizeKeys.Count) return;
            _sizeKeys[_selectedSizeKeyIdx] = new VfxCurveKey(
                MathF.Round((float)Math.Clamp(_sizeKeyTimeSlider.Value, 0.0, 1.0), 2),
                MathF.Round((float)Math.Clamp(_sizeKeyScaleSlider.Value, 0.02, 16.0), 2));
            UpdateSizeKeyReadouts();
            RenderCurveCanvas();
        }
        _sizeKeyTimeSlider.PropertyChanged += (_, e) => OnSizeKeySliderChanged(e);
        _sizeKeyScaleSlider.PropertyChanged += (_, e) => OnSizeKeySliderChanged(e);

        _stopCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_stopCombo.SelectedIndex >= 0 && _stopCombo.SelectedIndex < _stops.Count)
            {
                _selectedStopIdx = _stopCombo.SelectedIndex;
                SyncStopSliders();
                RenderGradientCanvas();
            }
        };

        void OnStopChanged(AvaloniaPropertyChangedEventArgs e)
        {
            if (_syncing || e.Property != Slider.ValueProperty) return;
            if (_selectedStopIdx < 0 || _selectedStopIdx >= _stops.Count) return;
            _stops[_selectedStopIdx] = new VfxColorStop(
                (float)_stopPosSlider.Value,
                (float)_stopRSlider.Value,
                (float)_stopGSlider.Value,
                (float)_stopBSlider.Value,
                (float)_stopASlider.Value);
            UpdateStopReadouts();
            RenderGradientCanvas();
        }
        _stopPosSlider.PropertyChanged += (_, e) => OnStopChanged(e);
        _stopRSlider.PropertyChanged += (_, e) => OnStopChanged(e);
        _stopGSlider.PropertyChanged += (_, e) => OnStopChanged(e);
        _stopBSlider.PropertyChanged += (_, e) => OnStopChanged(e);
        _stopASlider.PropertyChanged += (_, e) => OnStopChanged(e);
    }

    internal void Refresh()
    {
        VfxEffectDocument doc = _model.ActiveDocument;
        VfxProposalRecord? staged = _model.StagedProposal;
        VfxEmitterModel? sel = doc.FindEmitter(_model.SelectedEmitterId) ?? doc.Emitters.FirstOrDefault();

        _aiBadge.IsVisible = staged is not null;
        _aiBadgeText.Text = staged is not null ? "1" : "0";

        VfxEditorTheme.SetSegmentActive(_segPropsBtn, _model.InspectorSubTab == VfxInspectorSubTab.Properties);
        VfxEditorTheme.SetSegmentActive(_segCurvesBtn, _model.InspectorSubTab == VfxInspectorSubTab.CurvesAndColor);
        VfxEditorTheme.SetSegmentActive(_segAiBtn, _model.InspectorSubTab == VfxInspectorSubTab.AiReview, violetAccent: true);

        _propsHost.IsVisible = _model.InspectorSubTab == VfxInspectorSubTab.Properties;
        _curvesHost.IsVisible = _model.InspectorSubTab == VfxInspectorSubTab.CurvesAndColor;
        _aiHost.IsVisible = _model.InspectorSubTab == VfxInspectorSubTab.AiReview;

        _syncing = true;
        try
        {
            if (sel is not null)
            {
                _heroDot.Background = VfxEditorTheme.RenderModeBrush(sel.RenderMode);
                _heroName.Text = sel.Id;
                _heroBadges.Children.Clear();
                _heroBadges.Children.Add(UiEditorTheme.CreatePill(sel.RenderMode.ToString(), UiEditorTheme.AccentSoft, UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight, 9.5));
                _heroBadges.Children.Add(UiEditorTheme.CreatePill(
                    sel.SimulationTier == VfxSimulationTierKind.GpuCompute ? "GPU" : "CPU",
                    sel.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeSoft : UiEditorTheme.SuccessSoft,
                    sel.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeBorder : UiEditorTheme.SuccessBorder,
                    sel.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeText : UiEditorTheme.SuccessText, 9.5));

                bool vis = _model.IsEmitterVisible(sel.Id);
                _heroVisBtn.Content = vis ? "● Visible" : "○ Muted";
                _heroVisBtn.Background = vis ? UiEditorTheme.SuccessSoft : UiEditorTheme.InsetBg;
                _heroVisBtn.BorderBrush = vis ? UiEditorTheme.SuccessBorder : UiEditorTheme.LineStrong;
                _heroVisBtn.Foreground = vis ? UiEditorTheme.SuccessText : UiEditorTheme.Subtle;

                _heroLockBtn.Content = sel.AiLocked ? "AI Locked" : "AI Editable";
                _heroLockBtn.Background = sel.AiLocked ? UiEditorTheme.WarningSoft : UiEditorTheme.InsetBg;
                _heroLockBtn.BorderBrush = sel.AiLocked ? UiEditorTheme.WarningBorder : UiEditorTheme.LineStrong;
                _heroLockBtn.Foreground = sel.AiLocked ? UiEditorTheme.WarningText : UiEditorTheme.Subtle;
                _lockBanner.IsVisible = sel.AiLocked;

                _renderModeCombo.SelectedIndex = Math.Clamp((int)sel.RenderMode, 0, 3);
                _blendModeCombo.SelectedIndex = Math.Clamp((int)sel.BlendMode, 0, 1);
                _simTierCombo.SelectedIndex = Math.Clamp((int)sel.SimulationTier, 0, 1);
                _proceduralShapeCombo.SelectedIndex = Math.Clamp((int)sel.ProceduralShape, 0, 3);
                _flipColsSlider.Value = Math.Clamp(sel.FlipbookCols, (byte)1, (byte)16);
                _flipColsValue.Text = sel.FlipbookCols.ToString();
                _flipRowsSlider.Value = Math.Clamp(sel.FlipbookRows, (byte)1, (byte)16);
                _flipRowsValue.Text = sel.FlipbookRows.ToString();
                _flipFpsSlider.Value = Math.Clamp(sel.FlipbookFps, 0.0f, 60.0f);
                _flipFpsValue.Text = sel.FlipbookFps <= 0.01f ? "0 (Life)" : $"{sel.FlipbookFps:0.#} fps";
                _flipBlendCheck.IsChecked = sel.FlipbookBlend;
                _texNearestCheck.IsChecked = sel.TextureNearestFilter;
                _softFadeSlider.Value = Math.Clamp(sel.SoftFadeMeters, 0.0f, 4.0f);
                _softFadeValue.Text = sel.SoftFadeMeters <= 0.001f ? "0.00 (Hard)" : $"{sel.SoftFadeMeters:0.00} m";
                SyncTexturePickerAndPreview(sel);

                _countSlider.Maximum = Math.Max(96, sel.Capacity);
                _countSlider.Value = sel.BurstCount;
                _countValue.Text = sel.BurstCount.ToString();
                _rateSlider.Value = Math.Clamp(sel.RatePerSecond, 0.0f, 600.0f);
                _rateValue.Text = $"{sel.RatePerSecond:0.#}/s";
                _emitDurSlider.Value = Math.Clamp(sel.EmitDurationTicks, 0u, 180u);
                _emitDurValue.Text = sel.EmitDurationTicks == 0 ? "0 (Burst)" : $"{sel.EmitDurationTicks} F";
                _lifeMinSlider.Value = Math.Clamp(sel.LifeTicksMin, 1u, 72u);
                _lifeMinValue.Text = $"{sel.LifeTicksMin} F";
                _lifeSlider.Value = Math.Clamp(sel.LifeTicksMax, 1u, 72u);
                _lifeValue.Text = $"{sel.LifeTicksMax} F · {sel.LifeTicksMax / 60.0:0.00}s";
                _sizeMinSlider.Value = Math.Clamp(sel.SizeMin, 0.02f, 3.0f);
                _sizeMinValue.Text = $"{sel.SizeMin:0.00} m";
                _sizeMaxSlider.Value = Math.Clamp(sel.SizeMax, 0.02f, 3.0f);
                _sizeMaxValue.Text = $"{sel.SizeMax:0.00} m";
                _speedMaxSlider.Value = Math.Clamp(sel.SpeedMax, 0.0f, 20.0f);
                _speedMaxValue.Text = $"{sel.SpeedMax:0.00} m/s";
                _gravityYSlider.Value = Math.Clamp(sel.Gravity[1], -25.0f, 15.0f);
                _gravityYValue.Text = $"{sel.Gravity[1]:0.00}";
                _dragSlider.Value = Math.Clamp(sel.Drag, 0.0f, 10.0f);
                _dragValue.Text = $"{sel.Drag:0.00}";
                _intensitySlider.Value = Math.Clamp(sel.HdrIntensity, 0.2f, 8.0f);
                _intensityValue.Text = $"{sel.HdrIntensity:0.00}×";
                _lightingSlider.Value = Math.Clamp(sel.LightingInfluence, 0.0f, 1.0f);
                _lightingValue.Text = $"{sel.LightingInfluence:0.00}";
                _fogSlider.Value = Math.Clamp(sel.FogInfluence, 0.0f, 1.0f);
                _fogValue.Text = $"{sel.FogInfluence:0.00}";
                _turbulenceSlider.Value = Math.Clamp(sel.TurbulenceStrength, 0.0f, 12.0f);
                _turbulenceValue.Text = $"{sel.TurbulenceStrength:0.00}";
                _vortexSlider.Value = Math.Clamp(sel.VortexStrength, -15.0f, 15.0f);
                _vortexValue.Text = $"{sel.VortexStrength:0.00}";
                _bounceSlider.Value = Math.Clamp(sel.CollisionBounce, 0.0f, 1.0f);
                _bounceValue.Text = $"{sel.CollisionBounce:0.00}";
                _depthThicknessSlider.Value = Math.Clamp(sel.DepthCollisionThickness, 0.05f, 2.5f);
                _depthThicknessValue.Text = $"{sel.DepthCollisionThickness:0.00} m";

                _meshInfoText.Text = string.IsNullOrWhiteSpace(sel.CustomMeshAssetGuid)
                    ? $"Tier: {sel.SimulationTier} · Blend: {sel.BlendMode} · DepthCol: {sel.DepthCollisionMode}"
                    : $"Custom StaticMesh GUID: {sel.CustomMeshAssetGuid}";
                SyncMeshPicker(sel);

                string subSummary = sel.SubEmitters.Count == 0
                    ? "none"
                    : string.Join(", ", sel.SubEmitters.Select(r => $"{r.Trigger}→{r.TargetEmitterId ?? r.TargetEmitterIndex?.ToString()}×{r.SpawnCount}"));
                _moduleStackText.Text =
                    $"Spawn: burst={sel.BurstCount}, rate={sel.RatePerSecond:0.#}/s, cap={sel.Capacity}\n" +
                    $"Init: shape={sel.EmitShape}, speed=[{sel.SpeedMin:0.#},{sel.SpeedMax:0.#}], life={sel.LifeTicksMin}..{sel.LifeTicksMax} F\n" +
                    $"Update: gravY={sel.Gravity[1]:0.#}, col={sel.CollisionMode}, depthCol={sel.DepthCollisionMode}\n" +
                    $"Sub-Emitters: {subSummary}";

                SyncCurveHandles(sel);
                _stops = VfxEditorWorkspaceModel.GetEditableColorStops(sel);
                _selectedStopIdx = Math.Clamp(_selectedStopIdx, 0, Math.Max(0, _stops.Count - 1));
                SyncStopCombo();
                SyncStopSliders();
            }
        }
        finally
        {
            _syncing = false;
        }

        RebuildAiTab(doc, staged);
        RenderCurveCanvas();
        RenderGradientCanvas();
    }

    private void RebuildAiTab(VfxEffectDocument doc, VfxProposalRecord? staged)
    {
        _aiHost.Children.Clear();
        if (staged is not null)
        {
            (VfxSimulationSummary sumA, VfxSimulationSummary? sumB) = _model.SimulateSummaries();
            (double odA, _, _, _, _) = VfxBatchVerifier.EvaluateBudget(doc, sumA);
            (double odB, _, _, _, bool mobB) = sumB is not null
                ? VfxBatchVerifier.EvaluateBudget(staged.CandidateDocument, sumB)
                : (odA, 0, 0, true, true);
            long smokeA = sumA.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke");
            long smokeB = sumB?.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke") ?? smokeA;
            string lockedNames = string.Join(", ", doc.Emitters.Where(static e => e.AiLocked).Select(static e => e.Id));

            var diffStack = new StackPanel { Spacing = 4 };
            foreach (VfxFieldChange ch in staged.Changes)
            {
                var row = new DockPanel();
                var vals = new TextBlock
                {
                    Text = $"{ch.OldValue:0.##} → {ch.NewValue:0.##}",
                    FontSize = 11,
                    FontFamily = UiEditorTheme.MonoFont,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = UiEditorTheme.SuccessText,
                };
                DockPanel.SetDock(vals, Dock.Right);
                row.Children.Add(vals);
                row.Children.Add(new TextBlock
                {
                    Text = $"{ch.EmitterId}.{ch.Field}",
                    FontSize = 11,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = UiEditorTheme.AccentLight,
                });
                diffStack.Children.Add(row);
            }

            var invBox = new Border
            {
                Background = UiEditorTheme.SuccessSoft,
                BorderBrush = UiEditorTheme.SuccessBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 7),
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock { Text = "✓ 60 Hz Trajectory Invariance & Budget Verified", FontSize = 11, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.SuccessText },
                        new TextBlock { Text = $"• Locked tracks ({(string.IsNullOrEmpty(lockedNames) ? "none" : lockedNames)}): Δ = 0.000 (bit-identical)", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = smokeA > 0 ? $"• Smoke particle-ticks: {smokeA} → {smokeB} (-{(1.0 - (double)smokeB / smokeA) * 100.0:0.0}%)" : $"• Peak live: {sumA.PeakLiveParticles} → {sumB?.PeakLiveParticles ?? sumA.PeakLiveParticles}", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText },
                        new TextBlock { Text = $"• Overdraw: {odA:0.00}× → {odB:0.00}× · Mobile {(mobB ? "PASS" : "WARN")}", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText },
                    },
                },
            };

            var actionRow1 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6 };
            Button acceptBtn = VfxEditorTheme.MakeToolButton(null, "Accept Proposal", () => _model.AcceptStagedProposal(), okAccent: true);
            Button rejectBtn = VfxEditorTheme.MakeToolButton(null, "Reject", () => _model.RejectStagedProposal(), dangerAccent: true);
            acceptBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            rejectBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            acceptBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            rejectBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(acceptBtn, 0);
            Grid.SetColumn(rejectBtn, 1);
            actionRow1.Children.Add(acceptBtn);
            actionRow1.Children.Add(rejectBtn);

            var actionRow2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6 };
            Button compareBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSplit, "Compare A/B", () => _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB));
            Button jsonBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSparkles, "Trial JSON…", OpenJsonTrialDialog, aiAccent: true);
            compareBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            jsonBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            compareBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            jsonBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(compareBtn, 0);
            Grid.SetColumn(jsonBtn, 1);
            actionRow2.Children.Add(compareBtn);
            actionRow2.Children.Add(jsonBtn);

            var body = new StackPanel
            {
                Spacing = 9,
                Children =
                {
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(staged.Summary)
                            ? "Mobile budget optimization staged on isolated copy without touching locked emitters."
                            : staged.Summary,
                        FontSize = 11.5,
                        Foreground = UiEditorTheme.Ink,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new Border
                    {
                        Background = UiEditorTheme.InsetBg,
                        BorderBrush = UiEditorTheme.Line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(8, 6),
                        Child = diffStack,
                    },
                    invBox,
                    actionRow1,
                    actionRow2,
                },
            };

            _aiHost.Children.Add(VfxEditorTheme.CreateStyledCard(
                $"STAGED AI PROPOSAL · {staged.ProposalId}",
                $"Base r{staged.BaseRevision}",
                VfxEditorTheme.VioletText,
                body,
                violetAccent: true));
        }
        else
        {
            Button genBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSparkles, "Generate Mobile Budget Proposal", () =>
            {
                VfxOperationResult res = _model.GenerateMobileProposal();
                if (res.Ok) _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
            }, aiAccent: true);
            genBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            genBtn.HorizontalContentAlignment = HorizontalAlignment.Center;

            Button trialBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconTerminal, "Inspect / Trial vfx.propose JSON…", OpenJsonTrialDialog);
            trialBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            trialBtn.HorizontalContentAlignment = HorizontalAlignment.Center;

            var body = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"No pending AI proposal for '{doc.Id}' (r{_model.CurrentRevision}). Stage a mobile budget optimization or test AI Lock / StaleRevision guards via JSON trial.",
                        FontSize = 11.5,
                        Foreground = UiEditorTheme.Muted,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    genBtn,
                    trialBtn,
                },
            };
            _aiHost.Children.Add(UiEditorTheme.CreateCard("AI CO-EDITING WORKBENCH", "Idle", UiEditorTheme.SuccessText, body));
        }
    }

    internal void OpenJsonTrialDialog()
    {
        _stopPlayback();
        Window owner = _ownerProvider();
        var dlg = new Window
        {
            Title = "Atlantis VFX · vfx.propose JSON Trial & Guard Tester",
            Width = 640,
            Height = 470,
            Background = UiEditorTheme.DockBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var editor = new TextBox
        {
            Text = _model.BuildDefaultProposalJson(),
            AcceptsReturn = true,
            FontFamily = UiEditorTheme.MonoFont,
            FontSize = 11.5,
            Height = 260,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            Foreground = UiEditorTheme.AccentLight,
            TextWrapping = TextWrapping.NoWrap,
        };
        var errLabel = new TextBlock { Foreground = UiEditorTheme.WarningText, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };

        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        presetRow.Children.Add(VfxEditorTheme.MakeMiniChip("Safe Mobile Cut", () =>
        {
            editor.Text = _model.BuildDefaultProposalJson();
            errLabel.Text = string.Empty;
        }));
        presetRow.Children.Add(VfxEditorTheme.MakeMiniChip("Test Locked Emitter", () =>
        {
            VfxEmitterModel locked = _model.ActiveDocument.Emitters.FirstOrDefault(static e => e.AiLocked) ?? _model.ActiveDocument.Emitters[0];
            editor.Text = $"{{\n  \"documentId\": \"{_model.ActiveDocument.Id}\",\n  \"expectedRevision\": {_model.CurrentRevision},\n  \"requestId\": \"trial-lock-test\",\n  \"ops\": [\n    {{ \"op\": \"set\", \"emitterId\": \"{locked.Id}\", \"field\": \"count\", \"value\": 4 }}\n  ]\n}}";
            errLabel.Text = string.Empty;
        }));
        presetRow.Children.Add(VfxEditorTheme.MakeMiniChip("Test Stale Revision", () =>
        {
            VfxEmitterModel em = _model.ActiveDocument.Emitters.FirstOrDefault(static e => !e.AiLocked) ?? _model.ActiveDocument.Emitters[0];
            editor.Text = $"{{\n  \"documentId\": \"{_model.ActiveDocument.Id}\",\n  \"expectedRevision\": {Math.Max(0, _model.CurrentRevision - 1)},\n  \"requestId\": \"trial-stale-test\",\n  \"ops\": [\n    {{ \"op\": \"set\", \"emitterId\": \"{em.Id}\", \"field\": \"count\", \"value\": 10 }}\n  ]\n}}";
            errLabel.Text = string.Empty;
        }));

        Button validateBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSparkles, "Validate & Stage Proposal", () =>
        {
            VfxOperationResult res = _model.TryStageProposalJson(editor.Text ?? string.Empty);
            if (res.Ok)
            {
                _model.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
                _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
                dlg.Close();
            }
            else
            {
                errLabel.Text = $"{res.ErrorCode}: {res.Message}";
            }
        }, aiAccent: true);
        Button closeBtn = VfxEditorTheme.MakeToolButton(null, "Close", () => dlg.Close());

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(closeBtn);
        btnRow.Children.Add(validateBtn);

        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "Edit ops JSON and submit against the live VfxAuthoringSession to verify ScopeDenied (AI Lock), StaleRevision, and budget checks.",
                    FontSize = 11.5,
                    Foreground = UiEditorTheme.Muted,
                    TextWrapping = TextWrapping.Wrap,
                },
                presetRow,
                editor,
                errLabel,
                btnRow,
            },
        };
        _ = dlg.ShowDialog(owner);
    }

    private void SyncMeshPicker(VfxEmitterModel em)
    {
        var labels = new List<string> { "(Procedural Only)" };
        _customMeshGuids.Clear();
        _customMeshGuids.Add(null);

        int selIdx = 0;
        string? cur = string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid) ? null : em.CustomMeshAssetGuid.Trim().ToLowerInvariant();
        foreach (VfxCatalogAssetEntry entry in _model.CatalogMeshes)
        {
            string shortGuid = entry.Guid.Length >= 8 ? entry.Guid[..8] : entry.Guid;
            labels.Add($"{entry.DisplayName} ({shortGuid}…)");
            _customMeshGuids.Add(entry.Guid);
            if (cur is not null && string.Equals(cur, entry.Guid, StringComparison.OrdinalIgnoreCase))
                selIdx = _customMeshGuids.Count - 1;
        }
        if (cur is not null && selIdx == 0)
        {
            labels.Add($"Custom ({cur[..Math.Min(8, cur.Length)]}…)");
            _customMeshGuids.Add(cur);
            selIdx = _customMeshGuids.Count - 1;
        }
        _customMeshCombo.ItemsSource = labels;
        _customMeshCombo.SelectedIndex = selIdx;
    }

    private static Canvas BuildCheckerboardCanvas(int width, int height, int tile)
    {
        var c = new Canvas { Width = width, Height = height, ClipToBounds = true, IsHitTestVisible = false };
        var dark = new SolidColorBrush(Color.FromRgb(22, 26, 36));
        var light = new SolidColorBrush(Color.FromRgb(34, 40, 54));
        for (int y = 0; y < height; y += tile)
        {
            for (int x = 0; x < width; x += tile)
            {
                var r = new Rectangle
                {
                    Width = Math.Min(tile, width - x),
                    Height = Math.Min(tile, height - y),
                    Fill = (((x / tile) + (y / tile)) & 1) == 0 ? dark : light,
                };
                Canvas.SetLeft(r, x);
                Canvas.SetTop(r, y);
                c.Children.Add(r);
            }
        }
        return c;
    }

    private void SyncTexturePickerAndPreview(VfxEmitterModel em)
    {
        var labels = new List<string> { "(None / 1×1 White)" };
        _textureChoices.Clear();
        _textureChoices.Add((null, null));

        string? curPath = string.IsNullOrWhiteSpace(em.TextureAssetPath) ? null : em.TextureAssetPath.Trim().Replace('\\', '/');
        string? curGuid = string.IsNullOrWhiteSpace(em.TextureAssetGuid) ? null : em.TextureAssetGuid.Trim().ToLowerInvariant();
        int selIdx = 0;

        foreach (VfxProjectTextureEntry tex in _model.ProjectTextures)
        {
            string tag = tex.CatalogGuid is not null ? $"GUID:{tex.CatalogGuid[..Math.Min(8, tex.CatalogGuid.Length)]}" : tex.Format.ToUpperInvariant();
            labels.Add($"{tex.DisplayName} · {tex.Width}×{tex.Height} [{tag}]");
            _textureChoices.Add((tex.RelativePath, tex.CatalogGuid));
            if (curPath is not null && tex.RelativePath is not null &&
                string.Equals(curPath, tex.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = _textureChoices.Count - 1;
            }
            else if (curGuid is not null && tex.CatalogGuid is not null &&
                     string.Equals(curGuid, tex.CatalogGuid, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = _textureChoices.Count - 1;
            }
        }

        if ((curPath is not null || curGuid is not null) && selIdx == 0)
        {
            string missingLabel = curPath is not null
                ? curPath
                : $"GUID {curGuid![..Math.Min(8, curGuid!.Length)]}…";
            labels.Add($"(Bound) {missingLabel}");
            _textureChoices.Add((curPath, curGuid));
            selIdx = _textureChoices.Count - 1;
        }

        _texturePickerCombo.ItemsSource = labels;
        _texturePickerCombo.SelectedIndex = selIdx;

        UpdateTextureThumbnailAndGrid(em);
    }

    private void UpdateTextureThumbnailAndGrid(VfxEmitterModel em)
    {
        _texGridCanvas.Children.Clear();
        string? fullPath = _model.ResolveEmitterTextureFilePath(em);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            _texPreviewImage.Source = null;
            _texPlaceholderText.IsVisible = true;
            if (!string.IsNullOrWhiteSpace(em.TextureAssetPath) || !string.IsNullOrWhiteSpace(em.TextureAssetGuid))
            {
                _texInfoText.Foreground = UiEditorTheme.WarningText;
                _texInfoText.Text = $"Unresolved texture:\n{em.TextureAssetPath ?? em.TextureAssetGuid}\nCheck project root or catalog.";
            }
            else
            {
                _texInfoText.Foreground = UiEditorTheme.Muted;
                _texInfoText.Text = $"Mode: {em.ProceduralShape}\nSlot: {em.TextureSlotIndex} (1×1 White)\nFlipbook: {em.FlipbookCols}×{em.FlipbookRows} · Soft: {em.SoftFadeMeters:0.00} m";
            }
            return;
        }

        var fileInfo = new FileInfo(fullPath);
        string cacheKey = $"{fullPath}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}";
        if (!string.Equals(_cachedTexPreviewKey, cacheKey, StringComparison.Ordinal))
        {
            _cachedTexBitmap?.Dispose();
            _cachedTexBitmap = null;
            _cachedTexPreviewKey = null;
            _cachedTexWidth = 0;
            _cachedTexHeight = 0;

            try
            {
                byte[] bytes = File.ReadAllBytes(fullPath);
                if (VfxTextureCodec.TryDecodeRgba8(bytes, fullPath, out VfxTextureInfo? info, out byte[] rgba, out _, out _) &&
                    info is not null && info.Width > 0 && info.Height > 0)
                {
                    var bmp = new WriteableBitmap(
                        new PixelSize(info.Width, info.Height),
                        new Vector(96, 96),
                        PixelFormat.Rgba8888,
                        AlphaFormat.Unpremul);
                    using (ILockedFramebuffer fb = bmp.Lock())
                    {
                        int srcStride = info.Width * 4;
                        if (fb.RowBytes == srcStride)
                        {
                            Marshal.Copy(rgba, 0, fb.Address, rgba.Length);
                        }
                        else
                        {
                            for (int y = 0; y < info.Height; ++y)
                            {
                                Marshal.Copy(rgba, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
                            }
                        }
                    }
                    _cachedTexBitmap = bmp;
                    _cachedTexPreviewKey = cacheKey;
                    _cachedTexWidth = info.Width;
                    _cachedTexHeight = info.Height;
                }
            }
            catch
            {
                _cachedTexBitmap = null;
            }
        }

        if (_cachedTexBitmap is null || _cachedTexWidth <= 0 || _cachedTexHeight <= 0)
        {
            _texPreviewImage.Source = null;
            _texPlaceholderText.IsVisible = true;
            _texInfoText.Foreground = UiEditorTheme.WarningText;
            _texInfoText.Text = $"Decode failed:\n{System.IO.Path.GetFileName(fullPath)}";
            return;
        }

        _texPreviewImage.Source = _cachedTexBitmap;
        _texPlaceholderText.IsVisible = false;

        int cols = Math.Max(1, (int)em.FlipbookCols);
        int rows = Math.Max(1, (int)em.FlipbookRows);
        bool divisible = (_cachedTexWidth % cols == 0) && (_cachedTexHeight % rows == 0);
        bool mobileWarn = _cachedTexWidth > VfxTextureCodec.MobileMaxTextureDimension ||
                          _cachedTexHeight > VfxTextureCodec.MobileMaxTextureDimension;
        string fmt = System.IO.Path.GetExtension(fullPath).TrimStart('.').ToUpperInvariant();
        string cellNote = cols > 1 || rows > 1
            ? $"\nGrid: {cols}×{rows} ({_cachedTexWidth / cols}×{_cachedTexHeight / rows} px)"
            : "\nSingle frame (1×1)";
        string warnNote = "";
        if (!divisible) warnNote += "\n⚠ Not divisible by grid";
        if (mobileWarn) warnNote += "\n⚠ >1024px (mobile limit)";
        if (em.ProceduralShape != VfxProceduralKind.Texture) warnNote += $"\nℹ Masked by {em.ProceduralShape}";

        _texInfoText.Foreground = (!divisible || mobileWarn) ? UiEditorTheme.WarningText : UiEditorTheme.CyanText;
        _texInfoText.Text = $"{System.IO.Path.GetFileName(fullPath)}\n{_cachedTexWidth}×{_cachedTexHeight} [{fmt}] · {(em.TextureNearestFilter ? "Nearest" : "Linear")}{cellNote}{warnNote}";

        if (cols > 1 || rows > 1)
        {
            double box = 92.0;
            double scale = Math.Min(box / _cachedTexWidth, box / _cachedTexHeight);
            double drawW = _cachedTexWidth * scale;
            double drawH = _cachedTexHeight * scale;
            double offX = (box - drawW) * 0.5;
            double offY = (box - drawH) * 0.5;
            IBrush gridBrush = divisible
                ? new SolidColorBrush(Color.FromArgb(190, 56, 189, 248))
                : new SolidColorBrush(Color.FromArgb(210, 245, 158, 11));

            var border = new Rectangle
            {
                Width = drawW,
                Height = drawH,
                Stroke = gridBrush,
                StrokeThickness = 1.0,
            };
            Canvas.SetLeft(border, offX);
            Canvas.SetTop(border, offY);
            _texGridCanvas.Children.Add(border);

            for (int c = 1; c < cols; ++c)
            {
                double x = offX + (drawW * c / cols);
                _texGridCanvas.Children.Add(new Line
                {
                    StartPoint = new Point(x, offY),
                    EndPoint = new Point(x, offY + drawH),
                    Stroke = gridBrush,
                    StrokeThickness = 1.0,
                });
            }
            for (int r = 1; r < rows; ++r)
            {
                double y = offY + (drawH * r / rows);
                _texGridCanvas.Children.Add(new Line
                {
                    StartPoint = new Point(offX, y),
                    EndPoint = new Point(offX + drawW, y),
                    Stroke = gridBrush,
                    StrokeThickness = 1.0,
                });
            }
        }
    }

    private void SyncCurveHandles(VfxEmitterModel em)
    {
        _sizeKeys = VfxEditorWorkspaceModel.ExtractSizeKeysFromEmitter(em);
        _selectedSizeKeyIdx = Math.Clamp(_selectedSizeKeyIdx, 0, Math.Max(0, _sizeKeys.Count - 1));
        SyncSizeKeyCombo();
        SyncSizeKeySliders();
    }

    private float GetCurveYMax()
    {
        float peak = 0.0f;
        for (int i = 0; i < _sizeKeys.Count; ++i)
        {
            if (_sizeKeys[i].Value > peak) peak = _sizeKeys[i].Value;
        }
        return Math.Clamp(MathF.Max(2.0f, peak * 1.15f), 2.0f, 16.0f);
    }

    private void AddSizeKey()
    {
        if (_sizeKeys.Count >= 8) return;
        float t = _sizeKeys.Count == 0
            ? 0.5f
            : Math.Clamp(_sizeKeys[Math.Clamp(_selectedSizeKeyIdx, 0, _sizeKeys.Count - 1)].Time + 0.14f, 0.04f, 0.96f);
        float[] lut = VfxEmitterModel.BuildSizeLutFromKeys(_sizeKeys);
        int idx = Math.Clamp((int)Math.Round(t * (VfxEmitterModel.CurveSampleCount - 1)), 0, VfxEmitterModel.CurveSampleCount - 1);
        _sizeKeys.Add(new VfxCurveKey(MathF.Round(t, 2), MathF.Round(Math.Clamp(lut[idx], 0.02f, 16.0f), 2)));
        _sizeKeys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        _selectedSizeKeyIdx = Math.Clamp(_sizeKeys.FindIndex(k => MathF.Abs(k.Time - MathF.Round(t, 2)) < 0.005f), 0, _sizeKeys.Count - 1);
        SyncSizeKeyCombo();
        SyncSizeKeySliders();
        RenderCurveCanvas();
        _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys);
    }

    private void RemoveSelectedSizeKey()
    {
        if (_sizeKeys.Count <= 2) return;
        _sizeKeys.RemoveAt(Math.Clamp(_selectedSizeKeyIdx, 0, _sizeKeys.Count - 1));
        _selectedSizeKeyIdx = Math.Clamp(_selectedSizeKeyIdx, 0, _sizeKeys.Count - 1);
        SyncSizeKeyCombo();
        SyncSizeKeySliders();
        RenderCurveCanvas();
        _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys);
    }

    private void SyncSizeKeyCombo()
    {
        bool prev = _syncing;
        _syncing = true;
        try
        {
            _sizeKeyCombo.ItemsSource = _sizeKeys.Select((k, i) => $"Key {i + 1} @ {k.Time:0.00}").ToArray();
            if (_sizeKeys.Count > 0) _sizeKeyCombo.SelectedIndex = Math.Clamp(_selectedSizeKeyIdx, 0, _sizeKeys.Count - 1);
        }
        finally { _syncing = prev; }
    }

    private void SyncSizeKeySliders()
    {
        if (_selectedSizeKeyIdx < 0 || _selectedSizeKeyIdx >= _sizeKeys.Count) return;
        bool prev = _syncing;
        _syncing = true;
        try
        {
            VfxCurveKey k = _sizeKeys[_selectedSizeKeyIdx];
            _sizeKeyScaleSlider.Maximum = Math.Max(3.0, Math.Ceiling(k.Value + 0.5));
            _sizeKeyTimeSlider.Value = Math.Clamp(k.Time, 0.0f, 1.0f);
            _sizeKeyScaleSlider.Value = Math.Clamp(k.Value, 0.02f, (float)_sizeKeyScaleSlider.Maximum);
            UpdateSizeKeyReadouts();
        }
        finally { _syncing = prev; }
    }

    private void UpdateSizeKeyReadouts()
    {
        _sizeKeyTimeVal.Text = $"{_sizeKeyTimeSlider.Value:0.00}";
        _sizeKeyScaleVal.Text = $"{_sizeKeyScaleSlider.Value:0.00}×";
    }

    private void OnCurvePressed(object? sender, PointerPressedEventArgs e)
    {
        double w = _curveCanvas.Bounds.Width;
        double h = _curveCanvas.Bounds.Height;
        if (w < 24 || h < 24) return;
        const double pad = 14.0;
        double pw = w - pad * 2;
        double ph = h - pad * 2;
        float yMax = GetCurveYMax();
        Point p = e.GetPosition(_curveCanvas);
        bool isRightClick = e.GetCurrentPoint(_curveCanvas).Properties.IsRightButtonPressed;

        int best = -1;
        double bestDist = 15.0;
        for (int i = 0; i < _sizeKeys.Count; ++i)
        {
            double hx = pad + pw * Math.Clamp(_sizeKeys[i].Time, 0.0f, 1.0f);
            double hy = (h - pad) - ph * Math.Clamp(_sizeKeys[i].Value / yMax, 0.0f, 1.0f);
            double d = Math.Sqrt((p.X - hx) * (p.X - hx) + (p.Y - hy) * (p.Y - hy));
            if (d < bestDist) { bestDist = d; best = i; }
        }

        if (best >= 0)
        {
            if (isRightClick)
            {
                if (_sizeKeys.Count > 2)
                {
                    _sizeKeys.RemoveAt(best);
                    _selectedSizeKeyIdx = Math.Clamp(best - 1, 0, _sizeKeys.Count - 1);
                    _hoveredSizeKeyIdx = -1;
                    SyncSizeKeyCombo();
                    SyncSizeKeySliders();
                    RenderCurveCanvas();
                    _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys);
                }
                return;
            }

            _selectedSizeKeyIdx = best;
            _draggingSizeKeyIdx = best;
            _draggedSizeKeyMoved = false;
            e.Pointer.Capture(_curveCanvas);
            SyncSizeKeyCombo();
            SyncSizeKeySliders();
            UpdateDraggedCurve(p);
            return;
        }

        if (!isRightClick && _sizeKeys.Count < 8)
        {
            float t = MathF.Round((float)Math.Clamp((p.X - pad) / Math.Max(12.0, pw), 0.0, 1.0), 2);
            float val = MathF.Round((float)Math.Clamp(((h - pad) - p.Y) / Math.Max(12.0, ph), 0.01, 1.0) * yMax, 2);
            val = MathF.Max(0.02f, val);
            var inserted = new VfxCurveKey(t, val);
            _sizeKeys.Add(inserted);
            _sizeKeys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            int insertedIdx = _sizeKeys.IndexOf(inserted);
            if (insertedIdx < 0) insertedIdx = _sizeKeys.Count - 1;
            _selectedSizeKeyIdx = insertedIdx;
            _draggingSizeKeyIdx = insertedIdx;
            _draggedSizeKeyMoved = true;
            e.Pointer.Capture(_curveCanvas);
            SyncSizeKeyCombo();
            SyncSizeKeySliders();
            RenderCurveCanvas();
        }
    }

    private void OnCurveMoved(object? sender, PointerEventArgs e)
    {
        Point p = e.GetPosition(_curveCanvas);
        if (_draggingSizeKeyIdx >= 0)
        {
            UpdateDraggedCurve(p);
            return;
        }

        double w = _curveCanvas.Bounds.Width;
        double h = _curveCanvas.Bounds.Height;
        if (w < 24 || h < 24) return;
        const double pad = 14.0;
        double pw = w - pad * 2;
        double ph = h - pad * 2;
        float yMax = GetCurveYMax();
        int hover = -1;
        double bestDist = 14.0;
        for (int i = 0; i < _sizeKeys.Count; ++i)
        {
            double hx = pad + pw * Math.Clamp(_sizeKeys[i].Time, 0.0f, 1.0f);
            double hy = (h - pad) - ph * Math.Clamp(_sizeKeys[i].Value / yMax, 0.0f, 1.0f);
            double d = Math.Sqrt((p.X - hx) * (p.X - hx) + (p.Y - hy) * (p.Y - hy));
            if (d < bestDist) { bestDist = d; hover = i; }
        }
        if (hover != _hoveredSizeKeyIdx)
        {
            _hoveredSizeKeyIdx = hover;
            RenderCurveCanvas();
        }
    }

    private void OnCurveExited(object? sender, PointerEventArgs e)
    {
        if (_draggingSizeKeyIdx < 0 && _hoveredSizeKeyIdx >= 0)
        {
            _hoveredSizeKeyIdx = -1;
            RenderCurveCanvas();
        }
    }

    private void OnCurveReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingSizeKeyIdx < 0) return;
        bool shouldCommit = _draggedSizeKeyMoved;
        _draggingSizeKeyIdx = -1;
        _draggedSizeKeyMoved = false;
        e.Pointer.Capture(null);
        if (shouldCommit)
        {
            _sizeKeys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            _model.CommitSizeKeys(_model.SelectedEmitterId, _sizeKeys);
        }
        else
        {
            RenderCurveCanvas();
        }
    }

    private void UpdateDraggedCurve(Point p)
    {
        double w = _curveCanvas.Bounds.Width;
        double h = _curveCanvas.Bounds.Height;
        if (w < 24 || h < 24 || _draggingSizeKeyIdx < 0 || _draggingSizeKeyIdx >= _sizeKeys.Count) return;
        const double pad = 14.0;
        double pw = w - pad * 2;
        double ph = h - pad * 2;
        float yMax = GetCurveYMax();

        float t = MathF.Round((float)Math.Clamp((p.X - pad) / Math.Max(12.0, pw), 0.0, 1.0), 2);
        float val = MathF.Round(MathF.Max(0.02f, (float)Math.Clamp(((h - pad) - p.Y) / Math.Max(12.0, ph), 0.0, 1.0) * yMax), 2);
        VfxCurveKey cur = _sizeKeys[_draggingSizeKeyIdx];
        if (MathF.Abs(t - cur.Time) > 0.004f || MathF.Abs(val - cur.Value) > 0.004f)
        {
            _sizeKeys[_draggingSizeKeyIdx] = new VfxCurveKey(t, val);
            _draggedSizeKeyMoved = true;
            SyncSizeKeySliders();
            RenderCurveCanvas();
        }
    }

    private void RenderCurveCanvas()
    {
        _curveCanvas.Children.Clear();
        double w = _curveCanvas.Bounds.Width;
        double h = _curveCanvas.Bounds.Height;
        if (w < 24 || h < 24) return;
        const double pad = 14.0;
        double pw = w - pad * 2;
        double ph = h - pad * 2;
        float yMax = GetCurveYMax();

        // Gridlines.
        IBrush gridCol = UiEditorTheme.Solid(0x20232E);
        for (int i = 0; i <= 4; ++i)
        {
            double gx = pad + pw * (i / 4.0);
            double gy = pad + ph * (i / 4.0);
            _curveCanvas.Children.Add(new Line { StartPoint = new Point(gx, pad), EndPoint = new Point(gx, h - pad), Stroke = gridCol, StrokeThickness = 1 });
            _curveCanvas.Children.Add(new Line { StartPoint = new Point(pad, gy), EndPoint = new Point(w - pad, gy), Stroke = gridCol, StrokeThickness = 1 });
        }

        // 1.0x reference line.
        double y1 = (h - pad) - ph * Math.Clamp(1.0 / yMax, 0.0, 1.0);
        _curveCanvas.Children.Add(new Line
        {
            StartPoint = new Point(pad, y1),
            EndPoint = new Point(w - pad, y1),
            Stroke = UiEditorTheme.Alpha(0x50, 0x38BDF8),
            StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 },
        });
        var yLabel = new TextBlock { Text = $"{yMax:0.0}×", FontSize = 8.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, IsHitTestVisible = false };
        Canvas.SetLeft(yLabel, pad + 2);
        Canvas.SetTop(yLabel, pad - 1);
        _curveCanvas.Children.Add(yLabel);

        float[] lut = VfxEmitterModel.BuildSizeLutFromKeys(_sizeKeys);
        var pts = new Points();
        var fillPts = new Points { new Point(pad, h - pad) };
        for (int i = 0; i < lut.Length; ++i)
        {
            double x = pad + pw * (i / (double)(lut.Length - 1));
            double y = (h - pad) - ph * Math.Clamp(lut[i] / yMax, 0.0, 1.0);
            pts.Add(new Point(x, y));
            fillPts.Add(new Point(x, y));
        }
        fillPts.Add(new Point(w - pad, h - pad));

        _curveCanvas.Children.Add(new Polygon
        {
            Points = fillPts,
            Fill = UiEditorTheme.Alpha(0x38, 0x2867EB),
            IsHitTestVisible = false,
        });
        _curveCanvas.Children.Add(new Polyline
        {
            Points = pts,
            Stroke = UiEditorTheme.PrimaryBorder,
            StrokeThickness = 2.2,
            IsHitTestVisible = false,
        });

        // Synchronized timeline normalized-age playhead line.
        VfxEmitterModel? sel = _model.ActiveDocument.FindEmitter(_model.SelectedEmitterId);
        float? normAge = VfxEditorWorkspaceModel.ComputeEmitterNormalizedAge(sel, _model.CurrentTick);
        if (normAge.HasValue)
        {
            double px = pad + pw * Math.Clamp(normAge.Value, 0.0f, 1.0f);
            _curveCanvas.Children.Add(new Line
            {
                StartPoint = new Point(px, pad - 2),
                EndPoint = new Point(px, h - pad + 2),
                Stroke = UiEditorTheme.Alpha(0xB8, 0x38BDF8),
                StrokeThickness = 1.4,
                StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 2 },
                IsHitTestVisible = false,
            });
        }

        int badgeIdx = _draggingSizeKeyIdx >= 0 ? _draggingSizeKeyIdx : _hoveredSizeKeyIdx;
        for (int i = 0; i < _sizeKeys.Count; ++i)
        {
            double hx = pad + pw * Math.Clamp(_sizeKeys[i].Time, 0.0f, 1.0f);
            double hy = (h - pad) - ph * Math.Clamp(_sizeKeys[i].Value / yMax, 0.0f, 1.0f);
            bool dragging = i == _draggingSizeKeyIdx;
            bool selected = i == _selectedSizeKeyIdx;
            bool hovered = i == _hoveredSizeKeyIdx;
            double dia = dragging ? 12 : (selected || hovered ? 10 : 8.5);
            var el = new Ellipse
            {
                Width = dia,
                Height = dia,
                Fill = dragging ? UiEditorTheme.WarningText : (selected ? UiEditorTheme.Cyan : UiEditorTheme.Ink),
                Stroke = dragging ? UiEditorTheme.Warning : UiEditorTheme.Primary,
                StrokeThickness = dragging || selected ? 2.0 : 1.6,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(el, hx - dia * 0.5);
            Canvas.SetTop(el, hy - dia * 0.5);
            _curveCanvas.Children.Add(el);
        }

        if (badgeIdx >= 0 && badgeIdx < _sizeKeys.Count)
        {
            VfxCurveKey bk = _sizeKeys[badgeIdx];
            double bx = pad + pw * Math.Clamp(bk.Time, 0.0f, 1.0f);
            double by = (h - pad) - ph * Math.Clamp(bk.Value / yMax, 0.0f, 1.0f);
            var tip = new Border
            {
                Background = VfxEditorTheme.HudBg,
                BorderBrush = _draggingSizeKeyIdx >= 0 ? UiEditorTheme.WarningBorder : UiEditorTheme.CyanBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1.5),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"t={bk.Time:0.00} · {bk.Value:0.00}×",
                    FontSize = 9.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = _draggingSizeKeyIdx >= 0 ? UiEditorTheme.WarningText : UiEditorTheme.CyanText,
                },
            };
            Canvas.SetLeft(tip, Math.Clamp(bx - 42, 4, Math.Max(4, w - 98)));
            Canvas.SetTop(tip, by > 30 ? by - 26 : by + 10);
            _curveCanvas.Children.Add(tip);
        }
    }

    private void OnGradCanvasPressed(object? sender, PointerPressedEventArgs e)
    {
        double w = _gradCanvas.Bounds.Width;
        if (w < 20 || _stops.Count == 0) return;
        double x = e.GetPosition(_gradCanvas).X;
        double clickPos = Math.Clamp((x - 6.0) / Math.Max(12.0, w - 12.0), 0.0, 1.0);
        bool isRightClick = e.GetCurrentPoint(_gradCanvas).Properties.IsRightButtonPressed;
        int nearest = 0;
        double best = double.MaxValue;
        for (int i = 0; i < _stops.Count; ++i)
        {
            double d = Math.Abs(_stops[i].Position - clickPos);
            if (d < best) { best = d; nearest = i; }
        }
        if (best <= 0.075)
        {
            if (isRightClick)
            {
                if (_stops.Count > 2)
                {
                    _stops.RemoveAt(nearest);
                    _selectedStopIdx = Math.Clamp(nearest - 1, 0, _stops.Count - 1);
                    SyncStopCombo();
                    SyncStopSliders();
                    RenderGradientCanvas();
                    _model.CommitColorStops(_model.SelectedEmitterId, _stops);
                }
                return;
            }
            _selectedStopIdx = nearest;
            _draggingStopIdx = nearest;
            _draggedStopMoved = false;
            e.Pointer.Capture(_gradCanvas);
            SyncStopCombo();
            SyncStopSliders();
            RenderGradientCanvas();
        }
        else if (!isRightClick && _stops.Count < 8)
        {
            // Click empty region on bar to insert a new interpolated color stop.
            float[] lut = VfxEditorWorkspaceModel.BuildColorLutFromStops(_stops);
            int sampleIdx = Math.Clamp((int)Math.Round(clickPos * (VfxEmitterModel.CurveSampleCount - 1)), 0, VfxEmitterModel.CurveSampleCount - 1);
            _stops.Add(new VfxColorStop(
                MathF.Round((float)clickPos, 2),
                lut[sampleIdx * 4 + 0],
                lut[sampleIdx * 4 + 1],
                lut[sampleIdx * 4 + 2],
                lut[sampleIdx * 4 + 3]));
            _selectedStopIdx = _stops.Count - 1;
            _model.CommitColorStops(_model.SelectedEmitterId, _stops);
        }
    }

    private void OnGradCanvasMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingStopIdx < 0 || _draggingStopIdx >= _stops.Count) return;
        double w = _gradCanvas.Bounds.Width;
        if (w < 20) return;
        double x = e.GetPosition(_gradCanvas).X;
        float pos = MathF.Round((float)Math.Clamp((x - 6.0) / Math.Max(12.0, w - 12.0), 0.0, 1.0), 2);
        VfxColorStop cur = _stops[_draggingStopIdx];
        if (MathF.Abs(pos - cur.Position) > 0.004f)
        {
            _stops[_draggingStopIdx] = cur with { Position = pos };
            _draggedStopMoved = true;
            SyncStopSliders();
            RenderGradientCanvas();
        }
    }

    private void OnGradCanvasReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingStopIdx < 0) return;
        bool shouldCommit = _draggedStopMoved;
        _draggingStopIdx = -1;
        _draggedStopMoved = false;
        e.Pointer.Capture(null);
        if (shouldCommit)
        {
            _model.CommitColorStops(_model.SelectedEmitterId, _stops);
        }
    }

    private void AddGradientStop()
    {
        if (_stops.Count >= 8) return;
        float pos = _stops.Count == 0 ? 0.5f : Math.Clamp(_stops[_selectedStopIdx].Position + 0.14f, 0.04f, 0.96f);
        _stops.Add(new VfxColorStop(pos, 1.0f, 0.85f, 0.45f, 0.85f));
        _selectedStopIdx = _stops.Count - 1;
        SyncStopCombo();
        SyncStopSliders();
        RenderGradientCanvas();
    }

    private void RemoveGradientStop()
    {
        if (_stops.Count <= 2) return;
        _stops.RemoveAt(Math.Clamp(_selectedStopIdx, 0, _stops.Count - 1));
        _selectedStopIdx = Math.Clamp(_selectedStopIdx, 0, _stops.Count - 1);
        SyncStopCombo();
        SyncStopSliders();
        RenderGradientCanvas();
    }

    private void SyncStopCombo()
    {
        bool prev = _syncing;
        _syncing = true;
        try
        {
            _stopCombo.ItemsSource = _stops.Select((s, i) => $"Stop {i + 1} @ {s.Position:0.00}").ToArray();
            if (_stops.Count > 0) _stopCombo.SelectedIndex = Math.Clamp(_selectedStopIdx, 0, _stops.Count - 1);
        }
        finally { _syncing = prev; }
    }

    private void SyncStopSliders()
    {
        if (_selectedStopIdx < 0 || _selectedStopIdx >= _stops.Count) return;
        bool prev = _syncing;
        _syncing = true;
        try
        {
            VfxColorStop s = _stops[_selectedStopIdx];
            _stopPosSlider.Value = s.Position;
            _stopRSlider.Value = s.R;
            _stopGSlider.Value = s.G;
            _stopBSlider.Value = s.B;
            _stopASlider.Value = s.A;
            UpdateStopReadouts();
        }
        finally { _syncing = prev; }
    }

    private void UpdateStopReadouts()
    {
        _stopPosVal.Text = $"{_stopPosSlider.Value:0.00}";
        _stopRVal.Text = $"{_stopRSlider.Value:0.00}";
        _stopGVal.Text = $"{_stopGSlider.Value:0.00}";
        _stopBVal.Text = $"{_stopBSlider.Value:0.00}";
        _stopAVal.Text = $"{_stopASlider.Value:0.00}";
        _stopSwatch.Background = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Clamp(_stopASlider.Value * 255.0, 20.0, 255.0),
            (byte)Math.Clamp(_stopRSlider.Value * 255.0, 0.0, 255.0),
            (byte)Math.Clamp(_stopGSlider.Value * 255.0, 0.0, 255.0),
            (byte)Math.Clamp(_stopBSlider.Value * 255.0, 0.0, 255.0)));
    }

    private void RenderGradientCanvas()
    {
        _gradCanvas.Children.Clear();
        double w = _gradCanvas.Bounds.Width;
        double h = _gradCanvas.Bounds.Height;
        if (w < 20 || h < 12) return;
        VfxEmitterModel? sel = _model.ActiveDocument.FindEmitter(_model.SelectedEmitterId);
        if (sel is null) return;

        float[] lut = _stops.Count >= 2 ? VfxEditorWorkspaceModel.BuildColorLutFromStops(_stops) : sel.ColorOverLifeLut;
        if (lut.Length != VfxEmitterModel.CurveSampleCount * 4) return;

        double segW = w / VfxEmitterModel.CurveSampleCount;
        double barH = Math.Max(8.0, h - 12.0);
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            byte r = (byte)(Math.Clamp(lut[i * 4 + 0] * sel.BaseColorRgba[0], 0.0f, 1.0f) * 255.0f);
            byte g = (byte)(Math.Clamp(lut[i * 4 + 1] * sel.BaseColorRgba[1], 0.0f, 1.0f) * 255.0f);
            byte b = (byte)(Math.Clamp(lut[i * 4 + 2] * sel.BaseColorRgba[2], 0.0f, 1.0f) * 255.0f);
            byte a = (byte)Math.Clamp(lut[i * 4 + 3] * 255.0f, 24.0f, 255.0f);
            var rect = new Rectangle { Width = segW + 0.8, Height = barH, Fill = new SolidColorBrush(Color.FromArgb(a, r, g, b)) };
            Canvas.SetLeft(rect, i * segW);
            Canvas.SetTop(rect, 0);
            _gradCanvas.Children.Add(rect);
        }

        // Spec 0324 R4: Overlaid Alpha (0..1) curve polyline across gradient bar.
        var alphaPts = new Points();
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            double ax = (i / (double)(VfxEmitterModel.CurveSampleCount - 1)) * w;
            double ay = (barH - 2.0) - Math.Clamp(lut[i * 4 + 3], 0.0f, 1.0f) * Math.Max(4.0, barH - 4.0);
            alphaPts.Add(new Point(ax, ay));
        }
        _gradCanvas.Children.Add(new Polyline
        {
            Points = alphaPts,
            Stroke = UiEditorTheme.Alpha(0xCC, 0xFFFFFF),
            StrokeThickness = 1.4,
            IsHitTestVisible = false,
        });

        // Synchronized normalized-age playhead line.
        float? normAge = VfxEditorWorkspaceModel.ComputeEmitterNormalizedAge(sel, _model.CurrentTick);
        if (normAge.HasValue)
        {
            double px = Math.Clamp(normAge.Value, 0.0f, 1.0f) * w;
            _gradCanvas.Children.Add(new Line
            {
                StartPoint = new Point(px, 0),
                EndPoint = new Point(px, h),
                Stroke = UiEditorTheme.Alpha(0xC0, 0x38BDF8),
                StrokeThickness = 1.4,
                StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 2, 2 },
                IsHitTestVisible = false,
            });
        }

        for (int i = 0; i < _stops.Count; ++i)
        {
            double mx = 6.0 + Math.Clamp(_stops[i].Position, 0.0f, 1.0f) * Math.Max(8.0, w - 12.0);
            bool active = i == _selectedStopIdx;
            var marker = new Ellipse
            {
                Width = active ? 10 : 8,
                Height = active ? 10 : 8,
                Fill = new SolidColorBrush(Color.FromRgb((byte)(_stops[i].R * 255), (byte)(_stops[i].G * 255), (byte)(_stops[i].B * 255))),
                Stroke = active ? UiEditorTheme.Cyan : UiEditorTheme.Ink,
                StrokeThickness = active ? 2.0 : 1.4,
            };
            Canvas.SetLeft(marker, mx - marker.Width * 0.5);
            Canvas.SetTop(marker, h - marker.Height - 1.0);
            _gradCanvas.Children.Add(marker);
        }

        if (_draggingStopIdx >= 0 && _draggingStopIdx < _stops.Count)
        {
            VfxColorStop ds = _stops[_draggingStopIdx];
            double mx = 6.0 + Math.Clamp(ds.Position, 0.0f, 1.0f) * Math.Max(8.0, w - 12.0);
            var tip = new Border
            {
                Background = VfxEditorTheme.HudBg,
                BorderBrush = UiEditorTheme.CyanBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"t={ds.Position:0.00} · A={ds.A:0.00}",
                    FontSize = 9.0,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = UiEditorTheme.CyanText,
                },
            };
            Canvas.SetLeft(tip, Math.Clamp(mx - 44, 2, Math.Max(2, w - 92)));
            Canvas.SetTop(tip, 2);
            _gradCanvas.Children.Add(tip);
        }
    }

    private static StackPanel BuildSliderRow(string title, Slider slider, TextBlock output)
    {
        output.FontFamily = UiEditorTheme.MonoFont;
        output.FontSize = 10.5;
        output.Foreground = UiEditorTheme.AccentLight;
        var valPill = new Border
        {
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            Child = output,
        };
        var top = new DockPanel();
        DockPanel.SetDock(valPill, Dock.Right);
        top.Children.Add(valPill);
        top.Children.Add(new TextBlock { Text = title, FontSize = 11, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center });
        return new StackPanel { Spacing = 2, Children = { top, slider } };
    }

    private static Button MakeHeroButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 25,
            MinHeight = 25,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(6),
            Background = UiEditorTheme.TitleBarBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            Foreground = UiEditorTheme.Subtle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
