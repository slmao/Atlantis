#pragma once

#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/result.h>
#include <atlantis/runtime/vfx_host.h>

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <span>
#include <string_view>
#include <vector>

namespace atlantis::runtime {

// Executable-private binary preview texture sidecar (`<avfxPath>.textures`, Spec 0318 R1-R2 / ADR 0352).
// Compiled into `atlantis_runtime` and `atlantis_runtime_tests` only — never added to `atlantis_runtime_host`.
inline constexpr std::uint32_t kVfxPreviewTextureSidecarVersion = 1U;
inline constexpr std::uint32_t kVfxPreviewTextureMaxEntries = 63U;
inline constexpr std::uint32_t kVfxPreviewTextureFlagNearest = 1U;

enum class VfxPreviewTextureError : std::uint8_t {
  IoFailed = 0,
  TooSmall,
  BadMagic,
  UnsupportedVersion,
  TooManyEntries,
  InvalidSlot,
  DuplicateSlot,
  InvalidDimensions,
  InvalidFlags,
  TruncatedData,
  TrailingData,
  UploadFailed,
};

[[nodiscard]] std::string_view toString(VfxPreviewTextureError error) noexcept;

struct VfxPreviewTextureEntry {
  std::uint32_t logicalSlot = 0U;
  std::uint32_t width = 0U;
  std::uint32_t height = 0U;
  bool nearestFilter = false;
  std::vector<std::uint8_t> rgbaPixels;
};

[[nodiscard]] std::filesystem::path vfxPreviewTextureSidecarPath(const std::filesystem::path& avfxPath);

[[nodiscard]] atlantis::Result<std::vector<VfxPreviewTextureEntry>, VfxPreviewTextureError>
parseVfxPreviewTextureSidecar(std::span<const std::byte> bytes);

// If `<avfxPath>.textures` exists, parses and uploads all RGBA8 textures into `host`,
// rebinds matching `program.emitters[i].textureSlotIndex` fields to live generational handles,
// and writes the uploaded handles to `outUploadedHandles`. Rolls back all uploaded handles on error.
// If `<avfxPath>.textures` does not exist, succeeds with 0 uploaded handles.
[[nodiscard]] atlantis::Result<std::size_t, VfxPreviewTextureError> uploadAndRebindPreviewTextures(
    VfxHost& host, const std::filesystem::path& avfxPath, asset_system::VfxProgram& program,
    std::vector<std::uint32_t>& outUploadedHandles);

void releasePreviewTextures(VfxHost& host, std::vector<std::uint32_t>& handles,
                            rhi::Device* device = nullptr) noexcept;

}  // namespace atlantis::runtime
