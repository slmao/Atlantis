using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Atlantis.Editor.Model.ExperimentReview;
using Atlantis.Editor.UiEditor;

namespace Atlantis.Editor.ExperimentReview;

// Interactive 2D top-down XZ protection and candidate-diff overlay canvas with click-to-select (Spec 0349 R3).
public sealed class ExperimentProtectionMapPanel : Control
{
    private const double Pad = 44.0;
    private const double HitRadiusPx = 14.0;

    private ExperimentProtectionOverlayModel? _overlay;
    private string? _selectedGuid;
    private readonly List<(string Guid, Point Pos)> _projected = new();

    public event Action<string>? EntitySelected;

    public ExperimentProtectionMapPanel()
    {
        ClipToBounds = true;
    }

    public void UpdateOverlay(ExperimentProtectionOverlayModel? overlay, string? selectedEntityGuid)
    {
        _overlay = overlay;
        _selectedGuid = selectedEntityGuid;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_projected.Count == 0) return;
        Point pt = e.GetPosition(this);
        string? best = null;
        double bestDist = HitRadiusPx;
        foreach (var (guid, pos) in _projected)
        {
            double dx = pt.X - pos.X, dy = pt.Y - pos.Y;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= bestDist)
            {
                bestDist = d;
                best = guid;
            }
        }
        if (best is not null)
        {
            _selectedGuid = best;
            EntitySelected?.Invoke(best);
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        Rect rect = new(Bounds.Size);
        ctx.FillRectangle(UiEditorTheme.StageBg, rect);
        _projected.Clear();

        if (_overlay is null || _overlay.Markers.Count == 0)
        {
            DrawText(ctx, "Open or initialize an ExperimentWorkspace to inspect protection overlays.", new Point(18, 18), UiEditorTheme.Muted, 12);
            return;
        }

        double drawW = Math.Max(40, rect.Width - Pad * 2);
        double drawH = Math.Max(40, rect.Height - Pad * 2 - 24);
        double spanX = Math.Max(1.0, _overlay.MaxX - _overlay.MinX);
        double spanZ = Math.Max(1.0, _overlay.MaxZ - _overlay.MinZ);
        double scale = Math.Min(drawW / spanX, drawH / spanZ);
        double cx = (_overlay.MinX + _overlay.MaxX) * 0.5;
        double cz = (_overlay.MinZ + _overlay.MaxZ) * 0.5;
        double midX = rect.Width * 0.5;
        double midY = (rect.Height - 24) * 0.5;

        Point Project(float wx, float wz) => new(midX + (wx - cx) * scale, midY + (wz - cz) * scale);

        // Background reference grid and world origin axes.
        var gridPen = new Pen(ExperimentReviewTheme.GridStroke, 1);
        for (int g = -20; g <= 20; g += 5)
        {
            if (g >= _overlay.MinX - 5 && g <= _overlay.MaxX + 5)
            {
                Point p0 = Project(g, _overlay.MinZ - 2);
                Point p1 = Project(g, _overlay.MaxZ + 2);
                ctx.DrawLine(gridPen, p0, p1);
            }
            if (g >= _overlay.MinZ - 5 && g <= _overlay.MaxZ + 5)
            {
                Point p0 = Project(_overlay.MinX - 2, g);
                Point p1 = Project(_overlay.MaxX + 2, g);
                ctx.DrawLine(gridPen, p0, p1);
            }
        }

        // Parent-child hierarchy edges.
        var edgeNormal = new Pen(UiEditorTheme.LineStrong, 1.2);
        var edgeLocked = new Pen(ExperimentReviewTheme.LockedFill, 1.4);
        foreach (ExperimentOverlayEdge edge in _overlay.Edges)
            ctx.DrawLine(edge.IsLockedHierarchy ? edgeLocked : edgeNormal, Project(edge.ParentX, edge.ParentZ), Project(edge.ChildX, edge.ChildZ));

        // Baseline ghost markers and candidate delta arrows.
        var deltaPen = new Pen(ExperimentReviewTheme.GhostStroke, 2.0, dashStyle: DashStyle.Dash);
        foreach (ExperimentEntityOverlayMarker m in _overlay.Markers)
        {
            if (!m.IsChanged || !m.GhostWorldX.HasValue || !m.GhostWorldZ.HasValue) continue;
            Point from = Project(m.GhostWorldX.Value, m.GhostWorldZ.Value);
            Point to = Project(m.WorldX, m.WorldZ);
            ctx.DrawLine(deltaPen, from, to);
            ctx.DrawEllipse(ExperimentReviewTheme.ChangedSoft, deltaPen, from, 6, 6);
        }

        // Entity nodes colored by protection mode + anomaly/selection rings.
        var selPen = new Pen(UiEditorTheme.Ink, 2.2);
        var changedRing = new Pen(ExperimentReviewTheme.ChangedFill, 2.2);
        var anomalyPen = new Pen(ExperimentReviewTheme.LockedFill, 2.4, dashStyle: DashStyle.Dot);
        foreach (ExperimentEntityOverlayMarker m in _overlay.Markers)
        {
            Point p = Project(m.WorldX, m.WorldZ);
            _projected.Add((m.EntityGuid, p));

            IBrush fill = m.ProtectionMode switch
            {
                "locked" => ExperimentReviewTheme.LockedFill,
                "writable" => ExperimentReviewTheme.WritableFill,
                _ => ExperimentReviewTheme.ReadOnlyFill,
            };

            bool selected = string.Equals(m.EntityGuid, _selectedGuid, StringComparison.OrdinalIgnoreCase);
            if (m.IsChanged) ctx.DrawEllipse(ExperimentReviewTheme.ChangedSoft, changedRing, p, 12, 12);
            if (m.HasAnomaly) ctx.DrawEllipse(ExperimentReviewTheme.LockedSoft, anomalyPen, p, 17, 17);
            if (selected) ctx.DrawEllipse(null, selPen, p, 15, 15);

            if (m.ProtectionMode == "locked")
                ctx.DrawRectangle(fill, null, new Rect(p.X - 6, p.Y - 6, 12, 12), 2, 2);
            else
                ctx.DrawEllipse(fill, null, p, m.ProtectionMode == "writable" ? 7 : 5, m.ProtectionMode == "writable" ? 7 : 5);

            string prefix = m.HasAnomaly ? "[!] " : (m.ProtectionMode == "locked" ? "[L] " : "");
            DrawText(ctx, prefix + m.Label, new Point(p.X + 9, p.Y - 7), m.HasAnomaly ? ExperimentReviewTheme.LockedFill : (selected ? UiEditorTheme.Ink : UiEditorTheme.Muted), 10.5);
        }

        // Compact legend bar along bottom edge.
        string legend = $"XZ Top-Down  |  Locked={_overlay.LockedCount}  |  Writable={_overlay.WritableCount}  |  Changed={_overlay.ChangedCount}  |  Anomalies={_overlay.AnomalyCount}  |  Click node to inspect";
        DrawText(ctx, legend, new Point(12, Math.Max(8, rect.Height - 20)), UiEditorTheme.Subtle, 10.5);
    }

    private static void DrawText(DrawingContext ctx, string text, Point origin, IBrush brush, double size)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(UiEditorTheme.MonoFont),
            size,
            brush);
        ctx.DrawText(ft, origin);
    }
}
