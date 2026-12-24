using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Multi-track 60 Hz deterministic VFX emitter timeline mirroring Animation Editor's AnimTimelinePanel (Spec 0304 R4).
internal sealed class VfxTimelinePanel : Border
{
    private const double RulerHeight = 24.0;
    private const double TrackHeight = 26.0;
    private const double PadL = 12.0;
    private const double PadR = 26.0;

    private readonly VfxEditorWorkspaceModel _model;
    private readonly Action _stopPlayback;
    private readonly TextBlock _metaText = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _trackHeaders = new();
    private readonly Canvas _trackCanvas = new() { Background = UiEditorTheme.InsetBg, ClipToBounds = true };
    private bool _scrubbing;

    internal VfxTimelinePanel(VfxEditorWorkspaceModel model, Action stopPlayback)
    {
        _model = model;
        _stopPlayback = stopPlayback;

        Height = 172;
        Background = UiEditorTheme.DockBg;
        BorderBrush = UiEditorTheme.Line;
        BorderThickness = new Thickness(0, 1, 0, 0);

        var leftHead = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "MULTI-TRACK EMITTER TIMELINE (60 HZ)", FontSize = 10.5, FontWeight = FontWeight.Bold, LetterSpacing = 0.5, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center },
                _metaText,
            },
        };
        var legend = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "■ AI Locked Lane", FontSize = 10.5, Foreground = UiEditorTheme.WarningText, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = "┄ Proposal B Span", FontSize = 10.5, Foreground = VfxEditorTheme.VioletText, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var headDock = new DockPanel();
        DockPanel.SetDock(legend, Dock.Right);
        headDock.Children.Add(legend);
        headDock.Children.Add(leftHead);
        var headerBar = new Border
        {
            Height = 26,
            Padding = new Thickness(10, 0),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headDock,
        };

        var leftCol = new Border
        {
            Background = UiEditorTheme.TitleBarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                Content = _trackHeaders,
            },
        };

        var bodyGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("172,*") };
        bodyGrid.Children.Add(leftCol);
        Grid.SetColumn(_trackCanvas, 1);
        bodyGrid.Children.Add(_trackCanvas);

        _trackCanvas.PointerPressed += OnTrackPointerPressed;
        _trackCanvas.PointerMoved += OnTrackPointerMoved;
        _trackCanvas.PointerReleased += OnTrackPointerReleased;
        _trackCanvas.SizeChanged += (_, _) => RenderCanvas();

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);
        root.Children.Add(bodyGrid);
        Child = root;
    }

    private void OnTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _scrubbing = true;
        _stopPlayback();
        e.Pointer.Capture(_trackCanvas);
        ScrubFromX(e.GetPosition(_trackCanvas).X);
    }

    private void OnTrackPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_scrubbing) return;
        ScrubFromX(e.GetPosition(_trackCanvas).X);
    }

    private void OnTrackPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_scrubbing)
        {
            _scrubbing = false;
            e.Pointer.Capture(null);
        }
    }

    private void ScrubFromX(double x)
    {
        double w = _trackCanvas.Bounds.Width;
        double usable = Math.Max(40.0, w - PadL - PadR);
        double frac = Math.Clamp((x - PadL) / usable, 0.0, 1.0);
        int tick = (int)Math.Round(frac * VfxEditorWorkspaceModel.MaxTimelineTick);
        _model.SeekTick(tick);
    }

    internal void Refresh()
    {
        VfxEffectDocument doc = _model.ActiveDocument;
        _metaText.Text = $"0..{VfxEditorWorkspaceModel.MaxTimelineTick} ticks ({VfxEditorWorkspaceModel.MaxTimelineTick / 60.0:0.00}s) · Seed {doc.Seed}";

        _trackHeaders.Children.Clear();
        var cornerDock = new DockPanel();
        var lockLbl = new TextBlock { Text = "LOCK", FontSize = 9.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(lockLbl, Dock.Right);
        cornerDock.Children.Add(lockLbl);
        cornerDock.Children.Add(new TextBlock { Text = "EMITTER TRACK", FontSize = 9.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center });
        _trackHeaders.Children.Add(new Border
        {
            Height = RulerHeight,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.CardHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = cornerDock,
        });

        foreach (VfxEmitterModel em in doc.Emitters)
        {
            bool selected = em.Id == _model.SelectedEmitterId;
            bool visible = _model.IsEmitterVisible(em.Id);
            IBrush col = VfxEditorTheme.RenderModeBrush(em.RenderMode);

            var rowDock = new DockPanel();
            if (em.AiLocked)
            {
                Viewbox lockIco = UiEditorTheme.CreateIcon(VfxEditorTheme.IconLock, UiEditorTheme.WarningText, 11);
                DockPanel.SetDock(lockIco, Dock.Right);
                rowDock.Children.Add(lockIco);
            }
            var left = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(2), Background = col, Opacity = visible ? 1.0 : 0.35, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock
                    {
                        Text = em.TriggeredOnly ? $"↳ {em.Id}" : em.Id,
                        FontSize = 11,
                        FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                        Foreground = selected ? UiEditorTheme.Ink : UiEditorTheme.Muted,
                        Opacity = visible ? 1.0 : 0.45,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            };
            rowDock.Children.Add(left);

            string captured = em.Id;
            var btn = new Button
            {
                Content = rowDock,
                Height = TrackHeight,
                MinHeight = TrackHeight,
                Padding = new Thickness(8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(0),
                Background = selected ? UiEditorTheme.AccentSoft : Brushes.Transparent,
                BorderBrush = UiEditorTheme.LineSubtle,
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            btn.Click += (_, _) => _model.SelectEmitter(captured);
            _trackHeaders.Children.Add(btn);
        }

        RenderCanvas();
    }

    internal void RenderCanvas()
    {
        _trackCanvas.Children.Clear();
        double w = _trackCanvas.Bounds.Width;
        double h = _trackCanvas.Bounds.Height;
        if (w < 40 || h < 28) return;

        VfxEffectDocument doc = _model.ActiveDocument;
        VfxProposalRecord? staged = _model.StagedProposal;
        double usableW = Math.Max(40.0, w - PadL - PadR);
        double TickToX(double t) => PadL + (Math.Clamp(t, 0.0, VfxEditorWorkspaceModel.MaxTimelineTick) / VfxEditorWorkspaceModel.MaxTimelineTick) * usableW;

        // Ruler background.
        _trackCanvas.Children.Add(new Rectangle { Width = w, Height = RulerHeight, Fill = UiEditorTheme.CardHeaderBg });
        _trackCanvas.Children.Add(new Line { StartPoint = new Point(0, RulerHeight), EndPoint = new Point(w, RulerHeight), Stroke = UiEditorTheme.Line, StrokeThickness = 1 });

        // Tick gridlines and labels.
        IBrush majorLine = UiEditorTheme.Alpha(0x16, 0xFFFFFF);
        IBrush minorLine = UiEditorTheme.Alpha(0x09, 0xFFFFFF);
        for (int t = 0; t <= VfxEditorWorkspaceModel.MaxTimelineTick; t += 6)
        {
            double x = TickToX(t);
            bool major = t % 12 == 0;
            _trackCanvas.Children.Add(new Line
            {
                StartPoint = new Point(x, major ? 13 : RulerHeight),
                EndPoint = new Point(x, h),
                Stroke = major ? majorLine : minorLine,
                StrokeThickness = 1,
            });
            if (major)
            {
                var lbl = new TextBlock { Text = $"t{t}", FontSize = 9.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle };
                Canvas.SetLeft(lbl, x + 3);
                Canvas.SetTop(lbl, 4);
                _trackCanvas.Children.Add(lbl);
            }
        }

        // Emitter bars.
        var dashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 };
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            VfxEmitterModel em = doc.Emitters[i];
            double y = RulerHeight + i * TrackHeight;
            bool selected = em.Id == _model.SelectedEmitterId;
            bool visible = _model.IsEmitterVisible(em.Id);

            if (selected)
            {
                var rowHl = new Rectangle { Width = w, Height = TrackHeight, Fill = UiEditorTheme.Alpha(0x1A, 0x2867EB) };
                Canvas.SetTop(rowHl, y);
                _trackCanvas.Children.Add(rowHl);
            }
            _trackCanvas.Children.Add(new Line
            {
                StartPoint = new Point(0, y + TrackHeight),
                EndPoint = new Point(w, y + TrackHeight),
                Stroke = UiEditorTheme.LineSubtle,
                StrokeThickness = 1,
            });

            double startTick = em.TriggeredOnly ? Math.Min(20.0, VfxEditorWorkspaceModel.MaxTimelineTick * 0.3) : 0.0;
            double emitDur = em.EmitDurationTicks > 0 ? em.EmitDurationTicks : 0.0;
            double endTick = Math.Min(VfxEditorWorkspaceModel.MaxTimelineTick, startTick + emitDur + em.LifeTicksMax);
            double x0 = TickToX(startTick);
            double xEnd = TickToX(endTick);
            double barW = Math.Max(10.0, xEnd - x0);
            Color baseCol = ((SolidColorBrush)VfxEditorTheme.RenderModeBrush(em.RenderMode)).Color;

            var bar = new Border
            {
                Width = barW,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = visible ? new SolidColorBrush(Color.FromArgb(48, baseCol.R, baseCol.G, baseCol.B)) : UiEditorTheme.Alpha(0x1E, 0x8E95A6),
                BorderBrush = visible ? new SolidColorBrush(Color.FromArgb(180, baseCol.R, baseCol.G, baseCol.B)) : UiEditorTheme.Edge,
                BorderThickness = new Thickness(1),
            };
            Canvas.SetLeft(bar, x0);
            Canvas.SetTop(bar, y + 5);
            _trackCanvas.Children.Add(bar);

            // Amber hatching on AI-locked lanes.
            if (em.AiLocked)
            {
                IBrush hatch = UiEditorTheme.Alpha(0x66, 0xF0B03B);
                for (double sx = x0 + 4; sx < x0 + barW - 4; sx += 9)
                {
                    _trackCanvas.Children.Add(new Line
                    {
                        StartPoint = new Point(sx, y + 19),
                        EndPoint = new Point(Math.Min(x0 + barW - 2, sx + 7), y + 7),
                        Stroke = hatch,
                        StrokeThickness = 1.1,
                    });
                }
            }

            // Burst keyframe diamond marker.
            if (em.BurstCount > 0)
            {
                var diamond = new Polygon
                {
                    Fill = UiEditorTheme.Ink,
                    Stroke = VfxEditorTheme.RenderModeBrush(em.RenderMode),
                    StrokeThickness = 1.4,
                    Points =
                    [
                        new Point(x0, y + 8),
                        new Point(x0 + 4.5, y + 13),
                        new Point(x0, y + 18),
                        new Point(x0 - 4.5, y + 13),
                    ],
                };
                _trackCanvas.Children.Add(diamond);
            }

            // Proposal B dashed overlay bar if staged proposal alters this emitter.
            VfxEmitterModel? emB = staged?.CandidateDocument.FindEmitter(em.Id);
            if (emB is not null && (emB.LifeTicksMax != em.LifeTicksMax || emB.BurstCount != em.BurstCount))
            {
                double bEnd = Math.Min(VfxEditorWorkspaceModel.MaxTimelineTick, startTick + emB.EmitDurationTicks + emB.LifeTicksMax);
                double bw = Math.Max(8.0, TickToX(bEnd) - x0);
                var propRect = new Rectangle
                {
                    Width = bw,
                    Height = 12,
                    RadiusX = 3,
                    RadiusY = 3,
                    Stroke = UiEditorTheme.ComponentAccent,
                    StrokeThickness = 1.5,
                    StrokeDashArray = dashArray,
                };
                Canvas.SetLeft(propRect, x0 + 1);
                Canvas.SetTop(propRect, y + 7);
                _trackCanvas.Children.Add(propRect);
            }
        }

        // Playhead needle.
        double px = TickToX(_model.CurrentTick);
        _trackCanvas.Children.Add(new Line
        {
            StartPoint = new Point(px, 0),
            EndPoint = new Point(px, h),
            Stroke = UiEditorTheme.PrimaryBorder,
            StrokeThickness = 1.6,
        });
        _trackCanvas.Children.Add(new Polygon
        {
            Fill = UiEditorTheme.PrimaryBorder,
            Points =
            [
                new Point(px - 5, 0),
                new Point(px + 5, 0),
                new Point(px + 5, 7),
                new Point(px, 12),
                new Point(px - 5, 7),
            ],
        });
    }
}
