using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model.MaterialEditor;

public sealed record MaterialParseOutcome(MaterialSourceDocument? Document, string? Error)
{
    public bool IsOk => Document is not null && Error is null;
}

// Lossless C# mirror of src/asset_system/src/material_source.cpp (v10..v16 parse, v10..v15 serialize).
public static class MaterialSourceCodec
{
    private const string V10 = "atlantis_material_source_version: 10";
    private const string V11 = "atlantis_material_source_version: 11";
    private const string V12 = "atlantis_material_source_version: 12";
    private const string V13 = "atlantis_material_source_version: 13";
    private const string V14 = "atlantis_material_source_version: 14";
    private const string V15 = "atlantis_material_source_version: 15";
    private const string V16 = "atlantis_material_source_version: 16";

    private const string MirrorLine = "backface_normal: mirror";

    public static MaterialParseOutcome Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return Fail("Empty material source.");
        var lines = SplitLines(text);
        if (lines.Count == 0) return Fail("Empty material source.");
        if (lines[0] == V16) return ParseTerrainSplat(lines);

        bool mirror = lines[0] == V14;
        bool mappedMirror = lines[0] == V15;
        bool combined = lines[0] == V13;
        bool occlusionOnly = lines[0] == V12;
        bool packedOnly = lines[0] == V11;

        if (!mirror && !mappedMirror && !combined && !occlusionOnly && !packedOnly && lines[0] != V10)
            return Fail("Unsupported material source version: " + lines[0]);

        AssetGuid? packedMap = null;
        AssetGuid? occlusionMap = null;

        if (mirror)
        {
            if (lines.Count < 2 || lines[^1] != MirrorLine) return Fail("Expected trailing backface_normal: mirror.");
            lines.RemoveAt(lines.Count - 1);
            lines[0] = V10;
        }
        else if (mappedMirror)
        {
            if (lines.Count < 3 || lines[^1] != MirrorLine) return Fail("Expected trailing backface_normal: mirror.");
            lines.RemoveAt(lines.Count - 1);
            if (TryMatch(lines[^1], "occlusion_map_asset: ", out string occText))
            {
                if (!TryGuid(occText, out AssetGuid g)) return Fail("Invalid occlusion_map_asset GUID.");
                occlusionMap = g;
                lines.RemoveAt(lines.Count - 1);
            }
            if (lines.Count > 1 && TryMatch(lines[^1], "metallic_roughness_map_asset: ", out string mrText))
            {
                if (!TryGuid(mrText, out AssetGuid g)) return Fail("Invalid metallic_roughness_map_asset GUID.");
                packedMap = g;
                lines.RemoveAt(lines.Count - 1);
            }
            if (packedMap is null && occlusionMap is null)
                return Fail("v15 material requires metallic_roughness_map_asset or occlusion_map_asset.");
            lines[0] = V10;
        }
        else if (combined || occlusionOnly || packedOnly)
        {
            bool expectOcclusion = combined || occlusionOnly;
            string prefix = expectOcclusion ? "occlusion_map_asset: " : "metallic_roughness_map_asset: ";
            if (lines.Count < 2 || !TryMatch(lines[^1], prefix, out string mapText) || !TryGuid(mapText, out AssetGuid g))
                return Fail($"Invalid or missing {prefix.Trim()}.");
            if (expectOcclusion) occlusionMap = g; else packedMap = g;
            lines.RemoveAt(lines.Count - 1);
            if (combined && lines.Count > 1 && TryMatch(lines[^1], "metallic_roughness_map_asset: ", out string mrText))
            {
                if (!TryGuid(mrText, out AssetGuid mr)) return Fail("Invalid metallic_roughness_map_asset GUID.");
                packedMap = mr;
                lines.RemoveAt(lines.Count - 1);
            }
            lines[0] = V10;
        }

        if (lines.Count < 5 || lines.Count > 15) return Fail("Unexpected material source line count.");
        if (!TryMatch(lines[1], "kind: ", out string kindToken) || !TryParseKind(kindToken, out var kind))
            return Fail("Unknown or missing material kind.");
        if (kind == MaterialShadingKind.PbrTerrainSplat) return Fail("pbr_terrain_splat requires version 16.");

        float emR = 0f, emG = 0f, emB = 0f, alphaCutoff = 0.5f;
        var alphaMode = MaterialAlphaState.Opaque;
        AssetGuid? emissiveTexture = null;

        // Parse and strip optional PBR lines (emissive_factor, alpha_mode, alpha_cutoff, emissive_texture) in strict order.
        if (lines.Count > 8)
        {
            if (kind is MaterialShadingKind.UnlitTextured or MaterialShadingKind.LitTextured)
            {
                for (int i = 8; i < lines.Count; ++i)
                    if (FindOptionalSlot(lines[i]) >= 0) return Fail("Optional PBR field not supported for " + kindToken);
            }
            else
            {
                int slot = kind is MaterialShadingKind.PbrClearcoat or MaterialShadingKind.PbrSheen or MaterialShadingKind.PbrAnisotropic ? 10 : 8;
                int nextOrder = 0;
                while (slot < lines.Count)
                {
                    int opt = FindOptionalSlot(lines[slot]);
                    if (opt < 0) break;
                    if (opt < nextOrder) return Fail("Optional material fields are out of order.");
                    string raw = lines[slot];
                    switch (opt)
                    {
                        case 0:
                            if (!TryParseFloats(raw["emissive_factor: ".Length..], 3, out float[] em)) return Fail("Malformed emissive_factor.");
                            emR = em[0]; emG = em[1]; emB = em[2];
                            break;
                        case 1:
                            if (!TryParseAlphaMode(raw["alpha_mode: ".Length..], out alphaMode)) return Fail("Unknown alpha_mode.");
                            break;
                        case 2:
                            if (!TryFloat(raw["alpha_cutoff: ".Length..], out alphaCutoff)) return Fail("Malformed alpha_cutoff.");
                            break;
                        case 3:
                            if (!TryGuid(raw["emissive_texture: ".Length..], out AssetGuid eg)) return Fail("Malformed emissive_texture GUID.");
                            emissiveTexture = eg;
                            break;
                    }
                    lines.RemoveAt(slot);
                    nextOrder = opt + 1;
                }
                for (int i = 8; i < lines.Count; ++i)
                    if (FindOptionalSlot(lines[i]) >= 0) return Fail("Optional material field out of order.");
            }
        }

        if (lines.Count is not (5 or 8 or 9 or 10 or 11)) return Fail("Invalid material line shape.");
        bool needsLobePair = kind is MaterialShadingKind.PbrClearcoat or MaterialShadingKind.PbrSheen or MaterialShadingKind.PbrAnisotropic;
        if (needsLobePair && lines.Count is not (10 or 11)) return Fail($"Kind {kindToken} requires its lobe fields.");
        if (!needsLobePair && lines.Count is 10 or 11) return Fail($"Lobe fields are not supported for {kindToken}.");

        if (!TryMatch(lines[2], "texture: ", out string texText) || !TryGuid(texText, out AssetGuid textureAsset))
            return Fail("Missing or invalid base texture GUID.");
        if (!TryMatch(lines[3], "filter: ", out string filterText) || !TryParseFilter(filterText, out var filter))
            return Fail("Missing or invalid sampler filter.");
        if (!TryMatch(lines[4], "address_mode: ", out string addrText) || !TryParseAddress(addrText, out var address))
            return Fail("Missing or invalid sampler address_mode.");

        float r = 1f, g0 = 1f, b = 1f, a = 1f, metallic = 1f, roughness = 1f;
        if (lines.Count >= 8)
        {
            if (!TryMatch(lines[5], "base_color_factor: ", out string bcText) || !TryParseFloats(bcText, 4, out float[] bc))
                return Fail("Missing or malformed base_color_factor.");
            r = bc[0]; g0 = bc[1]; b = bc[2]; a = bc[3];
            if (!TryMatch(lines[6], "metallic_factor: ", out string mfText) || !TryFloat(mfText, out metallic))
                return Fail("Missing or malformed metallic_factor.");
            if (!TryMatch(lines[7], "roughness_factor: ", out string rfText) || !TryFloat(rfText, out roughness))
                return Fail("Missing or malformed roughness_factor.");
        }

        float ccF = 0f, ccR = 0f, shR = 0f, shG = 0f, shB = 0f, shRough = 0f, anF = 0f, anRot = 0f;
        if (lines.Count is 10 or 11)
        {
            if (kind == MaterialShadingKind.PbrClearcoat)
            {
                if (!TryMatch(lines[8], "clearcoat_factor: ", out string f) || !TryFloat(f, out ccF) ||
                    !TryMatch(lines[9], "clearcoat_roughness: ", out string cr) || !TryFloat(cr, out ccR))
                    return Fail("Malformed clearcoat fields.");
            }
            else if (kind == MaterialShadingKind.PbrSheen)
            {
                if (!TryMatch(lines[8], "sheen_color: ", out string sc) || !TryParseFloats(sc, 3, out float[] sv) ||
                    !TryMatch(lines[9], "sheen_roughness: ", out string sr) || !TryFloat(sr, out shRough))
                    return Fail("Malformed sheen fields.");
                shR = sv[0]; shG = sv[1]; shB = sv[2];
            }
            else
            {
                if (!TryMatch(lines[8], "anisotropy_factor: ", out string af) || !TryFloat(af, out anF) ||
                    !TryMatch(lines[9], "anisotropy_rotation: ", out string ar) || !TryFloat(ar, out anRot))
                    return Fail("Malformed anisotropy fields.");
            }
        }

        AssetGuid? normalMap = null;
        if (lines.Count is 9 or 11)
        {
            if (kind is MaterialShadingKind.UnlitTextured or MaterialShadingKind.LitTextured)
                return Fail("Normal map not supported for " + kindToken);
            int idx = lines.Count == 9 ? 8 : 10;
            if (!TryMatch(lines[idx], "normal_map: ", out string nmText) || !TryGuid(nmText, out AssetGuid nm))
                return Fail("Missing or invalid normal_map GUID.");
            normalMap = nm;
        }

        if ((packedMap is not null || occlusionMap is not null) &&
            (kind != MaterialShadingKind.PbrDirectLit ||
             alphaMode is not (MaterialAlphaState.Opaque or MaterialAlphaState.Mask) ||
             (alphaMode == MaterialAlphaState.Opaque && alphaCutoff != 0.5f)))
            return Fail("Mapped metallic-roughness/occlusion requires PBR Standard with Opaque or Mask alpha mode.");
        if (!mappedMirror && occlusionMap is not null && combined != (normalMap is not null || packedMap is not null))
            return Fail("Combined occlusion version mismatch.");
        if ((mirror || mappedMirror) &&
            (kind != MaterialShadingKind.PbrDirectLit || alphaMode != MaterialAlphaState.Mask || normalMap is null))
            return Fail("backface_normal: mirror requires PBR Standard + Mask + normal_map.");

        return new(new MaterialSourceDocument
        {
            Kind = kind,
            TextureAsset = textureAsset,
            Filter = filter,
            AddressMode = address,
            BaseColorR = r, BaseColorG = g0, BaseColorB = b, BaseColorA = a,
            Metallic = metallic, Roughness = roughness,
            ClearcoatFactor = ccF, ClearcoatRoughness = ccR,
            SheenColorR = shR, SheenColorG = shG, SheenColorB = shB, SheenRoughness = shRough,
            AnisotropyFactor = anF, AnisotropyRotation = anRot,
            EmissiveR = emR, EmissiveG = emG, EmissiveB = emB,
            AlphaMode = alphaMode, AlphaCutoff = alphaCutoff,
            NormalMapAsset = normalMap,
            EmissiveTextureAsset = emissiveTexture,
            MetallicRoughnessMapAsset = packedMap,
            OcclusionMapAsset = occlusionMap,
            MirrorBackfaceNormal = mirror || mappedMirror,
        }, null);
    }

    public static string Serialize(MaterialSourceDocument doc)
    {
        if (doc.IsReadOnlyKind)
            throw new InvalidOperationException("PbrTerrainSplat (v16) materials are read-only.");

        bool hasPacked = doc.MetallicRoughnessMapAsset is { IsNil: false };
        bool hasOcclusion = doc.OcclusionMapAsset is { IsNil: false };
        bool hasNormal = doc.NormalMapAsset is { IsNil: false };
        bool mappedMirror = doc.MirrorBackfaceNormal && (hasPacked || hasOcclusion);
        bool combined = hasOcclusion && (hasNormal || hasPacked);

        string version = mappedMirror ? V15
            : doc.MirrorBackfaceNormal ? V14
            : combined ? V13
            : hasOcclusion ? V12
            : hasPacked ? V11
            : V10;

        var sb = new StringBuilder(384);
        sb.Append(version).Append('\n');
        sb.Append("kind: ").Append(FormatKind(doc.Kind)).Append('\n');
        sb.Append("texture: ").Append(doc.TextureAsset).Append('\n');
        sb.Append("filter: ").Append(doc.Filter == MaterialFilterMode.Nearest ? "nearest" : "linear").Append('\n');
        sb.Append("address_mode: ").Append(doc.AddressMode == MaterialAddressState.ClampToEdge ? "clamp_to_edge" : "repeat").Append('\n');
        sb.Append("base_color_factor: ")
            .Append(Fmt(doc.BaseColorR)).Append(' ').Append(Fmt(doc.BaseColorG)).Append(' ')
            .Append(Fmt(doc.BaseColorB)).Append(' ').Append(Fmt(doc.BaseColorA)).Append('\n');
        sb.Append("metallic_factor: ").Append(Fmt(doc.Metallic)).Append('\n');
        sb.Append("roughness_factor: ").Append(Fmt(doc.Roughness)).Append('\n');

        if (doc.Kind == MaterialShadingKind.PbrClearcoat)
        {
            sb.Append("clearcoat_factor: ").Append(Fmt(doc.ClearcoatFactor)).Append('\n');
            sb.Append("clearcoat_roughness: ").Append(Fmt(doc.ClearcoatRoughness)).Append('\n');
        }
        else if (doc.Kind == MaterialShadingKind.PbrSheen)
        {
            sb.Append("sheen_color: ").Append(Fmt(doc.SheenColorR)).Append(' ')
                .Append(Fmt(doc.SheenColorG)).Append(' ').Append(Fmt(doc.SheenColorB)).Append('\n');
            sb.Append("sheen_roughness: ").Append(Fmt(doc.SheenRoughness)).Append('\n');
        }
        else if (doc.Kind == MaterialShadingKind.PbrAnisotropic)
        {
            sb.Append("anisotropy_factor: ").Append(Fmt(doc.AnisotropyFactor)).Append('\n');
            sb.Append("anisotropy_rotation: ").Append(Fmt(doc.AnisotropyRotation)).Append('\n');
        }

        if (doc.HasEmissive)
        {
            sb.Append("emissive_factor: ").Append(Fmt(doc.EmissiveR)).Append(' ')
                .Append(Fmt(doc.EmissiveG)).Append(' ').Append(Fmt(doc.EmissiveB)).Append('\n');
        }
        if (doc.AlphaMode != MaterialAlphaState.Opaque)
            sb.Append("alpha_mode: ").Append(FormatAlphaMode(doc.AlphaMode)).Append('\n');
        if (doc.AlphaCutoff != 0.5f)
            sb.Append("alpha_cutoff: ").Append(Fmt(doc.AlphaCutoff)).Append('\n');
        if (doc.EmissiveTextureAsset is { IsNil: false } emTex)
            sb.Append("emissive_texture: ").Append(emTex).Append('\n');
        if (doc.NormalMapAsset is { IsNil: false } norm)
            sb.Append("normal_map: ").Append(norm).Append('\n');
        if (doc.MetallicRoughnessMapAsset is { IsNil: false } mr)
            sb.Append("metallic_roughness_map_asset: ").Append(mr).Append('\n');
        if (doc.OcclusionMapAsset is { IsNil: false } occ)
            sb.Append("occlusion_map_asset: ").Append(occ).Append('\n');
        if (doc.MirrorBackfaceNormal)
            sb.Append(MirrorLine).Append('\n');

        return sb.ToString();
    }

    private static MaterialParseOutcome ParseTerrainSplat(List<string> lines)
    {
        if (lines.Count < 9) return Fail("Incomplete v16 terrain splat material.");
        if (!TryMatch(lines[1], "kind: ", out string kindToken) || kindToken != "pbr_terrain_splat")
            return Fail("v16 requires kind: pbr_terrain_splat.");
        if (!TryMatch(lines[2], "texture: ", out string tex) || !TryGuid(tex, out AssetGuid baseTex))
            return Fail("Invalid base texture GUID.");
        if (!TryMatch(lines[3], "filter: ", out string ft) || !TryParseFilter(ft, out var filter))
            return Fail("Invalid filter.");
        if (!TryMatch(lines[4], "address_mode: ", out string ad) || !TryParseAddress(ad, out var addr))
            return Fail("Invalid address_mode.");

        int idx = 5;
        float r = 1f, g = 1f, b = 1f, a = 1f, m = 1f, rough = 1f;
        if (idx < lines.Count && TryMatch(lines[idx], "base_color_factor: ", out string bc))
        {
            if (idx + 2 >= lines.Count || !TryParseFloats(bc, 4, out float[] bcv) ||
                !TryMatch(lines[idx + 1], "metallic_factor: ", out string mfv) || !TryFloat(mfv, out m) ||
                !TryMatch(lines[idx + 2], "roughness_factor: ", out string rfv) || !TryFloat(rfv, out rough))
                return Fail("Malformed terrain base factors.");
            r = bcv[0]; g = bcv[1]; b = bcv[2]; a = bcv[3];
            idx += 3;
        }
        if (idx + 4 > lines.Count ||
            !TryMatch(lines[idx++], "macro_tint_map: ", out string mt) || !TryGuid(mt, out AssetGuid macro) ||
            !TryMatch(lines[idx++], "layer_albedo_height_atlas: ", out string ah) || !TryGuid(ah, out AssetGuid albedoH) ||
            !TryMatch(lines[idx++], "layer_normal_atlas: ", out string na) || !TryGuid(na, out AssetGuid normalA) ||
            !TryMatch(lines[idx++], "layer_arm_atlas: ", out string aa) || !TryGuid(aa, out AssetGuid armA))
            return Fail("Missing terrain splat atlas GUIDs.");

        float t0 = 0.2f, t1 = 0.2f, t2 = 0.2f, t3 = 0.2f, hc = 0.2f, ms = 1f, ns = 1f;
        var space = MaterialTerrainTiling.WorldXz;
        if (idx < lines.Count && TryMatch(lines[idx], "layer_tiling: ", out string lt))
        {
            if (!TryParseFloats(lt, 4, out float[] tv)) return Fail("Malformed layer_tiling.");
            t0 = tv[0]; t1 = tv[1]; t2 = tv[2]; t3 = tv[3]; idx++;
        }
        if (idx < lines.Count && TryMatch(lines[idx], "height_contrast: ", out string hcs))
        {
            if (!TryFloat(hcs, out hc)) return Fail("Malformed height_contrast.");
            idx++;
        }
        if (idx < lines.Count && TryMatch(lines[idx], "macro_strength: ", out string mss))
        {
            if (!TryFloat(mss, out ms)) return Fail("Malformed macro_strength.");
            idx++;
        }
        if (idx < lines.Count && TryMatch(lines[idx], "normal_strength: ", out string nss))
        {
            if (!TryFloat(nss, out ns)) return Fail("Malformed normal_strength.");
            idx++;
        }
        if (idx < lines.Count && TryMatch(lines[idx], "tiling_space: ", out string ts))
        {
            if (ts == "world_xz") space = MaterialTerrainTiling.WorldXz;
            else if (ts == "mesh_uv") space = MaterialTerrainTiling.MeshUv;
            else return Fail("Unknown tiling_space.");
            idx++;
        }
        if (idx < lines.Count) return Fail("Unexpected trailing terrain splat content.");

        return new(new MaterialSourceDocument
        {
            Kind = MaterialShadingKind.PbrTerrainSplat,
            TextureAsset = baseTex, Filter = filter, AddressMode = addr,
            BaseColorR = r, BaseColorG = g, BaseColorB = b, BaseColorA = a,
            Metallic = m, Roughness = rough,
            MacroTintMapAsset = macro, LayerAlbedoHeightAtlasAsset = albedoH,
            LayerNormalAtlasAsset = normalA, LayerArmAtlasAsset = armA,
            LayerTiling0 = t0, LayerTiling1 = t1, LayerTiling2 = t2, LayerTiling3 = t3,
            HeightContrast = hc, MacroStrength = ms, NormalStrength = ns, TilingSpace = space,
        }, null);
    }

    private static MaterialParseOutcome Fail(string error) => new(null, error);

    private static List<string> SplitLines(string text)
    {
        ReadOnlySpan<char> body = text.AsSpan();
        if (body.Length > 0 && body[^1] == '\n') body = body[..^1];
        var list = new List<string>(16);
        int start = 0;
        for (int i = 0; i <= body.Length; ++i)
        {
            if (i == body.Length || body[i] == '\n')
            {
                var slice = body[start..i];
                if (slice.Length > 0 && slice[^1] == '\r') slice = slice[..^1];
                list.Add(slice.ToString());
                start = i + 1;
            }
        }
        return list;
    }

    private static int FindOptionalSlot(string line) =>
        line.StartsWith("emissive_factor: ", StringComparison.Ordinal) ? 0
        : line.StartsWith("alpha_mode: ", StringComparison.Ordinal) ? 1
        : line.StartsWith("alpha_cutoff: ", StringComparison.Ordinal) ? 2
        : line.StartsWith("emissive_texture: ", StringComparison.Ordinal) ? 3 : -1;

    private static bool TryMatch(string line, string prefix, out string value)
    {
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = line[prefix.Length..];
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGuid(string token, out AssetGuid guid) =>
        AssetGuid.TryParse(token, out guid) && !guid.IsNil;

    private static bool TryFloat(string token, out float value) =>
        float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static bool TryParseFloats(string text, int expected, out float[] values)
    {
        values = new float[expected];
        string[] parts = text.Split(' ');
        if (parts.Length != expected) return false;
        for (int i = 0; i < expected; ++i)
            if (!TryFloat(parts[i], out values[i])) return false;
        return true;
    }

    private static bool TryParseKind(string token, out MaterialShadingKind kind)
    {
        switch (token)
        {
            case "unlit_textured": kind = MaterialShadingKind.UnlitTextured; return true;
            case "lit_textured": kind = MaterialShadingKind.LitTextured; return true;
            case "pbr_direct_lit": kind = MaterialShadingKind.PbrDirectLit; return true;
            case "pbr_clearcoat": kind = MaterialShadingKind.PbrClearcoat; return true;
            case "pbr_sheen": kind = MaterialShadingKind.PbrSheen; return true;
            case "pbr_anisotropic": kind = MaterialShadingKind.PbrAnisotropic; return true;
            case "pbr_terrain_splat": kind = MaterialShadingKind.PbrTerrainSplat; return true;
            default: kind = default; return false;
        }
    }

    private static string FormatKind(MaterialShadingKind kind) => kind switch
    {
        MaterialShadingKind.UnlitTextured => "unlit_textured",
        MaterialShadingKind.LitTextured => "lit_textured",
        MaterialShadingKind.PbrDirectLit => "pbr_direct_lit",
        MaterialShadingKind.PbrClearcoat => "pbr_clearcoat",
        MaterialShadingKind.PbrSheen => "pbr_sheen",
        MaterialShadingKind.PbrAnisotropic => "pbr_anisotropic",
        _ => "pbr_terrain_splat",
    };

    private static bool TryParseFilter(string token, out MaterialFilterMode filter)
    {
        if (token == "nearest") { filter = MaterialFilterMode.Nearest; return true; }
        if (token == "linear") { filter = MaterialFilterMode.Linear; return true; }
        filter = default; return false;
    }

    private static bool TryParseAddress(string token, out MaterialAddressState addr)
    {
        if (token == "repeat") { addr = MaterialAddressState.Repeat; return true; }
        if (token == "clamp_to_edge") { addr = MaterialAddressState.ClampToEdge; return true; }
        addr = default; return false;
    }

    private static bool TryParseAlphaMode(string token, out MaterialAlphaState mode)
    {
        switch (token)
        {
            case "opaque": mode = MaterialAlphaState.Opaque; return true;
            case "mask": mode = MaterialAlphaState.Mask; return true;
            case "blend": mode = MaterialAlphaState.Blend; return true;
            case "additive": mode = MaterialAlphaState.Additive; return true;
            default: mode = default; return false;
        }
    }

    private static string FormatAlphaMode(MaterialAlphaState mode) => mode switch
    {
        MaterialAlphaState.Mask => "mask",
        MaterialAlphaState.Blend => "blend",
        MaterialAlphaState.Additive => "additive",
        _ => "opaque",
    };

    // .NET 10 invariant float formatting emits shortest round-trip decimal (Ryu), matching C++ std::to_chars.
    private static string Fmt(float v) => (v == 0f ? 0f : v).ToString(CultureInfo.InvariantCulture);
}
