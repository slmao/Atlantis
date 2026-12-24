#pragma once

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/result.h>

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string_view>

namespace atlantis::asset_system {

enum class VfxLoadError : std::uint8_t {
  NotFoundInCatalog,
  WrongAssetType,
  ArtifactFileUnreadable,
  MetadataFileUnreadable,
  ArtifactDecodeFailed,
  MetadataParseFailed,
  MetadataArtifactMismatch,
};

[[nodiscard]] std::string_view toString(VfxLoadError error) noexcept;

// Loads and verifies a cooked .avfx artifact + .avfx.meta.txt sidecar pair.
[[nodiscard]] atlantis::Result<VfxProgram, VfxLoadError> loadVfxProgram(
    const std::filesystem::path& artifactPath, const std::filesystem::path& metadataPath,
    std::optional<AssetGuid> expectedGuid = std::nullopt);

// Resolves a type=vfx catalog record by AssetGuid relative to catalogDir and loads its validated VfxProgram.
[[nodiscard]] atlantis::Result<VfxProgram, VfxLoadError> loadVfxProgramFromCatalog(
    const AssetCatalog& catalog, const std::filesystem::path& catalogDir, const AssetGuid& assetGuid);

}  // namespace atlantis::asset_system
