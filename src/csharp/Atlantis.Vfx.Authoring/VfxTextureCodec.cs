using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Atlantis.Vfx.Authoring;

public sealed record VfxTextureInfo(
    string Format,
    int Width,
    int Height,
    int MipCount,
    string ColorSpace,
    string DataLayout);

// Pure-managed zero-NuGet inspector & RGBA8 decoder for VFX sprite/atlas textures (.png and cooked .atex v3 RGBA8)
// (Spec 0316 R2 / ADR 0350 D3). Matches C++ src/asset_system/src/texture_artifact.cpp byte-for-byte.
public static class VfxTextureCodec
{
    public const int MaxTextureDimension = 2048;
    public const int MobileMaxTextureDimension = 1024;
    public const long DesktopMaxPackageTextureVramBytes = 64L * 1024L * 1024L;
    public const long MobileMaxPackageTextureVramBytes = 16L * 1024L * 1024L;
    public const uint MaxPackageTextureSlots = 63u;

    private const int MaxInspectDimension = 8192;
    private const int AtexHeaderSize = 40;
    private const uint AtexSchemaVersionV3 = 3u;
    private const uint AtexSchemaVersionLookLut = 4u;

    private static ReadOnlySpan<byte> PngSignature => new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static ReadOnlySpan<byte> AtexMagic => new byte[] { (byte)'A', (byte)'T', (byte)'L', (byte)'T', (byte)'E', (byte)'X', 0, 0 };

    public static bool IsSupportedTextureFileName(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase));

    public static bool TryInspect(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        out VfxTextureInfo? info,
        out string? errorCode,
        out string? errorMessage)
    {
        return TryDecodeInternal(bytes, fileNameOrPath, decodePixels: false, maxDimension: MaxInspectDimension,
            out info, out _, out errorCode, out errorMessage);
    }

    public static bool TryDecodeRgba8(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        out VfxTextureInfo? info,
        out byte[] rgba,
        out string? errorCode,
        out string? errorMessage,
        int maxDimension = MaxTextureDimension)
    {
        return TryDecodeInternal(bytes, fileNameOrPath, decodePixels: true, maxDimension: maxDimension,
            out info, out rgba, out errorCode, out errorMessage);
    }

    private static bool TryDecodeInternal(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        bool decodePixels,
        int maxDimension,
        out VfxTextureInfo? info,
        out byte[] rgba,
        out string? errorCode,
        out string? errorMessage)
    {
        info = null;
        rgba = Array.Empty<byte>();
        errorCode = null;
        errorMessage = null;

        if (bytes.Length >= 8 && bytes.Slice(0, 8).SequenceEqual(PngSignature))
        {
            return TryDecodePng(bytes, decodePixels, maxDimension, out info, out rgba, out errorCode, out errorMessage);
        }
        if (bytes.Length >= 8 && bytes.Slice(0, 8).SequenceEqual(AtexMagic))
        {
            return TryDecodeAtex(bytes, decodePixels, maxDimension, out info, out rgba, out errorCode, out errorMessage);
        }

        string ext = Path.GetExtension(fileNameOrPath ?? string.Empty);
        errorCode = "InvalidTextureAsset";
        errorMessage = $"Texture '{fileNameOrPath}' ({ext}) is neither a valid 8-bit PNG nor an Atlantis .atex v3 binary.";
        return false;
    }

    private static bool TryDecodeAtex(
        ReadOnlySpan<byte> bytes,
        bool decodePixels,
        int maxDimension,
        out VfxTextureInfo? info,
        out byte[] rgba,
        out string? errorCode,
        out string? errorMessage)
    {
        info = null;
        rgba = Array.Empty<byte>();
        errorCode = null;
        errorMessage = null;

        if (bytes.Length < AtexHeaderSize)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Truncated .atex binary ({bytes.Length} B < {AtexHeaderSize} B header).";
            return false;
        }

        uint schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        if (schemaVersion == AtexSchemaVersionLookLut)
        {
            errorCode = "UnsupportedAtexDataLayout";
            errorMessage = "Cooked .atex schema v4 (LookLutRgba16Float) cannot be bound as a VFX RGBA8 sprite texture.";
            return false;
        }
        if (schemaVersion != AtexSchemaVersionV3)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Unsupported .atex schema version {schemaVersion} (expected {AtexSchemaVersionV3}).";
            return false;
        }

        uint width = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        if (width == 0u || height == 0u || width > MaxInspectDimension || height > MaxInspectDimension)
        {
            errorCode = "TextureDimensionExceeded";
            errorMessage = $"Cooked .atex dimensions {width}x{height} are outside valid range 1..{MaxInspectDimension}.";
            return false;
        }

        uint formatField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
        string colorSpace;
        if (formatField == 0u) colorSpace = "unorm";
        else if (formatField == 1u) colorSpace = "srgb";
        else
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Unknown .atex colorSpace format field {formatField}.";
            return false;
        }

        uint mipCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4));
        uint maxMips = FullMipChainLength(width, height);
        if (mipCount == 0u || mipCount > maxMips)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Invalid .atex mipCount {mipCount} for {width}x{height} (expected 1..{maxMips}).";
            return false;
        }

        uint pixelDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        uint pixelDataSizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(32, 4));
        uint dataLayoutField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(36, 4));
        if (dataLayoutField == 1u)
        {
            errorCode = "UnsupportedAtexDataLayout";
            errorMessage = "Cooked .atex uses BC7 block layout; VFX textures require uncompressed RGBA8 (.atex Rgba8 or 8-bit .png).";
            return false;
        }
        if (dataLayoutField != 0u)
        {
            errorCode = "UnsupportedAtexDataLayout";
            errorMessage = $"Unsupported .atex dataLayout {dataLayoutField} (VFX requires 0 = Rgba8).";
            return false;
        }

        ulong expectedChainBytes = ComputeRgba8MipChainBytes(width, height, mipCount);
        if (pixelDataOffset != AtexHeaderSize ||
            pixelDataSizeBytes != expectedChainBytes ||
            (ulong)bytes.Length != (ulong)AtexHeaderSize + expectedChainBytes)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Corrupt .atex payload size ({bytes.Length} B; expected {AtexHeaderSize + expectedChainBytes} B for {width}x{height} RGBA8 x {mipCount} mip(s)).";
            return false;
        }

        if (decodePixels && (width > (uint)maxDimension || height > (uint)maxDimension))
        {
            errorCode = "TextureDimensionExceeded";
            errorMessage = $"Texture dimensions {width}x{height} exceed maximum {maxDimension}x{maxDimension}.";
            return false;
        }

        info = new VfxTextureInfo("atex", (int)width, (int)height, (int)mipCount, colorSpace, "rgba8");
        if (decodePixels)
        {
            int level0Bytes = checked((int)((ulong)width * height * 4UL));
            rgba = bytes.Slice(AtexHeaderSize, level0Bytes).ToArray();
        }
        return true;
    }

    private static bool TryDecodePng(
        ReadOnlySpan<byte> pngBytes,
        bool decodePixels,
        int maxDimension,
        out VfxTextureInfo? info,
        out byte[] rgba,
        out string? errorCode,
        out string? errorMessage)
    {
        info = null;
        rgba = Array.Empty<byte>();
        errorCode = null;
        errorMessage = null;

        if (pngBytes.Length < 33)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = "Truncated PNG header.";
            return false;
        }

        int pos = 8;
        int width = 0;
        int height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlace = 0;
        bool sawIhdr = false;
        bool sawIend = false;
        using var idat = new MemoryStream();

        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            int dataStart = pos + 8;
            if (len > int.MaxValue || dataStart + (long)len + 4 > pngBytes.Length)
            {
                errorCode = "InvalidTextureAsset";
                errorMessage = "Corrupt PNG chunk length exceeds buffer bounds.";
                return false;
            }
            ReadOnlySpan<byte> data = pngBytes.Slice(dataStart, (int)len);

            if (type.SequenceEqual("IHDR"u8))
            {
                if (data.Length < 13)
                {
                    errorCode = "InvalidTextureAsset";
                    errorMessage = "Truncated PNG IHDR chunk.";
                    return false;
                }
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                bitDepth = data[8];
                colorType = data[9];
                interlace = data[12];
                sawIhdr = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawIend = true;
                break;
            }

            pos = dataStart + (int)len + 4;
        }

        if (!sawIhdr || !sawIend || idat.Length == 0)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = "PNG is missing required IHDR, IDAT, or IEND chunks.";
            return false;
        }
        if (width <= 0 || height <= 0 || width > MaxInspectDimension || height > MaxInspectDimension)
        {
            errorCode = "TextureDimensionExceeded";
            errorMessage = $"PNG dimensions {width}x{height} are outside valid range 1..{MaxInspectDimension}.";
            return false;
        }
        if (bitDepth != 8 || interlace != 0)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Unsupported PNG encoding (bitDepth={bitDepth}, interlace={interlace}); VFX requires non-interlaced 8-bit PNG.";
            return false;
        }
        int bpp = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (bpp == 0)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Unsupported PNG colorType {colorType}; VFX requires 8-bit Grayscale, RGB, Gray+Alpha, or RGBA.";
            return false;
        }

        // Always validate the zlib scanline stream so truncated/corrupt PNGs fail validation even during inspect.
        if (decodePixels && (width > maxDimension || height > maxDimension))
        {
            errorCode = "TextureDimensionExceeded";
            errorMessage = $"PNG dimensions {width}x{height} exceed maximum {maxDimension}x{maxDimension}.";
            return false;
        }

        int stride = checked(width * bpp);
        byte[] raw = new byte[checked(height * (stride + 1))];
        try
        {
            idat.Position = 0;
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
            int total = 0;
            while (total < raw.Length)
            {
                int read = zlib.Read(raw, total, raw.Length - total);
                if (read <= 0)
                {
                    errorCode = "InvalidTextureAsset";
                    errorMessage = $"Corrupt PNG IDAT stream (decompressed {total} B < expected {raw.Length} B).";
                    return false;
                }
                total += read;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            errorCode = "InvalidTextureAsset";
            errorMessage = $"Failed to decompress PNG IDAT payload: {ex.Message}";
            return false;
        }

        info = new VfxTextureInfo("png", width, height, 1, "srgb", "rgba8");
        if (!decodePixels)
        {
            return true;
        }

        byte[] recon = new byte[checked(height * stride)];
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

        rgba = new byte[checked(width * height * 4)];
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
                    rgba[p] = recon[s];
                    rgba[p + 1] = recon[s + 1];
                    rgba[p + 2] = recon[s + 2];
                    rgba[p + 3] = 255;
                    break;
                case 4:
                    rgba[p] = rgba[p + 1] = rgba[p + 2] = recon[s];
                    rgba[p + 3] = recon[s + 1];
                    break;
                case 6:
                    rgba[p] = recon[s];
                    rgba[p + 1] = recon[s + 1];
                    rgba[p + 2] = recon[s + 2];
                    rgba[p + 3] = recon[s + 3];
                    break;
            }
        }

        return true;
    }

    private static uint FullMipChainLength(uint width, uint height)
    {
        if (width == 0u || height == 0u) return 0u;
        uint levels = 0u;
        for (uint size = Math.Max(width, height); size != 0u; size >>= 1) ++levels;
        return levels;
    }

    private static ulong ComputeRgba8MipChainBytes(uint width, uint height, uint mipCount)
    {
        ulong total = 0UL;
        for (uint i = 0u; i < mipCount; ++i)
        {
            uint w = Math.Max(1u, width >> (int)i);
            uint h = Math.Max(1u, height >> (int)i);
            total += (ulong)w * h * 4UL;
        }
        return total;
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
