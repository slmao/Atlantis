#pragma once

#include <atlantis/asset_system/texture_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::tools::asset_cooker {

enum class TextureUsage {
  Color,
  Normal,
  Data,
};

enum class TextureTargetFormat {
  Rgba8,
  Bc7,
  Astc4x4,
};

struct MipChainRgba8 {
  std::uint32_t width = 0;
  std::uint32_t height = 0;
  std::uint32_t mipCount = 1;
  std::vector<std::uint8_t> bytes;
};

// Resolves ("auto"|"rgba8"|"bc7"|"astc4x4", targetPlatform) -> concrete TextureTargetFormat.
// "auto": windows|linux -> Bc7, android|macos|ios -> Astc4x4 (Spec 0329 R4).
[[nodiscard]] atlantis::Result<TextureTargetFormat, std::string> resolveTextureTargetFormat(
    std::string_view textureFormat, std::string_view targetPlatform);

// Generates a tightly packed RGBA8 mip chain (1 level if !generateMips, else full chain down to 1x1).
// Uses IEC 61966-2-1 sRGB linearization for Srgb, unit-vector renormalization for Normal, linear box for Data.
[[nodiscard]] MipChainRgba8 generateMipChainRgba8(const std::uint8_t* baseRgba8, std::uint32_t width,
                                                  std::uint32_t height,
                                                  atlantis::asset_system::TextureColorSpace colorSpace,
                                                  TextureUsage usage, bool generateMips);

// Deterministically encodes every level of an RGBA8 mip chain into tightly packed 4x4 BC7 blocks.
[[nodiscard]] std::vector<std::uint8_t> encodeBc7MipChain(const MipChainRgba8& chain,
                                                          atlantis::asset_system::TextureColorSpace colorSpace,
                                                          TextureUsage usage, std::uint32_t threadCount = 0);

// Deterministically encodes every level of an RGBA8 mip chain into tightly packed 4x4 ASTC LDR blocks.
[[nodiscard]] atlantis::Result<std::vector<std::uint8_t>, std::string> encodeAstc4x4MipChain(
    const MipChainRgba8& chain, atlantis::asset_system::TextureColorSpace colorSpace, TextureUsage usage,
    std::uint32_t threadCount = 0);

}  // namespace atlantis::tools::asset_cooker
