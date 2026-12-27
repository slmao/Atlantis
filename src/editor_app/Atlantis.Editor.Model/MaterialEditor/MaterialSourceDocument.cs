using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model.MaterialEditor;

public enum MaterialShadingKind
{
    UnlitTextured,
    LitTextured,
    PbrDirectLit,
    PbrClearcoat,
    PbrSheen,
    PbrAnisotropic,
    PbrTerrainSplat,
}

public enum MaterialAlphaState { Opaque, Mask, Blend, Additive }
public enum MaterialFilterMode { Linear, Nearest }
public enum MaterialAddressState { Repeat, ClampToEdge }
public enum MaterialTerrainTiling { WorldXz, MeshUv }

public enum MaterialTextureSlotKind { BaseColor, Normal, MetallicRoughness, Occlusion, Emissive }

public enum MaterialIssueSeverity { Warning, Error }

public sealed record MaterialValidationIssue(MaterialIssueSeverity Severity, string Code, string Message);

// Lossless CPU representation of a .material.txt source (v10..v16).
public sealed record MaterialSourceDocument
{
    public const float MaxEmissiveComponent = 65504.0f;

    public MaterialShadingKind Kind { get; init; } = MaterialShadingKind.PbrDirectLit;
    public AssetGuid TextureAsset { get; init; }
    public MaterialFilterMode Filter { get; init; } = MaterialFilterMode.Linear;
    public MaterialAddressState AddressMode { get; init; } = MaterialAddressState.Repeat;

    public float BaseColorR { get; init; } = 1.0f;
    public float BaseColorG { get; init; } = 1.0f;
    public float BaseColorB { get; init; } = 1.0f;
    public float BaseColorA { get; init; } = 1.0f;
    public float Metallic { get; init; } = 0.0f;
    public float Roughness { get; init; } = 0.5f;

    public float ClearcoatFactor { get; init; } = 0.0f;
    public float ClearcoatRoughness { get; init; } = 0.0f;
    public float SheenColorR { get; init; } = 0.0f;
    public float SheenColorG { get; init; } = 0.0f;
    public float SheenColorB { get; init; } = 0.0f;
    public float SheenRoughness { get; init; } = 0.0f;
    public float AnisotropyFactor { get; init; } = 0.0f;
    public float AnisotropyRotation { get; init; } = 0.0f;

    public float EmissiveR { get; init; } = 0.0f;
    public float EmissiveG { get; init; } = 0.0f;
    public float EmissiveB { get; init; } = 0.0f;
    public MaterialAlphaState AlphaMode { get; init; } = MaterialAlphaState.Opaque;
    public float AlphaCutoff { get; init; } = 0.5f;

    public AssetGuid? NormalMapAsset { get; init; }
    public AssetGuid? EmissiveTextureAsset { get; init; }
    public AssetGuid? MetallicRoughnessMapAsset { get; init; }
    public AssetGuid? OcclusionMapAsset { get; init; }
    public bool MirrorBackfaceNormal { get; init; }

    // Read-only v16 PbrTerrainSplat passthrough metadata.
    public AssetGuid? MacroTintMapAsset { get; init; }
    public AssetGuid? LayerAlbedoHeightAtlasAsset { get; init; }
    public AssetGuid? LayerNormalAtlasAsset { get; init; }
    public AssetGuid? LayerArmAtlasAsset { get; init; }
    public float LayerTiling0 { get; init; } = 0.2f;
    public float LayerTiling1 { get; init; } = 0.2f;
    public float LayerTiling2 { get; init; } = 0.2f;
    public float LayerTiling3 { get; init; } = 0.2f;
    public float HeightContrast { get; init; } = 0.2f;
    public float MacroStrength { get; init; } = 1.0f;
    public float NormalStrength { get; init; } = 1.0f;
    public MaterialTerrainTiling TilingSpace { get; init; } = MaterialTerrainTiling.WorldXz;

    public bool IsPbr => Kind is MaterialShadingKind.PbrDirectLit or MaterialShadingKind.PbrClearcoat
        or MaterialShadingKind.PbrSheen or MaterialShadingKind.PbrAnisotropic;

    public bool IsReadOnlyKind => Kind == MaterialShadingKind.PbrTerrainSplat;

    public bool HasEmissive => EmissiveR != 0f || EmissiveG != 0f || EmissiveB != 0f;

    public bool SupportsPackedMaps => Kind == MaterialShadingKind.PbrDirectLit &&
        AlphaMode is MaterialAlphaState.Opaque or MaterialAlphaState.Mask;

    public bool SupportsMirrorBackface => Kind == MaterialShadingKind.PbrDirectLit &&
        AlphaMode == MaterialAlphaState.Mask && NormalMapAsset is { IsNil: false };

    public AssetGuid? GetTexture(MaterialTextureSlotKind slot) => slot switch
    {
        MaterialTextureSlotKind.BaseColor => TextureAsset.IsNil ? null : TextureAsset,
        MaterialTextureSlotKind.Normal => NormalMapAsset,
        MaterialTextureSlotKind.MetallicRoughness => MetallicRoughnessMapAsset,
        MaterialTextureSlotKind.Occlusion => OcclusionMapAsset,
        MaterialTextureSlotKind.Emissive => EmissiveTextureAsset,
        _ => null,
    };

    public MaterialSourceDocument WithTexture(MaterialTextureSlotKind slot, AssetGuid? guid) => slot switch
    {
        MaterialTextureSlotKind.BaseColor => this with { TextureAsset = guid ?? default },
        MaterialTextureSlotKind.Normal => this with
        {
            NormalMapAsset = guid,
            MirrorBackfaceNormal = guid is { IsNil: false } && MirrorBackfaceNormal,
        },
        MaterialTextureSlotKind.MetallicRoughness => this with { MetallicRoughnessMapAsset = guid },
        MaterialTextureSlotKind.Occlusion => this with { OcclusionMapAsset = guid },
        MaterialTextureSlotKind.Emissive => this with { EmissiveTextureAsset = guid },
        _ => this,
    };

    // Cleans incompatible state cleanly when switching shading kind or alpha mode.
    public MaterialSourceDocument WithKind(MaterialShadingKind next)
    {
        if (next == Kind) return this;
        var doc = this with { Kind = next };
        if (!doc.IsPbr)
        {
            return doc with
            {
                AlphaMode = MaterialAlphaState.Opaque,
                AlphaCutoff = 0.5f,
                NormalMapAsset = null,
                EmissiveTextureAsset = null,
                MetallicRoughnessMapAsset = null,
                OcclusionMapAsset = null,
                MirrorBackfaceNormal = false,
                EmissiveR = 0f, EmissiveG = 0f, EmissiveB = 0f,
                ClearcoatFactor = 0f, ClearcoatRoughness = 0f,
                SheenColorR = 0f, SheenColorG = 0f, SheenColorB = 0f, SheenRoughness = 0f,
                AnisotropyFactor = 0f, AnisotropyRotation = 0f,
            };
        }
        if (next != MaterialShadingKind.PbrDirectLit)
        {
            doc = doc with
            {
                MetallicRoughnessMapAsset = null,
                OcclusionMapAsset = null,
                MirrorBackfaceNormal = false,
            };
        }
        if (next == MaterialShadingKind.PbrClearcoat && doc.ClearcoatFactor == 0f && doc.ClearcoatRoughness == 0f)
            doc = doc with { ClearcoatFactor = 0.8f, ClearcoatRoughness = 0.1f };
        if (next == MaterialShadingKind.PbrSheen &&
            doc.SheenColorR == 0f && doc.SheenColorG == 0f && doc.SheenColorB == 0f && doc.SheenRoughness == 0f)
            doc = doc with { SheenColorR = 0.9f, SheenColorG = 0.9f, SheenColorB = 0.95f, SheenRoughness = 0.5f };
        if (next == MaterialShadingKind.PbrAnisotropic && doc.AnisotropyFactor == 0f)
            doc = doc with { AnisotropyFactor = 0.6f, AnisotropyRotation = 0f };
        return doc;
    }

    public MaterialSourceDocument WithAlphaMode(MaterialAlphaState mode)
    {
        var doc = this with
        {
            AlphaMode = mode,
            AlphaCutoff = mode == MaterialAlphaState.Opaque ? 0.5f : AlphaCutoff,
        };
        if (mode is MaterialAlphaState.Blend or MaterialAlphaState.Additive)
            doc = doc with { MetallicRoughnessMapAsset = null, OcclusionMapAsset = null, MirrorBackfaceNormal = false };
        else if (mode != MaterialAlphaState.Mask)
            doc = doc with { MirrorBackfaceNormal = false };
        return doc;
    }

    public IReadOnlyList<MaterialValidationIssue> Validate()
    {
        var issues = new List<MaterialValidationIssue>();
        if (IsReadOnlyKind)
        {
            issues.Add(new(MaterialIssueSeverity.Error, "ReadOnlyKind",
                "Terrain splat materials (v16) are read-only in Material Studio."));
            return issues;
        }
        if (TextureAsset.IsNil)
            issues.Add(new(MaterialIssueSeverity.Error, "MissingBaseTexture", "Base color texture is required."));

        static bool Unit(float v) => float.IsFinite(v) && v >= 0f && v <= 1f;
        if (!Unit(BaseColorR) || !Unit(BaseColorG) || !Unit(BaseColorB) || !Unit(BaseColorA))
            issues.Add(new(MaterialIssueSeverity.Error, "BaseColorRange", "Base color RGBA must be within [0, 1]."));
        if (!Unit(Metallic) || !Unit(Roughness))
            issues.Add(new(MaterialIssueSeverity.Error, "SurfaceFactorRange", "Metallic and Roughness must be within [0, 1]."));
        if (!Unit(AlphaCutoff))
            issues.Add(new(MaterialIssueSeverity.Error, "AlphaCutoffRange", "Alpha cutoff must be within [0, 1]."));

        static bool EmissiveValid(float v) => float.IsFinite(v) && v >= 0f && v <= MaxEmissiveComponent;
        if (!EmissiveValid(EmissiveR) || !EmissiveValid(EmissiveG) || !EmissiveValid(EmissiveB))
            issues.Add(new(MaterialIssueSeverity.Error, "EmissiveRange", "Emissive RGB must be within [0, 65504]."));

        if (!IsPbr)
        {
            if (AlphaMode != MaterialAlphaState.Opaque || AlphaCutoff != 0.5f)
                issues.Add(new(MaterialIssueSeverity.Error, "AlphaUnsupported", "Unlit/Lit materials only support Opaque alpha mode."));
            if (NormalMapAsset is not null || EmissiveTextureAsset is not null || HasEmissive)
                issues.Add(new(MaterialIssueSeverity.Error, "PbrMapsUnsupported", "Unlit/Lit materials do not support normal or emissive inputs."));
        }

        if ((MetallicRoughnessMapAsset is not null || OcclusionMapAsset is not null) && !SupportsPackedMaps)
            issues.Add(new(MaterialIssueSeverity.Error, "PackedMapsUnsupported",
                "Metallic-Roughness and Occlusion maps require PBR Standard with Opaque or Mask alpha mode."));
        if ((MetallicRoughnessMapAsset is not null || OcclusionMapAsset is not null) &&
            AlphaMode == MaterialAlphaState.Opaque && AlphaCutoff != 0.5f)
            issues.Add(new(MaterialIssueSeverity.Error, "OpaqueCutoff",
                "Opaque mapped materials require alpha cutoff 0.5."));
        if (MirrorBackfaceNormal && !SupportsMirrorBackface)
            issues.Add(new(MaterialIssueSeverity.Error, "MirrorBackfaceUnsupported",
                "Mirror backface normal requires PBR Standard + Mask alpha mode + Normal map."));

        if (Kind == MaterialShadingKind.PbrClearcoat && (!Unit(ClearcoatFactor) || !Unit(ClearcoatRoughness)))
            issues.Add(new(MaterialIssueSeverity.Error, "ClearcoatRange", "Clearcoat factor and roughness must be in [0, 1]."));
        if (Kind == MaterialShadingKind.PbrSheen &&
            (!Unit(SheenColorR) || !Unit(SheenColorG) || !Unit(SheenColorB) || !Unit(SheenRoughness)))
            issues.Add(new(MaterialIssueSeverity.Error, "SheenRange", "Sheen RGB and roughness must be in [0, 1]."));
        if (Kind == MaterialShadingKind.PbrAnisotropic &&
            (!float.IsFinite(AnisotropyFactor) || AnisotropyFactor < -1f || AnisotropyFactor > 1f || !float.IsFinite(AnisotropyRotation)))
            issues.Add(new(MaterialIssueSeverity.Error, "AnisotropyRange", "Anisotropy factor must be in [-1, 1] with finite rotation."));

        if (AlphaMode == MaterialAlphaState.Blend && BaseColorA >= 0.999f)
            issues.Add(new(MaterialIssueSeverity.Warning, "OpaqueBlend",
                "Blend mode with Alpha = 1.0 relies solely on base texture alpha."));
        if (EmissiveTextureAsset is not null && !HasEmissive)
            issues.Add(new(MaterialIssueSeverity.Warning, "ZeroEmissiveFactor",
                "Emissive texture is bound, but emissive factor is 0 (no glow)."));
        return issues;
    }
}

public sealed record MaterialPreset(string Name, string Description, Func<MaterialSourceDocument, MaterialSourceDocument> Apply);

public static class MaterialPresets
{
    public static IReadOnlyList<MaterialPreset> All { get; } =
    [
        new("Matte", "Dielectric matte PBR surface", d => d.WithKind(MaterialShadingKind.PbrDirectLit).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.8f, BaseColorG = 0.8f, BaseColorB = 0.8f, BaseColorA = 1f, Metallic = 0f, Roughness = 0.82f, EmissiveR = 0f, EmissiveG = 0f, EmissiveB = 0f }),
        new("Metal", "Polished metallic PBR surface", d => d.WithKind(MaterialShadingKind.PbrDirectLit).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.92f, BaseColorG = 0.82f, BaseColorB = 0.56f, BaseColorA = 1f, Metallic = 1f, Roughness = 0.22f, EmissiveR = 0f, EmissiveG = 0f, EmissiveB = 0f }),
        new("Clearcoat", "Automotive lacquered paint", d => d.WithKind(MaterialShadingKind.PbrClearcoat).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.65f, BaseColorG = 0.08f, BaseColorB = 0.1f, BaseColorA = 1f, Metallic = 0.35f, Roughness = 0.35f, ClearcoatFactor = 1f, ClearcoatRoughness = 0.08f }),
        new("Fabric", "Soft cloth with velvet sheen", d => d.WithKind(MaterialShadingKind.PbrSheen).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.18f, BaseColorG = 0.26f, BaseColorB = 0.42f, BaseColorA = 1f, Metallic = 0f, Roughness = 0.85f, SheenColorR = 0.85f, SheenColorG = 0.88f, SheenColorB = 0.96f, SheenRoughness = 0.45f }),
        new("Brushed", "Anisotropic brushed steel", d => d.WithKind(MaterialShadingKind.PbrAnisotropic).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.78f, BaseColorG = 0.8f, BaseColorB = 0.84f, BaseColorA = 1f, Metallic = 0.95f, Roughness = 0.3f, AnisotropyFactor = 0.75f, AnisotropyRotation = 0f }),
        new("Foliage", "Alpha-masked cutout leaf/fence", d => d.WithKind(MaterialShadingKind.PbrDirectLit).WithAlphaMode(MaterialAlphaState.Mask) with
            { BaseColorR = 0.32f, BaseColorG = 0.58f, BaseColorB = 0.24f, BaseColorA = 1f, Metallic = 0f, Roughness = 0.72f, AlphaCutoff = 0.5f, MirrorBackfaceNormal = d.NormalMapAsset is { IsNil: false } }),
        new("Glass", "Alpha-blended translucent glass", d => d.WithKind(MaterialShadingKind.PbrDirectLit).WithAlphaMode(MaterialAlphaState.Blend) with
            { BaseColorR = 0.85f, BaseColorG = 0.93f, BaseColorB = 0.98f, BaseColorA = 0.28f, Metallic = 0f, Roughness = 0.08f }),
        new("Emissive", "HDR self-lit neon accent", d => d.WithKind(MaterialShadingKind.PbrDirectLit).WithAlphaMode(MaterialAlphaState.Opaque) with
            { BaseColorR = 0.12f, BaseColorG = 0.14f, BaseColorB = 0.18f, BaseColorA = 1f, Metallic = 0.1f, Roughness = 0.4f, EmissiveR = 0.4f, EmissiveG = 3.2f, EmissiveB = 6.0f }),
        new("Unlit", "Flat unlit textured shader", d => d.WithKind(MaterialShadingKind.UnlitTextured) with
            { BaseColorR = 1f, BaseColorG = 1f, BaseColorB = 1f, BaseColorA = 1f, Metallic = 0f, Roughness = 1f }),
    ];
}
