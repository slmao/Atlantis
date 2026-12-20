using System;

namespace Atlantis.Ui.Core.Layout;

public readonly record struct SafeAreaInsets(float Left = 0f, float Top = 0f, float Right = 0f, float Bottom = 0f)
{
    public static readonly SafeAreaInsets Zero = new(0f, 0f, 0f, 0f);
}

public readonly record struct UiRect(float X, float Y, float Width, float Height)
{
    public static readonly UiRect Empty = new(0f, 0f, 0f, 0f);
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public bool Contains(float px, float py) =>
        !IsEmpty && px >= X && px <= Right && py >= Y && py <= Bottom;

    public UiRect Intersect(UiRect other)
    {
        float x0 = MathF.Max(X, other.X);
        float y0 = MathF.Max(Y, other.Y);
        float x1 = MathF.Min(Right, other.Right);
        float y1 = MathF.Min(Bottom, other.Bottom);
        return x1 > x0 && y1 > y0 ? new UiRect(x0, y0, x1 - x0, y1 - y0) : Empty;
    }
}

public readonly struct UiViewportTransform
{
    public UiViewportTransform(
        float viewportWidth,
        float viewportHeight,
        SafeAreaInsets safeArea,
        UiRect contentRect,
        float referenceWidth,
        float referenceHeight,
        float scaleX,
        float scaleY)
    {
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
        SafeArea = safeArea;
        ContentRect = contentRect;
        ReferenceWidth = referenceWidth;
        ReferenceHeight = referenceHeight;
        ScaleX = scaleX;
        ScaleY = scaleY;
    }

    public float ViewportWidth { get; }
    public float ViewportHeight { get; }
    public SafeAreaInsets SafeArea { get; }
    public UiRect ContentRect { get; }
    public float ReferenceWidth { get; }
    public float ReferenceHeight { get; }
    public float ScaleX { get; }
    public float ScaleY { get; }

    public static UiViewportTransform Create(float viewportWidth, float viewportHeight, SafeAreaInsets safeArea, UiCanvas canvas)
    {
        float vw = MathF.Max(1f, viewportWidth);
        float vh = MathF.Max(1f, viewportHeight);
        float refW = MathF.Max(1f, (float)canvas.ReferenceWidth);
        float refH = MathF.Max(1f, (float)canvas.ReferenceHeight);

        float saL = canvas.RespectSafeArea ? MathF.Max(0f, safeArea.Left) : 0f;
        float saT = canvas.RespectSafeArea ? MathF.Max(0f, safeArea.Top) : 0f;
        float saR = canvas.RespectSafeArea ? MathF.Max(0f, safeArea.Right) : 0f;
        float saB = canvas.RespectSafeArea ? MathF.Max(0f, safeArea.Bottom) : 0f;
        float innerW = MathF.Max(1f, vw - saL - saR);
        float innerH = MathF.Max(1f, vh - saT - saB);

        float sx, sy, cx, cy, cw, ch;
        switch (canvas.Fit)
        {
            case UiCanvasFit.Stretch:
                sx = innerW / refW;
                sy = innerH / refH;
                cx = saL; cy = saT; cw = innerW; ch = innerH;
                break;
            case UiCanvasFit.None:
                sx = 1f; sy = 1f;
                cw = refW; ch = refH;
                cx = saL + (innerW - cw) * 0.5f;
                cy = saT + (innerH - ch) * 0.5f;
                break;
            case UiCanvasFit.Responsive:
                // Logical canvas matches safe-area inner viewport 1:1 for continuous multi-size reflow (Spec 0258 R2).
                sx = 1f; sy = 1f;
                refW = innerW; refH = innerH;
                cx = saL; cy = saT; cw = innerW; ch = innerH;
                break;
            default: // Contain
                float s = MathF.Min(innerW / refW, innerH / refH);
                sx = s; sy = s;
                cw = refW * s;
                ch = refH * s;
                cx = saL + (innerW - cw) * 0.5f;
                cy = saT + (innerH - ch) * 0.5f;
                break;
        }
        return new UiViewportTransform(vw, vh, safeArea, new UiRect(cx, cy, cw, ch), refW, refH, sx, sy);
    }

    public UiRect CanvasRectToScreen(UiRect r) =>
        new(ContentRect.X + r.X * ScaleX, ContentRect.Y + r.Y * ScaleY, r.Width * ScaleX, r.Height * ScaleY);

    // Exact inverse of CanvasRectToScreen; returns false for pointers outside the active content area.
    public bool TryScreenToCanvas(float screenX, float screenY, out float canvasX, out float canvasY)
    {
        if (!ContentRect.Contains(screenX, screenY) || ScaleX <= 0f || ScaleY <= 0f)
        {
            canvasX = 0f;
            canvasY = 0f;
            return false;
        }
        canvasX = (screenX - ContentRect.X) / ScaleX;
        canvasY = (screenY - ContentRect.Y) / ScaleY;
        return true;
    }
}
