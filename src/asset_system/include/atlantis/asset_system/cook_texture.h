#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/errors.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <filesystem>
#include <string>
#include <string_view>
#include <variant>

namespace atlantis::asset_system {

// Plan 0016 Section D8: takes ALREADY-DECODED pixel bytes -- this
// function never calls stbi_load() itself, and this module never links
// Stb::Stb at all (the established module-boundary resolution: PNG
// decode lives only in the Tools cooker's own runCookTextureMode(),
// tools/asset_cooker). pixelBytes must point to exactly
// width * height * 4 tightly-packed, row-major RGBA8 bytes (caller
// precondition, matching the artifact's own on-disk contract) --
// channelsInFile is recorded into the metadata sidecar as provenance
// only (Spec 0016 Human Review item 9), never used to reinterpret
// pixelBytes itself, since the caller's own stb_image invocation already
// requested 4 channels regardless of the source file's real channel
// count.
//
// Plan 0016 Section D8, corrected by the Plan's own "Human Review
// Correction -- 2026-08-24": calls normalizeLogicalPath() on
// logicalPathInput exactly like cookStaticMesh() does, returning
// TextureCookError::LogicalPathInvalid on failure -- restoring parity
// with cookStaticMesh()'s own established shape (the original design
// trusted logicalPathInput to already be normalized; that trust is what
// let two different cookTexture() callers silently share one AssetId,
// the exact gap this correction closes). The normalized path, not the
// caller-supplied one, is what the metadata sidecar's own
// sourceLogicalPath records.
// Plan 0047 P7 (ADR-0097 D1/D2): assetGuid is the asset's persistent
// identity, resolved by the caller (the cooker, from the catalog source or
// a cook-manifest --guid=); it must not be nil. The Asset ID written into
// the artifact and sidecar is assetKey(assetGuid); logicalPathInput is
// normalized and recorded as provenance only.
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTexture(
    const std::uint8_t* pixelBytes, std::uint32_t width, std::uint32_t height, std::int32_t channelsInFile,
    TextureColorSpace colorSpace, const std::string& logicalPathInput, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath);

// Spec 0038: the BC7 sibling of cookTexture() above -- takes VERBATIM
// BC7 block bytes (never decoded; the DDS header parse lives only in the
// Tools cooker's own runCookTextureMode(), exactly the same module
// boundary split as stbi_load() above). Spec 0045: blockBytes is a mip
// chain of mipCount levels, level 0 first (1 <= mipCount <=
// fullMipChainLength(), else InvalidMipCount); blockByteCount must equal
// textureMipChainByteCount() exactly, and width/height must be multiples
// of 4 -- both checked here as recoverable TextureCookError rejections
// (NonAlignedDimensions / BlockDataSizeMismatch), never silently padded.
// channelsInFile is recorded as 4 (BC7 is always RGBA) by this entry
// point, not a caller parameter. cookTexture() above always cooks one
// level (no mip is generated, Spec 0045 R6).
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTextureBc7(
    const std::uint8_t* blockBytes, std::size_t blockByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, TextureColorSpace colorSpace, const std::string& logicalPathInput,
    const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath);

// Spec 0329 R2: multi-mip RGBA8 sibling of cookTexture(); pixelBytes holds levels 0..mipCount-1 contiguously.
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTextureRgba8WithMips(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace,
    const std::string& logicalPathInput, const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath);

// Spec 0329 R2: ASTC 4x4 block-compressed texture cooker (.atex schema v5, 16 B/4x4 block, 4-aligned base mip).
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTextureAstc4x4(
    const std::uint8_t* blockBytes, std::size_t blockByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t mipCount, TextureColorSpace colorSpace, const std::string& logicalPathInput,
    const AssetGuid& assetGuid, const std::filesystem::path& artifactOutputPath,
    const std::filesystem::path& metadataOutputPath);

// Spec 0336 R2: Texture2DArray cooker (.atex schema v6, 1..64 slices stored contiguously).
[[nodiscard]] atlantis::Result<std::monostate, TextureCookError> cookTextureArray(
    const std::uint8_t* pixelBytes, std::size_t pixelByteCount, std::uint32_t width, std::uint32_t height,
    std::uint32_t arrayLayers, std::uint32_t mipCount, std::int32_t channelsInFile, TextureColorSpace colorSpace,
    TextureDataLayout layout, const std::string& logicalPathInput, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath);

// Cook the fixed-size, unit-domain display-linear table of Spec 0172.
[[nodiscard]] Result<std::monostate, TextureCookError> cookLookLut(
    std::string_view source, const std::string& logicalPath, const AssetGuid& assetGuid,
    const std::filesystem::path& artifactOutputPath, const std::filesystem::path& metadataOutputPath);

}  // namespace atlantis::asset_system
