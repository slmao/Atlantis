using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Engine;

// Pure-managed zero-NuGet 8-bit PNG decoder (Grayscale, RGB, Gray+Alpha, RGBA) producing RGBA8 pixels for Vulkan UI textures.
public static class UiPngDecoder
{
    private static ReadOnlySpan<byte> PngSignature => new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static bool TryDecodeRgba8(ReadOnlySpan<byte> pngBytes, out int width, out int height, out byte[] rgba)
    {
        width = 0;
        height = 0;
        rgba = Array.Empty<byte>();
        if (pngBytes.Length < 33 || !pngBytes.Slice(0, 8).SequenceEqual(PngSignature)) return false;

        int pos = 8;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        using var idat = new MemoryStream();
        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if (len > int.MaxValue || dataStart + (int)len + 4 > pngBytes.Length) return false;
            ReadOnlySpan<byte> data = pngBytes.Slice(dataStart, (int)len);

            if (type.SequenceEqual("IHDR"u8))
            {
                if (data.Length < 13) return false;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                bitDepth = data[8];
                colorType = data[9];
                interlace = data[12];
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            pos = dataStart + (int)len + 4;
        }

        if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || bitDepth != 8 || interlace != 0) return false;
        int bpp = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (bpp == 0) return false;

        int stride = width * bpp;
        byte[] raw = new byte[height * (stride + 1)];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            int total = 0;
            while (total < raw.Length)
            {
                int read = zlib.Read(raw, total, raw.Length - total);
                if (read <= 0) return false;
                total += read;
            }
        }

        byte[] recon = new byte[height * stride];
        for (int y = 0; y < height; ++y)
        {
            byte filter = raw[y * (stride + 1)];
            int srcRow = y * (stride + 1) + 1;
            int dstRow = y * stride;
            int prevRow = (y - 1) * stride;
            for (int x = 0; x < stride; ++x)
            {
                byte r = raw[srcRow + x];
                byte a = x >= bpp ? recon[dstRow + x - bpp] : (byte)0;
                byte b = y > 0 ? recon[prevRow + x] : (byte)0;
                byte c = (x >= bpp && y > 0) ? recon[prevRow + x - bpp] : (byte)0;
                recon[dstRow + x] = filter switch
                {
                    0 => r,
                    1 => (byte)(r + a),
                    2 => (byte)(r + b),
                    3 => (byte)(r + ((a + b) >> 1)),
                    4 => (byte)(r + Paeth(a, b, c)),
                    _ => r,
                };
            }
        }

        rgba = new byte[width * height * 4];
        for (int i = 0, p = 0; i < width * height; ++i, p += 4)
        {
            int s = i * bpp;
            switch (colorType)
            {
                case 0:
                    rgba[p] = rgba[p + 1] = rgba[p + 2] = recon[s];
                    rgba[p + 3] = 255;
                    break;
                case 2:
                    rgba[p] = recon[s]; rgba[p + 1] = recon[s + 1]; rgba[p + 2] = recon[s + 2]; rgba[p + 3] = 255;
                    break;
                case 4:
                    rgba[p] = rgba[p + 1] = rgba[p + 2] = recon[s];
                    rgba[p + 3] = recon[s + 1];
                    break;
                case 6:
                    rgba[p] = recon[s]; rgba[p + 1] = recon[s + 1]; rgba[p + 2] = recon[s + 2]; rgba[p + 3] = recon[s + 3];
                    break;
            }
        }
        return true;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}

// Version-keyed GPU texture cache with zero-alloc font-page lookup and deterministic release (Spec 0249 R1, Spec 0252 R9).
public sealed class UiAssetTextureResolver : IUiTextureResolver, IDisposable
{
    private readonly record struct CachedTexture(uint Handle, float Width, float Height);
    private readonly record struct FontPageKey(UiFontAsset Font, int PageIndex);

    private readonly IUiView _uiView;
    private readonly UiProjectCatalog? _catalog;
    private readonly string? _baseDirectory;
    private readonly Dictionary<FontPageKey, CachedTexture> _fontFastCache = new();
    private readonly Dictionary<string, CachedTexture> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedTexture> _imageSourceCache = new(StringComparer.Ordinal);
    private bool _disposed;

    public UiAssetTextureResolver(IUiView uiView, UiProjectCatalog? catalog = null, string? baseDirectory = null)
    {
        _uiView = uiView ?? throw new ArgumentNullException(nameof(uiView));
        _catalog = catalog;
        _baseDirectory = baseDirectory ?? catalog?.BaseDirectory;
    }

    public int ActiveTextureCount => _cache.Count;

    public uint ResolveFontPage(UiFontAsset font, int pageIndex)
    {
        if (_disposed || font is null || pageIndex < 0 || pageIndex >= font.Pages.Count) return 0u;
        var fastKey = new FontPageKey(font, pageIndex);
        if (_fontFastCache.TryGetValue(fastKey, out CachedTexture fastHit)) return fastHit.Handle;

        string versionKey = $"font:{font.Name}:{font.Sha256}:p{pageIndex}";
        if (_cache.TryGetValue(versionKey, out CachedTexture cached))
        {
            _fontFastCache[fastKey] = cached;
            return cached.Handle;
        }

        string? path = _catalog?.ResolveFontPagePath(font, pageIndex);
        if (path is null && !string.IsNullOrEmpty(_baseDirectory))
        {
            string candidate = Path.Combine(_baseDirectory, font.Pages[pageIndex]);
            if (File.Exists(candidate)) path = candidate;
        }
        if (path is null) return 0u;

        CachedTexture uploaded = UploadAndCache(versionKey, path);
        if (uploaded.Handle != 0u) _fontFastCache[fastKey] = uploaded;
        return uploaded.Handle;
    }

    public uint ResolveImage(string imageSource, out float width, out float height)
    {
        width = 1f;
        height = 1f;
        if (_disposed || string.IsNullOrWhiteSpace(imageSource)) return 0u;
        if (_imageSourceCache.TryGetValue(imageSource, out CachedTexture fastImg))
        {
            width = fastImg.Width;
            height = fastImg.Height;
            return fastImg.Handle;
        }

        string? path = _catalog?.ResolveAssetPath(imageSource);
        if (path is null && !string.IsNullOrEmpty(_baseDirectory))
        {
            string candidate = Path.IsPathRooted(imageSource)
                ? imageSource
                : Path.Combine(_baseDirectory, imageSource.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) path = candidate;
        }
        if (path is null) return 0u;

        var info = new FileInfo(path);
        string key = $"img:{Path.GetFullPath(path)}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        if (_cache.TryGetValue(key, out CachedTexture cached))
        {
            _imageSourceCache[imageSource] = cached;
            width = cached.Width;
            height = cached.Height;
            return cached.Handle;
        }

        CachedTexture uploaded = UploadAndCache(key, path);
        if (uploaded.Handle != 0u) _imageSourceCache[imageSource] = uploaded;
        width = uploaded.Width;
        height = uploaded.Height;
        return uploaded.Handle;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (CachedTexture entry in _cache.Values)
            if (entry.Handle != 0u) _uiView.ReleaseTexture(entry.Handle);
        _fontFastCache.Clear();
        _imageSourceCache.Clear();
        _cache.Clear();
    }

    private CachedTexture UploadAndCache(string key, string pngPath)
    {
        byte[] bytes = File.ReadAllBytes(pngPath);
        if (!UiPngDecoder.TryDecodeRgba8(bytes, out int w, out int h, out byte[] rgba))
            return new CachedTexture(0u, 1f, 1f);
        uint handle = _uiView.UploadTextureRgba8((uint)w, (uint)h, rgba);
        var entry = new CachedTexture(handle, w, h);
        if (handle != 0u) _cache[key] = entry;
        return entry;
    }
}
