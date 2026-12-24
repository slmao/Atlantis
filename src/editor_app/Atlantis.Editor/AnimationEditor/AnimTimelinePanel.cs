using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor.AnimationEditor;

// Multi-track Clip event timeline with lockable lanes, Slice bracket, exact scrub & 1-drag=1-undo diamonds (Spec 0297 R3).
internal sealed class AnimTimelinePanel : Border
{
    private const double GutterWidth = 178.0;
    private const double RulerHeight = 28.0;
    private const double LaneHeight = 32.0;
    private const double TrackPadX = 14.0;

    private readonly AnimationEditorWorkspaceModel _ws;
    private readonly Border _eventCountPill;
    private readonly TextBlock _eventCountText;
    private readonly Border _lockCountPill;
    private readonly TextBlock _lockCountText;
    private readonly ComboBox _newEventTrackCombo;
    private readonly StackPanel _gutterRows = new() { Spacing = 0 };
    private readonly TimelineTrackSurface _surface;
    private IReadOnlyList<string> _tracks = Array.Empty<string>();

    public AnimTimelinePanel(AnimationEditorWorkspaceModel ws)
    {
        _ws = ws;
        Background = UiEditorTheme.DockBg;
        BorderBrush = UiEditorTheme.Line;
        BorderThickness = new Thickness(0, 1, 0, 0);

        _eventCountPill = UiEditorTheme.CreatePill("0 events", UiEditorTheme.ChipDarkBg, UiEditorTheme.LineStrong, UiEditorTheme.Muted, fontSize: 10);
        _eventCountText = (TextBlock)_eventCountPill.Child!;
        _lockCountPill = UiEditorTheme.CreatePill("0 locked", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: 10);
        _lockCountText = (TextBlock)_lockCountPill.Child!;
        _lockCountPill.IsVisible = false;

        _newEventTrackCombo = AnimEditorTheme.MakeCompactCombo(new[] { "footsteps", "combat", "audio", "vfx" }, 0, 102);
        _newEventTrackCombo.Height = 23;
        _newEventTrackCombo.MinHeight = 23;
        _newEventTrackCombo.FontSize = 10.5;

        var addBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconPlus, "Event @ Playhead", AddEventAtPlayhead, primary: true, height: 23);

        var leftHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        leftHeader.Children.Add(new TextBlock
        {
            Text = "EVENT TRACKS TIMELINE",
            FontSize = 10.5,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 0.5,
            Foreground = UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        });
        leftHeader.Children.Add(_eventCountPill);
        leftHeader.Children.Add(_lockCountPill);

        var rightHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        rightHeader.Children.Add(_newEventTrackCombo);
        rightHeader.Children.Add(addBtn);

        var headerDock = new DockPanel();
        DockPanel.SetDock(rightHeader, Dock.Right);
        headerDock.Children.Add(rightHeader);
        headerDock.Children.Add(leftHeader);

        var headerBar = new Border
        {
            Height = 32,
            Padding = new Thickness(10, 0),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerDock,
        };

        var gutterCorner = new Border
        {
            Height = RulerHeight,
            Background = UiEditorTheme.RulerBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 1),
            Padding = new Thickness(10, 0),
            Child = new TextBlock
            {
                Text = "TRACK  ·  LOCK",
                FontSize = 9.5,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Dim,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var leftGutter = new DockPanel();
        DockPanel.SetDock(gutterCorner, Dock.Top);
        leftGutter.Children.Add(gutterCorner);
        leftGutter.Children.Add(_gutterRows);

        _surface = new TimelineTrackSurface(_ws, () => _tracks);

        var bodyGrid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{GutterWidth},*") };
        Grid.SetColumn(leftGutter, 0);
        Grid.SetColumn(_surface, 1);
        bodyGrid.Children.Add(leftGutter);
        bodyGrid.Children.Add(_surface);

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = bodyGrid,
        };

        var root = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);
        root.Children.Add(scroller);
        Child = root;
    }

    public void Refresh()
    {
        _gutterRows.Children.Clear();
        if (_ws.Document is not { } doc)
        {
            _tracks = Array.Empty<string>();
            _eventCountText.Text = "0 events";
            _lockCountPill.IsVisible = false;
            _surface.Height = RulerHeight + LaneHeight;
            _surface.InvalidateVisual();
            return;
        }

        var trackSet = new List<string>(
            doc.Events.Select(static e => e.TrackName)
                .Concat(doc.Locks.Where(static l => l.TargetKind == AnimClipLockTargetKind.EventTrack && !string.IsNullOrWhiteSpace(l.TrackName)).Select(static l => l.TrackName!))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static t => t, StringComparer.Ordinal));
        if (trackSet.Count == 0) trackSet.Add("footsteps");
        _tracks = trackSet;

        int lockedCount = 0;
        for (int i = 0; i < trackSet.Count; ++i)
        {
            string tName = trackSet[i];
            bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, tName, StringComparison.Ordinal));
            if (locked) lockedCount++;

            var lockBtn = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        UiEditorTheme.CreateIcon(locked ? AnimEditorTheme.IconLock : AnimEditorTheme.IconUnlock, locked ? UiEditorTheme.WarningText : UiEditorTheme.Dim, 10.5),
                        new TextBlock { Text = locked ? "Lock" : "Open", FontSize = 9.5, FontFamily = UiEditorTheme.MonoFont, Foreground = locked ? UiEditorTheme.WarningText : UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                Height = 20,
                MinHeight = 20,
                Padding = new Thickness(6, 0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Background = locked ? UiEditorTheme.WarningSoft : UiEditorTheme.InsetBg,
                BorderBrush = locked ? UiEditorTheme.WarningBorder : UiEditorTheme.Line,
                VerticalAlignment = VerticalAlignment.Center,
            };
            lockBtn.Click += (_, _) => _ws.SetTrackLocked(tName, !locked);

            var labelRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(lockBtn, Dock.Right);
            labelRow.Children.Add(lockBtn);

            var namePart = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            namePart.Children.Add(UiEditorTheme.CreateDot(AnimEditorTheme.TrackColor(tName), 7, 2));
            namePart.Children.Add(new TextBlock
            {
                Text = tName,
                FontSize = 11,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = locked ? UiEditorTheme.WarningText : UiEditorTheme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            labelRow.Children.Add(namePart);

            _gutterRows.Children.Add(new Border
            {
                Height = LaneHeight,
                Padding = new Thickness(10, 0, 8, 0),
                Background = i % 2 == 0 ? UiEditorTheme.DockBg : UiEditorTheme.CardBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Child = labelRow,
            });
        }

        _eventCountText.Text = $"{doc.Events.Count} events";
        _lockCountText.Text = $"{lockedCount} locked";
        _lockCountPill.IsVisible = lockedCount > 0;
        _surface.Height = RulerHeight + trackSet.Count * LaneHeight;
        _surface.InvalidateVisual();
    }

    private void AddEventAtPlayhead()
    {
        if (_ws.Document is not { } d) return;
        string track = _newEventTrackCombo.SelectedItem as string ?? "footsteps";
        int idx = d.Events.Count + 1;
        string id = $"ev_{idx}";
        while (d.Events.Any(e => string.Equals(e.Id, id, StringComparison.Ordinal))) id = $"ev_{++idx}";
        _ws.AddEvent(new AnimClipEventDoc
        {
            Id = id,
            TrackName = track,
            TimeSeconds = _ws.CurrentTimeSeconds,
            EventId = idx,
            Name = $"Event_{idx}",
        });
    }

    private sealed class TimelineTrackSurface : Control
    {
        private static readonly Typeface MonoTypeface = new(UiEditorTheme.MonoFont);
        private static readonly Pen RulerTickPen = new(UiEditorTheme.LineStrong, 1.0);
        private static readonly Pen GridLinePen = new(UiEditorTheme.Alpha(0x55, 0x2A2F3D), 1.0);
        private static readonly Pen LaneSepPen = new(UiEditorTheme.Line, 1.0);
        private static readonly Pen SliceBorderPen = new(UiEditorTheme.PrimaryBorder, 1.4);
        private static readonly IBrush SliceFill = UiEditorTheme.Alpha(0x22, 0x3B82F6);
        private static readonly Pen PlayheadPen = new(UiEditorTheme.Cyan, 1.6);
        private static readonly Pen LockHatchPen = new(UiEditorTheme.Alpha(0x28, 0xF0B03B), 1.0);
        private static readonly Pen SelectedRingPen = new(Brushes.White, 1.8);
        private static readonly Pen HighlightPen = new(UiEditorTheme.WarningText, 1.8);

        private readonly AnimationEditorWorkspaceModel _ws;
        private readonly Func<IReadOnlyList<string>> _getTracks;
        private bool _scrubbing;
        private bool _draggingEvent;

        public TimelineTrackSurface(AnimationEditorWorkspaceModel ws, Func<IReadOnlyList<string>> getTracks)
        {
            _ws = ws;
            _getTracks = getTracks;
            ClipToBounds = true;
        }

        private float Duration => MathF.Max(0.05f, _ws.Document?.SourceDurationSeconds ?? 1.0f);

        private double TimeToX(float seconds, double width)
        {
            double usable = Math.Max(20.0, width - TrackPadX * 2.0);
            return TrackPadX + Math.Clamp(seconds / Duration, 0.0, 1.0) * usable;
        }

        private float XToTime(double x, double width)
        {
            double usable = Math.Max(20.0, width - TrackPadX * 2.0);
            double norm = Math.Clamp((x - TrackPadX) / usable, 0.0, 1.0);
            return (float)(norm * Duration);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_ws.Document is not { } doc || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Point pt = e.GetPosition(this);
            IReadOnlyList<string> tracks = _getTracks();

            // Check diamond hit first inside lane rows.
            if (pt.Y >= RulerHeight)
            {
                int laneIdx = (int)((pt.Y - RulerHeight) / LaneHeight);
                if (laneIdx >= 0 && laneIdx < tracks.Count)
                {
                    string laneTrack = tracks[laneIdx];
                    double laneCy = RulerHeight + laneIdx * LaneHeight + LaneHeight * 0.5;
                    foreach (AnimClipEventDoc ev in doc.Events)
                    {
                        if (!string.Equals(ev.TrackName, laneTrack, StringComparison.Ordinal)) continue;
                        double ex = TimeToX(ev.TimeSeconds, Bounds.Width);
                        if (Math.Abs(pt.X - ex) <= 10.0 && Math.Abs(pt.Y - laneCy) <= 10.0)
                        {
                            _ws.SelectEvent(ev.Id);
                            bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, laneTrack, StringComparison.Ordinal));
                            if (!locked && _ws.BeginEventDrag(ev.Id))
                            {
                                _draggingEvent = true;
                                e.Pointer.Capture(this);
                            }
                            e.Handled = true;
                            return;
                        }
                    }
                }
            }

            // Otherwise scrub playhead cleanly without end-frame wrap.
            _scrubbing = true;
            _ws.ScrubToSeconds(XToTime(pt.X, Bounds.Width));
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (!_scrubbing && !_draggingEvent) return;
            Point pt = e.GetPosition(this);
            float t = XToTime(pt.X, Bounds.Width);
            if (_draggingEvent)
            {
                IReadOnlyList<string> tracks = _getTracks();
                string? targetTrack = null;
                int laneIdx = (int)((pt.Y - RulerHeight) / LaneHeight);
                if (laneIdx >= 0 && laneIdx < tracks.Count && _ws.Document is { } doc)
                {
                    string candidate = tracks[laneIdx];
                    bool locked = doc.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, candidate, StringComparison.Ordinal));
                    if (!locked) targetTrack = candidate;
                }
                _ws.UpdateEventDrag(t, targetTrack);
            }
            else if (_scrubbing)
            {
                _ws.ScrubToSeconds(t);
            }
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_draggingEvent)
            {
                _draggingEvent = false;
                _ws.CommitEventDrag();
                e.Pointer.Capture(null);
                e.Handled = true;
            }
            else if (_scrubbing)
            {
                _scrubbing = false;
                e.Pointer.Capture(null);
                e.Handled = true;
            }
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (w <= 10 || h <= 10) return;

            IReadOnlyList<string> tracks = _getTracks();
            AnimationClipMetadataDocument? doc = _ws.Document;
            float dur = Duration;
            float fps = doc is { PreviewFps: > 0 } ? doc.PreviewFps : 30.0f;

            // Ruler background.
            ctx.FillRectangle(UiEditorTheme.RulerBg, new Rect(0, 0, w, RulerHeight));
            ctx.DrawLine(LaneSepPen, new Point(0, RulerHeight), new Point(w, RulerHeight));

            // Lane backgrounds + locked diagonal stripes.
            for (int i = 0; i < tracks.Count; ++i)
            {
                double y = RulerHeight + i * LaneHeight;
                ctx.FillRectangle(i % 2 == 0 ? UiEditorTheme.InsetBg : UiEditorTheme.StageBg, new Rect(0, y, w, LaneHeight));
                bool locked = doc?.Locks.Any(l => l.TargetKind == AnimClipLockTargetKind.EventTrack && string.Equals(l.TrackName, tracks[i], StringComparison.Ordinal)) == true;
                if (locked)
                {
                    ctx.FillRectangle(UiEditorTheme.Alpha(0x10, 0xF0B03B), new Rect(0, y, w, LaneHeight));
                    for (double sx = -LaneHeight; sx < w; sx += 14)
                        ctx.DrawLine(LockHatchPen, new Point(sx, y + LaneHeight), new Point(sx + LaneHeight, y));
                }
                ctx.DrawLine(LaneSepPen, new Point(0, y + LaneHeight), new Point(w, y + LaneHeight));
            }

            // Ruler major/minor ticks + vertical guide lines (collision-free labels).
            int majorSteps = Math.Clamp((int)Math.Round(w / 120.0), 4, 8);
            double lastLabelRight = -100.0;
            for (int i = 0; i <= majorSteps; ++i)
            {
                float t = dur * (i / (float)majorSteps);
                double x = TimeToX(t, w);
                ctx.DrawLine(RulerTickPen, new Point(x, RulerHeight - 9), new Point(x, RulerHeight));
                ctx.DrawLine(GridLinePen, new Point(x, RulerHeight), new Point(x, h));
                int f = (int)MathF.Round(t * fps);
                var lbl = new FormattedText(string.Create(CultureInfo.InvariantCulture, $"{t:0.00}s · f{f}"),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 9.5, UiEditorTheme.Dim);
                double lx = i == majorSteps ? Math.Max(4, x - lbl.Width - 3) : Math.Clamp(x + 3, 4, Math.Max(4, w - lbl.Width - 4));
                if (lx >= lastLabelRight + 8.0)
                {
                    ctx.DrawText(lbl, new Point(lx, 5));
                    lastLabelRight = lx + lbl.Width;
                }
            }

            // Active Slice highlight bracket.
            if (doc is not null && !string.IsNullOrWhiteSpace(_ws.ActiveSliceId) &&
                doc.Slices.Find(s => string.Equals(s.Id, _ws.ActiveSliceId, StringComparison.Ordinal)) is { } sl)
            {
                double sx0 = TimeToX(sl.StartSeconds, w);
                double sx1 = TimeToX(sl.EndSeconds, w);
                if (sx1 > sx0 + 2)
                {
                    ctx.FillRectangle(SliceFill, new Rect(sx0, RulerHeight, sx1 - sx0, h - RulerHeight));
                    ctx.DrawRectangle(UiEditorTheme.AccentSoft, SliceBorderPen, new Rect(sx0, 2, sx1 - sx0, RulerHeight - 4), 3, 3);
                }
            }

            // Event diamonds per track.
            if (doc is not null)
            {
                var highlighted = _ws.CurrentFrame?.HighlightedEvents.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();
                AnimEventDragState? drag = _ws.ActiveDrag;
                foreach (AnimClipEventDoc ev in doc.Events)
                {
                    bool isDragged = drag is not null && string.Equals(drag.EventId, ev.Id, StringComparison.Ordinal);
                    string trk = isDragged ? drag!.PreviewTrackName : ev.TrackName;
                    float time = isDragged ? drag!.PreviewTimeSeconds : ev.TimeSeconds;
                    int laneIdx = -1;
                    for (int k = 0; k < tracks.Count; ++k) if (string.Equals(tracks[k], trk, StringComparison.Ordinal)) { laneIdx = k; break; }
                    if (laneIdx < 0) continue;

                    double ex = TimeToX(time, w);
                    double cy = RulerHeight + laneIdx * LaneHeight + LaneHeight * 0.5;
                    bool isHit = highlighted.Contains(ev.Id);
                    bool isSel = string.Equals(_ws.SelectedEventId, ev.Id, StringComparison.Ordinal);
                    IBrush fill = isHit ? UiEditorTheme.WarningText : AnimEditorTheme.TrackColor(trk);

                    double r = isSel || isDragged ? 6.5 : 5.5;
                    var diamond = new StreamGeometry();
                    using (StreamGeometryContext g = diamond.Open())
                    {
                        g.BeginFigure(new Point(ex, cy - r), true);
                        g.LineTo(new Point(ex + r, cy));
                        g.LineTo(new Point(ex, cy + r));
                        g.LineTo(new Point(ex - r, cy));
                        g.EndFigure(true);
                    }
                    ctx.DrawGeometry(fill, isSel ? SelectedRingPen : (isHit ? HighlightPen : null), diamond);

                    var tag = new FormattedText(ev.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 10,
                        isSel ? UiEditorTheme.Ink : UiEditorTheme.Muted);
                    if (ex + 9 + tag.Width < w - 4)
                        ctx.DrawText(tag, new Point(ex + 9, cy - tag.Height * 0.5));
                }
            }

            // Playhead vertical line + top cyan handle.
            float playTime = _ws.CurrentFrame?.Seconds ?? _ws.CurrentTimeSeconds;
            double px = TimeToX(playTime, w);
            ctx.DrawLine(PlayheadPen, new Point(px, 0), new Point(px, h));
            var head = new StreamGeometry();
            using (StreamGeometryContext g = head.Open())
            {
                g.BeginFigure(new Point(px - 6, 1), true);
                g.LineTo(new Point(px + 6, 1));
                g.LineTo(new Point(px + 6, 8));
                g.LineTo(new Point(px, 14));
                g.LineTo(new Point(px - 6, 8));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(UiEditorTheme.Cyan, null, head);
        }
    }
}
