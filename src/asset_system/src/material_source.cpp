#include <atlantis/asset_system/material_source.h>

#include <charconv>
#include <cstddef>
#include <iterator>
#include <optional>
#include <vector>

namespace atlantis::asset_system {

namespace {

// Plan 0047 P9: version 10 makes texture:, normal_map: and
// emissive_texture: AssetGuid references.
constexpr std::string_view kVersionLine = "atlantis_material_source_version: 10";
constexpr std::string_view kMappedVersionLine = "atlantis_material_source_version: 11";
constexpr std::string_view kMirrorVersionLine = "atlantis_material_source_version: 14";
constexpr std::string_view kMappedMirrorVersionLine = "atlantis_material_source_version: 15";
constexpr std::string_view kTerrainSplatVersionLine = "atlantis_material_source_version: 16";
constexpr std::string_view kTerrainSplatArrayVersionLine = "atlantis_material_source_version: 17";
constexpr std::string_view kMirrorLine = "backface_normal: mirror";
constexpr std::string_view kCombinedVersionLine = "atlantis_material_source_version: 13";
constexpr std::string_view kOcclusionVersionLine = "atlantis_material_source_version: 12";
constexpr std::string_view kOcclusionMapPrefix = "occlusion_map_asset: ";
constexpr std::string_view kMetallicRoughnessMapPrefix = "metallic_roughness_map_asset: ";
constexpr std::string_view kKindPrefix = "kind: ";
constexpr std::string_view kTexturePrefix = "texture: ";
constexpr std::string_view kFilterPrefix = "filter: ";
constexpr std::string_view kAddressModePrefix = "address_mode: ";
constexpr std::string_view kBaseColorFactorPrefix = "base_color_factor: ";
constexpr std::string_view kMetallicFactorPrefix = "metallic_factor: ";
constexpr std::string_view kRoughnessFactorPrefix = "roughness_factor: ";
constexpr std::string_view kNormalMapPrefix = "normal_map: ";
// Plan 0035 Milestone 2/ADR-0081: two new, PbrClearcoat-only field
// lines, positioned immediately after roughness_factor and before the
// optional normal_map line -- mirrors kBaseColorFactorPrefix/
// kMetallicFactorPrefix/kRoughnessFactorPrefix's own naming convention.
constexpr std::string_view kClearcoatFactorPrefix = "clearcoat_factor: ";
constexpr std::string_view kClearcoatRoughnessPrefix = "clearcoat_roughness: ";
// Plan 0035 Milestone 3/ADR-0081: two new, PbrSheen-only field lines,
// same shape/position as kClearcoatFactorPrefix/kClearcoatRoughnessPrefix
// above (mutually exclusive with them, ADR-0081's own "no material may
// combine two or more of {clearcoat, sheen, anisotropy}" rule) --
// sheen_color is a 3-float RGB line (base_color_factor's own convention,
// minus the alpha component), sheen_roughness a single scalar.
constexpr std::string_view kSheenColorPrefix = "sheen_color: ";
constexpr std::string_view kSheenRoughnessPrefix = "sheen_roughness: ";
// Plan 0035 Milestone 4/ADR-0081: two new, PbrAnisotropic-only field
// lines, same shape/position as kClearcoatFactorPrefix/
// kClearcoatRoughnessPrefix and kSheenColorPrefix/kSheenRoughnessPrefix
// above (mutually exclusive with both, ADR-0081's own "no material may
// combine two or more of {clearcoat, sheen, anisotropy}" rule).
constexpr std::string_view kAnisotropyFactorPrefix = "anisotropy_factor: ";
constexpr std::string_view kAnisotropyRotationPrefix = "anisotropy_rotation: ";
// Plan 0041 Milestone 1 (Spec 0041 R4, ruling O1): the v7 grammar's one
// optional, prefix-identified line -- after the kind-specific pair (if
// any), before the optional normal_map line.
constexpr std::string_view kEmissiveFactorPrefix = "emissive_factor: ";
// Plan 0042 Milestone 1 (Spec 0042 R3): two more optional lines, after
// emissive_factor.
constexpr std::string_view kAlphaModePrefix = "alpha_mode: ";
constexpr std::string_view kAlphaCutoffPrefix = "alpha_cutoff: ";
// Plan 0046 Milestone 1 (ADR-0096): the v9 grammar's one new optional
// line, after alpha_cutoff -- a logical path, like normal_map.
constexpr std::string_view kEmissiveTexturePrefix = "emissive_texture: ";
// Spec 0313 / ADR 0347: PbrTerrainSplat v16 fields.
constexpr std::string_view kMacroTintMapPrefix = "macro_tint_map: ";
constexpr std::string_view kLayerAlbedoHeightAtlasPrefix = "layer_albedo_height_atlas: ";
constexpr std::string_view kLayerNormalAtlasPrefix = "layer_normal_atlas: ";
constexpr std::string_view kLayerArmAtlasPrefix = "layer_arm_atlas: ";
constexpr std::string_view kLayerTilingPrefix = "layer_tiling: ";
constexpr std::string_view kHeightContrastPrefix = "height_contrast: ";
constexpr std::string_view kMacroStrengthPrefix = "macro_strength: ";
constexpr std::string_view kNormalStrengthPrefix = "normal_strength: ";
constexpr std::string_view kTilingSpacePrefix = "tiling_space: ";
// Spec 0336 / ADR 0370: PbrTerrainSplatArray v17 fields.
constexpr std::string_view kSplatWeightMap1Prefix = "splat_weight_map_1: ";
constexpr std::string_view kLayerAlbedoHeightArrayPrefix = "layer_albedo_height_array: ";
constexpr std::string_view kLayerNormalArrayPrefix = "layer_normal_array: ";
constexpr std::string_view kLayerArmArrayPrefix = "layer_arm_array: ";
constexpr std::string_view kLayerCountPrefix = "layer_count: ";
constexpr std::string_view kAntiTileStrengthPrefix = "anti_tile_strength: ";
constexpr std::string_view kSlopeTriplanarStrengthPrefix = "slope_triplanar_strength: ";
constexpr std::string_view kSlopeTriplanarThresholdPrefix = "slope_triplanar_threshold: ";
constexpr std::string_view kSlopeLayerIndexPrefix = "slope_layer_index: ";

constexpr std::string_view kKindUnlitTextured = "unlit_textured";
constexpr std::string_view kKindLitTextured = "lit_textured";
constexpr std::string_view kKindPbrDirectLit = "pbr_direct_lit";
// Plan 0035 Milestone 2/ADR-0081: MaterialKind's fourth enumerator.
constexpr std::string_view kKindPbrClearcoat = "pbr_clearcoat";
// Plan 0035 Milestone 3/ADR-0081: MaterialKind's fifth enumerator.
constexpr std::string_view kKindPbrSheen = "pbr_sheen";
// Plan 0035 Milestone 4/ADR-0081: MaterialKind's sixth enumerator.
constexpr std::string_view kKindPbrAnisotropic = "pbr_anisotropic";
// Spec 0313 / ADR 0347: MaterialKind's seventh enumerator.
constexpr std::string_view kKindPbrTerrainSplat = "pbr_terrain_splat";
// Spec 0336 / ADR 0370: MaterialKind's eighth enumerator.
constexpr std::string_view kKindPbrTerrainSplatArray = "pbr_terrain_splat_array";
constexpr std::string_view kTilingSpaceWorldXz = "world_xz";
constexpr std::string_view kTilingSpaceMeshUv = "mesh_uv";
constexpr std::string_view kFilterNearest = "nearest";
constexpr std::string_view kFilterLinear = "linear";
constexpr std::string_view kAddressModeRepeat = "repeat";
constexpr std::string_view kAddressModeClampToEdge = "clamp_to_edge";
constexpr std::string_view kAlphaModeOpaque = "opaque";
constexpr std::string_view kAlphaModeMask = "mask";
constexpr std::string_view kAlphaModeBlend = "blend";
constexpr std::string_view kAlphaModeAdditive = "additive";

// Duplicated from scene_source.cpp's/mesh_source.cpp's own identical
// helpers rather than shared, matching those files' own established
// "duplicated, not shared" precedent for exactly this class of helper.
[[nodiscard]] std::vector<std::string_view> splitLines(std::string_view text) {
  if (text.empty()) return {};

  std::string_view body = text;
  if (body.back() == '\n') body.remove_suffix(1);

  std::vector<std::string_view> lines;
  std::size_t start = 0;
  for (std::size_t i = 0; i <= body.size(); ++i) {
    if (i == body.size() || body[i] == '\n') {
      std::string_view line = body.substr(start, i - start);
      if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
      lines.push_back(line);
      start = i + 1;
    }
  }
  return lines;
}

[[nodiscard]] bool matchField(std::string_view line, std::string_view prefix, std::string_view& valueOut) {
  if (line.substr(0, prefix.size()) != prefix) return false;
  valueOut = line.substr(prefix.size());
  return true;
}

// Duplicated from mesh_source.cpp's own identical helpers (Plan 0023
// Milestone 1), matching this file's own established "duplicated, not
// shared" precedent for this class of helper.
[[nodiscard]] std::vector<std::string_view> splitOnSpace(std::string_view s) {
  std::vector<std::string_view> tokens;
  std::size_t start = 0;
  for (std::size_t i = 0; i <= s.size(); ++i) {
    if (i == s.size() || s[i] == ' ') {
      tokens.push_back(s.substr(start, i - start));
      start = i + 1;
    }
  }
  return tokens;
}

[[nodiscard]] bool parseFloatToken(std::string_view token, float& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out, std::chars_format::general);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool parseUnsignedToken(std::string_view token, std::uint32_t& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

// Real, disclosed fix (found during Plan 0023's own final review):
// std::to_string(float) formats with a fixed 6 digits after the
// decimal point, which does NOT round-trip every float32 value back
// through parseFloatToken()'s own std::from_chars() exactly (e.g.
// 0.123456789f -> "0.123457" -> a DIFFERENT float32 bit pattern) --
// load_material.cpp's own exact-equality artifact-vs-metadata
// cross-validation shares this same risk, matching
// material_metadata.cpp's own identical fix. std::to_chars() with no
// explicit precision produces the shortest decimal string that
// round-trips back to the exact original bit pattern (the C++17
// <charconv> guarantee) -- symmetric with parseFloatToken()'s own
// std::from_chars() use above.
[[nodiscard]] std::string formatFloat(float value) {
  char buffer[32];
  const auto result = std::to_chars(buffer, buffer + sizeof(buffer), value);
  return std::string(buffer, result.ptr);
}

// Plan 0042 Milestone 1 (Plan 0042 P1): the values the optional lines
// carry, at their defaults until a line sets them.
struct OptionalLineValues {
  float emissiveFactor[3] = {0.0f, 0.0f, 0.0f};
  MaterialAlphaMode alphaMode = MaterialAlphaMode::Opaque;
  float alphaCutoff = 0.5f;
  std::optional<AssetGuid> emissiveTexture;
};

using OptionalLineParser = std::optional<MaterialSourceParseError> (*)(std::string_view, OptionalLineValues&);

[[nodiscard]] std::optional<MaterialSourceParseError> parseEmissiveFactorLine(std::string_view value,
                                                                            OptionalLineValues& out) {
  const std::vector<std::string_view> tokens = splitOnSpace(value);
  if (tokens.size() != 3) return MaterialSourceParseError::MalformedNumber;
  for (std::size_t i = 0; i < 3; ++i) {
    if (!parseFloatToken(tokens[i], out.emissiveFactor[i])) return MaterialSourceParseError::MalformedNumber;
  }
  return std::nullopt;
}

[[nodiscard]] std::optional<MaterialSourceParseError> parseAlphaModeLine(std::string_view value,
                                                                       OptionalLineValues& out) {
  if (value == kAlphaModeOpaque) {
    out.alphaMode = MaterialAlphaMode::Opaque;
  } else if (value == kAlphaModeMask) {
    out.alphaMode = MaterialAlphaMode::Mask;
  } else if (value == kAlphaModeBlend) {
    out.alphaMode = MaterialAlphaMode::Blend;
  } else if (value == kAlphaModeAdditive) {
    out.alphaMode = MaterialAlphaMode::Additive;
  } else {
    return MaterialSourceParseError::UnknownAlphaMode;
  }
  return std::nullopt;
}

[[nodiscard]] std::optional<MaterialSourceParseError> parseAlphaCutoffLine(std::string_view value,
                                                                         OptionalLineValues& out) {
  if (!parseFloatToken(value, out.alphaCutoff)) return MaterialSourceParseError::MalformedNumber;
  return std::nullopt;
}

[[nodiscard]] std::optional<MaterialSourceParseError> parseEmissiveTextureLine(std::string_view value,
                                                                             OptionalLineValues& out) {
  if (value.empty()) return MaterialSourceParseError::MissingField;
  const auto guid = parseAssetGuid(value);
  if (guid.isErr()) return MaterialSourceParseError::MalformedGuid;
  out.emissiveTexture = guid.value();
  return std::nullopt;
}

struct OptionalLine {
  std::string_view prefix;
  MaterialSourceParseError notSupportedForKind;
  OptionalLineParser parse;
};

// In the order the lines must appear. Every entry is illegal on
// UnlitTextured/LitTextured, reported with its own error.
constexpr OptionalLine kOptionalLines[] = {
    {kEmissiveFactorPrefix, MaterialSourceParseError::EmissiveNotSupportedForKind, &parseEmissiveFactorLine},
    {kAlphaModePrefix, MaterialSourceParseError::AlphaModeNotSupportedForKind, &parseAlphaModeLine},
    {kAlphaCutoffPrefix, MaterialSourceParseError::AlphaModeNotSupportedForKind, &parseAlphaCutoffLine},
    {kEmissiveTexturePrefix, MaterialSourceParseError::EmissiveNotSupportedForKind, &parseEmissiveTextureLine},
};
constexpr std::size_t kOptionalLineCount = std::size(kOptionalLines);

// The kOptionalLines index whose prefix `line` starts with, or
// kOptionalLineCount for none.
[[nodiscard]] std::size_t findOptionalLine(std::string_view line) {
  for (std::size_t i = 0; i < kOptionalLineCount; ++i) {
    if (line.substr(0, kOptionalLines[i].prefix.size()) == kOptionalLines[i].prefix) return i;
  }
  return kOptionalLineCount;
}

}  // namespace

// Plan 0041 Milestone 1 (Plan 0041 P1): the kind vocabulary, used only by
// the optional-line pre-pass below to learn where the optional line belongs.
// The main parse keeps its own, unchanged kind dispatch.
[[nodiscard]] bool kindFromValue(std::string_view value, MaterialKind& out) {
  if (value == kKindUnlitTextured) {
    out = MaterialKind::UnlitTextured;
  } else if (value == kKindLitTextured) {
    out = MaterialKind::LitTextured;
  } else if (value == kKindPbrDirectLit) {
    out = MaterialKind::PbrDirectLit;
  } else if (value == kKindPbrClearcoat) {
    out = MaterialKind::PbrClearcoat;
  } else if (value == kKindPbrSheen) {
    out = MaterialKind::PbrSheen;
  } else if (value == kKindPbrAnisotropic) {
    out = MaterialKind::PbrAnisotropic;
  } else if (value == kKindPbrTerrainSplat) {
    out = MaterialKind::PbrTerrainSplat;
  } else if (value == kKindPbrTerrainSplatArray) {
    out = MaterialKind::PbrTerrainSplatArray;
  } else {
    return false;
  }
  return true;
}

atlantis::Result<ParsedMaterialSource, MaterialSourceParseError> parseMaterialSource(std::string_view text) {
  using ResultT = atlantis::Result<ParsedMaterialSource, MaterialSourceParseError>;

  std::vector<std::string_view> lines = splitLines(text);
  // Spec 0336 / ADR 0370: dedicated v17 grammar branch for kind: pbr_terrain_splat_array.
  if (!lines.empty() && lines.front() == kTerrainSplatArrayVersionLine) {
    if (lines.size() < 9) return ResultT::Err(MaterialSourceParseError::MissingTerrainSplatFields);
    ParsedMaterialSource parsed;
    std::string_view value;
    if (!matchField(lines[1], kKindPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    MaterialKind parsedKind{};
    if (!kindFromValue(value, parsedKind)) return ResultT::Err(MaterialSourceParseError::UnknownKind);
    if (parsedKind != MaterialKind::PbrTerrainSplatArray) {
      return ResultT::Err(MaterialSourceParseError::TerrainSplatFieldsNotSupportedForKind);
    }
    parsed.kind = MaterialKind::PbrTerrainSplatArray;

    const auto parseRequiredGuid = [](std::string_view line, std::string_view prefix,
                                      AssetGuid& outGuid) -> std::optional<MaterialSourceParseError> {
      std::string_view v;
      if (!matchField(line, prefix, v)) return MaterialSourceParseError::FieldOrderMismatch;
      if (v.empty()) return MaterialSourceParseError::MissingField;
      const auto g = parseAssetGuid(v);
      if (g.isErr() || g.value() == AssetGuid{}) return MaterialSourceParseError::MalformedGuid;
      outGuid = g.value();
      return std::nullopt;
    };

    if (const auto err = parseRequiredGuid(lines[2], kTexturePrefix, parsed.textureAsset)) return ResultT::Err(*err);

    if (!matchField(lines[3], kFilterPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    if (value == kFilterNearest) {
      parsed.filter = MaterialSamplerFilter::Nearest;
    } else if (value == kFilterLinear) {
      parsed.filter = MaterialSamplerFilter::Linear;
    } else {
      return ResultT::Err(MaterialSourceParseError::UnknownFilter);
    }

    if (!matchField(lines[4], kAddressModePrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    if (value == kAddressModeRepeat) {
      parsed.addressMode = MaterialSamplerAddressMode::Repeat;
    } else if (value == kAddressModeClampToEdge) {
      parsed.addressMode = MaterialSamplerAddressMode::ClampToEdge;
    } else {
      return ResultT::Err(MaterialSourceParseError::UnknownAddressMode);
    }

    std::size_t idx = 5;
    if (idx < lines.size() && matchField(lines[idx], kBaseColorFactorPrefix, value)) {
      if (idx + 2 >= lines.size()) return ResultT::Err(MaterialSourceParseError::MissingField);
      const std::vector<std::string_view> baseColorTokens = splitOnSpace(value);
      if (baseColorTokens.size() != 4) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      for (std::size_t i = 0; i < 4; ++i) {
        if (!parseFloatToken(baseColorTokens[i], parsed.baseColorFactor[i])) {
          return ResultT::Err(MaterialSourceParseError::MalformedNumber);
        }
      }
      if (!matchField(lines[idx + 1], kMetallicFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.metallicFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      if (!matchField(lines[idx + 2], kRoughnessFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.roughnessFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      idx += 3;
    }

    if (idx < lines.size() && matchField(lines[idx], kSplatWeightMap1Prefix, value)) {
      if (value.empty()) return ResultT::Err(MaterialSourceParseError::MissingField);
      const auto g = parseAssetGuid(value);
      if (g.isErr() || g.value() == AssetGuid{}) return ResultT::Err(MaterialSourceParseError::MalformedGuid);
      parsed.splatWeightMap1Asset = g.value();
      ++idx;
    }

    if (idx + 4 > lines.size()) return ResultT::Err(MaterialSourceParseError::MissingTerrainSplatFields);
    AssetGuid macroGuid{};
    AssetGuid albedoHeightGuid{};
    AssetGuid normalGuid{};
    AssetGuid armGuid{};
    if (const auto err = parseRequiredGuid(lines[idx++], kMacroTintMapPrefix, macroGuid)) return ResultT::Err(*err);
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerAlbedoHeightArrayPrefix, albedoHeightGuid)) {
      return ResultT::Err(*err);
    }
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerNormalArrayPrefix, normalGuid)) {
      return ResultT::Err(*err);
    }
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerArmArrayPrefix, armGuid)) return ResultT::Err(*err);
    parsed.macroTintMapAsset = macroGuid;
    parsed.layerAlbedoHeightArrayAsset = albedoHeightGuid;
    parsed.layerNormalArrayAsset = normalGuid;
    parsed.layerArmArrayAsset = armGuid;

    if (idx < lines.size() && matchField(lines[idx], kLayerCountPrefix, value)) {
      if (!parseUnsignedToken(value, parsed.layerCount)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kLayerTilingPrefix, value)) {
      const std::vector<std::string_view> tokens = splitOnSpace(value);
      if (tokens.size() != 4 && tokens.size() != 8) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      for (std::size_t i = 0; i < 4; ++i) {
        if (!parseFloatToken(tokens[i], parsed.layerTiling[i])) {
          return ResultT::Err(MaterialSourceParseError::MalformedNumber);
        }
      }
      if (tokens.size() == 8) {
        for (std::size_t i = 0; i < 4; ++i) {
          if (!parseFloatToken(tokens[4 + i], parsed.layerTilingHigh[i])) {
            return ResultT::Err(MaterialSourceParseError::MalformedNumber);
          }
        }
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kHeightContrastPrefix, value)) {
      if (!parseFloatToken(value, parsed.heightContrast)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kMacroStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.macroStrength)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kNormalStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.normalStrength)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kAntiTileStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.antiTileStrength)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kSlopeTriplanarStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.slopeTriplanarStrength)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kSlopeTriplanarThresholdPrefix, value)) {
      if (!parseFloatToken(value, parsed.slopeTriplanarThreshold)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kSlopeLayerIndexPrefix, value)) {
      if (!parseUnsignedToken(value, parsed.slopeLayerIndex)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kTilingSpacePrefix, value)) {
      if (value == kTilingSpaceWorldXz) {
        parsed.tilingSpace = MaterialTerrainTilingSpace::WorldXz;
      } else if (value == kTilingSpaceMeshUv) {
        parsed.tilingSpace = MaterialTerrainTilingSpace::MeshUv;
      } else {
        return ResultT::Err(MaterialSourceParseError::UnknownTilingSpace);
      }
      ++idx;
    }
    if (idx < lines.size()) {
      const std::string_view extra = lines[idx];
      if (matchField(extra, kAlphaModePrefix, value) || matchField(extra, kAlphaCutoffPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::AlphaModeNotSupportedForKind);
      }
      if (matchField(extra, kNormalMapPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::NormalMapNotSupportedForKind);
      }
      if (matchField(extra, kEmissiveFactorPrefix, value) || matchField(extra, kEmissiveTexturePrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::EmissiveNotSupportedForKind);
      }
      return ResultT::Err(MaterialSourceParseError::TrailingContent);
    }
    return ResultT::Ok(std::move(parsed));
  }

  // Spec 0313 / ADR 0347: dedicated v16 grammar branch for kind: pbr_terrain_splat.
  if (!lines.empty() && lines.front() == kTerrainSplatVersionLine) {
    if (lines.size() < 9) return ResultT::Err(MaterialSourceParseError::MissingTerrainSplatFields);
    ParsedMaterialSource parsed;
    std::string_view value;
    if (!matchField(lines[1], kKindPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    MaterialKind parsedKind{};
    if (!kindFromValue(value, parsedKind)) return ResultT::Err(MaterialSourceParseError::UnknownKind);
    if (parsedKind != MaterialKind::PbrTerrainSplat) {
      return ResultT::Err(MaterialSourceParseError::TerrainSplatFieldsNotSupportedForKind);
    }
    parsed.kind = MaterialKind::PbrTerrainSplat;

    const auto parseRequiredGuid = [](std::string_view line, std::string_view prefix,
                                      AssetGuid& outGuid) -> std::optional<MaterialSourceParseError> {
      std::string_view v;
      if (!matchField(line, prefix, v)) return MaterialSourceParseError::FieldOrderMismatch;
      if (v.empty()) return MaterialSourceParseError::MissingField;
      const auto g = parseAssetGuid(v);
      if (g.isErr() || g.value() == AssetGuid{}) return MaterialSourceParseError::MalformedGuid;
      outGuid = g.value();
      return std::nullopt;
    };

    if (const auto err = parseRequiredGuid(lines[2], kTexturePrefix, parsed.textureAsset)) return ResultT::Err(*err);

    if (!matchField(lines[3], kFilterPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    if (value == kFilterNearest) {
      parsed.filter = MaterialSamplerFilter::Nearest;
    } else if (value == kFilterLinear) {
      parsed.filter = MaterialSamplerFilter::Linear;
    } else {
      return ResultT::Err(MaterialSourceParseError::UnknownFilter);
    }

    if (!matchField(lines[4], kAddressModePrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    if (value == kAddressModeRepeat) {
      parsed.addressMode = MaterialSamplerAddressMode::Repeat;
    } else if (value == kAddressModeClampToEdge) {
      parsed.addressMode = MaterialSamplerAddressMode::ClampToEdge;
    } else {
      return ResultT::Err(MaterialSourceParseError::UnknownAddressMode);
    }

    std::size_t idx = 5;
    if (idx < lines.size() && matchField(lines[idx], kBaseColorFactorPrefix, value)) {
      if (idx + 2 >= lines.size()) return ResultT::Err(MaterialSourceParseError::MissingField);
      const std::vector<std::string_view> baseColorTokens = splitOnSpace(value);
      if (baseColorTokens.size() != 4) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      for (std::size_t i = 0; i < 4; ++i) {
        if (!parseFloatToken(baseColorTokens[i], parsed.baseColorFactor[i])) {
          return ResultT::Err(MaterialSourceParseError::MalformedNumber);
        }
      }
      if (!matchField(lines[idx + 1], kMetallicFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.metallicFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      if (!matchField(lines[idx + 2], kRoughnessFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.roughnessFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
      idx += 3;
    }

    if (idx + 4 > lines.size()) return ResultT::Err(MaterialSourceParseError::MissingTerrainSplatFields);
    AssetGuid macroGuid{};
    AssetGuid albedoHeightGuid{};
    AssetGuid normalGuid{};
    AssetGuid armGuid{};
    if (const auto err = parseRequiredGuid(lines[idx++], kMacroTintMapPrefix, macroGuid)) return ResultT::Err(*err);
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerAlbedoHeightAtlasPrefix, albedoHeightGuid)) {
      return ResultT::Err(*err);
    }
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerNormalAtlasPrefix, normalGuid)) {
      return ResultT::Err(*err);
    }
    if (const auto err = parseRequiredGuid(lines[idx++], kLayerArmAtlasPrefix, armGuid)) return ResultT::Err(*err);
    parsed.macroTintMapAsset = macroGuid;
    parsed.layerAlbedoHeightAtlasAsset = albedoHeightGuid;
    parsed.layerNormalAtlasAsset = normalGuid;
    parsed.layerArmAtlasAsset = armGuid;

    if (idx < lines.size() && matchField(lines[idx], kLayerTilingPrefix, value)) {
      const std::vector<std::string_view> tokens = splitOnSpace(value);
      if (tokens.size() != 4) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      for (std::size_t i = 0; i < 4; ++i) {
        if (!parseFloatToken(tokens[i], parsed.layerTiling[i])) {
          return ResultT::Err(MaterialSourceParseError::MalformedNumber);
        }
      }
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kHeightContrastPrefix, value)) {
      if (!parseFloatToken(value, parsed.heightContrast)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kMacroStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.macroStrength)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kNormalStrengthPrefix, value)) {
      if (!parseFloatToken(value, parsed.normalStrength)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      ++idx;
    }
    if (idx < lines.size() && matchField(lines[idx], kTilingSpacePrefix, value)) {
      if (value == kTilingSpaceWorldXz) {
        parsed.tilingSpace = MaterialTerrainTilingSpace::WorldXz;
      } else if (value == kTilingSpaceMeshUv) {
        parsed.tilingSpace = MaterialTerrainTilingSpace::MeshUv;
      } else {
        return ResultT::Err(MaterialSourceParseError::UnknownTilingSpace);
      }
      ++idx;
    }
    if (idx < lines.size()) {
      const std::string_view extra = lines[idx];
      if (matchField(extra, kAlphaModePrefix, value) || matchField(extra, kAlphaCutoffPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::AlphaModeNotSupportedForKind);
      }
      if (matchField(extra, kNormalMapPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::NormalMapNotSupportedForKind);
      }
      if (matchField(extra, kEmissiveFactorPrefix, value) || matchField(extra, kEmissiveTexturePrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::EmissiveNotSupportedForKind);
      }
      return ResultT::Err(MaterialSourceParseError::TrailingContent);
    }
    return ResultT::Ok(std::move(parsed));
  }

  const bool mirror = !lines.empty() && lines.front() == kMirrorVersionLine;
  const bool mappedMirror = !lines.empty() && lines.front() == kMappedMirrorVersionLine;
  if (mirror) {
    if (lines.back() != kMirrorLine) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    lines.pop_back();
    lines.front() = kVersionLine;
  }
  std::optional<AssetGuid> packedMap;
  std::optional<AssetGuid> occlusionMap;
  if (mappedMirror) {
    if (lines.size() < 3 || lines.back() != kMirrorLine)
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    lines.pop_back();
    std::string_view guidText;
    if (matchField(lines.back(), kOcclusionMapPrefix, guidText)) {
      const auto guid = parseAssetGuid(guidText);
      if (guid.isErr() || guid.value() == AssetGuid{})
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      occlusionMap = guid.value();
      lines.pop_back();
    }
    if (!lines.empty() && matchField(lines.back(), kMetallicRoughnessMapPrefix, guidText)) {
      const auto guid = parseAssetGuid(guidText);
      if (guid.isErr() || guid.value() == AssetGuid{})
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      packedMap = guid.value();
      lines.pop_back();
    }
    if (!packedMap && !occlusionMap) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    lines.front() = kVersionLine;
  }
  const bool combined = !mappedMirror && !lines.empty() && lines.front() == kCombinedVersionLine;
  if (combined || (!mappedMirror && !lines.empty() &&
                   (lines.front() == kMappedVersionLine || lines.front() == kOcclusionVersionLine))) {
    const bool occluded = combined || lines.front() == kOcclusionVersionLine;
    std::string_view guidText;
    if (!matchField(lines.back(), occluded ? kOcclusionMapPrefix : kMetallicRoughnessMapPrefix, guidText))
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    const auto guid = parseAssetGuid(guidText);
    if (guid.isErr() || guid.value() == AssetGuid{})
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    if (occluded) occlusionMap = guid.value();
    else packedMap = guid.value();
    lines.pop_back();
    if (combined && matchField(lines.back(), kMetallicRoughnessMapPrefix, guidText)) {
      const auto packed = parseAssetGuid(guidText);
      if (packed.isErr() || packed.value() == AssetGuid{})
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      packedMap = packed.value();
      lines.pop_back();
    }
    lines.front() = kVersionLine;
  }

  // Plan 0042 Milestone 1 (Plan 0042 P1), generalizing Plan 0041 P1: the
  // optional lines are recognised by their prefixes, parsed, and REMOVED
  // here, before the line-count shape machine below runs -- so that
  // machine, and every error it returns, is byte-for-byte the v6 one for
  // every input that carries none of them. They are taken only when the
  // version line and kind are already valid (otherwise the main parse
  // reports those errors exactly as before), and only as one run starting
  // at the legal slot: index 8 (directly after the three factor lines),
  // or 10 for the kinds whose REQUIRED pair occupies 8-9 -- i.e. after the
  // kind-specific pair and before normal_map. Within the run the lines
  // follow kOptionalLines' order, each at most once (a cursor that only
  // moves forward through the table); a recognised prefix anywhere else
  // is FieldOrderMismatch.
  constexpr std::size_t kMaxLineCountWithOptionalLines = 11 + kOptionalLineCount;
  if (lines.size() > kMaxLineCountWithOptionalLines) return ResultT::Err(MaterialSourceParseError::TrailingContent);
  OptionalLineValues optionalValues;
  std::string_view kindValue;
  MaterialKind prepassKind{};
  if (lines.size() > 8 && lines[0] == kVersionLine && matchField(lines[1], kKindPrefix, kindValue) &&
      kindFromValue(kindValue, prepassKind)) {
    if (prepassKind == MaterialKind::UnlitTextured || prepassKind == MaterialKind::LitTextured) {
      for (std::size_t i = 8; i < lines.size(); ++i) {
        const std::size_t entry = findOptionalLine(lines[i]);
        if (entry != kOptionalLineCount) return ResultT::Err(kOptionalLines[entry].notSupportedForKind);
      }
    } else {
      const bool hasKindPair = prepassKind == MaterialKind::PbrClearcoat || prepassKind == MaterialKind::PbrSheen ||
                               prepassKind == MaterialKind::PbrAnisotropic;
      const std::size_t slot = hasKindPair ? 10 : 8;
      std::size_t nextEntry = 0;
      while (slot < lines.size()) {
        const std::size_t entry = findOptionalLine(lines[slot]);
        if (entry == kOptionalLineCount) break;
        if (entry < nextEntry) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
        const std::string_view optionalValue = lines[slot].substr(kOptionalLines[entry].prefix.size());
        const std::optional<MaterialSourceParseError> lineError = kOptionalLines[entry].parse(optionalValue, optionalValues);
        if (lineError.has_value()) return ResultT::Err(*lineError);
        lines.erase(lines.begin() + static_cast<std::ptrdiff_t>(slot));
        nextEntry = entry + 1;
      }
      for (std::size_t i = 8; i < lines.size(); ++i) {
        if (findOptionalLine(lines[i]) != kOptionalLineCount) {
          return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
        }
      }
    }
  }

  // Plan 0023 Milestone 1 (ADR-0066 item 2): version-2 grammar was
  // either exactly 5 lines (the three new numeric fields absent,
  // defaults apply) or exactly 8 lines (all three present, fixed
  // order). Plan 0029 Section P5/ADR-0074 Section 1: a third legal
  // shape, 9 lines (the 8-line form plus a trailing `normal_map:`
  // line), is now also accepted for kind: pbr_direct_lit. Plan 0035
  // Milestone 2/ADR-0081: two more legal shapes for kind: pbr_clearcoat
  // only -- 10 lines (the 8-line form plus REQUIRED clearcoat_factor/
  // clearcoat_roughness) or 11 lines (10-line form plus a trailing
  // `normal_map:` line) -- still no partial subset of any shape, no
  // dual-version reader.
  constexpr std::size_t kMinLineCount = 5;
  constexpr std::size_t kEightLineCount = 8;
  constexpr std::size_t kNineLineCount = 9;
  constexpr std::size_t kTenLineCount = 10;
  constexpr std::size_t kMaxLineCount = 11;
  if (lines.size() < kMinLineCount) return ResultT::Err(MaterialSourceParseError::MissingField);
  if (lines.size() > kMaxLineCount) return ResultT::Err(MaterialSourceParseError::TrailingContent);
  if (lines.size() != kMinLineCount && lines.size() != kEightLineCount && lines.size() != kNineLineCount &&
      lines.size() != kTenLineCount && lines.size() != kMaxLineCount) {
    return ResultT::Err(MaterialSourceParseError::TrailingContent);
  }

  if (lines[0] != kVersionLine) return ResultT::Err(MaterialSourceParseError::UnknownSourceVersion);

  ParsedMaterialSource parsed;
  std::string_view value;

  if (!matchField(lines[1], kKindPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  if (value == kKindUnlitTextured) {
    parsed.kind = MaterialKind::UnlitTextured;
  } else if (value == kKindLitTextured) {
    parsed.kind = MaterialKind::LitTextured;
  } else if (value == kKindPbrDirectLit) {
    parsed.kind = MaterialKind::PbrDirectLit;
  } else if (value == kKindPbrClearcoat) {
    parsed.kind = MaterialKind::PbrClearcoat;
  } else if (value == kKindPbrSheen) {
    parsed.kind = MaterialKind::PbrSheen;
  } else if (value == kKindPbrAnisotropic) {
    parsed.kind = MaterialKind::PbrAnisotropic;
  } else if (value == kKindPbrTerrainSplat || value == kKindPbrTerrainSplatArray) {
    return ResultT::Err(MaterialSourceParseError::MissingTerrainSplatFields);
  } else {
    return ResultT::Err(MaterialSourceParseError::UnknownKind);
  }

  // Plan 0035 Milestone 2/ADR-0081, widened by Milestones 3/4: kind:
  // pbr_clearcoat/pbr_sheen/pbr_anisotropic each REQUIRE the SAME 10- or
  // 11-line shape (real clearcoat_factor/clearcoat_roughness OR
  // sheen_color/sheen_roughness OR anisotropy_factor/
  // anisotropy_rotation, respectively) -- ADR-0081's own "no material
  // may combine two or more of {clearcoat, sheen, anisotropy}" rule
  // means these three optional-field groups never coexist, so they can
  // share one line-count shape; every other kind FORBIDS it (no other
  // shader reads any of these field groups) -- checked immediately
  // after kind is known, before any further line parsing, mirroring
  // this function's own existing fail-fast style.
  if (parsed.kind == MaterialKind::PbrClearcoat) {
    if (lines.size() != kTenLineCount && lines.size() != kMaxLineCount) {
      return ResultT::Err(MaterialSourceParseError::MissingClearcoatFields);
    }
  } else if (parsed.kind == MaterialKind::PbrSheen) {
    if (lines.size() != kTenLineCount && lines.size() != kMaxLineCount) {
      return ResultT::Err(MaterialSourceParseError::MissingSheenFields);
    }
  } else if (parsed.kind == MaterialKind::PbrAnisotropic) {
    if (lines.size() != kTenLineCount && lines.size() != kMaxLineCount) {
      return ResultT::Err(MaterialSourceParseError::MissingAnisotropyFields);
    }
  } else {
    if (lines.size() == kTenLineCount || lines.size() == kMaxLineCount) {
      // Peeks at line[8]'s own prefix (cheap, no float parsing) to
      // report the most specific of the three "fields not supported for
      // kind" errors -- falls back to the clearcoat one when the extra
      // content matches none of the three shapes (e.g. garbage lines),
      // still a correct rejection either way.
      std::string_view peek;
      if (matchField(lines[8], kSheenColorPrefix, peek)) {
        return ResultT::Err(MaterialSourceParseError::SheenFieldsNotSupportedForKind);
      }
      if (matchField(lines[8], kAnisotropyFactorPrefix, peek)) {
        return ResultT::Err(MaterialSourceParseError::AnisotropyFieldsNotSupportedForKind);
      }
      return ResultT::Err(MaterialSourceParseError::ClearcoatFieldsNotSupportedForKind);
    }
  }

  if (!matchField(lines[2], kTexturePrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  if (value.empty()) return ResultT::Err(MaterialSourceParseError::MissingField);
  {
    const auto guid = parseAssetGuid(value);
    if (guid.isErr()) return ResultT::Err(MaterialSourceParseError::MalformedGuid);
    parsed.textureAsset = guid.value();
  }

  if (!matchField(lines[3], kFilterPrefix, value)) return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  if (value == kFilterNearest) {
    parsed.filter = MaterialSamplerFilter::Nearest;
  } else if (value == kFilterLinear) {
    parsed.filter = MaterialSamplerFilter::Linear;
  } else {
    return ResultT::Err(MaterialSourceParseError::UnknownFilter);
  }

  if (!matchField(lines[4], kAddressModePrefix, value)) {
    return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  }
  if (value == kAddressModeRepeat) {
    parsed.addressMode = MaterialSamplerAddressMode::Repeat;
  } else if (value == kAddressModeClampToEdge) {
    parsed.addressMode = MaterialSamplerAddressMode::ClampToEdge;
  } else {
    return ResultT::Err(MaterialSourceParseError::UnknownAddressMode);
  }

  if (lines.size() >= kEightLineCount) {
    if (!matchField(lines[5], kBaseColorFactorPrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    const std::vector<std::string_view> baseColorTokens = splitOnSpace(value);
    if (baseColorTokens.size() != 4) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
    for (std::size_t i = 0; i < 4; ++i) {
      if (!parseFloatToken(baseColorTokens[i], parsed.baseColorFactor[i])) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
    }

    if (!matchField(lines[6], kMetallicFactorPrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    if (!parseFloatToken(value, parsed.metallicFactor)) return ResultT::Err(MaterialSourceParseError::MalformedNumber);

    if (!matchField(lines[7], kRoughnessFactorPrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    if (!parseFloatToken(value, parsed.roughnessFactor)) {
      return ResultT::Err(MaterialSourceParseError::MalformedNumber);
    }
  }

  // Plan 0035 Milestone 2/ADR-0081, widened by Milestone 3: clearcoat_factor/
  // clearcoat_roughness OR sheen_color/sheen_roughness -- REQUIRED
  // whenever kind == PbrClearcoat/PbrSheen respectively (already enforced
  // above via the 10/11-line-count gate; the two groups are mutually
  // exclusive by kind, never both present), immediately after
  // roughness_factor, before the optional normal_map line.
  if (lines.size() == kTenLineCount || lines.size() == kMaxLineCount) {
    if (parsed.kind == MaterialKind::PbrClearcoat) {
      if (!matchField(lines[8], kClearcoatFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.clearcoatFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }

      if (!matchField(lines[9], kClearcoatRoughnessPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.clearcoatRoughness)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
    } else if (parsed.kind == MaterialKind::PbrSheen) {
      if (!matchField(lines[8], kSheenColorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      const std::vector<std::string_view> sheenColorTokens = splitOnSpace(value);
      if (sheenColorTokens.size() != 3) return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      for (std::size_t i = 0; i < 3; ++i) {
        if (!parseFloatToken(sheenColorTokens[i], parsed.sheenColor[i])) {
          return ResultT::Err(MaterialSourceParseError::MalformedNumber);
        }
      }

      if (!matchField(lines[9], kSheenRoughnessPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.sheenRoughness)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
    } else {
      if (!matchField(lines[8], kAnisotropyFactorPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.anisotropyFactor)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }

      if (!matchField(lines[9], kAnisotropyRotationPrefix, value)) {
        return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
      }
      if (!parseFloatToken(value, parsed.anisotropyRotation)) {
        return ResultT::Err(MaterialSourceParseError::MalformedNumber);
      }
    }
  }

  // Plan 0029 Section P5/ADR-0074 Section 1 (Plan 0035 Milestone 2/
  // ADR-0081 widening, Milestone 3 widening again, Milestone 4 widening
  // again): the optional trailing normal_map line -- legal only for
  // kind: pbr_direct_lit (9-line form, line index 8), kind:
  // pbr_clearcoat, kind: pbr_sheen, or kind: pbr_anisotropic (11-line
  // form, line index 10, after the two clearcoat/sheen/anisotropy
  // fields) -- neither lit_textured.slang nor unlit_textured.slang
  // declares a normal-map binding to consume it.
  const bool hasTrailingNormalMapLine = lines.size() == kNineLineCount || lines.size() == kMaxLineCount;
  if (hasTrailingNormalMapLine) {
    if (parsed.kind != MaterialKind::PbrDirectLit && parsed.kind != MaterialKind::PbrClearcoat &&
        parsed.kind != MaterialKind::PbrSheen && parsed.kind != MaterialKind::PbrAnisotropic) {
      return ResultT::Err(MaterialSourceParseError::NormalMapNotSupportedForKind);
    }
    const std::size_t normalMapLineIndex = lines.size() == kNineLineCount ? 8 : 10;
    if (!matchField(lines[normalMapLineIndex], kNormalMapPrefix, value)) {
      return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
    }
    if (value.empty()) return ResultT::Err(MaterialSourceParseError::MissingField);
    const auto guid = parseAssetGuid(value);
    if (guid.isErr()) return ResultT::Err(MaterialSourceParseError::MalformedGuid);
    parsed.normalMapAsset = guid.value();
  }

  for (std::size_t i = 0; i < 3; ++i) parsed.emissiveFactor[i] = optionalValues.emissiveFactor[i];
  parsed.alphaMode = optionalValues.alphaMode;
  parsed.alphaCutoff = optionalValues.alphaCutoff;
  parsed.emissiveTextureAsset = optionalValues.emissiveTexture;
  if ((packedMap || occlusionMap) &&
      (parsed.kind != MaterialKind::PbrDirectLit ||
       (parsed.alphaMode != MaterialAlphaMode::Opaque && parsed.alphaMode != MaterialAlphaMode::Mask) ||
       (parsed.alphaMode == MaterialAlphaMode::Opaque && parsed.alphaCutoff != 0.5f)))
    return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  if (!mappedMirror && occlusionMap && (*occlusionMap == AssetGuid{} ||
      combined != (parsed.normalMapAsset.has_value() || packedMap.has_value()) ||
      (combined && parsed.normalMapAsset == AssetGuid{})))
    return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  if ((mirror || mappedMirror) &&
      (parsed.kind != MaterialKind::PbrDirectLit || parsed.alphaMode != MaterialAlphaMode::Mask ||
       !parsed.normalMapAsset || parsed.normalMapAsset == AssetGuid{}))
    return ResultT::Err(MaterialSourceParseError::FieldOrderMismatch);
  parsed.mirrorBackfaceNormal = mirror || mappedMirror;
  parsed.metallicRoughnessMapAsset = packedMap;
  parsed.occlusionMapAsset = occlusionMap;
  return ResultT::Ok(std::move(parsed));
}

std::string serializeMaterialSource(const ParsedMaterialSource& source) {
  std::string out;
  if (source.kind == MaterialKind::PbrTerrainSplatArray) {
    out += kTerrainSplatArrayVersionLine;
    out += '\n';
    out += kKindPrefix;
    out += kKindPbrTerrainSplatArray;
    out += '\n';
    out += kTexturePrefix;
    out += toString(source.textureAsset);
    out += '\n';
    out += kFilterPrefix;
    out += (source.filter == MaterialSamplerFilter::Nearest ? kFilterNearest : kFilterLinear);
    out += '\n';
    out += kAddressModePrefix;
    out += (source.addressMode == MaterialSamplerAddressMode::Repeat ? kAddressModeRepeat : kAddressModeClampToEdge);
    out += '\n';
    out += kBaseColorFactorPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.baseColorFactor[i]);
    }
    out += '\n';
    out += kMetallicFactorPrefix;
    out += formatFloat(source.metallicFactor);
    out += '\n';
    out += kRoughnessFactorPrefix;
    out += formatFloat(source.roughnessFactor);
    out += '\n';
    if (source.splatWeightMap1Asset.has_value()) {
      out += kSplatWeightMap1Prefix;
      out += toString(*source.splatWeightMap1Asset);
      out += '\n';
    }
    out += kMacroTintMapPrefix;
    out += toString(source.macroTintMapAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerAlbedoHeightArrayPrefix;
    out += toString(source.layerAlbedoHeightArrayAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerNormalArrayPrefix;
    out += toString(source.layerNormalArrayAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerArmArrayPrefix;
    out += toString(source.layerArmArrayAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerCountPrefix;
    out += std::to_string(source.layerCount);
    out += '\n';
    out += kLayerTilingPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.layerTiling[i]);
    }
    for (std::size_t i = 0; i < 4; ++i) {
      out += ' ';
      out += formatFloat(source.layerTilingHigh[i]);
    }
    out += '\n';
    out += kHeightContrastPrefix;
    out += formatFloat(source.heightContrast);
    out += '\n';
    out += kMacroStrengthPrefix;
    out += formatFloat(source.macroStrength);
    out += '\n';
    out += kNormalStrengthPrefix;
    out += formatFloat(source.normalStrength);
    out += '\n';
    out += kAntiTileStrengthPrefix;
    out += formatFloat(source.antiTileStrength);
    out += '\n';
    out += kSlopeTriplanarStrengthPrefix;
    out += formatFloat(source.slopeTriplanarStrength);
    out += '\n';
    out += kSlopeTriplanarThresholdPrefix;
    out += formatFloat(source.slopeTriplanarThreshold);
    out += '\n';
    out += kSlopeLayerIndexPrefix;
    out += std::to_string(source.slopeLayerIndex);
    out += '\n';
    out += kTilingSpacePrefix;
    out += (source.tilingSpace == MaterialTerrainTilingSpace::MeshUv ? kTilingSpaceMeshUv : kTilingSpaceWorldXz);
    out += '\n';
    return out;
  }
  if (source.kind == MaterialKind::PbrTerrainSplat) {
    out += kTerrainSplatVersionLine;
    out += '\n';
    out += kKindPrefix;
    out += kKindPbrTerrainSplat;
    out += '\n';
    out += kTexturePrefix;
    out += toString(source.textureAsset);
    out += '\n';
    out += kFilterPrefix;
    out += (source.filter == MaterialSamplerFilter::Nearest ? kFilterNearest : kFilterLinear);
    out += '\n';
    out += kAddressModePrefix;
    out += (source.addressMode == MaterialSamplerAddressMode::Repeat ? kAddressModeRepeat : kAddressModeClampToEdge);
    out += '\n';
    out += kBaseColorFactorPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.baseColorFactor[i]);
    }
    out += '\n';
    out += kMetallicFactorPrefix;
    out += formatFloat(source.metallicFactor);
    out += '\n';
    out += kRoughnessFactorPrefix;
    out += formatFloat(source.roughnessFactor);
    out += '\n';
    out += kMacroTintMapPrefix;
    out += toString(source.macroTintMapAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerAlbedoHeightAtlasPrefix;
    out += toString(source.layerAlbedoHeightAtlasAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerNormalAtlasPrefix;
    out += toString(source.layerNormalAtlasAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerArmAtlasPrefix;
    out += toString(source.layerArmAtlasAsset.value_or(AssetGuid{}));
    out += '\n';
    out += kLayerTilingPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.layerTiling[i]);
    }
    out += '\n';
    out += kHeightContrastPrefix;
    out += formatFloat(source.heightContrast);
    out += '\n';
    out += kMacroStrengthPrefix;
    out += formatFloat(source.macroStrength);
    out += '\n';
    out += kNormalStrengthPrefix;
    out += formatFloat(source.normalStrength);
    out += '\n';
    out += kTilingSpacePrefix;
    out += (source.tilingSpace == MaterialTerrainTilingSpace::MeshUv ? kTilingSpaceMeshUv : kTilingSpaceWorldXz);
    out += '\n';
    return out;
  }

  const bool mappedMirror =
      source.mirrorBackfaceNormal && (source.metallicRoughnessMapAsset || source.occlusionMapAsset);
  const bool combined = source.occlusionMapAsset && (source.normalMapAsset || source.metallicRoughnessMapAsset);
  out += mappedMirror ? kMappedMirrorVersionLine
      : source.mirrorBackfaceNormal ? kMirrorVersionLine
      : combined ? kCombinedVersionLine
      : source.occlusionMapAsset ? kOcclusionVersionLine
      : source.metallicRoughnessMapAsset ? kMappedVersionLine
      : kVersionLine;
  out += '\n';
  out += kKindPrefix;
  // Plan 0023 Milestone 1 (Plan 0035 Milestone 2/ADR-0081 widening,
  // Milestone 3 widening again): MaterialKind is a closed,
  // five-enumerator vocabulary now -- selected by source.kind.
  if (source.kind == MaterialKind::UnlitTextured) {
    out += kKindUnlitTextured;
  } else if (source.kind == MaterialKind::LitTextured) {
    out += kKindLitTextured;
  } else if (source.kind == MaterialKind::PbrDirectLit) {
    out += kKindPbrDirectLit;
  } else if (source.kind == MaterialKind::PbrClearcoat) {
    out += kKindPbrClearcoat;
  } else if (source.kind == MaterialKind::PbrSheen) {
    out += kKindPbrSheen;
  } else {
    out += kKindPbrAnisotropic;
  }
  out += '\n';
  out += kTexturePrefix;
  out += toString(source.textureAsset);
  out += '\n';
  out += kFilterPrefix;
  out += (source.filter == MaterialSamplerFilter::Nearest ? kFilterNearest : kFilterLinear);
  out += '\n';
  out += kAddressModePrefix;
  out += (source.addressMode == MaterialSamplerAddressMode::Repeat ? kAddressModeRepeat : kAddressModeClampToEdge);
  out += '\n';
  // Plan 0023 Milestone 1: the three new numeric fields are always
  // serialized (round-trip testing exercises the 8-line form
  // exclusively; the 5-line, defaults-only form is exercised only by
  // parseMaterialSource() directly against a literal, never produced by
  // this function).
  out += kBaseColorFactorPrefix;
  for (std::size_t i = 0; i < 4; ++i) {
    if (i != 0) out += ' ';
    out += formatFloat(source.baseColorFactor[i]);
  }
  out += '\n';
  out += kMetallicFactorPrefix;
  out += formatFloat(source.metallicFactor);
  out += '\n';
  out += kRoughnessFactorPrefix;
  out += formatFloat(source.roughnessFactor);
  out += '\n';
  // Plan 0035 Milestone 2/ADR-0081, widened by Milestones 3/4: emitted
  // only for kind: pbr_clearcoat / kind: pbr_sheen / kind:
  // pbr_anisotropic respectively (mutually exclusive) -- symmetric with
  // parseMaterialSource()'s own kind-gated acceptance, and positioned
  // before the optional normal_map line below.
  if (source.kind == MaterialKind::PbrClearcoat) {
    out += kClearcoatFactorPrefix;
    out += formatFloat(source.clearcoatFactor);
    out += '\n';
    out += kClearcoatRoughnessPrefix;
    out += formatFloat(source.clearcoatRoughness);
    out += '\n';
  } else if (source.kind == MaterialKind::PbrSheen) {
    out += kSheenColorPrefix;
    for (std::size_t i = 0; i < 3; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.sheenColor[i]);
    }
    out += '\n';
    out += kSheenRoughnessPrefix;
    out += formatFloat(source.sheenRoughness);
    out += '\n';
  } else if (source.kind == MaterialKind::PbrAnisotropic) {
    out += kAnisotropyFactorPrefix;
    out += formatFloat(source.anisotropyFactor);
    out += '\n';
    out += kAnisotropyRotationPrefix;
    out += formatFloat(source.anisotropyRotation);
    out += '\n';
  }
  // Plan 0041 Milestone 1 (Plan 0041 P1): emitted only when a component
  // is non-zero -- the normal_map line's own symmetry below -- so every
  // existing source round-trips with only its version line changed.
  if (source.emissiveFactor[0] != 0.0f || source.emissiveFactor[1] != 0.0f || source.emissiveFactor[2] != 0.0f) {
    out += kEmissiveFactorPrefix;
    for (std::size_t i = 0; i < 3; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(source.emissiveFactor[i]);
    }
    out += '\n';
  }
  // Plan 0042 Milestone 1 (Plan 0042 P1): the same only-when-non-default
  // rule, so every existing source round-trips unchanged.
  if (source.alphaMode != MaterialAlphaMode::Opaque) {
    out += kAlphaModePrefix;
    if (source.alphaMode == MaterialAlphaMode::Mask) {
      out += kAlphaModeMask;
    } else if (source.alphaMode == MaterialAlphaMode::Blend) {
      out += kAlphaModeBlend;
    } else {
      out += kAlphaModeAdditive;
    }
    out += '\n';
  }
  if (source.alphaCutoff != 0.5f) {
    out += kAlphaCutoffPrefix;
    out += formatFloat(source.alphaCutoff);
    out += '\n';
  }
  // Plan 0046 Milestone 1 (ADR-0096): the same only-when-present rule.
  if (source.emissiveTextureAsset.has_value()) {
    out += kEmissiveTexturePrefix;
    out += toString(*source.emissiveTextureAsset);
    out += '\n';
  }
  // Plan 0029 Section P5/ADR-0074 Section 1: the trailing normal_map
  // line is emitted only when a normal map is present -- symmetric with
  // parseMaterialSource()'s own optional-line acceptance.
  if (source.normalMapAsset.has_value()) {
    out += kNormalMapPrefix;
    out += toString(*source.normalMapAsset);
    out += '\n';
  }
  if (source.metallicRoughnessMapAsset) {
    out += kMetallicRoughnessMapPrefix;
    out += toString(*source.metallicRoughnessMapAsset);
    out += '\n';
  }
  if (source.occlusionMapAsset) {
    out += kOcclusionMapPrefix;
    out += toString(*source.occlusionMapAsset);
    out += '\n';
  }
  if (source.mirrorBackfaceNormal) {
    out += kMirrorLine;
    out += '\n';
  }
  return out;
}

}  // namespace atlantis::asset_system
