#include <atlantis/asset_system/texture_artifact.h>

#include <algorithm>
#include <array>
#include <limits>

namespace atlantis::asset_system {

namespace {

constexpr std::array<char, 8> kMagic = {'A', 'T', 'L', 'T', 'E', 'X', '\0', '\0'};

void appendU32LE(std::vector<std::byte>& out, std::uint32_t value) {
  for (std::size_t i = 0; i < 4; ++i) out.push_back(static_cast<std::byte>((value >> (8 * i)) & 0xFFU));
}

[[nodiscard]] std::uint32_t readU32LE(const std::byte* bytes) {
  std::uint32_t value = 0;
  for (std::size_t i = 0; i < 4; ++i) value |= static_cast<std::uint32_t>(bytes[i]) << (8 * i);
  return value;
}

[[nodiscard]] std::uint32_t colorSpaceToFormatField(TextureColorSpace colorSpace) {
  switch (colorSpace) {
    case TextureColorSpace::Unorm:
      return 0;
    case TextureColorSpace::Srgb:
      return 1;
  }
  return 0;
}

[[nodiscard]] std::uint32_t layoutToDataLayoutField(TextureDataLayout layout) {
  switch (layout) {
    case TextureDataLayout::Rgba8:
      return 0;
    case TextureDataLayout::Bc7:
      return 1;
    case TextureDataLayout::LookLutRgba16Float:
      return 2;
    case TextureDataLayout::Astc4x4:
      return 3;
  }
  return 0;
}

[[nodiscard]] bool isBlock4x4Layout(TextureDataLayout layout) noexcept {
  return layout == TextureDataLayout::Bc7 || layout == TextureDataLayout::Astc4x4;
}

}  // namespace

std::uint64_t bc7BlockByteCount(std::uint32_t width, std::uint32_t height) noexcept {
  const std::uint64_t blocksWide = (static_cast<std::uint64_t>(width) + 3ULL) / 4ULL;
  const std::uint64_t blocksHigh = (static_cast<std::uint64_t>(height) + 3ULL) / 4ULL;
  return blocksWide * blocksHigh * 16ULL;
}

std::uint32_t fullMipChainLength(std::uint32_t width, std::uint32_t height) noexcept {
  if (width == 0 || height == 0) return 0;
  std::uint32_t levels = 0;
  for (std::uint32_t size = std::max(width, height); size != 0; size >>= 1U) ++levels;
  return levels;
}

std::vector<TextureMipLevel> textureMipLevels(std::uint32_t width, std::uint32_t height, TextureDataLayout layout,
                                              std::uint32_t mipCount) {
  std::vector<TextureMipLevel> levels;
  levels.reserve(mipCount);
  std::uint64_t offset = 0;
  for (std::uint32_t i = 0; i < mipCount; ++i) {
    TextureMipLevel level;
    level.width = std::max(1U, width >> i);
    level.height = std::max(1U, height >> i);
    level.offsetBytes = offset;
    level.sizeBytes = isBlock4x4Layout(layout)
                          ? bc7BlockByteCount(level.width, level.height)
                          : static_cast<std::uint64_t>(level.width) * level.height *
                                (layout == TextureDataLayout::LookLutRgba16Float ? 8ULL : 4ULL);
    offset += level.sizeBytes;
    levels.push_back(level);
  }
  return levels;
}

std::uint64_t textureMipChainByteCount(std::uint32_t width, std::uint32_t height, TextureDataLayout layout,
                                       std::uint32_t mipCount) {
  std::uint64_t total = 0;
  for (const TextureMipLevel& level : textureMipLevels(width, height, layout, mipCount)) total += level.sizeBytes;
  return total;
}

std::vector<std::byte> encodeTextureArtifact(std::uint32_t width, std::uint32_t height, TextureColorSpace colorSpace,
                                              TextureDataLayout layout, std::uint32_t mipCount,
                                              const std::uint8_t* pixelBytes, std::size_t pixelByteCount) {
  std::vector<std::byte> out;
  out.reserve(kTextureArtifactHeaderSizeBytes + pixelByteCount);

  for (char c : kMagic) out.push_back(static_cast<std::byte>(c));
  const std::uint32_t schemaVersion =
      layout == TextureDataLayout::LookLutRgba16Float ? kLookLutTextureArtifactSchemaVersion
      : layout == TextureDataLayout::Astc4x4          ? kAstc4x4TextureArtifactSchemaVersion
                                                      : kTextureArtifactSchemaVersion;
  appendU32LE(out, schemaVersion);
  appendU32LE(out, width);
  appendU32LE(out, height);
  appendU32LE(out, colorSpaceToFormatField(colorSpace));
  appendU32LE(out, mipCount);
  appendU32LE(out, static_cast<std::uint32_t>(kTextureArtifactHeaderSizeBytes));
  appendU32LE(out, static_cast<std::uint32_t>(pixelByteCount));
  appendU32LE(out, layoutToDataLayoutField(layout));

  for (std::size_t i = 0; i < pixelByteCount; ++i) out.push_back(static_cast<std::byte>(pixelBytes[i]));

  return out;
}

std::vector<std::byte> encodeTextureArrayArtifact(std::uint32_t width, std::uint32_t height, std::uint32_t arrayLayers,
                                                   TextureColorSpace colorSpace, TextureDataLayout layout,
                                                   std::uint32_t mipCount, const std::uint8_t* pixelBytes,
                                                   std::size_t pixelByteCount) {
  std::vector<std::byte> out;
  out.reserve(kArrayTextureArtifactHeaderSizeBytes + pixelByteCount);

  for (char c : kMagic) out.push_back(static_cast<std::byte>(c));
  appendU32LE(out, kArrayTextureArtifactSchemaVersion);
  appendU32LE(out, width);
  appendU32LE(out, height);
  appendU32LE(out, colorSpaceToFormatField(colorSpace));
  appendU32LE(out, mipCount);
  appendU32LE(out, static_cast<std::uint32_t>(kArrayTextureArtifactHeaderSizeBytes));
  appendU32LE(out, static_cast<std::uint32_t>(pixelByteCount));
  appendU32LE(out, layoutToDataLayoutField(layout));
  appendU32LE(out, arrayLayers);

  for (std::size_t i = 0; i < pixelByteCount; ++i) out.push_back(static_cast<std::byte>(pixelBytes[i]));

  return out;
}

namespace {

struct ValidatedTextureHeader {
  TextureArtifactHeader summary;
  TextureColorSpace colorSpace;
  TextureDataLayout layout;
  std::uint32_t mipCount;
  bool isArray = false;
  std::uint32_t arrayLayers = 1;
  std::uint32_t pixelDataOffset;
  std::uint32_t pixelDataSizeBytes;
};

atlantis::Result<ValidatedTextureHeader, TextureArtifactDecodeError> validateTextureHeader(
    std::span<const std::byte> bytes, std::uint64_t length) {
  using ResultT = atlantis::Result<ValidatedTextureHeader, TextureArtifactDecodeError>;

  if (bytes.size() < kTextureArtifactHeaderSizeBytes) return ResultT::Err(TextureArtifactDecodeError::TruncatedHeader);

  for (std::size_t i = 0; i < kMagic.size(); ++i) {
    if (bytes[i] != static_cast<std::byte>(kMagic[i])) return ResultT::Err(TextureArtifactDecodeError::BadMagic);
  }

  const std::uint32_t schemaVersion = readU32LE(bytes.data() + 8);
  const bool isArray = schemaVersion == kArrayTextureArtifactSchemaVersion;
  if (schemaVersion != kTextureArtifactSchemaVersion && schemaVersion != kLookLutTextureArtifactSchemaVersion &&
      schemaVersion != kAstc4x4TextureArtifactSchemaVersion && !isArray) {
    return ResultT::Err(TextureArtifactDecodeError::UnsupportedSchemaVersion);
  }
  if (isArray && bytes.size() < kArrayTextureArtifactHeaderSizeBytes) {
    return ResultT::Err(TextureArtifactDecodeError::TruncatedHeader);
  }

  const std::uint32_t width = readU32LE(bytes.data() + 12);
  const std::uint32_t height = readU32LE(bytes.data() + 16);
  if (width == 0 || width > kMaxTextureDimension || height == 0 || height > kMaxTextureDimension) {
    return ResultT::Err(TextureArtifactDecodeError::DimensionExceedsMaximum);
  }

  const std::uint32_t formatField = readU32LE(bytes.data() + 20);
  TextureColorSpace colorSpace = TextureColorSpace::Unorm;
  if (formatField == 0) {
    colorSpace = TextureColorSpace::Unorm;
  } else if (formatField == 1) {
    colorSpace = TextureColorSpace::Srgb;
  } else {
    return ResultT::Err(TextureArtifactDecodeError::UnknownFormat);
  }

  // Spec 0045: 1..fullMipChainLength levels (width/height already bounded).
  const std::uint32_t mipCount = readU32LE(bytes.data() + 24);
  if (mipCount == 0 || mipCount > fullMipChainLength(width, height)) {
    return ResultT::Err(TextureArtifactDecodeError::UnsupportedMipCount);
  }

  const std::uint32_t pixelDataOffset = readU32LE(bytes.data() + 28);
  const std::uint32_t pixelDataSizeBytes = readU32LE(bytes.data() + 32);

  const std::uint32_t dataLayoutField = readU32LE(bytes.data() + 36);
  TextureDataLayout layout = TextureDataLayout::Rgba8;
  std::uint32_t arrayLayers = 1;
  if (isArray) {
    arrayLayers = readU32LE(bytes.data() + 40);
    if (arrayLayers == 0 || arrayLayers > kMaxTextureArrayLayers) {
      return ResultT::Err(TextureArtifactDecodeError::UnsupportedArrayLayerCount);
    }
    if (dataLayoutField == 0) {
      layout = TextureDataLayout::Rgba8;
    } else if (dataLayoutField == 1) {
      layout = TextureDataLayout::Bc7;
    } else if (dataLayoutField == 3) {
      layout = TextureDataLayout::Astc4x4;
    } else {
      return ResultT::Err(TextureArtifactDecodeError::UnknownDataLayout);
    }
  } else if (schemaVersion == kLookLutTextureArtifactSchemaVersion) {
    if (dataLayoutField != 2 || width != kLookLutAtlasWidth || height != kLookLutSize ||
        mipCount != 1 || colorSpace != TextureColorSpace::Unorm) {
      return ResultT::Err(TextureArtifactDecodeError::UnknownDataLayout);
    }
    layout = TextureDataLayout::LookLutRgba16Float;
  } else if (schemaVersion == kAstc4x4TextureArtifactSchemaVersion) {
    if (dataLayoutField != 3) {
      return ResultT::Err(TextureArtifactDecodeError::UnknownDataLayout);
    }
    layout = TextureDataLayout::Astc4x4;
  } else if (dataLayoutField == 0) {
    layout = TextureDataLayout::Rgba8;
  } else if (dataLayoutField == 1) {
    layout = TextureDataLayout::Bc7;
  } else {
    return ResultT::Err(TextureArtifactDecodeError::UnknownDataLayout);
  }

  // A 4x4 block-compressed base mip that is not a multiple of 4 cannot have an exact
  // block count -- a recoverable decode rejection, never a silent pad (Spec 0038 / 0329).
  if (isBlock4x4Layout(layout) && (width % 4 != 0 || height % 4 != 0)) {
    return ResultT::Err(TextureArtifactDecodeError::NonAlignedDimensions);
  }

  const auto expectedPixelDataOffset =
      static_cast<std::uint64_t>(isArray ? kArrayTextureArtifactHeaderSizeBytes : kTextureArtifactHeaderSizeBytes);
  const std::uint64_t perLayerBytes = textureMipChainByteCount(width, height, layout, mipCount);
  if (perLayerBytes > std::numeric_limits<std::uint64_t>::max() / arrayLayers) {
    return ResultT::Err(TextureArtifactDecodeError::InconsistentPixelDataSize);
  }
  const std::uint64_t expectedPixelDataSizeBytes = perLayerBytes * arrayLayers;
  if (expectedPixelDataSizeBytes > std::numeric_limits<std::uint32_t>::max()) {
    return ResultT::Err(TextureArtifactDecodeError::InconsistentPixelDataSize);
  }

  if (static_cast<std::uint64_t>(pixelDataOffset) != expectedPixelDataOffset ||
      static_cast<std::uint64_t>(pixelDataSizeBytes) != expectedPixelDataSizeBytes) {
    return ResultT::Err(TextureArtifactDecodeError::InconsistentPixelDataSize);
  }

  const std::uint64_t expectedTotalSize = expectedPixelDataOffset + expectedPixelDataSizeBytes;
  if (length != expectedTotalSize) {
    return ResultT::Err(TextureArtifactDecodeError::InconsistentPixelDataSize);
  }

  return ResultT::Ok({{schemaVersion, width, height}, colorSpace, layout, mipCount, isArray, arrayLayers,
                      pixelDataOffset, pixelDataSizeBytes});
}

}  // namespace

Result<TextureContentHeader, TextureArtifactDecodeError> inspectTextureContentHeader(
    std::span<const std::byte> prefix, std::uint64_t length) {
  using R = Result<TextureContentHeader, TextureArtifactDecodeError>;
  const auto header = validateTextureHeader(prefix, length);
  if (header.isErr()) return R::Err(header.error());
  const auto& h = header.value();
  return R::Ok({h.summary, h.layout, h.mipCount, h.pixelDataSizeBytes, h.isArray, h.arrayLayers});
}

atlantis::Result<TextureArtifactHeader, TextureArtifactDecodeError> peekTextureArtifactHeader(
    const std::vector<std::byte>& bytes) {
  using R = atlantis::Result<TextureArtifactHeader, TextureArtifactDecodeError>;
  const auto header = validateTextureHeader(bytes, bytes.size());
  if (header.isErr()) return R::Err(header.error());
  return R::Ok(header.value().summary);
}

atlantis::Result<DecodedTextureArtifact, TextureArtifactDecodeError> decodeTextureArtifact(
    const std::vector<std::byte>& bytes) {
  using R = atlantis::Result<DecodedTextureArtifact, TextureArtifactDecodeError>;
  const auto header = validateTextureHeader(bytes, bytes.size());
  if (header.isErr()) return R::Err(header.error());
  const auto& h = header.value();
  DecodedTextureArtifact decoded;
  decoded.width = h.summary.width;
  decoded.height = h.summary.height;
  decoded.colorSpace = h.colorSpace;
  decoded.layout = h.layout;
  decoded.mipCount = h.mipCount;
  decoded.isArray = h.isArray;
  decoded.arrayLayers = h.arrayLayers;
  if (h.layout == TextureDataLayout::LookLutRgba16Float) {
    for (std::uint32_t i = 0; i < h.pixelDataSizeBytes; i += 2U) {
      const auto lo = static_cast<std::uint32_t>(bytes[h.pixelDataOffset + i]);
      const auto hi = static_cast<std::uint32_t>(bytes[h.pixelDataOffset + i + 1U]);
      const std::uint32_t sample = lo | (hi << 8U);
      if (sample > 0x3c00U || (i % 8U == 6U && sample != 0x3c00U)) {
        return R::Err(TextureArtifactDecodeError::UnknownDataLayout);
      }
    }
  }
  decoded.pixelBytes.reserve(h.pixelDataSizeBytes);
  for (std::uint32_t i = 0; i < h.pixelDataSizeBytes; ++i) {
    decoded.pixelBytes.push_back(static_cast<std::uint8_t>(bytes[h.pixelDataOffset + i]));
  }

  return R::Ok(std::move(decoded));
}

}  // namespace atlantis::asset_system
