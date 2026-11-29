using System;

namespace Atlantis.Editor.Model;

public readonly record struct ViewportMarquee(int Left, int Top, int Right, int Bottom)
{
    public bool HasArea => Right > Left && Bottom > Top;

    public static bool ContainsPixel(int width, int height, int x, int y) =>
        x >= 0 && x < width && y >= 0 && y < height;

    public static ViewportMarquee Clip(int width, int height, int x, int y, int endX, int endY)
    {
        endX = Math.Clamp(endX, 0, width - 1);
        endY = Math.Clamp(endY, 0, height - 1);
        return new(Math.Min(x, endX), Math.Min(y, endY), Math.Max(x, endX), Math.Max(y, endY));
    }
}
