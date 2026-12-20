using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Editor.UiEditor;

// Custom Avalonia canvas painting exact Atlantis.Ui.Core UiBatchFrame rects, snap guides, and safe-area overlays.
public sealed class UiCanvasControl : Control
{
    private static readonly IBrush BackdropBrush = new SolidColorBrush(Color.FromRgb(22, 25, 30));
    private static readonly IBrush CanvasFrameBrush = new SolidColorBrush(Color.FromRgb(30, 34, 42));
    private static readonly Pen CanvasBorderPen = new(new SolidColorBrush(Color.FromRgb(82, 92, 110)), 1);
    private static readonly Pen SafeAreaPen = new(new SolidColorBrush(Color.FromArgb(180, 96, 200, 255)), 1, new DashStyle(new double[] { 4, 4 }, 0));
    private static readonly Pen SelectionPen = new(new SolidColorBrush(Color.FromRgb(64, 172, 255)), 2);
    private static readonly Pen DragPreviewPen = new(new SolidColorBrush(Color.FromRgb(255, 198, 64)), 2, new DashStyle(new double[] { 4, 3 }, 0));
    private static readonly Pen SnapGuidePen = new(new SolidColorBrush(Color.FromRgb(255, 110, 199)), 1);
    private static readonly IBrush BannerBgBrush = new SolidColorBrush(Color.FromArgb(220, 148, 74, 12));
    private static readonly IBrush HudBgBrush = new SolidColorBrush(Color.FromArgb(200, 18, 22, 28));
    private static readonly Typeface DefaultTypeface = new(FontFamily.Default);

    private readonly UiEditorWorkspaceModel _workspace;
    private bool _pointerDown;

    public UiCanvasControl(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Focusable = true;
        ClipToBounds = true;
        _workspace.StateChanged += InvalidateVisual;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        Rect bounds = new(0, 0, Bounds.Width, Bounds.Height);
        context.FillRectangle(BackdropBrush, bounds);
        if (bounds.Width < 4 || bounds.Height < 4 || _workspace.PreviewInstance is not { } instance) return;

        UiViewportTransform vt = instance.ViewportTransform;
        (double ox, double oy, double scale) = ComputeFit(bounds, vt.ViewportWidth, vt.ViewportHeight);
        Rect vpRect = new(ox, oy, vt.ViewportWidth * scale, vt.ViewportHeight * scale);
        context.FillRectangle(CanvasFrameBrush, vpRect);
        context.DrawRectangle(null, CanvasBorderPen, vpRect);

        // Render Core UiBatchFrame quads with exact per-batch scissor clips.
        if (_workspace.LastGoodBatches is { } batches)
        {
            ReadOnlySpan<UiBatchVertex> verts = batches.Vertices;
            ReadOnlySpan<uint> idxs = batches.Indices;
            foreach (UiDrawBatch b in batches.Batches)
            {
                Rect clipRect = new(ox + b.ClipX * scale, oy + b.ClipY * scale, b.ClipWidth * scale, b.ClipHeight * scale);
                using (context.PushClip(clipRect))
                {
                    for (uint i = 0; i + 5 < b.IndexCount; i += 6)
                    {
                        UiBatchVertex v0 = verts[(int)idxs[(int)(b.FirstIndex + i)]];
                        UiBatchVertex v2 = verts[(int)idxs[(int)(b.FirstIndex + i + 2)]];
                        byte r = (byte)Math.Clamp((int)MathF.Round(v0.R * 255f), 0, 255);
                        byte g = (byte)Math.Clamp((int)MathF.Round(v0.G * 255f), 0, 255);
                        byte bl = (byte)Math.Clamp((int)MathF.Round(v0.B * 255f), 0, 255);
                        byte a = (byte)Math.Clamp((int)MathF.Round(v0.A * 255f), 0, 255);
                        Rect q = new(ox + v0.X * scale, oy + v0.Y * scale, Math.Max(0.5, (v2.X - v0.X) * scale), Math.Max(0.5, (v2.Y - v0.Y) * scale));
                        context.FillRectangle(new SolidColorBrush(Color.FromArgb(a, r, g, bl)), q);
                    }
                }
            }
        }

        // Draw crisp node text labels inside their Core-computed screen rects.
        DrawRuntimeTexts(context, instance.Root, ox, oy, scale);

        if (_workspace.ShowSafeAreaOverlay)
        {
            SafeAreaInsets sa = vt.SafeArea;
            Rect safeRect = new(
                ox + sa.Left * scale,
                oy + sa.Top * scale,
                Math.Max(0, (vt.ViewportWidth - sa.Left - sa.Right) * scale),
                Math.Max(0, (vt.ViewportHeight - sa.Top - sa.Bottom) * scale));
            context.DrawRectangle(null, SafeAreaPen, safeRect);
        }

        if (_workspace.Mode == UiEditorMode.Edit && _workspace.SelectedNodeId is { } selId && instance.FindNode(selId) is { } selNode)
        {
            Rect sr = ToControlRect(selNode.ScreenRect, ox, oy, scale);
            context.DrawRectangle(null, SelectionPen, sr);
        }

        if (_workspace.Drag.Current is { } drag)
        {
            UiRect screenPreview = vt.CanvasRectToScreen(drag.PreviewCanvasRect);
            Rect dr = ToControlRect(screenPreview, ox, oy, scale);
            context.DrawRectangle(null, DragPreviewPen, dr);
            foreach (UiSnapGuide g in drag.Guides)
            {
                if (g.Vertical)
                {
                    UiRect line = vt.CanvasRectToScreen(new UiRect(g.Position, g.SpanStart, 0f, g.SpanEnd - g.SpanStart));
                    context.DrawLine(SnapGuidePen, new Point(ox + line.X * scale, oy + line.Y * scale), new Point(ox + line.X * scale, oy + line.Bottom * scale));
                }
                else
                {
                    UiRect line = vt.CanvasRectToScreen(new UiRect(g.SpanStart, g.Position, g.SpanEnd - g.SpanStart, 0f));
                    context.DrawLine(SnapGuidePen, new Point(ox + line.X * scale, oy + line.Y * scale), new Point(ox + line.Right * scale, oy + line.Y * scale));
                }
            }
            DrawBadge(context, new Point(dr.X, Math.Max(4, dr.Y - 22)), drag.ConstraintSummary, HudBgBrush);
        }

        if (_workspace.PreviewError is { } err)
        {
            DrawBadge(context, new Point(10, 10), $"Last good preview: r{_workspace.LastGoodRevision} | Error: {err}", BannerBgBrush);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (!TryControlToViewport(e.GetPosition(this), out float vx, out float vy)) return;
        _pointerDown = true;

        if (_workspace.Mode == UiEditorMode.InteractivePreview)
        {
            _workspace.DispatchPreviewInput(new UiInputSnapshot(vx, vy, LeftDown: true, WindowFocused: true));
            return;
        }

        string? hitId = _workspace.PickNodeAtScreenPoint(vx, vy);
        if (hitId is not null) _workspace.BeginCanvasDrag(hitId, vx, vy, out _);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!TryControlToViewport(e.GetPosition(this), out float vx, out float vy)) return;

        if (_workspace.Mode == UiEditorMode.InteractivePreview)
        {
            _workspace.DispatchPreviewInput(new UiInputSnapshot(vx, vy, LeftDown: _pointerDown, WindowFocused: true));
            return;
        }

        if (_pointerDown && _workspace.Drag.IsDragging) _workspace.UpdateCanvasDrag(vx, vy);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool hadDown = _pointerDown;
        _pointerDown = false;
        TryControlToViewport(e.GetPosition(this), out float vx, out float vy);

        if (_workspace.Mode == UiEditorMode.InteractivePreview && hadDown)
        {
            _workspace.DispatchPreviewInput(new UiInputSnapshot(vx, vy, LeftDown: false, WindowFocused: true));
            return;
        }

        if (_workspace.Drag.IsDragging) _workspace.CommitCanvasDrag();
    }

    private void DrawRuntimeTexts(DrawingContext ctx, UiRuntimeNode node, double ox, double oy, double scale)
    {
        if (!node.IsVisible) return;
        string text = node.GetEffectiveText();
        if (!string.IsNullOrEmpty(text) && node.Source.Type is "Text" or "Button")
        {
            Rect clip = ToControlRect(node.ClipRect, ox, oy, scale);
            Rect box = ToControlRect(node.ScreenRect, ox, oy, scale);
            double fontSize = node.TryGetProp("fontSize", out UiPropValue? fs) && fs is not null ? fs.AsDouble() : 18.0;
            using (ctx.PushClip(clip))
            {
                var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, DefaultTypeface,
                    Math.Max(8.0, fontSize * scale * (_workspace.PreviewInstance?.ViewportTransform.ScaleY ?? 1f)), Brushes.White)
                {
                    MaxTextWidth = Math.Max(8.0, box.Width - 6),
                };
                ctx.DrawText(ft, new Point(box.X + 4, box.Y + Math.Max(2, (box.Height - ft.Height) * 0.5)));
            }
        }
        foreach (UiRuntimeNode child in node.Children) DrawRuntimeTexts(ctx, child, ox, oy, scale);
    }

    private bool TryControlToViewport(Point pt, out float vx, out float vy)
    {
        vx = 0f; vy = 0f;
        if (_workspace.PreviewInstance is not { } instance) return false;
        UiViewportTransform vt = instance.ViewportTransform;
        (double ox, double oy, double scale) = ComputeFit(new Rect(0, 0, Bounds.Width, Bounds.Height), vt.ViewportWidth, vt.ViewportHeight);
        if (scale <= 0) return false;
        vx = (float)((pt.X - ox) / scale);
        vy = (float)((pt.Y - oy) / scale);
        return true;
    }

    private static (double OffsetX, double OffsetY, double Scale) ComputeFit(Rect bounds, float vw, float vh)
    {
        double pad = 16;
        double aw = Math.Max(1, bounds.Width - pad * 2);
        double ah = Math.Max(1, bounds.Height - pad * 2);
        double scale = Math.Min(aw / Math.Max(1f, vw), ah / Math.Max(1f, vh));
        double ox = (bounds.Width - vw * scale) * 0.5;
        double oy = (bounds.Height - vh * scale) * 0.5;
        return (ox, oy, scale);
    }

    private static Rect ToControlRect(UiRect r, double ox, double oy, double scale) =>
        new(ox + r.X * scale, oy + r.Y * scale, Math.Max(1, r.Width * scale), Math.Max(1, r.Height * scale));

    private static void DrawBadge(DrawingContext ctx, Point origin, string text, IBrush bg)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, DefaultTypeface, 12, Brushes.White);
        Rect rect = new(origin.X, origin.Y, ft.Width + 12, ft.Height + 6);
        ctx.FillRectangle(bg, rect, 3);
        ctx.DrawText(ft, new Point(origin.X + 6, origin.Y + 3));
    }
}
