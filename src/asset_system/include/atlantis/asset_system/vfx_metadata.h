#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/errors.h>
#include <atlantis/result.h>

#include <cstdint>
#include <string>
#include <string_view>

namespace atlantis::asset_system {

// Cooked VFX artifact sidecar metadata (.avfx.meta.txt) (Spec 0285 R1 / ADR 0322 D1).
struct VfxMetadata {
  AssetGuid assetGuid;
  AssetId assetId = 0;
  std::string sourceLogicalPath;
  std::uint32_t artifactSchema = 0;
  std::uint32_t emitterCount = 0;
  std::uint32_t parameterCount = 0;
  std::uint32_t tickHz = 60;
};

[[nodiscard]] atlantis::Result<VfxMetadata, MetadataParseError> parseVfxMetadata(std::string_view text);
[[nodiscard]] std::string serializeVfxMetadata(const VfxMetadata& metadata);

}  // namespace atlantis::asset_system
