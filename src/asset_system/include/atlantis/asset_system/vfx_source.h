#pragma once

#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/result.h>

#include <cstdint>
#include <string_view>

namespace atlantis::asset_system {

enum class VfxSourceParseError : std::uint8_t {
  InvalidJson,
  UnsupportedSchema,
  InvalidFieldType,
  InvalidEnum,
  InvalidProgram,
};

[[nodiscard]] std::string_view toString(VfxSourceParseError error) noexcept;

// Parses a committed *.vfx.json authoring source (schema "atlantis.vfx/1", camelCase JSON emitted by
// Atlantis.Vfx.Authoring) into a validated VfxProgram. Core-only; zero external JSON dependencies.
[[nodiscard]] atlantis::Result<VfxProgram, VfxSourceParseError> parseVfxSource(std::string_view jsonText);

}  // namespace atlantis::asset_system
