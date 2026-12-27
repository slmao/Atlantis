#include <atlantis/asset_system/texture_metadata.h>

#include <charconv>
#include <cstddef>
#include <system_error>
#include <vector>

namespace atlantis::asset_system {

namespace {

constexpr std::string_view kVersionLine = "atlantis_texture_metadata_version: 4";
constexpr std::string_view kArrayVersionLine = "atlantis_texture_metadata_version: 5";
constexpr std::string_view kAssetGuidPrefix = "asset_guid: ";
constexpr std::string_view kAssetIdPrefix = "asset_id: ";
constexpr std::string_view kSourceLogicalPathPrefix = "source_logical_path: ";
constexpr std::string_view kWidthPrefix = "width: ";
constexpr std::string_view kHeightPrefix = "height: ";
constexpr std::string_view kFormatPrefix = "format: ";
constexpr std::string_view kChannelsInFilePrefix = "channels_in_file: ";
constexpr std::string_view kArrayLayersPrefix = "array_layers: ";
constexpr std::size_t kExpectedLineCount = 10;

constexpr std::string_view kDataLayoutPrefix = "data_layout: ";
constexpr std::string_view kLayoutRgba8 = "rgba8";
constexpr std::string_view kLayoutBc7 = "bc7";
constexpr std::string_view kLayoutAstc4x4 = "astc4x4";
constexpr std::string_view kMipCountPrefix = "mip_count: ";  // Spec 0045 (v3)

constexpr std::string_view kFormatUnorm = "unorm";
constexpr std::string_view kFormatSrgb = "srgb";

// Duplicated from asset_metadata.cpp/scene_metadata.cpp's own identical
// helpers rather than shared, matching those files' own already-
// established duplication precedent.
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

[[nodiscard]] bool parseUnsigned(std::string_view token, std::uint32_t& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool parseSigned(std::string_view token, std::int32_t& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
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

}  // namespace

atlantis::Result<TextureMetadata, MetadataParseError> parseTextureMetadata(std::string_view text) {
  using ResultT = atlantis::Result<TextureMetadata, MetadataParseError>;

  const std::vector<std::string_view> lines = splitLines(text);
  const bool isArrayVersion = !lines.empty() && lines[0] == kArrayVersionLine;
  const std::size_t expectedLines = isArrayVersion ? (kExpectedLineCount + 1) : kExpectedLineCount;
  if (lines.size() != expectedLines) return ResultT::Err(MetadataParseError::WrongLineCount);

  if (!isArrayVersion && lines[0] != kVersionLine) return ResultT::Err(MetadataParseError::UnknownMetadataVersion);

  TextureMetadata metadata;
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

  if (!matchField(lines[4], kWidthPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseUnsigned(value, metadata.width)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[5], kHeightPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseUnsigned(value, metadata.height)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[6], kFormatPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (value == kFormatUnorm) {
    metadata.format = TextureColorSpace::Unorm;
  } else if (value == kFormatSrgb) {
    metadata.format = TextureColorSpace::Srgb;
  } else {
    return ResultT::Err(MetadataParseError::MalformedValue);
  }

  if (!matchField(lines[7], kDataLayoutPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (value == kLayoutRgba8) {
    metadata.layout = TextureDataLayout::Rgba8;
  } else if (value == kLayoutBc7) {
    metadata.layout = TextureDataLayout::Bc7;
  } else if (value == kLayoutAstc4x4) {
    metadata.layout = TextureDataLayout::Astc4x4;
  } else if (value == "LOOK_LUT_RGBA16_FLOAT") {
    metadata.layout = TextureDataLayout::LookLutRgba16Float;
  } else {
    return ResultT::Err(MetadataParseError::MalformedValue);
  }

  if (!matchField(lines[8], kMipCountPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseUnsigned(value, metadata.mipCount)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[9], kChannelsInFilePrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
  if (!parseSigned(value, metadata.channelsInFile)) return ResultT::Err(MetadataParseError::MalformedValue);

  if (isArrayVersion) {
    if (!matchField(lines[10], kArrayLayersPrefix, value)) return ResultT::Err(MetadataParseError::FieldNameMismatch);
    if (!parseUnsigned(value, metadata.arrayLayers) || metadata.arrayLayers == 0 ||
        metadata.arrayLayers > kMaxTextureArrayLayers) {
      return ResultT::Err(MetadataParseError::MalformedValue);
    }
    metadata.isArray = true;
  }

  return ResultT::Ok(std::move(metadata));
}

std::string serializeTextureMetadata(const TextureMetadata& metadata) {
  const bool emitArray = metadata.isArray || metadata.arrayLayers > 1;
  std::string out;
  out += emitArray ? kArrayVersionLine : kVersionLine;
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
  out += kWidthPrefix;
  out += std::to_string(metadata.width);
  out += '\n';
  out += kHeightPrefix;
  out += std::to_string(metadata.height);
  out += '\n';
  out += kFormatPrefix;
  out += (metadata.format == TextureColorSpace::Srgb ? kFormatSrgb : kFormatUnorm);
  out += '\n';
  out += kDataLayoutPrefix;
  switch (metadata.layout) {
    case TextureDataLayout::Rgba8: out += kLayoutRgba8; break;
    case TextureDataLayout::Bc7: out += kLayoutBc7; break;
    case TextureDataLayout::Astc4x4: out += kLayoutAstc4x4; break;
    case TextureDataLayout::LookLutRgba16Float: out += "LOOK_LUT_RGBA16_FLOAT"; break;
  }
  out += '\n';
  out += kMipCountPrefix;
  out += std::to_string(metadata.mipCount);
  out += '\n';
  out += kChannelsInFilePrefix;
  out += std::to_string(metadata.channelsInFile);
  out += '\n';
  if (emitArray) {
    out += kArrayLayersPrefix;
    out += std::to_string(metadata.arrayLayers);
    out += '\n';
  }
  return out;
}

}  // namespace atlantis::asset_system
