using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Atlantis.Editor.Model.MaterialEditor;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Atlantis.Editor.MaterialEditor;

internal enum MaterialPreviewShape { Sphere, Cube, Plane }

// Fast CPU PBR material preview renderer + cached local texture decoder for Material Studio.
internal sealed class MaterialPreviewRenderer
{
    private sealed record DecodedPixels(int Width, int Height, byte[] Bgra);
    private readonly Dictionary<string, DecodedPixels?> _pixelCache = new(StringComparer.OrdinalIgnoreCase);

    internal static Bitmap? TryLoadThumbnail(string? localPath, int decodeWidth = 64)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return null;
        string ext = Path.GetExtension(localPath);
        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var stream = File.OpenRead(localPath);
            return Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.MediumQuality);
        }
        catch { return null; }
    }

    internal WriteableBitmap Render(
        MaterialSourceDocument doc,
        MaterialPreviewShape shape,
        float lightYaw,
        float lightPitch,
        string? baseTexturePath,
        int size = 240)
    {
        DecodedPixels? albedoTex = LoadPixels(baseTexturePath);
        var bmp = new WriteableBitmap(
            new PixelSize(size, size), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

        Vector3 lightDir = Vector3.Normalize(new Vector3(
            MathF.Cos(lightPitch) * MathF.Sin(lightYaw),
            MathF.Sin(lightPitch),
            MathF.Cos(lightPitch) * MathF.Cos(lightYaw)));
        Vector3 viewDir = new(0, 0, 1);
        Vector3 halfVec = Vector3.Normalize(lightDir + viewDir);

        Vector3 baseFactor = new(doc.BaseColorR, doc.BaseColorG, doc.BaseColorB);
        Vector3 emissiveFactor = new(doc.EmissiveR, doc.EmissiveG, doc.EmissiveB);
        float metallic = Math.Clamp(doc.Metallic, 0f, 1f);
        float roughness = Math.Clamp(doc.Roughness, 0.04f, 1f);
        bool repeat = doc.AddressMode == MaterialAddressState.Repeat;
        bool nearest = doc.Filter == MaterialFilterMode.Nearest;
        bool useChecker = doc.AlphaMode != MaterialAlphaState.Opaque;

        using var fb = bmp.Lock();
        unsafe
        {
            byte* dst = (byte*)fb.Address;
            int stride = fb.RowBytes;
            float invSize = 2f / size;

            for (int y = 0; y < size; ++y)
            {
                byte* row = dst + y * stride;
                float ny = 1f - (y + 0.5f) * invSize;
                for (int x = 0; x < size; ++x)
                {
                    float nx = (x + 0.5f) * invSize - 1f;
                    Vector3 bg = Background(x, y, useChecker);
                    if (!SampleShape(shape, nx, ny, out Vector3 n, out Vector2 uv))
                    {
                        WritePixel(row + x * 4, bg);
                        continue;
                    }

                    Vector4 texSample = SampleTexture(albedoTex, uv.X, uv.Y, repeat, nearest);
                    Vector3 albedo = baseFactor * new Vector3(texSample.X, texSample.Y, texSample.Z);
                    float alpha = Math.Clamp(doc.BaseColorA * texSample.W, 0f, 1f);

                    if (doc.AlphaMode == MaterialAlphaState.Mask && alpha < doc.AlphaCutoff)
                    {
                        WritePixel(row + x * 4, bg);
                        continue;
                    }

                    Vector3 shaded = Shade(doc, n, lightDir, viewDir, halfVec, albedo, metallic, roughness, emissiveFactor);
                    Vector3 finalLinear = doc.AlphaMode switch
                    {
                        MaterialAlphaState.Blend => Vector3.Lerp(bg, shaded, alpha),
                        MaterialAlphaState.Additive => bg + shaded * alpha,
                        _ => shaded,
                    };

                    // ACES-like filmic curve + sRGB encode for crisp studio preview.
                    Vector3 tonemapped = ToneMap(finalLinear);
                    WritePixel(row + x * 4, tonemapped);
                }
            }
        }
        return bmp;
    }

    private static Vector3 Shade(
        MaterialSourceDocument doc, Vector3 n, Vector3 l, Vector3 v, Vector3 h,
        Vector3 albedo, float metallic, float roughness, Vector3 emissive)
    {
        if (doc.Kind == MaterialShadingKind.UnlitTextured) return albedo;

        float ndl = MathF.Max(0f, Vector3.Dot(n, l));
        float ndv = MathF.Max(0.001f, Vector3.Dot(n, v));
        float ndh = MathF.Max(0f, Vector3.Dot(n, h));

        if (doc.Kind == MaterialShadingKind.LitTextured)
            return albedo * (0.22f + 0.85f * ndl);

        Vector3 f0 = Vector3.Lerp(new Vector3(0.04f), albedo, metallic);
        float a2 = roughness * roughness;
        float specExp = MathF.Max(2f, 2f / (a2 * a2 + 0.002f) - 2f);
        float specD = MathF.Pow(ndh, MathF.Min(specExp, 256f)) * ((specExp + 2f) / 8f) * 0.25f;
        Vector3 fresnel = f0 + (Vector3.One - f0) * MathF.Pow(1f - ndv, 5f);

        Vector3 diffuse = albedo * (1f - metallic) * (ndl * 0.9f + 0.16f);
        // Studio hemisphere IBL approximation for reflections.
        Vector3 r = Vector3.Reflect(-v, n);
        float skyT = Math.Clamp(r.Y * 0.5f + 0.5f, 0f, 1f);
        Vector3 env = Vector3.Lerp(new Vector3(0.09f, 0.10f, 0.13f), new Vector3(0.45f, 0.52f, 0.65f), skyT);
        Vector3 iblSpec = env * fresnel * (1f - roughness * 0.72f);
        Vector3 color = diffuse + fresnel * specD * ndl + iblSpec;

        if (doc.Kind == MaterialShadingKind.PbrClearcoat && doc.ClearcoatFactor > 0f)
        {
            float ccExp = MathF.Max(8f, 128f * (1f - doc.ClearcoatRoughness));
            float ccSpec = MathF.Pow(ndh, ccExp) * doc.ClearcoatFactor * 1.15f;
            color += new Vector3(ccSpec);
        }
        else if (doc.Kind == MaterialShadingKind.PbrSheen)
        {
            float grazing = MathF.Pow(1f - ndv, 2.5f + doc.SheenRoughness * 2f);
            color += new Vector3(doc.SheenColorR, doc.SheenColorG, doc.SheenColorB) * grazing * 0.65f;
        }
        else if (doc.Kind == MaterialShadingKind.PbrAnisotropic)
        {
            float cosR = MathF.Cos(doc.AnisotropyRotation);
            float sinR = MathF.Sin(doc.AnisotropyRotation);
            Vector3 t = Vector3.Normalize(new Vector3(cosR, sinR, 0f) - n * Vector3.Dot(n, new Vector3(cosR, sinR, 0f)));
            float hdt = Vector3.Dot(h, t);
            float stretch = MathF.Abs(doc.AnisotropyFactor);
            float aniso = MathF.Pow(MathF.Max(0f, ndh * (1f - 0.35f * stretch * MathF.Abs(hdt))), 24f) * stretch * 0.55f;
            color += fresnel * aniso;
        }

        return color + emissive;
    }

    private static bool SampleShape(MaterialPreviewShape shape, float x, float y, out Vector3 normal, out Vector2 uv)
    {
        if (shape == MaterialPreviewShape.Plane)
        {
            if (MathF.Abs(x) > 0.82f || MathF.Abs(y) > 0.82f) { normal = default; uv = default; return false; }
            normal = new Vector3(0, 0, 1);
            uv = new Vector2((x + 0.82f) / 1.64f, 1f - (y + 0.82f) / 1.64f);
            return true;
        }
        if (shape == MaterialPreviewShape.Cube)
        {
            if (MathF.Abs(x) > 0.72f || MathF.Abs(y) > 0.72f) { normal = default; uv = default; return false; }
            float bevel = 0.08f;
            float bx = MathF.Max(0f, MathF.Abs(x) - (0.72f - bevel)) / bevel * MathF.Sign(x);
            float by = MathF.Max(0f, MathF.Abs(y) - (0.72f - bevel)) / bevel * MathF.Sign(y);
            normal = Vector3.Normalize(new Vector3(bx * 0.65f, by * 0.65f, 1f));
            uv = new Vector2((x + 0.72f) / 1.44f, 1f - (y + 0.72f) / 1.44f);
            return true;
        }

        const float radius = 0.84f;
        float r2 = x * x + y * y;
        if (r2 > radius * radius) { normal = default; uv = default; return false; }
        float z = MathF.Sqrt(MathF.Max(0f, radius * radius - r2));
        normal = Vector3.Normalize(new Vector3(x, y, z));
        float u = 0.5f + MathF.Atan2(normal.X, normal.Z) / (2f * MathF.PI);
        float v = 0.5f - MathF.Asin(Math.Clamp(normal.Y, -1f, 1f)) / MathF.PI;
        uv = new Vector2(u, v);
        return true;
    }

    private static Vector3 Background(int x, int y, bool checker)
    {
        if (!checker) return new Vector3(0.055f, 0.058f, 0.072f);
        bool light = ((x >> 4) + (y >> 4)) % 2 == 0;
        return light ? new Vector3(0.18f, 0.19f, 0.22f) : new Vector3(0.09f, 0.095f, 0.11f);
    }

    private static Vector4 SampleTexture(DecodedPixels? tex, float u, float v, bool repeat, bool nearest)
    {
        if (tex is null || tex.Width <= 0 || tex.Height <= 0) return Vector4.One;
        u = repeat ? u - MathF.Floor(u) : Math.Clamp(u, 0f, 1f);
        v = repeat ? v - MathF.Floor(v) : Math.Clamp(v, 0f, 1f);
        int x = Math.Clamp((int)(u * (tex.Width - 1) + (nearest ? 0.5f : 0f)), 0, tex.Width - 1);
        int y = Math.Clamp((int)(v * (tex.Height - 1) + (nearest ? 0.5f : 0f)), 0, tex.Height - 1);
        int off = (y * tex.Width + x) * 4;
        static float ToLin(byte c) => MathF.Pow(c / 255f, 2.2f);
        return new Vector4(
            ToLin(tex.Bgra[off + 2]),
            ToLin(tex.Bgra[off + 1]),
            ToLin(tex.Bgra[off + 0]),
            tex.Bgra[off + 3] / 255f);
    }

    private static Vector3 ToneMap(Vector3 linear)
    {
        static float Curve(float c)
        {
            c = MathF.Max(0f, c);
            float mapped = c / (1f + c);
            return MathF.Pow(Math.Clamp(mapped, 0f, 1f), 1f / 2.2f);
        }
        return new Vector3(Curve(linear.X), Curve(linear.Y), Curve(linear.Z));
    }

    private static unsafe void WritePixel(byte* dst, Vector3 srgb)
    {
        dst[0] = (byte)Math.Clamp((int)(srgb.Z * 255f + 0.5f), 0, 255);
        dst[1] = (byte)Math.Clamp((int)(srgb.Y * 255f + 0.5f), 0, 255);
        dst[2] = (byte)Math.Clamp((int)(srgb.X * 255f + 0.5f), 0, 255);
        dst[3] = 255;
    }

    private DecodedPixels? LoadPixels(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        if (_pixelCache.TryGetValue(path, out var cached)) return cached;

        DecodedPixels? decoded = null;
        try
        {
            using var bmp = TryLoadThumbnail(path, 128);
            if (bmp is not null)
            {
                int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height;
                byte[] buf = new byte[w * h * 4];
                unsafe
                {
                    fixed (byte* p = buf)
                        bmp.CopyPixels(new PixelRect(0, 0, w, h), (nint)p, buf.Length, w * 4);
                }
                decoded = new DecodedPixels(w, h, buf);
            }
        }
        catch { decoded = null; }
        _pixelCache[path] = decoded;
        return decoded;
    }
}
