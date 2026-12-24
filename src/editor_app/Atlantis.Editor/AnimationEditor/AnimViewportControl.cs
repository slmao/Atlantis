using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor.AnimationEditor;

// Interactive 3D-projected FK skeleton, ground grid, root trajectory & socket triad viewport (Spec 0297 R3/R4).
internal sealed class AnimViewportControl : Grid
{
    private readonly ViewportSurface _surface;
    private readonly StackPanel _hudTopLeft = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 8), IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _modePill;
    private readonly TextBlock _modePillText;
    private readonly Border _clipPill;
    private readonly TextBlock _clipPillText;
    private readonly Border _socketPill;
    private readonly TextBlock _socketPillText;
    private readonly bool _compact;

    public AnimViewportControl(bool compact = false)
    {
        _compact = compact;
        ClipToBounds = true;
        Background = UiEditorTheme.StageBg;

        _surface = new ViewportSurface(compact);
        Children.Add(_surface);

        _modePill = UiEditorTheme.CreatePill("Live .aanim FK", UiEditorTheme.SuccessSoft, UiEditorTheme.SuccessBorder, UiEditorTheme.SuccessText, fontSize: compact ? 9.5 : 10.5);
        _modePillText = (TextBlock)_modePill.Child!;
        _clipPill = UiEditorTheme.CreatePill("Preview", UiEditorTheme.ChipDarkBg, UiEditorTheme.LineStrong, UiEditorTheme.Ink, fontSize: compact ? 9.5 : 10.5);
        _clipPillText = (TextBlock)_clipPill.Child!;
        _socketPill = UiEditorTheme.CreatePill("", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: compact ? 9.5 : 10.5);
        _socketPillText = (TextBlock)_socketPill.Child!;
        _socketPill.IsVisible = false;

        _hudTopLeft.Children.Add(_modePill);
        _hudTopLeft.Children.Add(_clipPill);
        if (!compact) _hudTopLeft.Children.Add(_socketPill);
        Children.Add(_hudTopLeft);

        if (!compact)
        {
            var resetBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconResetCam, "Reset Cam", () => _surface.ResetCamera(), height: 24);
            resetBtn.Margin = new Thickness(10, 8);
            resetBtn.HorizontalAlignment = HorizontalAlignment.Right;
            resetBtn.VerticalAlignment = VerticalAlignment.Bottom;
            resetBtn.Opacity = 0.92;
            Children.Add(resetBtn);

            var hint = new TextBlock
            {
                Text = "Drag: Orbit  ·  Wheel: Zoom",
                FontSize = 10,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Dim,
                Margin = new Thickness(10, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false,
            };
            Children.Add(hint);
        }
    }

    public void UpdateData(
        IReadOnlyList<float[]> joints,
        IReadOnlyList<int> parents,
        IReadOnlyList<float[]> trajectory,
        IReadOnlyList<AnimSocketPreviewPose> sockets,
        bool showSkeleton,
        bool showTrajectory,
        bool showSockets,
        bool bindPose,
        string clipTag,
        bool isLiveEvaluated = true)
    {
        _surface.Update(joints, parents, trajectory, sockets, showSkeleton, showTrajectory, showSockets);

        if (bindPose)
        {
            _modePillText.Text = "Bind Pose";
            _modePill.Background = UiEditorTheme.CyanSoft;
            _modePill.BorderBrush = UiEditorTheme.CyanBorder;
            _modePillText.Foreground = UiEditorTheme.CyanText;
        }
        else if (isLiveEvaluated && joints.Count > 0)
        {
            _modePillText.Text = _compact ? "Live FK" : "Live .aanim FK";
            _modePill.Background = UiEditorTheme.SuccessSoft;
            _modePill.BorderBrush = UiEditorTheme.SuccessBorder;
            _modePillText.Foreground = UiEditorTheme.SuccessText;
        }
        else
        {
            _modePillText.Text = joints.Count > 0 ? "Bind Skeleton" : "No Skeleton";
            _modePill.Background = UiEditorTheme.ChipDarkBg;
            _modePill.BorderBrush = UiEditorTheme.LineStrong;
            _modePillText.Foreground = UiEditorTheme.Muted;
        }

        _clipPillText.Text = clipTag;
        if (!_compact && showSockets && sockets.Count > 0)
        {
            AnimSocketPreviewPose s = sockets[0];
            string prop = string.IsNullOrWhiteSpace(s.PreviewPropName) ? string.Empty : $" [{s.PreviewPropName}]";
            _socketPillText.Text = string.Create(CultureInfo.InvariantCulture,
                $"{s.SocketName}{prop}: ({s.WorldPosition[0]:0.##}, {s.WorldPosition[1]:0.##}, {s.WorldPosition[2]:0.##})");
            _socketPill.IsVisible = true;
        }
        else
        {
            _socketPill.IsVisible = false;
        }
    }

    private sealed class ViewportSurface : Control
    {
        private static readonly IBrush StageRadial = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.75, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.75, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromUInt32(0xFF171C28), 0.0), new GradientStop(Color.FromUInt32(0xFF0B0C10), 1.0) },
        };
        private static readonly Pen GridMinorPen = new(UiEditorTheme.Alpha(0x36, 0x475569), 1.0);
        private static readonly Pen GridAxisXPen = new(UiEditorTheme.Alpha(0x90, 0xE5534B), 1.3);
        private static readonly Pen GridAxisZPen = new(UiEditorTheme.Alpha(0x90, 0x4C8BF5), 1.3);
        private static readonly Pen TrajPen = new(AnimEditorTheme.Orange, 2.0, new DashStyle(new[] { 4.0, 3.0 }, 0));
        private static readonly Pen BoneGlowPen = new(UiEditorTheme.Alpha(0x45, 0x38BDF8), 5.0, lineCap: PenLineCap.Round);
        private static readonly Pen BonePen = new(UiEditorTheme.Cyan, 2.2, lineCap: PenLineCap.Round);
        private static readonly Pen BonePenCompact = new(UiEditorTheme.Cyan, 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen AxisXPen = new(UiEditorTheme.Solid(0xEF4444), 1.8);
        private static readonly Pen AxisYPen = new(UiEditorTheme.Solid(0x22C55E), 1.8);
        private static readonly Pen AxisZPen = new(UiEditorTheme.Solid(0x3B82F6), 1.8);
        private static readonly Pen SocketRingPen = new(UiEditorTheme.Warning, 1.5);
        private static readonly Typeface MonoTypeface = new(UiEditorTheme.MonoFont);

        private readonly bool _compact;
        private IReadOnlyList<float[]> _joints = Array.Empty<float[]>();
        private IReadOnlyList<int> _parents = Array.Empty<int>();
        private IReadOnlyList<float[]> _trajectory = Array.Empty<float[]>();
        private IReadOnlyList<AnimSocketPreviewPose> _sockets = Array.Empty<AnimSocketPreviewPose>();
        private bool _showSkeleton = true;
        private bool _showTrajectory = true;
        private bool _showSockets = true;

        private double _yaw = -0.52;
        private double _pitch = 0.24;
        private double _zoom = 1.0;
        private bool _orbiting;
        private Point _lastPtr;

        public ViewportSurface(bool compact) => _compact = compact;

        public void ResetCamera()
        {
            _yaw = -0.52;
            _pitch = 0.24;
            _zoom = 1.0;
            InvalidateVisual();
        }

        public void Update(
            IReadOnlyList<float[]> joints,
            IReadOnlyList<int> parents,
            IReadOnlyList<float[]> trajectory,
            IReadOnlyList<AnimSocketPreviewPose> sockets,
            bool showSkeleton,
            bool showTrajectory,
            bool showSockets)
        {
            _joints = joints;
            _parents = parents;
            _trajectory = trajectory;
            _sockets = sockets;
            _showSkeleton = showSkeleton;
            _showTrajectory = showTrajectory;
            _showSockets = showSockets;
            InvalidateVisual();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _orbiting = true;
            _lastPtr = e.GetPosition(this);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (!_orbiting) return;
            Point cur = e.GetPosition(this);
            _yaw += (cur.X - _lastPtr.X) * 0.0085;
            _pitch = Math.Clamp(_pitch + (cur.Y - _lastPtr.Y) * 0.0075, -1.15, 1.25);
            _lastPtr = cur;
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!_orbiting) return;
            _orbiting = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            _zoom = Math.Clamp(_zoom * (e.Delta.Y > 0 ? 1.12 : 0.89), 0.35, 3.5);
            InvalidateVisual();
            e.Handled = true;
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (w <= 4 || h <= 4) return;

            ctx.FillRectangle(StageRadial, new Rect(0, 0, w, h));

            // Compute auto-framing target & scale from joint bounds so any rig frames crisply.
            double centerX = 0, centerY = 0.9, centerZ = 0, span = 1.9, groundY = 0;
            if (_joints.Count > 0)
            {
                double minX = double.MaxValue, maxX = double.MinValue;
                double minY = double.MaxValue, maxY = double.MinValue;
                double minZ = double.MaxValue, maxZ = double.MinValue;
                for (int i = 0; i < _joints.Count; ++i)
                {
                    float[] p = _joints[i];
                    if (p.Length < 3) continue;
                    if (p[0] < minX) minX = p[0]; if (p[0] > maxX) maxX = p[0];
                    if (p[1] < minY) minY = p[1]; if (p[1] > maxY) maxY = p[1];
                    if (p[2] < minZ) minZ = p[2]; if (p[2] > maxZ) maxZ = p[2];
                }
                if (minY < maxY + 1e-4)
                {
                    centerX = (minX + maxX) * 0.5;
                    centerY = (minY + maxY) * 0.5;
                    centerZ = (minZ + maxZ) * 0.5;
                    groundY = Math.Min(0.0, minY);
                    span = Math.Max(0.8, Math.Max(maxY - minY, Math.Max(maxX - minX, maxZ - minZ)) * 1.15);
                }
            }

            double cosY = Math.Cos(_yaw), sinY = Math.Sin(_yaw);
            double cosP = Math.Cos(_pitch), sinP = Math.Sin(_pitch);
            double camDist = span * 2.55 / _zoom;
            double focal = Math.Min(w, h) * (_compact ? 1.18 : 1.05);
            double ox = w * 0.5, oy = h * (_compact ? 0.56 : 0.53);

            bool Project(double wx, double wy, double wz, out Point pt, out double depth)
            {
                double dx = wx - centerX, dy = wy - centerY, dz = wz - centerZ;
                double rx = dx * cosY - dz * sinY;
                double rz = dx * sinY + dz * cosY;
                double ry = dy * cosP - rz * sinP;
                double fz = dy * sinP + rz * cosP + camDist;
                depth = fz;
                if (fz < 0.15)
                {
                    pt = default;
                    return false;
                }
                double s = focal / fz;
                pt = new Point(ox + rx * s, oy - ry * s);
                return true;
            }

            // Perspective ground grid.
            int halfCells = _compact ? 3 : 5;
            double cell = Math.Max(0.25, span * 0.32);
            double maxExtent = halfCells * cell;
            for (int i = -halfCells; i <= halfCells; ++i)
            {
                double v = i * cell;
                if (Project(centerX - maxExtent, groundY, centerZ + v, out Point a, out _) &&
                    Project(centerX + maxExtent, groundY, centerZ + v, out Point b, out _))
                {
                    ctx.DrawLine(i == 0 ? GridAxisXPen : GridMinorPen, a, b);
                }
                if (Project(centerX + v, groundY, centerZ - maxExtent, out Point c, out _) &&
                    Project(centerX + v, groundY, centerZ + maxExtent, out Point d, out _))
                {
                    ctx.DrawLine(i == 0 ? GridAxisZPen : GridMinorPen, c, d);
                }
            }

            // Root trajectory polyline.
            if (_showTrajectory && _trajectory.Count >= 2)
            {
                Point? prev = null;
                for (int i = 0; i < _trajectory.Count; ++i)
                {
                    float[] tp = _trajectory[i];
                    if (tp.Length < 3 || !Project(tp[0], tp[1], tp[2], out Point p2, out _)) { prev = null; continue; }
                    if (prev.HasValue) ctx.DrawLine(TrajPen, prev.Value, p2);
                    prev = p2;
                }
            }

            // FK Skeleton bones & joints.
            if (_showSkeleton && _joints.Count > 0)
            {
                var proj = new (bool Ok, Point Pt, double Depth)[_joints.Count];
                for (int j = 0; j < _joints.Count; ++j)
                {
                    float[] p = _joints[j];
                    proj[j] = p.Length >= 3 && Project(p[0], p[1], p[2], out Point pt, out double z)
                        ? (true, pt, z)
                        : (false, default, 0);
                }

                for (int j = 0; j < _joints.Count; ++j)
                {
                    int par = j < _parents.Count ? _parents[j] : -1;
                    if (par < 0 || par >= _joints.Count || !proj[j].Ok || !proj[par].Ok) continue;
                    if (!_compact) ctx.DrawLine(BoneGlowPen, proj[par].Pt, proj[j].Pt);
                    ctx.DrawLine(_compact ? BonePenCompact : BonePen, proj[par].Pt, proj[j].Pt);
                }

                double r = _compact ? 2.6 : 3.4;
                for (int j = 0; j < _joints.Count; ++j)
                {
                    if (!proj[j].Ok) continue;
                    bool isRoot = j == 0;
                    ctx.DrawEllipse(isRoot ? AnimEditorTheme.Orange : Brushes.White, BonePenCompact, proj[j].Pt, isRoot ? r + 1.1 : r, isRoot ? r + 1.1 : r);
                }
            }
            else if (!_compact && _joints.Count == 0)
            {
                var emptyText = new FormattedText(
                    "Load an .animlib.json or project with .askin/.aanim for live FK preview",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11.5, UiEditorTheme.Dim);
                ctx.DrawText(emptyText, new Point((w - emptyText.Width) * 0.5, h * 0.5 - 8));
            }

            // Bone Sockets: RGB local triad + golden diamond + prop tag.
            if (_showSockets && _sockets.Count > 0)
            {
                double axisLen = Math.Max(0.12, span * 0.12);
                foreach (AnimSocketPreviewPose sp in _sockets)
                {
                    if (sp.WorldPosition.Length < 3 ||
                        !Project(sp.WorldPosition[0], sp.WorldPosition[1], sp.WorldPosition[2], out Point o, out _))
                        continue;

                    if (Project(sp.WorldPosition[0] + axisLen, sp.WorldPosition[1], sp.WorldPosition[2], out Point ax, out _))
                        ctx.DrawLine(AxisXPen, o, ax);
                    if (Project(sp.WorldPosition[0], sp.WorldPosition[1] + axisLen, sp.WorldPosition[2], out Point ay, out _))
                        ctx.DrawLine(AxisYPen, o, ay);
                    if (Project(sp.WorldPosition[0], sp.WorldPosition[1], sp.WorldPosition[2] + axisLen, out Point az, out _))
                        ctx.DrawLine(AxisZPen, o, az);

                    double d = _compact ? 4.0 : 5.5;
                    var diamond = new StreamGeometry();
                    using (StreamGeometryContext g = diamond.Open())
                    {
                        g.BeginFigure(new Point(o.X, o.Y - d), true);
                        g.LineTo(new Point(o.X + d, o.Y));
                        g.LineTo(new Point(o.X, o.Y + d));
                        g.LineTo(new Point(o.X - d, o.Y));
                        g.EndFigure(true);
                    }
                    ctx.DrawGeometry(UiEditorTheme.Warning, SocketRingPen, diamond);

                    if (!_compact)
                    {
                        string tag = string.IsNullOrWhiteSpace(sp.PreviewPropName) ? sp.SocketName : $"{sp.SocketName} [{sp.PreviewPropName}]";
                        var ft = new FormattedText(tag, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 10.5, UiEditorTheme.WarningText);
                        var pillRect = new Rect(o.X + 9, o.Y - 9, ft.Width + 10, ft.Height + 4);
                        ctx.DrawRectangle(UiEditorTheme.ChipDarkBg, SocketRingPen, pillRect, 4, 4);
                        ctx.DrawText(ft, new Point(pillRect.X + 5, pillRect.Y + 2));
                    }
                }
            }
        }
    }
}
