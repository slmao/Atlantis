using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Editor.UiEditor;

// Custom Avalonia canvas rendering exact Atlantis.Ui.Core UiBatchFrame solid & textured atlas quads, snap guides, and safe-area overlays (Spec 0248 R7).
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

    private readonly record struct RawAtlas(int Width, int Height, byte[] Bgra, bool IsPremul, string Path);

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Dictionary<uint, RawAtlas> _rawAtlases = new();
    private readonly Dictionary<(uint Handle, uint Argb), WriteableBitmap> _tintedBitmaps = new();
    private bool _pointerDown;

    public UiCanvasControl(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        _workspace.StateChanged += OnWorkspaceStateChanged;
    }

    private void OnWorkspaceStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) InvalidateVisual();
        else Dispatcher.UIThread.Post(InvalidateVisual);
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

        bool drewTexturedGlyphs = false;
        if (_workspace.LastGoodBatches is { } batches)
        {
            ReadOnlySpan<UiBatchVertex> verts = batches.Vertices;
            ReadOnlySpan<uint> idxs = batches.Indices;
            foreach (UiDrawBatch b in batches.Batches)
            {
                Rect clipRect = new(ox + b.ClipX * scale, oy + b.ClipY * scale, b.ClipWidth * scale, b.ClipHeight * scale);
                using (context.PushClip(clipRect))
                {
                    RawAtlas? atlas = b.TextureHandle != 0u ? GetOrLoadAtlas(b.TextureHandle) : null;
                    for (uint i = 0; i + 5 < b.IndexCount; i += 6)
                    {
                        UiBatchVertex v0 = verts[(int)idxs[(int)(b.FirstIndex + i)]];
                        UiBatchVertex v2 = verts[(int)idxs[(int)(b.FirstIndex + i + 2)]];
                        byte r = (byte)Math.Clamp((int)MathF.Round(v0.R * 255f), 0, 255);
                        byte g = (byte)Math.Clamp((int)MathF.Round(v0.G * 255f), 0, 255);
                        byte bl = (byte)Math.Clamp((int)MathF.Round(v0.B * 255f), 0, 255);
                        byte a = (byte)Math.Clamp((int)MathF.Round(v0.A * 255f), 0, 255);
                        Rect q = new(ox + v0.X * scale, oy + v0.Y * scale, Math.Max(0.5, (v2.X - v0.X) * scale), Math.Max(0.5, (v2.Y - v0.Y) * scale));

                        if (atlas is { } raw)
                        {
                            WriteableBitmap tinted = GetOrCreateTintedBitmap(b.TextureHandle, raw, r, g, bl, a);
                            double sx = v0.U * raw.Width;
                            double sy = v0.V * raw.Height;
                            double sw = Math.Max(0.5, (v2.U - v0.U) * raw.Width);
                            double sh = Math.Max(0.5, (v2.V - v0.V) * raw.Height);
                            context.DrawImage(tinted, new Rect(sx, sy, sw, sh), q);
                            drewTexturedGlyphs = true;
                        }
                        else if (v0.U == 0f && v0.V == 0f && v2.U == 0f && v2.V == 0f)
                        {
                            // Render solid quads (panels, borders, progress bars) while skipping untextured synthetic glyph blocks.
                            context.FillRectangle(new SolidColorBrush(Color.FromArgb(a, r, g, bl)), q);
                        }
                    }
                }
            }
        }

        // Fallback text drawing only for blank unsaved docs without baked .afont atlases (never duplicates real atlas glyphs).
        if (!drewTexturedGlyphs && _workspace.ProjectCatalog?.HasBakedFonts != true)
            DrawFallbackTexts(context, instance.Root, ox, oy, scale);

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

    private RawAtlas? GetOrLoadAtlas(uint handle)
    {
        if (!_workspace.TryGetTexturePath(handle, out string path) || !File.Exists(path)) return null;
        if (_rawAtlases.TryGetValue(handle, out RawAtlas existing) && string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase))
            return existing;

        ClearTintedCacheForHandle(handle);
        using var bmp = new Bitmap(path);
        int w = bmp.PixelSize.Width;
        int h = bmp.PixelSize.Height;
        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        bool isPremul = (bmp.AlphaFormat ?? AlphaFormat.Premul) == AlphaFormat.Premul;
        using (var tmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, isPremul ? AlphaFormat.Premul : AlphaFormat.Unpremul))
        {
            using ILockedFramebuffer fb = tmp.Lock();
            bmp.CopyPixels(new PixelRect(0, 0, w, h), fb.Address, pixels.Length, fb.RowBytes);
            if (fb.RowBytes == stride)
                Marshal.Copy(fb.Address, pixels, 0, pixels.Length);
            else
                for (int y = 0; y < h; ++y)
                    Marshal.Copy(IntPtr.Add(fb.Address, y * fb.RowBytes), pixels, y * stride, stride);
        }

        var loaded = new RawAtlas(w, h, pixels, isPremul, path);
        _rawAtlases[handle] = loaded;
        return loaded;
    }

    private WriteableBitmap GetOrCreateTintedBitmap(uint handle, RawAtlas raw, byte r, byte g, byte b, byte a)
    {
        uint argb = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        var key = (handle, argb);
        if (_tintedBitmaps.TryGetValue(key, out WriteableBitmap? cached)) return cached;

        if (_tintedBitmaps.Count > 64)
        {
            foreach (WriteableBitmap old in _tintedBitmaps.Values) old.Dispose();
            _tintedBitmaps.Clear();
        }

        int stride = raw.Width * 4;
        byte[] dst = new byte[raw.Bgra.Length];
        byte[] src = raw.Bgra;
        for (int i = 0; i < src.Length; i += 4)
        {
            int outA = (src[i + 3] * a) / 255;
            int alphaMul = raw.IsPremul ? a : outA;
            dst[i + 0] = (byte)((src[i + 0] * b * alphaMul) / 65025);
            dst[i + 1] = (byte)((src[i + 1] * g * alphaMul) / 65025);
            dst[i + 2] = (byte)((src[i + 2] * r * alphaMul) / 65025);
            dst[i + 3] = (byte)outA;
        }

        var wb = new WriteableBitmap(new PixelSize(raw.Width, raw.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer fb = wb.Lock())
        {
            if (fb.RowBytes == stride)
                Marshal.Copy(dst, 0, fb.Address, dst.Length);
            else
                for (int y = 0; y < raw.Height; ++y)
                    Marshal.Copy(dst, y * stride, IntPtr.Add(fb.Address, y * fb.RowBytes), stride);
        }
        _tintedBitmaps[key] = wb;
        return wb;
    }

    private void ClearTintedCacheForHandle(uint handle)
    {
        var remove = new List<(uint, uint)>();
        foreach (var k in _tintedBitmaps.Keys)
            if (k.Handle == handle) remove.Add(k);
        foreach (var k in remove)
        {
            _tintedBitmaps[k].Dispose();
            _tintedBitmaps.Remove(k);
        }
    }

    private void DrawFallbackTexts(DrawingContext ctx, UiRuntimeNode node, double ox, double oy, double scale)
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
        foreach (UiRuntimeNode child in node.Children) DrawFallbackTexts(ctx, child, ox, oy, scale);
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
