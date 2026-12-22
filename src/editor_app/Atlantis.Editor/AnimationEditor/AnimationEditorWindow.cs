using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Atlantis.Editor.AnimationEditor;

// Avalonia Clip Preview & Event Track Timeline shell over headless AnimationEditorWorkspaceModel (Spec 0276 A2 R5).
public sealed class AnimationEditorWindow : Window
{
    private readonly AnimationEditorWorkspaceModel _ws;
    private readonly DispatcherTimer _playTimer;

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
    private readonly StackPanel _slicesPanel = new() { Spacing = 4 };
    private readonly StackPanel _tracksPanel = new() { Spacing = 6 };
    private readonly StackPanel _diagnosticsPanel = new() { Spacing = 4 };
    private readonly TextBlock _inspectorText = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private bool _syncingUi;

    public AnimationEditorWindow(AnimationEditorWorkspaceModel workspace)
    {
        _ws = workspace;
        Title = "Atlantis Animation Editor";
        Width = 1280;
        Height = 780;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16.6) };
        _playTimer.Tick += (_, _) =>
        {
            if (_ws.IsPlaying) _ws.AdvancePlayback(1.0f / 60.0f);
        };
        _playTimer.Start();
        Closed += (_, _) => _playTimer.Stop();

        Content = BuildLayout();
        _ws.StateChanged += RefreshView;
        Closed += (_, _) => _ws.StateChanged -= RefreshView;
        RefreshView();
    }

    private Control BuildLayout()
    {
        var root = new DockPanel();

        // Top mode & transport toolbar.
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(10, 6),
        };
        var tabClip = new Button { Content = "Clip", Height = 26, Background = UiEditorTheme.Primary, Foreground = Brushes.White };
        var tabCtrl = new Button { Content = "Controller (A3)", Height = 26, IsEnabled = false };
        var tabDebug = new Button { Content = "Debug (A6)", Height = 26, IsEnabled = false };
        var stepBack = new Button { Content = "-1f", Height = 26, Padding = new Thickness(8, 0) };
        var stepFwd = new Button { Content = "+1f", Height = 26, Padding = new Thickness(8, 0) };
        var undoBtn = new Button { Content = "Undo", Height = 26, Padding = new Thickness(8, 0) };
        var redoBtn = new Button { Content = "Redo", Height = 26, Padding = new Thickness(8, 0) };
        var applyBtn = new Button { Content = "Apply", Height = 26, Padding = new Thickness(10, 0) };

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
            if (_speedCombo.SelectedIndex >= 0 && _speedCombo.SelectedIndex < speeds.Length)
                _ws.SetPlaybackSpeed(speeds[_speedCombo.SelectedIndex]);
        };
        _fpsCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            float[] rates = { 24.0f, 30.0f, 60.0f };
            if (_fpsCombo.SelectedIndex >= 0 && _fpsCombo.SelectedIndex < rates.Length)
                _ws.SetPreviewFps(rates[_fpsCombo.SelectedIndex]);
        };
        _scrubSlider.PropertyChanged += (_, e) =>
        {
            if (!_syncingUi && e.Property == RangeBase.ValueProperty)
                _ws.ScrubToNormalized((float)_scrubSlider.Value);
        };

        foreach (Control c in new Control[]
                 {
                     tabClip, tabCtrl, tabDebug, new Border { Width = 10 },
                     _playBtn, stepBack, stepFwd, _speedCombo, _loopToggle,
                     _bindPoseToggle, _skeletonToggle, _rootTrajToggle, _fpsCombo,
                     new Border { Width = 10 }, undoBtn, redoBtn, applyBtn,
                     new Border { Width = 10 }, _readoutText,
                 })
        {
            toolbar.Children.Add(c);
        }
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

        // 3-pane body: Left (Slices), Center (Preview Canvas + Event Tracks Timeline), Right (Inspector + Diagnostics).
        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*,280"),
        };

        var addSliceBtn = new Button { Content = "+ Slice", Height = 24, HorizontalAlignment = HorizontalAlignment.Stretch };
        addSliceBtn.Click += (_, _) =>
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
        };
        var leftPane = new Border
        {
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(8),
            Child = new DockPanel
            {
                Children =
                {
                    DockTop(new TextBlock { Text = "Non-Destructive Slices", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) }),
                    DockTop(addSliceBtn),
                    new ScrollViewer { Content = _slicesPanel, Margin = new Thickness(0, 6, 0, 0) },
                },
            },
        };
        Grid.SetColumn(leftPane, 0);
        body.Children.Add(leftPane);

        var addEventBtn = new Button { Content = "+ Event @ Playhead", Height = 24, Padding = new Thickness(8, 0) };
        addEventBtn.Click += (_, _) =>
        {
            if (_ws.Document is not { } d) return;
            int idx = d.Events.Count + 1;
            _ws.AddEvent(new AnimClipEventDoc
            {
                Id = $"ev_{idx}",
                TrackName = "footsteps",
                TimeSeconds = _ws.CurrentTimeSeconds,
                EventId = idx,
                Name = $"Event_{idx}",
            });
        };
        var timelineHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(8, 6),
            Children =
            {
                new TextBlock { Text = "Event Tracks Timeline", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                addEventBtn,
            },
        };
        var centerGrid = new Grid { RowDefinitions = new RowDefinitions("*,240") };
        Grid.SetRow(_previewCanvas, 0);
        centerGrid.Children.Add(_previewCanvas);
        var timelinePane = new Border
        {
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel
            {
                Children =
                {
                    DockTop(timelineHeader),
                    DockTop(_scrubSlider),
                    new ScrollViewer { Content = _tracksPanel, Padding = new Thickness(8, 4) },
                },
            },
        };
        Grid.SetRow(timelinePane, 1);
        centerGrid.Children.Add(timelinePane);
        Grid.SetColumn(centerGrid, 1);
        body.Children.Add(centerGrid);

        var rightPane = new Border
        {
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(8),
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
        body.Children.Add(rightPane);

        root.Children.Add(body);
        return root;
    }

    private void RefreshView()
    {
        _syncingUi = true;
        try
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
                $"Doc: {_ws.Document?.ClipName ?? "none"} | Rev r{_ws.Revision} | LastGood r{_ws.LastGoodRevision} | {validity} | Undo:{_ws.UndoDepth} Redo:{_ws.RedoDepth}");

            RebuildSlices();
            RebuildTracks();
            RebuildInspectorAndDiagnostics();
            RedrawPreviewCanvas();
        }
        finally
        {
            _syncingUi = false;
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
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static t => t, StringComparer.Ordinal)
            .ToList();
        if (tracks.Count == 0) tracks.Add("default");

        HashSet<string> highlighted = _ws.CurrentFrame?.HighlightedEvents.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal) ?? new();
        foreach (string track in tracks)
        {
            string tName = track;
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack &&
                string.Equals(l.TrackName, tName, StringComparison.Ordinal));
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
                    Content = $"{ev.Name} ({ev.TimeSeconds:F2}s)",
                    Height = 22,
                    FontSize = 10,
                    Padding = new Thickness(6, 0),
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
                Content = $"[{d.Code}] {d.Message}",
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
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
                        EndPoint = new Point(x, y),
                        Stroke = Brushes.DeepSkyBlue,
                        StrokeThickness = 2,
                    });
                }
                var dot = new Ellipse { Width = 6, Height = 6, Fill = Brushes.White };
                Canvas.SetLeft(dot, x - 3);
                Canvas.SetTop(dot, y - 3);
                _previewCanvas.Children.Add(dot);
            }
        }
    }

    private static Control DockTop(Control c) { DockPanel.SetDock(c, Dock.Top); return c; }
    private static Control PlaceRow(Control c, int row) { Grid.SetRow(c, row); return c; }
}
