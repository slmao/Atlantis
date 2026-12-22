using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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

// Studio Avalonia canvas rendering dot grid, pixel rulers, exact UiBatchFrame textured atlases, corner selection handles, and snap guides (Spec 0250 R3).
public sealed class UiCanvasControl : Control
{
    private const double RulerSize = 22.0;

    private static readonly IBrush DotBrush = UiEditorTheme.Alpha(0x2A, 0x94A3B8);
    private static readonly IBrush ArtboardBg = UiEditorTheme.Solid(0x131823);
    private static readonly IBrush ShadowBrush = UiEditorTheme.Alpha(0x55, 0x000000);
    private static readonly IBrush HandleFill = UiEditorTheme.Ink;
    private static readonly IBrush HudBg = UiEditorTheme.Alpha(0xE0, 0x14161C);
    private static readonly IBrush BannerErrBg = UiEditorTheme.Alpha(0xE6, 0x7A2424);
    private static readonly IBrush SafeTagBg = UiEditorTheme.Alpha(0xC0, 0x0F1014);
    private static readonly IBrush DragBadgeBg = UiEditorTheme.Alpha(0xEB, 0x111216);

    private static readonly Pen RulerLinePen = new(UiEditorTheme.Solid(0x252833), 1);
    private static readonly Pen RulerTickPen = new(UiEditorTheme.Solid(0x3E4456), 1);
    private static readonly Pen ArtboardBorderPen = new(UiEditorTheme.Solid(0x3B4254), 1);
    private static readonly Pen SafeAreaPen = new(UiEditorTheme.Alpha(0xB8, 0x60C8FF), 1, new DashStyle(new double[] { 4, 4 }, 0));
    private static readonly Pen SelectionPen = new(UiEditorTheme.Solid(0x4C8BF5), 2);
    private static readonly Pen MultiSelectionPen = new(UiEditorTheme.Solid(0x38BDF8), 1.5, new DashStyle(new double[] { 4, 2 }, 0));
    private static readonly Pen ConflictPen = new(UiEditorTheme.Error, 2, new DashStyle(new double[] { 4, 2 }, 0));
    private static readonly Pen StretchAxisPen = new(UiEditorTheme.Alpha(0xCC, 0x38BDF8), 1.5, new DashStyle(new double[] { 3, 2 }, 0));
    private static readonly Pen HandleBorderPen = new(UiEditorTheme.Primary, 1.5);
    private static readonly Pen DragPreviewPen = new(UiEditorTheme.Warning, 2, new DashStyle(new double[] { 4, 3 }, 0));
    private static readonly Pen SnapGuidePen = new(UiEditorTheme.Solid(0xFF6EC7), 1);
    private static readonly Pen HudBorderPen = new(UiEditorTheme.LineStrong, 1);
    private static readonly Pen DragBadgePen = new(UiEditorTheme.Warning, 1);
    private static readonly Pen AtlasOkBorderPen = new(UiEditorTheme.SuccessBorder, 1);
    private static readonly Pen PlayBorderPen = new(UiEditorTheme.WarningBorder, 1);

    private static readonly Typeface UiTypeface = new(UiEditorTheme.UiFont);
    private static readonly Typeface MonoTypeface = new(UiEditorTheme.MonoFont);

    private readonly record struct RawAtlas(int Width, int Height, byte[] Bgra, bool IsPremul, string Path);

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Dictionary<uint, RawAtlas> _rawAtlases = new();
    private readonly Dictionary<(uint Handle, uint Argb), WriteableBitmap> _tintedBitmaps = new();
    private bool _pointerDown;

    // Suppresses grid, rulers, HUD pills, safe-area chrome, and selection handles for pixel-exact parity captures (Spec 0252).
    public bool HideEditorGuides { get; set; }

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
        context.FillRectangle(UiEditorTheme.StageBg, bounds);
        if (bounds.Width < 32 || bounds.Height < 32) return;

        if (!HideEditorGuides && _workspace.ShowGrid) DrawDotGrid(context, bounds);

        if (_workspace.PreviewInstance is not { } instance)
        {
            if (!HideEditorGuides) DrawRulers(context, bounds, 0, 0, 1, 1280, 720);
            return;
        }

        UiViewportTransform vt = instance.ViewportTransform;
        (double ox, double oy, double scale) = HideEditorGuides
            ? (0.0, 0.0, Math.Min(bounds.Width / Math.Max(1f, vt.ViewportWidth), bounds.Height / Math.Max(1f, vt.ViewportHeight)))
            : ComputeFit(bounds, vt.ViewportWidth, vt.ViewportHeight);
        Rect vpRect = new(ox, oy, vt.ViewportWidth * scale, vt.ViewportHeight * scale);

        if (!HideEditorGuides)
            context.FillRectangle(ShadowBrush, new Rect(vpRect.X + 4, vpRect.Y + 8, vpRect.Width, vpRect.Height), 4);
        context.FillRectangle(ArtboardBg, vpRect);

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
                            context.FillRectangle(new SolidColorBrush(Color.FromArgb(a, r, g, bl)), q);
                        }
                    }
                }
            }
        }

        if (!drewTexturedGlyphs && _workspace.ProjectCatalog?.HasBakedFonts != true)
            DrawFallbackTexts(context, instance.Root, ox, oy, scale);

        if (HideEditorGuides) return;

        context.DrawRectangle(null, ArtboardBorderPen, vpRect);

        if (_workspace.ShowSafeAreaOverlay)
        {
            SafeAreaInsets sa = vt.SafeArea;
            Rect safeRect = new(
                ox + sa.Left * scale,
                oy + sa.Top * scale,
                Math.Max(0, (vt.ViewportWidth - sa.Left - sa.Right) * scale),
                Math.Max(0, (vt.ViewportHeight - sa.Top - sa.Bottom) * scale));
            context.DrawRectangle(null, SafeAreaPen, safeRect);
            var safeFt = new FormattedText("Safe Area", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 9.5, UiEditorTheme.CyanText);
            Rect tagRect = new(safeRect.Right - safeFt.Width - 10, safeRect.Bottom - safeFt.Height - 6, safeFt.Width + 8, safeFt.Height + 3);
            if (tagRect.Width > 0 && tagRect.X >= safeRect.X)
            {
                context.FillRectangle(SafeTagBg, tagRect, 3);
                context.DrawText(safeFt, new Point(tagRect.X + 4, tagRect.Y + 1.5));
            }
        }

        if (_workspace.Mode == UiEditorMode.Edit && _workspace.SelectedNodeIds.Count > 0)
        {
            foreach (string selItem in _workspace.SelectedNodeIds)
            {
                if (string.Equals(selItem, _workspace.SelectedNodeId, StringComparison.Ordinal)) continue;
                if (instance.FindNode(selItem) is not { } extraNode) continue;
                Rect er = ToControlRect(extraNode.ScreenRect, ox, oy, scale);
                context.DrawRectangle(null, extraNode.LayoutInfo.HasConflict ? ConflictPen : MultiSelectionPen, er);
            }
            if (_workspace.SelectedNodeId is { } selId && instance.FindNode(selId) is { } selNode)
            {
                Rect sr = ToControlRect(selNode.ScreenRect, ox, oy, scale);
                context.DrawRectangle(null, selNode.LayoutInfo.HasConflict ? ConflictPen : SelectionPen, sr);
                DrawSelectionChrome(context, sr, selNode, _workspace.SelectedNodeIds.Count);
            }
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
            DrawHudPill(context, new Point(Math.Max(RulerSize + 8, dr.X), Math.Max(RulerSize + 36, dr.Y - 24)),
                drag.ConstraintSummary, DragBadgeBg, DragBadgePen, UiEditorTheme.WarningText);
        }

        DrawRulers(context, bounds, ox, oy, scale, vt.ViewportWidth, vt.ViewportHeight);
        DrawTopHud(context, vt, scale);

        if (_workspace.PreviewError is { } err)
        {
            DrawHudPill(context, new Point(RulerSize + 12, bounds.Height - 36),
                $"Last good preview: r{_workspace.LastGoodRevision} | Error: {err}",
                BannerErrBg, new Pen(UiEditorTheme.Error, 1), UiEditorTheme.Ink);
        }
    }

    private static void DrawDotGrid(DrawingContext ctx, Rect bounds)
    {
        const double step = 18.0;
        for (double y = RulerSize + 10; y < bounds.Height; y += step)
            for (double x = RulerSize + 10; x < bounds.Width; x += step)
                ctx.FillRectangle(DotBrush, new Rect(x, y, 1.5, 1.5));
    }

    private static void DrawRulers(DrawingContext ctx, Rect bounds, double ox, double oy, double scale, float vw, float vh)
    {
        // Top X ruler strip.
        Rect rx = new(RulerSize, 0, Math.Max(0, bounds.Width - RulerSize), RulerSize);
        ctx.FillRectangle(UiEditorTheme.RulerBg, rx);
        ctx.DrawLine(RulerLinePen, new Point(RulerSize, RulerSize - 0.5), new Point(bounds.Width, RulerSize - 0.5));

        // Left Y ruler strip.
        Rect ry = new(0, RulerSize, RulerSize, Math.Max(0, bounds.Height - RulerSize));
        ctx.FillRectangle(UiEditorTheme.RulerBg, ry);
        ctx.DrawLine(RulerLinePen, new Point(RulerSize - 0.5, RulerSize), new Point(RulerSize - 0.5, bounds.Height));

        double step = scale < 0.45 ? 200 : 100;
        using (ctx.PushClip(rx))
        {
            for (double px = 0; px <= vw + 0.5; px += step)
            {
                double sx = Math.Round(ox + px * scale) + 0.5;
                if (sx < RulerSize || sx > bounds.Width) continue;
                ctx.DrawLine(RulerTickPen, new Point(sx, 12), new Point(sx, RulerSize));
                var ft = new FormattedText(((int)px).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 9.5, UiEditorTheme.Subtle);
                ctx.DrawText(ft, new Point(sx + 3, 2));
            }
        }

        using (ctx.PushClip(ry))
        {
            for (double py = 0; py <= vh + 0.5; py += step)
            {
                double sy = Math.Round(oy + py * scale) + 0.5;
                if (sy < RulerSize || sy > bounds.Height) continue;
                ctx.DrawLine(RulerTickPen, new Point(12, sy), new Point(RulerSize, sy));
                var ft = new FormattedText(((int)py).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 9, UiEditorTheme.Subtle);
                ctx.DrawText(ft, new Point(2, sy + 2));
            }
        }

        // Top-left corner square.
        Rect corner = new(0, 0, RulerSize, RulerSize);
        ctx.FillRectangle(UiEditorTheme.RulerBg, corner);
        ctx.DrawRectangle(null, RulerLinePen, corner);
        var pxLabel = new FormattedText("px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 9, UiEditorTheme.Dim);
        ctx.DrawText(pxLabel, new Point((RulerSize - pxLabel.Width) * 0.5, (RulerSize - pxLabel.Height) * 0.5));
    }

    private void DrawTopHud(DrawingContext ctx, UiViewportTransform vt, double scale)
    {
        double x = RulerSize + 12;
        double y = RulerSize + 10;
        bool hasBaked = _workspace.ProjectCatalog?.HasBakedFonts == true;
        string atlasText = hasBaked ? "● OFL .afont · GPU Parity" : "● Fallback Font";
        x += DrawHudPill(ctx, new Point(x, y), atlasText, HudBg, hasBaked ? AtlasOkBorderPen : HudBorderPen,
            hasBaked ? UiEditorTheme.SuccessText : UiEditorTheme.Muted) + 6;

        string vpText = $"{(int)vt.ViewportWidth}×{(int)vt.ViewportHeight} · {_workspace.Locale} · {(int)Math.Round(scale * 100)}%";
        x += DrawHudPill(ctx, new Point(x, y), vpText, HudBg, HudBorderPen, UiEditorTheme.Muted) + 6;

        if (_workspace.IsPlaytestActive)
        {
            DrawHudPill(ctx, new Point(x, y), $"▶ Playtest · Draft r{_workspace.Revision} Preserved",
                UiEditorTheme.Alpha(0xEB, 0x2E2310), PlayBorderPen, UiEditorTheme.WarningText);
        }
    }

    private static void DrawSelectionChrome(DrawingContext ctx, Rect sr, UiRuntimeNode selNode, int selectedCount)
    {
        const double hs = 7.0;
        double half = hs * 0.5;
        Point[] corners =
        {
            new(sr.Left - half, sr.Top - half),
            new(sr.Right - half, sr.Top - half),
            new(sr.Left - half, sr.Bottom - half),
            new(sr.Right - half, sr.Bottom - half),
        };
        foreach (Point c in corners)
        {
            Rect hr = new(c.X, c.Y, hs, hs);
            ctx.FillRectangle(HandleFill, hr, 1.5f);
            ctx.DrawRectangle(null, HandleBorderPen, hr, 1.5f);
        }

        // Show subtle stretch indicators along stretched/filled axes and display live per-axis size sources (Spec 0258 R4).
        UiResolvedLayoutInfo li = selNode.LayoutInfo;
        if (li.WidthSource is UiSizeSource.AnchorStretch or UiSizeSource.ParentFill or UiSizeSource.StackGrow or UiSizeSource.GridAutoColumn && sr.Width > 16)
        {
            double cy = sr.Top + sr.Height * 0.5;
            ctx.DrawLine(StretchAxisPen, new Point(sr.Left + 4, cy), new Point(sr.Right - 4, cy));
        }
        if (li.HeightSource is UiSizeSource.AnchorStretch or UiSizeSource.ParentFill or UiSizeSource.StackGrow && sr.Height > 16)
        {
            double cx = sr.Left + sr.Width * 0.5;
            ctx.DrawLine(StretchAxisPen, new Point(cx, sr.Top + 4), new Point(cx, sr.Bottom - 4));
        }

        string anchor = selNode.TryGetProp("anchor", out UiPropValue? ap) && ap is not null && ap.Kind == UiPropKind.String
            ? ap.AsString()
            : "topLeft";
        string summary = UiEditorWorkspaceModel.FormatLayoutSummary(selNode);
        string multiTag = selectedCount > 1 ? $" (+{selectedCount - 1} sel)" : "";
        var ft = new FormattedText($"{selNode.Id}{multiTag} · {anchor} · {summary}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 10, Brushes.White);
        double ly = sr.Top - ft.Height - 6;
        if (ly < RulerSize + 36) ly = sr.Top + 4;
        Rect pill = new(sr.Left, ly, ft.Width + 10, ft.Height + 4);
        ctx.FillRectangle(li.HasConflict ? BannerErrBg : UiEditorTheme.Primary, pill, 3);
        ctx.DrawText(ft, new Point(pill.X + 5, pill.Y + 2));
    }

    private static double DrawHudPill(DrawingContext ctx, Point origin, string text, IBrush bg, Pen border, IBrush fg)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 10.5, fg);
        Rect rect = new(origin.X, origin.Y, ft.Width + 16, ft.Height + 7);
        ctx.FillRectangle(bg, rect, 6f);
        ctx.DrawRectangle(null, border, rect, 6f);
        ctx.DrawText(ft, new Point(origin.X + 8, origin.Y + 3.5));
        return rect.Width;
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

        HandleCanvasPointerPress(vx, vy, e.KeyModifiers);
    }

    // Handles canvas hit-testing with Ctrl (toggle) and Shift (range) multi-select modifiers (Spec 0275 R1).
    internal void HandleCanvasPointerPress(float vx, float vy, KeyModifiers modifiers)
    {
        string? hitId = _workspace.HitTestNodeAtScreenPoint(vx, vy);
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            if (hitId is not null) _workspace.ToggleSelectNode(hitId);
            return;
        }
        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            if (hitId is not null)
                _workspace.SelectNodeRange(_workspace.GetHierarchy().Select(static h => h.NodeId).ToList(), hitId);
            return;
        }
        if (hitId is not null)
        {
            _workspace.SelectNode(hitId);
            _workspace.BeginCanvasDrag(hitId, vx, vy, out _);
        }
        else
        {
            _workspace.ClearSelection();
        }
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
                var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface,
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

    private (double OffsetX, double OffsetY, double Scale) ComputeFit(Rect bounds, float vw, float vh)
    {
        double leftPad = RulerSize + 24;
        double topPad = RulerSize + 44;
        double rightPad = 24;
        double bottomPad = 42;
        double aw = Math.Max(1, bounds.Width - leftPad - rightPad);
        double ah = Math.Max(1, bounds.Height - topPad - bottomPad);
        double fitScale = Math.Min(aw / Math.Max(1f, vw), ah / Math.Max(1f, vh));
        double scale = _workspace.ZoomFactor ?? fitScale;
        double ox = leftPad + (aw - vw * scale) * 0.5;
        double oy = topPad + (ah - vh * scale) * 0.5;
        return (ox, oy, scale);
    }

    private static Rect ToControlRect(UiRect r, double ox, double oy, double scale) =>
        new(ox + r.X * scale, oy + r.Y * scale, Math.Max(1, r.Width * scale), Math.Max(1, r.Height * scale));
}
