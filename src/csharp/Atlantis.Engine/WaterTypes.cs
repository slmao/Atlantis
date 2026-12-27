using System;
using System.Collections.Generic;
using System.Numerics;

namespace Atlantis.Engine;

// Immediate-mode world-space depth-absorbing water surface descriptor (Spec 0281 R5 / ADR 0318 D4).
public readonly record struct WaterSurface(
    Vector3 Position,
    Vector3 EulerRadians,
    Vector2 HalfExtents,
    Vector3 ShallowColor,
    float ShallowDepthMeters = 1.4f,
    Vector3 DeepColor = default,
    float MaxOpacity = 0.94f,
    Vector3 FoamColor = default,
    float FoamIntensity = 0.85f,
    float DepthAbsorption = 0.75f,
    float FoamDepthMeters = 0.65f,
    float FoamScale = 0.38f,
    float ShoreWashSpeed = 2.2f,
    float WaveScale = 0.32f,
    float WaveStrength = 0.28f,
    float WaveSpeed = 1.15f,
    float VertexWaveAmplitude = 0.04f,
    Vector2 FlowDirection = default,
    float RefractionStrength = 0.018f,
    float FresnelBias = 0.02f,
    float Roughness = 0.08f,
    float SunSpecularStrength = 1.35f,
    float TimeSeconds = 0.0f,
    float EdgeFadeDepth = 0.14f,
    int SortOrder = 0,
    float ReflectionStrength = 0.0f,
    float ReflectionMaxDistance = 60.0f,
    float ReflectionThickness = 1.2f,
    float ReflectionDistortion = 0.35f,
    float NormalMapScale = 0.18f,
    float NormalMapStrength = 0.0f,
    float NormalDetailScale = 1.73f,
    float NormalFlowSpeed = 0.45f,
    uint NormalMapTextureHandle = 0u,
    uint FlowMapTextureHandle = 0u,
    float FlowMapStrength = 0.0f,
    float FlowCycleSpeed = 0.25f,
    float FlowFoamBoost = 0.0f,
    float PlanarReflectionStrength = 0.0f,
    float PlanarReflectionDistortion = 0.035f,
    float WetnessHeightMeters = 0.0f,
    float WetnessDarkening = 0.45f,
    float WetnessRoughnessCap = 0.16f,
    float CausticsStrength = 0.0f,
    float CausticsScale = 0.45f)
{
    // Coastal harbor / tidal estuary preset with linear HDR shallow turquoise -> deep navy grading & shore foam.
    public static WaterSurface CreateCoastalEstuary(
        Vector3 position,
        Vector2 halfExtents,
        float timeSeconds = 0.0f,
        Vector2? flowDirection = null) =>
        new(
            Position: position,
            EulerRadians: Vector3.Zero,
            HalfExtents: halfExtents,
            ShallowColor: new Vector3(0.08f, 0.36f, 0.40f),
            ShallowDepthMeters: 1.45f,
            DeepColor: new Vector3(0.02f, 0.09f, 0.16f),
            MaxOpacity: 0.95f,
            FoamColor: new Vector3(0.84f, 0.90f, 0.94f),
            FoamIntensity: 0.90f,
            DepthAbsorption: 0.72f,
            FoamDepthMeters: 0.72f,
            FoamScale: 0.36f,
            ShoreWashSpeed: 2.2f,
            WaveScale: 0.30f,
            WaveStrength: 0.28f,
            WaveSpeed: 1.10f,
            VertexWaveAmplitude: 0.035f,
            FlowDirection: flowDirection ?? new Vector2(0.0f, -1.0f),
            RefractionStrength: 0.018f,
            FresnelBias: 0.025f,
            Roughness: 0.08f,
            SunSpecularStrength: 1.35f,
            TimeSeconds: timeSeconds,
            EdgeFadeDepth: 0.14f,
            SortOrder: 0);

    // Reflective river / estuary mirror preset enabling Spec 0314 inline SSR, IBL sky reflection, and domain-warped ripples.
    public static WaterSurface CreateRiverMirror(
        Vector3 position,
        Vector2 halfExtents,
        float timeSeconds = 0.0f,
        Vector2? flowDirection = null,
        float reflectionStrength = 0.85f) =>
        new(
            Position: position,
            EulerRadians: Vector3.Zero,
            HalfExtents: halfExtents,
            ShallowColor: new Vector3(0.09f, 0.24f, 0.28f),
            ShallowDepthMeters: 1.6f,
            DeepColor: new Vector3(0.03f, 0.08f, 0.13f),
            MaxOpacity: 0.96f,
            FoamColor: new Vector3(0.84f, 0.88f, 0.90f),
            FoamIntensity: 0.55f,
            DepthAbsorption: 0.78f,
            FoamDepthMeters: 0.55f,
            FoamScale: 0.34f,
            ShoreWashSpeed: 1.6f,
            WaveScale: 0.24f,
            WaveStrength: 0.20f,
            WaveSpeed: 0.90f,
            VertexWaveAmplitude: 0.02f,
            FlowDirection: flowDirection ?? new Vector2(0.0f, -1.0f),
            RefractionStrength: 0.014f,
            FresnelBias: 0.22f,
            Roughness: 0.06f,
            SunSpecularStrength: 1.25f,
            TimeSeconds: timeSeconds,
            EdgeFadeDepth: 0.16f,
            SortOrder: 0,
            ReflectionStrength: reflectionStrength,
            ReflectionMaxDistance: 65.0f,
            ReflectionThickness: 1.4f,
            ReflectionDistortion: 0.28f);

    // Spec 0332 preset: mipmapped dual-layer ripples, half-res planar reflection, shore wetness band & shallow caustics.
    public static WaterSurface CreateRealisticRiver(
        Vector3 position,
        Vector2 halfExtents,
        float timeSeconds = 0.0f,
        Vector2? flowDirection = null,
        float planarReflectionStrength = 0.88f,
        float wetnessHeightMeters = 0.70f,
        uint normalMapTextureHandle = 0u,
        uint flowMapTextureHandle = 0u,
        float flowMapStrength = 0.0f,
        float flowFoamBoost = 0.0f) =>
        new(
            Position: position,
            EulerRadians: Vector3.Zero,
            HalfExtents: halfExtents,
            ShallowColor: new Vector3(0.08f, 0.21f, 0.23f),
            ShallowDepthMeters: 1.65f,
            DeepColor: new Vector3(0.025f, 0.07f, 0.105f),
            MaxOpacity: 0.96f,
            FoamColor: new Vector3(0.84f, 0.87f, 0.89f),
            FoamIntensity: 0.48f,
            DepthAbsorption: 0.82f,
            FoamDepthMeters: 0.50f,
            FoamScale: 0.38f,
            ShoreWashSpeed: 1.4f,
            WaveScale: 0.20f,
            WaveStrength: 0.14f,
            WaveSpeed: 0.75f,
            VertexWaveAmplitude: 0.015f,
            FlowDirection: flowDirection ?? new Vector2(0.0f, -1.0f),
            RefractionStrength: 0.012f,
            FresnelBias: 0.18f,
            Roughness: 0.055f,
            SunSpecularStrength: 1.15f,
            TimeSeconds: timeSeconds,
            EdgeFadeDepth: 0.16f,
            SortOrder: 0,
            ReflectionStrength: 0.85f,
            ReflectionMaxDistance: 65.0f,
            ReflectionThickness: 1.4f,
            ReflectionDistortion: 0.22f,
            NormalMapScale: 0.14f,
            NormalMapStrength: 0.42f,
            NormalDetailScale: 1.85f,
            NormalFlowSpeed: 0.55f,
            NormalMapTextureHandle: normalMapTextureHandle,
            FlowMapTextureHandle: flowMapTextureHandle,
            FlowMapStrength: flowMapStrength,
            FlowCycleSpeed: 0.22f,
            FlowFoamBoost: flowFoamBoost,
            PlanarReflectionStrength: planarReflectionStrength,
            PlanarReflectionDistortion: 0.022f,
            WetnessHeightMeters: wetnessHeightMeters,
            WetnessDarkening: 0.48f,
            WetnessRoughnessCap: 0.14f,
            CausticsStrength: 0.32f,
            CausticsScale: 0.52f);
}

// Immediate-mode water surface submission surface exposed on IGameContext.Water (Spec 0281 / 0332).
public interface IWaterView
{
    int MaxWaterSurfaces => 16;
    int Count { get; }
    void Clear();
    void Draw(in WaterSurface surface);
    uint RegisterTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool generateMips = true) => 0u;
    bool ReleaseTexture(uint handle) => false;
}

public sealed class EmptyWaterView : IWaterView
{
    public static readonly EmptyWaterView Instance = new();
    private EmptyWaterView() { }

    public int Count => 0;
    public void Clear() { }
    public void Draw(in WaterSurface surface) { }
}

// Pure-managed deterministic recorder for ReplayRunner and headless unit tests (Spec 0281 R5).
public sealed class HeadlessWaterView : IWaterView
{
    private readonly List<WaterSurface> _surfaces = new(4);
    private readonly HashSet<uint> _textures = new();
    private uint _nextTextureHandle = 1u;

    public int Count => _surfaces.Count;
    public IReadOnlyList<WaterSurface> Surfaces => _surfaces;

    public void Clear() => _surfaces.Clear();

    public void Draw(in WaterSurface surface)
    {
        if (_surfaces.Count < 16)
            _surfaces.Add(surface);
    }

    public uint RegisterTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool generateMips = true)
    {
        if (width == 0u || height == 0u || (long)rgbaPixels.Length != (long)width * height * 4L)
            throw new ArgumentException("Invalid water texture dimensions or byte length.");
        uint handle = _nextTextureHandle++;
        _textures.Add(handle);
        return handle;
    }

    public bool ReleaseTexture(uint handle) => _textures.Remove(handle);
}
