using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Avalonia VFX Co-Editing Studio (Spec 0291 R5 / ADR 0327 D5).
// Implements the Atlantis_VFX_Coediting_Demo.html workflow directly over VfxEditorWorkspaceModel + VfxCpuSimulator.
public sealed class VfxEditorWindow : Window
{
    private readonly VfxEditorWorkspaceModel _model;
    private readonly DispatcherTimer _playTimer;
    private bool _syncingUi;
    private Point? _orbitDragStart;
    private float _orbitYawStart;

    private readonly ComboBox _templateCombo = new();
    private readonly TextBlock _revPill = new();
    private readonly Button _undoBtn = new() { Content = "Undo" };
    private readonly Button _redoBtn = new() { Content = "Redo" };
    private readonly Button _compileBtn = new() { Content = "Compile .avfx" };
    private readonly Button _hotReloadBtn = new() { Content = "Hot-Reload .avfx" };
    private readonly CheckBox _autoHotReloadCheck = new() { Content = "Auto Hot-Reload", VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _vulkanPreviewBtn = new() { Content = "Live Vulkan Preview" };
    private readonly Button _resetBtn = new() { Content = "Reset" };

    private readonly Button _modeABtn = new() { Content = "Draft A" };
    private readonly Button _modeABBtn = new() { Content = "Side-by-Side A/B" };
    private readonly Button _modeBBtn = new() { Content = "Proposal B" };
    private readonly Button _recenterBtn = new() { Content = "Reset View" };

    private readonly Border _stageAHost = new();
    private readonly Border _stageBHost = new();
    private readonly Canvas _canvasA = new();
    private readonly Canvas _canvasB = new();
    private readonly TextBlock _countALabel = new();
    private readonly TextBlock _countBLabel = new();

    private readonly TextBlock _peakStat = new();
    private readonly TextBlock _smokeCostStat = new();
    private readonly TextBlock _deltaStat = new();
    private readonly TextBlock _budgetBadge = new();
    private readonly TextBlock _seedStat = new();

    private readonly Button _playBtn = new() { Content = "▶" };
    private readonly Button _prevBtn = new() { Content = "⏮" };
    private readonly Button _nextBtn = new() { Content = "⏭" };
    private readonly TextBlock _timeLabel = new();
    private readonly ComboBox _speedCombo = new();
    private readonly Slider _timelineSlider = new() { Minimum = 0, Maximum = VfxEditorWorkspaceModel.MaxTimelineTick };
    private readonly StackPanel _trackBars = new() { Spacing = 6 };

    private readonly StackPanel _emitterTabs = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBlock _renderModeLabel = new();
    private readonly TextBlock _scopeLabel = new();
    private readonly Button _lockToggleBtn = new() { Content = "Toggle Lock" };
    private readonly Slider _countSlider = new() { Minimum = 1, Maximum = 96 };
    private readonly TextBlock _countValue = new();
    private readonly Slider _lifeSlider = new() { Minimum = 1, Maximum = 72 };
    private readonly TextBlock _lifeValue = new();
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
    private readonly TextBlock _customMeshLabel = new();
    private readonly ComboBox _customMeshCombo = new();
    private readonly List<string?> _customMeshOptionGuids = [];
    private readonly Canvas _sizeCurveCanvas = new() { Height = 96, ClipToBounds = true };
    private readonly Button _resetCurveBtn = new() { Content = "Reset Curve" };
    private readonly Canvas _gradientCanvas = new() { Height = 30, ClipToBounds = true };
    private readonly ComboBox _gradientPresetCombo = new();
    private readonly Slider _gradientFadeEndSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _gradientFadeEndValue = new();
    private readonly Button _applyGradientBtn = new() { Content = "Apply Preset" };
    private readonly ComboBox _stopSelectorCombo = new();
    private readonly Button _addStopBtn = new() { Content = "+ Stop" };
    private readonly Button _removeStopBtn = new() { Content = "− Stop" };
    private readonly Button _applyStopsBtn = new() { Content = "Apply Stops" };
    private readonly Slider _stopPosSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopPosValue = new();
    private readonly Slider _stopRSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopRValue = new();
    private readonly Slider _stopGSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopGValue = new();
    private readonly Slider _stopBSlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopBValue = new();
    private readonly Slider _stopASlider = new() { Minimum = 0.0, Maximum = 1.0 };
    private readonly TextBlock _stopAValue = new();
    private readonly TextBlock _moduleStackSummary = new();

    private readonly float[] _curveControlPoints = [0.6f, 1.0f, 1.0f, 0.8f, 0.25f];
    private int _draggingCurveHandle = -1;
    private List<VfxColorStop> _gradientStops = [];
    private int _selectedStopIndex;

    private readonly TextBlock _proposalBadge = new();
    private readonly TextBlock _diffText = new();
    private readonly TextBlock _verdictText = new();
    private readonly Button _acceptBtn = new();
    private readonly Button _rejectBtn = new() { Content = "Reject" };
    private readonly Button _selectiveUndoBtn = new() { Content = "Selective Undo AI" };
    private readonly Button _jsonTrialBtn = new() { Content = "Inspect / Trial JSON…" };
    private readonly TextBlock _statusBar = new();

    private double _playAccumulator;

    public VfxEditorWindow(VfxEditorWorkspaceModel model)
    {
        _model = model;
        Title = "Atlantis · VFX Co-Editing Studio (V1 Release — Spec 0291-0296)";
        Width = 1360;
        Height = 840;
        MinWidth = 980;
        MinHeight = 640;
        Background = BrushFromHex("#0e1116");
        Foreground = BrushFromHex("#e7edf5");

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playTimer.Tick += OnPlayTick;

        Content = BuildLayout();
        WireEvents();

        _model.StateChanged += OnModelStateChanged;
        Closed += (_, _) =>
        {
            _playTimer.Stop();
            _model.StateChanged -= OnModelStateChanged;
        };

        SyncAll();
    }

    private Control BuildLayout()
    {
        var root = new DockPanel { Margin = new Thickness(14) };

        // Top toolbar.
        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        topBar.Children.Add(new TextBlock
        {
            Text = "ATLANTIS VFX STUDIO",
            FontWeight = FontWeight.Bold,
            FontSize = 15,
            Foreground = BrushFromHex("#80e6d2"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        _templateCombo.ItemsSource = new[]
        {
            "impact_metal", "firework_burst", "arcane_vortex", "debris_shatter",
            "gpu_ember_storm", "custom_mesh_barrage",
            "ribbon_trail", "muzzle_flash", "smoke_column", "fire_loop", "blank",
        };
        _templateCombo.SelectedIndex = 0;
        _templateCombo.Width = 170;
        topBar.Children.Add(_templateCombo);
        _revPill.VerticalAlignment = VerticalAlignment.Center;
        _revPill.Foreground = BrushFromHex("#80e6d2");
        _revPill.FontFamily = new FontFamily("Consolas, monospace");
        topBar.Children.Add(MakePill(_revPill));
        topBar.Children.Add(_undoBtn);
        topBar.Children.Add(_redoBtn);
        topBar.Children.Add(_compileBtn);
        topBar.Children.Add(_hotReloadBtn);
        topBar.Children.Add(_autoHotReloadCheck);
        topBar.Children.Add(_vulkanPreviewBtn);
        topBar.Children.Add(_resetBtn);
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        // Footer status bar.
        _statusBar.FontSize = 12;
        _statusBar.Foreground = BrushFromHex("#a1acbc");
        _statusBar.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(_statusBar, Dock.Bottom);
        root.Children.Add(_statusBar);

        // Main two-column workspace: left (viewport + timeline), right (inspector + AI proposal).
        var desk = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,360"),
            ColumnSpacing = 14,
        };

        // Left column.
        var leftCol = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 12,
        };
        leftCol.Children.Add(BuildViewportCard());
        var timelineCard = BuildTimelineCard();
        Grid.SetRow(timelineCard, 1);
        leftCol.Children.Add(timelineCard);
        desk.Children.Add(leftCol);

        // Right column (scrollable so F3 lighting/fog sliders and proposal card always fit cleanly).
        var rightCol = new StackPanel { Spacing = 12 };
        rightCol.Children.Add(BuildInspectorCard());
        rightCol.Children.Add(BuildProposalCard());
        var rightScroll = new ScrollViewer { Content = rightCol };
        Grid.SetColumn(rightScroll, 1);
        desk.Children.Add(rightScroll);

        root.Children.Add(desk);
        return root;
    }

    private Control BuildViewportCard()
    {
        var box = MakeCard();
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        var vbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(12, 8),
        };
        vbar.Children.Add(_modeABtn);
        vbar.Children.Add(_modeABBtn);
        vbar.Children.Add(_modeBBtn);
        vbar.Children.Add(new TextBlock
        {
            Text = "  Drag horizontally to orbit",
            Foreground = BrushFromHex("#838e9f"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        vbar.Children.Add(_recenterBtn);
        grid.Children.Add(vbar);

        var split = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Background = BrushFromHex("#10161f"),
            ClipToBounds = true,
        };
        _stageAHost.Child = BuildScenePane(_canvasA, "A  Current Draft", "#bdcbde", _countALabel);
        _stageBHost.Child = BuildScenePane(_canvasB, "B  AI Proposal", "#80e6d2", _countBLabel);
        _stageBHost.BorderBrush = BrushFromHex("#4e5e6f");
        _stageBHost.BorderThickness = new Thickness(1, 0, 0, 0);
        split.Children.Add(_stageAHost);
        Grid.SetColumn(_stageBHost, 1);
        split.Children.Add(_stageBHost);
        split.PointerPressed += OnViewportPointerPressed;
        split.PointerMoved += OnViewportPointerMoved;
        split.PointerReleased += OnViewportPointerReleased;
        Grid.SetRow(split, 1);
        grid.Children.Add(split);

        var statsBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            Margin = new Thickness(14, 10),
        };
        statsBar.Children.Add(_peakStat);
        statsBar.Children.Add(_smokeCostStat);
        _deltaStat.Foreground = BrushFromHex("#80e6d2");
        _deltaStat.FontWeight = FontWeight.SemiBold;
        statsBar.Children.Add(_deltaStat);
        _budgetBadge.FontFamily = new FontFamily("Consolas, monospace");
        _budgetBadge.FontSize = 12;
        _budgetBadge.FontWeight = FontWeight.SemiBold;
        statsBar.Children.Add(_budgetBadge);
        _seedStat.Foreground = BrushFromHex("#838e9f");
        statsBar.Children.Add(_seedStat);
        Grid.SetRow(statsBar, 2);
        grid.Children.Add(statsBar);

        box.Child = grid;
        return box;
    }

    private static Grid BuildScenePane(Canvas canvas, string badge, string badgeHex, TextBlock countLabel)
    {
        var pane = new Grid { ClipToBounds = true };
        canvas.Background = Brushes.Transparent;
        pane.Children.Add(canvas);

        var topBadge = new Border
        {
            Background = BrushFromHex("#c910141a"),
            BorderBrush = BrushFromHex("#33ffffff"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4),
            Margin = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = badge, Foreground = BrushFromHex(badgeHex), FontSize = 12, FontWeight = FontWeight.SemiBold },
        };
        pane.Children.Add(topBadge);

        countLabel.Margin = new Thickness(12, 0, 0, 10);
        countLabel.VerticalAlignment = VerticalAlignment.Bottom;
        countLabel.HorizontalAlignment = HorizontalAlignment.Left;
        countLabel.FontFamily = new FontFamily("Consolas, monospace");
        countLabel.FontSize = 12;
        countLabel.Foreground = BrushFromHex("#c2d0df");
        countLabel.IsHitTestVisible = false;
        pane.Children.Add(countLabel);

        return pane;
    }

    private Control BuildTimelineCard()
    {
        var box = MakeCard();
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(12, 10) };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(_playBtn);
        head.Children.Add(_prevBtn);
        head.Children.Add(_nextBtn);
        _timeLabel.VerticalAlignment = VerticalAlignment.Center;
        _timeLabel.Foreground = BrushFromHex("#80e6d2");
        _timeLabel.FontFamily = new FontFamily("Consolas, monospace");
        head.Children.Add(_timeLabel);
        head.Children.Add(new TextBlock
        {
            Text = "  60 Hz Fixed-Step",
            Foreground = BrushFromHex("#838e9f"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _speedCombo.ItemsSource = new[] { "0.25x", "0.5x", "1.0x" };
        _speedCombo.SelectedIndex = 1;
        _speedCombo.Width = 82;
        head.Children.Add(_speedCombo);
        stack.Children.Add(head);

        stack.Children.Add(_timelineSlider);
        stack.Children.Add(_trackBars);
        box.Child = stack;
        return box;
    }

    private Control BuildInspectorCard()
    {
        var box = MakeCard();
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(14) };
        stack.Children.Add(new TextBlock { Text = "Emitter Properties & Module Stack", FontSize = 14, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(_emitterTabs);

        var metaRow = new DockPanel();
        _renderModeLabel.FontSize = 12;
        _renderModeLabel.Foreground = BrushFromHex("#a1acbc");
        _scopeLabel.FontSize = 12;
        _scopeLabel.FontWeight = FontWeight.SemiBold;
        DockPanel.SetDock(_scopeLabel, Dock.Right);
        metaRow.Children.Add(_scopeLabel);
        metaRow.Children.Add(_renderModeLabel);
        stack.Children.Add(metaRow);
        stack.Children.Add(_lockToggleBtn);

        stack.Children.Add(BuildLabeledSlider("Burst Count", _countSlider, _countValue));
        stack.Children.Add(BuildLabeledSlider("Lifetime (60 Hz ticks)", _lifeSlider, _lifeValue));
        stack.Children.Add(BuildLabeledSlider("HDR Intensity", _intensitySlider, _intensityValue));
        stack.Children.Add(BuildLabeledSlider("Scene Lighting Influence", _lightingSlider, _lightingValue));
        stack.Children.Add(BuildLabeledSlider("Height Fog Influence", _fogSlider, _fogValue));
        stack.Children.Add(BuildLabeledSlider("Curl Turbulence (m/s²)", _turbulenceSlider, _turbulenceValue));
        stack.Children.Add(BuildLabeledSlider("Vortex Swirl (m/s²)", _vortexSlider, _vortexValue));
        stack.Children.Add(BuildLabeledSlider("Collision Bounce", _bounceSlider, _bounceValue));
        stack.Children.Add(BuildLabeledSlider("Depth Collision Slab (m)", _depthThicknessSlider, _depthThicknessValue));

        _customMeshLabel.FontSize = 11;
        _customMeshLabel.FontFamily = new FontFamily("Consolas, monospace");
        _customMeshLabel.Foreground = BrushFromHex("#9cc9ff");
        stack.Children.Add(_customMeshLabel);

        // Spec 0296 R4: Catalog StaticMesh Picker for 3D Mesh emitters.
        stack.Children.Add(new TextBlock { Text = "Catalog StaticMesh Picker", FontSize = 12, FontWeight = FontWeight.SemiBold });
        _customMeshCombo.HorizontalAlignment = HorizontalAlignment.Stretch;
        stack.Children.Add(_customMeshCombo);

        // Spec 0295 R5: Interactive 2D Size-Over-Life Curve Editor (5 draggable handles -> 16-sample LUT).
        var curveHeader = new DockPanel();
        DockPanel.SetDock(_resetCurveBtn, Dock.Right);
        curveHeader.Children.Add(_resetCurveBtn);
        curveHeader.Children.Add(new TextBlock
        {
            Text = "Size-Over-Life Curve (drag handles)",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(curveHeader);
        stack.Children.Add(new Border
        {
            Background = BrushFromHex("#0f151d"),
            BorderBrush = BrushFromHex("#2c3a47"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = _sizeCurveCanvas,
        });

        // Spec 0295 R5 / Spec 0296 R4: Multi-Stop RGBA Color & Alpha Gradient Editor.
        stack.Children.Add(new TextBlock
        {
            Text = "Multi-Stop RGBA Gradient Over Life",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
        });
        stack.Children.Add(new Border
        {
            Background = BrushFromHex("#0f151d"),
            BorderBrush = BrushFromHex("#2c3a47"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            Child = _gradientCanvas,
        });
        _gradientPresetCombo.ItemsSource = new[]
        {
            "Fire Ember (White→Orange→Ash)",
            "Arcane Plasma (Cyan→Violet→Fade)",
            "Soft Smoke (FadeIn→FadeOut)",
            "White Solid→Fade",
        };
        _gradientPresetCombo.SelectedIndex = 0;
        var gradRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        gradRow.Children.Add(_gradientPresetCombo);
        gradRow.Children.Add(_applyGradientBtn);
        stack.Children.Add(gradRow);
        stack.Children.Add(BuildLabeledSlider("Preset End Alpha", _gradientFadeEndSlider, _gradientFadeEndValue));

        var stopBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _stopSelectorCombo.Width = 110;
        stopBar.Children.Add(_stopSelectorCombo);
        stopBar.Children.Add(_addStopBtn);
        stopBar.Children.Add(_removeStopBtn);
        stopBar.Children.Add(_applyStopsBtn);
        stack.Children.Add(stopBar);
        stack.Children.Add(BuildLabeledSlider("Stop Position", _stopPosSlider, _stopPosValue));
        stack.Children.Add(BuildLabeledSlider("Stop Red", _stopRSlider, _stopRValue));
        stack.Children.Add(BuildLabeledSlider("Stop Green", _stopGSlider, _stopGValue));
        stack.Children.Add(BuildLabeledSlider("Stop Blue", _stopBSlider, _stopBValue));
        stack.Children.Add(BuildLabeledSlider("Stop Alpha", _stopASlider, _stopAValue));

        _moduleStackSummary.FontSize = 11;
        _moduleStackSummary.Foreground = BrushFromHex("#a1acbc");
        _moduleStackSummary.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(new Border
        {
            Background = BrushFromHex("#10141a"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = _moduleStackSummary,
        });

        box.Child = stack;
        return box;
    }

    private Control BuildProposalCard()
    {
        var box = MakeCard();
        box.BorderBrush = BrushFromHex("#324648");
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(14) };

        var header = new DockPanel();
        _proposalBadge.FontSize = 11;
        _proposalBadge.Foreground = BrushFromHex("#80e6d2");
        DockPanel.SetDock(_proposalBadge, Dock.Right);
        header.Children.Add(_proposalBadge);
        header.Children.Add(new TextBlock { Text = "AI Modification Proposal", FontSize = 14, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(header);

        stack.Children.Add(new TextBlock
        {
            Text = "Mobile budget optimization: reduce smoke count & lifetime while keeping flash and sparks locked.",
            FontSize = 12,
            Foreground = BrushFromHex("#d5dde5"),
            TextWrapping = TextWrapping.Wrap,
        });

        _diffText.FontFamily = new FontFamily("Consolas, monospace");
        _diffText.FontSize = 12;
        _diffText.Foreground = BrushFromHex("#80e6d2");
        stack.Children.Add(new Border
        {
            Background = BrushFromHex("#10171d"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = _diffText,
        });

        _verdictText.FontSize = 12;
        _verdictText.Foreground = BrushFromHex("#a8c9c4");
        _verdictText.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(_verdictText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_acceptBtn);
        actions.Children.Add(_rejectBtn);
        stack.Children.Add(actions);

        var secondary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        secondary.Children.Add(_selectiveUndoBtn);
        secondary.Children.Add(_jsonTrialBtn);
        stack.Children.Add(secondary);

        box.Child = stack;
        return box;
    }

    private static StackPanel BuildLabeledSlider(string title, Slider slider, TextBlock output)
    {
        var container = new StackPanel { Spacing = 2 };
        var row = new DockPanel();
        output.FontFamily = new FontFamily("Consolas, monospace");
        output.FontSize = 12;
        DockPanel.SetDock(output, Dock.Right);
        row.Children.Add(output);
        row.Children.Add(new TextBlock { Text = title, FontSize = 12 });
        container.Children.Add(row);
        container.Children.Add(slider);
        return container;
    }

    private void WireEvents()
    {
        _templateCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            if (_templateCombo.SelectedItem is string tpl) _model.LoadTemplate(tpl, stageDefaultMobileProposal: tpl == "impact_metal");
        };
        _undoBtn.Click += (_, _) => _model.Undo();
        _redoBtn.Click += (_, _) => _model.Redo();
        _compileBtn.Click += (_, _) => _model.CompileActiveToAvfx();
        _hotReloadBtn.Click += (_, _) => _model.ExportHotReloadAvfx();
        _autoHotReloadCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _model.AutoHotReloadEnabled = _autoHotReloadCheck.IsChecked == true;
            if (_model.AutoHotReloadEnabled) _model.ExportHotReloadAvfx();
        };
        _vulkanPreviewBtn.Click += (_, _) => _model.LaunchLiveVulkanPreview();
        _resetBtn.Click += (_, _) => _model.LoadTemplate("impact_metal", stageDefaultMobileProposal: true);

        _modeABtn.Click += (_, _) => _model.SetPreviewMode(VfxPreviewMode.DraftA);
        _modeABBtn.Click += (_, _) => _model.SetPreviewMode(VfxPreviewMode.SideBySideAB);
        _modeBBtn.Click += (_, _) => _model.SetPreviewMode(VfxPreviewMode.ProposalB);
        _recenterBtn.Click += (_, _) => _model.ResetCamera();

        _playBtn.Click += (_, _) => TogglePlayback();
        _prevBtn.Click += (_, _) => { StopPlayback(); _model.SeekTick(_model.CurrentTick - 1); };
        _nextBtn.Click += (_, _) => { StopPlayback(); _model.SeekTick(_model.CurrentTick + 1); };
        _timelineSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            StopPlayback();
            _model.SeekTick((int)Math.Round(_timelineSlider.Value));
        };
        _speedCombo.SelectionChanged += (_, _) =>
        {
            _model.PlaybackSpeed = _speedCombo.SelectedIndex switch { 0 => 0.25f, 2 => 1.0f, _ => 0.5f };
        };

        _lockToggleBtn.Click += (_, _) => _model.ToggleEmitterLock(_model.SelectedEmitterId);
        _countSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "count", Math.Round(_countSlider.Value));
        };
        _lifeSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "lifeTicks", Math.Round(_lifeSlider.Value));
        };
        _intensitySlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "hdrIntensity", Math.Round(_intensitySlider.Value, 2));
        };
        _lightingSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "lightingInfluence", Math.Round(_lightingSlider.Value, 2));
        };
        _fogSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "fogInfluence", Math.Round(_fogSlider.Value, 2));
        };
        _turbulenceSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "turbulenceStrength", Math.Round(_turbulenceSlider.Value, 2));
        };
        _vortexSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "vortexStrength", Math.Round(_vortexSlider.Value, 2));
        };
        _bounceSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "collisionBounce", Math.Round(_bounceSlider.Value, 2));
        };
        _depthThicknessSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _model.CommitHumanFieldEdit(_model.SelectedEmitterId, "depthCollisionThickness", Math.Round(_depthThicknessSlider.Value, 2));
        };
        _resetCurveBtn.Click += (_, _) =>
        {
            _model.CommitSizeCurve(_model.SelectedEmitterId, VfxEmitterModel.MakeConstantCurve(1.0f));
        };
        _sizeCurveCanvas.PointerPressed += OnCurvePointerPressed;
        _sizeCurveCanvas.PointerMoved += OnCurvePointerMoved;
        _sizeCurveCanvas.PointerReleased += OnCurvePointerReleased;
        _sizeCurveCanvas.SizeChanged += (_, _) => RenderSizeCurveCanvas();
        _gradientCanvas.SizeChanged += (_, _) => RenderGradientCanvas();
        _gradientFadeEndSlider.PropertyChanged += (_, e) =>
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            _gradientFadeEndValue.Text = $"{_gradientFadeEndSlider.Value:0.00}";
        };
        _applyGradientBtn.Click += (_, _) => ApplySelectedColorGradient();
        _customMeshCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            int idx = _customMeshCombo.SelectedIndex;
            if (idx >= 0 && idx < _customMeshOptionGuids.Count)
            {
                _model.CommitCustomMeshGuid(_model.SelectedEmitterId, _customMeshOptionGuids[idx]);
            }
        };
        _stopSelectorCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            if (_stopSelectorCombo.SelectedIndex >= 0 && _stopSelectorCombo.SelectedIndex < _gradientStops.Count)
            {
                _selectedStopIndex = _stopSelectorCombo.SelectedIndex;
                SyncSelectedStopSliders();
                RenderGradientCanvas();
            }
        };
        _addStopBtn.Click += (_, _) =>
        {
            if (_gradientStops.Count >= 8) return;
            float newPos = _gradientStops.Count == 0 ? 0.5f : Math.Clamp(_gradientStops[_selectedStopIndex].Position + 0.15f, 0.05f, 0.95f);
            _gradientStops.Add(new VfxColorStop(newPos, 1.0f, 0.85f, 0.45f, 0.85f));
            _selectedStopIndex = _gradientStops.Count - 1;
            SyncStopSelectorItems();
            SyncSelectedStopSliders();
            RenderGradientCanvas();
        };
        _removeStopBtn.Click += (_, _) =>
        {
            if (_gradientStops.Count <= 2) return;
            _gradientStops.RemoveAt(Math.Clamp(_selectedStopIndex, 0, _gradientStops.Count - 1));
            _selectedStopIndex = Math.Clamp(_selectedStopIndex, 0, _gradientStops.Count - 1);
            SyncStopSelectorItems();
            SyncSelectedStopSliders();
            RenderGradientCanvas();
        };
        _applyStopsBtn.Click += (_, _) =>
        {
            float[] lut = VfxEditorWorkspaceModel.BuildColorLutFromStops(_gradientStops);
            _model.CommitColorGradient(_model.SelectedEmitterId, lut);
        };
        void OnStopSliderChanged(AvaloniaPropertyChangedEventArgs e)
        {
            if (_syncingUi || e.Property != Slider.ValueProperty) return;
            if (_selectedStopIndex < 0 || _selectedStopIndex >= _gradientStops.Count) return;
            _gradientStops[_selectedStopIndex] = new VfxColorStop(
                (float)_stopPosSlider.Value,
                (float)_stopRSlider.Value,
                (float)_stopGSlider.Value,
                (float)_stopBSlider.Value,
                (float)_stopASlider.Value);
            UpdateStopValueLabels();
            RenderGradientCanvas();
        }
        _stopPosSlider.PropertyChanged += (_, e) => OnStopSliderChanged(e);
        _stopRSlider.PropertyChanged += (_, e) => OnStopSliderChanged(e);
        _stopGSlider.PropertyChanged += (_, e) => OnStopSliderChanged(e);
        _stopBSlider.PropertyChanged += (_, e) => OnStopSliderChanged(e);
        _stopASlider.PropertyChanged += (_, e) => OnStopSliderChanged(e);

        _acceptBtn.Click += (_, _) => _model.AcceptStagedProposal();
        _rejectBtn.Click += (_, _) => _model.RejectStagedProposal();
        _selectiveUndoBtn.Click += (_, _) => _model.SelectiveUndoLastAiTransaction();
        _jsonTrialBtn.Click += (_, _) => OpenJsonTrialDialog();

        _canvasA.SizeChanged += (_, _) => RenderViewports();
        _canvasB.SizeChanged += (_, _) => RenderViewports();
    }

    private void OnModelStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) SyncAll();
        else Dispatcher.UIThread.Post(SyncAll);
    }

    private void TogglePlayback()
    {
        _model.IsPlaying = !_model.IsPlaying;
        _playBtn.Content = _model.IsPlaying ? "⏸" : "▶";
        if (_model.IsPlaying) _playTimer.Start();
        else _playTimer.Stop();
    }

    private void StopPlayback()
    {
        _model.IsPlaying = false;
        _playBtn.Content = "▶";
        _playTimer.Stop();
    }

    private void OnPlayTick(object? sender, EventArgs e)
    {
        _playAccumulator += _model.PlaybackSpeed;
        if (_playAccumulator >= 1.0)
        {
            int step = (int)_playAccumulator;
            _playAccumulator -= step;
            _model.SeekTick((_model.CurrentTick + step) % (VfxEditorWorkspaceModel.MaxTimelineTick + 1));
        }
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _orbitDragStart = e.GetPosition(this);
        _orbitYawStart = _model.OrbitYaw;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_orbitDragStart is null) return;
        Point cur = e.GetPosition(this);
        _model.OrbitYaw = _orbitYawStart + (float)(cur.X - _orbitDragStart.Value.X) * 0.01f;
        RenderViewports();
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _orbitDragStart = null;
    }

    private void SyncAll()
    {
        _syncingUi = true;
        try
        {
            VfxEffectDocument doc = _model.ActiveDocument;
            VfxProposalRecord? staged = _model.StagedProposal;
            _revPill.Text = $"rev {_model.CurrentRevision}";
            _autoHotReloadCheck.IsChecked = _model.AutoHotReloadEnabled;

            bool hasB = staged is not null;
            _modeABBtn.IsEnabled = hasB;
            _modeBBtn.IsEnabled = hasB;
            _stageAHost.IsVisible = _model.PreviewMode != VfxPreviewMode.ProposalB;
            _stageBHost.IsVisible = hasB && _model.PreviewMode != VfxPreviewMode.DraftA;
            if (_stageAHost.Parent is Grid split)
            {
                split.ColumnDefinitions = (_stageAHost.IsVisible && _stageBHost.IsVisible)
                    ? new ColumnDefinitions("*,*")
                    : _stageAHost.IsVisible
                        ? new ColumnDefinitions("*,0")
                        : new ColumnDefinitions("0,*");
            }

            // Emitter selector tabs.
            _emitterTabs.Children.Clear();
            foreach (VfxEmitterModel em in doc.Emitters)
            {
                var btn = new Button
                {
                    Content = em.Id,
                    Background = em.Id == _model.SelectedEmitterId ? BrushFromHex("#26333e") : BrushFromHex("#151921"),
                    BorderBrush = em.Id == _model.SelectedEmitterId ? BrushFromHex("#587889") : BrushFromHex("#30353e"),
                };
                string captured = em.Id;
                btn.Click += (_, _) => _model.SelectEmitter(captured);
                _emitterTabs.Children.Add(btn);
            }

            VfxEmitterModel? sel = doc.FindEmitter(_model.SelectedEmitterId) ?? doc.Emitters.FirstOrDefault();
            if (sel is not null)
            {
                _renderModeLabel.Text = $"{sel.BlendMode} · {sel.RenderMode}" +
                                        (sel.SimulationTier == VfxSimulationTierKind.GpuCompute ? " · GPU Compute" : "") +
                                        (sel.DepthCollisionMode != VfxDepthCollisionKind.Off ? $" · DepthCol:{sel.DepthCollisionMode}" : "") +
                                        (sel.RenderMode == VfxRenderKind.Mesh ? $" ({sel.MeshShape})" : "") +
                                        (sel.CollisionMode != VfxCollisionKind.None ? $" · {sel.CollisionMode}" : "") +
                                        (sel.SoftFadeMeters > 1e-4f ? $" · Soft {sel.SoftFadeMeters:0.00}m" : "") +
                                        (sel.FlipbookBlend ? " · FlipBlend" : "") +
                                        (sel.TriggeredOnly ? " · TriggeredOnly" : "");
                _scopeLabel.Text = sel.AiLocked ? "AI Locked" : "AI Editable";
                _scopeLabel.Foreground = sel.AiLocked ? BrushFromHex("#a1acbc") : BrushFromHex("#80e6d2");
                _countSlider.Maximum = Math.Max(96, sel.Capacity);
                _countSlider.Value = sel.BurstCount;
                _countValue.Text = sel.BurstCount.ToString();
                _lifeSlider.Value = Math.Clamp(sel.LifeTicksMax, 1u, 72u);
                _lifeValue.Text = $"{sel.LifeTicksMax} F / {sel.LifeTicksMax / 60.0:0.00} s";
                _intensitySlider.Value = Math.Clamp(sel.HdrIntensity, 0.2f, 8.0f);
                _intensityValue.Text = $"{sel.HdrIntensity:0.00}";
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
                _customMeshLabel.Text = string.IsNullOrWhiteSpace(sel.CustomMeshAssetGuid)
                    ? $"Tier: {sel.SimulationTier} · DepthCol: {sel.DepthCollisionMode}"
                    : $"Custom StaticMesh GUID: {sel.CustomMeshAssetGuid}";
                SyncCustomMeshPickerFromEmitter(sel);
                SyncCurveHandlesFromEmitter(sel);
                _gradientStops = VfxEditorWorkspaceModel.ExtractStopsFromColorLut(sel.ColorOverLifeLut);
                _selectedStopIndex = Math.Clamp(_selectedStopIndex, 0, Math.Max(0, _gradientStops.Count - 1));
                SyncStopSelectorItems();
                SyncSelectedStopSliders();
                _gradientFadeEndSlider.Value = Math.Clamp(sel.ColorOverLifeLut[^1], 0.0f, 1.0f);
                _gradientFadeEndValue.Text = $"{_gradientFadeEndSlider.Value:0.00}";
                string subSummary = sel.SubEmitters.Count == 0
                    ? "none"
                    : string.Join(", ", sel.SubEmitters.Select(r => $"{r.Trigger}→{r.TargetEmitterId ?? r.TargetEmitterIndex?.ToString()}×{r.SpawnCount}"));
                _moduleStackSummary.Text =
                    $"Spawn: burst={sel.BurstCount}, rate={sel.RatePerSecond:0.#}/s, cap={sel.Capacity}, tier={sel.SimulationTier}\n" +
                    $"Initialize: shape={sel.EmitShape}, speed=[{sel.SpeedMin:0.#},{sel.SpeedMax:0.#}] m/s, life={sel.LifeTicksMin}..{sel.LifeTicksMax} F\n" +
                    $"Update: gravY={sel.Gravity[1]:0.#}, turb={sel.TurbulenceStrength:0.#}, vortex={sel.VortexStrength:0.#}, col={sel.CollisionMode}, depthCol={sel.DepthCollisionMode}\n" +
                    $"Output: {sel.RenderMode}{(sel.RenderMode == VfxRenderKind.Mesh ? $"({sel.MeshShape})" : "")}, {sel.BlendMode}, light={sel.LightingInfluence:0.00}, fog={sel.FogInfluence:0.00}\n" +
                    $"Sub-Emitters: {subSummary}";
            }

            // Timeline & summary metrics.
            _timelineSlider.Value = _model.CurrentTick;
            _timeLabel.Text = $"{_model.CurrentTick:00} F / {_model.CurrentTick / 60.0:0.00} s";
            (VfxSimulationSummary sumA, VfxSimulationSummary? sumB) = _model.SimulateSummaries();
            (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
                VfxBatchVerifier.EvaluateBudget(doc, sumA);
            _budgetBadge.Text = $"Overdraw {overdraw:0.00}x · Desktop {(desktopPass ? "PASS" : "WARN")} · Mobile {(mobilePass ? "PASS" : "WARN")}";
            _budgetBadge.Foreground = mobilePass
                ? BrushFromHex("#80e6d2")
                : desktopPass ? BrushFromHex("#f6ad64") : BrushFromHex("#ff6b6b");
            var seedParts = new List<string> { $"SEED {doc.Seed}" };
            if (gpuCount > 0) seedParts.Add($"GPU Emitters {gpuCount}");
            if (customMeshCount > 0) seedParts.Add($"CustomMesh {customMeshCount}");
            if (sumA.TotalSubEmitterSpawns > 0) seedParts.Add($"SubSpawns {sumA.TotalSubEmitterSpawns}");
            if (sumA.TotalCollisions > 0) seedParts.Add($"Collisions {sumA.TotalCollisions}");
            _seedStat.Text = string.Join(" · ", seedParts);
            _peakStat.Text = sumB is null
                ? $"Peak: {sumA.PeakLiveParticles}"
                : $"Peak: {sumA.PeakLiveParticles} → {sumB.PeakLiveParticles}";
            long smokeA = sumA.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke");
            long smokeB = sumB?.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke") ?? smokeA;
            _smokeCostStat.Text = sumB is null
                ? $"Smoke Particle-Ticks: {smokeA}"
                : $"Smoke Particle-Ticks: {smokeA} → {smokeB}";
            _deltaStat.Text = (sumB is not null && smokeA > 0)
                ? $"−{(1.0 - (double)smokeB / smokeA) * 100.0:0.0}%"
                : "";

            // Per-emitter track bars.
            _trackBars.Children.Clear();
            foreach (VfxEmitterModel em in doc.Emitters)
            {
                VfxEmitterModel? emB = staged?.CandidateDocument.FindEmitter(em.Id);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("84,*"), ColumnSpacing = 8 };
                row.Children.Add(new TextBlock { Text = em.Id, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
                var barTrack = new Grid { Height = 16, Background = BrushFromHex("#10141a") };
                double fracA = Math.Clamp(em.LifeTicksMax / (double)VfxEditorWorkspaceModel.MaxTimelineTick, 0.02, 1.0);
                barTrack.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Width = fracA * 420,
                    Background = BrushFromHex(em.Id == "smoke" ? "#4591c9ef" : em.Id == "sparks" ? "#55f7a460" : "#55f5e1ab"),
                    BorderBrush = BrushFromHex(em.Id == "smoke" ? "#91c9ef" : em.Id == "sparks" ? "#f7a460" : "#f5e1ab"),
                    BorderThickness = new Thickness(2, 0, 0, 0),
                });
                if (emB is not null && emB.LifeTicksMax != em.LifeTicksMax)
                {
                    double fracB = Math.Clamp(emB.LifeTicksMax / (double)VfxEditorWorkspaceModel.MaxTimelineTick, 0.02, 1.0);
                    barTrack.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Height = 3,
                        Width = fracB * 420,
                        Background = BrushFromHex("#80e6d2"),
                    });
                }
                Grid.SetColumn(barTrack, 1);
                row.Children.Add(barTrack);
                _trackBars.Children.Add(row);
            }

            // AI Proposal review panel.
            _proposalBadge.Text = staged is null ? "Idle" : "Pending Review";
            _acceptBtn.Content = staged is null ? "Generate Mobile Proposal" : "Accept Proposal";
            _rejectBtn.IsEnabled = staged is not null;
            if (staged is not null)
            {
                _diffText.Text = string.Join("\n", staged.Changes.Select(c => $"{c.EmitterId}.{c.Field}: {c.OldValue:0.##} → {c.NewValue:0.##}"));
                _verdictText.Text = "✓ Passed scope & budget validation. Flash & sparks trajectories are bit-identical.";
            }
            else
            {
                _diffText.Text = "(No staged proposal)";
                _verdictText.Text = "Click 'Generate Mobile Proposal' or 'Inspect / Trial JSON…' to test AI co-editing.";
            }

            _statusBar.Text = _model.StatusMessage;
            _statusBar.Foreground = _model.StatusIsWarning ? BrushFromHex("#f6ad64") : BrushFromHex("#a1acbc");
        }
        finally
        {
            _syncingUi = false;
        }

        RenderViewports();
        RenderSizeCurveCanvas();
        RenderGradientCanvas();
    }

    private void SyncCurveHandlesFromEmitter(VfxEmitterModel em)
    {
        if (em.SizeOverLifeLut.Length != VfxEmitterModel.CurveSampleCount) return;
        int[] indices = [0, 4, 8, 11, 15];
        for (int i = 0; i < 5; ++i)
        {
            _curveControlPoints[i] = Math.Clamp(em.SizeOverLifeLut[indices[i]], 0.0f, 2.0f);
        }
    }

    private float[] BuildSizeLutFromHandles()
    {
        var lut = new float[VfxEmitterModel.CurveSampleCount];
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float t = (i / (float)(VfxEmitterModel.CurveSampleCount - 1)) * 4.0f;
            int seg = Math.Clamp((int)t, 0, 3);
            float f = t - seg;
            lut[i] = MathF.Max(0.02f, _curveControlPoints[seg] + (_curveControlPoints[seg + 1] - _curveControlPoints[seg]) * f);
        }
        return lut;
    }

    private void OnCurvePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        double w = _sizeCurveCanvas.Bounds.Width;
        double h = _sizeCurveCanvas.Bounds.Height;
        if (w < 16 || h < 16) return;
        Point p = e.GetPosition(_sizeCurveCanvas);
        int best = -1;
        double bestDist = 18.0;
        for (int i = 0; i < 5; ++i)
        {
            double hx = 8.0 + (w - 16.0) * (i / 4.0);
            double hy = (h - 8.0) - (h - 16.0) * (_curveControlPoints[i] / 2.0);
            double dx = p.X - hx;
            double dy = p.Y - hy;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        if (best >= 0)
        {
            _draggingCurveHandle = best;
            UpdateDraggedCurveHandle(p);
        }
    }

    private void OnCurvePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingCurveHandle < 0) return;
        UpdateDraggedCurveHandle(e.GetPosition(_sizeCurveCanvas));
    }

    private void OnCurvePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingCurveHandle < 0) return;
        _draggingCurveHandle = -1;
        _model.CommitSizeCurve(_model.SelectedEmitterId, BuildSizeLutFromHandles());
    }

    private void UpdateDraggedCurveHandle(Point p)
    {
        double h = _sizeCurveCanvas.Bounds.Height;
        if (h < 16) return;
        double normY = Math.Clamp(((h - 8.0) - p.Y) / (h - 16.0), 0.01, 1.0);
        _curveControlPoints[_draggingCurveHandle] = (float)(normY * 2.0);
        RenderSizeCurveCanvas();
    }

    private void RenderSizeCurveCanvas()
    {
        _sizeCurveCanvas.Children.Clear();
        double w = _sizeCurveCanvas.Bounds.Width;
        double h = _sizeCurveCanvas.Bounds.Height;
        if (w < 16 || h < 16) return;

        // Horizontal 1.0x reference line.
        double yMid = (h - 8.0) - (h - 16.0) * 0.5;
        _sizeCurveCanvas.Children.Add(new Line
        {
            StartPoint = new Point(4, yMid),
            EndPoint = new Point(w - 4, yMid),
            Stroke = BrushFromHex("#2c3a47"),
            StrokeThickness = 1.0,
        });

        float[] lut = BuildSizeLutFromHandles();
        var pts = new Points();
        for (int i = 0; i < lut.Length; ++i)
        {
            double x = 8.0 + (w - 16.0) * (i / (double)(lut.Length - 1));
            double y = (h - 8.0) - (h - 16.0) * Math.Clamp(lut[i] / 2.0, 0.0, 1.0);
            pts.Add(new Point(x, y));
        }
        _sizeCurveCanvas.Children.Add(new Polyline
        {
            Points = pts,
            Stroke = BrushFromHex("#80e6d2"),
            StrokeThickness = 2.0,
        });

        for (int i = 0; i < 5; ++i)
        {
            double hx = 8.0 + (w - 16.0) * (i / 4.0);
            double hy = (h - 8.0) - (h - 16.0) * Math.Clamp(_curveControlPoints[i] / 2.0, 0.0, 1.0);
            var handle = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = i == _draggingCurveHandle ? BrushFromHex("#ffcf6b") : BrushFromHex("#80e6d2"),
                Stroke = BrushFromHex("#0e1116"),
                StrokeThickness = 1.2,
            };
            Canvas.SetLeft(handle, hx - 4.5);
            Canvas.SetTop(handle, hy - 4.5);
            _sizeCurveCanvas.Children.Add(handle);
        }
    }

    private void SyncCustomMeshPickerFromEmitter(VfxEmitterModel em)
    {
        var labels = new List<string> { "(Procedural Only)" };
        _customMeshOptionGuids.Clear();
        _customMeshOptionGuids.Add(null);

        int selectedIdx = 0;
        string? cur = string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid) ? null : em.CustomMeshAssetGuid.Trim().ToLowerInvariant();
        foreach (VfxCatalogAssetEntry entry in _model.CatalogMeshes)
        {
            string shortGuid = entry.Guid.Length >= 8 ? entry.Guid[..8] : entry.Guid;
            labels.Add($"{entry.DisplayName} ({shortGuid}…)");
            _customMeshOptionGuids.Add(entry.Guid);
            if (cur is not null && string.Equals(cur, entry.Guid, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = _customMeshOptionGuids.Count - 1;
            }
        }
        if (cur is not null && selectedIdx == 0)
        {
            labels.Add($"Custom ({cur[..Math.Min(8, cur.Length)]}…)");
            _customMeshOptionGuids.Add(cur);
            selectedIdx = _customMeshOptionGuids.Count - 1;
        }
        _customMeshCombo.ItemsSource = labels;
        _customMeshCombo.SelectedIndex = selectedIdx;
    }

    private void SyncStopSelectorItems()
    {
        bool prevSync = _syncingUi;
        _syncingUi = true;
        try
        {
            _stopSelectorCombo.ItemsSource = _gradientStops
                .Select((s, i) => $"Stop {i + 1} @ {s.Position:0.00}")
                .ToArray();
            if (_gradientStops.Count > 0)
            {
                _stopSelectorCombo.SelectedIndex = Math.Clamp(_selectedStopIndex, 0, _gradientStops.Count - 1);
            }
        }
        finally
        {
            _syncingUi = prevSync;
        }
    }

    private void SyncSelectedStopSliders()
    {
        if (_selectedStopIndex < 0 || _selectedStopIndex >= _gradientStops.Count) return;
        bool prevSync = _syncingUi;
        _syncingUi = true;
        try
        {
            VfxColorStop s = _gradientStops[_selectedStopIndex];
            _stopPosSlider.Value = s.Position;
            _stopRSlider.Value = s.R;
            _stopGSlider.Value = s.G;
            _stopBSlider.Value = s.B;
            _stopASlider.Value = s.A;
            UpdateStopValueLabels();
        }
        finally
        {
            _syncingUi = prevSync;
        }
    }

    private void UpdateStopValueLabels()
    {
        _stopPosValue.Text = $"{_stopPosSlider.Value:0.00}";
        _stopRValue.Text = $"{_stopRSlider.Value:0.00}";
        _stopGValue.Text = $"{_stopGSlider.Value:0.00}";
        _stopBValue.Text = $"{_stopBSlider.Value:0.00}";
        _stopAValue.Text = $"{_stopASlider.Value:0.00}";
    }

    private void RenderGradientCanvas()
    {
        _gradientCanvas.Children.Clear();
        double w = _gradientCanvas.Bounds.Width;
        double h = _gradientCanvas.Bounds.Height;
        if (w < 16 || h < 8) return;
        VfxEmitterModel? sel = _model.ActiveDocument.FindEmitter(_model.SelectedEmitterId);
        if (sel is null) return;

        float[] lut = _gradientStops.Count >= 2
            ? VfxEditorWorkspaceModel.BuildColorLutFromStops(_gradientStops)
            : sel.ColorOverLifeLut;
        if (lut.Length != VfxEmitterModel.CurveSampleCount * 4) return;

        double segW = w / VfxEmitterModel.CurveSampleCount;
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float r = Math.Clamp(lut[i * 4 + 0] * sel.BaseColorRgba[0], 0.0f, 1.0f);
            float g = Math.Clamp(lut[i * 4 + 1] * sel.BaseColorRgba[1], 0.0f, 1.0f);
            float b = Math.Clamp(lut[i * 4 + 2] * sel.BaseColorRgba[2], 0.0f, 1.0f);
            float a = Math.Clamp(lut[i * 4 + 3], 0.0f, 1.0f);
            var rect = new Rectangle
            {
                Width = segW + 0.8,
                Height = Math.Max(4.0, h - 8.0),
                Fill = new SolidColorBrush(Color.FromArgb(
                    (byte)Math.Clamp(a * 255.0f, 20.0f, 255.0f),
                    (byte)(r * 255.0f),
                    (byte)(g * 255.0f),
                    (byte)(b * 255.0f))),
            };
            Canvas.SetLeft(rect, i * segW);
            Canvas.SetTop(rect, 0);
            _gradientCanvas.Children.Add(rect);
        }

        // Draw multi-stop markers along the bottom track.
        for (int i = 0; i < _gradientStops.Count; ++i)
        {
            double mx = Math.Clamp(_gradientStops[i].Position, 0.0f, 1.0f) * (w - 8.0) + 4.0;
            var marker = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = i == _selectedStopIndex ? BrushFromHex("#ffcf6b") : BrushFromHex("#80e6d2"),
                Stroke = BrushFromHex("#0e1116"),
                StrokeThickness = 1.0,
            };
            Canvas.SetLeft(marker, mx - 3.5);
            Canvas.SetTop(marker, h - 7.5);
            _gradientCanvas.Children.Add(marker);
        }
    }

    private void ApplySelectedColorGradient()
    {
        int preset = _gradientPresetCombo.SelectedIndex;
        float endAlpha = (float)Math.Clamp(_gradientFadeEndSlider.Value, 0.0, 1.0);
        var lut = new float[VfxEmitterModel.CurveSampleCount * 4];
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            (float r, float g, float b, float a) = preset switch
            {
                0 => (1.0f - 0.55f * u, MathF.Max(0.08f, 0.95f - 0.85f * u), MathF.Max(0.02f, 0.72f - 0.70f * u),
                      MathF.Min(1.0f, u * 8.0f) * (1.0f - u * (1.0f - endAlpha))),
                1 => (0.35f + 0.35f * u, MathF.Max(0.20f, 0.95f - 0.65f * u), 1.0f,
                      MathF.Min(1.0f, u * 6.0f) * (1.0f - u * (1.0f - endAlpha))),
                2 => (1.0f, 1.0f, 1.0f,
                      MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u * (1.0f - endAlpha), 1.4f)),
                _ => (1.0f, 1.0f, 1.0f, 1.0f - u * (1.0f - endAlpha)),
            };
            lut[i * 4 + 0] = Math.Clamp(r, 0.0f, 1.0f);
            lut[i * 4 + 1] = Math.Clamp(g, 0.0f, 1.0f);
            lut[i * 4 + 2] = Math.Clamp(b, 0.0f, 1.0f);
            lut[i * 4 + 3] = Math.Clamp(a, 0.0f, 1.0f);
        }
        _model.CommitColorGradient(_model.SelectedEmitterId, lut);
    }

    private void RenderViewports()
    {
        (VfxTickSnapshot snapA, VfxTickSnapshot? snapB) = _model.EvaluateCurrentTick();
        if (_stageAHost.IsVisible)
        {
            RenderSnapshotToCanvas(_canvasA, snapA);
            int smoke = snapA.LiveByEmitter.GetValueOrDefault("smoke");
            _countALabel.Text = $"{snapA.TotalLive} live · smoke {smoke}";
        }
        if (_stageBHost.IsVisible && snapB is not null)
        {
            RenderSnapshotToCanvas(_canvasB, snapB);
            int smoke = snapB.LiveByEmitter.GetValueOrDefault("smoke");
            _countBLabel.Text = $"{snapB.TotalLive} live · smoke {smoke}";
        }
    }

    private void RenderSnapshotToCanvas(Canvas canvas, VfxTickSnapshot snapshot)
    {
        canvas.Children.Clear();
        double w = canvas.Bounds.Width;
        double h = canvas.Bounds.Height;
        if (w < 8 || h < 8) return;

        double sx = w * 0.5;
        double sy = h * 0.68;
        double f = 1.45 * Math.Min(h, w * 0.78);
        double cy = Math.Cos(_model.OrbitYaw);
        double syaw = Math.Sin(_model.OrbitYaw);
        double cp = Math.Cos(_model.OrbitPitch);
        double sp = Math.Sin(_model.OrbitPitch);

        (double x, double y, double s, double dist)? Project(Vector3 p)
        {
            double a = cy * p.X - syaw * p.Z;
            double b = syaw * p.X + cy * p.Z;
            double dist = 6.0 + b * cp - p.Y * sp;
            if (dist < 0.2) return null;
            double s = f / dist;
            return (sx + a * s, sy - (p.Y * cp + b * sp) * s, s, dist);
        }

        // Ground perspective grid.
        IBrush gridBrush = BrushFromHex("#2c4256");
        for (int g = -5; g <= 5; ++g)
        {
            var a0 = Project(new Vector3(g * 0.8f, 0, -4.0f));
            var a1 = Project(new Vector3(g * 0.8f, 0, 4.0f));
            if (a0.HasValue && a1.HasValue)
            {
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(a0.Value.x, a0.Value.y),
                    EndPoint = new Point(a1.Value.x, a1.Value.y),
                    Stroke = gridBrush,
                    StrokeThickness = g == 0 ? 1.2 : 0.7,
                });
            }
            var b0 = Project(new Vector3(-4.0f, 0, g * 0.8f));
            var b1 = Project(new Vector3(4.0f, 0, g * 0.8f));
            if (b0.HasValue && b1.HasValue)
            {
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(b0.Value.x, b0.Value.y),
                    EndPoint = new Point(b1.Value.x, b1.Value.y),
                    Stroke = gridBrush,
                    StrokeThickness = g == 0 ? 1.2 : 0.7,
                });
            }
        }

        // Sort Blend back-to-front, then Additive on top (matching Renderer::drawFrame order!).
        var projected = new List<(VfxSimulatedParticle P, double X, double Y, double Scale, double Dist)>();
        foreach (VfxSimulatedParticle p in snapshot.Particles)
        {
            var pr = Project(p.Position);
            if (pr.HasValue) projected.Add((p, pr.Value.x, pr.Value.y, pr.Value.s, pr.Value.dist));
        }

        foreach (var item in projected
                     .OrderBy(i => i.P.BlendMode == VfxBlendKind.Additive ? 1 : 0)
                     .ThenByDescending(i => i.Dist))
        {
            byte r = (byte)Math.Clamp(item.P.Rgb.X * 220.0f, 0, 255);
            byte g = (byte)Math.Clamp(item.P.Rgb.Y * 220.0f, 0, 255);
            byte b = (byte)Math.Clamp(item.P.Rgb.Z * 220.0f, 0, 255);
            byte a = (byte)Math.Clamp(item.P.Alpha * 230.0f, 8, 255);
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));

            if (item.P.RenderMode == VfxRenderKind.StretchedBillboard)
            {
                Vector3 tailPos = item.P.Position - item.P.Velocity * 0.045f;
                var tailProj = Project(tailPos);
                if (tailProj.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(tailProj.Value.x, tailProj.Value.y),
                        EndPoint = new Point(item.X, item.Y),
                        Stroke = brush,
                        StrokeThickness = Math.Clamp(item.P.Height * item.Scale * 0.6, 1.5, 5.5),
                    });
                    continue;
                }
            }

            if (item.P.RenderMode == VfxRenderKind.Mesh)
            {
                double rad = Math.Clamp(item.P.Width * item.Scale * 0.45, 3.0, 72.0);
                if (item.P.MeshShape == VfxMeshShapeKind.Ring)
                {
                    var ring = new Ellipse
                    {
                        Width = rad * 2.4,
                        Height = rad * 0.95,
                        Stroke = brush,
                        StrokeThickness = Math.Clamp(rad * 0.22, 1.5, 5.0),
                    };
                    Canvas.SetLeft(ring, item.X - rad * 1.2);
                    Canvas.SetTop(ring, item.Y - rad * 0.475);
                    canvas.Children.Add(ring);
                }
                else
                {
                    double ca = Math.Cos(item.P.Rotation);
                    double sa = Math.Sin(item.P.Rotation);
                    double rx = rad * 0.85;
                    double ry = rad * 1.25;
                    var poly = new Polygon
                    {
                        Fill = brush,
                        Stroke = new SolidColorBrush(Color.FromArgb(a, 240, 248, 255)),
                        StrokeThickness = 0.8,
                        Points =
                        [
                            new Point(item.X - sa * ry, item.Y - ca * ry),
                            new Point(item.X + ca * rx, item.Y - sa * rx),
                            new Point(item.X + sa * ry, item.Y + ca * ry),
                            new Point(item.X - ca * rx, item.Y + sa * rx),
                        ],
                    };
                    canvas.Children.Add(poly);
                }
                continue;
            }

            double dia = Math.Clamp(item.P.Width * item.Scale * 0.65, 3.0, 140.0);
            var dot = new Ellipse { Width = dia, Height = dia, Fill = brush };
            Canvas.SetLeft(dot, item.X - dia * 0.5);
            Canvas.SetTop(dot, item.Y - dia * 0.5);
            canvas.Children.Add(dot);
        }
    }

    private void OpenJsonTrialDialog()
    {
        StopPlayback();
        var dlg = new Window
        {
            Title = "VFX Proposal JSON Trial",
            Width = 560,
            Height = 420,
            Background = BrushFromHex("#171d26"),
            Foreground = BrushFromHex("#e7edf5"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var editor = new TextBox
        {
            Text = _model.BuildDefaultProposalJson(),
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 12,
            Height = 250,
            TextWrapping = TextWrapping.NoWrap,
        };
        var errLabel = new TextBlock { Foreground = BrushFromHex("#f6ad64"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var validateBtn = new Button { Content = "Validate & Stage Preview" };
        var closeBtn = new Button { Content = "Close" };
        validateBtn.Click += (_, _) =>
        {
            VfxOperationResult res = _model.TryStageProposalJson(editor.Text ?? "");
            if (res.Ok) dlg.Close();
            else errLabel.Text = $"{res.ErrorCode}: {res.Message}";
        };
        closeBtn.Click += (_, _) => dlg.Close();

        var stack = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = "Edit count/lifeTicks or change emitterId to 'sparks' to test ScopeDenied / StaleRevision / RequestIdConflict.",
            FontSize = 12,
            Foreground = BrushFromHex("#a1acbc"),
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(editor);
        stack.Children.Add(errLabel);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(closeBtn);
        btnRow.Children.Add(validateBtn);
        stack.Children.Add(btnRow);
        dlg.Content = stack;
        _ = dlg.ShowDialog(this);
    }

    private static Border MakeCard() => new()
    {
        Background = BrushFromHex("#171b22"),
        BorderBrush = BrushFromHex("#30353e"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
    };

    private static Border MakePill(Control child) => new()
    {
        BorderBrush = BrushFromHex("#37414c"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 3),
        Child = child,
    };

    private static SolidColorBrush BrushFromHex(string hex) => new(Color.Parse(hex));
}
