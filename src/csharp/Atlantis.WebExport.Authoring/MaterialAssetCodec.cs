using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Atlantis.Gameplay;

namespace Atlantis.WebExport.Authoring;

// Canonical pure-managed PBR material representation emitted to glTF 2.0 + KHR_materials_* (Spec 0355 R1).
public sealed record WebMaterialDefinition(
    string MaterialGuid,
    string Name,
    string ShadingKind,
    float[] BaseColorFactor,
    float MetallicFactor,
    float RoughnessFactor,
    float[] EmissiveFactor,
    string AlphaMode,
    float AlphaCutoff,
    bool DoubleSided,
    string Filter,
    string AddressMode,
    float? ClearcoatFactor = null,
    float? ClearcoatRoughness = null,
    float[]? SheenColor = null,
    float? SheenRoughness = null,
    float? AnisotropyFactor = null,
    float? AnisotropyRotation = null,
    string? BaseColorTextureGuid = null,
    string? NormalMapTextureGuid = null,
    string? EmissiveTextureGuid = null,
    string? MetallicRoughnessTextureGuid = null,
    string? OcclusionTextureGuid = null);

// Strict pure-managed parser for Atlantis .material.txt v10..v15 mirroring src/asset_system/src/material_source.cpp.
public static class MaterialAssetCodec
{
    private const string V10 = "atlantis_material_source_version: 10";
    private const string V11 = "atlantis_material_source_version: 11";
    private const string V12 = "atlantis_material_source_version: 12";
    private const string V13 = "atlantis_material_source_version: 13";
    private const string V14 = "atlantis_material_source_version: 14";
    private const string V15 = "atlantis_material_source_version: 15";
    private const string MirrorLine = "backface_normal: mirror";

    public static WebMaterialDefinition LoadFile(string materialGuid, string path)
    {
        string text = File.ReadAllText(path);
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith(".material", StringComparison.OrdinalIgnoreCase))
            name = name[..^".material".Length];
        return Parse(materialGuid, name, text);
    }

    public static WebMaterialDefinition Parse(string materialGuid, string name, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("[WE_MAT] Empty material source.");

        var lines = SplitLines(text);
        if (lines.Count == 0) throw new InvalidDataException("[WE_MAT] Empty material source.");

        string hdr = lines[0];
        bool mirror = hdr == V14;
        bool mappedMirror = hdr == V15;
        bool combined = hdr == V13;
        bool occlusionOnly = hdr == V12;
        bool packedOnly = hdr == V11;
        if (!mirror && !mappedMirror && !combined && !occlusionOnly && !packedOnly && hdr != V10)
            throw new InvalidDataException($"[WE_MAT] Unsupported material source version '{hdr}'.");

        string? packedMap = null;
        string? occlusionMap = null;

        if (mirror)
        {
            if (lines.Count < 2 || lines[^1] != MirrorLine)
                throw new InvalidDataException("[WE_MAT] v14 material requires trailing 'backface_normal: mirror'.");
            lines.RemoveAt(lines.Count - 1);
            lines[0] = V10;
        }
        else if (mappedMirror)
        {
            if (lines.Count < 3 || lines[^1] != MirrorLine)
                throw new InvalidDataException("[WE_MAT] v15 material requires trailing 'backface_normal: mirror'.");
            lines.RemoveAt(lines.Count - 1);
            if (TryMatch(lines[^1], "occlusion_map_asset: ", out string occText))
            {
                occlusionMap = ParseGuid(occText, "occlusion_map_asset");
                lines.RemoveAt(lines.Count - 1);
            }
            if (lines.Count > 1 && TryMatch(lines[^1], "metallic_roughness_map_asset: ", out string mrText))
            {
                packedMap = ParseGuid(mrText, "metallic_roughness_map_asset");
                lines.RemoveAt(lines.Count - 1);
            }
            if (packedMap is null && occlusionMap is null)
                throw new InvalidDataException("[WE_MAT] v15 material requires metallic_roughness_map_asset or occlusion_map_asset.");
            lines[0] = V10;
        }
        else if (combined || occlusionOnly || packedOnly)
        {
            bool expectOcc = combined || occlusionOnly;
            string prefix = expectOcc ? "occlusion_map_asset: " : "metallic_roughness_map_asset: ";
            if (lines.Count < 2 || !TryMatch(lines[^1], prefix, out string mapText))
                throw new InvalidDataException($"[WE_MAT] Missing trailing '{prefix.Trim()}'.");
            string g = ParseGuid(mapText, prefix.Trim());
            if (expectOcc) occlusionMap = g; else packedMap = g;
            lines.RemoveAt(lines.Count - 1);
            if (combined && lines.Count > 1 && TryMatch(lines[^1], "metallic_roughness_map_asset: ", out string mrText))
            {
                packedMap = ParseGuid(mrText, "metallic_roughness_map_asset");
                lines.RemoveAt(lines.Count - 1);
            }
            lines[0] = V10;
        }

        if (lines.Count < 5 || lines.Count > 15)
            throw new InvalidDataException($"[WE_MAT] Unexpected material line count ({lines.Count}).");
        if (!TryMatch(lines[1], "kind: ", out string kind) || !IsSupportedKind(kind))
            throw new InvalidDataException($"[WE_MAT] Unknown or missing material kind '{lines[1]}'.");

        bool isPbrLobe = kind is "pbr_clearcoat" or "pbr_sheen" or "pbr_anisotropic";
        bool isLegacyTex = kind is "unlit_textured" or "lit_textured";

        float[] emissive = { 0f, 0f, 0f };
        string alphaMode = "OPAQUE";
        float alphaCutoff = 0.5f;
        string? emissiveTex = null;

        // Strip optional PBR properties (emissive_factor, alpha_mode, alpha_cutoff, emissive_texture) in strict order.
        if (lines.Count > 8)
        {
            if (isLegacyTex)
            {
                for (int i = 8; i < lines.Count; ++i)
                    if (FindOptionalSlot(lines[i]) >= 0)
                        throw new InvalidDataException($"[WE_MAT] Optional PBR field not supported for '{kind}'.");
            }
            else
            {
                int slot = isPbrLobe ? 10 : 8;
                int nextOrder = 0;
                while (slot < lines.Count)
                {
                    int opt = FindOptionalSlot(lines[slot]);
                    if (opt < 0) break;
                    if (opt < nextOrder)
                        throw new InvalidDataException("[WE_MAT] Optional material fields are out of order.");
                    string raw = lines[slot];
                    switch (opt)
                    {
                        case 0:
                            emissive = ParseFloats(raw["emissive_factor: ".Length..], 3, "emissive_factor");
                            break;
                        case 1:
                            alphaMode = ParseAlphaMode(raw["alpha_mode: ".Length..]);
                            break;
                        case 2:
                            alphaCutoff = ParseFinite(raw["alpha_cutoff: ".Length..], "alpha_cutoff");
                            break;
                        case 3:
                            emissiveTex = ParseGuid(raw["emissive_texture: ".Length..], "emissive_texture");
                            break;
                    }
                    lines.RemoveAt(slot);
                    nextOrder = opt + 1;
                }
                for (int i = 8; i < lines.Count; ++i)
                    if (FindOptionalSlot(lines[i]) >= 0)
                        throw new InvalidDataException("[WE_MAT] Optional material field out of order.");
            }
        }

        if (lines.Count is not (5 or 8 or 9 or 10 or 11))
            throw new InvalidDataException($"[WE_MAT] Invalid material line shape ({lines.Count}).");
        if (isPbrLobe && lines.Count is not (10 or 11))
            throw new InvalidDataException($"[WE_MAT] Kind '{kind}' requires its lobe pair.");
        if (!isPbrLobe && lines.Count is 10 or 11)
            throw new InvalidDataException($"[WE_MAT] Lobe fields not supported for '{kind}'.");

        if (!TryMatch(lines[2], "texture: ", out string texText))
            throw new InvalidDataException("[WE_MAT] Missing base texture GUID.");
        string baseTexGuid = ParseGuid(texText, "texture");

        if (!TryMatch(lines[3], "filter: ", out string filter) || filter is not ("linear" or "nearest"))
            throw new InvalidDataException($"[WE_MAT] Invalid filter '{lines[3]}'.");
        if (!TryMatch(lines[4], "address_mode: ", out string addr) || addr is not ("repeat" or "clamp_to_edge"))
            throw new InvalidDataException($"[WE_MAT] Invalid address_mode '{lines[4]}'.");

        float[] baseColor = { 1f, 1f, 1f, 1f };
        float metallic = isLegacyTex ? 0f : 1f;
        float roughness = 1f;
        if (lines.Count >= 8)
        {
            if (!TryMatch(lines[5], "base_color_factor: ", out string bcText))
                throw new InvalidDataException("[WE_MAT] Missing base_color_factor.");
            baseColor = ParseFloats(bcText, 4, "base_color_factor");
            if (!TryMatch(lines[6], "metallic_factor: ", out string mfText))
                throw new InvalidDataException("[WE_MAT] Missing metallic_factor.");
            metallic = ParseFinite(mfText, "metallic_factor");
            if (!TryMatch(lines[7], "roughness_factor: ", out string rfText))
                throw new InvalidDataException("[WE_MAT] Missing roughness_factor.");
            roughness = ParseFinite(rfText, "roughness_factor");
        }

        float? ccF = null, ccR = null, shR = null, anF = null, anRot = null;
        float[]? shColor = null;
        if (lines.Count is 10 or 11)
        {
            if (kind == "pbr_clearcoat")
            {
                if (!TryMatch(lines[8], "clearcoat_factor: ", out string f) || !TryMatch(lines[9], "clearcoat_roughness: ", out string cr))
                    throw new InvalidDataException("[WE_MAT] Malformed clearcoat fields.");
                ccF = ParseFinite(f, "clearcoat_factor");
                ccR = ParseFinite(cr, "clearcoat_roughness");
            }
            else if (kind == "pbr_sheen")
            {
                if (!TryMatch(lines[8], "sheen_color: ", out string sc) || !TryMatch(lines[9], "sheen_roughness: ", out string sr))
                    throw new InvalidDataException("[WE_MAT] Malformed sheen fields.");
                shColor = ParseFloats(sc, 3, "sheen_color");
                shR = ParseFinite(sr, "sheen_roughness");
            }
            else
            {
                if (!TryMatch(lines[8], "anisotropy_factor: ", out string af) || !TryMatch(lines[9], "anisotropy_rotation: ", out string ar))
                    throw new InvalidDataException("[WE_MAT] Malformed anisotropy fields.");
                anF = ParseFinite(af, "anisotropy_factor");
                anRot = ParseFinite(ar, "anisotropy_rotation");
            }
        }

        string? normalMap = null;
        if (lines.Count is 9 or 11)
        {
            if (isLegacyTex)
                throw new InvalidDataException($"[WE_MAT] Normal map not supported for '{kind}'.");
            int idx = lines.Count == 9 ? 8 : 10;
            if (!TryMatch(lines[idx], "normal_map: ", out string nmText))
                throw new InvalidDataException("[WE_MAT] Missing normal_map line.");
            normalMap = ParseGuid(nmText, "normal_map");
        }

        bool doubleSided = mirror || mappedMirror || alphaMode != "OPAQUE";
        return new WebMaterialDefinition(
            materialGuid.ToLowerInvariant(),
            name,
            kind,
            baseColor,
            metallic,
            roughness,
            emissive,
            alphaMode,
            alphaCutoff,
            doubleSided,
            filter,
            addr,
            ccF,
            ccR,
            shColor,
            shR,
            anF,
            anRot,
            baseTexGuid,
            normalMap,
            emissiveTex,
            packedMap,
            occlusionMap);
    }

    private static bool IsSupportedKind(string kind) =>
        kind is "pbr_direct_lit" or "pbr_clearcoat" or "pbr_sheen" or "pbr_anisotropic" or "unlit_textured" or "lit_textured";

    private static int FindOptionalSlot(string line)
    {
        if (line.StartsWith("emissive_factor: ", StringComparison.Ordinal)) return 0;
        if (line.StartsWith("alpha_mode: ", StringComparison.Ordinal)) return 1;
        if (line.StartsWith("alpha_cutoff: ", StringComparison.Ordinal)) return 2;
        if (line.StartsWith("emissive_texture: ", StringComparison.Ordinal)) return 3;
        return -1;
    }

    private static string ParseAlphaMode(string token) => token.Trim() switch
    {
        "opaque" => "OPAQUE",
        "mask" => "MASK",
        "blend" => "BLEND",
        _ => throw new InvalidDataException($"[WE_MAT] Unknown alpha_mode '{token}'."),
    };

    private static List<string> SplitLines(string text)
    {
        string normalized = text.Replace("\r\n", "\n").TrimStart('\uFEFF');
        var list = new List<string>();
        foreach (string line in normalized.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length > 0) list.Add(t);
        }
        return list;
    }

    private static bool TryMatch(string line, string prefix, out string rest)
    {
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            rest = line[prefix.Length..].Trim();
            return true;
        }
        rest = string.Empty;
        return false;
    }

    private static string ParseGuid(string token, string field)
    {
        if (!AssetGuid.TryParse(token.Trim(), out AssetGuid g))
            throw new InvalidDataException($"[WE_MAT] Invalid GUID '{token}' for {field}.");
        return g.ToString().ToLowerInvariant();
    }

    private static float ParseFinite(string token, string field)
    {
        if (!float.TryParse(token.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
            throw new InvalidDataException($"[WE_MAT] Invalid float '{token}' for {field}.");
        return v;
    }

    private static float[] ParseFloats(string raw, int count, string field)
    {
        string[] parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != count)
            throw new InvalidDataException($"[WE_MAT] Expected {count} floats for {field}, got {parts.Length}.");
        var arr = new float[count];
        for (int i = 0; i < count; ++i) arr[i] = ParseFinite(parts[i], field);
        return arr;
    }
}
