using System;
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

public static class UiBatchBuilder
{
    public static void Build(UiRuntimeNode root, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame)
    {
        frame.Clear((uint)MathF.Round(transform.ViewportWidth), (uint)MathF.Round(transform.ViewportHeight));
        EmitRecursive(root, transform, textures, frame, 1f);
    }

    private static void EmitRecursive(UiRuntimeNode node, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, float parentOpacity)
    {
        if (!node.IsVisible || node.ScreenRect.IsEmpty || node.ClipRect.IsEmpty) return;

        float baseOpacity = node.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(node, "opacity", 1.0);
        float opacity = parentOpacity * (node.AnimOpacity ?? baseOpacity);
        if (opacity <= 0f) return;

        UiRect r = node.ScreenRect;
        if (node.AnimOffsetX != 0f || node.AnimOffsetY != 0f || MathF.Abs(node.AnimScale - 1f) > 1e-4f)
        {
            float sw = r.Width * node.AnimScale;
            float sh = r.Height * node.AnimScale;
            float dx = node.AnimOffsetX * transform.ScaleX + (r.Width - sw) * 0.5f;
            float dy = node.AnimOffsetY * transform.ScaleY + (r.Height - sh) * 0.5f;
            r = new UiRect(r.X + dx, r.Y + dy, sw, sh);
        }
        UiRect clip = node.ClipRect;
        // Skip geometry emission for nodes completely outside clip bounds (O(visible) scroll culling).
        bool outsideClip = r.Right <= clip.X || r.X >= clip.Right || r.Bottom <= clip.Y || r.Y >= clip.Bottom;
        string type = node.Source.Type ?? "Panel";

        if (!outsideClip)
        {
            // Background color (with button state & visual animation overrides).
            (float br, float bg, float bb, float ba) = ResolveBackground(node, type);
            if (ba > 0f)
                frame.AddQuad(r.X, r.Y, r.Width, r.Height, 0f, 0f, 0f, 0f, br, bg, bb, ba * opacity, 0u, UiBlendMode.AlphaBlend, clip);

            if (type == "Image")
                EmitImage(node, r, clip, transform, textures, frame, opacity);
            else if (type == "ProgressBar")
                EmitProgressBar(node, r, clip, frame, opacity);

            // Border outline (4 edges).
            float borderW = (float)UiLayoutEngine.GetDouble(node, "borderWidth", 0.0) * MathF.Min(transform.ScaleX, transform.ScaleY);
            if (borderW > 0f)
            {
                (float cr, float cg, float cb, float ca) = UiLayoutEngine.GetVec4(node, "borderColor");
                if (ca > 0f)
                {
                    float a = ca * opacity;
                    frame.AddQuad(r.X, r.Y, r.Width, borderW, 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                    frame.AddQuad(r.X, r.Bottom - borderW, r.Width, borderW, 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                    frame.AddQuad(r.X, r.Y + borderW, borderW, MathF.Max(0f, r.Height - borderW * 2f), 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                    frame.AddQuad(r.Right - borderW, r.Y + borderW, borderW, MathF.Max(0f, r.Height - borderW * 2f), 0f, 0f, 0f, 0f, cr, cg, cb, a, 0u, UiBlendMode.AlphaBlend, clip);
                }
            }

            if ((type == "Text" || type == "Button") && node.TextLayout.Glyphs.Count > 0)
                EmitText(node, type, r, clip, transform, textures, frame, opacity);
        }

        for (int i = 0; i < node.Children.Count; ++i)
            EmitRecursive(node.Children[i], transform, textures, frame, opacity);

        node.Dirty &= ~UiDirtyFlags.Visual;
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
            if ((node.IsHovered || node.IsFocused) && node.TryGetProp("hoverColor", out UiPropValue? hc) && hc is not null)
                return ToColor(hc, 0.25f, 0.30f, 0.38f, 1f);
        }
        if (node.RuntimeBackgroundColorOverride is not null)
            return ToColor(node.RuntimeBackgroundColorOverride, 0f, 0f, 0f, 0f);
        if (node.RuntimeColorOverride is not null && type != "Text")
            return ToColor(node.RuntimeColorOverride, 0f, 0f, 0f, 0f);
        return UiLayoutEngine.GetVec4(node, "backgroundColor");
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

    private static void EmitText(UiRuntimeNode node, string type, UiRect r, UiRect clip, UiViewportTransform transform, IUiTextureResolver textures, UiBatchFrame frame, float opacity)
    {
        string colorProp = type == "Button" ? "textColor" : "color";
        (float cr, float cg, float cb, float ca) = node.HasAnimColor && type == "Text"
            ? (node.AnimColorR, node.AnimColorG, node.AnimColorB, node.AnimColorA)
            : node.RuntimeColorOverride is not null && type == "Text"
                ? ToColor(node.RuntimeColorOverride, 1f, 1f, 1f, 1f)
                : (node.TryGetProp(colorProp, out UiPropValue? cv) && cv is not null ? ToColor(cv, 1f, 1f, 1f, 1f) : (1f, 1f, 1f, 1f));

        float ox = r.X + (type == "Button" ? 8f * transform.ScaleX : 0f);
        float oy = r.Y + (type == "Button" ? MathF.Max(0f, (r.Height - node.TextLayout.Height * transform.ScaleY) * 0.5f) : 0f);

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
