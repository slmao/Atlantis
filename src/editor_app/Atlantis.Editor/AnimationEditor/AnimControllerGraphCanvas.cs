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

// Dot-grid Controller state machine stage: curved Bezier arrows, styled state cards, 1-drag=1-undo & Live Pose PiP (Spec 0297 R4/R5).
internal sealed class AnimControllerGraphCanvas : Grid
{
    private const double NodeW = 176.0;
    private const double NodeH = 72.0;

    private readonly AnimationControllerWorkspaceModel _ctrl;
    private readonly bool _readOnly;
    private readonly GraphBackdropSurface _backdrop;
    private readonly Canvas _nodeLayer = new() { ClipToBounds = true };
    private readonly Border _hudModePill;
    private readonly TextBlock _hudModeText;
    private readonly Border _hudStatePill;
    private readonly TextBlock _hudStateText;
    private readonly Border? _pipFrame;
    private readonly AnimViewportControl? _pipViewport;
    private readonly TextBlock? _pipHeaderText;

    private Point _dragStartPointer;
    private float _dragStartX;
    private float _dragStartY;

    public AnimControllerGraphCanvas(AnimationControllerWorkspaceModel ctrl, bool readOnly = false, bool showLivePip = true)
    {
        _ctrl = ctrl;
        _readOnly = readOnly;
        ClipToBounds = true;
        Background = UiEditorTheme.StageBg;

        _backdrop = new GraphBackdropSurface(ctrl, readOnly);
        Children.Add(_backdrop);
        Children.Add(_nodeLayer);

        if (!readOnly)
        {
            _nodeLayer.PointerMoved += OnCanvasPointerMoved;
            _nodeLayer.PointerReleased += (_, _) => _ctrl.CommitNodeDrag();
        }

        // Top-left floating HUD pills.
        var hudLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(12, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _hudModePill = UiEditorTheme.CreatePill(readOnly ? "Observed Graph" : "Edit Mode", UiEditorTheme.AccentSoft, UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight, fontSize: 10.5);
        _hudModeText = (TextBlock)_hudModePill.Child!;
        _hudStatePill = UiEditorTheme.CreatePill("No Controller", UiEditorTheme.ChipDarkBg, UiEditorTheme.LineStrong, UiEditorTheme.Muted, fontSize: 10.5);
        _hudStateText = (TextBlock)_hudStatePill.Child!;
        hudLeft.Children.Add(_hudModePill);
        hudLeft.Children.Add(_hudStatePill);
        Children.Add(hudLeft);

        // Optional bottom-left compact Live Pose PiP preview.
        if (showLivePip && !readOnly)
        {
            _pipViewport = new AnimViewportControl(compact: true);
            _pipHeaderText = new TextBlock
            {
                Text = "LIVE POSE PIP",
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                LetterSpacing = 0.5,
                Foreground = UiEditorTheme.Subtle,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var pipHeader = new Border
            {
                Height = 22,
                Padding = new Thickness(8, 0),
                Background = UiEditorTheme.CardHeaderBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = _pipHeaderText,
            };
            var pipDock = new DockPanel();
            DockPanel.SetDock(pipHeader, Dock.Top);
            pipDock.Children.Add(pipHeader);
            pipDock.Children.Add(_pipViewport);

            _pipFrame = new Border
            {
                Width = 216,
                Height = 166,
                Margin = new Thickness(12),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = UiEditorTheme.StageBg,
                BorderBrush = UiEditorTheme.LineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = pipDock,
            };
            Children.Add(_pipFrame);
        }
    }

    public void Refresh()
    {
        AnimationControllerDocument? doc = _readOnly && _ctrl.ObservedDocument is not null
            ? _ctrl.ObservedDocument
            : (_ctrl.Mode == AnimationEditorMode.PlaytestObserve && _ctrl.ObservedDocument is not null ? _ctrl.ObservedDocument : _ctrl.Document);

        UpdateHud(doc);
        _backdrop.Update(doc);
        RebuildNodesAndEdgeBadges(doc);
        UpdatePip(doc);
    }

    private void UpdateHud(AnimationControllerDocument? doc)
    {
        if (_readOnly || _ctrl.Mode == AnimationEditorMode.PlaytestObserve)
        {
            _hudModeText.Text = _ctrl.ObservedSnapshotStale ? "Observed · STALE" : "PlaytestObserve · Read-Only";
            _hudModePill.Background = _ctrl.ObservedSnapshotStale ? UiEditorTheme.WarningSoft : UiEditorTheme.ComponentSoft;
            _hudModePill.BorderBrush = _ctrl.ObservedSnapshotStale ? UiEditorTheme.WarningBorder : UiEditorTheme.ComponentBorder;
            _hudModeText.Foreground = _ctrl.ObservedSnapshotStale ? UiEditorTheme.WarningText : UiEditorTheme.ComponentText;
        }
        else if (_ctrl.Mode == AnimationEditorMode.Simulate)
        {
            _hudModeText.Text = "Simulate Mode";
            _hudModePill.Background = UiEditorTheme.SuccessSoft;
            _hudModePill.BorderBrush = UiEditorTheme.SuccessBorder;
            _hudModeText.Foreground = UiEditorTheme.SuccessText;
        }
        else
        {
            _hudModeText.Text = "Edit Mode";
            _hudModePill.Background = UiEditorTheme.AccentSoft;
            _hudModePill.BorderBrush = UiEditorTheme.AccentBorder;
            _hudModeText.Foreground = UiEditorTheme.AccentLight;
        }

        if (doc is null)
        {
            _hudStateText.Text = "No controller open";
        }
        else if (!string.IsNullOrEmpty(_ctrl.ActiveSimStateName))
        {
            _hudStateText.Text = string.Create(CultureInfo.InvariantCulture,
                $"Active: {_ctrl.ActiveSimStateName} ({_ctrl.ActiveSimNormalizedTime:P0}) · {doc.States.Count} states · {doc.Transitions.Count} edges");
        }
        else
        {
            _hudStateText.Text = $"{doc.DocumentId} · {doc.States.Count} states · {doc.Transitions.Count} edges";
        }
    }

    private void UpdatePip(AnimationControllerDocument? doc)
    {
        if (_pipViewport is null || _pipFrame is null || _pipHeaderText is null) return;
        AnimLivePosePreview? live = _ctrl.EvaluateLivePosePreview();
        if (live is null)
        {
            _pipFrame.IsVisible = false;
            return;
        }
        _pipFrame.IsVisible = true;
        string stateTag = string.IsNullOrEmpty(_ctrl.ActiveSimStateName) ? (doc?.DefaultStateId ?? "Bind") : _ctrl.ActiveSimStateName;
        string ovTag = _ctrl.SimOverlayStatus is { Active: true } ov ? $" + {ov.ClipName}" : string.Empty;
        _pipHeaderText.Text = $"LIVE POSE · {stateTag}{ovTag}";
        _pipViewport.UpdateData(
            live.JointPositions, live.JointParents, Array.Empty<float[]>(), live.SocketPoses,
            showSkeleton: true, showTrajectory: false, showSockets: true, bindPose: !live.IsLiveEvaluated,
            clipTag: stateTag, isLiveEvaluated: live.IsLiveEvaluated);
    }

    private void RebuildNodesAndEdgeBadges(AnimationControllerDocument? doc)
    {
        _nodeLayer.Children.Clear();
        if (doc is null) return;

        // Add AnyState anchor card if any transition originates from AnyState.
        if (doc.Transitions.Any(static t => t.IsAnyState))
        {
            var anyCard = UiEditorTheme.CreatePill("Any State", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: 10.5);
            anyCard.Padding = new Thickness(10, 5);
            Canvas.SetLeft(anyCard, 28);
            Canvas.SetTop(anyCard, 54);
            _nodeLayer.Children.Add(anyCard);
        }

        // Clickable transition midpoint priority pills aligned with Bezier curves.
        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            if (!doc.States.Any(s => string.Equals(s.Id, t.ToStateId, StringComparison.Ordinal))) continue;
            var (_, _, mid) = ComputeEdgeGeometry(doc, t, _ctrl);
            string tid = t.Id;
            bool isSel = string.Equals(_ctrl.SelectedTransitionId, tid, StringComparison.Ordinal);
            AnimSimEdgeEval? eval = _ctrl.ExplainTransitionAtCurrentTick(tid);
            bool won = eval?.Won == true || string.Equals(_ctrl.LastSimSnapshot?.TransitionTakenId, tid, StringComparison.Ordinal);
            bool failed = eval is { Won: false } && (_readOnly || _ctrl.Mode == AnimationEditorMode.PlaytestObserve);

            IBrush bg = won ? UiEditorTheme.SuccessSoft : (failed ? UiEditorTheme.ErrorSoft : (isSel ? UiEditorTheme.Primary : UiEditorTheme.CardHeaderBg));
            IBrush border = won ? UiEditorTheme.SuccessBorder : (failed ? UiEditorTheme.ErrorBorder : (isSel ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong));
            IBrush fg = won ? UiEditorTheme.SuccessText : (failed ? UiEditorTheme.ErrorText : (isSel ? Brushes.White : UiEditorTheme.Muted));

            string badgeText = t.IsAnyState ? $"Any P{t.Priority}" : $"P{t.Priority}";
            if (won) badgeText += " ✓";
            else if (failed && isSel) badgeText += " !";

            var edgeBtn = new Button
            {
                Content = new TextBlock { Text = badgeText, FontSize = 9.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = fg },
                Height = 20,
                MinHeight = 20,
                Padding = new Thickness(6, 0),
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999),
            };
            edgeBtn.Click += (_, _) => _ctrl.SelectTransition(tid);
            Canvas.SetLeft(edgeBtn, mid.X - 24);
            Canvas.SetTop(edgeBtn, mid.Y - 10);
            _nodeLayer.Children.Add(edgeBtn);
        }

        // Styled State Cards.
        foreach (AnimStateDoc s in doc.States)
        {
            string stateId = s.Id;
            var (x, y) = _ctrl.GetNodePosition(stateId);
            bool isDefault = string.Equals(doc.DefaultStateId, stateId, StringComparison.Ordinal);
            bool isSel = string.Equals(_ctrl.SelectedStateId, stateId, StringComparison.Ordinal);
            bool isActive = string.Equals(_ctrl.ActiveSimStateId, stateId, StringComparison.Ordinal);
            bool isBlend1D = s.MotionKind == AnimMotionKind.Blend1D;
            bool isLocked = doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.State && string.Equals(l.TargetId, stateId, StringComparison.Ordinal));
            bool isJumpFail = _readOnly && _ctrl.LastJumpTarget is { } jt &&
                              (string.Equals(jt.ObjectId, stateId, StringComparison.Ordinal) ||
                               doc.Transitions.Any(t => string.Equals(t.Id, jt.TransitionId, StringComparison.Ordinal) && string.Equals(t.FromStateId, stateId, StringComparison.Ordinal)));

            IBrush accent = AnimEditorTheme.StateAccent(s.Name, isBlend1D);
            IBrush cardBorder = isJumpFail ? UiEditorTheme.Error : (isActive ? UiEditorTheme.Success : (isSel ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong));

            var headRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (isBlend1D)
                headRight.Children.Add(UiEditorTheme.CreatePill("1D", UiEditorTheme.ComponentSoft, UiEditorTheme.ComponentBorder, UiEditorTheme.ComponentText, fontSize: 9));
            if (isLocked)
                headRight.Children.Add(UiEditorTheme.CreateIcon(AnimEditorTheme.IconLock, UiEditorTheme.WarningText, 10.5));
            if (isDefault)
                headRight.Children.Add(new TextBlock { Text = "★", FontSize = 11, Foreground = UiEditorTheme.Warning, VerticalAlignment = VerticalAlignment.Center });

            var headLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            headLeft.Children.Add(UiEditorTheme.CreateDot(accent, 7, 2));
            headLeft.Children.Add(new TextBlock
            {
                Text = s.Name,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = UiEditorTheme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var headDock = new DockPanel();
            DockPanel.SetDock(headRight, Dock.Right);
            headDock.Children.Add(headRight);
            headDock.Children.Add(headLeft);

            var header = new Border
            {
                Background = isActive ? UiEditorTheme.Alpha(0x24, 0x34C77B) : UiEditorTheme.CardHeaderBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 5),
                Child = headDock,
            };

            string blendParamLabel = doc.Parameters.Find(p => string.Equals(p.Id, s.BlendParameterId, StringComparison.Ordinal))?.Name ?? s.BlendParameterId;
            string clipInfo = isBlend1D
                ? $"{blendParamLabel} ({s.BlendChildren.Count} clips)"
                : (string.IsNullOrEmpty(s.ClipRef) ? s.ClipId : s.ClipRef);
            var subRow = new DockPanel();
            var speedTag = new TextBlock
            {
                Text = $"{s.Speed:0.##}x{(s.Loop ? " ↻" : "")}",
                FontSize = 10,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Dim,
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(speedTag, Dock.Right);
            subRow.Children.Add(speedTag);
            subRow.Children.Add(new TextBlock
            {
                Text = clipInfo,
                FontSize = 10.5,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Muted,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var bodyStack = new StackPanel { Spacing = 5, Margin = new Thickness(8, 6, 8, 6) };
            bodyStack.Children.Add(subRow);

            // Live normalized progress bar on active state.
            double prog = isActive ? Math.Clamp(_ctrl.ActiveSimNormalizedTime % 1.0f, 0.0, 1.0) : 0.0;
            var progTrack = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = UiEditorTheme.InsetBg,
                ClipToBounds = true,
                Child = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Width = isActive ? Math.Max(4.0, (NodeW - 18) * prog) : 0.0,
                    Background = isJumpFail ? UiEditorTheme.Error : UiEditorTheme.Success,
                    CornerRadius = new CornerRadius(2),
                },
            };
            bodyStack.Children.Add(progTrack);

            var cardStack = new StackPanel();
            cardStack.Children.Add(header);
            cardStack.Children.Add(bodyStack);

            var card = new Border
            {
                Width = NodeW,
                MinHeight = NodeH,
                Background = UiEditorTheme.CardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(isSel || isActive || isJumpFail ? 1.8 : 1.0),
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = cardStack,
            };

            card.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(_nodeLayer).Properties.IsLeftButtonPressed) return;
                if (_readOnly || _ctrl.Mode == AnimationEditorMode.PlaytestObserve)
                {
                    _ctrl.SelectState(stateId);
                }
                else
                {
                    _dragStartPointer = e.GetPosition(_nodeLayer);
                    var (nx, ny) = _ctrl.GetNodePosition(stateId);
                    _dragStartX = nx;
                    _dragStartY = ny;
                    _ctrl.BeginNodeDrag(stateId);
                }
                e.Handled = true;
            };

            Canvas.SetLeft(card, x);
            Canvas.SetTop(card, y);
            _nodeLayer.Children.Add(card);
        }
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_ctrl.ActiveDrag is null) return;
        Point cur = e.GetPosition(_nodeLayer);
        float nx = MathF.Max(16f, _dragStartX + (float)(cur.X - _dragStartPointer.X));
        float ny = MathF.Max(46f, _dragStartY + (float)(cur.Y - _dragStartPointer.Y));
        _ctrl.UpdateNodeDrag(nx, ny);
    }

    internal static (Point Start, Point Control, Point Mid) ComputeEdgeGeometry(
        AnimationControllerDocument doc, AnimTransitionDoc t, AnimationControllerWorkspaceModel ctrl)
    {
        var (tx, ty) = ctrl.GetNodePosition(t.ToStateId);
        Point end = new(tx + NodeW * 0.5, ty + NodeH * 0.5);
        Point start;
        if (t.IsAnyState)
        {
            start = new Point(70, 66);
        }
        else
        {
            var (fx, fy) = ctrl.GetNodePosition(t.FromStateId);
            start = new Point(fx + NodeW * 0.5, fy + NodeH * 0.5);
        }

        double dx = end.X - start.X, dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        bool hasReverse = !t.IsAnyState && doc.Transitions.Any(o =>
            !o.IsAnyState && string.Equals(o.FromStateId, t.ToStateId, StringComparison.Ordinal) &&
            string.Equals(o.ToStateId, t.FromStateId, StringComparison.Ordinal));
        double curve = t.IsAnyState ? 115.0 : (hasReverse ? 34.0 : 18.0);
        double nx = len > 1e-3 ? -dy / len : 0;
        double ny = len > 1e-3 ? dx / len : -1;
        Point ctrlPt = new((start.X + end.X) * 0.5 + nx * curve, (start.Y + end.Y) * 0.5 + ny * curve);
        Point mid = new(0.25 * start.X + 0.5 * ctrlPt.X + 0.25 * end.X, 0.25 * start.Y + 0.5 * ctrlPt.Y + 0.25 * end.Y);
        return (start, ctrlPt, mid);
    }

    private sealed class GraphBackdropSurface : Control
    {
        private static readonly IBrush DotBrush = UiEditorTheme.Solid(0x232735);
        private static readonly Pen EdgeDefaultPen = new(UiEditorTheme.Edge, 1.8);
        private static readonly Pen EdgeSelectedPen = new(UiEditorTheme.PrimaryBorder, 2.5);
        private static readonly Pen EdgeWonPen = new(UiEditorTheme.Success, 2.8);
        private static readonly Pen EdgeFailPen = new(UiEditorTheme.Error, 2.2, new DashStyle(new[] { 5.0, 3.0 }, 0));

        private readonly AnimationControllerWorkspaceModel _ctrl;
        private readonly bool _readOnly;
        private AnimationControllerDocument? _doc;

        public GraphBackdropSurface(AnimationControllerWorkspaceModel ctrl, bool readOnly)
        {
            _ctrl = ctrl;
            _readOnly = readOnly;
            IsHitTestVisible = false;
        }

        public void Update(AnimationControllerDocument? doc)
        {
            _doc = doc;
            InvalidateVisual();
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (w <= 4 || h <= 4) return;

            ctx.FillRectangle(UiEditorTheme.StageBg, new Rect(0, 0, w, h));

            // Studio dot grid.
            const double step = 22.0;
            for (double y = step; y < h; y += step)
            {
                for (double x = step; x < w; x += step)
                    ctx.FillRectangle(DotBrush, new Rect(x, y, 1.5, 1.5));
            }

            if (_doc is null) return;

            foreach (AnimTransitionDoc t in _doc.Transitions)
            {
                if (!_doc.States.Any(s => string.Equals(s.Id, t.ToStateId, StringComparison.Ordinal))) continue;
                var (tx, ty) = _ctrl.GetNodePosition(t.ToStateId);
                Point end = new(tx + NodeW * 0.5, ty + NodeH * 0.5);
                var (start, ctrlPt, mid) = ComputeEdgeGeometry(_doc, t, _ctrl);

                bool isSel = string.Equals(_ctrl.SelectedTransitionId, t.Id, StringComparison.Ordinal);
                AnimSimEdgeEval? eval = _ctrl.ExplainTransitionAtCurrentTick(t.Id);
                bool won = eval?.Won == true || string.Equals(_ctrl.LastSimSnapshot?.TransitionTakenId, t.Id, StringComparison.Ordinal);
                bool failed = eval is { Won: false } && (_readOnly || _ctrl.Mode == AnimationEditorMode.PlaytestObserve);

                Pen pen = won ? EdgeWonPen : (failed ? EdgeFailPen : (isSel ? EdgeSelectedPen : EdgeDefaultPen));
                IBrush arrowFill = pen.Brush ?? UiEditorTheme.Edge;

                var curveGeo = new StreamGeometry();
                using (StreamGeometryContext g = curveGeo.Open())
                {
                    g.BeginFigure(start, false);
                    g.QuadraticBezierTo(ctrlPt, end);
                    g.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, curveGeo);

                // Directional arrowhead at t=0.64 along Bezier curve.
                const double u = 0.64;
                double omt = 1.0 - u;
                Point tip = new(
                    omt * omt * start.X + 2 * omt * u * ctrlPt.X + u * u * end.X,
                    omt * omt * start.Y + 2 * omt * u * ctrlPt.Y + u * u * end.Y);
                double tanX = 2 * omt * (ctrlPt.X - start.X) + 2 * u * (end.X - ctrlPt.X);
                double tanY = 2 * omt * (ctrlPt.Y - start.Y) + 2 * u * (end.Y - ctrlPt.Y);
                double tLen = Math.Sqrt(tanX * tanX + tanY * tanY);
                if (tLen > 1e-3)
                {
                    double ux = tanX / tLen, uy = tanY / tLen;
                    double px = -uy, py = ux;
                    var arrow = new StreamGeometry();
                    using (StreamGeometryContext g = arrow.Open())
                    {
                        g.BeginFigure(tip, true);
                        g.LineTo(new Point(tip.X - ux * 9 + px * 4.5, tip.Y - uy * 9 + py * 4.5));
                        g.LineTo(new Point(tip.X - ux * 9 - px * 4.5, tip.Y - uy * 9 - py * 4.5));
                        g.EndFigure(true);
                    }
                    ctx.DrawGeometry(arrowFill, null, arrow);
                }
            }
        }
    }
}
