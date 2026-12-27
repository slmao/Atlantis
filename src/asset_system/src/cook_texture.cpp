#include <atlantis/asset_system/cook_texture.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/texture_metadata.h>

#include "environment_processing.h"

#include <array>
#include <charconv>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <limits>
#include <random>

namespace atlantis::asset_system {

namespace {

namespace fs = std::filesystem;

// Duplicated from cook.cpp/cook_scene.cpp's own identical helpers rather
// than shared, matching this module's own already-established
// duplication precedent (scene_metadata.cpp's own comment on this).
[[nodiscard]] bool writeBytesAtomically(const fs::path& finalPath, const char* data, std::size_t size) {
  std::error_code ec;
  const fs::path dir = finalPath.parent_path();
  if (!dir.empty()) {
    fs::create_directories(dir, ec);
  }

  std::random_device rd;
  const fs::path tempPath =
      dir / (finalPath.filename().string() + ".tmp-" + std::to_string(rd()) + std::to_string(rd()));

  {
    std::ofstream out(tempPath, std::ios::binary | std::ios::trunc);
    if (!out.is_open()) return false;
    out.write(data, static_cast<std::streamsize>(size));
    out.flush();
    if (!out.good()) {
      out.close();
      fs::remove(tempPath, ec);
      return false;
    }
  }

  fs::rename(tempPath, finalPath, ec);
  if (ec) {
    fs::remove(tempPath, ec);
    return false;
  }
  return true;
}

[[nodiscard]] bool writeTextAtomically(const fs::path& finalPath, const std::string& text) {
  return writeBytesAtomically(finalPath, text.data(), text.size());
}

}  // namespace

// Shared writer both public entry points funnel into once their own
// layout-specific validation has passed (file-local; the fs::path alias
// above is visible at this scope because the anonymous namespace's own
// names are reachable from the enclosing namespace).
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTextureInternal(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace, TextureDataLayout layout,
    const std::string& normalizedLogicalPath, const AssetGuid& assetGuid, const fs::path& artifactOutputPath,
    const fs::path& metadataOutputPath, bool isArray = false, std::uint32_t arrayLayers = 1);

atlantis::Result<std::monostate, TextureCookError> cookTexture(const std::uint8_t* pixelBytes, std::uint32_t width,
                                                                 std::uint32_t height, std::int32_t channelsInFile,
                                                                 TextureColorSpace colorSpace,
                                                                 const std::string& logicalPathInput,
                                                                 const AssetGuid& assetGuid,
                                                                 const std::filesystem::path& artifactOutputPath,
                                                                 const std::filesystem::path& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;

  const auto normalizedResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedResult.isErr()) return ResultT::Err(TextureCookError::LogicalPathInvalid);
  const std::string& normalizedLogicalPath = normalizedResult.value();

  if (width == 0 || height == 0) return ResultT::Err(TextureCookError::ZeroDimension);
  if (width > kMaxTextureDimension || height > kMaxTextureDimension) {
    return ResultT::Err(TextureCookError::DimensionExceedsMaximum);
  }

  // Checked (64-bit-before-32-bit) size arithmetic (Spec 0016 Human
  // Review item 9) -- structurally unreachable given the dimension bound
  // just above (8192*8192*4 = 268,435,456, well within uint32_t), kept
  // as an explicit defense-in-depth check rather than relying solely on
  // that bound never changing.
  const std::uint64_t pixelByteCount64 =
      static_cast<std::uint64_t>(width) * static_cast<std::uint64_t>(height) * 4ULL;
  if (pixelByteCount64 > static_cast<std::uint64_t>(std::numeric_limits<std::uint32_t>::max())) {
    return ResultT::Err(TextureCookError::SourceOverflow);
  }
  const auto pixelByteCount = static_cast<std::size_t>(pixelByteCount64);

  return cookTextureInternal(pixelBytes, pixelByteCount, width, height, 1, channelsInFile, colorSpace,
                              TextureDataLayout::Rgba8, normalizedLogicalPath, assetGuid, artifactOutputPath,
                              metadataOutputPath);
}

atlantis::Result<std::monostate, TextureCookError> cookTextureBc7(
    const std::uint8_t* blockBytes, std::size_t blockByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, TextureColorSpace colorSpace, const std::string& logicalPathInput,
    const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;

  const auto normalizedResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedResult.isErr()) return ResultT::Err(TextureCookError::LogicalPathInvalid);
  const std::string& normalizedLogicalPath = normalizedResult.value();

  if (width == 0 || height == 0) return ResultT::Err(TextureCookError::ZeroDimension);
  if (width > kMaxTextureDimension || height > kMaxTextureDimension) {
    return ResultT::Err(TextureCookError::DimensionExceedsMaximum);
  }
  // Spec 0038 Requirement 5: non-4-aligned BC7 base mips are a
  // recoverable rejection, never a silent pad.
  if (width % 4 != 0 || height % 4 != 0) return ResultT::Err(TextureCookError::NonAlignedDimensions);
  if (mipCount == 0 || mipCount > fullMipChainLength(width, height)) {
    return ResultT::Err(TextureCookError::InvalidMipCount);
  }
  if (static_cast<std::uint64_t>(blockByteCount) !=
      textureMipChainByteCount(width, height, TextureDataLayout::Bc7, mipCount)) {
    return ResultT::Err(TextureCookError::BlockDataSizeMismatch);
  }

  return cookTextureInternal(blockBytes, blockByteCount, width, height, mipCount, 4, colorSpace,
                             TextureDataLayout::Bc7, normalizedLogicalPath, assetGuid, artifactOutputPath,
                             metadataOutputPath);
}

atlantis::Result<std::monostate, TextureCookError> cookTextureRgba8WithMips(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace,
    const std::string& logicalPathInput, const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;

  const auto normalizedResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedResult.isErr()) return ResultT::Err(TextureCookError::LogicalPathInvalid);
  if (width == 0 || height == 0) return ResultT::Err(TextureCookError::ZeroDimension);
  if (width > kMaxTextureDimension || height > kMaxTextureDimension) {
    return ResultT::Err(TextureCookError::DimensionExceedsMaximum);
  }
  if (mipCount == 0 || mipCount > fullMipChainLength(width, height)) {
    return ResultT::Err(TextureCookError::InvalidMipCount);
  }
  const std::uint64_t expectedBytes = textureMipChainByteCount(width, height, TextureDataLayout::Rgba8, mipCount);
  if (expectedBytes > static_cast<std::uint64_t>(std::numeric_limits<std::uint32_t>::max())) {
    return ResultT::Err(TextureCookError::SourceOverflow);
  }
  if (static_cast<std::uint64_t>(pixelByteCount) != expectedBytes) {
    return ResultT::Err(TextureCookError::BlockDataSizeMismatch);
  }
  return cookTextureInternal(pixelBytes, pixelByteCount, width, height, mipCount, channelsInFile, colorSpace,
                             TextureDataLayout::Rgba8, normalizedResult.value(), assetGuid, artifactOutputPath,
                             metadataOutputPath);
}

atlantis::Result<std::monostate, TextureCookError> cookTextureAstc4x4(
    const std::uint8_t* blockBytes, std::size_t blockByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, TextureColorSpace colorSpace, const std::string& logicalPathInput,
    const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;

  const auto normalizedResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedResult.isErr()) return ResultT::Err(TextureCookError::LogicalPathInvalid);
  if (width == 0 || height == 0) return ResultT::Err(TextureCookError::ZeroDimension);
  if (width > kMaxTextureDimension || height > kMaxTextureDimension) {
    return ResultT::Err(TextureCookError::DimensionExceedsMaximum);
  }
  if (width % 4 != 0 || height % 4 != 0) return ResultT::Err(TextureCookError::NonAlignedDimensions);
  if (mipCount == 0 || mipCount > fullMipChainLength(width, height)) {
    return ResultT::Err(TextureCookError::InvalidMipCount);
  }
  if (static_cast<std::uint64_t>(blockByteCount) !=
      textureMipChainByteCount(width, height, TextureDataLayout::Astc4x4, mipCount)) {
    return ResultT::Err(TextureCookError::BlockDataSizeMismatch);
  }
  return cookTextureInternal(blockBytes, blockByteCount, width, height, mipCount, 4, colorSpace,
                             TextureDataLayout::Astc4x4, normalizedResult.value(), assetGuid, artifactOutputPath,
                             metadataOutputPath);
}

atlantis::Result<std::monostate, TextureCookError> cookTextureArray(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t arrayLayers, std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace,
    TextureDataLayout layout, const std::string& logicalPathInput, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;

  const auto normalizedResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedResult.isErr()) return ResultT::Err(TextureCookError::LogicalPathInvalid);
  if (width == 0 || height == 0) return ResultT::Err(TextureCookError::ZeroDimension);
  if (width > kMaxTextureDimension || height > kMaxTextureDimension) {
    return ResultT::Err(TextureCookError::DimensionExceedsMaximum);
  }
  if (arrayLayers == 0 || arrayLayers > kMaxTextureArrayLayers) {
    return ResultT::Err(TextureCookError::InvalidArrayLayerCount);
  }
  if (layout == TextureDataLayout::LookLutRgba16Float) {
    return ResultT::Err(TextureCookError::InvalidLookLut);
  }
  if ((layout == TextureDataLayout::Bc7 || layout == TextureDataLayout::Astc4x4) &&
      (width % 4 != 0 || height % 4 != 0)) {
    return ResultT::Err(TextureCookError::NonAlignedDimensions);
  }
  if (mipCount == 0 || mipCount > fullMipChainLength(width, height)) {
    return ResultT::Err(TextureCookError::InvalidMipCount);
  }
  const std::uint64_t perLayerBytes = textureMipChainByteCount(width, height, layout, mipCount);
  if (perLayerBytes > std::numeric_limits<std::uint64_t>::max() / arrayLayers) {
    return ResultT::Err(TextureCookError::SourceOverflow);
  }
  const std::uint64_t expectedBytes = perLayerBytes * arrayLayers;
  if (expectedBytes > static_cast<std::uint64_t>(std::numeric_limits<std::uint32_t>::max())) {
    return ResultT::Err(TextureCookError::SourceOverflow);
  }
  if (static_cast<std::uint64_t>(pixelByteCount) != expectedBytes) {
    return ResultT::Err(TextureCookError::BlockDataSizeMismatch);
  }
  return cookTextureInternal(pixelBytes, pixelByteCount, width, height, mipCount, channelsInFile, colorSpace, layout,
                             normalizedResult.value(), assetGuid, artifactOutputPath, metadataOutputPath, true,
                             arrayLayers);
}

atlantis::Result<std::monostate, TextureCookError> cookTextureInternal(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace, TextureDataLayout layout,
    const std::string& normalizedLogicalPath, const AssetGuid& assetGuid, const fs::path& artifactOutputPath,
    const fs::path& metadataOutputPath, bool isArray, std::uint32_t arrayLayers) {
  using ResultT = atlantis::Result<std::monostate, TextureCookError>;
  ATLANTIS_CHECK_MSG(assetGuid != AssetGuid{}, "cookTexture(): the asset GUID must not be nil");

  const AssetId assetId = assetKey(assetGuid);
  const std::vector<std::byte> artifactBytes =
      isArray ? encodeTextureArrayArtifact(width, height, arrayLayers, colorSpace, layout, mipCount, pixelBytes,
                                           pixelByteCount)
              : encodeTextureArtifact(width, height, colorSpace, layout, mipCount, pixelBytes, pixelByteCount);

  TextureMetadata metadata;
  metadata.assetGuid = assetGuid;
  metadata.assetId = assetId;
  metadata.sourceLogicalPath = normalizedLogicalPath;
  metadata.width = width;
  metadata.height = height;
  metadata.format = colorSpace;
  metadata.layout = layout;
  metadata.mipCount = mipCount;
  metadata.channelsInFile = channelsInFile;
  metadata.isArray = isArray;
  metadata.arrayLayers = isArray ? arrayLayers : 1;
  const std::string metadataText = serializeTextureMetadata(metadata);

  if (!writeBytesAtomically(artifactOutputPath, reinterpret_cast<const char*>(artifactBytes.data()),
                             artifactBytes.size())) {
    return ResultT::Err(TextureCookError::AtomicWriteFailed);
  }
  if (!writeTextAtomically(metadataOutputPath, metadataText)) {
    return ResultT::Err(TextureCookError::AtomicWriteFailed);
  }

  return ResultT::Ok(std::monostate{});
}

namespace {

std::string_view takeCubeToken(std::string_view& line) {
  const auto first = line.find_first_not_of(" \t\r");
  if (first == std::string_view::npos) {
    line = {};
    return {};
  }
  line.remove_prefix(first);
  const auto end = line.find_first_of(" \t\r");
  const auto token = line.substr(0, end);
  line.remove_prefix(token.size());
  return token;
}

bool readCubeValue(std::string_view token, float& value) {
  if (token.starts_with('+')) token.remove_prefix(1);
  if (token.empty()) return false;
  const auto [end, error] = std::from_chars(token.data(), token.data() + token.size(), value);
  return error == std::errc{} && end == token.data() + token.size() &&
         std::isfinite(value) && value >= 0.0F && value <= 1.0F;
}

bool readCubeTriple(std::string_view first, std::string_view rest, std::array<float, 3>& value) {
  return readCubeValue(first, value[0]) &&
         readCubeValue(takeCubeToken(rest), value[1]) &&
         readCubeValue(takeCubeToken(rest), value[2]) && takeCubeToken(rest).empty();
}

}  // namespace

Result<std::monostate, TextureCookError> cookLookLut(
    std::string_view source, const std::string& logicalPath, const AssetGuid& assetGuid,
    const fs::path& artifactOutputPath, const fs::path& metadataOutputPath) {
  using R = Result<std::monostate, TextureCookError>;
  const auto normalized = normalizeLogicalPath(logicalPath);
  if (normalized.isErr()) return R::Err(TextureCookError::LogicalPathInvalid);
  constexpr auto bad = TextureCookError::InvalidLookLut;
  constexpr std::size_t size = kLookLutSize;
  constexpr std::size_t sampleCount = size * size * size;
  std::vector<std::uint8_t> atlas(sampleCount * 8U);
  std::size_t count = 0;
  bool hasSize = false;
  bool hasTitle = false;
  bool hasMin = false;
  bool hasMax = false;
  while (!source.empty()) {
    const auto newline = source.find('\n');
    auto line = source.substr(0, newline);
    source.remove_prefix(newline == std::string_view::npos ? source.size() : newline + 1);
    line = line.substr(0, line.find('#'));
    const auto first = takeCubeToken(line);
    if (first.empty()) continue;
    if (count == 0 && first == "TITLE" && !hasTitle) {
      const auto begin = line.find_first_not_of(" \t\r");
      const auto end = line.find_last_not_of(" \t\r");
      if (begin == std::string_view::npos || begin == end || line[begin] != '"' || line[end] != '"' ||
          line.find('"', begin + 1) != end) return R::Err(bad);
      hasTitle = true;
      continue;
    }
    if (count == 0 && first == "LUT_3D_SIZE" && !hasSize) {
      if (takeCubeToken(line) != "33" || !takeCubeToken(line).empty()) return R::Err(bad);
      hasSize = true;
      continue;
    }
    if (count == 0 && (first == "DOMAIN_MIN" || first == "DOMAIN_MAX")) {
      const bool minimum = first == "DOMAIN_MIN";
      auto& seen = minimum ? hasMin : hasMax;
      const float bound = minimum ? 0.0F : 1.0F;
      std::array<float, 3> domain{};
      const auto token = takeCubeToken(line);
      if (seen || !readCubeTriple(token, line, domain) || domain != std::array{bound, bound, bound}) {
        return R::Err(bad);
      }
      seen = true;
      continue;
    }
    std::array<float, 3> sample{};
    if (!hasSize || count == sampleCount || !readCubeTriple(first, line, sample)) return R::Err(bad);
    const auto r = count % size;
    const auto g = (count / size) % size;
    const auto b = count / (size * size);
    std::size_t offset = 8U * (g * kLookLutAtlasWidth + b * size + r);
    for (float channel : {sample[0], sample[1], sample[2], 1.0F}) {
      const auto half = detail::floatToBinary16(channel == 0.0F ? 0.0F : channel);
      atlas[offset++] = static_cast<std::uint8_t>(half);
      atlas[offset++] = static_cast<std::uint8_t>(half >> 8U);
    }
    ++count;
  }
  if (count != sampleCount) return R::Err(bad);
  return cookTextureInternal(atlas.data(), atlas.size(), kLookLutAtlasWidth, kLookLutSize, 1, 3,
                             TextureColorSpace::Unorm, TextureDataLayout::LookLutRgba16Float,
                             normalized.value(), assetGuid, artifactOutputPath, metadataOutputPath);
}

}  // namespace atlantis::asset_system
