using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Atlantis.Editor.AnimationEditor;

// Studio Avalonia Animation Editor shell hosting Clip, Controller, and Debug workspaces (Spec 0297 R2–R5).
public sealed class AnimationEditorWindow : Window
{
    private readonly AnimationEditorWorkspaceModel _ws;
    private readonly AnimationControllerWorkspaceModel _ctrl;
    private readonly DispatcherTimer _playTimer;

    // Header chrome.
    private readonly StackPanel _docTabsStrip = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _loopbackPill;
    private readonly Border _loopbackDot = new() { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _loopbackText = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, VerticalAlignment = VerticalAlignment.Center };

    // Segmented mode switcher & mode-aware toolbar groups.
    private readonly Button _segClipBtn;
    private readonly Button _segCtrlBtn;
    private readonly Button _segDebugBtn;
    private readonly StackPanel _clipToolbarGroup = new() { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _ctrlToolbarGroup = new() { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly StackPanel _debugToolbarGroup = new() { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly Button _undoBtn;
    private readonly Button _redoBtn;
    private readonly Button _clipApplyBtn;
    private readonly Button _saveBtn;
    private readonly Button _saveAsBtn;

    // Clip workspace controls.
    private readonly Grid _clipWorkspace = new() { ColumnDefinitions = new ColumnDefinitions("268,4,*,4,328") };
    private readonly Button _playBtn;
    private readonly TextBlock _playBtnLabel = new() { Text = "Play", FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _loopToggle;
    private readonly ToggleButton _bindPoseToggle;
    private readonly ToggleButton _skeletonToggle;
    private readonly ToggleButton _rootTrajToggle;
    private readonly ToggleButton _socketsToggle;
    private readonly ComboBox _speedCombo = AnimEditorTheme.MakeCompactCombo(new[] { "0.25x", "0.5x", "1x", "2x" }, 2, 70);
    private readonly ComboBox _fpsCombo = AnimEditorTheme.MakeCompactCombo(new[] { "24 fps", "30 fps", "60 fps" }, 1, 88);
    private readonly TextBlock _clipReadoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11.5, Foreground = UiEditorTheme.CyanText, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _clipSearchBox;
    private readonly StackPanel _projectClipsPanel = new() { Spacing = 4 };
    private readonly StackPanel _slicesPanel = new() { Spacing = 4 };
    private readonly AnimViewportControl _clipViewport = new(compact: false);
    private readonly AnimTimelinePanel _timelinePanel;
    private readonly StackPanel _clipInspectorCards = new() { Spacing = 10 };

    // Controller workspace controls.
    private readonly Grid _ctrlWorkspace = new() { ColumnDefinitions = new ColumnDefinitions("268,4,*,4,336"), IsVisible = false };
    private readonly TextBlock _simReadoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11.5, Foreground = UiEditorTheme.SuccessText, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _ctrlLeftCards = new() { Spacing = 10 };
    private readonly AnimControllerGraphCanvas _ctrlGraphCanvas;
    private readonly Button _subInspectorBtn;
    private readonly Button _subMasksBtn;
    private readonly Button _subSocketsBtn;
    private readonly StackPanel _ctrlRightCards = new() { Spacing = 10 };
    private int _ctrlSubTab;
    private float _blendPreviewParam = 3.0f;

    // Debug workspace controls.
    private readonly AnimDebugPanel _debugWorkspace;
    private readonly TextBlock _debugReadoutText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11.5, Foreground = UiEditorTheme.ComponentText, VerticalAlignment = VerticalAlignment.Center };

    // Studio status bar.
    private readonly TextBlock _sbLeft = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sbCenter = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _sbRight = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };

    private bool _syncingUi;
    private bool _allowCloseWithoutPrompt;
    private string? _lastSaveBanner;

    public AnimationEditorWindow(
        AnimationEditorWorkspaceModel workspace,
        AnimationControllerWorkspaceModel? controllerWorkspace = null,
        bool suppressClosePrompt = false)
    {
        _ws = workspace;
        _ctrl = controllerWorkspace ?? new AnimationControllerWorkspaceModel();
        _allowCloseWithoutPrompt = suppressClosePrompt;
        _ws.PreviewSocketsProvider ??= () => (IReadOnlyList<AnimBoneSocketDoc>?)_ctrl.Document?.Sockets ?? Array.Empty<AnimBoneSocketDoc>();

        Title = "Atlantis Animation Editor";
        Width = 1380;
        Height = 860;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        // Loopback pill.
        var loopRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        loopRow.Children.Add(_loopbackDot);
        loopRow.Children.Add(_loopbackText);
        _loopbackPill = new Border
        {
            Height = 24,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = loopRow,
        };

        // Mode switcher segments.
        _segClipBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconFilm, "Clip", () => SwitchTab(AnimationWorkspaceTab.Clip));
        _segCtrlBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconGraph, "Controller", () => SwitchTab(AnimationWorkspaceTab.Controller));
        _segDebugBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconDebug, "Debug", () => SwitchTab(AnimationWorkspaceTab.Debug));

        // Common right-toolbar Undo / Redo / Apply (Clip) / Save / Save As controls (Spec 0300 R4).
        _undoBtn = AnimEditorTheme.MakeIconButton(UiEditorTheme.IconUndo, "Undo (Ctrl+Z)", ExecuteUndo);
        _redoBtn = AnimEditorTheme.MakeIconButton(UiEditorTheme.IconRedo, "Redo (Ctrl+Y)", ExecuteRedo);
        _clipApplyBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconCheck, "Apply", () =>
        {
            if (_ws.TryApplyPublish(out _))
                _lastSaveBanner = $"Applied {_ws.Document?.ClipName ?? "clip"} (in-session)";
            RefreshView();
        });
        ToolTip.SetTip(_clipApplyBtn, "Push valid Clip metadata to in-session Controller preview without writing disk");
        _saveBtn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconSave, "Save", async () => await ExecuteSaveAsync(saveAs: false), primary: true);
        ToolTip.SetTip(_saveBtn, "Save active Clip (.clipmeta.json) or Controller atomically (Ctrl+S)");
        _saveAsBtn = AnimEditorTheme.MakeToolButton(null, "Save As…", async () => await ExecuteSaveAsync(saveAs: true));

        // Clip transport controls.
        var playRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        playRow.Children.Add(UiEditorTheme.CreateIcon(UiEditorTheme.IconPlay, UiEditorTheme.SuccessText, 11.5, filled: true));
        playRow.Children.Add(_playBtnLabel);
        _playBtn = new Button
        {
            Content = playRow,
            Height = 27,
            MinHeight = 27,
            Padding = new Thickness(10, 0),
            Background = UiEditorTheme.SuccessSoft,
            BorderBrush = UiEditorTheme.SuccessBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _playBtn.Click += (_, _) => _ws.TogglePlay();

        _loopToggle = AnimEditorTheme.MakeOverlayToggle("Loop", _ws.Loop, v => { if (!_syncingUi) _ws.SetLoop(v); }, AnimEditorTheme.IconLoop);
        _bindPoseToggle = AnimEditorTheme.MakeOverlayToggle("Bind", _ws.ShowBindPose, v => { if (!_syncingUi) _ws.SetShowBindPose(v); });
        _skeletonToggle = AnimEditorTheme.MakeOverlayToggle("Skeleton", _ws.ShowSkeletonOverlay, v => { if (!_syncingUi) _ws.SetShowSkeletonOverlay(v); }, AnimEditorTheme.IconBone);
        _rootTrajToggle = AnimEditorTheme.MakeOverlayToggle("Root", _ws.ShowRootTrajectory, v => { if (!_syncingUi) _ws.SetShowRootTrajectory(v); }, AnimEditorTheme.IconTrajectory);
        _socketsToggle = AnimEditorTheme.MakeOverlayToggle("Sockets", _ws.ShowSockets, v => { if (!_syncingUi) _ws.SetShowSockets(v); }, AnimEditorTheme.IconSocket);

        _clipSearchBox = new TextBox
        {
            PlaceholderText = "Filter clips...",
            Height = 26,
            MinHeight = 26,
            FontSize = 11.5,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 3),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _clipSearchBox.TextChanged += (_, _) => { if (!_syncingUi) _ws.SetClipSearchFilter(_clipSearchBox.Text); };

        _timelinePanel = new AnimTimelinePanel(_ws);
        _ctrlGraphCanvas = new AnimControllerGraphCanvas(_ctrl, readOnly: false, showLivePip: true);
        _debugWorkspace = new AnimDebugPanel(_ctrl, () => SwitchTab(AnimationWorkspaceTab.Controller)) { IsVisible = false };

        _subInspectorBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconSliders, "Inspector", () => SetControllerSubTab(0));
        _subMasksBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconLayers, "Masks & Slot", () => SetControllerSubTab(1));
        _subSocketsBtn = AnimEditorTheme.MakeSegmentButton(AnimEditorTheme.IconSocket, "Sockets", () => SetControllerSubTab(2));

        BuildClipToolbar();
        BuildControllerToolbar();
        BuildDebugToolbar();
        BuildClipWorkspace();
        BuildControllerWorkspace();

        var shell = new Grid { RowDefinitions = new RowDefinitions("38,42,*,24") };
        Control header = BuildStudioHeader();
        Grid.SetRow(header, 0);
        shell.Children.Add(header);

        Control toolbar = BuildStudioToolbar();
        Grid.SetRow(toolbar, 1);
        shell.Children.Add(toolbar);

        var bodyHost = new Grid();
        bodyHost.Children.Add(_clipWorkspace);
        bodyHost.Children.Add(_ctrlWorkspace);
        bodyHost.Children.Add(_debugWorkspace);
        Grid.SetRow(bodyHost, 2);
        shell.Children.Add(bodyHost);

        Control statusBar = BuildStatusBar();
        Grid.SetRow(statusBar, 3);
        shell.Children.Add(statusBar);

        Content = shell;

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16.6) };
        _playTimer.Tick += (_, _) =>
        {
            if (_ws.ActiveTab == AnimationWorkspaceTab.Clip && _ws.IsPlaying)
                _ws.AdvancePlayback(1.0f / 60.0f);
        };
        _playTimer.Start();

        KeyDown += OnShortcutKeyDown;
        Closing += OnWindowClosing;
        _ws.ClipApplied += OnClipAppliedToController;
        _ws.StateChanged += OnModelStateChanged;
        _ctrl.StateChanged += OnModelStateChanged;
        Closed += (_, _) =>
        {
            _playTimer.Stop();
            _ws.ClipApplied -= OnClipAppliedToController;
            _ws.StateChanged -= OnModelStateChanged;
            _ctrl.StateChanged -= OnModelStateChanged;
        };

        RefreshView();
    }

    public AnimationEditorWorkspaceModel ClipWorkspace => _ws;
    public AnimationControllerWorkspaceModel ControllerWorkspace => _ctrl;

    public void SwitchTab(AnimationWorkspaceTab tab)
    {
        _ws.ActiveTab = tab;
        RefreshView();
    }

    private void SetControllerSubTab(int index)
    {
        _ctrlSubTab = index;
        RefreshView();
    }

    private void OnModelStateChanged() => Dispatcher.UIThread.Post(RefreshView);

    private void OnClipAppliedToController(AnimationClipMetadataDocument appliedClip) =>
        _ctrl.AddOrReplaceClipMetadata(appliedClip);

    private Control BuildStudioHeader()
    {
        var brandMark = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromUInt32(0xFF2867EB), 0), new GradientStop(Color.FromUInt32(0xFF38BDF8), 1) },
            },
            Child = UiEditorTheme.CreateIcon(AnimEditorTheme.IconFilm, Brushes.White, 11),
        };
        var brandRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                brandMark,
                new TextBlock { Text = "Atlantis Animation Editor", FontWeight = FontWeight.Bold, FontSize = 12.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var brandBorder = new Border
        {
            Padding = new Thickness(0, 0, 12, 0),
            Margin = new Thickness(0, 0, 10, 0),
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = brandRow,
        };

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(brandBorder, Dock.Left);
        DockPanel.SetDock(_loopbackPill, Dock.Right);
        dock.Children.Add(brandBorder);
        dock.Children.Add(_loopbackPill);
        dock.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _docTabsStrip,
        });

        return new Border
        {
            Background = UiEditorTheme.TitleBarBg,
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0, 10, 0),
            Child = dock,
        };
    }

    private Control BuildStudioToolbar()
    {
        var leftGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                AnimEditorTheme.WrapSegmented(_segClipBtn, _segCtrlBtn, _segDebugBtn),
                UiEditorTheme.CreateSeparatorV(),
            },
        };

        var centerHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _clipToolbarGroup, _ctrlToolbarGroup, _debugToolbarGroup },
        };

        var rightGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _undoBtn, _redoBtn, UiEditorTheme.CreateSeparatorV(), _clipApplyBtn, _saveBtn, _saveAsBtn },
        };

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(leftGroup, Dock.Left);
        DockPanel.SetDock(rightGroup, Dock.Right);
        dock.Children.Add(leftGroup);
        dock.Children.Add(rightGroup);
        dock.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = centerHost,
        });

        return new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0),
            Child = dock,
        };
    }

    private void BuildClipToolbar()
    {
        var loadBtn = AnimEditorTheme.MakeGhostButton(UiEditorTheme.IconFolder, "Library…", async () => await LoadLibraryFileAsync(), "Load .animlib.json");
        var stepBack = AnimEditorTheme.MakeIconButton(AnimEditorTheme.IconStepBack, "Step Back -1 frame (,)", () => _ws.StepFrame(-1));
        var stepFwd = AnimEditorTheme.MakeIconButton(AnimEditorTheme.IconStepFwd, "Step Forward +1 frame (.)", () => _ws.StepFrame(1));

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

        var readoutChip = new Border
        {
            Height = 27,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _clipReadoutText,
        };

        foreach (Control c in new Control[]
                 {
                     loadBtn, UiEditorTheme.CreateSeparatorV(),
                     _playBtn, stepBack, stepFwd, _speedCombo, _loopToggle, _fpsCombo,
                     UiEditorTheme.CreateSeparatorV(),
                     _bindPoseToggle, _skeletonToggle, _rootTrajToggle, _socketsToggle,
                     UiEditorTheme.CreateSeparatorV(), readoutChip,
                 })
        {
            _clipToolbarGroup.Children.Add(c);
        }
    }

    private void BuildControllerToolbar()
    {
        var resetBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconResetCam, "Reset Sim", () => _ctrl.ResetSimulation());
        var step1Btn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconStepFwd, "Step 1/60s", () => _ctrl.StepSimulation(1.0f / 60.0f));
        var step15Btn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, "+0.25s", () => { for (int i = 0; i < 15; ++i) _ctrl.StepSimulation(1.0f / 60.0f); }, filledIcon: true);
        var compileBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconCheck, "Compile", () => _ctrl.Compile());

        var simChip = new Border
        {
            Height = 27,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _simReadoutText,
        };

        foreach (Control c in new Control[] { resetBtn, step1Btn, step15Btn, UiEditorTheme.CreateSeparatorV(), compileBtn, UiEditorTheme.CreateSeparatorV(), simChip })
            _ctrlToolbarGroup.Children.Add(c);
    }

    private void BuildDebugToolbar()
    {
        var importBtn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconFolder, "Import Report…", async () => await ImportVerificationReportAsync());
        var runBtn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, "Run Local Verify", () => _ctrl.RunLocalVerification(), primary: true, filledIcon: true);
        var debugChip = new Border
        {
            Height = 27,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _debugReadoutText,
        };
        foreach (Control c in new Control[] { importBtn, runBtn, UiEditorTheme.CreateSeparatorV(), debugChip })
            _debugToolbarGroup.Children.Add(c);
    }

    private void BuildClipWorkspace()
    {
        // Left dock: Searchable Clip Library & Non-Destructive Slices.
        var addSliceBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "Slice", () =>
        {
            if (_ws.Document is not { } d || d.SourceDurationSeconds <= 0.05f) return;
            int idx = d.Slices.Count + 1;
            _ws.AddSlice(new AnimClipSliceDoc
            {
                Id = $"slice_{idx}",
                Name = $"Slice {idx}",
                StartSeconds = 0.0f,
                EndSeconds = MathF.Max(0.05f, d.SourceDurationSeconds * 0.5f),
                Loop = true,
            });
        }, height: 22);

        var leftScrollBody = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                UiEditorTheme.CreateCard("CLIP LIBRARY", null, null, new StackPanel { Spacing = 6, Children = { _clipSearchBox, _projectClipsPanel } }),
                UiEditorTheme.CreateCard("NON-DESTRUCTIVE SLICES", null, null, new StackPanel { Spacing = 6, Children = { addSliceBtn, _slicesPanel } }),
            },
        };
        var leftDock = new DockPanel { Background = UiEditorTheme.DockBg };
        var leftHead = UiEditorTheme.CreatePaneHeader("CLIP ASSETS");
        DockPanel.SetDock(leftHead, Dock.Top);
        leftDock.Children.Add(leftHead);
        leftDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = leftScrollBody });

        var leftWrap = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = leftDock };
        Grid.SetColumn(leftWrap, 0);
        _clipWorkspace.Children.Add(leftWrap);

        var splitL = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitL, 1);
        _clipWorkspace.Children.Add(splitL);

        // Center: 3D FK Viewport + GridSplitter + Multi-Track Timeline.
        var centerGrid = new Grid { RowDefinitions = new RowDefinitions("*,4,236") };
        Grid.SetRow(_clipViewport, 0);
        centerGrid.Children.Add(_clipViewport);

        var splitH = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(splitH, 1);
        centerGrid.Children.Add(splitH);

        Grid.SetRow(_timelinePanel, 2);
        centerGrid.Children.Add(_timelinePanel);

        Grid.SetColumn(centerGrid, 2);
        _clipWorkspace.Children.Add(centerGrid);

        var splitR = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitR, 3);
        _clipWorkspace.Children.Add(splitR);

        // Right dock: Grouped Card Inspector (Selected Event, Sampling, Diagnostics).
        var rightDock = new DockPanel { Background = UiEditorTheme.DockBg };
        var rightHead = UiEditorTheme.CreatePaneHeader("CLIP INSPECTOR");
        DockPanel.SetDock(rightHead, Dock.Top);
        rightDock.Children.Add(rightHead);
        rightDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = _clipInspectorCards });

        var rightWrap = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Child = rightDock };
        Grid.SetColumn(rightWrap, 4);
        _clipWorkspace.Children.Add(rightWrap);
    }

    private void BuildControllerWorkspace()
    {
        // Left dock: Templates, Live Parameters (Sim), Library Clips (+ State).
        var leftDock = new DockPanel { Background = UiEditorTheme.DockBg };
        var leftHead = UiEditorTheme.CreatePaneHeader("CONTROLLER & SIM");
        DockPanel.SetDock(leftHead, Dock.Top);
        leftDock.Children.Add(leftHead);
        leftDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = _ctrlLeftCards });

        var leftWrap = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = leftDock };
        Grid.SetColumn(leftWrap, 0);
        _ctrlWorkspace.Children.Add(leftWrap);

        var splitL = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitL, 1);
        _ctrlWorkspace.Children.Add(splitL);

        // Center: Dot-Grid Bezier Graph Canvas + Live Pose PiP.
        Grid.SetColumn(_ctrlGraphCanvas, 2);
        _ctrlWorkspace.Children.Add(_ctrlGraphCanvas);

        var splitR = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitR, 3);
        _ctrlWorkspace.Children.Add(splitR);

        // Right dock: 3-Subtab Workbench (Inspector | Masks & Slot | Sockets).
        var subTabStrip = new Border
        {
            Padding = new Thickness(8, 6),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = AnimEditorTheme.WrapSegmented(_subInspectorBtn, _subMasksBtn, _subSocketsBtn),
        };
        var rightDock = new DockPanel { Background = UiEditorTheme.DockBg };
        DockPanel.SetDock(subTabStrip, Dock.Top);
        rightDock.Children.Add(subTabStrip);
        rightDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = _ctrlRightCards });

        var rightWrap = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Child = rightDock };
        Grid.SetColumn(rightWrap, 4);
        _ctrlWorkspace.Children.Add(rightWrap);
    }

    private Control BuildStatusBar()
    {
        var dock = new DockPanel();
        DockPanel.SetDock(_sbLeft, Dock.Left);
        DockPanel.SetDock(_sbRight, Dock.Right);
        dock.Children.Add(_sbLeft);
        dock.Children.Add(_sbRight);
        _sbCenter.Margin = new Thickness(16, 0);
        dock.Children.Add(_sbCenter);

        return new Border
        {
            Background = UiEditorTheme.StatusBarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = dock,
        };
    }

    private void RefreshView()
    {
        _syncingUi = true;
        try
        {
            bool isClip = _ws.ActiveTab == AnimationWorkspaceTab.Clip;
            bool isCtrl = _ws.ActiveTab == AnimationWorkspaceTab.Controller;
            bool isDebug = _ws.ActiveTab == AnimationWorkspaceTab.Debug;

            _clipToolbarGroup.IsVisible = isClip;
            _ctrlToolbarGroup.IsVisible = isCtrl;
            _debugToolbarGroup.IsVisible = isDebug;
            _clipWorkspace.IsVisible = isClip;
            _ctrlWorkspace.IsVisible = isCtrl;
            _debugWorkspace.IsVisible = isDebug;

            AnimEditorTheme.SetSegmentActive(_segClipBtn, isClip);
            AnimEditorTheme.SetSegmentActive(_segCtrlBtn, isCtrl);
            AnimEditorTheme.SetSegmentActive(_segDebugBtn, isDebug, isDebugAccent: true);

            _clipApplyBtn.IsVisible = isClip;
            _saveBtn.IsEnabled = !isDebug;
            _saveAsBtn.IsVisible = !isDebug;
            _undoBtn.IsEnabled = isClip ? _ws.UndoDepth > 0 : (isCtrl && _ctrl.Mode != AnimationEditorMode.PlaytestObserve);
            _redoBtn.IsEnabled = isClip ? _ws.RedoDepth > 0 : (isCtrl && _ctrl.Mode != AnimationEditorMode.PlaytestObserve);

            RefreshHeaderTabsAndLoopback();

            if (isClip) RefreshClipWorkspace();
            else if (isCtrl) RefreshControllerWorkspace();
            else RefreshDebugWorkspace();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RefreshHeaderTabsAndLoopback()
    {
        _docTabsStrip.Children.Clear();

        // Active Clip document tab.
        string clipName = _ws.Document is not null ? $"{_ws.Document.ClipName}.clipmeta" : "untitled.clipmeta";
        _docTabsStrip.Children.Add(MakeDocTab(
            clipName, UiEditorTheme.Cyan, $"r{_ws.Revision}", _ws.HasUnsavedChanges,
            _ws.ActiveTab == AnimationWorkspaceTab.Clip, () => SwitchTab(AnimationWorkspaceTab.Clip)));

        // Active Controller document tab.
        string ctrlName = _ctrl.Document is not null ? $"{_ctrl.Document.DocumentId}.animcontroller" : "controller.animcontroller";
        _docTabsStrip.Children.Add(MakeDocTab(
            ctrlName, UiEditorTheme.ComponentAccent, $"r{_ctrl.Revision}", _ctrl.HasUnsavedChanges,
            _ws.ActiveTab == AnimationWorkspaceTab.Controller, () => SwitchTab(AnimationWorkspaceTab.Controller)));

        // Debug / PlaytestObserve report tab.
        string dbgName = _ctrl.ActiveReport is { } rep ? $"verify_report ({(rep.Ok ? "PASS" : "FAIL")})" : "Playtest Debug";
        _docTabsStrip.Children.Add(MakeDocTab(
            dbgName, _ctrl.ActiveReport is { Ok: false } ? UiEditorTheme.Error : AnimEditorTheme.PurpleSolid,
            _ctrl.ObservedRevision.HasValue ? $"r{_ctrl.ObservedRevision.Value}" : "obs",
            _ctrl.ObservedSnapshotStale,
            _ws.ActiveTab == AnimationWorkspaceTab.Debug, () => SwitchTab(AnimationWorkspaceTab.Debug)));

        // Loopback co-editing pill.
        if (_ctrl.LoopbackServer is { } srv)
        {
            _loopbackPill.Background = UiEditorTheme.SuccessSoft;
            _loopbackPill.BorderBrush = UiEditorTheme.SuccessBorder;
            _loopbackDot.Background = UiEditorTheme.Success;
            _loopbackText.Foreground = UiEditorTheme.SuccessText;
            _loopbackText.Text = $"Loopback 127.0.0.1:{srv.Port}";
        }
        else
        {
            _loopbackPill.Background = UiEditorTheme.ChipDarkBg;
            _loopbackPill.BorderBrush = UiEditorTheme.LineStrong;
            _loopbackDot.Background = UiEditorTheme.Dim;
            _loopbackText.Foreground = UiEditorTheme.Subtle;
            _loopbackText.Text = "Loopback Off";
        }
    }

    private static Button MakeDocTab(string title, IBrush dotColor, string revBadge, bool dirty, bool active, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(UiEditorTheme.CreateDot(dotColor, 7, 2));
        row.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (dirty) row.Children.Add(UiEditorTheme.CreateDot(UiEditorTheme.Warning, 6, 3));
        row.Children.Add(new Border
        {
            Background = UiEditorTheme.InsetBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1),
            Child = new TextBlock { Text = revBadge, FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle },
        });

        var btn = new Button
        {
            Content = row,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(11, 0),
            Background = active ? UiEditorTheme.ToolbarBg : Brushes.Transparent,
            BorderBrush = active ? UiEditorTheme.Line : Brushes.Transparent,
            BorderThickness = new Thickness(1, 1, 1, 0),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void RefreshClipWorkspace()
    {
        _playBtnLabel.Text = _ws.IsPlaying ? "Pause" : "Play";
        _playBtn.Background = _ws.IsPlaying ? UiEditorTheme.ErrorSoft : UiEditorTheme.SuccessSoft;
        _playBtn.BorderBrush = _ws.IsPlaying ? UiEditorTheme.ErrorBorder : UiEditorTheme.SuccessBorder;
        _playBtnLabel.Foreground = _ws.IsPlaying ? UiEditorTheme.ErrorText : UiEditorTheme.SuccessText;

        _loopToggle.IsChecked = _ws.Loop; AnimEditorTheme.ApplyToggleStyle(_loopToggle);
        _bindPoseToggle.IsChecked = _ws.ShowBindPose; AnimEditorTheme.ApplyToggleStyle(_bindPoseToggle);
        _skeletonToggle.IsChecked = _ws.ShowSkeletonOverlay; AnimEditorTheme.ApplyToggleStyle(_skeletonToggle);
        _rootTrajToggle.IsChecked = _ws.ShowRootTrajectory; AnimEditorTheme.ApplyToggleStyle(_rootTrajToggle);
        _socketsToggle.IsChecked = _ws.ShowSockets; AnimEditorTheme.ApplyToggleStyle(_socketsToggle);

        AnimClipPreviewFrame? frame = _ws.CurrentFrame;
        _clipReadoutText.Text = frame?.Readout ?? "No clip open";

        // Update 3D FK Viewport & Multi-track Timeline.
        _clipViewport.UpdateData(
            _ws.LatestJointPositions,
            _ws.LatestJointParents,
            _ws.LatestRootTrajectory,
            _ws.LatestSocketPoses,
            _ws.ShowSkeletonOverlay,
            _ws.ShowRootTrajectory,
            _ws.ShowSockets,
            _ws.ShowBindPose,
            _ws.Document?.ClipName ?? "None",
            isLiveEvaluated: _ws.PoseEvaluator is not null || _ws.PreviewSampleProvider is not null);
        _timelinePanel.Refresh();

        RebuildClipLibraryAndSlices();
        RebuildClipInspectorCards();

        string validity = _ws.Validation.IsValid ? "Valid" : $"Draft Errors ({_ws.Validation.Errors.Count})";
        _sbLeft.Text = $"● {validity} · Source: {_ws.PreviewSourceKind}";
        _sbLeft.Foreground = _ws.Validation.IsValid ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText;
        _sbCenter.Text = $"Clip: {_ws.Document?.ClipName ?? "none"}  ·  {_ws.Document?.Events.Count ?? 0} events  ·  {_ws.Document?.Slices.Count ?? 0} slices";
        _sbRight.Text = $"Rev r{_ws.Revision} (LastGood r{_ws.LastGoodRevision})  ·  Undo {_ws.UndoDepth} / Redo {_ws.RedoDepth}";
    }

    private void RebuildClipLibraryAndSlices()
    {
        _projectClipsPanel.Children.Clear();
        string q = _ws.ClipSearchFilter;
        bool any = false;
        foreach (AnimationLibraryDocument lib in _ws.Libraries.Concat(_ctrl.Libraries).GroupBy(static l => l.SourceGuid).Select(static g => g.First()))
        {
            AnimationLibraryDocument capturedLib = lib;
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                if (!string.IsNullOrEmpty(q) && !clip.Name.Contains(q, StringComparison.OrdinalIgnoreCase) && !clip.ClipId.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
                any = true;
                AnimationLibraryClipDoc capturedClip = clip;
                bool active = string.Equals(_ws.Document?.ClipId, clip.ClipId, StringComparison.Ordinal);

                var durPill = new TextBlock { Text = $"{clip.DurationSeconds:0.##}s", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = active ? UiEditorTheme.AccentLight : UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center };
                var rowDock = new DockPanel();
                DockPanel.SetDock(durPill, Dock.Right);
                rowDock.Children.Add(durPill);
                rowDock.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        UiEditorTheme.CreateDot(active ? UiEditorTheme.Cyan : UiEditorTheme.PrimaryBorder, 6, 2),
                        new TextBlock { Text = clip.Name, FontSize = 11.5, FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal, Foreground = active ? Brushes.White : UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
                    },
                });
                var btn = new Button
                {
                    Content = rowDock,
                    Height = 27,
                    MinHeight = 27,
                    Padding = new Thickness(8, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = active ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg,
                    BorderBrush = active ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                };
                btn.Click += (_, _) => _ws.OpenFromLibraryClip(capturedLib, capturedClip);
                _projectClipsPanel.Children.Add(btn);
            }
        }
        if (!any)
        {
            _projectClipsPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(q) ? "No library clips loaded. Click 'Library…' to load .animlib.json." : $"No clips match '{q}'.",
                FontSize = 11,
                Foreground = UiEditorTheme.Dim,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        _slicesPanel.Children.Clear();
        if (_ws.Document is not { } doc) return;
        _slicesPanel.Children.Add(MakeSliceButton("Full Clip", 0.0f, doc.SourceDurationSeconds, _ws.ActiveSliceId is null, () => _ws.SelectSlice(null)));
        foreach (AnimClipSliceDoc sl in doc.Slices)
        {
            string id = sl.Id;
            _slicesPanel.Children.Add(MakeSliceButton(sl.Name, sl.StartSeconds, sl.EndSeconds, string.Equals(_ws.ActiveSliceId, id, StringComparison.Ordinal), () => _ws.SelectSlice(id)));
        }
    }

    private static Button MakeSliceButton(string name, float start, float end, bool active, Action onClick)
    {
        var range = new TextBlock { Text = $"[{start:0.00}–{end:0.00}s]", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = active ? UiEditorTheme.AccentLight : UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center };
        var dock = new DockPanel();
        DockPanel.SetDock(range, Dock.Right);
        dock.Children.Add(range);
        dock.Children.Add(new TextBlock { Text = name, FontSize = 11.5, FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal, Foreground = active ? Brushes.White : UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = dock,
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = active ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg,
            BorderBrush = active ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void RebuildClipInspectorCards()
    {
        _clipInspectorCards.Children.Clear();
        if (_ws.Document is not { } doc)
        {
            _clipInspectorCards.Children.Add(UiEditorTheme.CreateCard("NO CLIP OPEN", null, null, new TextBlock
            {
                Text = "Open a clip from the Clip Library to inspect slices, events, and diagnostics.",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Muted,
                TextWrapping = TextWrapping.Wrap,
            }));
            return;
        }

        // Card 1: Selected Event Inspector (editable name/track/time + delete).
        AnimClipEventDoc? selEv = string.IsNullOrEmpty(_ws.SelectedEventId)
            ? null
            : doc.Events.Find(e => string.Equals(e.Id, _ws.SelectedEventId, StringComparison.Ordinal));
        if (selEv is not null)
        {
            string evId = selEv.Id;
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, selEv.TrackName, StringComparison.Ordinal));
            var evBody = new StackPanel { Spacing = 7 };
            if (locked)
            {
                evBody.Children.Add(UiEditorTheme.CreatePill("Track Locked (Human Protection)", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: 10));
            }

            TextBox nameBox = AnimEditorTheme.MakeMonoInput(selEv.Name, readOnly: locked);
            nameBox.LostFocus += (_, _) => { if (!locked && !string.Equals(nameBox.Text, selEv.Name, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(nameBox.Text)) _ws.SetEventField(evId, "name", nameBox.Text.Trim()); };
            evBody.Children.Add(AnimEditorTheme.MakePropRow("Name", nameBox));

            TextBox trackBox = AnimEditorTheme.MakeMonoInput(selEv.TrackName, readOnly: locked);
            trackBox.LostFocus += (_, _) => { if (!locked && !string.Equals(trackBox.Text, selEv.TrackName, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(trackBox.Text)) _ws.SetEventField(evId, "trackName", trackBox.Text.Trim()); };
            evBody.Children.Add(AnimEditorTheme.MakePropRow("Track", trackBox));

            TextBox timeBox = AnimEditorTheme.MakeMonoInput(selEv.TimeSeconds.ToString("0.000", CultureInfo.InvariantCulture), readOnly: locked);
            timeBox.LostFocus += (_, _) =>
            {
                if (!locked && float.TryParse(timeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && MathF.Abs(parsed - selEv.TimeSeconds) > 1e-4f)
                    _ws.SetEventField(evId, "timeSeconds", Math.Clamp(parsed, 0.0f, doc.SourceDurationSeconds).ToString(CultureInfo.InvariantCulture));
            };
            evBody.Children.Add(AnimEditorTheme.MakePropRow("Time (s)", timeBox));

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(AnimEditorTheme.MakeToolButton(null, "Jump Playhead", () => _ws.ScrubToSeconds(selEv.TimeSeconds), height: 24));
            if (!locked)
            {
                var delBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconTrash, "Delete", () => _ws.RemoveEvent(evId), height: 24);
                delBtn.Background = UiEditorTheme.ErrorSoft;
                delBtn.BorderBrush = UiEditorTheme.ErrorBorder;
                actions.Children.Add(delBtn);
            }
            evBody.Children.Add(actions);

            _clipInspectorCards.Children.Add(UiEditorTheme.CreateCard("SELECTED EVENT", evId, AnimEditorTheme.TrackColor(selEv.TrackName), evBody));
        }

        // Card 2: Clip Metadata & Sampling.
        var metaBody = new StackPanel { Spacing = 5 };
        metaBody.Children.Add(new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture,
                $"Clip ID     : {doc.ClipId}\nDuration    : {doc.SourceDurationSeconds:0.000} s\nPreview FPS : {doc.PreviewFps:0.#} fps\nLoop Default: {doc.LoopDefault}\nSlices / Ev : {doc.Slices.Count} slices · {doc.Events.Count} events · {doc.Locks.Count} locks"),
            FontFamily = UiEditorTheme.MonoFont,
            FontSize = 11,
            Foreground = UiEditorTheme.Muted,
        });
        _clipInspectorCards.Children.Add(UiEditorTheme.CreateCard("CLIP METADATA", $"r{doc.Revision}", UiEditorTheme.CyanText, metaBody));

        // Card 3: Diagnostics (validation, save failures, and project index warnings/conflicts).
        var diagBody = new StackPanel { Spacing = 5 };
        int diagCount = 0;
        if (_ws.LastSaveResult is { Ok: false } clipSaveErr)
        {
            foreach (AnimDiagnostic d in clipSaveErr.Diagnostics)
            {
                diagBody.Children.Add(MakeDiagRow($"[SAVE] {d.Code}: {d.Message}", isError: true, null));
                diagCount++;
            }
        }
        foreach (string missing in _ws.MissingAssetPrompts)
        {
            diagBody.Children.Add(MakeDiagRow($"[MISSING] {missing}", isError: false, null));
            diagCount++;
        }
        foreach (AnimDiagnostic d in _ws.IndexDiagnostics)
        {
            bool isConflict = string.Equals(d.Field, "clipMetadata.conflict", StringComparison.Ordinal);
            diagBody.Children.Add(MakeDiagRow($"[INDEX] {d.Message}", isError: isConflict, null));
            diagCount++;
        }
        for (int i = 0; i < _ws.Diagnostics.Count; ++i)
        {
            int idx = i;
            AnimDiagnostic d = _ws.Diagnostics[i];
            diagBody.Children.Add(MakeDiagRow($"[{d.Code}] {d.Message}", isError: true, () => _ws.SelectDiagnostic(idx)));
            diagCount++;
        }
        if (diagCount == 0)
            diagBody.Children.Add(UiEditorTheme.CreatePill("All clip metadata checks passed", UiEditorTheme.SuccessSoft, UiEditorTheme.SuccessBorder, UiEditorTheme.SuccessText, fontSize: 10.5));
        _clipInspectorCards.Children.Add(UiEditorTheme.CreateCard("DIAGNOSTICS", $"{diagCount}",
            diagCount == 0 ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText, diagBody));
    }

    private void RefreshControllerWorkspace()
    {
        AnimationControllerDocument? doc = _ctrl.Mode == AnimationEditorMode.PlaytestObserve && _ctrl.ObservedDocument is not null
            ? _ctrl.ObservedDocument
            : _ctrl.Document;

        _simReadoutText.Text = string.IsNullOrEmpty(_ctrl.ActiveSimStateName)
            ? "Sim: idle"
            : string.Create(CultureInfo.InvariantCulture, $"Active: {_ctrl.ActiveSimStateName} ({_ctrl.ActiveSimNormalizedTime:P0})");

        AnimEditorTheme.SetSegmentActive(_subInspectorBtn, _ctrlSubTab == 0);
        AnimEditorTheme.SetSegmentActive(_subMasksBtn, _ctrlSubTab == 1);
        AnimEditorTheme.SetSegmentActive(_subSocketsBtn, _ctrlSubTab == 2);

        RebuildControllerLeftCards(doc);
        _ctrlGraphCanvas.Refresh();
        RebuildControllerRightCards(doc);

        string compileStatus = _ctrl.LastCompile.Ok ? $"Compiled OK ({_ctrl.Warnings.Count} warn)" : $"Compile Errors ({_ctrl.Errors.Count})";
        _sbLeft.Text = $"● {compileStatus} · Source: {_ctrl.PreviewSourceKind}";
        _sbLeft.Foreground = _ctrl.LastCompile.Ok ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText;
        string saveInfo = _lastSaveBanner is not null ? $"  ·  {_lastSaveBanner}" : string.Empty;
        _sbCenter.Text = $"Controller: {doc?.DocumentId ?? "none"}{(_ctrl.HasUnsavedChanges ? "*" : "")}  ·  Mode: {_ctrl.Mode}  ·  Preview #{_ctrl.PreviewSessionId}{saveInfo}";
        _sbRight.Text = $"Rev r{doc?.Revision ?? _ctrl.Revision}  ·  Hash {(doc is not null ? doc.ComputeSemanticHash()[..8] : "-")}";
    }

    private void RebuildControllerLeftCards(AnimationControllerDocument? doc)
    {
        _ctrlLeftCards.Children.Clear();

        // Card 1: Quick Templates.
        var tplStack = new StackPanel { Spacing = 5 };
        var basicBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "New Idle / Walk / Run", async () => await CreateTemplateWithDirtyGuardAsync(() =>
        {
            _ctrl.GenerateLocomotionTemplate("locomotion_ctrl", "humanoid_v1",
                new AnimationLibraryClipDoc { ClipId = "clip_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1" });
        }), height: 25);
        basicBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        var moveBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "New Move (1D Blend)", async () => await CreateTemplateWithDirtyGuardAsync(() =>
        {
            _ctrl.GenerateContinuousLocomotionTemplate("locomotion_1d_ctrl", "humanoid_v1",
                new AnimationLibraryClipDoc { ClipId = "clip_idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = "humanoid_v1" },
                new AnimationLibraryClipDoc { ClipId = "clip_run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = "humanoid_v1" });
        }), height: 25);
        moveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        tplStack.Children.Add(basicBtn);
        tplStack.Children.Add(moveBtn);
        _ctrlLeftCards.Children.Add(UiEditorTheme.CreateCard("TEMPLATES", null, null, tplStack));

        // Card 2: Live Parameters (Sim).
        var paramsStack = new StackPanel { Spacing = 8 };
        if (doc is not null && doc.Parameters.Count > 0)
        {
            foreach (AnimParameterDoc p in doc.Parameters)
            {
                string pName = p.Name;
                if (p.Kind == AnimParamKind.Bool)
                {
                    var cb = new CheckBox { Content = pName, FontSize = 11.5, IsChecked = _ctrl.SimInstance?.GetBool(pName) ?? p.DefaultBool };
                    cb.IsCheckedChanged += (_, _) => { if (!_syncingUi) _ctrl.SetSimBool(pName, cb.IsChecked == true); };
                    paramsStack.Children.Add(cb);
                }
                else if (p.Kind == AnimParamKind.Trigger)
                {
                    var btn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, $"Trigger {pName}", () => _ctrl.FireSimTrigger(pName), height: 24, filledIcon: true);
                    btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                    btn.Background = AnimEditorTheme.OrangeSoft;
                    btn.BorderBrush = AnimEditorTheme.OrangeBorder;
                    paramsStack.Children.Add(btn);
                }
                else if (p.Kind == AnimParamKind.Float)
                {
                    float cur = _ctrl.SimInstance?.GetFloat(pName) ?? p.DefaultFloat;
                    var head = new DockPanel();
                    var valLbl = new TextBlock { Text = $"{cur:0.##} {p.Unit}".Trim(), FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = UiEditorTheme.CyanText };
                    DockPanel.SetDock(valLbl, Dock.Right);
                    head.Children.Add(valLbl);
                    head.Children.Add(new TextBlock { Text = pName, FontSize = 11.5, Foreground = UiEditorTheme.Ink });
                    var sl = new Slider { Minimum = 0.0, Maximum = 6.0, Value = cur };
                    sl.PropertyChanged += (_, e) => { if (!_syncingUi && e.Property == RangeBase.ValueProperty) _ctrl.SetSimFloat(pName, (float)sl.Value); };
                    paramsStack.Children.Add(new StackPanel { Spacing = 2, Children = { head, sl } });
                }
                else
                {
                    int cur = _ctrl.SimInstance?.GetInt(pName) ?? p.DefaultInt;
                    var minus = AnimEditorTheme.MakeToolButton(null, "−", () => _ctrl.SetSimInt(pName, cur - 1), height: 22);
                    var plus = AnimEditorTheme.MakeToolButton(null, "+", () => _ctrl.SetSimInt(pName, cur + 1), height: 22);
                    var row = new DockPanel();
                    var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { minus, plus } };
                    DockPanel.SetDock(btns, Dock.Right);
                    row.Children.Add(btns);
                    row.Children.Add(new TextBlock { Text = $"{pName}: {cur}", FontFamily = UiEditorTheme.MonoFont, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
                    paramsStack.Children.Add(row);
                }
            }
        }
        else
        {
            paramsStack.Children.Add(new TextBlock { Text = "No parameters defined.", FontSize = 11, Foreground = UiEditorTheme.Dim });
        }
        if (doc is not null)
        {
            var addParamRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            addParamRow.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "Float", () =>
            {
                string pName = $"Param{doc.Parameters.Count + 1}";
                _ctrl.AddParameter(new AnimParameterDoc { Id = "p_" + pName.ToLowerInvariant(), Name = pName, Kind = AnimParamKind.Float });
            }, height: 22));
            addParamRow.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "Bool", () =>
            {
                string pName = $"Flag{doc.Parameters.Count + 1}";
                _ctrl.AddParameter(new AnimParameterDoc { Id = "p_" + pName.ToLowerInvariant(), Name = pName, Kind = AnimParamKind.Bool });
            }, height: 22));
            addParamRow.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "Trigger", () =>
            {
                string pName = $"Trig{doc.Parameters.Count + 1}";
                _ctrl.AddParameter(new AnimParameterDoc { Id = "p_" + pName.ToLowerInvariant(), Name = pName, Kind = AnimParamKind.Trigger });
            }, height: 22));
            paramsStack.Children.Add(addParamRow);
        }
        _ctrlLeftCards.Children.Add(UiEditorTheme.CreateCard("LIVE PARAMETERS", $"{doc?.Parameters.Count ?? 0}", UiEditorTheme.CyanText, paramsStack));

        // Optional Character Binding selector card (Spec 0308 R2).
        if (_ctrl.Bindings.Count > 0)
        {
            var bindStack = new StackPanel { Spacing = 4 };
            foreach (AnimatorBindingDocument b in _ctrl.Bindings)
            {
                string bid = b.BindingId;
                bool active = string.Equals(_ctrl.ActiveBindingId, bid, StringComparison.Ordinal);
                var bBtn = AnimEditorTheme.MakeToolButton(null, $"{bid} -> {b.ControllerId}", () => _ctrl.SelectBinding(bid), primary: active, height: 24);
                bBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
                bindStack.Children.Add(bBtn);
            }
            _ctrlLeftCards.Children.Add(UiEditorTheme.CreateCard("CHARACTER BINDINGS", $"{_ctrl.Bindings.Count}", UiEditorTheme.ComponentText, bindStack));
        }

        // Card 3: Library Clips (+ Add State).
        var clipsStack = new StackPanel { Spacing = 4 };
        foreach (AnimationLibraryDocument lib in _ctrl.Libraries.Concat(_ws.Libraries).GroupBy(static l => l.SourceGuid).Select(static g => g.First()))
        {
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                AnimationLibraryClipDoc captured = clip;
                var btn = new Button
                {
                    Content = new DockPanel
                    {
                        Children =
                        {
                            DockRight(new TextBlock { Text = $"{clip.DurationSeconds:0.##}s", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center }),
                            new TextBlock { Text = $"+ {clip.Name}", FontSize = 11.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                    Height = 25,
                    MinHeight = 25,
                    Padding = new Thickness(8, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                };
                btn.Click += (_, _) => _ctrl.AddStateFromClip(captured);
                clipsStack.Children.Add(btn);
            }
        }
        if (clipsStack.Children.Count == 0)
            clipsStack.Children.Add(new TextBlock { Text = "Load a clip library to add states.", FontSize = 11, Foreground = UiEditorTheme.Dim });
        _ctrlLeftCards.Children.Add(UiEditorTheme.CreateCard("LIBRARY CLIPS (+ STATE)", $"{clipsStack.Children.Count}", UiEditorTheme.Muted, clipsStack));
    }

    private void RebuildControllerRightCards(AnimationControllerDocument? doc)
    {
        _ctrlRightCards.Children.Clear();
        if (doc is null)
        {
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("NO CONTROLLER OPEN", null, null, new TextBlock
            {
                Text = "Create a locomotion template or open an .animcontroller.json file to edit states, transitions, masks, and sockets.",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Muted,
                TextWrapping = TextWrapping.Wrap,
            }));
            return;
        }

        if (_ctrl.StagedProposal is { } staged)
            BuildStagedProposalReviewCard(staged);
        else if (_ctrl.LastAiCommitRevision.HasValue)
        {
            var aiRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            aiRow.Children.Add(AnimEditorTheme.MakeToolButton(UiEditorTheme.IconUndo, $"Undo AI Tx r{_ctrl.LastAiCommitRevision.Value}", () => _ctrl.UndoAiTransaction(), height: 24));
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("AI CO-AUTHORING", "COMMITTED", UiEditorTheme.ComponentText, aiRow));
        }

        if (_ctrlSubTab == 0) BuildControllerInspectorSubTab(doc);
        else if (_ctrlSubTab == 1) BuildControllerMasksSubTab(doc);
        else BuildControllerSocketsSubTab(doc);
    }

    private void BuildStagedProposalReviewCard(AnimStagedProposal proposal)
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock
        {
            Text = $"{proposal.Summary} (base r{proposal.ExpectedRevision}, {proposal.Diffs.Count} diff)",
            FontSize = 11,
            Foreground = UiEditorTheme.Ink,
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (AnimDiffEntry d in proposal.Diffs.Take(4))
        {
            body.Children.Add(new TextBlock
            {
                Text = $"• {d.ObjectId}.{d.Field}: {d.OldValue ?? "-"} → {d.NewValue ?? "-"}",
                FontFamily = UiEditorTheme.MonoFont,
                FontSize = 10,
                Foreground = UiEditorTheme.CyanText,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        if (proposal.CompareReport is { } cmp)
        {
            foreach (AnimStateFirstEntryDiff sd in cmp.StateFirstEntryDiffs.Where(static x => x.DeltaTicks is not null and not 0))
            {
                body.Children.Add(new TextBlock
                {
                    Text = $"Entry {sd.StateName}: tick {sd.FirstTickA} → {sd.FirstTickB} ({sd.DeltaTicks:+#;-#;0} ticks)",
                    FontFamily = UiEditorTheme.MonoFont,
                    FontSize = 10,
                    Foreground = UiEditorTheme.SuccessText,
                });
            }
            body.Children.Add(new TextBlock
            {
                Text = $"Events: {cmp.TotalEventsA} → {cmp.TotalEventsB} · Dupes: {cmp.DuplicateEventTicksB.Count}",
                FontFamily = UiEditorTheme.MonoFont,
                FontSize = 10,
                Foreground = cmp.DuplicateEventTicksB.Count == 0 ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText,
            });
        }
        if (proposal.IsStale)
            body.Children.Add(MakeDiagRow($"[CONFLICT] {proposal.ConflictSummary}", isError: true, null));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var acceptBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconCheck, "Accept", () => _ctrl.AcceptStagedProposal(), primary: true, height: 24);
        acceptBtn.IsEnabled = !proposal.IsStale;
        actions.Children.Add(acceptBtn);
        actions.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconTrash, "Reject", () => _ctrl.RejectStagedProposal(), height: 24));
        body.Children.Add(actions);

        _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("AI PROPOSAL REVIEW", proposal.IsStale ? "STALE" : "PENDING",
            proposal.IsStale ? UiEditorTheme.ErrorText : UiEditorTheme.ComponentText, body));
    }

    private void BuildControllerInspectorSubTab(AnimationControllerDocument doc)
    {
        string selStateId = _ctrl.SelectedStateId ?? doc.DefaultStateId;
        AnimStateDoc? st = doc.States.Find(s => string.Equals(s.Id, selStateId, StringComparison.Ordinal));
        if (st is not null)
        {
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.State && string.Equals(l.TargetId, st.Id, StringComparison.Ordinal));
            var stBody = new StackPanel { Spacing = 7 };
            stBody.Children.Add(new TextBlock
            {
                Text = string.Create(CultureInfo.InvariantCulture,
                    $"ID    : {st.Id}\nMotion: {st.MotionKind} · {(string.IsNullOrEmpty(st.ClipRef) ? st.ClipId : st.ClipRef)}\nLoop  : {st.Loop}  ·  Speed: {st.Speed:0.##}x"),
                FontFamily = UiEditorTheme.MonoFont,
                FontSize = 11,
                Foreground = UiEditorTheme.Muted,
            });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var lockBtn = AnimEditorTheme.MakeToolButton(locked ? AnimEditorTheme.IconUnlock : AnimEditorTheme.IconLock, locked ? "Unlock State" : "Lock State", () =>
                _ctrl.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.State, TargetId = st.Id, Owner = "Human", Reason = "Protected in Editor" }, unlock: locked), height: 24);
            if (locked) { lockBtn.Background = UiEditorTheme.WarningSoft; lockBtn.BorderBrush = UiEditorTheme.WarningBorder; }
            actions.Children.Add(lockBtn);
            if (!string.Equals(doc.DefaultStateId, st.Id, StringComparison.Ordinal))
                actions.Children.Add(AnimEditorTheme.MakeToolButton(null, "Set Default ★", () => _ctrl.SetDefaultState(st.Id), height: 24));
            stBody.Children.Add(actions);

            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard($"STATE · {st.Name}", st.MotionKind == AnimMotionKind.Blend1D ? "1D BLEND" : "CLIP",
                AnimEditorTheme.StateAccent(st.Name, st.MotionKind == AnimMotionKind.Blend1D), stBody));

            // 1D Blend Motion interactive weight preview card.
            if (st.MotionKind == AnimMotionKind.Blend1D && _ctrl.PreviewBlend1DAtValue(st.Id, _blendPreviewParam, _ctrl.ActiveSimNormalizedTime) is { } preview)
            {
                var blendBody = new StackPanel { Spacing = 6 };
                var sl = new Slider { Minimum = 0.0, Maximum = 6.0, Value = _blendPreviewParam };
                sl.PropertyChanged += (_, e) =>
                {
                    if (!_syncingUi && e.Property == RangeBase.ValueProperty)
                    {
                        _blendPreviewParam = (float)sl.Value;
                        RefreshView();
                    }
                };
                string paramLabel = doc.Parameters.Find(p => string.Equals(p.Id, st.BlendParameterId, StringComparison.Ordinal))?.Name ?? st.BlendParameterId;
                blendBody.Children.Add(new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"Axis {paramLabel} = {_blendPreviewParam:0.##}  ·  EffDur {preview.EffectiveDurationSeconds:0.00}s"),
                    FontFamily = UiEditorTheme.MonoFont,
                    FontSize = 11,
                    Foreground = UiEditorTheme.ComponentText,
                });
                blendBody.Children.Add(sl);
                foreach (AnimSimBlendWeight cw in preview.Children)
                {
                    var barRow = new StackPanel { Spacing = 2 };
                    var lblDock = new DockPanel();
                    var wTxt = new TextBlock { Text = $"{cw.Weight:P0}", FontFamily = UiEditorTheme.MonoFont, FontSize = 10, Foreground = cw.Weight > 0.01f ? UiEditorTheme.CyanText : UiEditorTheme.Dim };
                    DockPanel.SetDock(wTxt, Dock.Right);
                    lblDock.Children.Add(wTxt);
                    lblDock.Children.Add(new TextBlock { Text = $"{cw.ClipName} @ {cw.Threshold:0.##}", FontFamily = UiEditorTheme.MonoFont, FontSize = 10.5, Foreground = UiEditorTheme.Ink });
                    barRow.Children.Add(lblDock);
                    barRow.Children.Add(new Border
                    {
                        Height = 5,
                        CornerRadius = new CornerRadius(2.5),
                        Background = UiEditorTheme.InsetBg,
                        Child = new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(0, 280.0 * Math.Clamp(cw.Weight, 0.0f, 1.0f)), Background = UiEditorTheme.ComponentAccent, CornerRadius = new CornerRadius(2.5) },
                    });
                    blendBody.Children.Add(barRow);
                }
                _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("1D BLEND WEIGHTS", $"{preview.Children.Count} clips", UiEditorTheme.ComponentText, blendBody));
            }

            // Ordered Outgoing Transitions card.
            var edgesBody = new StackPanel { Spacing = 5 };
            foreach (var (t, defIdx, isAny) in _ctrl.GetOrderedTransitions(st.Id))
            {
                string tid = t.Id;
                bool sel = string.Equals(_ctrl.SelectedTransitionId, tid, StringComparison.Ordinal);
                AnimSimEdgeEval? eval = _ctrl.ExplainTransitionAtCurrentTick(tid);
                var rowDock = new DockPanel();
                if (eval is not null)
                {
                    var pill = UiEditorTheme.CreatePill(eval.Won ? "WON" : eval.Reason,
                        eval.Won ? UiEditorTheme.SuccessSoft : UiEditorTheme.WarningSoft,
                        eval.Won ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
                        eval.Won ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText, fontSize: 9.5);
                    DockPanel.SetDock(pill, Dock.Right);
                    rowDock.Children.Add(pill);
                }
                rowDock.Children.Add(new TextBlock
                {
                    Text = $"{(isAny ? "[Any]" : $"#{defIdx}")} P{t.Priority} → {t.ToStateId} ({t.BlendDurationSeconds:0.##}s)",
                    FontFamily = UiEditorTheme.MonoFont,
                    FontSize = 10.5,
                    Foreground = sel ? Brushes.White : UiEditorTheme.Ink,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var btn = new Button
                {
                    Content = rowDock,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 5),
                    Background = sel ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg,
                    BorderBrush = sel ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                };
                btn.Click += (_, _) => _ctrl.SelectTransition(tid);
                edgesBody.Children.Add(btn);
            }
            if (edgesBody.Children.Count == 0)
                edgesBody.Children.Add(new TextBlock { Text = "No outgoing transitions.", FontSize = 11, Foreground = UiEditorTheme.Dim });
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("ORDERED TRANSITIONS", $"{edgesBody.Children.Count}", UiEditorTheme.CyanText, edgesBody));

            // Editable Transition Inspector for selected edge (blend duration, priority, condition threshold).
            AnimTransitionDoc? selTr = string.IsNullOrEmpty(_ctrl.SelectedTransitionId)
                ? null
                : doc.Transitions.Find(t => string.Equals(t.Id, _ctrl.SelectedTransitionId, StringComparison.Ordinal));
            if (selTr is not null)
            {
                AnimTransitionDoc capTr = selTr;
                var trBody = new StackPanel { Spacing = 6 };
                var blendBox = new TextBox { Text = selTr.BlendDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture) };
                blendBox.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(blendBox.Text)) _ctrl.SetTransitionField(capTr.Id, "blendDurationSeconds", blendBox.Text.Trim()); };
                var prioBox = new TextBox { Text = selTr.Priority.ToString(CultureInfo.InvariantCulture) };
                prioBox.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(prioBox.Text)) _ctrl.SetTransitionField(capTr.Id, "priority", prioBox.Text.Trim()); };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*") };
                Border bf = UiEditorTheme.CreateAxisField("Blend", UiEditorTheme.Cyan, blendBox);
                Border pf = UiEditorTheme.CreateAxisField("Prio", UiEditorTheme.ComponentAccent, prioBox);
                Grid.SetColumn(bf, 0); Grid.SetColumn(pf, 2);
                row.Children.Add(bf); row.Children.Add(pf);
                trBody.Children.Add(row);

                if (selTr.Conditions.Count > 0)
                {
                    AnimConditionDoc c0 = selTr.Conditions[0];
                    var thrBox = new TextBox { Text = c0.ThresholdFloat.ToString("0.###", CultureInfo.InvariantCulture) };
                    thrBox.LostFocus += (_, _) =>
                    {
                        if (float.TryParse(thrBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float nt) && MathF.Abs(nt - c0.ThresholdFloat) > 1e-4f)
                        {
                            var updated = capTr.Conditions.Select(static x => x.Clone()).ToList();
                            updated[0].ThresholdFloat = nt;
                            _ctrl.SetTransitionConditions(capTr.Id, updated);
                        }
                    };
                    trBody.Children.Add(UiEditorTheme.CreateAxisField($"Thr ({c0.Op})", UiEditorTheme.AccentLight, thrBox));
                }
                _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard($"EDGE · {selTr.Id}", $"{selTr.FromStateId}→{selTr.ToStateId}", UiEditorTheme.AccentLight, trBody));
            }
        }

        // Compile & Edit Diagnostics Card.
        var diagBody = new StackPanel { Spacing = 5 };
        if (_ctrl.LastSaveResult is { Ok: false } sr)
            foreach (AnimDiagnostic d in sr.Diagnostics) diagBody.Children.Add(MakeDiagRow($"[SAVE] {d.Code}: {d.Message}", isError: true, null));
        if (_ctrl.LastCommitResult is { Ok: false } cr)
            foreach (AnimDiagnostic d in cr.Diagnostics) diagBody.Children.Add(MakeDiagRow($"[EDIT] {d.Code}: {d.Message}", isError: true, null));
        foreach (AnimDiagnostic err in _ctrl.Errors)
        {
            AnimDiagnostic cap = err;
            diagBody.Children.Add(MakeDiagRow($"[ERR] {err.ObjectId}.{err.Field}: {err.Message}", isError: true, () => _ctrl.JumpToDiagnostic(cap)));
        }
        foreach (AnimDiagnostic warn in _ctrl.Warnings)
        {
            AnimDiagnostic cap = warn;
            diagBody.Children.Add(MakeDiagRow($"[WARN] {warn.ObjectId}.{warn.Field}: {warn.Message}", isError: false, () => _ctrl.JumpToDiagnostic(cap)));
        }
        foreach (string missing in _ctrl.MissingAssetPrompts)
            diagBody.Children.Add(MakeDiagRow($"[MISSING] {missing}", isError: false, null));
        foreach (AnimDiagnostic idxDiag in _ctrl.IndexDiagnostics)
        {
            bool isErr = string.Equals(idxDiag.Field, "clipMetadata.conflict", StringComparison.Ordinal);
            diagBody.Children.Add(MakeDiagRow($"[INDEX] {idxDiag.Message}", isError: isErr, null));
        }
        if (diagBody.Children.Count == 0)
            diagBody.Children.Add(UiEditorTheme.CreatePill("Controller compiled cleanly", UiEditorTheme.SuccessSoft, UiEditorTheme.SuccessBorder, UiEditorTheme.SuccessText, fontSize: 10.5));
        _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("DIAGNOSTICS", $"{_ctrl.Errors.Count}E / {_ctrl.Warnings.Count}W",
            _ctrl.Errors.Count > 0 ? UiEditorTheme.ErrorText : UiEditorTheme.SuccessText, diagBody));
    }

    private void BuildControllerMasksSubTab(AnimationControllerDocument doc)
    {
        // Overlay Slot live test card using real library clips (Spec 0308 R2).
        var slotBody = new StackPanel { Spacing = 7 };
        string[] clipNames = _ctrl.Libraries.Concat(_ws.Libraries)
            .SelectMany(static l => l.Clips.Select(static c => c.Name))
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string defaultSlotClip = clipNames.FirstOrDefault(static n => string.Equals(n, "Wave", StringComparison.Ordinal))
            ?? clipNames.FirstOrDefault() ?? "Wave";
        var slotClipCombo = AnimEditorTheme.MakeCompactCombo(clipNames.Length > 0 ? clipNames : new[] { defaultSlotClip },
            Math.Max(0, Array.IndexOf(clipNames, defaultSlotClip)), 140);
        var slotBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        slotBtns.Children.Add(slotClipCombo);
        slotBtns.Children.Add(AnimEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, "Play", () =>
            _ctrl.TriggerSimOverlaySlot(slotClipCombo.SelectedItem?.ToString() ?? defaultSlotClip), primary: true, filledIcon: true, height: 25));
        slotBtns.Children.Add(AnimEditorTheme.MakeToolButton(UiEditorTheme.IconStop, "Cancel", () => _ctrl.CancelSimOverlaySlot(0.08f), height: 25));
        slotBody.Children.Add(slotBtns);
        if (_ctrl.SimOverlayStatus is { } ov)
        {
            slotBody.Children.Add(UiEditorTheme.CreatePill(
                ov.Active ? $"{ov.SlotName}: {ov.ClipName} (w={ov.Weight:0.##})" : $"{ov.SlotName}: Idle ({ov.LastReason})",
                ov.Active ? UiEditorTheme.SuccessSoft : UiEditorTheme.ChipDarkBg,
                ov.Active ? UiEditorTheme.SuccessBorder : UiEditorTheme.LineStrong,
                ov.Active ? UiEditorTheme.SuccessText : UiEditorTheme.Muted, fontSize: 10.5));
        }
        _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("UPPERBODY OVERLAY SLOT", doc.OverlaySlot?.Name ?? "None", UiEditorTheme.ComponentText, slotBody));

        // Skeleton Bone Mask tree painter.
        var maskBody = new StackPanel { Spacing = 4 };
        if (doc.BoneMasks.Count > 0)
        {
            string mId = doc.OverlaySlot?.MaskId is { Length: > 0 } sm ? sm : doc.BoneMasks[0].Id;
            IReadOnlyList<AnimMaskBoneWeightRow> rows = _ctrl.GetResolvedMaskBoneRows(mId);
            foreach (AnimMaskBoneWeightRow row in rows)
            {
                string bone = row.BoneName;
                bool active = row.Weight > 0.01f;
                float nextW = row.Weight > 0.5f ? 0.0f : 1.0f;
                var wPill = UiEditorTheme.CreatePill($"{row.Weight:0.#}",
                    active ? UiEditorTheme.AccentSoft : UiEditorTheme.ChipDarkBg,
                    active ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                    active ? UiEditorTheme.AccentLight : UiEditorTheme.Dim, fontSize: 9.5);
                var dock = new DockPanel();
                DockPanel.SetDock(wPill, Dock.Right);
                dock.Children.Add(wPill);
                dock.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Margin = new Thickness(row.Depth * 12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        UiEditorTheme.CreateDot(active ? UiEditorTheme.Cyan : UiEditorTheme.LineStrong, 6, 3),
                        new TextBlock { Text = row.BoneName, FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center },
                    },
                });
                var btn = new Button
                {
                    Content = dock,
                    Height = 25,
                    MinHeight = 25,
                    Padding = new Thickness(6, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = active ? UiEditorTheme.Alpha(0x18, 0x38BDF8) : UiEditorTheme.InsetBg,
                    BorderBrush = active ? UiEditorTheme.CyanBorder : UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                };
                btn.Click += (_, _) => _ctrl.ToggleBoneMaskWeight(mId, bone, nextW);
                maskBody.Children.Add(btn);
            }
            if (rows.Count == 0)
                maskBody.Children.Add(new TextBlock { Text = "Load a skeleton library to paint bone mask weights.", FontSize = 11, Foreground = UiEditorTheme.Dim });
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard($"BONE MASK · {mId}", $"{rows.Count} bones", UiEditorTheme.CyanText, maskBody));
        }
        else
        {
            maskBody.Children.Add(new TextBlock { Text = "No bone masks authored on this controller.", FontSize = 11, Foreground = UiEditorTheme.Dim });
            maskBody.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "New UpperBody Mask", () => _ctrl.CreateBoneMask("UpperBodyMask", "Spine", 1.0f), height: 24));
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("BONE MASKS", "0", UiEditorTheme.Dim, maskBody));
        }
    }

    private void BuildControllerSocketsSubTab(AnimationControllerDocument doc)
    {
        if (doc.Sockets.Count == 0)
        {
            var emptyBody = new StackPanel { Spacing = 6 };
            emptyBody.Children.Add(new TextBlock
            {
                Text = "No sockets authored on this controller yet.",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Muted,
            });
            emptyBody.Children.Add(AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "New RightHand Socket", () => _ctrl.CreateSocket("RightHandSocket", "RightHand", new[] { 0.0f, 0.0f, 0.1f }, previewPropName: "Prop_Item"), height: 24));
            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard("BONE SOCKETS", "0", UiEditorTheme.Dim, emptyBody));
            return;
        }

        foreach (AnimBoneSocketDoc sk in doc.Sockets)
        {
            AnimBoneSocketDoc captured = sk;
            var body = new StackPanel { Spacing = 7 };

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            metaRow.Children.Add(UiEditorTheme.CreatePill($"Bone: {sk.BoneName}", UiEditorTheme.CyanSoft, UiEditorTheme.CyanBorder, UiEditorTheme.CyanText, fontSize: 10));
            if (!string.IsNullOrWhiteSpace(sk.PreviewPropName))
                metaRow.Children.Add(UiEditorTheme.CreatePill($"Prop: {sk.PreviewPropName}", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: 10));
            body.Children.Add(metaRow);

            // Color-coded X / Y / Z local position offset fields.
            float px = sk.LocalPosition.Length > 0 ? sk.LocalPosition[0] : 0f;
            float py = sk.LocalPosition.Length > 1 ? sk.LocalPosition[1] : 0f;
            float pz = sk.LocalPosition.Length > 2 ? sk.LocalPosition[2] : 0f;
            var xBox = new TextBox { Text = px.ToString("0.###", CultureInfo.InvariantCulture) };
            var yBox = new TextBox { Text = py.ToString("0.###", CultureInfo.InvariantCulture) };
            var zBox = new TextBox { Text = pz.ToString("0.###", CultureInfo.InvariantCulture) };

            void CommitOffset()
            {
                if (!float.TryParse(xBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float nx) ||
                    !float.TryParse(yBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float ny) ||
                    !float.TryParse(zBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float nz))
                    return;
                if (MathF.Abs(nx - px) < 1e-4f && MathF.Abs(ny - py) < 1e-4f && MathF.Abs(nz - pz) < 1e-4f) return;
                AnimBoneSocketDoc clone = captured.Clone();
                clone.LocalPosition = new[] { nx, ny, nz };
                _ctrl.SetSocket(clone);
            }
            xBox.LostFocus += (_, _) => CommitOffset();
            yBox.LostFocus += (_, _) => CommitOffset();
            zBox.LostFocus += (_, _) => CommitOffset();

            var xyzGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };
            Border xf = UiEditorTheme.CreateAxisField("X", UiEditorTheme.AxisX, xBox);
            Border yf = UiEditorTheme.CreateAxisField("Y", UiEditorTheme.AxisY, yBox);
            Border zf = UiEditorTheme.CreateAxisField("Z", AnimEditorTheme.AxisZ, zBox);
            Grid.SetColumn(xf, 0); Grid.SetColumn(yf, 2); Grid.SetColumn(zf, 4);
            xyzGrid.Children.Add(xf); xyzGrid.Children.Add(yf); xyzGrid.Children.Add(zf);
            body.Children.Add(xyzGrid);

            if (_ctrl.PreviewSocketPose(sk.Id) is { } sp)
            {
                body.Children.Add(new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture, $"World Pos: ({sp.WorldPosition[0]:0.###}, {sp.WorldPosition[1]:0.###}, {sp.WorldPosition[2]:0.###})"),
                    FontFamily = UiEditorTheme.MonoFont,
                    FontSize = 10.5,
                    Foreground = UiEditorTheme.SuccessText,
                });
            }

            _ctrlRightCards.Children.Add(UiEditorTheme.CreateCard($"SOCKET · {sk.Name}", sk.Id, UiEditorTheme.WarningText, body));
        }
    }

    private void RefreshDebugWorkspace()
    {
        _debugWorkspace.Refresh();
        AnimVerificationReport? rep = _ctrl.ActiveReport;
        if (rep is null)
        {
            _debugReadoutText.Text = "No verification report loaded";
            _sbLeft.Text = "● Debug Ready";
            _sbLeft.Foreground = UiEditorTheme.ComponentText;
            _sbCenter.Text = $"Controller: {_ctrl.DocumentId ?? "none"} r{_ctrl.Revision}";
            _sbRight.Text = $"Mode: {_ctrl.Mode}";
            return;
        }
        string staleTag = _ctrl.ObservedSnapshotStale ? " · STALE" : string.Empty;
        _debugReadoutText.Text = $"Report: {(rep.Ok ? "PASS" : "FAIL")} · Observed r{_ctrl.ObservedRevision ?? 0}{staleTag}";
        _sbLeft.Text = rep.Ok ? "● Verification PASS" : "● Verification FAIL";
        _sbLeft.Foreground = rep.Ok ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText;
        _sbCenter.Text = $"Entity: {_ctrl.SelectedPlaytestEntity ?? "none"}  ·  State: {_ctrl.SelectedStateId ?? "none"}  ·  Edge: {_ctrl.SelectedTransitionId ?? "none"}";
        _sbRight.Text = $"Tick {_ctrl.CurrentPlaytestTick?.Tick ?? 0} ({_ctrl.PlaytestCursorIndex + 1}/{_ctrl.PlaytestTicks.Count})";
    }

    private static Control MakeDiagRow(string text, bool isError, Action? onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = isError ? UiEditorTheme.ErrorText : UiEditorTheme.WarningText,
            TextWrapping = TextWrapping.Wrap,
        };
        if (onClick is null)
        {
            return new Border
            {
                Padding = new Thickness(7, 5),
                Background = isError ? UiEditorTheme.ErrorSoft : UiEditorTheme.WarningSoft,
                BorderBrush = isError ? UiEditorTheme.ErrorBorder : UiEditorTheme.WarningBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Child = tb,
            };
        }
        var btn = new Button
        {
            Content = tb,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(7, 5),
            Background = isError ? UiEditorTheme.ErrorSoft : UiEditorTheme.WarningSoft,
            BorderBrush = isError ? UiEditorTheme.ErrorBorder : UiEditorTheme.WarningBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void ExecuteUndo()
    {
        if (_ws.ActiveTab == AnimationWorkspaceTab.Clip) _ws.Undo();
        else if (_ws.ActiveTab == AnimationWorkspaceTab.Controller) _ctrl.Undo();
    }

    private void ExecuteRedo()
    {
        if (_ws.ActiveTab == AnimationWorkspaceTab.Clip) _ws.Redo();
        else if (_ws.ActiveTab == AnimationWorkspaceTab.Controller) _ctrl.Redo();
    }

    private async Task ExecuteSaveAsync(bool saveAs)
    {
        if (_ws.ActiveTab == AnimationWorkspaceTab.Clip) await SaveActiveClipAsync(saveAs);
        else if (_ws.ActiveTab == AnimationWorkspaceTab.Controller) await SaveControllerAsync(saveAs);
    }

    private void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Z) { ExecuteUndo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { ExecuteRedo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { _ = ExecuteSaveAsync(saveAs: e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; return; }
        if (e.KeyModifiers == KeyModifiers.None)
        {
            switch (e.Key)
            {
                case Key.D1: SwitchTab(AnimationWorkspaceTab.Clip); e.Handled = true; break;
                case Key.D2: SwitchTab(AnimationWorkspaceTab.Controller); e.Handled = true; break;
                case Key.D3: SwitchTab(AnimationWorkspaceTab.Debug); e.Handled = true; break;
                case Key.Space when _ws.ActiveTab == AnimationWorkspaceTab.Clip: _ws.TogglePlay(); e.Handled = true; break;
                case Key.OemComma when _ws.ActiveTab == AnimationWorkspaceTab.Clip: _ws.StepFrame(-1); e.Handled = true; break;
                case Key.OemPeriod when _ws.ActiveTab == AnimationWorkspaceTab.Clip: _ws.StepFrame(1); e.Handled = true; break;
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
        if (_ctrl.ImportVerificationReportFile(path)) SwitchTab(AnimationWorkspaceTab.Debug);
    }

    private async Task<bool> SaveActiveClipAsync(bool forceSaveAs = false)
    {
        if (_ws.Document is null || _ws.DocumentId is null) return false;
        return await SaveClipTabAsync(_ws.DocumentId, _ws.Document.ClipName, forceSaveAs);
    }

    private async Task<bool> SaveClipTabAsync(string documentId, string displayName, bool forceSaveAs = false)
    {
        string? existingPath = _ws.Session.GetBackingPath(documentId);
        if (!forceSaveAs && !string.IsNullOrWhiteSpace(existingPath))
        {
            AnimSaveResult res = _ws.SaveDocumentOrSaveAs(documentId);
            _lastSaveBanner = res.Ok ? $"Saved {Path.GetFileName(res.Path)} (r{res.SavedRevision})" : $"Clip save failed: {res.Diagnostics.FirstOrDefault()?.Message}";
            RefreshView();
            return res.Ok;
        }
        string baseName = string.IsNullOrWhiteSpace(displayName) ? "clip" : displayName.ToLowerInvariant();
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Save Clip Metadata ({displayName})",
            SuggestedFileName = baseName + AnimationProjectIndex.CanonicalClipMetaSuffix,
        });
        string? chosen = file?.TryGetLocalPath();
        AnimSaveResult saveRes = forceSaveAs && !string.IsNullOrWhiteSpace(chosen)
            ? (_ws.ActivateDocument(documentId) ? _ws.Save(chosen) : new AnimSaveResult { Ok = false })
            : _ws.SaveDocumentOrSaveAs(documentId, () => chosen);
        _lastSaveBanner = saveRes.Ok ? $"Saved {Path.GetFileName(saveRes.Path)} (r{saveRes.SavedRevision})" : $"Clip save failed: {saveRes.Diagnostics.FirstOrDefault()?.Message}";
        RefreshView();
        return saveRes.Ok;
    }

    private async Task<bool> SaveControllerAsync(bool forceSaveAs = false)
    {
        if (_ctrl.Document is null) return false;
        if (!forceSaveAs && !string.IsNullOrWhiteSpace(_ctrl.FilePath))
        {
            AnimSaveResult res = _ctrl.Save();
            _lastSaveBanner = res.Ok ? $"Saved {Path.GetFileName(res.Path)} (r{res.SavedRevision})" : $"Save failed: {res.Diagnostics.FirstOrDefault()?.Message}";
            RefreshView();
            return res.Ok;
        }
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Animation Controller",
            SuggestedFileName = (_ctrl.DocumentId ?? "controller") + ".animcontroller.json",
        });
        string? chosen = file?.TryGetLocalPath();
        AnimSaveResult saveRes = forceSaveAs && !string.IsNullOrWhiteSpace(chosen)
            ? _ctrl.Save(chosen)
            : _ctrl.SaveOrSaveAs(() => chosen);
        _lastSaveBanner = saveRes.Ok ? $"Saved {Path.GetFileName(saveRes.Path)} (r{saveRes.SavedRevision})" : $"Save failed: {saveRes.Diagnostics.FirstOrDefault()?.Message}";
        RefreshView();
        return saveRes.Ok;
    }

    private List<string> CollectDirtyDocumentNames(bool includeClipTabs = true)
    {
        var names = new List<string>();
        if (includeClipTabs)
        {
            foreach (AnimOpenClipTab tab in _ws.GetDirtyTabs())
                names.Add($"{tab.DisplayName}.clipmeta");
        }
        if (_ctrl.HasUnsavedChanges)
            names.Add($"{_ctrl.DocumentId ?? "controller"}.animcontroller");
        return names;
    }

    private async Task<bool> SaveAllDirtyDocumentsAsync(bool includeClipTabs = true)
    {
        if (includeClipTabs)
        {
            foreach (AnimOpenClipTab tab in _ws.GetDirtyTabs())
            {
                if (!await SaveClipTabAsync(tab.DocumentId, tab.DisplayName, forceSaveAs: false))
                    return false;
            }
        }
        if (_ctrl.HasUnsavedChanges && !await SaveControllerAsync(forceSaveAs: false))
            return false;
        return true;
    }

    private async Task CreateTemplateWithDirtyGuardAsync(Action createAction)
    {
        if (_ctrl.Mode == AnimationEditorMode.PlaytestObserve)
        {
            _ctrl.TryExecuteWithDirtyGuard(() => AnimDirtyDraftAction.Cancel, null, createAction, out _);
            return;
        }
        List<string> dirty = CollectDirtyDocumentNames(includeClipTabs: true);
        if (dirty.Count > 0)
        {
            AnimDirtyDraftAction choice = await ShowDirtyDraftDialogAsync("Unsaved Animation Drafts",
                $"Unsaved changes in: {string.Join(", ", dirty)}.\nSave all before creating a new template?");
            if (choice == AnimDirtyDraftAction.Cancel) return;
            if (choice == AnimDirtyDraftAction.SaveAndContinue && !await SaveAllDirtyDocumentsAsync(includeClipTabs: true)) return;
        }
        createAction();
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseWithoutPrompt) return;
        List<string> dirty = CollectDirtyDocumentNames(includeClipTabs: true);
        if (dirty.Count == 0) return;
        e.Cancel = true;
        AnimDirtyDraftAction choice = await ShowDirtyDraftDialogAsync("Unsaved Animation Drafts",
            $"Unsaved changes in: {string.Join(", ", dirty)}.\nSave all before closing?");
        if (choice == AnimDirtyDraftAction.Cancel) return;
        if (choice == AnimDirtyDraftAction.SaveAndContinue && !await SaveAllDirtyDocumentsAsync(includeClipTabs: true)) return;
        _allowCloseWithoutPrompt = true;
        Close();
    }

    private async Task<AnimDirtyDraftAction> ShowDirtyDraftDialogAsync(string title, string message)
    {
        var result = AnimDirtyDraftAction.Cancel;
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            Height = 152,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.AppBg,
            Foreground = UiEditorTheme.Ink,
        };
        Button saveBtn = AnimEditorTheme.MakeToolButton(UiEditorTheme.IconSave, "Save", () => { result = AnimDirtyDraftAction.SaveAndContinue; dlg.Close(); }, primary: true);
        Button discardBtn = AnimEditorTheme.MakeToolButton(null, "Discard", () => { result = AnimDirtyDraftAction.DiscardAndContinue; dlg.Close(); });
        Button cancelBtn = AnimEditorTheme.MakeToolButton(null, "Cancel", () => { result = AnimDirtyDraftAction.Cancel; dlg.Close(); });
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = UiEditorTheme.Ink },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { saveBtn, discardBtn, cancelBtn },
                },
            },
        };
        await dlg.ShowDialog(this);
        return result;
    }

    private static Control DockRight(Control c) { DockPanel.SetDock(c, Dock.Right); return c; }
}
