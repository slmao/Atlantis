using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Atlantis.Editor.AnimationEditor;

// Avalonia Animation Editor hosting Clip Preview/Event Tracks (A2) and State Machine Controller Graph (A3).
public sealed class AnimationEditorWindow : Window
{
    private readonly AnimationEditorWorkspaceModel _ws;
    private readonly AnimationControllerWorkspaceModel _ctrl;
    private readonly DispatcherTimer _playTimer;

    private readonly Button _tabClipBtn = new() { Content = "Clip", Height = 26 };
    private readonly Button _tabCtrlBtn = new() { Content = "Controller", Height = 26 };
    private readonly Button _tabDebugBtn = new() { Content = "Debug", Height = 26 };
    private readonly StackPanel _clipTransportBar = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _ctrlTransportBar = new() { Orientation = Orientation.Horizontal, Spacing = 6, IsVisible = false };
    private readonly StackPanel _debugTransportBar = new() { Orientation = Orientation.Horizontal, Spacing = 6, IsVisible = false };
    private readonly Grid _clipBody = new() { ColumnDefinitions = new ColumnDefinitions("240,*,280") };
    private readonly Grid _ctrlBody = new() { ColumnDefinitions = new ColumnDefinitions("250,*,300"), IsVisible = false };
    private readonly Grid _debugBody = new() { ColumnDefinitions = new ColumnDefinitions("280,*,300"), IsVisible = false };

    // Clip tab controls.
    private readonly TextBlock _readoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _playBtn = new() { Content = "Play", Height = 26, Padding = new Thickness(10, 0) };
    private readonly ToggleButton _loopToggle = new() { Content = "Loop", Height = 26, Padding = new Thickness(8, 0) };
    private readonly ToggleButton _bindPoseToggle = new() { Content = "Bind Pose", Height = 26, Padding = new Thickness(8, 0) };
    private readonly ToggleButton _skeletonToggle = new() { Content = "Skeleton", Height = 26, Padding = new Thickness(8, 0), IsChecked = true };
    private readonly ToggleButton _rootTrajToggle = new() { Content = "Root Traj", Height = 26, Padding = new Thickness(8, 0), IsChecked = true };
    private readonly ComboBox _speedCombo = new() { ItemsSource = new[] { "0.25x", "0.5x", "1x", "2x" }, SelectedIndex = 2, Width = 72, Height = 26 };
    private readonly ComboBox _fpsCombo = new() { ItemsSource = new[] { "24 fps", "30 fps", "60 fps" }, SelectedIndex = 1, Width = 78, Height = 26 };
    private readonly Slider _scrubSlider = new() { Minimum = 0.0, Maximum = 1.0, Value = 0.0, Margin = new Thickness(6, 0) };
    private readonly Canvas _previewCanvas = new() { ClipToBounds = true, Background = UiEditorTheme.InsetBg };
    private readonly StackPanel _projectClipsPanel = new() { Spacing = 4 };
    private readonly StackPanel _slicesPanel = new() { Spacing = 4 };
    private readonly StackPanel _tracksPanel = new() { Spacing = 6 };
    private readonly StackPanel _diagnosticsPanel = new() { Spacing = 4 };
    private readonly TextBlock _inspectorText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, TextWrapping = TextWrapping.Wrap };

    // Debug tab controls (E03).
    private readonly TextBlock _debugReadoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _debugCharsPanel = new() { Spacing = 4 };
    private readonly StackPanel _debugTargetsPanel = new() { Spacing = 4 };
    private readonly Slider _debugTickSlider = new() { Minimum = 0, Maximum = 0, Value = 0, Margin = new Thickness(8, 4) };
    private readonly TextBlock _debugTickSummary = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4) };
    private readonly StackPanel _debugEdgesPanel = new() { Spacing = 4, Margin = new Thickness(8, 4) };
    private readonly TextBlock _debugDetailsText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, TextWrapping = TextWrapping.Wrap };

    // Controller Graph tab controls (A3).
    private readonly Canvas _graphCanvas = new() { ClipToBounds = true, Background = UiEditorTheme.InsetBg };
    private readonly StackPanel _paramsPanel = new() { Spacing = 6 };
    private readonly StackPanel _clipsPanel = new() { Spacing = 4 };
    private readonly TextBlock _ctrlInspectorText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _orderedEdgesPanel = new() { Spacing = 4 };
    private readonly StackPanel _ctrlDiagPanel = new() { Spacing = 4 };
    private readonly TextBlock _simReadoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private float _blendPreviewParam = 3.0f;

    private bool _syncingUi;
    private bool _allowCloseWithoutPrompt;
    private Point _dragStartPointer;
    private float _dragStartNodeX;
    private float _dragStartNodeY;

    public AnimationEditorWindow(AnimationEditorWorkspaceModel workspace, AnimationControllerWorkspaceModel? controllerWorkspace = null)
    {
        _ws = workspace;
        _ctrl = controllerWorkspace ?? new AnimationControllerWorkspaceModel();
        _ws.PreviewSocketsProvider ??= () => (IReadOnlyList<AnimBoneSocketDoc>?)_ctrl.Document?.Sockets ?? Array.Empty<AnimBoneSocketDoc>();
        Title = "Atlantis Animation Editor";
        Width = 1280;
        Height = 780;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16.6) };
        _playTimer.Tick += (_, _) =>
        {
            if (_ws.ActiveTab == AnimationWorkspaceTab.Clip && _ws.IsPlaying)
                _ws.AdvancePlayback(1.0f / 60.0f);
        };
        _playTimer.Start();
        Closed += (_, _) => _playTimer.Stop();

        Content = BuildLayout();
        _ws.StateChanged += OnModelStateChanged;
        _ctrl.StateChanged += OnModelStateChanged;
        Closed += (_, _) =>
        {
            _ws.StateChanged -= OnModelStateChanged;
            _ctrl.StateChanged -= OnModelStateChanged;
        };
        Closing += OnWindowClosing;
        RefreshView();
    }

    private void OnModelStateChanged() => Dispatcher.UIThread.Post(RefreshView);

    private Control BuildLayout()
    {
        var root = new DockPanel();

        _tabClipBtn.Click += (_, _) => SwitchTab(AnimationWorkspaceTab.Clip);
        _tabCtrlBtn.Click += (_, _) => SwitchTab(AnimationWorkspaceTab.Controller);
        _tabDebugBtn.Click += (_, _) => SwitchTab(AnimationWorkspaceTab.Debug);

        BuildClipTransport();
        BuildControllerTransport();
        BuildDebugTransport();
        BuildClipBody();
        BuildControllerBody();
        BuildDebugBody();

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(10, 6),
            Children = { _tabClipBtn, _tabCtrlBtn, _tabDebugBtn, new Border { Width = 10 }, _clipTransportBar, _ctrlTransportBar, _debugTransportBar },
        };
        var topBar = new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbar,
        };
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        var statusBar = new Border
        {
            Background = UiEditorTheme.StatusBarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4),
            Child = _statusText,
        };
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(statusBar);

        var bodyHost = new Grid();
        bodyHost.Children.Add(_clipBody);
        bodyHost.Children.Add(_ctrlBody);
        bodyHost.Children.Add(_debugBody);
        root.Children.Add(bodyHost);
        return root;
    }

    private void SwitchTab(AnimationWorkspaceTab tab)
    {
        _ws.ActiveTab = tab;
        RefreshView();
    }

    private void BuildClipTransport()
    {
        var loadLibBtn = new Button { Content = "Load Library...", Height = 26, Padding = new Thickness(8, 0) };
        var stepBack = new Button { Content = "-1f", Height = 26, Padding = new Thickness(8, 0) };
        var stepFwd = new Button { Content = "+1f", Height = 26, Padding = new Thickness(8, 0) };
        var undoBtn = new Button { Content = "Undo", Height = 26, Padding = new Thickness(8, 0) };
        var redoBtn = new Button { Content = "Redo", Height = 26, Padding = new Thickness(8, 0) };
        var applyBtn = new Button { Content = "Apply", Height = 26, Padding = new Thickness(10, 0) };

        loadLibBtn.Click += async (_, _) => await LoadLibraryFileAsync();
        _playBtn.Click += (_, _) => _ws.TogglePlay();
        stepBack.Click += (_, _) => _ws.StepFrame(-1);
        stepFwd.Click += (_, _) => _ws.StepFrame(1);
        undoBtn.Click += (_, _) => _ws.Undo();
        redoBtn.Click += (_, _) => _ws.Redo();
        applyBtn.Click += (_, _) => _ws.TryApplyPublish(out _);
        _loopToggle.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ws.SetLoop(_loopToggle.IsChecked == true); };
        _bindPoseToggle.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ws.SetShowBindPose(_bindPoseToggle.IsChecked == true); };
        _skeletonToggle.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ws.SetShowSkeletonOverlay(_skeletonToggle.IsChecked == true); };
        _rootTrajToggle.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ws.SetShowRootTrajectory(_rootTrajToggle.IsChecked == true); };
        _speedCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            float[] speeds = { 0.25f, 0.5f, 1.0f, 2.0f };
            if (_speedCombo.SelectedIndex >= 0 && _speedCombo.SelectedIndex < speeds.Length) _ws.SetPlaybackSpeed(speeds[_speedCombo.SelectedIndex]);
        };
        _fpsCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            float[] rates = { 24.0f, 30.0f, 60.0f };
            if (_fpsCombo.SelectedIndex >= 0 && _fpsCombo.SelectedIndex < rates.Length) _ws.SetPreviewFps(rates[_fpsCombo.SelectedIndex]);
        };
        _scrubSlider.PropertyChanged += (_, e) =>
        {
            if (!_syncingUi && e.Property == RangeBase.ValueProperty) _ws.ScrubToNormalized((float)_scrubSlider.Value);
        };

        foreach (Control c in new Control[]
                 {
                     loadLibBtn, _playBtn, stepBack, stepFwd, _speedCombo, _loopToggle,
                     _bindPoseToggle, _skeletonToggle, _rootTrajToggle, _fpsCombo,
                     new Border { Width = 8 }, undoBtn, redoBtn, applyBtn,
                     new Border { Width = 8 }, _readoutText,
                 })
        {
            _clipTransportBar.Children.Add(c);
        }
    }

    private void BuildControllerTransport()
    {
        var resetSimBtn = new Button { Content = "Reset Sim", Height = 26, Padding = new Thickness(8, 0) };
        var stepTickBtn = new Button { Content = "Step 1/60s", Height = 26, Padding = new Thickness(8, 0) };
        var stepQuarterBtn = new Button { Content = "Step +0.25s", Height = 26, Padding = new Thickness(8, 0) };
        var compileBtn = new Button { Content = "Compile", Height = 26, Padding = new Thickness(8, 0) };
        var undoBtn = new Button { Content = "Undo", Height = 26, Padding = new Thickness(8, 0) };
        var redoBtn = new Button { Content = "Redo", Height = 26, Padding = new Thickness(8, 0) };
        var saveBtn = new Button { Content = "Save", Height = 26, Padding = new Thickness(8, 0) };

        resetSimBtn.Click += (_, _) => _ctrl.ResetSimulation();
        stepTickBtn.Click += (_, _) => _ctrl.StepSimulation(1.0f / 60.0f);
        stepQuarterBtn.Click += (_, _) => { for (int i = 0; i < 15; ++i) _ctrl.StepSimulation(1.0f / 60.0f); };
        compileBtn.Click += (_, _) => _ctrl.Compile();
        undoBtn.Click += (_, _) => _ctrl.Undo();
        redoBtn.Click += (_, _) => _ctrl.Redo();
        saveBtn.Click += async (_, _) => await SaveControllerAsync();

        foreach (Control c in new Control[]
                 {
                     resetSimBtn, stepTickBtn, stepQuarterBtn, compileBtn,
                     new Border { Width = 8 }, undoBtn, redoBtn, saveBtn,
                     new Border { Width = 8 }, _simReadoutText,
                 })
        {
            _ctrlTransportBar.Children.Add(c);
        }
    }

    private void BuildDebugTransport()
    {
        var importBtn = new Button { Content = "Import Report...", Height = 26, Padding = new Thickness(10, 0) };
        var runVerifyBtn = new Button { Content = "Run Local Verify", Height = 26, Padding = new Thickness(10, 0) };
        var viewGraphBtn = new Button { Content = "View in Graph", Height = 26, Padding = new Thickness(8, 0) };
        var exitBtn = new Button { Content = "Exit Playtest Observe", Height = 26, Padding = new Thickness(10, 0) };

        importBtn.Click += async (_, _) => await ImportVerificationReportAsync();
        runVerifyBtn.Click += (_, _) => _ctrl.RunLocalVerification();
        viewGraphBtn.Click += (_, _) => SwitchTab(AnimationWorkspaceTab.Controller);
        exitBtn.Click += (_, _) => _ctrl.ExitPlaytestObservation();

        foreach (Control c in new Control[] { importBtn, runVerifyBtn, viewGraphBtn, exitBtn, new Border { Width = 8 }, _debugReadoutText })
            _debugTransportBar.Children.Add(c);
    }

    private void BuildDebugBody()
    {
        var leftPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto,*"),
                Children =
                {
                    PlaceRow(new TextBlock { Text = "Verified Characters", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, 0),
                    PlaceRow(new ScrollViewer { Content = _debugCharsPanel }, 1),
                    PlaceRow(new TextBlock { Text = "Failure Jump Targets", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 2),
                    PlaceRow(new ScrollViewer { Content = _debugTargetsPanel }, 3),
                },
            },
        };
        Grid.SetColumn(leftPane, 0);
        _debugBody.Children.Add(leftPane);

        _debugTickSlider.PropertyChanged += (_, e) =>
        {
            if (!_syncingUi && e.Property == RangeBase.ValueProperty)
                _ctrl.ScrubPlaytestTick((int)Math.Round(_debugTickSlider.Value));
        };
        var centerPane = new DockPanel
        {
            Children =
            {
                DockTop(new TextBlock { Text = "Playtest Observe Timeline (Read-Only)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 8, 8, 2) }),
                DockTop(_debugTickSlider),
                DockTop(_debugTickSummary),
                DockTop(new TextBlock { Text = "Evaluated Transitions at Current Tick", FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 8, 8, 2) }),
                new ScrollViewer { Content = _debugEdgesPanel },
            },
        };
        Grid.SetColumn(centerPane, 1);
        _debugBody.Children.Add(centerPane);

        var rightPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(8),
            Child = new DockPanel
            {
                Children =
                {
                    DockTop(new TextBlock { Text = "Observation Inspector", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) }),
                    new ScrollViewer { Content = _debugDetailsText },
                },
            },
        };
        Grid.SetColumn(rightPane, 2);
        _debugBody.Children.Add(rightPane);
    }

    private void BuildClipBody()
    {
        var addSliceBtn = new Button { Content = "+ Slice", Height = 24, HorizontalAlignment = HorizontalAlignment.Stretch };
        addSliceBtn.Click += (_, _) =>
        {
            if (_ws.Document is not { } d || d.SourceDurationSeconds <= 0.05f) return;
            int idx = d.Slices.Count + 1;
            _ws.AddSlice(new AnimClipSliceDoc
            {
                Id = $"slice_{idx}", Name = $"Slice {idx}", StartSeconds = 0.0f,
                EndSeconds = MathF.Max(0.05f, d.SourceDurationSeconds * 0.5f), Loop = true,
            });
        };
        var leftPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,*"),
                Children =
                {
                    PlaceRow(new TextBlock { Text = "Project Clips", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, 0),
                    PlaceRow(new ScrollViewer { Content = _projectClipsPanel, Margin = new Thickness(0, 0, 0, 8) }, 1),
                    PlaceRow(new TextBlock { Text = "Non-Destructive Slices", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 6) }, 2),
                    PlaceRow(addSliceBtn, 3),
                    PlaceRow(new ScrollViewer { Content = _slicesPanel, Margin = new Thickness(0, 6, 0, 0) }, 4),
                },
            },
        };
        Grid.SetColumn(leftPane, 0);
        _clipBody.Children.Add(leftPane);

        var addEventBtn = new Button { Content = "+ Event @ Playhead", Height = 24, Padding = new Thickness(8, 0) };
        addEventBtn.Click += (_, _) =>
        {
            if (_ws.Document is not { } d) return;
            int idx = d.Events.Count + 1;
            _ws.AddEvent(new AnimClipEventDoc
            {
                Id = $"ev_{idx}", TrackName = "footsteps", TimeSeconds = _ws.CurrentTimeSeconds, EventId = idx, Name = $"Event_{idx}",
            });
        };
        var timelineHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 6),
            Children = { new TextBlock { Text = "Event Tracks Timeline", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, addEventBtn },
        };
        var centerGrid = new Grid { RowDefinitions = new RowDefinitions("*,240") };
        Grid.SetRow(_previewCanvas, 0);
        centerGrid.Children.Add(_previewCanvas);
        var timelinePane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel { Children = { DockTop(timelineHeader), DockTop(_scrubSlider), new ScrollViewer { Content = _tracksPanel, Padding = new Thickness(8, 4) } } },
        };
        Grid.SetRow(timelinePane, 1);
        centerGrid.Children.Add(timelinePane);
        Grid.SetColumn(centerGrid, 1);
        _clipBody.Children.Add(centerGrid);

        var rightPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto,*"),
                Children =
                {
                    PlaceRow(new TextBlock { Text = "Clip / Selection Inspector", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, 0),
                    PlaceRow(new ScrollViewer { Content = _inspectorText }, 1),
                    PlaceRow(new TextBlock { Text = "Diagnostics", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 2),
                    PlaceRow(new ScrollViewer { Content = _diagnosticsPanel }, 3),
                },
            },
        };
        Grid.SetColumn(rightPane, 2);
        _clipBody.Children.Add(rightPane);
    }

    private void BuildControllerBody()
    {
        var templateBtn = new Button { Content = "New Idle/Walk/Run", Height = 24, HorizontalAlignment = HorizontalAlignment.Stretch };
        templateBtn.Click += async (_, _) => await CreateTemplateWithDirtyGuardAsync(() =>
        {
            _ctrl.GenerateLocomotionTemplate(
                "locomotion_ctrl",
                "humanoid_v1",
                new AnimationLibraryClipDoc { ClipId = "clip_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1" });
        });
        var moveTemplateBtn = new Button { Content = "New Move (1D Blend)", Height = 24, HorizontalAlignment = HorizontalAlignment.Stretch };
        moveTemplateBtn.Click += async (_, _) => await CreateTemplateWithDirtyGuardAsync(() =>
        {
            _ctrl.GenerateContinuousLocomotionTemplate(
                "locomotion_1d_ctrl",
                "humanoid_v1",
                new AnimationLibraryClipDoc { ClipId = "clip_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1" });
        });
        var templateButtons = new StackPanel { Spacing = 4, Children = { templateBtn, moveTemplateBtn } };

        var leftPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,*"),
                Children =
                {
                    PlaceRow(templateButtons, 0),
                    PlaceRow(new TextBlock { Text = "Live Parameters (Sim)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 1),
                    PlaceRow(new ScrollViewer { Content = _paramsPanel }, 2),
                    PlaceRow(new TextBlock { Text = "Library Clips (+ State)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 3),
                    PlaceRow(new ScrollViewer { Content = _clipsPanel }, 4),
                },
            },
        };
        Grid.SetColumn(leftPane, 0);
        _ctrlBody.Children.Add(leftPane);

        _graphCanvas.PointerMoved += OnGraphPointerMoved;
        _graphCanvas.PointerReleased += (_, _) => _ctrl.CommitNodeDrag();
        Grid.SetColumn(_graphCanvas, 1);
        _ctrlBody.Children.Add(_graphCanvas);

        var rightPane = new Border
        {
            BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,*"),
                Children =
                {
                    PlaceRow(new TextBlock { Text = "State / Edge Inspector", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, 0),
                    PlaceRow(_ctrlInspectorText, 1),
                    PlaceRow(new TextBlock { Text = "Ordered Transitions (Runtime)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 2),
                    PlaceRow(new ScrollViewer { Content = _orderedEdgesPanel }, 3),
                    PlaceRow(new TextBlock { Text = "Compile Diagnostics", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) }, 4),
                    PlaceRow(new ScrollViewer { Content = _ctrlDiagPanel }, 5),
                },
            },
        };
        Grid.SetColumn(rightPane, 2);
        _ctrlBody.Children.Add(rightPane);
    }

    private void OnGraphPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_ctrl.ActiveDrag is null) return;
        Point cur = e.GetPosition(_graphCanvas);
        float nx = MathF.Max(16f, _dragStartNodeX + (float)(cur.X - _dragStartPointer.X));
        float ny = MathF.Max(16f, _dragStartNodeY + (float)(cur.Y - _dragStartPointer.Y));
        _ctrl.UpdateNodeDrag(nx, ny);
    }

    private void RefreshView()
    {
        _syncingUi = true;
        try
        {
            bool isClip = _ws.ActiveTab == AnimationWorkspaceTab.Clip;
            bool isCtrl = _ws.ActiveTab == AnimationWorkspaceTab.Controller;
            bool isDebug = _ws.ActiveTab == AnimationWorkspaceTab.Debug;
            _clipTransportBar.IsVisible = isClip;
            _ctrlTransportBar.IsVisible = isCtrl;
            _debugTransportBar.IsVisible = isDebug;
            _clipBody.IsVisible = isClip;
            _ctrlBody.IsVisible = isCtrl;
            _debugBody.IsVisible = isDebug;

            _tabClipBtn.Background = isClip ? UiEditorTheme.Primary : UiEditorTheme.InsetBg;
            _tabClipBtn.Foreground = isClip ? Brushes.White : UiEditorTheme.Ink;
            _tabCtrlBtn.Background = isCtrl ? UiEditorTheme.Primary : UiEditorTheme.InsetBg;
            _tabCtrlBtn.Foreground = isCtrl ? Brushes.White : UiEditorTheme.Ink;
            _tabDebugBtn.Background = isDebug ? UiEditorTheme.Primary : UiEditorTheme.InsetBg;
            _tabDebugBtn.Foreground = isDebug ? Brushes.White : UiEditorTheme.Ink;

            if (isClip)
                RefreshClipView();
            else if (isCtrl)
                RefreshControllerView();
            else
                RefreshDebugView();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RefreshClipView()
    {
        _playBtn.Content = _ws.IsPlaying ? "Pause" : "Play";
        _loopToggle.IsChecked = _ws.Loop;
        _bindPoseToggle.IsChecked = _ws.ShowBindPose;
        _skeletonToggle.IsChecked = _ws.ShowSkeletonOverlay;
        _rootTrajToggle.IsChecked = _ws.ShowRootTrajectory;

        AnimClipPreviewFrame? frame = _ws.CurrentFrame;
        _readoutText.Text = frame?.Readout ?? "No clip open";
        _scrubSlider.Value = frame?.NormalizedTime ?? 0.0;

        string validity = _ws.Validation.IsValid ? "Valid" : $"Draft Errors ({_ws.Validation.Errors.Count})";
        _statusText.Text = string.Create(CultureInfo.InvariantCulture,
            $"Clip: {_ws.Document?.ClipName ?? "none"} | Rev r{_ws.Revision} | LastGood r{_ws.LastGoodRevision} | {validity} | Undo:{_ws.UndoDepth} Redo:{_ws.RedoDepth}");

        RebuildProjectClips();
        RebuildSlices();
        RebuildTracks();
        RebuildInspectorAndDiagnostics();
        RedrawPreviewCanvas();
    }

    private void RebuildProjectClips()
    {
        _projectClipsPanel.Children.Clear();
        bool any = false;
        foreach (AnimationLibraryDocument lib in _ws.Libraries.Concat(_ctrl.Libraries).GroupBy(static l => l.SourceGuid).Select(static g => g.First()))
        {
            AnimationLibraryDocument capturedLib = lib;
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                any = true;
                AnimationLibraryClipDoc capturedClip = clip;
                bool active = string.Equals(_ws.Document?.ClipId, clip.ClipId, StringComparison.Ordinal);
                var btn = new Button
                {
                    Content = $"{clip.Name} ({clip.DurationSeconds:0.##}s)",
                    Height = 22, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = active ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                    Foreground = active ? Brushes.White : UiEditorTheme.Ink,
                };
                btn.Click += (_, _) => _ws.OpenFromLibraryClip(capturedLib, capturedClip);
                _projectClipsPanel.Children.Add(btn);
            }
        }
        if (!any)
        {
            _projectClipsPanel.Children.Add(new TextBlock
            {
                Text = "No project clips loaded. Click 'Load Library...' to open an .animlib.json.",
                FontSize = 10.5, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    private void RefreshDebugView()
    {
        _debugCharsPanel.Children.Clear();
        _debugTargetsPanel.Children.Clear();
        _debugEdgesPanel.Children.Clear();

        AnimVerificationReport? rep = _ctrl.ActiveReport;
        if (rep is null)
        {
            _debugReadoutText.Text = "No verification report loaded";
            _debugTickSlider.Maximum = 0;
            _debugTickSlider.Value = 0;
            _debugTickSummary.Text = "Import a CLI verification report JSON (batch-verify) or click 'Run Local Verify' to enter read-only PlaytestObserve.";
            _debugDetailsText.Text = $"Mode: {_ctrl.Mode}\nActive Controller: {_ctrl.DocumentId ?? "none"}\nDraft Revision: r{_ctrl.Revision}";
            _statusText.Text = $"Debug | Mode: {_ctrl.Mode} | Controller: {_ctrl.DocumentId ?? "none"} r{_ctrl.Revision}";
            return;
        }

        string staleTag = _ctrl.ObservedSnapshotStale ? " [STALE vs live rev]" : string.Empty;
        _debugReadoutText.Text = $"Report: {(rep.Ok ? "PASS" : "FAIL")} | Mode: {_ctrl.Mode} (rev {_ctrl.ObservedRevision ?? 0}{staleTag})";
        _statusText.Text = $"Debug | {(rep.Ok ? "PASS" : "FAIL")} | Entity: {_ctrl.SelectedPlaytestEntity ?? "none"} | State: {_ctrl.SelectedStateId ?? "none"} | Edge: {_ctrl.SelectedTransitionId ?? "none"} | Tick: {_ctrl.CurrentPlaytestTick?.Tick ?? 0}";

        foreach (AnimBatchCharacterVerification ch in _ctrl.ReportCharacters)
        {
            string eGuid = ch.EntityGuid;
            bool selected = string.Equals(_ctrl.SelectedPlaytestEntity, eGuid, StringComparison.Ordinal);
            var btn = new Button
            {
                Content = $"[{(ch.Ok ? "OK" : "FAIL")}] {ch.CharacterId} ({ch.FinalStateName}) [{ch.PoseAuditStatus}]",
                FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = selected ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                Foreground = selected ? Brushes.White : (ch.Ok ? UiEditorTheme.Ink : Brushes.OrangeRed),
            };
            btn.Click += (_, _) => _ctrl.SelectPlaytestEntity(eGuid);
            _debugCharsPanel.Children.Add(btn);
        }

        foreach (AnimReportJumpTarget jt in _ctrl.ReportJumpTargets)
        {
            AnimReportJumpTarget captured = jt;
            bool active = ReferenceEquals(_ctrl.LastJumpTarget, jt);
            var btn = new Button
            {
                Content = $"Tick {jt.Tick?.ToString(CultureInfo.InvariantCulture) ?? "-"} | {jt.TransitionId ?? jt.ObjectId}: {jt.Reason}",
                FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = active ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                Foreground = active ? Brushes.White : Brushes.OrangeRed,
            };
            btn.Click += (_, _) => _ctrl.JumpToReportTarget(captured);
            _debugTargetsPanel.Children.Add(btn);
        }

        _debugTickSlider.Maximum = Math.Max(0, _ctrl.PlaytestTicks.Count - 1);
        _debugTickSlider.Value = Math.Max(0, _ctrl.PlaytestCursorIndex);
        if (_ctrl.CurrentPlaytestTick is { } tick)
        {
            _debugTickSummary.Text = string.Create(CultureInfo.InvariantCulture,
                $"Entity: {tick.EntityGuid} | Tick {tick.Tick} ({_ctrl.PlaytestCursorIndex + 1}/{_ctrl.PlaytestTicks.Count}) | State: {tick.ActiveStateName} ({tick.NormalizedTime:P0}) | Taken: {tick.TransitionTakenId ?? "none"}");
            foreach (AnimSimEdgeEval edge in tick.EvaluatedEdges)
            {
                string tid = edge.TransitionId;
                bool sel = string.Equals(_ctrl.SelectedTransitionId, tid, StringComparison.Ordinal);
                var row = new Button
                {
                    Content = $"{tid}: {(edge.Won ? "WON" : edge.Reason)} | Exit={edge.ExitTimeMet} Cond={edge.ConditionsMet} | {edge.ActualValues}",
                    FontFamily = UiEditorTheme.MonoFont, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = sel ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                    Foreground = sel ? Brushes.White : (edge.Won ? Brushes.LimeGreen : UiEditorTheme.Ink),
                };
                row.Click += (_, _) => _ctrl.SelectTransition(tid);
                _debugEdgesPanel.Children.Add(row);
            }
        }
        else
        {
            _debugTickSummary.Text = "No recorded ticks available for the selected character.";
        }

        _debugDetailsText.Text = string.Create(CultureInfo.InvariantCulture,
            $"Mode: {_ctrl.Mode} (Read-Only)\nObserved Rev: r{_ctrl.ObservedRevision ?? 0}{staleTag}\nLive Draft Rev: r{_ctrl.Revision}\nCharacter: {_ctrl.SelectedPlaytestEntity ?? "none"}\nState: {_ctrl.SelectedStateId ?? "none"}\nTransition: {_ctrl.SelectedTransitionId ?? "none"}\nJump Reason: {_ctrl.LastJumpTarget?.Reason ?? "none"}");
    }

    private void RefreshControllerView()
    {
        AnimationControllerDocument? doc = _ctrl.Mode == AnimationEditorMode.PlaytestObserve && _ctrl.ObservedDocument is not null
            ? _ctrl.ObservedDocument
            : _ctrl.Document;
        string simState = string.IsNullOrEmpty(_ctrl.ActiveSimStateName)
            ? "Sim: idle"
            : string.Create(CultureInfo.InvariantCulture, $"Active: {_ctrl.ActiveSimStateName} ({_ctrl.ActiveSimNormalizedTime:P0})");
        _simReadoutText.Text = simState;

        string compileStatus = _ctrl.LastCompile.Ok
            ? $"Compiled OK ({_ctrl.Warnings.Count} warn)"
            : $"Compile Errors ({_ctrl.Errors.Count})";
        string dirtyMark = _ctrl.HasUnsavedChanges ? "*" : string.Empty;
        string saveInfo = _ctrl.LastSaveResult is { Ok: false } sr
            ? $" | Save ERR: {sr.Diagnostics.FirstOrDefault()?.Message}"
            : string.Empty;
        _statusText.Text = string.Create(CultureInfo.InvariantCulture,
            $"Controller: {doc?.DocumentId ?? "none"}{dirtyMark} | Mode: {_ctrl.Mode} | Rev r{doc?.Revision ?? _ctrl.Revision} | {compileStatus} | Preview #{_ctrl.PreviewSessionId} | Loopback: {(_ctrl.LoopbackServer is not null ? $"127.0.0.1:{_ctrl.LoopbackServer.Port}" : "off")}{saveInfo}");

        RebuildControllerParamsAndClips(doc);
        RedrawGraphCanvas(doc);
        RebuildControllerInspectorAndDiagnostics(doc);
    }

    private void RebuildControllerParamsAndClips(AnimationControllerDocument? doc)
    {
        _paramsPanel.Children.Clear();
        if (doc is not null)
        {
            foreach (AnimParameterDoc p in doc.Parameters)
            {
                string pName = p.Name;
                if (p.Kind == AnimParamKind.Bool)
                {
                    var cb = new CheckBox { Content = pName, IsChecked = _ctrl.SimInstance?.GetBool(pName) ?? p.DefaultBool };
                    cb.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ctrl.SetSimBool(pName, cb.IsChecked == true); };
                    _paramsPanel.Children.Add(cb);
                }
                else if (p.Kind == AnimParamKind.Trigger)
                {
                    var btn = new Button { Content = $"Fire {pName}", Height = 22, HorizontalAlignment = HorizontalAlignment.Stretch };
                    btn.Click += (_, _) => _ctrl.FireSimTrigger(pName);
                    _paramsPanel.Children.Add(btn);
                }
                else if (p.Kind == AnimParamKind.Float)
                {
                    float cur = _ctrl.SimInstance?.GetFloat(pName) ?? p.DefaultFloat;
                    var row = new StackPanel { Spacing = 2 };
                    row.Children.Add(new TextBlock { Text = $"{pName}: {cur:0.##} {p.Unit}", FontFamily = UiEditorTheme.MonoFont, FontSize = 11 });
                    var sl = new Slider { Minimum = 0.0, Maximum = 6.0, Value = cur };
                    sl.PropertyChanged += (_, e) => { if (!_syncingUi && e.Property == RangeBase.ValueProperty) _ctrl.SetSimFloat(pName, (float)sl.Value); };
                    row.Children.Add(sl);
                    _paramsPanel.Children.Add(row);
                }
                else
                {
                    int cur = _ctrl.SimInstance?.GetInt(pName) ?? p.DefaultInt;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    var minus = new Button { Content = "-", Width = 24, Height = 22 };
                    var plus = new Button { Content = "+", Width = 24, Height = 22 };
                    minus.Click += (_, _) => _ctrl.SetSimInt(pName, cur - 1);
                    plus.Click += (_, _) => _ctrl.SetSimInt(pName, cur + 1);
                    row.Children.Add(new TextBlock { Text = $"{pName}: {cur}", Width = 110, VerticalAlignment = VerticalAlignment.Center, FontFamily = UiEditorTheme.MonoFont, FontSize = 11 });
                    row.Children.Add(minus);
                    row.Children.Add(plus);
                    _paramsPanel.Children.Add(row);
                }
            }
        }

        _clipsPanel.Children.Clear();
        foreach (AnimationLibraryDocument lib in _ctrl.Libraries.Concat(_ws.Libraries).GroupBy(static l => l.SourceGuid).Select(static g => g.First()))
        {
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                AnimationLibraryClipDoc captured = clip;
                var btn = new Button
                {
                    Content = $"+ {clip.Name} ({clip.DurationSeconds:0.##}s)",
                    Height = 22, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                btn.Click += (_, _) => _ctrl.AddStateFromClip(captured);
                _clipsPanel.Children.Add(btn);
            }
        }
    }

    private void RedrawGraphCanvas(AnimationControllerDocument? doc)
    {
        _graphCanvas.Children.Clear();
        if (doc is null) return;
        const double nodeW = 156, nodeH = 62;

        // Draw directed transition edges first so state cards sit cleanly on top.
        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            if (!doc.States.Any(s => string.Equals(s.Id, t.ToStateId, StringComparison.Ordinal))) continue;
            var (tx, ty) = _ctrl.GetNodePosition(t.ToStateId);
            Point start = t.IsAnyState ? new Point(24, 24) : ToPoint(_ctrl.GetNodePosition(t.FromStateId), nodeW * 0.5, nodeH * 0.5);
            Point end = new Point(tx + nodeW * 0.5, ty + nodeH * 0.5);
            bool selected = string.Equals(_ctrl.SelectedTransitionId, t.Id, StringComparison.Ordinal);
            bool lastTaken = string.Equals(_ctrl.LastSimSnapshot?.TransitionTakenId, t.Id, StringComparison.Ordinal);
            _graphCanvas.Children.Add(new Line
            {
                StartPoint = start,
                EndPoint = end,
                Stroke = lastTaken ? Brushes.LimeGreen : (selected ? UiEditorTheme.Primary : Brushes.Gray),
                StrokeThickness = lastTaken || selected ? 2.5 : 1.5,
            });
            var badge = new TextBlock
            {
                Text = t.IsAnyState ? $"Any P{t.Priority}" : $"P{t.Priority}",
                FontFamily = UiEditorTheme.MonoFont,
                FontSize = 10,
                Foreground = lastTaken ? Brushes.LimeGreen : UiEditorTheme.Ink,
            };
            Canvas.SetLeft(badge, (start.X + end.X) * 0.5 - 12);
            Canvas.SetTop(badge, (start.Y + end.Y) * 0.5 - 8);
            _graphCanvas.Children.Add(badge);
        }

        // Draw draggable state cards.
        foreach (AnimStateDoc s in doc.States)
        {
            string stateId = s.Id;
            var (x, y) = _ctrl.GetNodePosition(stateId);
            bool isDefault = string.Equals(doc.DefaultStateId, stateId, StringComparison.Ordinal);
            bool isSelected = string.Equals(_ctrl.SelectedStateId, stateId, StringComparison.Ordinal);
            bool isSimActive = string.Equals(_ctrl.ActiveSimStateId, stateId, StringComparison.Ordinal);
            bool isLocked = doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.State && string.Equals(l.TargetId, stateId, StringComparison.Ordinal));

            var card = new Border
            {
                Width = nodeW, Height = nodeH, CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 5),
                Background = isSimActive ? Brushes.DarkSlateBlue : UiEditorTheme.ToolbarBg,
                BorderBrush = isSelected ? UiEditorTheme.Primary : (isDefault ? Brushes.Orange : UiEditorTheme.Line),
                BorderThickness = new Thickness(isSelected || isSimActive ? 2 : 1),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = (isDefault ? "* " : "") + s.Name + (isLocked ? " [L]" : ""),
                            FontWeight = FontWeight.SemiBold, FontSize = 12,
                        },
                        new TextBlock
                        {
                            Text = string.IsNullOrEmpty(s.ClipRef) ? s.ClipId : s.ClipRef,
                            FontFamily = UiEditorTheme.MonoFont, FontSize = 10, Opacity = 0.8,
                        },
                    },
                },
            };
            card.PointerPressed += (_, e) =>
            {
                _dragStartPointer = e.GetPosition(_graphCanvas);
                var (nx, ny) = _ctrl.GetNodePosition(stateId);
                _dragStartNodeX = nx;
                _dragStartNodeY = ny;
                _ctrl.BeginNodeDrag(stateId);
            };
            Canvas.SetLeft(card, x);
            Canvas.SetTop(card, y);
            _graphCanvas.Children.Add(card);
        }
    }

    private void RebuildControllerInspectorAndDiagnostics(AnimationControllerDocument? doc)
    {
        _orderedEdgesPanel.Children.Clear();
        _ctrlDiagPanel.Children.Clear();
        if (doc is null)
        {
            _ctrlInspectorText.Text = "Click 'New Idle/Walk/Run' or open a controller to edit states, transitions, and live simulation.";
            return;
        }

        string selStateId = _ctrl.SelectedStateId ?? doc.DefaultStateId;
        AnimStateDoc? st = doc.States.Find(s => string.Equals(s.Id, selStateId, StringComparison.Ordinal));
        if (st is not null)
        {
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.State && string.Equals(l.TargetId, st.Id, StringComparison.Ordinal));
            _ctrlInspectorText.Text = string.Create(CultureInfo.InvariantCulture,
                $"State: {st.Name} ({st.Id})\nClip: {st.ClipRef} [{st.ClipId}]\nLoop: {st.Loop}  Speed: {st.Speed:0.##}x\nLocked: {locked}\nSemanticHash: {doc.ComputeSemanticHash()[..12]}");

            var lockBtn = new Button { Content = locked ? "Unlock State" : "Lock State (Human)", Height = 22, FontSize = 10.5 };
            lockBtn.Click += (_, _) => _ctrl.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.State, TargetId = st.Id, Owner = "Human", Reason = "Protected in Editor" }, unlock: locked);
            _orderedEdgesPanel.Children.Add(lockBtn);

            if (st.MotionKind == AnimMotionKind.Blend1D && _ctrl.PreviewBlend1DAtValue(st.Id, _blendPreviewParam, _ctrl.ActiveSimNormalizedTime) is { } preview)
            {
                _orderedEdgesPanel.Children.Add(new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"1D Axis Preview ({_blendPreviewParam:0.##} m/s | EffDur {preview.EffectiveDurationSeconds:0.##}s)"),
                    FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(0, 6, 0, 2),
                });
                var axisSlider = new Slider { Minimum = 0.0, Maximum = 6.0, Value = _blendPreviewParam };
                axisSlider.PropertyChanged += (_, e) =>
                {
                    if (!_syncingUi && e.Property == RangeBase.ValueProperty)
                    {
                        _blendPreviewParam = (float)axisSlider.Value;
                        RefreshView();
                    }
                };
                _orderedEdgesPanel.Children.Add(axisSlider);
                foreach (AnimSimBlendWeight cw in preview.Children)
                {
                    _orderedEdgesPanel.Children.Add(new TextBlock
                    {
                        Text = string.Create(CultureInfo.InvariantCulture, $"  {cw.ClipName} @ {cw.Threshold:0.##} -> w={cw.Weight:0.##} (t={cw.SampleTimeSeconds:0.##}s)"),
                        FontFamily = UiEditorTheme.MonoFont, FontSize = 10.5,
                    });
                }
            }

            if (doc.BoneMasks.Count > 0 || doc.Sockets.Count > 0 || doc.OverlaySlot is not null)
            {
                _orderedEdgesPanel.Children.Add(new TextBlock
                {
                    Text = "UpperBody Mask, Slots & Sockets",
                    FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(0, 8, 0, 2),
                });
                var waveBtn = new Button { Content = "Test Wave Slot", Height = 22, FontSize = 10.5 };
                waveBtn.Click += (_, _) => _ctrl.TriggerSimOverlaySlot("Wave");
                var cancelSlotBtn = new Button { Content = "Cancel Slot", Height = 22, FontSize = 10.5 };
                cancelSlotBtn.Click += (_, _) => _ctrl.CancelSimOverlaySlot(0.08f);
                _orderedEdgesPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { waveBtn, cancelSlotBtn } });

                if (_ctrl.SimOverlayStatus is { } ovSt)
                {
                    _orderedEdgesPanel.Children.Add(new TextBlock
                    {
                        Text = string.Create(CultureInfo.InvariantCulture, $"Slot[{ovSt.SlotName}]: {(ovSt.Active ? $"{ovSt.ClipName} w={ovSt.Weight:0.##}" : $"Idle ({ovSt.LastReason})")}"),
                        FontFamily = UiEditorTheme.MonoFont, FontSize = 10,
                    });
                }

                if (doc.BoneMasks.Count > 0)
                {
                    string mId = doc.OverlaySlot?.MaskId is { Length: > 0 } sm ? sm : doc.BoneMasks[0].Id;
                    foreach (AnimMaskBoneWeightRow row in _ctrl.GetResolvedMaskBoneRows(mId))
                    {
                        string bone = row.BoneName;
                        float nextW = row.Weight > 0.5f ? 0.0f : 1.0f;
                        var boneBtn = new Button
                        {
                            Content = $"{new string(' ', row.Depth * 2)}{row.BoneName} [{row.Weight:0.#}]",
                            Height = 20, FontSize = 10, Padding = new Thickness(4, 0),
                            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                            Background = row.Weight > 0.01f ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                            Foreground = row.Weight > 0.01f ? Brushes.White : UiEditorTheme.Ink,
                        };
                        boneBtn.Click += (_, _) => _ctrl.ToggleBoneMaskWeight(mId, bone, nextW);
                        _orderedEdgesPanel.Children.Add(boneBtn);
                    }
                }

                foreach (AnimBoneSocketDoc sk in doc.Sockets)
                {
                    if (_ctrl.PreviewSocketPose(sk.Id) is { } sp)
                    {
                        _orderedEdgesPanel.Children.Add(new TextBlock
                        {
                            Text = string.Create(CultureInfo.InvariantCulture, $"Socket {sp.SocketName} ({sp.BoneName}): ({sp.WorldPosition[0]:0.##}, {sp.WorldPosition[1]:0.##}, {sp.WorldPosition[2]:0.##})"),
                            FontFamily = UiEditorTheme.MonoFont, FontSize = 10,
                        });
                    }
                }
            }

            foreach (var (t, defIdx, isAny) in _ctrl.GetOrderedTransitions(st.Id))
            {
                string tid = t.Id;
                AnimSimEdgeEval? edgeEval = _ctrl.ExplainTransitionAtCurrentTick(tid);
                string suffix = edgeEval is null ? string.Empty : (edgeEval.Won ? " [WON]" : $" [{edgeEval.Reason}]");
                var rowBtn = new Button
                {
                    Content = $"{(isAny ? "[Any]" : "[State]")} P{t.Priority} #{defIdx}: -> {t.ToStateId} (blend {t.BlendDurationSeconds:0.##}s){suffix}",
                    FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                rowBtn.Click += (_, _) => _ctrl.SelectTransition(tid);
                _orderedEdgesPanel.Children.Add(rowBtn);
            }

            if (!string.IsNullOrEmpty(_ctrl.SelectedTransitionId) && _ctrl.ExplainTransitionAtCurrentTick(_ctrl.SelectedTransitionId) is { } selEval)
            {
                _orderedEdgesPanel.Children.Add(new TextBlock
                {
                    Text = $"Edge {_ctrl.SelectedTransitionId}: {(selEval.Won ? "WON" : selEval.Reason)} | ExitMet={selEval.ExitTimeMet} CondMet={selEval.ConditionsMet} | {selEval.ActualValues}",
                    FontFamily = UiEditorTheme.MonoFont, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 2),
                });
            }

            if (_ctrl.Mode == AnimationEditorMode.PlaytestObserve && _ctrl.PlaytestTicks.Count > 0)
            {
                string staleTag = _ctrl.ObservedSnapshotStale ? " [STALE vs live rev]" : string.Empty;
                _orderedEdgesPanel.Children.Add(new TextBlock
                {
                    Text = $"Playtest Observe (Read-Only, rev {_ctrl.ObservedRevision ?? 0}{staleTag}) | Tick {_ctrl.CurrentPlaytestTick?.Tick ?? 0} ({_ctrl.PlaytestCursorIndex + 1}/{_ctrl.PlaytestTicks.Count})",
                    FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(0, 6, 0, 2),
                });
                var ptSlider = new Slider { Minimum = 0, Maximum = Math.Max(0, _ctrl.PlaytestTicks.Count - 1), Value = Math.Max(0, _ctrl.PlaytestCursorIndex) };
                ptSlider.PropertyChanged += (_, e) => { if (!_syncingUi && e.Property == RangeBase.ValueProperty) _ctrl.ScrubPlaytestTick((int)Math.Round(ptSlider.Value)); };
                _orderedEdgesPanel.Children.Add(ptSlider);
                var exitPtBtn = new Button { Content = "Exit Playtest Observe", Height = 22, FontSize = 10.5 };
                exitPtBtn.Click += (_, _) => _ctrl.ExitPlaytestObservation();
                _orderedEdgesPanel.Children.Add(exitPtBtn);
            }
        }

        if (_ctrl.LastSaveResult is { Ok: false } saveErr)
        {
            foreach (AnimDiagnostic d in saveErr.Diagnostics)
            {
                _ctrlDiagPanel.Children.Add(new TextBlock
                {
                    Text = $"[SAVE ERR] {d.Code}: {d.Message}", FontSize = 10.5, Foreground = Brushes.OrangeRed,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
        if (_ctrl.LastCommitResult is { Ok: false } commitErr)
        {
            foreach (AnimDiagnostic d in commitErr.Diagnostics)
            {
                _ctrlDiagPanel.Children.Add(new TextBlock
                {
                    Text = $"[EDIT ERR] {d.Code}: {d.Message}", FontSize = 10.5, Foreground = Brushes.OrangeRed,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
        foreach (AnimDiagnostic err in _ctrl.Errors)
        {
            AnimDiagnostic captured = err;
            var btn = new Button
            {
                Content = $"[ERR] {err.ObjectId}.{err.Field}: {err.Message}", FontSize = 10.5, Foreground = Brushes.OrangeRed,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            btn.Click += (_, _) => _ctrl.JumpToDiagnostic(captured);
            _ctrlDiagPanel.Children.Add(btn);
        }
        foreach (AnimDiagnostic warn in _ctrl.Warnings)
        {
            AnimDiagnostic captured = warn;
            var btn = new Button
            {
                Content = $"[WARN] {warn.ObjectId}.{warn.Field}: {warn.Message}", FontSize = 10.5, Foreground = Brushes.Gold,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            btn.Click += (_, _) => _ctrl.JumpToDiagnostic(captured);
            _ctrlDiagPanel.Children.Add(btn);
        }
    }

    private void RebuildSlices()
    {
        _slicesPanel.Children.Clear();
        if (_ws.Document is not { } doc) return;
        var fullBtn = new Button
        {
            Content = $"Full Clip [0.00s - {doc.SourceDurationSeconds:F2}s]",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = _ws.ActiveSliceId is null ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
        };
        fullBtn.Click += (_, _) => _ws.SelectSlice(null);
        _slicesPanel.Children.Add(fullBtn);

        foreach (AnimClipSliceDoc sl in doc.Slices)
        {
            string id = sl.Id;
            var btn = new Button
            {
                Content = $"{sl.Name} [{sl.StartSeconds:F2}s - {sl.EndSeconds:F2}s]",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = string.Equals(_ws.ActiveSliceId, id, StringComparison.Ordinal) ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
            };
            btn.Click += (_, _) => _ws.SelectSlice(id);
            _slicesPanel.Children.Add(btn);
        }
    }

    private void RebuildTracks()
    {
        _tracksPanel.Children.Clear();
        if (_ws.Document is not { } doc) return;
        var tracks = doc.Events.Select(static e => e.TrackName)
            .Concat(doc.Locks.Where(static l => l.TargetKind == AnimClipLockTargetKind.EventTrack && l.TrackName is not null).Select(static l => l.TrackName!))
            .Distinct(StringComparer.Ordinal).OrderBy(static t => t, StringComparer.Ordinal).ToList();
        if (tracks.Count == 0) tracks.Add("default");

        HashSet<string> highlighted = _ws.CurrentFrame?.HighlightedEvents.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal) ?? new();
        foreach (string track in tracks)
        {
            string tName = track;
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, tName, StringComparison.Ordinal));
            var lockBtn = new Button { Content = locked ? "Locked" : "Unlock", Height = 22, FontSize = 10, Padding = new Thickness(6, 0) };
            lockBtn.Click += (_, _) => _ws.SetTrackLocked(tName, !locked);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new TextBlock { Text = tName, Width = 84, FontFamily = UiEditorTheme.MonoFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(lockBtn);
            foreach (AnimClipEventDoc ev in doc.Events.Where(e => string.Equals(e.TrackName, tName, StringComparison.Ordinal)).OrderBy(static e => e.TimeSeconds))
            {
                string evId = ev.Id;
                var chip = new Button
                {
                    Content = $"{ev.Name} ({ev.TimeSeconds:F2}s)", Height = 22, FontSize = 10, Padding = new Thickness(6, 0),
                    Background = highlighted.Contains(evId) ? UiEditorTheme.Primary : UiEditorTheme.InsetBg,
                };
                chip.Click += (_, _) => _ws.ScrubToSeconds(ev.TimeSeconds);
                row.Children.Add(chip);
            }
            _tracksPanel.Children.Add(row);
        }
    }

    private void RebuildInspectorAndDiagnostics()
    {
        if (_ws.Document is { } doc)
        {
            _inspectorText.Text = string.Create(CultureInfo.InvariantCulture,
                $"ClipId: {doc.ClipId}\nDuration: {doc.SourceDurationSeconds:F3}s\nPreviewFPS: {doc.PreviewFps:0.#}\nSlices: {doc.Slices.Count}\nEvents: {doc.Events.Count}\nLocks: {doc.Locks.Count}\nSelected: {_ws.SelectedObjectId ?? "none"}");
        }
        else
        {
            _inspectorText.Text = "Open a clip from an AnimationLibrary to inspect slices, events, and diagnostics.";
        }

        _diagnosticsPanel.Children.Clear();
        for (int i = 0; i < _ws.Diagnostics.Count; ++i)
        {
            int idx = i;
            AnimDiagnostic d = _ws.Diagnostics[i];
            var btn = new Button
            {
                Content = $"[{d.Code}] {d.Message}", FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            btn.Click += (_, _) => _ws.SelectDiagnostic(idx);
            _diagnosticsPanel.Children.Add(btn);
        }
    }

    private void RedrawPreviewCanvas()
    {
        _previewCanvas.Children.Clear();
        double w = _previewCanvas.Bounds.Width > 10 ? _previewCanvas.Bounds.Width : 640;
        double h = _previewCanvas.Bounds.Height > 10 ? _previewCanvas.Bounds.Height : 320;
        double cx = w * 0.5, cy = h * 0.72, scale = 90.0;

        if (_ws.ShowRootTrajectory && _ws.LatestRootTrajectory.Count >= 2)
        {
            var poly = new Polyline { Stroke = Brushes.Orange, StrokeThickness = 2 };
            foreach (float[] p in _ws.LatestRootTrajectory)
                poly.Points.Add(new Point(cx + p[0] * scale, cy - p[1] * scale));
            _previewCanvas.Children.Add(poly);
        }

        if (_ws.ShowSkeletonOverlay && _ws.LatestJointPositions.Count > 0)
        {
            for (int j = 0; j < _ws.LatestJointPositions.Count; ++j)
            {
                float[] pos = _ws.LatestJointPositions[j];
                double x = cx + pos[0] * scale, y = cy - pos[1] * scale;
                int parent = j < _ws.LatestJointParents.Count ? _ws.LatestJointParents[j] : -1;
                if (parent >= 0 && parent < _ws.LatestJointPositions.Count)
                {
                    float[] pp = _ws.LatestJointPositions[parent];
                    _previewCanvas.Children.Add(new Line
                    {
                        StartPoint = new Point(cx + pp[0] * scale, cy - pp[1] * scale),
                        EndPoint = new Point(x, y), Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2,
                    });
                }
                var dot = new Ellipse { Width = 6, Height = 6, Fill = Brushes.White };
                Canvas.SetLeft(dot, x - 3);
                Canvas.SetTop(dot, y - 3);
                _previewCanvas.Children.Add(dot);
            }
        }

        if (_ws.LatestSocketPoses.Count > 0)
        {
            foreach (AnimSocketPreviewPose sp in _ws.LatestSocketPoses)
            {
                double sx = cx + sp.WorldPosition[0] * scale;
                double sy = cy - sp.WorldPosition[1] * scale;
                var marker = new Ellipse { Width = 10, Height = 10, Fill = Brushes.Gold, Stroke = Brushes.OrangeRed, StrokeThickness = 1.5 };
                Canvas.SetLeft(marker, sx - 5);
                Canvas.SetTop(marker, sy - 5);
                _previewCanvas.Children.Add(marker);

                string propSuffix = string.IsNullOrWhiteSpace(sp.PreviewPropName) ? string.Empty : $" [{sp.PreviewPropName}]";
                var lbl = new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"{sp.SocketName}{propSuffix} ({sp.WorldPosition[0]:0.##},{sp.WorldPosition[1]:0.##})"),
                    FontFamily = UiEditorTheme.MonoFont, FontSize = 10, Foreground = Brushes.Gold,
                };
                Canvas.SetLeft(lbl, sx + 8);
                Canvas.SetTop(lbl, sy - 7);
                _previewCanvas.Children.Add(lbl);
            }
        }
    }

    private async Task LoadLibraryFileAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Animation Library (.animlib.json)",
            AllowMultiple = false,
        });
        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        AnimationLibraryDocument? lib = _ws.LoadLibraryFile(path);
        if (lib is not null) _ctrl.AddOrReplaceLibrary(lib);
    }

    private async Task ImportVerificationReportAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Animation Verification Report (.json)",
            AllowMultiple = false,
        });
        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_ctrl.ImportVerificationReportFile(path))
            SwitchTab(AnimationWorkspaceTab.Debug);
    }

    private async Task<bool> SaveControllerAsync()
    {
        if (_ctrl.Document is null) return false;
        if (!string.IsNullOrWhiteSpace(_ctrl.FilePath))
        {
            AnimSaveResult res = _ctrl.Save();
            _statusText.Text = res.Ok ? $"Saved {res.Path} (r{res.SavedRevision})" : $"Save failed: {res.Diagnostics.FirstOrDefault()?.Message}";
            return res.Ok;
        }
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Animation Controller",
            SuggestedFileName = (_ctrl.DocumentId ?? "controller") + ".animcontroller.json",
        });
        string? chosen = file?.TryGetLocalPath();
        AnimSaveResult saveRes = _ctrl.SaveOrSaveAs(() => chosen);
        _statusText.Text = saveRes.Ok ? $"Saved {saveRes.Path} (r{saveRes.SavedRevision})" : $"Save failed: {saveRes.Diagnostics.FirstOrDefault()?.Message}";
        return saveRes.Ok;
    }

    private async Task CreateTemplateWithDirtyGuardAsync(Action createAction)
    {
        if (_ctrl.Mode == AnimationEditorMode.PlaytestObserve)
        {
            _ctrl.TryExecuteWithDirtyGuard(() => AnimDirtyDraftAction.Cancel, null, createAction, out _);
            return;
        }
        if (_ctrl.HasUnsavedChanges)
        {
            AnimDirtyDraftAction choice = await ShowDirtyDraftDialogAsync("Unsaved Controller Draft",
                $"'{_ctrl.DocumentId}' has unsaved changes. Save before creating a new template?");
            if (choice == AnimDirtyDraftAction.Cancel) return;
            if (choice == AnimDirtyDraftAction.SaveAndContinue && !await SaveControllerAsync()) return;
        }
        createAction();
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseWithoutPrompt || !_ctrl.HasUnsavedChanges) return;
        e.Cancel = true;
        AnimDirtyDraftAction choice = await ShowDirtyDraftDialogAsync("Unsaved Controller Draft",
            $"'{_ctrl.DocumentId}' has unsaved changes. Save before closing?");
        if (choice == AnimDirtyDraftAction.Cancel) return;
        if (choice == AnimDirtyDraftAction.SaveAndContinue && !await SaveControllerAsync()) return;
        _allowCloseWithoutPrompt = true;
        Close();
    }

    private async Task<AnimDirtyDraftAction> ShowDirtyDraftDialogAsync(string title, string message)
    {
        var result = AnimDirtyDraftAction.Cancel;
        var dlg = new Window
        {
            Title = title, Width = 420, Height = 150, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.AppBg, Foreground = UiEditorTheme.Ink,
        };
        var saveBtn = new Button { Content = "Save", Width = 84, Height = 28 };
        var discardBtn = new Button { Content = "Discard", Width = 84, Height = 28 };
        var cancelBtn = new Button { Content = "Cancel", Width = 84, Height = 28 };
        saveBtn.Click += (_, _) => { result = AnimDirtyDraftAction.SaveAndContinue; dlg.Close(); };
        discardBtn.Click += (_, _) => { result = AnimDirtyDraftAction.DiscardAndContinue; dlg.Close(); };
        cancelBtn.Click += (_, _) => { result = AnimDirtyDraftAction.Cancel; dlg.Close(); };
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
                    Children = { saveBtn, discardBtn, cancelBtn },
                },
            },
        };
        await dlg.ShowDialog(this);
        return result;
    }

    private static Point ToPoint((float X, float Y) p, double ox, double oy) => new(p.X + ox, p.Y + oy);
    private static Control DockTop(Control c) { DockPanel.SetDock(c, Dock.Top); return c; }
    private static Control PlaceRow(Control c, int row) { Grid.SetRow(c, row); return c; }
}
