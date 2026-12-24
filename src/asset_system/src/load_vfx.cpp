#include <atlantis/asset_system/load_vfx.h>

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/vfx_metadata.h>

#include <fstream>
#include <sstream>
#include <string>
#include <vector>

namespace atlantis::asset_system {
namespace {

[[nodiscard]] bool readFileBytes(const std::filesystem::path& path, std::vector<std::byte>& out) {
  std::ifstream file(path, std::ios::binary);
  if (!file.is_open()) return false;
  file.seekg(0, std::ios::end);
  const auto size = file.tellg();
  if (size < 0) return false;
  out.resize(static_cast<std::size_t>(size));
  file.seekg(0, std::ios::beg);
  if (!out.empty()) file.read(reinterpret_cast<char*>(out.data()), static_cast<std::streamsize>(out.size()));
  return static_cast<bool>(file) || file.eof();
}

[[nodiscard]] bool readFileText(const std::filesystem::path& path, std::string& out) {
  std::ifstream file(path, std::ios::binary);
  if (!file.is_open()) return false;
  std::ostringstream buffer;
  buffer << file.rdbuf();
  if (file.bad()) return false;
  out = buffer.str();
  return true;
}

}  // namespace

std::string_view toString(VfxLoadError error) noexcept {
  switch (error) {
    case VfxLoadError::NotFoundInCatalog:
      return "NotFoundInCatalog";
    case VfxLoadError::WrongAssetType:
      return "WrongAssetType";
    case VfxLoadError::ArtifactFileUnreadable:
      return "ArtifactFileUnreadable";
    case VfxLoadError::MetadataFileUnreadable:
      return "MetadataFileUnreadable";
    case VfxLoadError::ArtifactDecodeFailed:
      return "ArtifactDecodeFailed";
    case VfxLoadError::MetadataParseFailed:
      return "MetadataParseFailed";
    case VfxLoadError::MetadataArtifactMismatch:
      return "MetadataArtifactMismatch";
  }
  return "Unknown";
}

atlantis::Result<VfxProgram, VfxLoadError> loadVfxProgram(
    const std::filesystem::path& artifactPath, const std::filesystem::path& metadataPath,
    std::optional<AssetGuid> expectedGuid) {
  using R = atlantis::Result<VfxProgram, VfxLoadError>;
  std::vector<std::byte> artifactBytes;
  if (!readFileBytes(artifactPath, artifactBytes)) return R::Err(VfxLoadError::ArtifactFileUnreadable);
  std::string metadataText;
  if (!readFileText(metadataPath, metadataText)) return R::Err(VfxLoadError::MetadataFileUnreadable);

  auto decoded = decodeVfxArtifact(artifactBytes);
  if (decoded.isErr()) return R::Err(VfxLoadError::ArtifactDecodeFailed);
  auto metaResult = parseVfxMetadata(metadataText);
  if (metaResult.isErr()) return R::Err(VfxLoadError::MetadataParseFailed);

  const VfxProgram& prog = decoded.value();
  const VfxMetadata& meta = metaResult.value();
  if ((expectedGuid && *expectedGuid != meta.assetGuid) ||
      meta.assetId != assetKey(meta.assetGuid) ||
      (meta.artifactSchema != kVfxArtifactSchemaVersionV1 && meta.artifactSchema != kVfxArtifactSchemaVersion) ||
      meta.emitterCount != prog.emitters.size() ||
      meta.parameterCount != prog.parameters.size() ||
      meta.tickHz != prog.tickHz) {
    return R::Err(VfxLoadError::MetadataArtifactMismatch);
  }
  return R::Ok(std::move(decoded.value()));
}

atlantis::Result<VfxProgram, VfxLoadError> loadVfxProgramFromCatalog(
    const AssetCatalog& catalog, const std::filesystem::path& catalogDir, const AssetGuid& assetGuid) {
  using R = atlantis::Result<VfxProgram, VfxLoadError>;
  const AssetCatalogRecord* rec = catalog.find(assetGuid);
  if (rec == nullptr) return R::Err(VfxLoadError::NotFoundInCatalog);
  if (rec->type != CatalogAssetType::Vfx) return R::Err(VfxLoadError::WrongAssetType);
  if (rec->artifactSchema != kVfxArtifactSchemaVersionV1 && rec->artifactSchema != kVfxArtifactSchemaVersion) {
    return R::Err(VfxLoadError::MetadataArtifactMismatch);
  }
  const std::filesystem::path artifactPath =
      std::filesystem::path(rec->artifact).is_absolute() ? std::filesystem::path(rec->artifact)
                                                         : (catalogDir / rec->artifact);
  const std::filesystem::path metadataPath =
      std::filesystem::path(rec->metadata).is_absolute() ? std::filesystem::path(rec->metadata)
                                                         : (catalogDir / rec->metadata);
  return loadVfxProgram(artifactPath, metadataPath, assetGuid);
}

}  // namespace atlantis::asset_system
