#include <atlantis/asset_system/vfx_metadata.h>

#include <charconv>
#include <cstddef>
#include <system_error>
#include <vector>

namespace atlantis::asset_system {
namespace {

constexpr std::string_view kVersionLine = "atlantis_vfx_metadata_version: 1";
constexpr std::string_view kAssetGuidPrefix = "asset_guid: ";
constexpr std::string_view kAssetIdPrefix = "asset_id: ";
constexpr std::string_view kSourceLogicalPathPrefix = "source_logical_path: ";
constexpr std::string_view kArtifactSchemaPrefix = "artifact_schema: ";
constexpr std::string_view kEmitterCountPrefix = "emitter_count: ";
constexpr std::string_view kParameterCountPrefix = "parameter_count: ";
constexpr std::string_view kTickHzPrefix = "tick_hz: ";
constexpr std::size_t kExpectedLineCount = 8;

[[nodiscard]] std::vector<std::string_view> splitLines(std::string_view text) {
  if (text.empty()) return {};
  if (text.back() == '\n') text.remove_suffix(1);
  std::vector<std::string_view> lines;
  std::size_t start = 0;
  for (std::size_t i = 0; i <= text.size(); ++i) {
    if (i == text.size() || text[i] == '\n') {
      std::string_view line = text.substr(start, i - start);
      if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
      lines.push_back(line);
      start = i + 1;
    }
  }
  return lines;
}

[[nodiscard]] bool matchField(std::string_view line, std::string_view prefix, std::string_view& value) {
  if (!line.starts_with(prefix)) return false;
  value = line.substr(prefix.size());
  return true;
}

[[nodiscard]] bool parseU32(std::string_view token, std::uint32_t& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool parseAssetId(std::string_view token, AssetId& out) {
  if (token.size() != 16) return false;
  for (char c : token) {
    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
  }
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out, 16);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

}  // namespace

atlantis::Result<VfxMetadata, MetadataParseError> parseVfxMetadata(std::string_view text) {
  using R = atlantis::Result<VfxMetadata, MetadataParseError>;
  const std::vector<std::string_view> lines = splitLines(text);
  if (lines.size() != kExpectedLineCount) return R::Err(MetadataParseError::WrongLineCount);
  if (lines[0] != kVersionLine) return R::Err(MetadataParseError::UnknownMetadataVersion);

  VfxMetadata meta{};
  std::string_view value;
  if (!matchField(lines[1], kAssetGuidPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  const auto guid = parseAssetGuid(value);
  if (guid.isErr()) return R::Err(MetadataParseError::MalformedValue);
  meta.assetGuid = guid.value();

  if (!matchField(lines[2], kAssetIdPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  if (!parseAssetId(value, meta.assetId)) return R::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[3], kSourceLogicalPathPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  meta.sourceLogicalPath = std::string(value);

  if (!matchField(lines[4], kArtifactSchemaPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  if (!parseU32(value, meta.artifactSchema)) return R::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[5], kEmitterCountPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  if (!parseU32(value, meta.emitterCount)) return R::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[6], kParameterCountPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  if (!parseU32(value, meta.parameterCount)) return R::Err(MetadataParseError::MalformedValue);

  if (!matchField(lines[7], kTickHzPrefix, value)) return R::Err(MetadataParseError::FieldNameMismatch);
  if (!parseU32(value, meta.tickHz)) return R::Err(MetadataParseError::MalformedValue);

  return R::Ok(std::move(meta));
}

std::string serializeVfxMetadata(const VfxMetadata& metadata) {
  std::string out;
  out += kVersionLine;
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
  out += kArtifactSchemaPrefix;
  out += std::to_string(metadata.artifactSchema);
  out += '\n';
  out += kEmitterCountPrefix;
  out += std::to_string(metadata.emitterCount);
  out += '\n';
  out += kParameterCountPrefix;
  out += std::to_string(metadata.parameterCount);
  out += '\n';
  out += kTickHzPrefix;
  out += std::to_string(metadata.tickHz);
  out += '\n';
  return out;
}

}  // namespace atlantis::asset_system
