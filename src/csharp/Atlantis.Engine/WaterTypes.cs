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
    float ReflectionDistortion = 0.35f)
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
}

// Immediate-mode water surface submission surface exposed on IGameContext.Water (Spec 0281 R5).
public interface IWaterView
{
    int MaxWaterSurfaces => 16;
    int Count { get; }
    void Clear();
    void Draw(in WaterSurface surface);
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

    public int Count => _surfaces.Count;
    public IReadOnlyList<WaterSurface> Surfaces => _surfaces;

    public void Clear() => _surfaces.Clear();

    public void Draw(in WaterSurface surface)
    {
        if (_surfaces.Count < 16)
            _surfaces.Add(surface);
    }
}
