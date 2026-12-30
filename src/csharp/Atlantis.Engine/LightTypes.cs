using System;
using System.Collections.Generic;
using System.Numerics;

namespace Atlantis.Engine;

// Spec 0289 R5 / ADR 0326 D1: immediate-mode runtime dynamic local light kind.
public enum DynamicLightKind : uint
{
    Point = 0,
    Spot = 1,
}

// Immediate-mode dynamic Point or Spot light descriptor submitted per frame (linear HDR RGB).
public readonly record struct DynamicLight(
    DynamicLightKind Kind,
    Vector3 Position,
    float Range,
    Vector3 Color,
    float Intensity = 1.0f,
    Vector3 Direction = default,
    float InnerConeRadians = 0.4f,
    float OuterConeRadians = 0.6f,
    int Priority = 0)
{
    public static DynamicLight Point(
        Vector3 position,
        float range,
        Vector3 color,
        float intensity = 1.0f,
        int priority = 0) =>
        new(
            Kind: DynamicLightKind.Point,
            Position: position,
            Range: range,
            Color: color,
            Intensity: intensity,
            Direction: -Vector3.UnitY,
            InnerConeRadians: 0.0f,
            OuterConeRadians: 0.0f,
            Priority: priority);

    public static DynamicLight Spot(
        Vector3 position,
        Vector3 direction,
        float range,
        Vector3 color,
        float intensity = 1.0f,
        float innerConeRadians = 0.35f,
        float outerConeRadians = 0.55f,
        int priority = 0) =>
        new(
            Kind: DynamicLightKind.Spot,
            Position: position,
            Range: range,
            Color: color,
            Intensity: intensity,
            Direction: direction,
            InnerConeRadians: innerConeRadians,
            OuterConeRadians: outerConeRadians,
            Priority: priority);
}

// Optional per-frame directional sun and height-fog override (Spec 0289 R2, R5).
public readonly record struct AtmosphereOverride(
    bool OverrideSunColorIntensity = false,
    Vector3 SunColor = default,
    float SunIntensity = 1.0f,
    bool OverrideSunDirection = false,
    Vector3 SunDirection = default,
    bool OverrideFog = false,
    Vector3 FogColor = default,
    float FogDensity = 0.0f,
    float FogHeight = 0.0f,
    float FogHeightFalloff = 0.0f,
    float FogMaxOpacity = 1.0f);

// Opt-in DeferredResolve directional screen-space contact shadow controls (Spec 0322 R4 / C ABI v1.25).
public readonly record struct ContactShadowSettings(
    float Strength = 0.0f,
    float LengthMeters = 0.8f,
    float ThicknessMeters = 0.25f,
    float DistanceScale = 0.012f)
{
    public static ContactShadowSettings Off => new(0.0f, 0.8f, 0.25f, 0.012f);
    public static ContactShadowSettings TacticalOutdoor => new(0.72f, 0.85f, 0.28f, 0.014f);
}

// Spec 0342 / ADR 0376 D2-D3: immediate-mode local rectangular Area Lights & pure GI Emissive Cards (C ABI v1.32).
[Flags]
public enum AreaLightFlags : uint
{
    None = 0u,
    TwoSided = 1u << 0,
    AffectDirect = 1u << 1,
    AffectGi = 1u << 2,
}

public readonly record struct AreaLight(
    Vector3 Position,
    float Range,
    Vector3 Right,
    float HalfWidth,
    Vector3 Up,
    float HalfHeight,
    Vector3 Color,
    float Intensity,
    AreaLightFlags Flags = AreaLightFlags.AffectDirect | AreaLightFlags.AffectGi,
    int Priority = 0)
{
    public static AreaLight Rect(Vector3 position, Vector3 right, float halfWidth, Vector3 up, float halfHeight,
                                 Vector3 color, float intensity = 4.0f, float range = 10.0f,
                                 bool twoSided = false, int priority = 0) =>
        new(position, range, right, halfWidth, up, halfHeight, color, intensity,
            AreaLightFlags.AffectDirect | AreaLightFlags.AffectGi | (twoSided ? AreaLightFlags.TwoSided : AreaLightFlags.None),
            priority);

    public static AreaLight EmissiveCard(Vector3 position, Vector3 right, float halfWidth, Vector3 up, float halfHeight,
                                         Vector3 color, float intensity = 4.0f, float range = 12.0f,
                                         bool twoSided = true, int priority = 0) =>
        new(position, range, right, halfWidth, up, halfHeight, color, intensity,
            AreaLightFlags.AffectGi | (twoSided ? AreaLightFlags.TwoSided : AreaLightFlags.None),
            priority);
}

// Filmic tone-mapping operators (Spec 0343 / ADR 0377 / C ABI v1.33).
public enum ToneMapOperator : uint
{
    Reinhard = 0,
    AcesFitted = 1,
    AgX = 2,
}

// Opt-in filmic tone mapping, analytical color grading, and fog sun in-scattering (Spec 0343 / C ABI v1.33).
public readonly record struct ColorGradingSettings(
    ToneMapOperator ToneMapOperator = ToneMapOperator.Reinhard,
    float ExposureBiasEv = 0.0f,
    float Contrast = 1.0f,
    float Saturation = 1.0f,
    float Temperature = 0.0f,
    float Tint = 0.0f,
    float AgxPunchy = 0.0f,
    Vector3 LiftRgb = default,
    float FogSunInscatter = 0.0f,
    Vector3 GammaRgb = default,
    Vector3 GainRgb = default)
{
    public static ColorGradingSettings Default => new(
        ToneMapOperator.Reinhard, 0.0f, 1.0f, 1.0f, 0.0f, 0.0f, 0.0f,
        Vector3.Zero, 0.0f, Vector3.One, Vector3.One);

    public static ColorGradingSettings FilmicAces => new(
        ToneMapOperator.AcesFitted, 0.0f, 1.05f, 1.02f, 0.0f, 0.0f, 0.0f,
        Vector3.Zero, 0.35f, Vector3.One, Vector3.One);

    public static ColorGradingSettings FilmicAgx => new(
        ToneMapOperator.AgX, 0.0f, 1.04f, 1.00f, 0.0f, 0.0f, 0.25f,
        Vector3.Zero, 0.35f, Vector3.One, Vector3.One);
}

// Froxel volumetric fog & light beams coupled with WorldProbe GI and shadows (Spec 0349 / C ABI v1.36).
public readonly record struct VolumetricFogSettings(
    bool Enabled = false,
    float Density = 0.0f,
    float Anisotropy = 0.65f,
    Vector3 AlbedoRgb = default,
    float ExtinctionScale = 1.0f,
    float HeightBase = 0.0f,
    float HeightFalloff = 0.15f,
    float MaxDistance = 64.0f,
    float GiContribution = 1.0f,
    float SunScatteringScale = 1.0f,
    float LocalLightScatteringScale = 1.0f,
    float TemporalBlend = 0.85f,
    float AffectSky = 1.0f,
    Vector3 AmbientEmissionRgb = default)
{
    public static VolumetricFogSettings Off => new(
        false, 0.0f, 0.65f, new Vector3(0.90f, 0.92f, 0.96f), 1.0f, 0.0f, 0.15f,
        64.0f, 1.0f, 1.0f, 1.0f, 0.85f, 1.0f, Vector3.Zero);

    public static VolumetricFogSettings Default => new(
        true, 0.03f, 0.65f, new Vector3(0.90f, 0.92f, 0.96f), 1.0f, 0.0f, 0.15f,
        64.0f, 1.0f, 1.0f, 1.0f, 0.85f, 1.0f, Vector3.Zero);

    public static VolumetricFogSettings SunShafts => new(
        true, 0.05f, 0.78f, new Vector3(0.95f, 0.92f, 0.88f), 1.0f, 0.0f, 0.08f,
        80.0f, 1.0f, 2.5f, 1.25f, 0.85f, 1.0f, Vector3.Zero);
}

// Analytical physical sky atmosphere & lockstep drifting cloud shadows (Spec 0356 / C ABI v1.40).
public readonly record struct SkyAtmosphereSettings(
    bool Enabled = false,
    bool DriveAmbientSh = false,
    float Turbidity = 2.5f,
    float RayleighScale = 1.0f,
    float MieScale = 1.0f,
    float MieG = 0.76f,
    float SunDiskIntensity = 18.0f,
    float SunDiskAngularRadiusDeg = 0.65f,
    float Exposure = 1.0f,
    Vector3 ZenithTint = default,
    Vector3 HorizonTint = default,
    Vector3 GroundAlbedo = default,
    float GroundHorizonBlend = 0.18f,
    float CloudCoverage = 0.0f,
    float CloudShadowStrength = 0.0f,
    float CloudLayerOpacity = 0.0f,
    float CloudScaleMeters = 180.0f,
    float CloudSharpness = 2.0f,
    float CloudAltitudeMeters = 450.0f,
    float CloudSilverLining = 0.6f,
    Vector2 CloudWindOffsetXZ = default)
{
    public static SkyAtmosphereSettings Off => new(
        false, false, 2.5f, 1.0f, 1.0f, 0.76f, 0.0f, 0.65f, 1.0f,
        Vector3.One, new Vector3(0.82f, 0.88f, 0.96f), new Vector3(0.14f, 0.15f, 0.13f),
        0.18f, 0.0f, 0.0f, 0.0f, 180.0f, 2.0f, 450.0f, 0.0f, Vector2.Zero);

    public static SkyAtmosphereSettings ClearDay => new(
        true, false, 2.4f, 1.05f, 0.90f, 0.78f, 22.0f, 0.60f, 1.05f,
        new Vector3(0.88f, 0.95f, 1.08f), new Vector3(0.86f, 0.91f, 0.98f), new Vector3(0.16f, 0.17f, 0.14f),
        0.18f, 0.36f, 0.38f, 0.78f, 210.0f, 2.2f, 460.0f, 0.75f, Vector2.Zero);

    public static SkyAtmosphereSettings GoldenDusk => new(
        true, false, 3.8f, 0.92f, 1.45f, 0.82f, 28.0f, 0.85f, 1.00f,
        new Vector3(0.55f, 0.68f, 0.96f), new Vector3(1.18f, 0.68f, 0.38f), new Vector3(0.12f, 0.11f, 0.10f),
        0.22f, 0.44f, 0.42f, 0.82f, 230.0f, 2.0f, 420.0f, 1.25f, Vector2.Zero);

    public static SkyAtmosphereSettings StormOvercast => new(
        true, false, 5.5f, 0.52f, 0.65f, 0.68f, 4.0f, 1.20f, 0.82f,
        new Vector3(0.42f, 0.48f, 0.58f), new Vector3(0.52f, 0.56f, 0.62f), new Vector3(0.09f, 0.10f, 0.11f),
        0.25f, 0.76f, 0.52f, 0.92f, 190.0f, 1.6f, 360.0f, 0.40f, Vector2.Zero);
}

// Zero-pass surface realism controls: metric PCSS soft shadows, backlit foliage SSS & water rain ripples (Spec 0360 / C ABI v1.43).
public readonly record struct SurfaceRealismSettings(
    float ShadowSoftnessTan = 0.0f,
    float ShadowMaxPenumbraTexels = 6.0f,
    float FoliageTranslucency = 0.0f,
    float WaterRainIntensity = 0.0f)
{
    public static SurfaceRealismSettings Off => new(0.0f, 6.0f, 0.0f, 0.0f);
    public static SurfaceRealismSettings ClearDay => new(0.024f, 6.0f, 0.55f, 0.0f);
    public static SurfaceRealismSettings GoldenDusk => new(0.036f, 7.5f, 0.85f, 0.0f);
    public static SurfaceRealismSettings StormRain => new(0.048f, 8.0f, 0.35f, 1.15f);
}

// Immediate-mode dynamic local light and atmosphere override surface exposed on IGameContext.Lights (Spec 0289 R5).
public interface ILightView
{
    int MaxLights => 64;
    int Count { get; }
    void Clear();
    void Submit(in DynamicLight light);
    void SetAtmosphereOverride(in AtmosphereOverride atmosphere);
    void ClearAtmosphereOverride();
    void SetContactShadows(in ContactShadowSettings settings) { }
    void ClearContactShadows() { }
    // Local rectangular Area Lights & pure GI Emissive Cards (Spec 0342 R3 / C ABI v1.32).
    void SetAreaLights(ReadOnlySpan<AreaLight> lights) { }
    void ClearAreaLights() { }
    // Filmic tone mapping, analytical color grading & fog sun in-scattering (Spec 0343 / C ABI v1.33).
    void SetColorGrading(in ColorGradingSettings settings) { }
    void ClearColorGrading() { }
    // Froxel volumetric fog & light beams (Spec 0349 / C ABI v1.36).
    void SetVolumetricFog(in VolumetricFogSettings settings) { }
    void ClearVolumetricFog() { }
    // Procedural physical sky atmosphere & lockstep drifting cloud shadows (Spec 0356 / C ABI v1.40).
    void SetSkyAtmosphere(in SkyAtmosphereSettings settings) { }
    void ClearSkyAtmosphere() { }
    // Zero-pass surface realism controls: PCSS, backlit foliage SSS & water rain ripples (Spec 0360 / C ABI v1.43).
    void SetSurfaceRealism(in SurfaceRealismSettings settings) { }
    void ClearSurfaceRealism() { }
}

public sealed class EmptyLightView : ILightView
{
    public static readonly EmptyLightView Instance = new();
    private EmptyLightView() { }

    public int Count => 0;
    public void Clear() { }
    public void Submit(in DynamicLight light) { }
    public void SetAtmosphereOverride(in AtmosphereOverride atmosphere) { }
    public void ClearAtmosphereOverride() { }
    public void SetContactShadows(in ContactShadowSettings settings) { }
    public void ClearContactShadows() { }
    public void SetColorGrading(in ColorGradingSettings settings) { }
    public void ClearColorGrading() { }
    public void SetVolumetricFog(in VolumetricFogSettings settings) { }
    public void ClearVolumetricFog() { }
    public void SetSkyAtmosphere(in SkyAtmosphereSettings settings) { }
    public void ClearSkyAtmosphere() { }
    public void SetSurfaceRealism(in SurfaceRealismSettings settings) { }
    public void ClearSurfaceRealism() { }
}

// Pure-managed deterministic recorder for ReplayRunner and headless unit tests (Spec 0289 R5).
public sealed class HeadlessLightView : ILightView
{
    private readonly List<DynamicLight> _lights = new(64);
    private readonly List<AreaLight> _areaLights = new(16);
    private AtmosphereOverride? _atmosphereOverride;
    private ContactShadowSettings _contactShadows = ContactShadowSettings.Off;
    private ColorGradingSettings _colorGrading = ColorGradingSettings.Default;
    private VolumetricFogSettings _volumetricFog = VolumetricFogSettings.Off;
    private SkyAtmosphereSettings _skyAtmosphere = SkyAtmosphereSettings.Off;
    private SurfaceRealismSettings _surfaceRealism = SurfaceRealismSettings.Off;

    public int Count => _lights.Count;
    public IReadOnlyList<DynamicLight> Lights => _lights;
    public IReadOnlyList<AreaLight> AreaLights => _areaLights;
    public AtmosphereOverride? CurrentAtmosphereOverride => _atmosphereOverride;
    public ContactShadowSettings CurrentContactShadows => _contactShadows;
    public ColorGradingSettings CurrentColorGrading => _colorGrading;
    public VolumetricFogSettings CurrentVolumetricFog => _volumetricFog;
    public SkyAtmosphereSettings CurrentSkyAtmosphere => _skyAtmosphere;
    public SurfaceRealismSettings CurrentSurfaceRealism => _surfaceRealism;

    public void Clear() => _lights.Clear();

    public void Submit(in DynamicLight light)
    {
        if (_lights.Count < 64)
            _lights.Add(light);
    }

    public void SetAtmosphereOverride(in AtmosphereOverride atmosphere) => _atmosphereOverride = atmosphere;

    public void ClearAtmosphereOverride() => _atmosphereOverride = null;

    public void SetContactShadows(in ContactShadowSettings settings) => _contactShadows = settings;

    public void ClearContactShadows() => _contactShadows = ContactShadowSettings.Off;

    public void SetAreaLights(ReadOnlySpan<AreaLight> lights)
    {
        _areaLights.Clear();
        int n = Math.Min(lights.Length, 16);
        for (int i = 0; i < n; ++i) _areaLights.Add(lights[i]);
    }

    public void ClearAreaLights() => _areaLights.Clear();

    public void SetColorGrading(in ColorGradingSettings settings) => _colorGrading = settings;

    public void ClearColorGrading() => _colorGrading = ColorGradingSettings.Default;

    public void SetVolumetricFog(in VolumetricFogSettings settings) => _volumetricFog = settings;

    public void ClearVolumetricFog() => _volumetricFog = VolumetricFogSettings.Off;

    public void SetSkyAtmosphere(in SkyAtmosphereSettings settings) => _skyAtmosphere = settings;

    public void ClearSkyAtmosphere() => _skyAtmosphere = SkyAtmosphereSettings.Off;

    public void SetSurfaceRealism(in SurfaceRealismSettings settings) => _surfaceRealism = settings;

    public void ClearSurfaceRealism() => _surfaceRealism = SurfaceRealismSettings.Off;

    public void ClearAll()
    {
        _lights.Clear();
        _areaLights.Clear();
        _atmosphereOverride = null;
        _contactShadows = ContactShadowSettings.Off;
        _colorGrading = ColorGradingSettings.Default;
        _volumetricFog = VolumetricFogSettings.Off;
        _skyAtmosphere = SkyAtmosphereSettings.Off;
        _surfaceRealism = SurfaceRealismSettings.Off;
    }
}
