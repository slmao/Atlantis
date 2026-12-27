using System;
using System.Numerics;

namespace Atlantis.Engine;

// Spec 0336 R5 / ADR 0370: descriptor for Deferred mesh-to-terrain base blending.
public readonly record struct TerrainBaseBlend
{
    public Vector2 BoundsMinXZ { get; init; }
    public Vector2 BoundsMaxXZ { get; init; }
    public float HeightMinY { get; init; }
    public float HeightMaxY { get; init; }
    public float BlendHeightMeters { get; init; }
    public float BlendStrength { get; init; }
    public float NoiseScale { get; init; }
    public float ContactDarkening { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }

    public static TerrainBaseBlend Create(
        Vector2 boundsMinXZ, Vector2 boundsMaxXZ, float heightMinY, float heightMaxY, uint width, uint height,
        float blendHeightMeters = 0.65f, float blendStrength = 0.85f, float noiseScale = 0.35f,
        float contactDarkening = 0.28f) => new()
    {
        BoundsMinXZ = boundsMinXZ,
        BoundsMaxXZ = boundsMaxXZ,
        HeightMinY = heightMinY,
        HeightMaxY = heightMaxY,
        BlendHeightMeters = blendHeightMeters,
        BlendStrength = blendStrength,
        NoiseScale = noiseScale,
        ContactDarkening = contactDarkening,
        Width = width,
        Height = height,
    };
}

public interface ITerrainBlendView
{
    bool IsActive { get; }
    void SetBaseBlend(in TerrainBaseBlend config, ReadOnlySpan<byte> heightMaskRgba8, ReadOnlySpan<byte> albedoSrgbRgba8);
    void Clear();
}

public sealed class EmptyTerrainBlendView : ITerrainBlendView
{
    public static readonly EmptyTerrainBlendView Instance = new();
    private EmptyTerrainBlendView() { }
    public bool IsActive => false;
    public void SetBaseBlend(in TerrainBaseBlend config, ReadOnlySpan<byte> heightMaskRgba8, ReadOnlySpan<byte> albedoSrgbRgba8) { }
    public void Clear() { }
}

public sealed class HeadlessTerrainBlendView : ITerrainBlendView
{
    private TerrainBaseBlend? _active;
    private int _heightBytes;
    private int _albedoBytes;

    public bool IsActive => _active.HasValue;
    public TerrainBaseBlend? CurrentConfig => _active;
    public int LastHeightMaskBytes => _heightBytes;
    public int LastAlbedoBytes => _albedoBytes;

    public void SetBaseBlend(in TerrainBaseBlend config, ReadOnlySpan<byte> heightMaskRgba8, ReadOnlySpan<byte> albedoSrgbRgba8)
    {
        long expected = (long)config.Width * config.Height * 4L;
        if (config.Width < 2 || config.Height < 2 || heightMaskRgba8.Length != expected || albedoSrgbRgba8.Length != expected)
            throw new ArgumentException("TerrainBaseBlend map dimensions or RGBA8 buffer sizes are invalid.");
        _active = config;
        _heightBytes = heightMaskRgba8.Length;
        _albedoBytes = albedoSrgbRgba8.Length;
    }

    public void Clear()
    {
        _active = null;
        _heightBytes = 0;
        _albedoBytes = 0;
    }
}
