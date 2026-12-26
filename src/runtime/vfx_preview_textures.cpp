#include "vfx_preview_textures.h"

#include <array>
#include <cstring>
#include <fstream>
#include <limits>

namespace atlantis::runtime {

namespace {

constexpr std::array<std::uint8_t, 8U> kSidecarMagic = {'A', 'T', 'L', 'V', 'F', 'X', 'T', '\0'};
constexpr std::size_t kHeaderBytes = 16U;
constexpr std::size_t kEntryHeaderBytes = 16U;
constexpr std::uint64_t kMaxSidecarFileBytes = 256ULL * 1024ULL * 1024ULL;

[[nodiscard]] std::uint32_t readU32Le(std::span<const std::byte> bytes, std::size_t offset) noexcept {
  const auto b0 = std::to_integer<std::uint32_t>(bytes[offset]);
  const auto b1 = std::to_integer<std::uint32_t>(bytes[offset + 1U]);
  const auto b2 = std::to_integer<std::uint32_t>(bytes[offset + 2U]);
  const auto b3 = std::to_integer<std::uint32_t>(bytes[offset + 3U]);
  return b0 | (b1 << 8U) | (b2 << 16U) | (b3 << 24U);
}

}  // namespace

std::string_view toString(VfxPreviewTextureError error) noexcept {
  switch (error) {
    case VfxPreviewTextureError::IoFailed:
      return "IoFailed";
    case VfxPreviewTextureError::TooSmall:
      return "TooSmall";
    case VfxPreviewTextureError::BadMagic:
      return "BadMagic";
    case VfxPreviewTextureError::UnsupportedVersion:
      return "UnsupportedVersion";
    case VfxPreviewTextureError::TooManyEntries:
      return "TooManyEntries";
    case VfxPreviewTextureError::InvalidSlot:
      return "InvalidSlot";
    case VfxPreviewTextureError::DuplicateSlot:
      return "DuplicateSlot";
    case VfxPreviewTextureError::InvalidDimensions:
      return "InvalidDimensions";
    case VfxPreviewTextureError::InvalidFlags:
      return "InvalidFlags";
    case VfxPreviewTextureError::TruncatedData:
      return "TruncatedData";
    case VfxPreviewTextureError::TrailingData:
      return "TrailingData";
    case VfxPreviewTextureError::UploadFailed:
      return "UploadFailed";
  }
  return "Unknown";
}

std::filesystem::path vfxPreviewTextureSidecarPath(const std::filesystem::path& avfxPath) {
  std::filesystem::path sidecar = avfxPath;
  sidecar += ".textures";
  return sidecar;
}

atlantis::Result<std::vector<VfxPreviewTextureEntry>, VfxPreviewTextureError> parseVfxPreviewTextureSidecar(
    std::span<const std::byte> bytes) {
  using ParseResult = atlantis::Result<std::vector<VfxPreviewTextureEntry>, VfxPreviewTextureError>;
  if (bytes.size() < kHeaderBytes) {
    return ParseResult::Err(VfxPreviewTextureError::TooSmall);
  }
  for (std::size_t i = 0U; i < kSidecarMagic.size(); ++i) {
    if (std::to_integer<std::uint8_t>(bytes[i]) != kSidecarMagic[i]) {
      return ParseResult::Err(VfxPreviewTextureError::BadMagic);
    }
  }
  const std::uint32_t version = readU32Le(bytes, 8U);
  if (version != kVfxPreviewTextureSidecarVersion) {
    return ParseResult::Err(VfxPreviewTextureError::UnsupportedVersion);
  }
  const std::uint32_t entryCount = readU32Le(bytes, 12U);
  if (entryCount > kVfxPreviewTextureMaxEntries) {
    return ParseResult::Err(VfxPreviewTextureError::TooManyEntries);
  }

  std::vector<VfxPreviewTextureEntry> entries;
  entries.reserve(entryCount);
  std::array<bool, kVfxPreviewTextureMaxEntries + 1U> seenSlots{};
  std::size_t offset = kHeaderBytes;

  for (std::uint32_t i = 0U; i < entryCount; ++i) {
    if (bytes.size() - offset < kEntryHeaderBytes) {
      return ParseResult::Err(VfxPreviewTextureError::TruncatedData);
    }
    const std::uint32_t logicalSlot = readU32Le(bytes, offset);
    const std::uint32_t width = readU32Le(bytes, offset + 4U);
    const std::uint32_t height = readU32Le(bytes, offset + 8U);
    const std::uint32_t flags = readU32Le(bytes, offset + 12U);
    offset += kEntryHeaderBytes;

    if (logicalSlot == 0U || logicalSlot > kVfxPreviewTextureMaxEntries) {
      return ParseResult::Err(VfxPreviewTextureError::InvalidSlot);
    }
    if (seenSlots[logicalSlot]) {
      return ParseResult::Err(VfxPreviewTextureError::DuplicateSlot);
    }
    seenSlots[logicalSlot] = true;

    if (width == 0U || height == 0U || width > VfxHost::kMaxTextureDim || height > VfxHost::kMaxTextureDim) {
      return ParseResult::Err(VfxPreviewTextureError::InvalidDimensions);
    }
    if ((flags & ~kVfxPreviewTextureFlagNearest) != 0U) {
      return ParseResult::Err(VfxPreviewTextureError::InvalidFlags);
    }

    const std::uint64_t pixelBytes64 =
        static_cast<std::uint64_t>(width) * static_cast<std::uint64_t>(height) * 4ULL;
    const std::uint64_t remaining64 = static_cast<std::uint64_t>(bytes.size() - offset);
    if (pixelBytes64 > remaining64 ||
        pixelBytes64 > static_cast<std::uint64_t>(std::numeric_limits<std::size_t>::max())) {
      return ParseResult::Err(VfxPreviewTextureError::TruncatedData);
    }

    const auto pixelBytes = static_cast<std::size_t>(pixelBytes64);
    VfxPreviewTextureEntry entry{};
    entry.logicalSlot = logicalSlot;
    entry.width = width;
    entry.height = height;
    entry.nearestFilter = (flags & kVfxPreviewTextureFlagNearest) != 0U;
    entry.rgbaPixels.resize(pixelBytes);
    std::memcpy(entry.rgbaPixels.data(), bytes.data() + offset, pixelBytes);
    offset += pixelBytes;
    entries.push_back(std::move(entry));
  }

  if (offset != bytes.size()) {
    return ParseResult::Err(VfxPreviewTextureError::TrailingData);
  }

  return ParseResult::Ok(std::move(entries));
}

atlantis::Result<std::size_t, VfxPreviewTextureError> uploadAndRebindPreviewTextures(
    VfxHost& host, const std::filesystem::path& avfxPath, asset_system::VfxProgram& program,
    std::vector<std::uint32_t>& outUploadedHandles) {
  using UploadResult = atlantis::Result<std::size_t, VfxPreviewTextureError>;
  outUploadedHandles.clear();

  const std::filesystem::path sidecarPath = vfxPreviewTextureSidecarPath(avfxPath);
  std::error_code ec;
  if (!std::filesystem::exists(sidecarPath, ec)) {
    return UploadResult::Ok(0U);
  }
  if (ec || !std::filesystem::is_regular_file(sidecarPath, ec)) {
    return UploadResult::Err(VfxPreviewTextureError::IoFailed);
  }
  const std::uintmax_t fileSize = std::filesystem::file_size(sidecarPath, ec);
  if (ec || fileSize == 0U || fileSize > kMaxSidecarFileBytes) {
    return UploadResult::Err(fileSize == 0U ? VfxPreviewTextureError::TooSmall : VfxPreviewTextureError::IoFailed);
  }

  std::ifstream in(sidecarPath, std::ios::binary);
  if (!in) {
    return UploadResult::Err(VfxPreviewTextureError::IoFailed);
  }
  std::vector<std::byte> sidecarBytes(static_cast<std::size_t>(fileSize));
  if (!in.read(reinterpret_cast<char*>(sidecarBytes.data()), static_cast<std::streamsize>(fileSize))) {
    return UploadResult::Err(VfxPreviewTextureError::IoFailed);
  }

  auto parsed = parseVfxPreviewTextureSidecar(sidecarBytes);
  if (parsed.isErr()) {
    return UploadResult::Err(parsed.error());
  }

  std::array<std::uint32_t, kVfxPreviewTextureMaxEntries + 1U> slotToHandle{};
  std::vector<std::uint32_t> uploaded;
  uploaded.reserve(parsed.value().size());

  for (const auto& entry : parsed.value()) {
    const auto handle = host.registerTextureRgba8(entry.width, entry.height, entry.rgbaPixels, entry.nearestFilter);
    if (!handle.has_value()) {
      releasePreviewTextures(host, uploaded, nullptr);
      return UploadResult::Err(VfxPreviewTextureError::UploadFailed);
    }
    uploaded.push_back(*handle);
    slotToHandle[entry.logicalSlot] = *handle;
  }

  for (auto& emitter : program.emitters) {
    if (emitter.textureSlotIndex > 0U && emitter.textureSlotIndex <= kVfxPreviewTextureMaxEntries &&
        slotToHandle[emitter.textureSlotIndex] != 0U) {
      emitter.textureSlotIndex = slotToHandle[emitter.textureSlotIndex];
    }
  }

  const std::size_t uploadedCount = uploaded.size();
  outUploadedHandles = std::move(uploaded);
  return UploadResult::Ok(uploadedCount);
}

void releasePreviewTextures(VfxHost& host, std::vector<std::uint32_t>& handles, rhi::Device* device) noexcept {
  for (const std::uint32_t h : handles) {
    static_cast<void>(host.releaseTexture(h, device));
  }
  handles.clear();
}

}  // namespace atlantis::runtime
