using System;
using System.Numerics;

namespace Atlantis.Engine;

// Spec 0336 R5: pure-managed Catmull-Rom spline distance/feathering & height-mask encoding helpers
// for painting smooth roads, shoulders, and riverbanks into terrain weight/base-blend maps.
public static class TerrainSplineUtility
{
    public static Vector2 EvaluateCatmullRom(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
    {
        float t2 = t * t;
        float t3 = t2 * t;
        return 0.5f * (
            (2f * p1) +
            (-p0 + p2) * t +
            (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
            (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }

    public static int SampleCatmullRom(ReadOnlySpan<Vector2> controlPoints, int subdivisionsPerSegment, Span<Vector2> destination)
    {
        if (controlPoints.Length < 2 || subdivisionsPerSegment < 1) return 0;
        int segs = controlPoints.Length - 1;
        int needed = segs * subdivisionsPerSegment + 1;
        if (destination.Length < needed)
            throw new ArgumentException($"Destination span requires at least {needed} entries.", nameof(destination));

        int written = 0;
        for (int s = 0; s < segs; ++s)
        {
            Vector2 p0 = controlPoints[Math.Max(0, s - 1)];
            Vector2 p1 = controlPoints[s];
            Vector2 p2 = controlPoints[s + 1];
            Vector2 p3 = controlPoints[Math.Min(controlPoints.Length - 1, s + 2)];
            int steps = (s == segs - 1) ? subdivisionsPerSegment + 1 : subdivisionsPerSegment;
            for (int k = 0; k < steps; ++k)
            {
                float t = (float)k / subdivisionsPerSegment;
                destination[written++] = EvaluateCatmullRom(p0, p1, p2, p3, t);
            }
        }
        return written;
    }

    public static float DistanceToPolyline(Vector2 point, ReadOnlySpan<Vector2> polyline)
    {
        if (polyline.Length == 0) return float.PositiveInfinity;
        if (polyline.Length == 1) return Vector2.Distance(point, polyline[0]);
        float bestSq = float.PositiveInfinity;
        for (int i = 0; i < polyline.Length - 1; ++i)
        {
            Vector2 a = polyline[i];
            Vector2 b = polyline[i + 1];
            Vector2 ab = b - a;
            float lenSq = Vector2.Dot(ab, ab);
            float t = lenSq > 1e-8f ? Math.Clamp(Vector2.Dot(point - a, ab) / lenSq, 0f, 1f) : 0f;
            Vector2 closest = a + ab * t;
            float dSq = Vector2.DistanceSquared(point, closest);
            if (dSq < bestSq) bestSq = dSq;
        }
        return MathF.Sqrt(bestSq);
    }

    public static float SmoothBandWeight(float distance, float coreHalfWidth, float featherWidth)
    {
        if (distance <= coreHalfWidth) return 1f;
        if (featherWidth <= 1e-5f) return 0f;
        float t = Math.Clamp((distance - coreHalfWidth) / featherWidth, 0f, 1f);
        return 1f - (t * t * (3f - 2f * t));
    }

    public static void EncodeHeightMaskRgba8(
        float heightY, float heightMinY, float heightMaxY, float blendMask, Span<byte> pixelRgba)
    {
        float span = MathF.Max(heightMaxY - heightMinY, 1e-5f);
        float norm = Math.Clamp((heightY - heightMinY) / span, 0f, 1f);
        int q = (int)MathF.Round(norm * 65535f);
        pixelRgba[0] = (byte)((q >> 8) & 0xFF);
        pixelRgba[1] = (byte)(q & 0xFF);
        pixelRgba[2] = 0;
        pixelRgba[3] = (byte)Math.Clamp((int)MathF.Round(blendMask * 255f), 0, 255);
    }
}
