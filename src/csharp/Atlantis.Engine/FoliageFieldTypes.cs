using System;
using System.Numerics;

namespace Atlantis.Engine;

// Spec 0341 / ADR 0375: procedural multi-blade tuft shaping styles for GPU foliage scatter.
public enum FoliageBladeStyle : uint
{
    MeadowTuft = 0,
    RiverbankReed = 1,
    RoadsideWeed = 2,
    WheatStalk = 3,
}

public readonly record struct FoliageSpecies
{
    public float WidthMeters { get; init; }
    public float HeightMinMeters { get; init; }
    public float HeightMaxMeters { get; init; }
    public float FadeStartMeters { get; init; }
    public float MaxDistanceMeters { get; init; }
    public float WindAmplitude { get; init; }
    public float RootTerrainBlend { get; init; }
    public float DensityScale { get; init; }
    public Vector3 BaseColorLinear { get; init; }
    public Vector3 TipColorLinear { get; init; }
    public float Roughness { get; init; }
    public FoliageBladeStyle BladeStyle { get; init; }

    public static FoliageSpecies Create(
        Vector3 baseColorLinear, Vector3 tipColorLinear,
        float widthMeters = 0.45f, float heightMinMeters = 0.25f, float heightMaxMeters = 0.55f,
        float fadeStartMeters = 90.0f, float maxDistanceMeters = 140.0f,
        float windAmplitude = 0.22f, float rootTerrainBlend = 0.65f, float densityScale = 1.0f,
        float roughness = 0.72f, FoliageBladeStyle bladeStyle = FoliageBladeStyle.MeadowTuft) => new()
    {
        WidthMeters = widthMeters,
        HeightMinMeters = heightMinMeters,
        HeightMaxMeters = heightMaxMeters,
        FadeStartMeters = fadeStartMeters,
        MaxDistanceMeters = maxDistanceMeters,
        WindAmplitude = windAmplitude,
        RootTerrainBlend = rootTerrainBlend,
        DensityScale = densityScale,
        BaseColorLinear = baseColorLinear,
        TipColorLinear = tipColorLinear,
        Roughness = roughness,
        BladeStyle = bladeStyle,
    };
}

public readonly record struct FoliageFieldConfig
{
    public Vector2 BoundsMinXZ { get; init; }
    public Vector2 BoundsMaxXZ { get; init; }
    public float HeightMinY { get; init; }
    public float HeightMaxY { get; init; }
    public float GridSpacingMeters { get; init; }
    public uint GridHalfCells { get; init; }
    public uint MaxInstances { get; init; }
    public float GlobalDensity { get; init; }
    public float NormalUpBias { get; init; }
    public float RootAo { get; init; }
    public float WindScale { get; init; }
    public uint Seed { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public FoliageSpecies Species0 { get; init; }
    public FoliageSpecies Species1 { get; init; }
    public FoliageSpecies Species2 { get; init; }
    public FoliageSpecies Species3 { get; init; }

    public static FoliageFieldConfig Create(
        Vector2 boundsMinXZ, Vector2 boundsMaxXZ, float heightMinY, float heightMaxY, uint width, uint height,
        in FoliageSpecies species0, in FoliageSpecies species1, in FoliageSpecies species2, in FoliageSpecies species3,
        float gridSpacingMeters = 0.60f, uint gridHalfCells = 128u, uint maxInstances = 65536u,
        float globalDensity = 1.0f, float normalUpBias = 0.65f, float rootAo = 0.42f, float windScale = 1.0f,
        uint seed = 1337u) => new()
    {
        BoundsMinXZ = boundsMinXZ,
        BoundsMaxXZ = boundsMaxXZ,
        HeightMinY = heightMinY,
        HeightMaxY = heightMaxY,
        GridSpacingMeters = gridSpacingMeters,
        GridHalfCells = gridHalfCells,
        MaxInstances = maxInstances,
        GlobalDensity = globalDensity,
        NormalUpBias = normalUpBias,
        RootAo = rootAo,
        WindScale = windScale,
        Seed = seed,
        Width = width,
        Height = height,
        Species0 = species0,
        Species1 = species1,
        Species2 = species2,
        Species3 = species3,
    };
}

public interface IFoliageFieldView
{
    bool IsActive { get; }
    void SetFoliageField(in FoliageFieldConfig config, ReadOnlySpan<byte> heightMaskRgba8,
                         ReadOnlySpan<byte> densityRgba8, ReadOnlySpan<byte> groundAlbedoSrgbRgba8);
    void Clear();
}

public sealed class EmptyFoliageFieldView : IFoliageFieldView
{
    public static readonly EmptyFoliageFieldView Instance = new();
    private EmptyFoliageFieldView() { }
    public bool IsActive => false;
    public void SetFoliageField(in FoliageFieldConfig config, ReadOnlySpan<byte> heightMaskRgba8,
                                ReadOnlySpan<byte> densityRgba8, ReadOnlySpan<byte> groundAlbedoSrgbRgba8) { }
    public void Clear() { }
}

public sealed class HeadlessFoliageFieldView : IFoliageFieldView
{
    private FoliageFieldConfig? _active;
    private int _heightBytes;
    private int _densityBytes;
    private int _albedoBytes;

    public bool IsActive => _active.HasValue;
    public FoliageFieldConfig? CurrentConfig => _active;
    public int LastHeightMaskBytes => _heightBytes;
    public int LastDensityBytes => _densityBytes;
    public int LastAlbedoBytes => _albedoBytes;

    public void SetFoliageField(in FoliageFieldConfig config, ReadOnlySpan<byte> heightMaskRgba8,
                                ReadOnlySpan<byte> densityRgba8, ReadOnlySpan<byte> groundAlbedoSrgbRgba8)
    {
        long expected = (long)config.Width * config.Height * 4L;
        if (config.Width < 2 || config.Height < 2 ||
            heightMaskRgba8.Length != expected || densityRgba8.Length != expected || groundAlbedoSrgbRgba8.Length != expected)
            throw new ArgumentException("FoliageFieldConfig map dimensions or RGBA8 buffer sizes are invalid.");
        _active = config;
        _heightBytes = heightMaskRgba8.Length;
        _densityBytes = densityRgba8.Length;
        _albedoBytes = groundAlbedoSrgbRgba8.Length;
    }

    public void Clear()
    {
        _active = null;
        _heightBytes = 0;
        _densityBytes = 0;
        _albedoBytes = 0;
    }
}
