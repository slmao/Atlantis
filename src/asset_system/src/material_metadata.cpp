#include <atlantis/asset_system/material_metadata.h>

#include <charconv>
#include <cstddef>
#include <system_error>
#include <vector>

namespace atlantis::asset_system {

namespace {

constexpr std::string_view kVersionLine = "atlantis_material_metadata_version: 9";
constexpr std::string_view kMappedVersionLine = "atlantis_material_metadata_version: 10";
constexpr std::string_view kMirrorVersionLine = "atlantis_material_metadata_version: 13";
constexpr std::string_view kMappedMirrorVersionLine = "atlantis_material_metadata_version: 14";
constexpr std::string_view kTerrainSplatVersionLine = "atlantis_material_metadata_version: 15";
constexpr std::string_view kTerrainSplatArrayVersionLine = "atlantis_material_metadata_version: 16";
constexpr std::string_view kMirrorLine = "backface_normal: mirror";
constexpr std::string_view kCombinedVersionLine = "atlantis_material_metadata_version: 12";
constexpr std::string_view kOcclusionVersionLine = "atlantis_material_metadata_version: 11";
constexpr std::string_view kOcclusionMapPrefix = "occlusion_map_asset_id: ";
constexpr std::string_view kMetallicRoughnessMapPrefix = "metallic_roughness_map_asset_id: ";
constexpr std::string_view kAssetGuidPrefix = "asset_guid: ";
constexpr std::string_view kAssetIdPrefix = "asset_id: ";
constexpr std::string_view kSourceLogicalPathPrefix = "source_logical_path: ";
constexpr std::string_view kKindPrefix = "kind: ";
constexpr std::string_view kTextureAssetPrefix = "texture_asset: ";
constexpr std::string_view kBaseColorFactorPrefix = "base_color_factor: ";
constexpr std::string_view kMetallicFactorPrefix = "metallic_factor: ";
constexpr std::string_view kRoughnessFactorPrefix = "roughness_factor: ";
constexpr std::string_view kNormalMapTexturePrefix = "normal_map_texture: ";
// Plan 0035 Milestone 2/ADR-0081: two more, unconditionally present
// fields, same "no optional field" discipline as normal_map_texture
// above.
constexpr std::string_view kClearcoatFactorPrefix = "clearcoat_factor: ";
constexpr std::string_view kClearcoatRoughnessPrefix = "clearcoat_roughness: ";
// Plan 0035 Milestone 3/ADR-0081: two more, unconditionally present
// fields, same "no optional field" discipline as clearcoat_factor/
// clearcoat_roughness above.
constexpr std::string_view kSheenColorPrefix = "sheen_color: ";
constexpr std::string_view kSheenRoughnessPrefix = "sheen_roughness: ";
// Plan 0035 Milestone 4/ADR-0081: two more, unconditionally present
// fields, same "no optional field" discipline as sheen_color/
// sheen_roughness above.
constexpr std::string_view kAnisotropyFactorPrefix = "anisotropy_factor: ";
constexpr std::string_view kEmissiveFactorPrefix = "emissive_factor: ";
constexpr std::string_view kAnisotropyRotationPrefix = "anisotropy_rotation: ";
// Plan 0042 Milestone 1 (Spec 0042 R3): metadata 6 -> 7, two more
// mandatory lines after emissive_factor.
constexpr std::string_view kAlphaModePrefix = "alpha_mode: ";
constexpr std::string_view kAlphaCutoffPrefix = "alpha_cutoff: ";
// Plan 0046 Milestone 1 (ADR-0096): metadata 7 -> 8, one more mandatory
// line after alpha_cutoff (`0000000000000000` when absent), the
// normal_map_texture discipline.
constexpr std::string_view kEmissiveTexturePrefix = "emissive_texture: ";
// Spec 0313 / ADR 0347: metadata v15 trailing fields for pbr_terrain_splat.
constexpr std::string_view kMacroTintMapPrefix = "macro_tint_map: ";
constexpr std::string_view kLayerAlbedoHeightAtlasPrefix = "layer_albedo_height_atlas: ";
constexpr std::string_view kLayerNormalAtlasPrefix = "layer_normal_atlas: ";
constexpr std::string_view kLayerArmAtlasPrefix = "layer_arm_atlas: ";
constexpr std::string_view kLayerTilingPrefix = "layer_tiling: ";
constexpr std::string_view kHeightContrastPrefix = "height_contrast: ";
constexpr std::string_view kMacroStrengthPrefix = "macro_strength: ";
constexpr std::string_view kNormalStrengthPrefix = "normal_strength: ";
constexpr std::string_view kTilingSpacePrefix = "tiling_space: ";
// Spec 0336 / ADR 0370: metadata v16 trailing fields for pbr_terrain_splat_array.
constexpr std::string_view kSplatWeightMap1Prefix = "splat_weight_map_1: ";
constexpr std::string_view kLayerAlbedoHeightArrayPrefix = "layer_albedo_height_array: ";
constexpr std::string_view kLayerNormalArrayPrefix = "layer_normal_array: ";
constexpr std::string_view kLayerArmArrayPrefix = "layer_arm_array: ";
constexpr std::string_view kLayerCountPrefix = "layer_count: ";
constexpr std::string_view kAntiTileStrengthPrefix = "anti_tile_strength: ";
constexpr std::string_view kSlopeTriplanarStrengthPrefix = "slope_triplanar_strength: ";
constexpr std::string_view kSlopeTriplanarThresholdPrefix = "slope_triplanar_threshold: ";
constexpr std::string_view kSlopeLayerIndexPrefix = "slope_layer_index: ";
constexpr std::string_view kTilingSpaceWorldXz = "world_xz";
constexpr std::string_view kTilingSpaceMeshUv = "mesh_uv";
constexpr std::string_view kAlphaModeOpaque = "opaque";
constexpr std::string_view kAlphaModeMask = "mask";
constexpr std::string_view kAlphaModeBlend = "blend";
constexpr std::string_view kAlphaModeAdditive = "additive";
// Plan 0023 Milestone 1: widened from 5 to 8. Plan 0029 Section P6/
// ADR-0074 Section 1: widened again to 9 -- the normal-map-texture
// field is always present, unconditionally (`0000000000000000` when
// absent), matching this sidecar's own existing "no optional field"
// discipline (it is machine-generated by cookMaterial(), never
// hand-authored, unlike the authoring source grammar). Plan 0035
// Milestone 2/ADR-0081: widened again to 11 -- clearcoat_factor/
// clearcoat_roughness, same unconditional-presence discipline. Plan
// 0035 Milestone 3/ADR-0081: widened again to 13 -- sheen_color/
// sheen_roughness, same discipline. Plan 0035 Milestone 4/ADR-0081:
// widened again to 15 -- anisotropy_factor/anisotropy_rotation, same
// discipline. Plan 0041 Milestone 1 (Plan 0041 P2): widened again to 16
// -- emissive_factor, same unconditional-presence discipline. Plan 0042
// Milestone 1: 18 (alpha_mode/alpha_cutoff). Plan 0046 Milestone 1: 19
// (emissive_texture).
constexpr std::size_t kExpectedLineCount = 20;

constexpr std::string_view kKindUnlitTextured = "unlit_textured";
constexpr std::string_view kKindPbrDirectLit = "pbr_direct_lit";
// Plan 0019 Section P5/D11: MaterialKind widened to a second
// enumerator -- this sidecar's own "kind:" field must accept/emit both
// values, mirroring material_source.cpp's own identical widening
// exactly. A real, previously-undisclosed gap this Plan's own
// Milestone 5 missed: this metadata-sidecar serializer/parser is a
// SIBLING of material_source.cpp's grammar, not the same file, and
// still hardcoded a single-enumerator vocabulary (this file's own former
// comment, "MaterialKind is a closed, single-enumerator vocabulary this
// round (ADR-0059 D2/D15)", is now stale and removed below) -- found via
// a real loadMaterialAsset() failure (MetadataArtifactMismatch) while
// building this Plan's own lighting_demo_scene fixture, not by
// inspection alone.
constexpr std::string_view kKindLitTextured = "lit_textured";
// Plan 0035 Milestone 2/ADR-0081: MaterialKind's fourth enumerator --
// mirrors the kKindLitTextured widening above exactly.
constexpr std::string_view kKindPbrClearcoat = "pbr_clearcoat";
// Plan 0035 Milestone 3/ADR-0081: MaterialKind's fifth enumerator --
// mirrors kKindPbrClearcoat's own widening exactly.
constexpr std::string_view kKindPbrSheen = "pbr_sheen";
// Plan 0035 Milestone 4/ADR-0081: MaterialKind's sixth enumerator --
// mirrors kKindPbrSheen's own widening exactly.
constexpr std::string_view kKindPbrAnisotropic = "pbr_anisotropic";
// Spec 0313 / ADR 0347: MaterialKind's seventh enumerator.
constexpr std::string_view kKindPbrTerrainSplat = "pbr_terrain_splat";
// Spec 0336 / ADR 0370: MaterialKind's eighth enumerator.
constexpr std::string_view kKindPbrTerrainSplatArray = "pbr_terrain_splat_array";

// Duplicated from texture_metadata.cpp's own identical helpers rather
// than shared, matching that file's own file-local, not-exported
// precedent for exactly this class of helper.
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

// Strict: only lowercase hex digits accepted, matching toHexString()'s
// own canonical output.
[[nodiscard]] bool parseAssetIdHex(std::string_view token, AssetId& out) {
  if (token.size() != 16) return false;
  for (char c : token) {
    const bool isLowerHexDigit = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
    if (!isLowerHexDigit) return false;
  }
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out, 16);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool matchField(std::string_view line, std::string_view prefix, std::string_view& valueOut) {
  if (line.substr(0, prefix.size()) != prefix) return false;
  valueOut = line.substr(prefix.size());
  return true;
}

// Duplicated from material_source.cpp's own identical helpers (Plan
// 0023 Milestone 1), matching this file's own established "duplicated,
// not shared" precedent.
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
// this file's own cross-validation (load_material.cpp's exact-equality
// artifact-vs-metadata comparison) would then spuriously reject a
// legitimately, self-consistently cooked material. std::to_chars()
// with no explicit precision produces the shortest decimal string that
// round-trips back to the exact original bit pattern (the C++17
// <charconv> guarantee) -- symmetric with parseFloatToken()'s own
// std::from_chars() use above.
[[nodiscard]] std::string formatFloat(float value) {
  char buffer[32];
  const auto result = std::to_chars(buffer, buffer + sizeof(buffer), value);
  return std::string(buffer, result.ptr);
}

}  // namespace

atlantis::Result<MaterialMetadata, MetadataParseError> parseMaterialMetadata(std::string_view text) {
  using ResultT = atlantis::Result<MaterialMetadata, MetadataParseError>;

  std::vector<std::string_view> lines = splitLines(text);
  const bool mirror = !lines.empty() && lines.front() == kMirrorVersionLine;
  const bool mappedMirror = !lines.empty() && lines.front() == kMappedMirrorVersionLine;
  const bool terrainSplat = !lines.empty() && lines.front() == kTerrainSplatVersionLine;
  const bool terrainSplatArray = !lines.empty() && lines.front() == kTerrainSplatArrayVersionLine;
  AssetId mappedMirrorPacked = 0;
  AssetId mappedMirrorOcclusion = 0;
  std::vector<std::string_view> terrainTail;
  if (terrainSplatArray) {
    if (lines.size() != kExpectedLineCount + 15) return ResultT::Err(MetadataParseError::WrongLineCount);
    terrainTail.assign(lines.begin() + static_cast<std::ptrdiff_t>(kExpectedLineCount), lines.end());
    lines.resize(kExpectedLineCount);
    lines.front() = kVersionLine;
  } else if (terrainSplat) {
    if (lines.size() != kExpectedLineCount + 9) return ResultT::Err(MetadataParseError::WrongLineCount);
    terrainTail.assign(lines.begin() + static_cast<std::ptrdiff_t>(kExpectedLineCount), lines.end());
    lines.resize(kExpectedLineCount);
    lines.front() = kVersionLine;
  } else if (mirror) {
    if (lines.back() != kMirrorLine) return ResultT::Err(MetadataParseError::MalformedValue);
    lines.pop_back();
    lines.front() = kVersionLine;
  } else if (mappedMirror) {
    if (lines.size() < kExpectedLineCount + 2 || lines.size() > kExpectedLineCount + 3)
      return ResultT::Err(MetadataParseError::WrongLineCount);
    if (lines.back() != kMirrorLine) return ResultT::Err(MetadataParseError::MalformedValue);
    lines.pop_back();
    std::string_view mapValue;
    if (matchField(lines.back(), kOcclusionMapPrefix, mapValue)) {
      if (!parseAssetIdHex(mapValue, mappedMirrorOcclusion) || !mappedMirrorOcclusion)
        return ResultT::Err(MetadataParseError::MalformedValue);
      lines.pop_back();
    }
    if (lines.size() > kExpectedLineCount && matchField(lines.back(), kMetallicRoughnessMapPrefix, mapValue)) {
      if (!parseAssetIdHex(mapValue, mappedMirrorPacked) || !mappedMirrorPacked)
        return ResultT::Err(MetadataParseError::MalformedValue);
      lines.pop_back();
    }
    if (lines.size() != kExpectedLineCount || (!mappedMirrorPacked && !mappedMirrorOcclusion))
      return ResultT::Err(MetadataParseError::MalformedValue);
    lines.front() = kVersionLine;
  }
  const bool mapped = !lines.empty() && lines[0] == kMappedVersionLine;
  const bool occluded = !lines.empty() && lines[0] == kOcclusionVersionLine;
  const bool combined = !lines.empty() && lines[0] == kCombinedVersionLine;
  const bool combinedPacked = combined && lines.size() == kExpectedLineCount + 2;
  if (lines.size() != kExpectedLineCount + (combinedPacked ? 2 : (mapped || occluded || combined ? 1 : 0)))
    return ResultT::Err(MetadataParseError::WrongLineCount);

  if (!mapped && !occluded && !combined && lines[0] != kVersionLine) return ResultT::Err(MetadataParseError::UnknownMetadataVersion);

  MaterialMetadata metadata;
  std::string_view value;

  // Plan 0047 P8 (ADR-0097 D3): the asset's persistent identity, line 2.
  if (!matchField(lines[1], kAssetGuidPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  const auto assetGuid = parseAssetGuid(value);
  if (assetGuid.isErr()) return ResultT::Err(MetadataParseError::MalformedValue);
  metadata.assetGuid = assetGuid.value();

  if (!matchField(lines[2], kAssetIdPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseAssetIdHex(value, metadata.assetId)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[3], kSourceLogicalPathPrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  metadata.sourceLogicalPath = std::string(value);

  if (!matchField(lines[4], kKindPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (value == kKindUnlitTextured) {
    metadata.kind = MaterialKind::UnlitTextured;
  } else if (value == kKindLitTextured) {
    metadata.kind = MaterialKind::LitTextured;
  } else if (value == kKindPbrDirectLit) {
    metadata.kind = MaterialKind::PbrDirectLit;
  } else if (value == kKindPbrClearcoat) {
    metadata.kind = MaterialKind::PbrClearcoat;
  } else if (value == kKindPbrSheen) {
    metadata.kind = MaterialKind::PbrSheen;
  } else if (value == kKindPbrAnisotropic) {
    metadata.kind = MaterialKind::PbrAnisotropic;
  } else if (value == kKindPbrTerrainSplat) {
    metadata.kind = MaterialKind::PbrTerrainSplat;
  } else if (value == kKindPbrTerrainSplatArray) {
    metadata.kind = MaterialKind::PbrTerrainSplatArray;
  } else {
    return ResultT::Err(MetadataParseError::MalformedValue);
  }

  if (!matchField(lines[5], kTextureAssetPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseAssetIdHex(value, metadata.textureAsset)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[6], kBaseColorFactorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  const std::vector<std::string_view> baseColorTokens = splitOnSpace(value);
  if (baseColorTokens.size() != 4) return ResultT::Err(MetadataParseError::MalformedValue);
  for (std::size_t i = 0; i < 4; ++i) {
    if (!parseFloatToken(baseColorTokens[i], metadata.baseColorFactor[i])) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
  }

  if (!matchField(lines[7], kMetallicFactorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseFloatToken(value, metadata.metallicFactor)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[8], kRoughnessFactorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseFloatToken(value, metadata.roughnessFactor)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[9], kNormalMapTexturePrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  if (!parseAssetIdHex(value, metadata.normalMapTexture)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[10], kClearcoatFactorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseFloatToken(value, metadata.clearcoatFactor)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[11], kClearcoatRoughnessPrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  if (!parseFloatToken(value, metadata.clearcoatRoughness)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[12], kSheenColorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  const std::vector<std::string_view> sheenColorTokens = splitOnSpace(value);
  if (sheenColorTokens.size() != 3) return ResultT::Err(MetadataParseError::MalformedValue);
  for (std::size_t i = 0; i < 3; ++i) {
    if (!parseFloatToken(sheenColorTokens[i], metadata.sheenColor[i])) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
  }

  if (!matchField(lines[13], kSheenRoughnessPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseFloatToken(value, metadata.sheenRoughness)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[14], kAnisotropyFactorPrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  if (!parseFloatToken(value, metadata.anisotropyFactor)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[15], kAnisotropyRotationPrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  if (!parseFloatToken(value, metadata.anisotropyRotation)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[16], kEmissiveFactorPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  const std::vector<std::string_view> emissiveTokens = splitOnSpace(value);
  if (emissiveTokens.size() != 3) return ResultT::Err(MetadataParseError::MalformedValue);
  for (std::size_t i = 0; i < 3; ++i) {
    if (!parseFloatToken(emissiveTokens[i], metadata.emissiveFactor[i])) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
  }

  if (!matchField(lines[17], kAlphaModePrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (value == kAlphaModeOpaque) {
    metadata.alphaMode = MaterialAlphaMode::Opaque;
  } else if (value == kAlphaModeMask) {
    metadata.alphaMode = MaterialAlphaMode::Mask;
  } else if (value == kAlphaModeBlend) {
    metadata.alphaMode = MaterialAlphaMode::Blend;
  } else if (value == kAlphaModeAdditive) {
    metadata.alphaMode = MaterialAlphaMode::Additive;
  } else {
    return ResultT::Err(MetadataParseError::MalformedValue);
  }

  if (!matchField(lines[18], kAlphaCutoffPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseFloatToken(value, metadata.alphaCutoff)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[19], kEmissiveTexturePrefix, value)) {
    return ResultT::Err(MetadataParseError::FieldNameMismatch);
  }
  if (!parseAssetIdHex(value, metadata.emissiveTexture)) return ResultT::Err(MetadataParseError::MalformedValue);

  if ((occluded || combined) && (!matchField(lines.back(), kOcclusionMapPrefix, value) ||
                   !parseAssetIdHex(value, metadata.occlusionMap) || !metadata.occlusionMap))
    return ResultT::Err(MetadataParseError::MalformedValue);
  if ((mapped || combinedPacked) && (!matchField(lines[kExpectedLineCount], kMetallicRoughnessMapPrefix, value) ||
      !parseAssetIdHex(value, metadata.metallicRoughnessMap) || !metadata.metallicRoughnessMap))
    return ResultT::Err(MetadataParseError::MalformedValue);
  if ((combined && !metadata.normalMapTexture && !metadata.metallicRoughnessMap) ||
      (occluded && metadata.normalMapTexture))
    return ResultT::Err(MetadataParseError::MalformedValue);
  if (mappedMirror) {
    metadata.metallicRoughnessMap = mappedMirrorPacked;
    metadata.occlusionMap = mappedMirrorOcclusion;
  }
  if ((mirror || mappedMirror) &&
      (metadata.kind != MaterialKind::PbrDirectLit || metadata.alphaMode != MaterialAlphaMode::Mask ||
       !metadata.normalMapTexture || metadata.clearcoatFactor != 0 || metadata.clearcoatRoughness != 0 ||
       metadata.sheenColor[0] != 0 || metadata.sheenColor[1] != 0 || metadata.sheenColor[2] != 0 ||
       metadata.sheenRoughness != 0 || metadata.anisotropyFactor != 0 || metadata.anisotropyRotation != 0))
    return ResultT::Err(MetadataParseError::MalformedValue);
  metadata.mirrorBackfaceNormal = mirror || mappedMirror;
  if (terrainSplat) {
    if (metadata.kind != MaterialKind::PbrTerrainSplat) return ResultT::Err(MetadataParseError::MalformedValue);
    if (!matchField(terrainTail[0], kMacroTintMapPrefix, value) || !parseAssetIdHex(value, metadata.macroTintMap) ||
        metadata.macroTintMap == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[1], kLayerAlbedoHeightAtlasPrefix, value) ||
        !parseAssetIdHex(value, metadata.layerAlbedoHeightAtlas) || metadata.layerAlbedoHeightAtlas == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[2], kLayerNormalAtlasPrefix, value) ||
        !parseAssetIdHex(value, metadata.layerNormalAtlas) || metadata.layerNormalAtlas == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[3], kLayerArmAtlasPrefix, value) || !parseAssetIdHex(value, metadata.layerArmAtlas) ||
        metadata.layerArmAtlas == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[4], kLayerTilingPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
    const std::vector<std::string_view> tilingTokens = splitOnSpace(value);
    if (tilingTokens.size() != 4) return ResultT::Err(MetadataParseError::MalformedValue);
    for (std::size_t i = 0; i < 4; ++i) {
      if (!parseFloatToken(tilingTokens[i], metadata.layerTiling[i])) {
        return ResultT::Err(MetadataParseError::MalformedValue);
      }
    }
    if (!matchField(terrainTail[5], kHeightContrastPrefix, value) ||
        !parseFloatToken(value, metadata.heightContrast)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[6], kMacroStrengthPrefix, value) || !parseFloatToken(value, metadata.macroStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[7], kNormalStrengthPrefix, value) ||
        !parseFloatToken(value, metadata.normalStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[8], kTilingSpacePrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
    if (value == kTilingSpaceWorldXz) {
      metadata.tilingSpace = MaterialTerrainTilingSpace::WorldXz;
    } else if (value == kTilingSpaceMeshUv) {
      metadata.tilingSpace = MaterialTerrainTilingSpace::MeshUv;
    } else {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
  } else if (terrainSplatArray) {
    if (metadata.kind != MaterialKind::PbrTerrainSplatArray) return ResultT::Err(MetadataParseError::MalformedValue);
    if (!matchField(terrainTail[0], kSplatWeightMap1Prefix, value) ||
        !parseAssetIdHex(value, metadata.splatWeightMap1)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[1], kMacroTintMapPrefix, value) || !parseAssetIdHex(value, metadata.macroTintMap) ||
        metadata.macroTintMap == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[2], kLayerAlbedoHeightArrayPrefix, value) ||
        !parseAssetIdHex(value, metadata.layerAlbedoHeightArray) || metadata.layerAlbedoHeightArray == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[3], kLayerNormalArrayPrefix, value) ||
        !parseAssetIdHex(value, metadata.layerNormalArray) || metadata.layerNormalArray == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[4], kLayerArmArrayPrefix, value) ||
        !parseAssetIdHex(value, metadata.layerArmArray) || metadata.layerArmArray == 0) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[5], kLayerCountPrefix, value) || !parseUnsignedToken(value, metadata.layerCount) ||
        metadata.layerCount == 0 || metadata.layerCount > 8u) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[6], kLayerTilingPrefix, value)) {
      return ResultT::Err(MetadataParseError::FieldNameMismatch);
    }
    const std::vector<std::string_view> tilingTokens = splitOnSpace(value);
    if (tilingTokens.size() != 8) return ResultT::Err(MetadataParseError::MalformedValue);
    for (std::size_t i = 0; i < 4; ++i) {
      if (!parseFloatToken(tilingTokens[i], metadata.layerTiling[i]) ||
          !parseFloatToken(tilingTokens[4 + i], metadata.layerTilingHigh[i])) {
        return ResultT::Err(MetadataParseError::MalformedValue);
      }
    }
    if (!matchField(terrainTail[7], kHeightContrastPrefix, value) ||
        !parseFloatToken(value, metadata.heightContrast)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[8], kMacroStrengthPrefix, value) || !parseFloatToken(value, metadata.macroStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[9], kNormalStrengthPrefix, value) ||
        !parseFloatToken(value, metadata.normalStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[10], kAntiTileStrengthPrefix, value) ||
        !parseFloatToken(value, metadata.antiTileStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[11], kSlopeTriplanarStrengthPrefix, value) ||
        !parseFloatToken(value, metadata.slopeTriplanarStrength)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[12], kSlopeTriplanarThresholdPrefix, value) ||
        !parseFloatToken(value, metadata.slopeTriplanarThreshold)) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[13], kSlopeLayerIndexPrefix, value) ||
        !parseUnsignedToken(value, metadata.slopeLayerIndex) || metadata.slopeLayerIndex >= metadata.layerCount) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    if (!matchField(terrainTail[14], kTilingSpacePrefix, value)) {
      return ResultT::Err(MetadataParseError::FieldNameMismatch);
    }
    if (value == kTilingSpaceWorldXz) {
      metadata.tilingSpace = MaterialTerrainTilingSpace::WorldXz;
    } else if (value == kTilingSpaceMeshUv) {
      metadata.tilingSpace = MaterialTerrainTilingSpace::MeshUv;
    } else {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
  } else if (metadata.kind == MaterialKind::PbrTerrainSplat || metadata.kind == MaterialKind::PbrTerrainSplatArray) {
    return ResultT::Err(MetadataParseError::MalformedValue);
  }
  return ResultT::Ok(std::move(metadata));
}

std::string serializeMaterialMetadata(const MaterialMetadata& metadata) {
  std::string out;
  const bool terrainSplat = metadata.kind == MaterialKind::PbrTerrainSplat;
  const bool terrainSplatArray = metadata.kind == MaterialKind::PbrTerrainSplatArray;
  const bool anyTerrain = terrainSplat || terrainSplatArray;
  const bool mappedMirror = !anyTerrain && metadata.mirrorBackfaceNormal &&
                            (metadata.metallicRoughnessMap || metadata.occlusionMap);
  const bool combined = !anyTerrain && metadata.occlusionMap &&
                        (metadata.normalMapTexture || metadata.metallicRoughnessMap);
  out += terrainSplatArray ? kTerrainSplatArrayVersionLine
      : terrainSplat ? kTerrainSplatVersionLine
      : mappedMirror ? kMappedMirrorVersionLine
      : metadata.mirrorBackfaceNormal ? kMirrorVersionLine
      : combined ? kCombinedVersionLine
      : metadata.occlusionMap ? kOcclusionVersionLine
      : metadata.metallicRoughnessMap ? kMappedVersionLine
      : kVersionLine;
  out += '\n';
  out += kAssetGuidPrefix;
  out += toString(metadata.assetGuid);
  out += '\n';
  out += kAssetIdPrefix;
  out += toHexString(metadata.assetId);
  out += '\n';
  out += kSourceLogicalPathPrefix;
  out += metadata.sourceLogicalPath;
  out += '\n';
  out += kKindPrefix;
  if (metadata.kind == MaterialKind::UnlitTextured) {
    out += kKindUnlitTextured;
  } else if (metadata.kind == MaterialKind::LitTextured) {
    out += kKindLitTextured;
  } else if (metadata.kind == MaterialKind::PbrDirectLit) {
    out += kKindPbrDirectLit;
  } else if (metadata.kind == MaterialKind::PbrClearcoat) {
    out += kKindPbrClearcoat;
  } else if (metadata.kind == MaterialKind::PbrSheen) {
    out += kKindPbrSheen;
  } else if (metadata.kind == MaterialKind::PbrAnisotropic) {
    out += kKindPbrAnisotropic;
  } else if (metadata.kind == MaterialKind::PbrTerrainSplat) {
    out += kKindPbrTerrainSplat;
  } else {
    out += kKindPbrTerrainSplatArray;
  }
  out += '\n';
  out += kTextureAssetPrefix;
  out += toHexString(metadata.textureAsset);
  out += '\n';
  out += kBaseColorFactorPrefix;
  for (std::size_t i = 0; i < 4; ++i) {
    if (i != 0) out += ' ';
    out += formatFloat(metadata.baseColorFactor[i]);
  }
  out += '\n';
  out += kMetallicFactorPrefix;
  out += formatFloat(metadata.metallicFactor);
  out += '\n';
  out += kRoughnessFactorPrefix;
  out += formatFloat(metadata.roughnessFactor);
  out += '\n';
  out += kNormalMapTexturePrefix;
  out += toHexString(metadata.normalMapTexture);
  out += '\n';
  out += kClearcoatFactorPrefix;
  out += formatFloat(metadata.clearcoatFactor);
  out += '\n';
  out += kClearcoatRoughnessPrefix;
  out += formatFloat(metadata.clearcoatRoughness);
  out += '\n';
  out += kSheenColorPrefix;
  for (std::size_t i = 0; i < 3; ++i) {
    if (i != 0) out += ' ';
    out += formatFloat(metadata.sheenColor[i]);
  }
  out += '\n';
  out += kSheenRoughnessPrefix;
  out += formatFloat(metadata.sheenRoughness);
  out += '\n';
  out += kAnisotropyFactorPrefix;
  out += formatFloat(metadata.anisotropyFactor);
  out += '\n';
  out += kAnisotropyRotationPrefix;
  out += formatFloat(metadata.anisotropyRotation);
  out += '\n';
  out += kEmissiveFactorPrefix;
  for (std::size_t i = 0; i < 3; ++i) {
    if (i != 0) out += ' ';
    out += formatFloat(metadata.emissiveFactor[i]);
  }
  out += '\n';
  out += kAlphaModePrefix;
  if (metadata.alphaMode == MaterialAlphaMode::Opaque) {
    out += kAlphaModeOpaque;
  } else if (metadata.alphaMode == MaterialAlphaMode::Mask) {
    out += kAlphaModeMask;
  } else if (metadata.alphaMode == MaterialAlphaMode::Blend) {
    out += kAlphaModeBlend;
  } else {
    out += kAlphaModeAdditive;
  }
  out += '\n';
  out += kAlphaCutoffPrefix;
  out += formatFloat(metadata.alphaCutoff);
  out += '\n';
  out += kEmissiveTexturePrefix;
  out += toHexString(metadata.emissiveTexture);
  out += '\n';
  if (terrainSplat) {
    out += kMacroTintMapPrefix;
    out += toHexString(metadata.macroTintMap);
    out += '\n';
    out += kLayerAlbedoHeightAtlasPrefix;
    out += toHexString(metadata.layerAlbedoHeightAtlas);
    out += '\n';
    out += kLayerNormalAtlasPrefix;
    out += toHexString(metadata.layerNormalAtlas);
    out += '\n';
    out += kLayerArmAtlasPrefix;
    out += toHexString(metadata.layerArmAtlas);
    out += '\n';
    out += kLayerTilingPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(metadata.layerTiling[i]);
    }
    out += '\n';
    out += kHeightContrastPrefix;
    out += formatFloat(metadata.heightContrast);
    out += '\n';
    out += kMacroStrengthPrefix;
    out += formatFloat(metadata.macroStrength);
    out += '\n';
    out += kNormalStrengthPrefix;
    out += formatFloat(metadata.normalStrength);
    out += '\n';
    out += kTilingSpacePrefix;
    out += (metadata.tilingSpace == MaterialTerrainTilingSpace::MeshUv ? kTilingSpaceMeshUv : kTilingSpaceWorldXz);
    out += '\n';
  } else if (terrainSplatArray) {
    out += kSplatWeightMap1Prefix;
    out += toHexString(metadata.splatWeightMap1);
    out += '\n';
    out += kMacroTintMapPrefix;
    out += toHexString(metadata.macroTintMap);
    out += '\n';
    out += kLayerAlbedoHeightArrayPrefix;
    out += toHexString(metadata.layerAlbedoHeightArray);
    out += '\n';
    out += kLayerNormalArrayPrefix;
    out += toHexString(metadata.layerNormalArray);
    out += '\n';
    out += kLayerArmArrayPrefix;
    out += toHexString(metadata.layerArmArray);
    out += '\n';
    out += kLayerCountPrefix;
    out += std::to_string(metadata.layerCount);
    out += '\n';
    out += kLayerTilingPrefix;
    for (std::size_t i = 0; i < 4; ++i) {
      if (i != 0) out += ' ';
      out += formatFloat(metadata.layerTiling[i]);
    }
    for (std::size_t i = 0; i < 4; ++i) {
      out += ' ';
      out += formatFloat(metadata.layerTilingHigh[i]);
    }
    out += '\n';
    out += kHeightContrastPrefix;
    out += formatFloat(metadata.heightContrast);
    out += '\n';
    out += kMacroStrengthPrefix;
    out += formatFloat(metadata.macroStrength);
    out += '\n';
    out += kNormalStrengthPrefix;
    out += formatFloat(metadata.normalStrength);
    out += '\n';
    out += kAntiTileStrengthPrefix;
    out += formatFloat(metadata.antiTileStrength);
    out += '\n';
    out += kSlopeTriplanarStrengthPrefix;
    out += formatFloat(metadata.slopeTriplanarStrength);
    out += '\n';
    out += kSlopeTriplanarThresholdPrefix;
    out += formatFloat(metadata.slopeTriplanarThreshold);
    out += '\n';
    out += kSlopeLayerIndexPrefix;
    out += std::to_string(metadata.slopeLayerIndex);
    out += '\n';
    out += kTilingSpacePrefix;
    out += (metadata.tilingSpace == MaterialTerrainTilingSpace::MeshUv ? kTilingSpaceMeshUv : kTilingSpaceWorldXz);
    out += '\n';
  } else {
    if (metadata.metallicRoughnessMap) {
      out += kMetallicRoughnessMapPrefix;
      out += toHexString(metadata.metallicRoughnessMap);
      out += '\n';
    }
    if (metadata.occlusionMap) {
      out += kOcclusionMapPrefix;
      out += toHexString(metadata.occlusionMap);
      out += '\n';
    }
    if (metadata.mirrorBackfaceNormal) {
      out += kMirrorLine;
      out += '\n';
    }
  }
  return out;
}

}  // namespace atlantis::asset_system
