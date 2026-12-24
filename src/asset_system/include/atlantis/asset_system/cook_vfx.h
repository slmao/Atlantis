#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/result.h>

#include <cstdint>
#include <filesystem>
#include <string>
#include <string_view>
#include <variant>

namespace atlantis::asset_system {

enum class VfxCookError : std::uint8_t {
  SourceFileUnreadable,
  SourceParseFailed,
  LogicalPathInvalid,
  EncodeFailed,
  AtomicWriteFailed,
};

[[nodiscard]] std::string_view toString(VfxCookError error) noexcept;

// Cooks one *.vfx.json authoring file into an atomic .avfx binary artifact + .avfx.meta.txt sidecar.
[[nodiscard]] atlantis::Result<std::monostate, VfxCookError> cookVfx(
    const std::filesystem::path& sourcePath, const std::string& logicalPathInput, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath);

}  // namespace atlantis::asset_system
