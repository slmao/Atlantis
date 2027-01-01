#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

#include "cornell_scene.h"

namespace atlantis::gi_reference {

inline constexpr std::string_view kCaptureSchema = "atlantis.gi_capture/1";
inline constexpr std::string_view kSemanticDiffuseIndirect = "diffuse_indirect_outgoing";
inline constexpr std::string_view kSemanticSurfelWeighted = "surfel_weighted_contribution";
inline constexpr std::string_view kSemanticDirect = "direct_outgoing";
inline constexpr std::string_view kSemanticDepth = "linear_view_depth_m";
inline constexpr std::string_view kSemanticNormal = "world_normal";
inline constexpr std::string_view kSemanticSurfaceId = "surface_id";
inline constexpr std::string_view kSemanticMask = "pixel_mask";
inline constexpr std::string_view kSemanticWorldWeight = "world_probe_weight";
inline constexpr std::string_view kSemanticSurfelWeight = "surfel_weight";

// mask.u8.bin bit definitions (ADR 0401 D2). Primary mask M = (bit0 & bit2) && !bit1.
inline constexpr std::uint8_t kMaskSolidHit = 1U << 0U;
inline constexpr std::uint8_t kMaskEmitter = 1U << 1U;
inline constexpr std::uint8_t kMaskValidReceiver = 1U << 2U;

[[nodiscard]] constexpr bool isPrimaryScoredMask(std::uint8_t m) noexcept {
  return (m & kMaskSolidHit) != 0U && (m & kMaskValidReceiver) != 0U && (m & kMaskEmitter) == 0U;
}

// Deterministic 64-bit FNV-1a hasher (canonical little-endian byte order, -0.0 normalized to +0.0).
class Fnv1a64 {
 public:
  void updateBytes(const void* data, std::size_t size) noexcept;
  void updateString(std::string_view s) noexcept;
  void updateUint32(std::uint32_t v) noexcept;
  void updateInt32(std::int32_t v) noexcept;
  void updateUint64(std::uint64_t v) noexcept;
  void updateFloat(float v) noexcept;
  void updateDouble(double v) noexcept;
  [[nodiscard]] std::uint64_t finish() const noexcept { return hash_; }
  [[nodiscard]] std::string finishHex() const;

 private:
  std::uint64_t hash_ = 14695981039346656037ULL;
};

[[nodiscard]] std::string fnv1a64HexBytes(const void* data, std::size_t size);
[[nodiscard]] std::string computeCornellGeometryDigest(const atlantis::diffuse_gi_oracle::CornellScene& scene,
                                                       double partitionThickness);

struct CaptureDirectionalLightMeta {
  std::array<double, 3> direction{};
  std::array<double, 3> color{};
  double intensity = 0.0;
};

struct CapturePointLightMeta {
  std::array<double, 3> position{};
  double range = 0.0;
  std::array<double, 3> color{};
  double intensity = 0.0;
};

struct CaptureAreaLightMeta {
  std::array<double, 3> center{};
  std::array<double, 3> u{};
  std::array<double, 3> v{};
  std::array<double, 3> normal{};
  double halfU = 0.0;
  double halfV = 0.0;
  std::array<double, 3> radiance{};
  double range = 1024.0;
  bool twoSided = false;
};

struct CaptureInputIdentity {
  std::string caseName;
  std::string cameraName;
  int width = 0;
  int height = 0;
  std::array<float, 16> viewMatrix{};
  std::array<float, 16> projectionMatrix{};
  double nearZ = 0.05;
  double farZ = 30.0;
  std::string units = "meters";
  std::string pixelCenter = "top_left_half_pixel";
  std::string colorSpace = "linear_rgb";
  std::string channelLayout = "rgb_interleaved_f32_le";
  std::string materialPolicy = "canonical_lambert_v1";
  std::string normalPolicy = "analytic_plane_normal";
  std::string integratorModel = "single_bounce_diffuse_black_sky_v1";
  std::string directLightPolicy = "cornell_rect_area_v1";
  std::string geometryDigest;
  double lightScale = 1.0;
  double partitionThickness = 0.0;
  std::vector<CaptureAreaLightMeta> areaLights;
  std::vector<CaptureDirectionalLightMeta> directionalLights;
  std::vector<CapturePointLightMeta> pointLights;
};

[[nodiscard]] std::string computeInputId(const CaptureInputIdentity& id);

struct CaptureFileEntry {
  std::string name;
  std::string dtype;     // "f32", "i32", "u8"
  int channels = 0;
  std::uint64_t bytes = 0;
  std::string fnv1a64;
  std::string semantic;
  bool complete = true;
};

struct CaptureGenerationMeta {
  std::string kind;  // "ref", "gpu", "alignment"
  std::string gitSha = "unknown";
  std::string buildConfig = "unknown";
  std::string platform = "unknown";
  std::string compiler = "unknown";
  std::string backend;
  std::string directMode;
  std::string diagnosticsReplay;
  std::uint32_t seed = 0;
  int spp = 0;
  std::string gpuName;
  std::string driverInfo;
  std::string variant;
  int frame = 0;
  int totalFrames = 0;
  std::string resetPolicy = "fresh_empty_history";
  std::string diffuseGiMode;
  bool useSurfaceCache = false;
  std::uint32_t romaResolution = 0;
  std::array<std::uint32_t, 3> probeDims{};
  float probeSpacing = 0.0f;
  std::array<float, 3> volumeHalfExtents{};
  std::array<float, 3> voxelSizeXyz{};
  std::uint32_t staggeredStride = 0;
  float multiBounceBeta = 0.0f;
  std::uint32_t traceMode = 0;
  bool surfelEnabled = false;
  bool screenProbeEnabled = false;
  bool surfelCosineSupplement = false;
  std::uint32_t surfelCapacity = 0;
  std::uint32_t activeSurfels = 0;
  std::uint32_t surfelOverflow = 0;
  bool fallbackOrDowngrade = false;
  std::string lightSequence = "static";
  std::string lightShadowPairing = "exact_triangle_shadows";
  std::optional<float> constantFieldOverride;
  std::string primarySemantic = std::string(kSemanticDiffuseIndirect);
};

struct AlignmentMismatchSample {
  int x = 0;
  int y = 0;
  std::int32_t refId = -1;
  std::int32_t gpuId = -1;
};

struct AlignmentDiffReport {
  std::uint64_t totalPixels = 0;
  std::uint64_t fullMismatchCount = 0;
  std::uint64_t boundaryPixels = 0;
  std::uint64_t interiorPixels = 0;
  std::uint64_t interiorMismatchCount = 0;
  double interiorMatchRate = 0.0;
  std::vector<AlignmentMismatchSample> firstMismatches;
};

struct CaptureManifest {
  std::string schema = std::string(kCaptureSchema);
  std::string inputId;
  CaptureInputIdentity input;
  CaptureGenerationMeta generation;
  std::vector<CaptureFileEntry> files;
  std::optional<AlignmentDiffReport> alignment;
};

struct RegionIds {
  int redWallId = -1;
  int greenWallId = -1;
  int ceilingId = -1;
  int floorId = -1;
  int backWallId = -1;
  int tallBoxRedFacingId = -1;
  int tallBoxGreenFacingId = -1;
  int shortBoxGreenFacingId = -1;
};

[[nodiscard]] bool writeFloat32Array(const std::filesystem::path& path, std::span<const float> data,
                                     CaptureFileEntry& outEntry, std::string_view semantic, int channels,
                                     std::string& outError);
[[nodiscard]] bool writeInt32Array(const std::filesystem::path& path, std::span<const std::int32_t> data,
                                   CaptureFileEntry& outEntry, std::string_view semantic, std::string& outError);
[[nodiscard]] bool writeUint8Array(const std::filesystem::path& path, std::span<const std::uint8_t> data,
                                   CaptureFileEntry& outEntry, std::string_view semantic, std::string& outError);

[[nodiscard]] bool readFloat32Array(const std::filesystem::path& path, std::size_t expectedCount,
                                    std::vector<float>& outData, std::string& outError);
[[nodiscard]] bool readInt32Array(const std::filesystem::path& path, std::size_t expectedCount,
                                  std::vector<std::int32_t>& outData, std::string& outError);
[[nodiscard]] bool readUint8Array(const std::filesystem::path& path, std::size_t expectedCount,
                                  std::vector<std::uint8_t>& outData, std::string& outError);

// Computes 1-pixel 8-neighbor ID boundary band and interior match rate (ADR 0401 D3 / A-02).
[[nodiscard]] AlignmentDiffReport computeAlignmentDiff(std::span<const std::int32_t> refIds,
                                                       std::span<const std::int32_t> gpuIds, int width, int height);

[[nodiscard]] std::string formatManifestJson(const CaptureManifest& manifest,
                                             const std::optional<RegionIds>& regions = std::nullopt);
[[nodiscard]] bool writeManifestAtomic(const std::filesystem::path& dir, const CaptureManifest& manifest,
                                       std::string& outError,
                                       const std::optional<RegionIds>& regions = std::nullopt);

// Removes any existing manifest.json in targetDir so an early failure cannot leave stale data valid.
void invalidateManifestIfExists(const std::filesystem::path& targetDir) noexcept;

// Atomic leaf-bundle staging helper (ADR 0404 D2 / P1-9): writes into a sibling staging dir and swaps
// into targetDir only on commit(); aborts remove staging and invalidate any stale target manifest.json.
class StagedBundleDir {
 public:
  StagedBundleDir() = default;
  ~StagedBundleDir();
  StagedBundleDir(const StagedBundleDir&) = delete;
  StagedBundleDir& operator=(const StagedBundleDir&) = delete;

  [[nodiscard]] bool begin(const std::filesystem::path& targetDir, std::string& outError);
  [[nodiscard]] const std::filesystem::path& stagingPath() const noexcept { return stagingDir_; }
  [[nodiscard]] bool commit(std::string& outError);

 private:
  std::filesystem::path targetDir_;
  std::filesystem::path stagingDir_;
  bool active_ = false;
  bool committed_ = false;
};

// Build-environment provenance helpers (compile-time macros, zero runtime external dependencies).
[[nodiscard]] std::string detectBuildConfig() noexcept;
[[nodiscard]] std::string detectPlatform() noexcept;
[[nodiscard]] std::string detectCompiler() noexcept;

// Canonical Cornell CaptureInputIdentity shared identically between CPU reference and GPU capture.
[[nodiscard]] CaptureInputIdentity makeCornellInputIdentity(const atlantis::diffuse_gi_oracle::CornellScene& scene,
                                                            std::string_view caseName, std::string_view cameraName,
                                                            const atlantis::diffuse_gi_oracle::CornellCamera& cam,
                                                            int width, int height, double lightScale,
                                                            double partitionThickness);
[[nodiscard]] RegionIds extractCornellRegionIds(const atlantis::diffuse_gi_oracle::CornellScene& scene) noexcept;

}  // namespace atlantis::gi_reference
