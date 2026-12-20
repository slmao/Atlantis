using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Runtime;

public enum UiBlendMode : uint
{
    AlphaBlend = 0,
    PremultipliedAlpha = 1,
}

public readonly record struct UiBatchVertex(float X, float Y, float U, float V, float R, float G, float B, float A);

public readonly record struct UiDrawBatch(
    uint FirstIndex,
    uint IndexCount,
    uint TextureHandle,
    UiBlendMode BlendMode,
    int ClipX,
    int ClipY,
    uint ClipWidth,
    uint ClipHeight);

// Reusable growth-only draw batch buffers guaranteeing 0 B/frame steady-state allocations.
public sealed class UiBatchFrame
{
    private UiBatchVertex[] _vertices = new UiBatchVertex[256];
    private uint[] _indices = new uint[384];
    private UiDrawBatch[] _batches = new UiDrawBatch[32];

    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public int BatchCount { get; private set; }
    public uint ViewportWidth { get; internal set; }
    public uint ViewportHeight { get; internal set; }

    public ReadOnlySpan<UiBatchVertex> Vertices => _vertices.AsSpan(0, VertexCount);
    public ReadOnlySpan<uint> Indices => _indices.AsSpan(0, IndexCount);
    public ReadOnlySpan<UiDrawBatch> Batches => _batches.AsSpan(0, BatchCount);

    public void Clear(uint viewportWidth, uint viewportHeight)
    {
        VertexCount = 0;
        IndexCount = 0;
        BatchCount = 0;
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
    }

    public void AddQuad(
        float x, float y, float w, float h,
        float u0, float v0, float u1, float v1,
        float r, float g, float b, float a,
        uint textureHandle, UiBlendMode blendMode, UiRect clip)
    {
        if (w <= 0f || h <= 0f || a <= 0f || clip.IsEmpty) return;
        int cx = Math.Max(0, (int)MathF.Floor(clip.X));
        int cy = Math.Max(0, (int)MathF.Floor(clip.Y));
        uint cw = (uint)Math.Max(0, (int)MathF.Ceiling(clip.Right) - cx);
        uint ch = (uint)Math.Max(0, (int)MathF.Ceiling(clip.Bottom) - cy);
        if (cw == 0 || ch == 0) return;

        EnsureVertices(VertexCount + 4);
        EnsureIndices(IndexCount + 6);

        uint baseV = (uint)VertexCount;
        _vertices[VertexCount++] = new UiBatchVertex(x, y, u0, v0, r, g, b, a);
        _vertices[VertexCount++] = new UiBatchVertex(x + w, y, u1, v0, r, g, b, a);
        _vertices[VertexCount++] = new UiBatchVertex(x + w, y + h, u1, v1, r, g, b, a);
        _vertices[VertexCount++] = new UiBatchVertex(x, y + h, u0, v1, r, g, b, a);

        uint firstIdx = (uint)IndexCount;
        _indices[IndexCount++] = baseV + 0;
        _indices[IndexCount++] = baseV + 1;
        _indices[IndexCount++] = baseV + 2;
        _indices[IndexCount++] = baseV + 0;
        _indices[IndexCount++] = baseV + 2;
        _indices[IndexCount++] = baseV + 3;

        // Coalesce only with the immediately preceding compatible batch to preserve transparent paint order.
        if (BatchCount > 0)
        {
            UiDrawBatch prev = _batches[BatchCount - 1];
            if (prev.TextureHandle == textureHandle &&
                prev.BlendMode == blendMode &&
                prev.ClipX == cx && prev.ClipY == cy &&
                prev.ClipWidth == cw && prev.ClipHeight == ch)
            {
                _batches[BatchCount - 1] = prev with { IndexCount = prev.IndexCount + 6u };
                return;
            }
        }

        EnsureBatches(BatchCount + 1);
        _batches[BatchCount++] = new UiDrawBatch(firstIdx, 6u, textureHandle, blendMode, cx, cy, cw, ch);
    }

    private void EnsureVertices(int need)
    {
        if (_vertices.Length >= need) return;
        Array.Resize(ref _vertices, Math.Max(need, _vertices.Length * 2));
    }

    private void EnsureIndices(int need)
    {
        if (_indices.Length >= need) return;
        Array.Resize(ref _indices, Math.Max(need, _indices.Length * 2));
    }

    private void EnsureBatches(int need)
    {
        if (_batches.Length >= need) return;
        Array.Resize(ref _batches, Math.Max(need, _batches.Length * 2));
    }
}

public interface IUiTextureResolver
{
    uint ResolveFontPage(UiFontAsset font, int pageIndex);
    uint ResolveImage(string imageSource, out float width, out float height);
}

public sealed class NullUiTextureResolver : IUiTextureResolver
{
    public static readonly NullUiTextureResolver Instance = new();
    public uint ResolveFontPage(UiFontAsset font, int pageIndex) => 0u;
    public uint ResolveImage(string imageSource, out float width, out float height) { width = 1f; height = 1f; return 0u; }
}

public readonly record struct UiDragVisualState(
    bool IsActive,
    float ScreenX,
    float ScreenY,
    int ItemCount,
    bool IsHoverValid);

public static class UiBatchBuilder
{
    private static readonly UiFontRegistry FallbackFonts = new();

    [ThreadStatic]
    private static UiTextLayoutResult? s_dropdownOptionLayoutScratch;
    [ThreadStatic]
    private static List<(UiRuntimeNode Node, float ParentOpacity)>? s_overlayScratch;
    [ThreadStatic]
    private static List<(UiRuntimeNode Node, float Opacity)>? s_dropdownScratch;
    [ThreadStatic]
    private static List<UiRuntimeNode>? s_zChildScratch;

    internal static int CompareOverlayOrder(UiRuntimeNode a, UiRuntimeNode b)
    {
        int cmp = (int)a.EffectiveLayer - (int)b.EffectiveLayer;
        if (cmp != 0) return cmp;
        cmp = a.EffectiveZIndex.CompareTo(b.EffectiveZIndex);
        if (cmp != 0) return cmp;
        cmp = a.OpenSequence.CompareTo(b.OpenSequence);
        if (cmp != 0) return cmp;
        return a.TreeOrder.CompareTo(b.TreeOrder);
    }

    public static void Build(
        UiRuntimeNode root,
        UiViewportTransform transform,
        IUiTextureResolver textures,
        UiBatchFrame frame,
        UiFontRegistry? fonts = null,
        in UiDragVisualState dragVisual = default)
    {
        frame.Clear((uint)MathF.Round(transform.ViewportWidth), (uint)MathF.Round(transform.ViewportHeight));
        var overlays = s_overlayScratch ??= new List<(UiRuntimeNode, float)>(16);
        var openDropdowns = s_dropdownScratch ??= new List<(UiRuntimeNode, float)>(4);
        var zScratch = s_zChildScratch ??= new List<UiRuntimeNode>(32);
        overlays.Clear();
        openDropdowns.Clear();
        zScratch.Clear();

        CollectVisibleOverlays(root, root, 1f, overlays);
        EmitRecursive(root, transform, textures, frame, 1f, allowSelfOverlay: true, openDropdowns, zScratch);

        UiRect screenClip = new(0f, 0f, transform.ViewportWidth, transform.ViewportHeight);
        if (overlays.Count > 0)
        {
            SortOverlaysStable(overlays);
            for (int i = 0; i < overlays.Count; ++i)
            {
                var (ov, parentOp) = overlays[i];
                if (ov.EffectiveLayer > UiOverlayLayer.Modal) break;
                if (string.Equals(ov.Source.Type, "Modal", StringComparison.Ordinal))
                    EmitModalBackdrop(ov, screenClip, frame, parentOp);
                EmitRecursive(ov, transform, textures, frame, parentOp, allowSelfOverlay: true, openDropdowns, zScratch);
            }
            if (openDropdowns.Count > 0)
                EmitOpenDropdownList(openDropdowns, transform, textures, frame, fonts ?? FallbackFonts);
            if (dragVisual.IsActive)
                EmitDragGhost(in dragVisual, transform, screenClip, frame);
            for (int i = 0; i < overlays.Count; ++i)
            {
                var (ov, parentOp) = overlays[i];
                if (ov.EffectiveLayer < UiOverlayLayer.Tooltip) continue;
                EmitRecursive(ov, transform, textures, frame, parentOp, allowSelfOverlay: true, openDropdowns, zScratch);
            }
        }
        else
        {
            if (openDropdowns.Count > 0)
                EmitOpenDropdownList(openDropdowns, transform, textures, frame, fonts ?? FallbackFonts);
            if (dragVisual.IsActive)
                EmitDragGhost(in dragVisual, transform, screenClip, frame);
        }
    }

    // Renders a zero-alloc translucent floating drag ghost card above modals and below tooltips (Spec 0264 R1).
    private static void EmitDragGhost(in UiDragVisualState drag, UiViewportTransform transform, UiRect screenClip, UiBatchFrame frame)
    {
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        float w = 54f * scale;
        float h = 54f * scale;
        float x = drag.ScreenX - w * 0.5f;
        float y = drag.ScreenY - h * 0.5f;
        float bw = MathF.Max(1.5f, 2f * scale);
        (float br, float bg, float bb) = drag.IsHoverValid ? (0.22f, 0.88f, 0.54f) : (0.36f, 0.72f, 0.98f);
        frame.AddQuad(x + 3f * scale, y + 4f * scale, w, h, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0.35f, 0u, UiBlendMode.AlphaBlend, screenClip);
        frame.AddQuad(x, y, w, h, 0f, 0f, 0f, 0f, 0.14f, 0.20f, 0.30f, 0.82f, 0u, UiBlendMode.AlphaBlend, screenClip);
        frame.AddQuad(x, y, w, bw, 0f, 0f, 0f, 0f, br, bg, bb, 0.96f, 0u, UiBlendMode.AlphaBlend, screenClip);
        frame.AddQuad(x, y + h - bw, w, bw, 0f, 0f, 0f, 0f, br, bg, bb, 0.96f, 0u, UiBlendMode.AlphaBlend, screenClip);
        frame.AddQuad(x, y + bw, bw, MathF.Max(0f, h - bw * 2f), 0f, 0f, 0f, 0f, br, bg, bb, 0.96f, 0u, UiBlendMode.AlphaBlend, screenClip);
        frame.AddQuad(x + w - bw, y + bw, bw, MathF.Max(0f, h - bw * 2f), 0f, 0f, 0f, 0f, br, bg, bb, 0.96f, 0u, UiBlendMode.AlphaBlend, screenClip);
        if (drag.ItemCount > 1)
        {
            float badge = 14f * scale;
            frame.AddQuad(x + w - badge * 0.7f, y - badge * 0.3f, badge, badge, 0f, 0f, 0f, 0f, 0.96f, 0.68f, 0.20f, 0.98f, 0u, UiBlendMode.AlphaBlend, screenClip);
        }
    }

    private static void CollectVisibleOverlays(UiRuntimeNode root, UiRuntimeNode node, float parentOpacity, List<(UiRuntimeNode Node, float ParentOpacity)> overlays)
    {
        if (!node.IsVisible) return;
        float baseOpacity = node.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(node, "opacity", 1.0);
        float opacity = parentOpacity * (node.AnimOpacity ?? baseOpacity);
        if (opacity <= 0f) return;

        if (node.IsOverlayRoot && !ReferenceEquals(node, root))
            overlays.Add((node, parentOpacity));

        for (int i = 0; i < node.Children.Count; ++i)
            CollectVisibleOverlays(root, node.Children[i], opacity, overlays);
    }

    private static void SortOverlaysStable(List<(UiRuntimeNode Node, float ParentOpacity)> overlays)
    {
        for (int i = 1; i < overlays.Count; ++i)
        {
            var cur = overlays[i];
            int j = i - 1;
            while (j >= 0 && CompareOverlayOrder(overlays[j].Node, cur.Node) > 0)
            {
                overlays[j + 1] = overlays[j];
                j--;
            }
            overlays[j + 1] = cur;
        }
    }

    private static void EmitModalBackdrop(UiRuntimeNode modal, UiRect screenClip, UiBatchFrame frame, float parentOpacity)
    {
        float baseOp = modal.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(modal, "opacity", 1.0);
        float opacity = parentOpacity * (modal.AnimOpacity ?? baseOp);
        if (opacity <= 0f) return;
        (float r, float g, float b, float a) = modal.TryGetProp("backdropColor", out UiPropValue? bc) && bc is not null
            ? ToColor(bc, 0.02f, 0.03f, 0.06f, 0.68f)
            : (0.02f, 0.03f, 0.06f, 0.68f);
        if (a > 0f)
            frame.AddQuad(screenClip.X, screenClip.Y, screenClip.Width, screenClip.Height, 0f, 0f, 0f, 0f, r, g, b, a * opacity, 0u, UiBlendMode.AlphaBlend, screenClip);
    }

    private static void EmitRecursive(
        UiRuntimeNode node,
        UiViewportTransform transform,
        IUiTextureResolver textures,
        UiBatchFrame frame,
        float parentOpacity,
        bool allowSelfOverlay,
        List<(UiRuntimeNode Node, float Opacity)> openDropdowns,
        List<UiRuntimeNode> zScratch)
    {
        if (!node.IsVisible || node.ScreenRect.IsEmpty || node.ClipRect.IsEmpty) return;
        if (node.IsOverlayRoot && !allowSelfOverlay) return;

        float baseOpacity = node.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(node, "opacity", 1.0);
        float opacity = parentOpacity * (node.AnimOpacity ?? baseOpacity);
        if (node.IsDraggingSource) opacity *= 0.55f;
        if (opacity <= 0f) return;

        UiRect r = node.ScreenRect;
        UiRect clip = node.ClipRect;
        if (node.IsDragPreviewActive)
        {
            r = new UiRect(node.DragPreviewScreenX - r.Width * 0.5f, node.DragPreviewScreenY - r.Height * 0.5f, r.Width, r.Height);
            clip = new UiRect(0f, 0f, transform.ViewportWidth, transform.ViewportHeight);
        }
        if (node.AnimOffsetX != 0f || node.AnimOffsetY != 0f || MathF.Abs(node.AnimScale - 1f) > 1e-4f)
        {
            float sw = r.Width * node.AnimScale;
            float sh = r.Height * node.AnimScale;
            float dx = node.AnimOffsetX * transform.ScaleX + (r.Width - sw) * 0.5f;
            float dy = node.AnimOffsetY * transform.ScaleY + (r.Height - sh) * 0.5f;
            r = new UiRect(r.X + dx, r.Y + dy, sw, sh);
        }
        // Skip geometry emission for nodes completely outside clip bounds (O(visible) scroll culling).
        bool outsideClip = r.Right <= clip.X || r.X >= clip.Right || r.Bottom <= clip.Y || r.Y >= clip.Bottom;
        string type = node.Source.Type ?? "Panel";
        if (type == "Dropdown" && node.IsDropdownOpen) openDropdowns.Add((node, opacity));

        if (!outsideClip)
        {
            // Background color (with button/control state & visual animation overrides).
            (float br, float bg, float bb, float ba) = ResolveBackground(node, type);
            if (ba > 0f)
                frame.AddQuad(r.X, r.Y, r.Width, r.Height, 0f, 0f, 0f, 0f, br, bg, bb, ba * opacity, 0u, UiBlendMode.AlphaBlend, clip);

            if (type == "Image")
                EmitImage(node, r, clip, transform, textures, frame, opacity);
            else if (type == "ProgressBar")
                EmitProgressBar(node, r, clip, frame, opacity);
            else if (type == "Toggle")
                EmitToggle(node, r, clip, transform, frame, opacity);
            else if (type == "Slider")
                EmitSlider(node, r, clip, transform, frame, opacity);
            else if (type == "Dropdown")
                EmitDropdownHeaderDecor(r, clip, transform, frame, opacity);
            else if (type == "InputField")
                EmitInputFieldDecor(node, r, clip, transform, frame, opacity);
            else if (type is "Window" or "Modal")
                EmitWindowHeader(node, type, r, clip, transform, textures, frame, opacity);

            // Border outline (4 edges; supports transient controller overrides, overlay chrome, and focused/selected accent).
            bool hasBorderProp = node.TryGetProp("borderWidth", out _);
            float defaultOverlayBorder = type is "Window" or "Popup" or "Modal" or "Tooltip" ? 1f : 0f;
            float baseBorderW = node.RuntimeBorderWidthOverride ?? (hasBorderProp ? (float)UiLayoutEngine.GetDouble(node, "borderWidth", 0.0) : defaultOverlayBorder);
            float borderW = baseBorderW * MathF.Min(transform.ScaleX, transform.ScaleY);
            (float cr, float cg, float cb, float ca) = node.RuntimeBorderColorOverride is { } rbc
                ? ToColor(rbc, 0f, 0f, 0f, 0f)
                : (node.TryGetProp("borderColor", out UiPropValue? bcp) && bcp is not null
                    ? ToColor(bcp, 0f, 0f, 0f, 0f)
                    : (defaultOverlayBorder > 0f ? (0.28f, 0.36f, 0.52f, 0.92f) : (0f, 0f, 0f, 0f)));
            if (node.DropHighlight == UiDropHighlightKind.Valid)
            {
                borderW = MathF.Max(borderW, 2.5f * MathF.Min(transform.ScaleX, transform.ScaleY));
                (cr, cg, cb, ca) = (0.22f, 0.88f, 0.54f, 1f);
            }
            else if (node.DropHighlight == UiDropHighlightKind.Invalid)
            {
                borderW = MathF.Max(borderW, 2.5f * MathF.Min(transform.ScaleX, transform.ScaleY));
                (cr, cg, cb, ca) = (0.95f, 0.34f, 0.34f, 0.96f);
            }
            else if (node.IsSelected)
            {
                borderW = MathF.Max(borderW, 2f * MathF.Min(transform.ScaleX, transform.ScaleY));
                (cr, cg, cb, ca) = (0.24f, 0.72f, 0.98f, 1f);
            }
            else if (node.IsFocused && type is "InputField" or "Dropdown" or "Slider" or "Toggle")
            {
                borderW = MathF.Max(borderW, 1.5f * MathF.Min(transform.ScaleX, transform.ScaleY));
                (cr, cg, cb, ca) = (0.35f, 0.65f, 1f, 0.95f);
            }
            if (borderW > 0f && ca > 0f)
            {
                float a = ca * opacity;
                frame.AddQuad(r.X, r.Y, r.Width, borderW, 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                frame.AddQuad(r.X, r.Bottom - borderW, r.Width, borderW, 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                frame.AddQuad(r.X, r.Y + borderW, borderW, MathF.Max(0f, r.Height - borderW * 2f), 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                frame.AddQuad(r.Right - borderW, r.Y + borderW, borderW, MathF.Max(0f, r.Height - borderW * 2f), 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
            }

            if (type is "Text" or "Button" or "Toggle" or "Dropdown" or "InputField" or "Tooltip" && node.TextLayout.Glyphs.Count > 0)
                EmitText(node, type, r, clip, transform, textures, frame, opacity);
        }

        int childCount = node.Children.Count;
        if (childCount > 1 && HasNonUniformZIndex(node.Children))
        {
            int start = zScratch.Count;
            for (int i = 0; i < childCount; ++i) zScratch.Add(node.Children[i]);
            for (int i = start + 1; i < start + childCount; ++i)
            {
                UiRuntimeNode cur = zScratch[i];
                int j = i - 1;
                while (j >= start && zScratch[j].EffectiveZIndex > cur.EffectiveZIndex)
                {
                    zScratch[j + 1] = zScratch[j];
                    j--;
                }
                zScratch[j + 1] = cur;
            }
            for (int i = start; i < start + childCount; ++i)
                EmitRecursive(zScratch[i], transform, textures, frame, opacity, allowSelfOverlay: false, openDropdowns, zScratch);
            zScratch.RemoveRange(start, childCount);
        }
        else
        {
            for (int i = 0; i < childCount; ++i)
                EmitRecursive(node.Children[i], transform, textures, frame, opacity, allowSelfOverlay: false, openDropdowns, zScratch);
        }

        node.Dirty &= ~UiDirtyFlags.Visual;
    }

    private static bool HasNonUniformZIndex(List<UiRuntimeNode> children)
    {
        int first = children[0].EffectiveZIndex;
        for (int i = 1; i < children.Count; ++i)
            if (children[i].EffectiveZIndex != first) return true;
        return false;
    }

    private static void EmitWindowHeader(UiRuntimeNode node, string type, UiRect r, UiRect clip, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, float opacity)
    {
        float headerCanvasH = MathF.Max(0f, (float)UiLayoutEngine.GetDouble(node, "headerHeight", 36.0));
        if (headerCanvasH <= 0f) return;
        float headerPx = MathF.Min(r.Height, headerCanvasH * transform.ScaleY);
        (float hr, float hg, float hb, float ha) = node.TryGetProp("headerColor", out UiPropValue? hc) && hc is not null
            ? ToColor(hc, 0.14f, 0.17f, 0.25f, 0.98f)
            : (type == "Modal" ? (0.15f, 0.18f, 0.27f, 0.98f) : (0.13f, 0.16f, 0.24f, 0.98f));
        if (ha > 0f)
            frame.AddQuad(r.X, r.Y, r.Width, headerPx, 0f, 0f, 0f, 0f, hr, hg, hb, ha * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        frame.AddQuad(r.X, r.Y + headerPx - 1f, r.Width, 1f, 0f, 0f, 0f, 0f, 0.28f, 0.34f, 0.46f, 0.75f * opacity, 0u, UiBlendMode.AlphaBlend, clip);

        if (node.TextLayout.Glyphs.Count > 0)
        {
            (float tr, float tg, float tb, float ta) = node.TryGetProp("titleColor", out UiPropValue? tc) && tc is not null
                ? ToColor(tc, 0.96f, 0.98f, 1f, 1f)
                : (0.96f, 0.98f, 1f, 1f);
            float ox = r.X + 12f * transform.ScaleX;
            float oy = r.Y + MathF.Max(0f, (headerPx - node.TextLayout.Height * transform.ScaleY) * 0.5f);
            var glyphs = node.TextLayout.Glyphs;
            for (int i = 0; i < glyphs.Count; ++i)
            {
                UiTextGlyphPlacement gp = glyphs[i];
                uint tex = textures.ResolveFontPage(gp.Font, gp.Glyph.Page);
                frame.AddQuad(ox + gp.X * transform.ScaleX, oy + gp.Y * transform.ScaleY, gp.Glyph.Width * gp.Scale * transform.ScaleX, gp.Glyph.Height * gp.Scale * transform.ScaleY,
                    gp.Glyph.U0, gp.Glyph.V0, gp.Glyph.U1, gp.Glyph.V1, tr, tg, tb, ta * opacity, tex, UiBlendMode.AlphaBlend, clip);
            }
        }

        UiRect cb = node.CloseButtonScreenRect;
        if (!cb.IsEmpty)
        {
            frame.AddQuad(cb.X, cb.Y, cb.Width, cb.Height, 0f, 0f, 0f, 0f, 0.24f, 0.27f, 0.36f, 0.90f * opacity, 0u, UiBlendMode.AlphaBlend, clip);
            float barW = MathF.Max(2f, cb.Width * 0.48f);
            float barH = MathF.Max(1.5f, cb.Height * 0.11f);
            frame.AddQuad(cb.X + (cb.Width - barW) * 0.5f, cb.Y + (cb.Height - barH) * 0.5f, barW, barH, 0f, 0f, 0f, 0f, 0.92f, 0.94f, 0.98f, 0.95f * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        }
    }

    private static (float R, float G, float B, float A) ResolveBackground(UiRuntimeNode node, string type)
    {
        if (node.HasAnimColor && type != "Text")
            return (node.AnimColorR, node.AnimColorG, node.AnimColorB, node.AnimColorA);
        if (type == "Button")
        {
            if (node.IsDisabled && node.TryGetProp("disabledColor", out UiPropValue? dc) && dc is not null)
                return ToColor(dc, 0.2f, 0.2f, 0.2f, 0.6f);
            if (node.IsPressed && node.TryGetProp("pressedColor", out UiPropValue? pc) && pc is not null)
                return ToColor(pc, 0.15f, 0.20f, 0.28f, 1f);
            if (node.IsSelected)
                return (0.18f, 0.34f, 0.56f, 0.96f);
            if ((node.IsHovered || node.IsFocused) && node.TryGetProp("hoverColor", out UiPropValue? hc) && hc is not null)
                return ToColor(hc, 0.25f, 0.30f, 0.38f, 1f);
        }
        if (type is "Dropdown" or "InputField")
        {
            if (node.IsDisabled && node.TryGetProp("disabledColor", out UiPropValue? dc) && dc is not null)
                return ToColor(dc, 0.2f, 0.2f, 0.2f, 0.6f);
            var bg = UiLayoutEngine.GetVec4(node, "backgroundColor");
            if (bg.W > 0f) return bg;
            return (0.10f, 0.12f, 0.16f, 0.96f);
        }
        if (node.RuntimeBackgroundColorOverride is not null)
            return ToColor(node.RuntimeBackgroundColorOverride, 0f, 0f, 0f, 0f);
        if (node.RuntimeColorOverride is not null && type != "Text")
            return ToColor(node.RuntimeColorOverride, 0f, 0f, 0f, 0f);
        var authored = UiLayoutEngine.GetVec4(node, "backgroundColor");
        if (authored.W > 0f) return authored;
        return type switch
        {
            "Window" or "Modal" => (0.11f, 0.13f, 0.19f, 0.97f),
            "Popup" => (0.12f, 0.14f, 0.20f, 0.98f),
            "Tooltip" => (0.07f, 0.09f, 0.14f, 0.96f),
            _ => authored,
        };
    }

    private static void EmitImage(UiRuntimeNode node, UiRect r, UiRect clip, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, float opacity)
    {
        string src = UiLayoutEngine.GetString(node, "source", string.Empty);
        uint handle = textures.ResolveImage(src, out float texW, out float texH);
        (float tr, float tg, float tb, float ta) = node.TryGetProp("tint", out UiPropValue? tv) && tv is not null ? ToColor(tv, 1f, 1f, 1f, 1f) : (1f, 1f, 1f, 1f);
        UiBlendMode blend = UiLayoutEngine.GetString(node, "blendMode", "alpha") == "premultiplied" ? UiBlendMode.PremultipliedAlpha : UiBlendMode.AlphaBlend;

        (float sl, float st, float sr, float sb) = UiLayoutEngine.GetVec4(node, "sliceInsets");
        if (sl <= 0f && st <= 0f && sr <= 0f && sb <= 0f)
        {
            frame.AddQuad(r.X, r.Y, r.Width, r.Height, 0f, 0f, 1f, 1f, tr, tg, tb, ta * opacity, handle, blend, clip);
            return;
        }

        // 9-slice tessellation preserving corner texel sizes.
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        float pxL = MathF.Min(sl * scale, r.Width * 0.5f);
        float pxR = MathF.Min(sr * scale, r.Width * 0.5f);
        float pxT = MathF.Min(st * scale, r.Height * 0.5f);
        float pxB = MathF.Min(sb * scale, r.Height * 0.5f);
        float uL = texW > 0f ? Math.Clamp(sl / texW, 0f, 0.5f) : 0f;
        float uR = texW > 0f ? Math.Clamp(1f - sr / texW, 0.5f, 1f) : 1f;
        float vT = texH > 0f ? Math.Clamp(st / texH, 0f, 0.5f) : 0f;
        float vB = texH > 0f ? Math.Clamp(1f - sb / texH, 0.5f, 1f) : 1f;

        Span<float> xs = stackalloc float[] { r.X, r.X + pxL, r.Right - pxR, r.Right };
        Span<float> ys = stackalloc float[] { r.Y, r.Y + pxT, r.Bottom - pxB, r.Bottom };
        Span<float> us = stackalloc float[] { 0f, uL, uR, 1f };
        Span<float> vs = stackalloc float[] { 0f, vT, vB, 1f };

        for (int row = 0; row < 3; ++row)
        {
            for (int col = 0; col < 3; ++col)
            {
                frame.AddQuad(xs[col], ys[row], xs[col + 1] - xs[col], ys[row + 1] - ys[row],
                    us[col], vs[row], us[col + 1], vs[row + 1],
                    tr, tg, tb, ta * opacity, handle, blend, clip);
            }
        }
    }

    private static void EmitProgressBar(UiRuntimeNode node, UiRect r, UiRect clip, UiBatchFrame frame, float opacity)
    {
        float frac = (float)Math.Clamp(node.GetEffectiveProgress(), 0.0, 1.0);
        (float tr, float tg, float tb, float ta) = node.TryGetProp("trackColor", out UiPropValue? tc) && tc is not null ? ToColor(tc, 0.08f, 0.1f, 0.14f, 0.9f) : (0.08f, 0.1f, 0.14f, 0.9f);
        (float fr, float fg, float fb, float fa) = node.TryGetProp("fillColor", out UiPropValue? fc) && fc is not null ? ToColor(fc, 0.2f, 0.82f, 0.96f, 1f) : (0.2f, 0.82f, 0.96f, 1f);
        frame.AddQuad(r.X, r.Y, r.Width, r.Height, 0f, 0f, 0f, 0f, tr, tg, tb, ta * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        if (frac > 0f)
        {
            string dir = UiLayoutEngine.GetString(node, "direction", "leftToRight");
            UiRect fill = dir switch
            {
                "rightToLeft" => new UiRect(r.Right - r.Width * frac, r.Y, r.Width * frac, r.Height),
                "bottomToTop" => new UiRect(r.X, r.Bottom - r.Height * frac, r.Width, r.Height * frac),
                "topToBottom" => new UiRect(r.X, r.Y, r.Width, r.Height * frac),
                _ => new UiRect(r.X, r.Y, r.Width * frac, r.Height),
            };
            frame.AddQuad(fill.X, fill.Y, fill.Width, fill.Height, 0f, 0f, 0f, 0f, fr, fg, fb, fa * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        }
    }

    private static void EmitToggle(UiRuntimeNode node, UiRect r, UiRect clip, UiViewportTransform transform, UiBatchFrame frame, float opacity)
    {
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        float trackW = MathF.Min(r.Width * 0.5f, 40f * scale);
        float trackH = MathF.Min(r.Height * 0.72f, 22f * scale);
        float tx = r.X + 4f * scale;
        float ty = r.Y + (r.Height - trackH) * 0.5f;
        bool isOn = node.GetEffectiveChecked();
        (float cr, float cg, float cb, float ca) = node.IsDisabled
            ? (node.TryGetProp("disabledColor", out UiPropValue? dc) && dc is not null ? ToColor(dc, 0.2f, 0.2f, 0.2f, 0.6f) : (0.2f, 0.2f, 0.2f, 0.6f))
            : isOn
                ? (node.TryGetProp("onColor", out UiPropValue? oc) && oc is not null ? ToColor(oc, 0.22f, 0.72f, 0.46f, 1f) : (0.22f, 0.72f, 0.46f, 1f))
                : (node.TryGetProp("offColor", out UiPropValue? fc) && fc is not null ? ToColor(fc, 0.20f, 0.23f, 0.30f, 1f) : (0.20f, 0.23f, 0.30f, 1f));
        frame.AddQuad(tx, ty, trackW, trackH, 0f, 0f, 0f, 0f, cr, cg, cb, ca * opacity, 0u, UiBlendMode.AlphaBlend, clip);

        float pad = 3f * scale;
        float knob = MathF.Max(4f, trackH - pad * 2f);
        float kx = isOn ? (tx + trackW - pad - knob) : (tx + pad);
        (float kr, float kg, float kb, float ka) = node.TryGetProp("knobColor", out UiPropValue? kc) && kc is not null ? ToColor(kc, 0.96f, 0.98f, 1f, 1f) : (0.96f, 0.98f, 1f, 1f);
        frame.AddQuad(kx, ty + pad, knob, knob, 0f, 0f, 0f, 0f, kr, kg, kb, ka * opacity, 0u, UiBlendMode.AlphaBlend, clip);
    }

    private static void EmitSlider(UiRuntimeNode node, UiRect r, UiRect clip, UiViewportTransform transform, UiBatchFrame frame, float opacity)
    {
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        double min = UiLayoutEngine.GetDouble(node, "min", 0.0);
        double max = UiLayoutEngine.GetDouble(node, "max", 1.0);
        double val = node.GetEffectiveSliderValue();
        float frac = max > min ? (float)Math.Clamp((val - min) / (max - min), 0.0, 1.0) : 0f;

        float trackH = MathF.Max(4f, MathF.Min(r.Height * 0.35f, 8f * scale));
        float ty = r.Y + (r.Height - trackH) * 0.5f;
        (float tr, float tg, float tb, float ta) = node.TryGetProp("trackColor", out UiPropValue? tc) && tc is not null ? ToColor(tc, 0.14f, 0.16f, 0.22f, 1f) : (0.14f, 0.16f, 0.22f, 1f);
        (float fr, float fg, float fb, float fa) = node.IsDisabled
            ? (0.35f, 0.38f, 0.44f, 0.7f)
            : (node.TryGetProp("fillColor", out UiPropValue? fc) && fc is not null ? ToColor(fc, 0.24f, 0.60f, 0.96f, 1f) : (0.24f, 0.60f, 0.96f, 1f));
        frame.AddQuad(r.X, ty, r.Width, trackH, 0f, 0f, 0f, 0f, tr, tg, tb, ta * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        if (frac > 0f)
            frame.AddQuad(r.X, ty, r.Width * frac, trackH, 0f, 0f, 0f, 0f, fr, fg, fb, fa * opacity, 0u, UiBlendMode.AlphaBlend, clip);

        float thumbW = MathF.Max(8f, 14f * scale);
        float thumbH = MathF.Max(12f, MathF.Min(r.Height * 0.85f, 20f * scale));
        float thumbX = Math.Clamp(r.X + r.Width * frac - thumbW * 0.5f, r.X, MathF.Max(r.X, r.Right - thumbW));
        float thumbY = r.Y + (r.Height - thumbH) * 0.5f;
        (float hr, float hg, float hb, float ha) = node.TryGetProp("thumbColor", out UiPropValue? hc) && hc is not null ? ToColor(hc, 0.95f, 0.97f, 1f, 1f) : (0.95f, 0.97f, 1f, 1f);
        frame.AddQuad(thumbX, thumbY, thumbW, thumbH, 0f, 0f, 0f, 0f, hr, hg, hb, ha * opacity, 0u, UiBlendMode.AlphaBlend, clip);
    }

    private static void EmitDropdownHeaderDecor(UiRect r, UiRect clip, UiViewportTransform transform, UiBatchFrame frame, float opacity)
    {
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        float cw = 8f * scale;
        float ch = 4f * scale;
        frame.AddQuad(r.Right - 14f * scale - cw * 0.5f, r.Y + (r.Height - ch) * 0.5f, cw, ch, 0f, 0f, 0f, 0f, 0.72f, 0.78f, 0.88f, 0.95f * opacity, 0u, UiBlendMode.AlphaBlend, clip);
    }

    private static void EmitInputFieldDecor(UiRuntimeNode node, UiRect r, UiRect clip, UiViewportTransform transform, UiBatchFrame frame, float opacity)
    {
        float scale = MathF.Min(transform.ScaleX, transform.ScaleY);
        bool readOnly = UiLayoutEngine.GetBool(node, "readOnly", false);
        if (!string.IsNullOrEmpty(node.ImePreeditText))
        {
            // Highlight active IME composition underline below text.
            float ulW = MathF.Min(r.Width - 16f * scale, MathF.Max(18f * scale, node.TextLayout.Width * transform.ScaleX));
            frame.AddQuad(r.X + 10f * scale, r.Bottom - 5f * scale, ulW, 2f * scale, 0f, 0f, 0f, 0f, 0.96f, 0.76f, 0.28f, 0.95f * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        }
        if (node.IsFocused && !node.IsDisabled && !readOnly)
        {
            float textW = node.GetEffectiveText().Length > 0 || !string.IsNullOrEmpty(node.ImePreeditText)
                ? node.TextLayout.Width * transform.ScaleX
                : 0f;
            float cx = MathF.Min(r.Right - 8f * scale, r.X + 10f * scale + textW + 2f * scale);
            float ch = MathF.Max(12f * scale, r.Height - 12f * scale);
            (float cr, float cg, float cb, float ca) = node.TryGetProp("caretColor", out UiPropValue? cc) && cc is not null ? ToColor(cc, 0.36f, 0.76f, 1f, 1f) : (0.36f, 0.76f, 1f, 1f);
            frame.AddQuad(cx, r.Y + (r.Height - ch) * 0.5f, 2f * scale, ch, 0f, 0f, 0f, 0f, cr, cg, cb, ca * opacity, 0u, UiBlendMode.AlphaBlend, clip);
        }
    }

    // Renders open Dropdown option popups in a late pass above Modal and below Tooltip (ADR 0293 D4, ADR 0297 D1).
    private static void EmitOpenDropdownList(List<(UiRuntimeNode Node, float Opacity)> openDropdowns, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, UiFontRegistry fonts)
    {
        UiRect screenClip = new(0f, 0f, transform.ViewportWidth, transform.ViewportHeight);
        for (int d = 0; d < openDropdowns.Count; ++d)
        {
            var (node, opacity) = openDropdowns[d];
            IReadOnlyList<string> opts = node.GetEffectiveOptions();
            if (opts.Count == 0) continue;

            UiRect r = node.ScreenRect;
            float itemH = MathF.Max(26f * transform.ScaleY, r.Height);
            float popupH = itemH * opts.Count;
            float popupY = r.Bottom + popupH <= transform.ViewportHeight ? r.Bottom : MathF.Max(0f, r.Y - popupH);

            (float pr, float pg, float pb, float pa) = node.TryGetProp("popupBackgroundColor", out UiPropValue? pc) && pc is not null ? ToColor(pc, 0.12f, 0.14f, 0.20f, 0.98f) : (0.12f, 0.14f, 0.20f, 0.98f);
            (float hr, float hg, float hb, float ha) = node.TryGetProp("hoverColor", out UiPropValue? hc) && hc is not null ? ToColor(hc, 0.24f, 0.34f, 0.50f, 1f) : (0.24f, 0.34f, 0.50f, 1f);
            (float tr, float tg, float tb, float ta) = node.TryGetProp("textColor", out UiPropValue? tc) && tc is not null ? ToColor(tc, 1f, 1f, 1f, 1f) : (1f, 1f, 1f, 1f);
            frame.AddQuad(r.X, popupY, r.Width, popupH, 0f, 0f, 0f, 0f, pr, pg, pb, pa * opacity, 0u, UiBlendMode.AlphaBlend, screenClip);

            int selIdx = node.GetEffectiveSelectedIndex();
            float fontSize = (float)UiLayoutEngine.GetDouble(node, "fontSize", 16.0);
            UiFontAsset font = fonts.Resolve(UiLayoutEngine.GetString(node, "font", "default"));
            for (int i = 0; i < opts.Count; ++i)
            {
                float iy = popupY + i * itemH;
                if (i == node.DropdownHighlightIndex || i == selIdx)
                    frame.AddQuad(r.X, iy, r.Width, itemH, 0f, 0f, 0f, 0f, hr, hg, hb, (i == node.DropdownHighlightIndex ? ha : ha * 0.6f) * opacity, 0u, UiBlendMode.AlphaBlend, screenClip);
                UiTextLayoutResult scratch = s_dropdownOptionLayoutScratch ??= new UiTextLayoutResult();
                UiTextLayout.Layout(opts[i], fonts, font, fontSize, MathF.Max(8f, node.CanvasRect.Width - 20f), UiWrapMode.None, UiTextAlign.Left, 1.2f, node.Id, scratch);
                float ox = r.X + 10f * transform.ScaleX;
                float oy = iy + MathF.Max(0f, (itemH - scratch.Height * transform.ScaleY) * 0.5f);
                for (int g = 0; g < scratch.Glyphs.Count; ++g)
                {
                    UiTextGlyphPlacement gp = scratch.Glyphs[g];
                    uint tex = textures.ResolveFontPage(gp.Font, gp.Glyph.Page);
                    frame.AddQuad(ox + gp.X * transform.ScaleX, oy + gp.Y * transform.ScaleY, gp.Glyph.Width * gp.Scale * transform.ScaleX, gp.Glyph.Height * gp.Scale * transform.ScaleY,
                        gp.Glyph.U0, gp.Glyph.V0, gp.Glyph.U1, gp.Glyph.V1, tr, tg, tb, ta * opacity, tex, UiBlendMode.AlphaBlend, screenClip);
                }
            }
        }
    }

    private static void EmitText(UiRuntimeNode node, string type, UiRect r, UiRect clip, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, float opacity)
    {
        bool showingPlaceholder = (type == "InputField" && node.GetEffectiveText().Length == 0 && string.IsNullOrEmpty(node.ImePreeditText)) ||
                                  (type == "Dropdown" && node.GetEffectiveSelectedIndex() < 0);
        string colorProp = showingPlaceholder ? "placeholderColor" : (type == "Text" ? "color" : "textColor");
        (float cr, float cg, float cb, float ca) = node.HasAnimColor && type == "Text"
            ? (node.AnimColorR, node.AnimColorG, node.AnimColorB, node.AnimColorA)
            : node.RuntimeColorOverride is not null && type == "Text"
                ? ToColor(node.RuntimeColorOverride, 1f, 1f, 1f, 1f)
                : (node.TryGetProp(colorProp, out UiPropValue? cv) && cv is not null
                    ? ToColor(cv, showingPlaceholder ? 0.58f : 1f, showingPlaceholder ? 0.63f : 1f, showingPlaceholder ? 0.72f : 1f, 1f)
                    : (showingPlaceholder ? (0.58f, 0.63f, 0.72f, 1f) : (1f, 1f, 1f, 1f)));

        float offsetX = type switch { "Button" => 8f, "Toggle" => 50f, "Dropdown" or "InputField" => 10f, "Tooltip" => UiLayoutEngine.GetOverlayAwarePadding(node, type).L, _ => 0f };
        float offsetY = type == "Tooltip" ? UiLayoutEngine.GetOverlayAwarePadding(node, type).T * transform.ScaleY : (type == "Text" ? 0f : MathF.Max(0f, (r.Height - node.TextLayout.Height * transform.ScaleY) * 0.5f));
        float ox = r.X + offsetX * transform.ScaleX;
        float oy = r.Y + offsetY;

        var glyphs = node.TextLayout.Glyphs;
        for (int i = 0; i < glyphs.Count; ++i)
        {
            UiTextGlyphPlacement gp = glyphs[i];
            uint tex = textures.ResolveFontPage(gp.Font, gp.Glyph.Page);
            float gx = ox + gp.X * transform.ScaleX;
            float gy = oy + gp.Y * transform.ScaleY;
            float gw = gp.Glyph.Width * gp.Scale * transform.ScaleX;
            float gh = gp.Glyph.Height * gp.Scale * transform.ScaleY;
            frame.AddQuad(gx, gy, gw, gh, gp.Glyph.U0, gp.Glyph.V0, gp.Glyph.U1, gp.Glyph.V1, cr, cg, cb, ca * opacity, tex, UiBlendMode.AlphaBlend, clip);
        }
    }

    private static (float R, float G, float B, float A) ToColor(UiPropValue v, float dr, float dg, float db, float da)
    {
        if (v.Kind != UiPropKind.Vec4) return (dr, dg, db, da);
        var s = v.AsVec4();
        return ((float)s[0], (float)s[1], (float)s[2], (float)s[3]);
    }
}
