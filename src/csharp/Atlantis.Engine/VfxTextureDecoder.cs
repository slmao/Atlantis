using System;
using System.Buffers.Binary;

namespace Atlantis.Engine;

// Pure-runtime, zero-authoring, zero-NuGet RGBA8 decoder for staged VFX package textures (.png and .atex v3 Rgba8)
// (Spec 0316 R3 / ADR 0350 D2-D3). Matches C++ src/asset_system/src/texture_artifact.cpp byte-for-byte.
public static class VfxTextureDecoder
{
    public const int MaxTextureDimension = 2048;

    private const int AtexHeaderSize = 40;
    private const uint AtexSchemaVersionV3 = 3u;
    private const uint AtexSchemaVersionLookLut = 4u;

    private static ReadOnlySpan<byte> PngSignature => new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static ReadOnlySpan<byte> AtexMagic => new byte[] { (byte)'A', (byte)'T', (byte)'L', (byte)'T', (byte)'E', (byte)'X', 0, 0 };

    public static bool TryDecodeRgba8(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        out int width,
        out int height,
        out byte[] rgba,
        out string? error)
    {
        width = 0;
        height = 0;
        rgba = Array.Empty<byte>();
        error = null;

        if (bytes.Length >= 8 && bytes.Slice(0, 8).SequenceEqual(PngSignature))
        {
            try
            {
                if (!UiPngDecoder.TryDecodeRgba8(bytes, out width, out height, out rgba))
                {
                    error = $"Failed to decode 8-bit PNG VFX texture '{fileNameOrPath}'.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                width = 0;
                height = 0;
                rgba = Array.Empty<byte>();
                error = $"Corrupt PNG VFX texture '{fileNameOrPath}': {ex.Message}";
                return false;
            }

            if (width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
            {
                rgba = Array.Empty<byte>();
                error = $"PNG VFX texture '{fileNameOrPath}' dimensions {width}x{height} exceed runtime limit {MaxTextureDimension}x{MaxTextureDimension}.";
                width = 0;
                height = 0;
                return false;
            }
            return true;
        }

        if (bytes.Length >= 8 && bytes.Slice(0, 8).SequenceEqual(AtexMagic))
        {
            return TryDecodeAtexV3Rgba8(bytes, fileNameOrPath, out width, out height, out rgba, out error);
        }

        error = $"VFX texture '{fileNameOrPath}' is neither an 8-bit PNG nor an Atlantis .atex v3 binary.";
        return false;
    }

    private static bool TryDecodeAtexV3Rgba8(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        out int width,
        out int height,
        out byte[] rgba,
        out string? error)
    {
        width = 0;
        height = 0;
        rgba = Array.Empty<byte>();
        error = null;

        if (bytes.Length < AtexHeaderSize)
        {
            error = $"Truncated .atex VFX texture '{fileNameOrPath}' ({bytes.Length} B < {AtexHeaderSize} B).";
            return false;
        }

        uint schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        if (schemaVersion == AtexSchemaVersionLookLut)
        {
            error = $"UnsupportedAtexDataLayout: .atex '{fileNameOrPath}' uses schema v4 (LookLutRgba16Float), unsupported for VFX RGBA8 upload.";
            return false;
        }
        if (schemaVersion != AtexSchemaVersionV3)
        {
            error = $"Unsupported .atex schema version {schemaVersion} in '{fileNameOrPath}' (expected {AtexSchemaVersionV3}).";
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        if (w == 0u || h == 0u || w > MaxTextureDimension || h > MaxTextureDimension)
        {
            error = $"Cooked .atex '{fileNameOrPath}' dimensions {w}x{h} outside runtime limit 1..{MaxTextureDimension}.";
            return false;
        }

        uint formatField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
        if (formatField > 1u)
        {
            error = $"Unknown .atex colorSpace format {formatField} in '{fileNameOrPath}'.";
            return false;
        }

        uint mipCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4));
        uint maxMips = FullMipChainLength(w, h);
        if (mipCount == 0u || mipCount > maxMips)
        {
            error = $"Invalid .atex mipCount {mipCount} for {w}x{h} in '{fileNameOrPath}' (expected 1..{maxMips}).";
            return false;
        }

        uint pixelDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        uint pixelDataSizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(32, 4));
        uint dataLayoutField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(36, 4));
        if (dataLayoutField != 0u)
        {
            error = $"UnsupportedAtexDataLayout: .atex '{fileNameOrPath}' dataLayout={dataLayoutField} (VFX runtime requires 0 = Rgba8).";
            return false;
        }

        ulong expectedChainBytes = ComputeRgba8MipChainBytes(w, h, mipCount);
        if (pixelDataOffset != AtexHeaderSize ||
            pixelDataSizeBytes != expectedChainBytes ||
            (ulong)bytes.Length != (ulong)AtexHeaderSize + expectedChainBytes)
        {
            error = $"Corrupt .atex payload size in '{fileNameOrPath}' ({bytes.Length} B != expected {AtexHeaderSize + expectedChainBytes} B).";
            return false;
        }

        int level0Bytes = checked((int)((ulong)w * h * 4UL));
        width = (int)w;
        height = (int)h;
        rgba = bytes.Slice(AtexHeaderSize, level0Bytes).ToArray();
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
            uint mw = Math.Max(1u, width >> (int)i);
            uint mh = Math.Max(1u, height >> (int)i);
            total += (ulong)mw * mh * 4UL;
        }
        return total;
    }
}
