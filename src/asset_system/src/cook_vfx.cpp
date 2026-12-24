#include <atlantis/asset_system/cook_vfx.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/asset_system/vfx_metadata.h>
#include <atlantis/asset_system/vfx_source.h>

#include <fstream>
#include <iterator>
#include <random>
#include <string>
#include <vector>

namespace atlantis::asset_system {
namespace {

[[nodiscard]] bool writeBytesAtomically(const std::filesystem::path& finalPath, const char* data, std::size_t size) {
  std::error_code error;
  const std::filesystem::path directory = finalPath.parent_path();
  if (!directory.empty()) std::filesystem::create_directories(directory, error);
  std::random_device random;
  const std::filesystem::path temporary =
      directory / (finalPath.filename().string() + ".tmp-" + std::to_string(random()) + std::to_string(random()));
  {
    std::ofstream output(temporary, std::ios::binary | std::ios::trunc);
    if (!output.is_open()) return false;
    output.write(data, static_cast<std::streamsize>(size));
    output.flush();
    if (!output.good()) {
      output.close();
      std::filesystem::remove(temporary, error);
      return false;
    }
  }
  std::filesystem::rename(temporary, finalPath, error);
  if (error) {
    std::filesystem::remove(temporary, error);
    return false;
  }
  return true;
}

}  // namespace

std::string_view toString(VfxCookError error) noexcept {
  switch (error) {
    case VfxCookError::SourceFileUnreadable:
      return "source file unreadable";
    case VfxCookError::SourceParseFailed:
      return "vfx source parse failed";
    case VfxCookError::LogicalPathInvalid:
      return "logical path invalid";
    case VfxCookError::EncodeFailed:
      return "vfx artifact encode failed";
    case VfxCookError::AtomicWriteFailed:
      return "atomic write failed";
  }
  return "unknown vfx cook error";
}

atlantis::Result<std::monostate, VfxCookError> cookVfx(
    const std::filesystem::path& sourcePath, const std::string& logicalPathInput, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath) {
  using R = atlantis::Result<std::monostate, VfxCookError>;
  ATLANTIS_CHECK_MSG(assetGuid != AssetGuid{}, "cookVfx(): the asset GUID must not be nil");

  const auto normalized = normalizeLogicalPath(logicalPathInput);
  if (normalized.isErr()) return R::Err(VfxCookError::LogicalPathInvalid);

  std::ifstream input(sourcePath, std::ios::binary);
  if (!input.is_open()) return R::Err(VfxCookError::SourceFileUnreadable);
  const std::string sourceText((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
  if (input.bad()) return R::Err(VfxCookError::SourceFileUnreadable);

  const auto parsed = parseVfxSource(sourceText);
  if (parsed.isErr()) return R::Err(VfxCookError::SourceParseFailed);

  const VfxProgram& program = parsed.value();
  const auto encoded = encodeVfxArtifact(program);
  if (encoded.isErr()) return R::Err(VfxCookError::EncodeFailed);

  const VfxMetadata meta{
      .assetGuid = assetGuid,
      .assetId = assetKey(assetGuid),
      .sourceLogicalPath = normalized.value(),
      .artifactSchema = kVfxArtifactSchemaVersion,
      .emitterCount = static_cast<std::uint32_t>(program.emitters.size()),
      .parameterCount = static_cast<std::uint32_t>(program.parameters.size()),
      .tickHz = program.tickHz,
  };
  const std::string metaText = serializeVfxMetadata(meta);
  if (!writeBytesAtomically(artifactOutputPath, reinterpret_cast<const char*>(encoded.value().data()),
                            encoded.value().size()) ||
      !writeBytesAtomically(metadataOutputPath, metaText.data(), metaText.size())) {
    return R::Err(VfxCookError::AtomicWriteFailed);
  }
  return R::Ok(std::monostate{});
}

}  // namespace atlantis::asset_system
