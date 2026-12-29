using System;
using System.Collections.Generic;
using System.Numerics;

namespace Atlantis.Engine;

// Analytical SDF shape vocabulary matching AtlantisDecalShape / projected_decal.slang (Spec 0274 R2, R6).
public enum DecalShape : uint
{
    Quad = 0,
    Ring = 1,
    DashedRing = 2,
    SoftDisc = 3,
    DashedStrip = 4,
}

// Linear HDR blend mode matching AtlantisDecalBlendMode (Spec 0274 R2, R6).
public enum DecalBlendMode : uint
{
    AlphaBlend = 0,
    Additive = 1,
}

// Linear HDR RGB + straight alpha [0, 1] color for projected ground decals (Spec 0274 R6).
public readonly record struct DecalColor(float R, float G, float B, float A = 1.0f)
{
    public static readonly DecalColor White = new(1.0f, 1.0f, 1.0f, 1.0f);
    public static readonly DecalColor Black = new(0.0f, 0.0f, 0.0f, 1.0f);
    public static readonly DecalColor Transparent = new(0.0f, 0.0f, 0.0f, 0.0f);

    // Converts sRGB [0, 1] channels to linear HDR scaled by optional emissive intensity multiplier.
    public static DecalColor FromSrgb(float r, float g, float b, float a = 1.0f, float intensity = 1.0f) =>
        new(SrgbToLinear(r) * intensity, SrgbToLinear(g) * intensity, SrgbToLinear(b) * intensity, Math.Clamp(a, 0.0f, 1.0f));

    private static float SrgbToLinear(float c)
    {
        float clamped = Math.Clamp(c, 0.0f, 1.0f);
        return clamped <= 0.04045f ? clamped / 12.92f : MathF.Pow((clamped + 0.055f) / 1.055f, 2.4f);
    }
}

// Opaque generational handle for an uploaded RGBA8 sRGB decal texture; Value == 0 selects built-in 1x1 white.
public readonly record struct DecalTextureHandle(uint Value)
{
    public static readonly DecalTextureHandle White = new(0u);
    public bool IsValid => Value != 0u;
}

// Immediate-mode world-space projected ground decal command (Spec 0274 R6 / ADR 0311 D5).
public readonly record struct ProjectedDecal(
    Vector3 Position,
    Vector3 EulerRadians,
    Vector3 HalfExtents,
    DecalColor Color,
    DecalShape Shape = DecalShape.Quad,
    DecalBlendMode BlendMode = DecalBlendMode.AlphaBlend,
    Vector3 ShapeParams = default,
    float NormalFadeMin = 0.25f,
    float VerticalFade = 0.15f,
    float UvScaleX = 1.0f,
    float UvScaleY = 1.0f,
    DecalTextureHandle Texture = default,
    int SortOrder = 0);

// Color space for uploaded RGBA8 decal textures (Spec 0352 R4 / C ABI v1.38).
public enum DecalColorSpace : uint
{
    Srgb = 0,
    Linear = 1,
}

// Surface receiver mask matching Deferred G-Buffer payload.a (Spec 0352 R2, R4).
[Flags]
public enum DecalReceiverMask : uint
{
    Terrain = 1u << 0,
    Geometry = 1u << 1,
    Foliage = 1u << 2,
    TerrainAndGeometry = Terrain | Geometry,
    All = Terrain | Geometry | Foliage,
}

// Immediate-mode Deferred PBR G-Buffer decal command (Spec 0352 R4 / ADR 0386).
public readonly record struct PbrDecal(
    Vector3 Position,
    Vector3 EulerRadians,
    Vector3 HalfExtents,
    DecalColor BaseColor,
    float Roughness = 0.8f,
    float Metallic = 0.0f,
    float AoStrength = 1.0f,
    float NormalStrength = 1.0f,
    float AlbedoWeight = 1.0f,
    float NormalWeight = 1.0f,
    float PbrWeight = 1.0f,
    DecalShape Shape = DecalShape.Quad,
    Vector3 ShapeParams = default,
    float NormalFadeMin = 0.25f,
    float VerticalFade = 0.15f,
    float UvScaleX = 1.0f,
    float UvScaleY = 1.0f,
    DecalReceiverMask ReceiverMask = DecalReceiverMask.TerrainAndGeometry,
    DecalTextureHandle AlbedoTexture = default,
    DecalTextureHandle NormalTexture = default,
    DecalTextureHandle ArmTexture = default,
    int SortOrder = 0);

// Immediate-mode projected & Deferred PBR decal submission surface on IGameContext.Decals (Spec 0274 / Spec 0352).
public interface IDecalView
{
    int MaxDecals => 2048;
    int Count { get; }
    int PbrCount => 0;
    DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false);
    DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter, DecalColorSpace colorSpace) =>
        UploadTextureRgba8(width, height, rgbaPixels, nearestFilter);
    bool ReleaseTexture(DecalTextureHandle handle);
    void Clear();
    void Draw(in ProjectedDecal decal);
    void ClearPbr() { }
    void DrawPbr(in PbrDecal decal) { }
}

// Ergonomic zero-allocation helpers callable on IDecalView and concrete implementations alike (Spec 0274 R6).
public static class DecalViewExtensions
{
    public static void DrawRing(
        this IDecalView decals,
        Vector3 center,
        float radius,
        float innerRadiusFraction,
        DecalColor color,
        float height = 3.0f,
        DecalBlendMode blendMode = DecalBlendMode.AlphaBlend,
        int sortOrder = 0,
        float normalFadeMin = 0.25f)
    {
        if (radius <= 1e-4f || height <= 1e-4f) return;
        float inner = Math.Clamp(innerRadiusFraction, 0.0f, 0.99f) * 0.5f;
        var decal = new ProjectedDecal(
            Position: center,
            EulerRadians: Vector3.Zero,
            HalfExtents: new Vector3(radius, height * 0.5f, radius),
            Color: color,
            Shape: DecalShape.Ring,
            BlendMode: blendMode,
            ShapeParams: new Vector3(inner, 0.0f, 0.0f),
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            SortOrder: sortOrder);
        decals.Draw(in decal);
    }

    public static void DrawDashedRing(
        this IDecalView decals,
        Vector3 center,
        float radius,
        float innerRadiusFraction,
        float dashCount,
        float phase,
        DecalColor color,
        float height = 3.0f,
        DecalBlendMode blendMode = DecalBlendMode.AlphaBlend,
        int sortOrder = 0,
        float normalFadeMin = 0.25f)
    {
        if (radius <= 1e-4f || height <= 1e-4f) return;
        float inner = Math.Clamp(innerRadiusFraction, 0.0f, 0.99f) * 0.5f;
        var decal = new ProjectedDecal(
            Position: center,
            EulerRadians: Vector3.Zero,
            HalfExtents: new Vector3(radius, height * 0.5f, radius),
            Color: color,
            Shape: DecalShape.DashedRing,
            BlendMode: blendMode,
            ShapeParams: new Vector3(inner, MathF.Max(dashCount, 1.0f), phase),
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            SortOrder: sortOrder);
        decals.Draw(in decal);
    }

    public static void DrawSoftDisc(
        this IDecalView decals,
        Vector3 center,
        float radius,
        DecalColor color,
        float falloff = 1.2f,
        float height = 3.0f,
        DecalBlendMode blendMode = DecalBlendMode.AlphaBlend,
        int sortOrder = 0,
        float normalFadeMin = 0.25f)
    {
        if (radius <= 1e-4f || height <= 1e-4f) return;
        var decal = new ProjectedDecal(
            Position: center,
            EulerRadians: Vector3.Zero,
            HalfExtents: new Vector3(radius, height * 0.5f, radius),
            Color: color,
            Shape: DecalShape.SoftDisc,
            BlendMode: blendMode,
            ShapeParams: new Vector3(MathF.Max(falloff, 0.25f), 0.0f, 0.0f),
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            SortOrder: sortOrder);
        decals.Draw(in decal);
    }

    public static void DrawDashedStrip(
        this IDecalView decals,
        Vector3 start,
        Vector3 end,
        float width,
        float dashRepeat,
        float duty,
        float phase,
        DecalColor color,
        float height = 3.0f,
        DecalBlendMode blendMode = DecalBlendMode.AlphaBlend,
        int sortOrder = 0,
        float normalFadeMin = 0.25f)
    {
        float dx = end.X - start.X;
        float dz = end.Z - start.Z;
        float length = MathF.Sqrt(dx * dx + dz * dz);
        if (length <= 1e-4f || width <= 1e-4f || height <= 1e-4f) return;
        // Local +X under Ry(yaw) is (cos(yaw), 0, -sin(yaw)), so yaw = atan2(-dz, dx) aligns +X with (start -> end).
        float yaw = MathF.Atan2(-dz, dx);
        Vector3 center = (start + end) * 0.5f;
        var decal = new ProjectedDecal(
            Position: center,
            EulerRadians: new Vector3(0.0f, yaw, 0.0f),
            HalfExtents: new Vector3(length * 0.5f, height * 0.5f, width * 0.5f),
            Color: color,
            Shape: DecalShape.DashedStrip,
            BlendMode: blendMode,
            ShapeParams: new Vector3(MathF.Max(dashRepeat, 1.0f), Math.Clamp(duty, 0.05f, 1.0f), phase),
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            SortOrder: sortOrder);
        decals.Draw(in decal);
    }

    public static void DrawTexturedQuad(
        this IDecalView decals,
        Vector3 center,
        Vector3 halfExtents,
        float yawRadians,
        DecalTextureHandle texture,
        DecalColor tint,
        DecalBlendMode blendMode = DecalBlendMode.AlphaBlend,
        int sortOrder = 0,
        float normalFadeMin = 0.25f)
    {
        if (halfExtents.X <= 1e-4f || halfExtents.Y <= 1e-4f || halfExtents.Z <= 1e-4f) return;
        var decal = new ProjectedDecal(
            Position: center,
            EulerRadians: new Vector3(0.0f, yawRadians, 0.0f),
            HalfExtents: halfExtents,
            Color: tint,
            Shape: DecalShape.Quad,
            BlendMode: blendMode,
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            Texture: texture,
            SortOrder: sortOrder);
        decals.Draw(in decal);
    }

    public static void DrawPbrQuad(
        this IDecalView decals,
        Vector3 center,
        Vector3 halfExtents,
        float yawRadians,
        DecalColor baseColor,
        float roughness = 0.8f,
        float metallic = 0.0f,
        DecalTextureHandle albedoTexture = default,
        DecalTextureHandle normalTexture = default,
        DecalTextureHandle armTexture = default,
        DecalReceiverMask receiverMask = DecalReceiverMask.TerrainAndGeometry,
        int sortOrder = 0,
        float normalStrength = 1.0f,
        float albedoWeight = 1.0f,
        float normalWeight = 1.0f,
        float pbrWeight = 1.0f,
        float normalFadeMin = 0.25f,
        float uvScaleX = 1.0f,
        float uvScaleY = 1.0f)
    {
        if (halfExtents.X <= 1e-4f || halfExtents.Y <= 1e-4f || halfExtents.Z <= 1e-4f) return;
        var decal = new PbrDecal(
            Position: center,
            EulerRadians: new Vector3(0.0f, yawRadians, 0.0f),
            HalfExtents: halfExtents,
            BaseColor: baseColor,
            Roughness: Math.Clamp(roughness, 0.04f, 1.0f),
            Metallic: Math.Clamp(metallic, 0.0f, 1.0f),
            NormalStrength: Math.Clamp(normalStrength, 0.0f, 2.0f),
            AlbedoWeight: Math.Clamp(albedoWeight, 0.0f, 1.0f),
            NormalWeight: Math.Clamp(normalWeight, 0.0f, 1.0f),
            PbrWeight: Math.Clamp(pbrWeight, 0.0f, 1.0f),
            Shape: DecalShape.Quad,
            NormalFadeMin: normalFadeMin,
            VerticalFade: 0.15f,
            UvScaleX: uvScaleX,
            UvScaleY: uvScaleY,
            ReceiverMask: receiverMask,
            AlbedoTexture: albedoTexture,
            NormalTexture: normalTexture,
            ArmTexture: armTexture,
            SortOrder: sortOrder);
        decals.DrawPbr(in decal);
    }
}

public sealed class EmptyDecalView : IDecalView
{
    public static readonly EmptyDecalView Instance = new();
    private EmptyDecalView() { }

    public int Count => 0;
    public int PbrCount => 0;
    public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) =>
        DecalTextureHandle.White;
    public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter, DecalColorSpace colorSpace) =>
        DecalTextureHandle.White;
    public bool ReleaseTexture(DecalTextureHandle handle) => false;
    public void Clear() { }
    public void Draw(in ProjectedDecal decal) { }
    public void ClearPbr() { }
    public void DrawPbr(in PbrDecal decal) { }
}

// Pure-managed zero-GPU decal recorder for ReplayRunner and unit tests (Spec 0274 / Spec 0352).
public sealed class HeadlessDecalView : IDecalView
{
    public const int DefaultMaxDecals = 2048;
    private readonly List<ProjectedDecal> _decals = new(64);
    private readonly List<PbrDecal> _pbrDecals = new(64);
    private readonly HashSet<uint> _liveTextures = new();
    private uint _nextHandle = 1u;

    public int MaxDecals => DefaultMaxDecals;
    public int Count => _decals.Count;
    public int PbrCount => _pbrDecals.Count;
    public IReadOnlyList<ProjectedDecal> Decals => _decals;
    public IReadOnlyList<PbrDecal> PbrDecals => _pbrDecals;

    public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) =>
        UploadTextureRgba8(width, height, rgbaPixels, nearestFilter, DecalColorSpace.Srgb);

    public DecalTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter, DecalColorSpace colorSpace)
    {
        if (width == 0u || height == 0u || width > 2048u || height > 2048u)
            throw new ArgumentOutOfRangeException(nameof(width), "Decal texture dimensions must be in [1, 2048].");
        if (rgbaPixels.Length != (int)(width * height * 4u))
            throw new ArgumentException("RGBA8 buffer length must equal width * height * 4.", nameof(rgbaPixels));
        uint id = _nextHandle++;
        _liveTextures.Add(id);
        return new DecalTextureHandle(id);
    }

    public bool ReleaseTexture(DecalTextureHandle handle) =>
        handle.Value != 0u && _liveTextures.Remove(handle.Value);

    public void Clear() => _decals.Clear();

    public void Draw(in ProjectedDecal decal)
    {
        if (_decals.Count >= DefaultMaxDecals)
            throw new InvalidOperationException($"Projected decal count exceeded limit ({DefaultMaxDecals}).");
        if (decal.Texture.Value != 0u && !_liveTextures.Contains(decal.Texture.Value))
            throw new ArgumentException($"Decal texture handle {decal.Texture.Value} is invalid or released.", nameof(decal));
        _decals.Add(decal);
    }

    public void ClearPbr() => _pbrDecals.Clear();

    public void DrawPbr(in PbrDecal decal)
    {
        if (_pbrDecals.Count >= DefaultMaxDecals)
            throw new InvalidOperationException($"PBR decal count exceeded limit ({DefaultMaxDecals}).");
        if ((decal.AlbedoTexture.Value != 0u && !_liveTextures.Contains(decal.AlbedoTexture.Value)) ||
            (decal.NormalTexture.Value != 0u && !_liveTextures.Contains(decal.NormalTexture.Value)) ||
            (decal.ArmTexture.Value != 0u && !_liveTextures.Contains(decal.ArmTexture.Value)))
            throw new ArgumentException("PBR decal references an invalid or released texture handle.", nameof(decal));
        _pbrDecals.Add(decal);
    }
}
