#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <memory>
#include <span>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace atlantis::renderer {

struct DrawItem;
struct RenderPipelineShaderSet;

// Spec 0260 / ADR 0297 D1, extended by Spec 0263 / ADR 0300 & Spec 0290 / ADR 0326: diffuse GI mode switch.
enum class DiffuseGiMode : std::uint8_t {
  Legacy,
  ProbeWorld,
  ProbeHybrid,
  ProbeSurfel,
};

// Spec 0309 / ADR 0343: Hybrid Real-Time Specular GI mode.
enum class SpecularGiMode : std::uint8_t {
  Off = 0,
  Hybrid = 1,
};

// Spec 0338 / ADR 0372 D1: Unified GI quality tiers controlling Surfel, Far Cascade & Specular budgets.
enum class GiQualityTier : std::uint8_t {
  Off = 0,
  Low = 1,
  Medium = 2,
  High = 3,
};

struct GiQualityProfile {
  DiffuseGiMode diffuseMode = DiffuseGiMode::Legacy;
  SpecularGiMode specularMode = SpecularGiMode::Off;
  bool farCascadeEnabled = false;
  std::uint32_t nearProbeStride = 4U;
  std::uint32_t farProbeStride = 8U;
  std::uint32_t surfelMaxCount = 0U;
  std::uint32_t surfelMaxTileEntries = 0U;
  std::uint32_t surfelMaxUpdates = 0U;
  std::uint32_t surfelWarmupUpdates = 0U;
  bool surfelCosineSupplement = false;
  std::uint32_t specularResolutionDivisor = 2U;  // 2 = half-res, 4 = quarter-res
  std::uint32_t specularMaxSsrSteps = 24U;
  float specularMaxRoughness = 0.60f;
  bool specularTwoPassFilter = true;
};

[[nodiscard]] constexpr GiQualityProfile giQualityProfile(GiQualityTier tier) noexcept {
  switch (tier) {
    case GiQualityTier::Off:
      return GiQualityProfile{
          .diffuseMode = DiffuseGiMode::Legacy,
          .specularMode = SpecularGiMode::Off,
          .farCascadeEnabled = false,
          .nearProbeStride = 4U,
          .farProbeStride = 8U,
          .surfelMaxCount = 0U,
          .surfelMaxTileEntries = 0U,
          .surfelMaxUpdates = 0U,
          .surfelWarmupUpdates = 0U,
          .surfelCosineSupplement = false,
          .specularResolutionDivisor = 2U,
          .specularMaxSsrSteps = 24U,
          .specularMaxRoughness = 0.60f,
          .specularTwoPassFilter = true,
      };
    case GiQualityTier::Low:
      return GiQualityProfile{
          .diffuseMode = DiffuseGiMode::ProbeWorld,
          .specularMode = SpecularGiMode::Off,
          .farCascadeEnabled = false,
          .nearProbeStride = 4U,
          .farProbeStride = 8U,
          .surfelMaxCount = 0U,
          .surfelMaxTileEntries = 0U,
          .surfelMaxUpdates = 0U,
          .surfelWarmupUpdates = 0U,
          .surfelCosineSupplement = false,
          .specularResolutionDivisor = 4U,
          .specularMaxSsrSteps = 12U,
          .specularMaxRoughness = 0.50f,
          .specularTwoPassFilter = false,
      };
    case GiQualityTier::Medium:
      return GiQualityProfile{
          .diffuseMode = DiffuseGiMode::ProbeSurfel,
          .specularMode = SpecularGiMode::Hybrid,
          .farCascadeEnabled = true,
          .nearProbeStride = 4U,
          .farProbeStride = 12U,
          .surfelMaxCount = 16384U,
          .surfelMaxTileEntries = 131072U,
          .surfelMaxUpdates = 2048U,
          .surfelWarmupUpdates = 4096U,
          .surfelCosineSupplement = true,
          .specularResolutionDivisor = 4U,
          .specularMaxSsrSteps = 12U,
          .specularMaxRoughness = 0.50f,
          .specularTwoPassFilter = false,
      };
    case GiQualityTier::High:
    default:
      return GiQualityProfile{
          .diffuseMode = DiffuseGiMode::ProbeSurfel,
          .specularMode = SpecularGiMode::Hybrid,
          .farCascadeEnabled = true,
          .nearProbeStride = 4U,
          .farProbeStride = 8U,
          .surfelMaxCount = 32768U,
          .surfelMaxTileEntries = 262144U,
          .surfelMaxUpdates = 4096U,
          .surfelWarmupUpdates = 8160U,
          .surfelCosineSupplement = true,
          .specularResolutionDivisor = 2U,
          .specularMaxSsrSteps = 24U,
          .specularMaxRoughness = 0.60f,
          .specularTwoPassFilter = true,
      };
  }
}

// Spec 0304 R4 / ADR 0339 D3: two-tier dynamic lighting change signal for ProbeWorld / ProbeHybrid / ProbeSurfel.
enum class DiffuseGiLightingChange : std::uint8_t {
  None = 0,
  Continuous = 1,
  Step = 2,
};

struct DiffuseGiLocalLightSample {
  std::array<float, 3> position{};
  float range = 0.0f;
  std::array<float, 3> color{};
  float intensity = 0.0f;
  std::array<float, 3> spotDirection{};
  std::uint32_t packedSpotCones = 0;  // 0 = point light; else (f16(invCosSpan) << 16) | f16(cosOuter)
};

struct DiffuseGiLightingSnapshot {
  bool hasSky = false;
  std::uint64_t environmentRevision = 0;
  std::uint32_t localShadowPointSlot = 0;
  std::uint32_t directionalCount = 0;
  std::array<float, 3> sunDirection{0.0f, -1.0f, 0.0f};
  std::array<float, 3> sunColor{1.0f, 1.0f, 1.0f};
  float sunIntensity = 0.0f;
  std::uint32_t localLightCount = 0;
  std::array<DiffuseGiLocalLightSample, 64> localLights{};
  // Spec 0342 / ADR 0376 D2: local area-light reactivity tracking (count toggle -> Step, edit -> Continuous).
  std::uint32_t areaLightCount = 0;
  std::uint64_t areaLightDigest = 0;
};

[[nodiscard]] DiffuseGiLightingChange classifyDiffuseGiLightingChange(
    const DiffuseGiLightingSnapshot& prev, const DiffuseGiLightingSnapshot& curr) noexcept;

// Spec 0358 / ADR 0392 D1: Closed unified GI visual debug view (0..10) driving Diffuse, Forward & Specular diagnostics.
enum class GiDebugView : std::uint8_t {
  Off = 0,
  DiffuseGiOnly = 1,
  WorldWeight = 2,
  SurfelWeight = 3,
  SurfelGiOnly = 4,
  CascadeCoverage = 5,
  FarFieldSkyVis = 6,
  SurfelBentAo = 7,
  SpecularGiOnly = 8,
  SpecularWeight = 9,
  SpecularHitSource = 10,
};

inline constexpr std::uint32_t kGiDebugViewCount = 11U;
inline constexpr std::uint32_t kWorldProbeDebugShift = 5U;
inline constexpr std::uint32_t kWorldProbeDebugMask = 7U << kWorldProbeDebugShift;

enum class WorldProbeDebugMode : std::uint32_t {
  Final = 0,
  GiOnly = 1,
  WorldWeight = 2,
  ScreenWeight = 3,
  ScreenOnlyGi = 4,
  CascadeCoverage = 5,
  FarFieldSkyVis = 6,
  SurfelBentAo = 7,
};

enum class SpecularGiDebugMode : std::uint32_t {
  Final = 0,
  SpecularGiOnly = 1,
  SpecularWeight = 2,
  HitSource = 3,
};

[[nodiscard]] constexpr WorldProbeDebugMode worldProbeDebugModeFor(GiDebugView view) noexcept {
  const auto raw = static_cast<std::uint32_t>(view);
  return (raw >= 1U && raw <= 7U) ? static_cast<WorldProbeDebugMode>(raw) : WorldProbeDebugMode::Final;
}

[[nodiscard]] constexpr SpecularGiDebugMode specularGiDebugModeFor(GiDebugView view) noexcept {
  switch (view) {
    case GiDebugView::SpecularGiOnly: return SpecularGiDebugMode::SpecularGiOnly;
    case GiDebugView::SpecularWeight: return SpecularGiDebugMode::SpecularWeight;
    case GiDebugView::SpecularHitSource: return SpecularGiDebugMode::HitSource;
    default: return SpecularGiDebugMode::Final;
  }
}

[[nodiscard]] constexpr bool suppressSpecularComposeFor(GiDebugView view) noexcept {
  const auto raw = static_cast<std::uint32_t>(view);
  return raw >= 1U && raw <= 7U;
}

[[nodiscard]] constexpr std::uint32_t forwardDebugBitsFor(GiDebugView view) noexcept {
  switch (view) {
    case GiDebugView::DiffuseGiOnly: return 1U;
    case GiDebugView::WorldWeight: return 2U;
    case GiDebugView::CascadeCoverage: return 5U;
    case GiDebugView::FarFieldSkyVis: return 6U;
    default: return 0U;
  }
}

// False-color [0..1] GI diagnostic views bypass scene EV/Bloom/LUT/grading/fog so high-EV exteriors stay legible.
[[nodiscard]] constexpr bool isFalseColorGiDebugView(GiDebugView view) noexcept {
  switch (view) {
    case GiDebugView::WorldWeight:
    case GiDebugView::SurfelWeight:
    case GiDebugView::CascadeCoverage:
    case GiDebugView::FarFieldSkyVis:
    case GiDebugView::SurfelBentAo:
    case GiDebugView::SpecularWeight:
    case GiDebugView::SpecularHitSource:
      return true;
    default:
      return false;
  }
}

[[nodiscard]] constexpr bool giDebugViewUsesFalseColorBypass(GiDebugView view, bool deferredActive,
                                                             DiffuseGiMode diffuseMode, SpecularGiMode specularMode,
                                                             bool hasForwardSurfaceCache) noexcept {
  if (!isFalseColorGiDebugView(view)) return false;
  if (view == GiDebugView::SpecularWeight || view == GiDebugView::SpecularHitSource) {
    return deferredActive && specularMode != SpecularGiMode::Off;
  }
  if (deferredActive) return diffuseMode != DiffuseGiMode::Legacy;
  return hasForwardSurfaceCache && diffuseMode == DiffuseGiMode::ProbeWorld && forwardDebugBitsFor(view) != 0U;
}

// Spec 0358 / ADR 0392 D2: Read-only per-frame GI telemetry snapshot (zero heap allocations).
struct LiveViewGiStats {
  bool deferredActive = false;
  GiQualityTier qualityTier = GiQualityTier::High;
  DiffuseGiMode diffuseMode = DiffuseGiMode::Legacy;
  SpecularGiMode specularMode = SpecularGiMode::Off;
  GiDebugView debugView = GiDebugView::Off;
  std::uint32_t activeFlags = 0U;  // bit0=surfaceCache, bit1=farCascade, bit2=farField, bit3=surfel, bit4=specular, bit5=forwardProbe
  std::uint64_t diffuseGiVramBytes = 0U;
  std::uint64_t specularGiVramBytes = 0U;
  std::uint32_t nearRomaResolution = 0U;
  std::uint32_t nearSurfaceRecords = 0U;
  std::uint32_t farSurfaceRecords = 0U;
  std::uint32_t farFieldDimX = 0U;
  std::uint32_t farFieldDimZ = 0U;
  std::uint32_t farFieldSlots = 0U;
  std::uint32_t surfelCapacity = 0U;
  std::uint32_t areaLightCount = 0U;
};

// GPU layouts mirrored verbatim in shaders/diffuse_gi/roma_common.slang & deferred_opaque_probe/resolve.slang.
struct RomaAxisGpu {
  std::array<float, 4> uAndDu{};
  std::array<float, 4> vAndDv{};
  std::array<float, 4> wAndDw{};
  std::array<float, 4> centerAndHalf{};
};
static_assert(sizeof(RomaAxisGpu) == 64);

struct RomaRotatePush {
  std::uint32_t resolution = 128;
  std::uint32_t wordsPerColumn = 4;
  std::uint32_t axisMask = 0xFFFFU;
  std::uint32_t flags = 1U;  // bit 0: dualZ (ROMA-2Z), bit 1: dirtyAabbActive (Spec 0339)
  std::array<float, 4> halfExtentsAndPad{0.0f, 0.0f, 0.0f, 0.0f};
  std::array<float, 4> dirtyMinAndPad{0.0f, 0.0f, 0.0f, 0.0f};
  std::array<float, 4> dirtyMaxAndPad{0.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(RomaRotatePush) == 64);

struct CornellRectGpu {
  std::array<float, 4> centerAndHalfU{};
  std::array<float, 4> uAndHalfV{};
  std::array<float, 4> vAndSurfaceId{};
  std::array<float, 4> normalAndFlags{};
  std::array<float, 4> albedoAndPad{};
};
static_assert(sizeof(CornellRectGpu) == 80);

struct WorldProbeSlotGpu {
  std::array<std::array<std::uint32_t, 2>, 36> irradiance{};
  std::array<std::uint32_t, 64> distanceMoments{};
  std::array<float, 4> posAndFlags{};
  std::array<std::uint32_t, 4> state{};
};
static_assert(sizeof(WorldProbeSlotGpu) == 576);

struct WorldProbeParamsGpu {
  std::array<float, 4> gridOriginAndSpacing{};
  std::array<std::uint32_t, 4> gridDimsAndTotal{};
  std::array<float, 4> volumeCenterAndHalf{};
  std::array<std::uint32_t, 4> romaInfo{};
  std::array<float, 4> emitterCenterAndHalfU{};
  std::array<float, 4> emitterUAndHalfV{};
  std::array<float, 4> emitterVAndScale{};
  std::array<float, 4> probeTuning{};
  std::array<float, 4> biasAndTemporal{};
  std::array<std::uint32_t, 4> frameState{};
  std::array<float, 4> volumeHalfExtentsAndBeta{};
  std::array<std::uint32_t, 4> surfaceCacheInfo{};
};
static_assert(sizeof(WorldProbeParamsGpu) == 192);

// Spec 0342 / ADR 0376 D2: 64-byte rectangular Area Light packed in paramsBuffer slots [2..7] (3 per 192 B slot).
// Spec 0352 / ADR 0386 D1: slot [8] stores FarFieldSkyGiHeaderGpu (192 B) guarded by kWorldProbeFlagHasFarField.
inline constexpr std::uint32_t kMaxAreaLights = 16U;
inline constexpr std::uint32_t kProbeParamsBufferSlots = 9U;  // [0]=Near, [1]=Far, [2..7]=AreaLights, [8]=FarField
inline constexpr std::uint32_t kWorldProbeFlagHasFarField = 1U << 4;
inline constexpr std::uint32_t kFarFieldCellsPerSlot = 32U;
inline constexpr std::uint32_t kFarFieldFlagActive = 1U << 0;
inline constexpr std::uint32_t kFarFieldFlagHasSun = 1U << 1;
inline constexpr std::uint32_t kFarFieldFlagBlackSky = 1U << 2;
inline constexpr std::uint32_t kAreaLightFlagTwoSided = 1U << 0;
inline constexpr std::uint32_t kAreaLightFlagAffectDirect = 1U << 1;
inline constexpr std::uint32_t kAreaLightFlagAffectGi = 1U << 2;

struct AreaLightGpu {
  std::array<float, 4> centerAndHalfW{};  // xyz = center, w = halfWidth (> 0)
  std::array<float, 4> rightAndHalfH{};   // xyz = unit right tangent U, w = halfHeight (> 0)
  std::array<float, 4> upAndRange{};      // xyz = unit up tangent V (front N = cross(right, up)), w = range (> 0)
  std::array<float, 4> colorAndFlags{};   // xyz = linear RGB * intensity, w = bit_cast<float>(flags)
};
static_assert(sizeof(AreaLightGpu) == 64);
static_assert(6U * sizeof(WorldProbeParamsGpu) >= kMaxAreaLights * sizeof(AreaLightGpu));

// Spec 0352 / ADR 0386 D1: 192-byte Far-Field Sky Visibility & Macro-Bounce header packed in paramsBuffer[8].
struct FarFieldSkyGiHeaderGpu {
  std::array<float, 4> boundsMinAndInvSpanXZ{};    // {minX, minZ, 1/spanX, 1/spanZ}
  std::array<std::uint32_t, 4> gridDimsAndSlot{};  // {dimX, dimZ, farFieldSlotOffset, flags}
  std::array<float, 4> heightRangeAndCellSize{};   // {minY, maxY, cellSizeX, cellSizeZ}
  std::array<float, 4> sunDirAndIntensity{};       // {toSun.x, toSun.y, toSun.z, sunIntensity}
  std::array<float, 4> sunColorAndBounceScale{};   // {sunR, sunG, sunB, bounceScale}
  std::array<float, 4> skyIrrAndOccStrength{};     // {skyIrrR, skyIrrG, skyIrrB, skyOccStrength}
  std::array<std::array<float, 4>, 6> reserved{};
};
static_assert(sizeof(FarFieldSkyGiHeaderGpu) == sizeof(WorldProbeParamsGpu));

struct FarFieldLightingInput {
  bool hasSun = false;
  std::array<float, 3> toSunDirection{0.0f, 1.0f, 0.0f};
  std::array<float, 3> sunColor{1.0f, 1.0f, 1.0f};
  float sunIntensity = 0.0f;
  std::array<float, 3> skyAmbientIrradiance{0.0f, 0.0f, 0.0f};
  float bounceScale = 0.65f;
  float skyOcclusionStrength = 1.0f;
};

// CPU-built dual-layer elevation + 8-azimuth horizon Far-Field grid uploaded into probeBuffers tail (Spec 0352).
struct FarFieldSkyGiData {
  std::uint32_t dimX = 0;
  std::uint32_t dimZ = 0;
  std::array<float, 2> boundsMinXZ{0.0f, 0.0f};
  std::array<float, 2> boundsMaxXZ{0.0f, 0.0f};
  float minY = 0.0f;
  float maxY = 0.0f;
  std::uint64_t sceneGeneration = 0;
  std::uint64_t uploadRevision = 0;
  std::vector<std::array<std::uint32_t, 4>> cells;  // dimX * dimZ x 16 B (FarFieldCellGpu)

  [[nodiscard]] bool valid() const noexcept {
    return dimX >= 4U && dimZ >= 4U && cells.size() == std::size_t{dimX} * dimZ &&
           boundsMaxXZ[0] > boundsMinXZ[0] && boundsMaxXZ[1] > boundsMinXZ[1];
  }
  [[nodiscard]] std::uint32_t packedSlotCount() const noexcept {
    return valid() ? static_cast<std::uint32_t>((cells.size() + (kFarFieldCellsPerSlot - 1U)) / kFarFieldCellsPerSlot)
                   : 0U;
  }
};

// Spec 0265 / ADR 0302 D2: 16-byte static occupied-voxel surface record paired with 4-byte RGB9E5 lit radiance.
struct SurfaceVoxelStaticGpu {
  std::uint32_t octNormal = 0;
  std::uint32_t albedoAndFlags = 0;
  std::uint32_t emissiveRgb9e5 = 0;
  std::uint32_t packedVoxelCoord = 0;
};
static_assert(sizeof(SurfaceVoxelStaticGpu) == 16);

// Spec 0263 / ADR 0300: 48-byte Screen Probe anchor and 224-byte params buffer.
struct ScreenProbeAnchorGpu {
  std::array<float, 4> worldPosAndDepth{};
  std::array<std::uint32_t, 2> normalAndSurface{};
  std::array<std::uint32_t, 2> irradianceAndConf{};
  std::array<std::uint32_t, 2> lumMoments{};
  std::array<std::uint32_t, 2> ageAndVersion{};
};
static_assert(sizeof(ScreenProbeAnchorGpu) == 48);

struct ScreenProbeParamsGpu {
  std::array<float, 16> viewMatrix{};
  std::array<float, 16> prevViewProj{};
  std::array<float, 4> projection{};
  std::array<float, 4> camWorldPosAndBias{};
  std::array<std::uint32_t, 4> screenAndTiles{};
  std::array<std::uint32_t, 4> rayAndHistory{};
  std::array<float, 4> temporalAndFilter{};
  std::array<float, 4> projectionOffsetAndPad{};
};
static_assert(sizeof(ScreenProbeParamsGpu) == 224);

// Spec 0290 / ADR 0326: Persistent world-space Surfel GI constants and GPU layouts.
inline constexpr std::uint32_t kSurfelMaxCount = 32768U;
inline constexpr std::uint32_t kSurfelMaxUpdates = 8192U;
inline constexpr std::uint32_t kSurfelDefaultUpdates = 4096U;
inline constexpr std::uint32_t kSurfelWarmupUpdates = 8160U;
inline constexpr std::uint32_t kSurfelMaxTileEntries = 262144U;
inline constexpr std::uint32_t kSurfelIndexHeaderUints = 16U;
inline constexpr std::uint32_t kSurfelMetaHeaderUints = 16U;

struct SurfelGpu {
  std::array<float, 4> posAndRadius{};
  std::array<std::uint32_t, 4> geomAndState{};
  std::array<std::uint32_t, 4> irradianceAndStats{};
  std::array<float, 4> originAndPad{};
};
static_assert(sizeof(SurfelGpu) == 64);

struct SurfelParamsGpu {
  std::array<float, 16> viewProj{};
  std::array<float, 16> viewMatrix{};
  std::array<float, 4> projection{};
  std::array<float, 4> camWorldPosAndBias{};
  std::array<std::uint32_t, 4> screenAndTiles{};
  std::array<std::uint32_t, 4> poolAndBudget{};
  std::array<std::uint32_t, 4> frameAndFlags{};
  std::array<float, 4> tuning{};
  std::array<float, 4> projectionOffsetScale{};
  std::array<float, 4> lifecycleAndCoverage{};
};
static_assert(sizeof(SurfelParamsGpu) == 256);

struct SurfelPrefixPush {
  std::uint32_t stage = 0;
};
static_assert(sizeof(SurfelPrefixPush) == 4);

// Spec 0326 / ADR 0360: Dynamic rigid-body Surfel attachment constants, GPU table entry (128 B), and CPU tracker.
inline constexpr std::uint32_t kSurfelMaxDynamicBodies = 255U;
inline constexpr std::uint32_t kSurfelDynamicBodySlots = 256U;  // slot 0 = static sentinel
inline constexpr std::uint32_t kSurfelBodyFlagActive = 1U << 0;
inline constexpr std::uint32_t kSurfelBodyFlagMoved = 1U << 1;
inline constexpr std::uint32_t kSurfelBodyFlagRecycled = 1U << 2;
inline constexpr std::uint32_t kSurfelBodyFlagNewlyPromoted = 1U << 3;
inline constexpr std::uint32_t kSurfelDynamicBodyIdleFrames = 120U;
inline constexpr float kSurfelDynamicBodyTeleportMeters = 4.0f;

struct SurfelDynamicBodyGpu {
  std::array<float, 4> deltaRow0{};
  std::array<float, 4> deltaRow1{};
  std::array<float, 4> deltaRow2{};
  std::array<float, 4> worldToLocalRow0{};
  std::array<float, 4> worldToLocalRow1{};
  std::array<float, 4> worldToLocalRow2{};
  std::array<float, 4> localBoundsMinAndFlags{};
  std::array<float, 4> localBoundsMaxAndMoveMag{};
};
static_assert(sizeof(SurfelDynamicBodyGpu) == 128);

struct SurfelDynamicBodyInput {
  std::uint64_t bodyId = 0;
  std::array<float, 16> objectToWorld{};
  std::array<float, 3> localMin{-0.5f, -0.5f, -0.5f};
  std::array<float, 3> localMax{0.5f, 0.5f, 0.5f};
};

struct SurfelDynamicBodyUpdateResult {
  std::uint32_t maxActiveSlot = 0;
  bool hasNewlyPromoted = false;
  bool bufferDirty = false;
  std::uint32_t uploadSlotCount = 0;
};

class SurfelDynamicBodyTracker {
 public:
  void reset() noexcept;

  [[nodiscard]] SurfelDynamicBodyUpdateResult update(std::span<const SurfelDynamicBodyInput> inputs,
                                                     const std::array<float, 3>& nearCenter,
                                                     const std::array<float, 3>& nearHalfExtents,
                                                     std::uint64_t sceneGeneration);

  [[nodiscard]] std::span<const SurfelDynamicBodyGpu> table() const noexcept {
    return gpuTable_;
  }
  [[nodiscard]] std::uint32_t slotForBody(std::uint64_t bodyId) const noexcept;

 private:
  struct PrevEntry {
    std::array<float, 16> objectToWorld{};
    std::uint64_t lastSeenTick = 0;
  };
  struct SlotState {
    std::uint64_t bodyId = 0;
    std::uint64_t lastSeenTick = 0;
    std::uint32_t idleFrames = 0;
    bool recycledThisFrame = false;
  };

  std::unordered_map<std::uint64_t, PrevEntry> prevTransforms_;
  std::unordered_map<std::uint64_t, std::uint32_t> bodyToSlot_;
  std::vector<SlotState> slots_;
  std::vector<SurfelDynamicBodyGpu> gpuTable_;
  std::uint64_t lastSceneGeneration_ = 0;
  std::uint64_t tick_ = 0;
  std::uint32_t prevMaxActiveSlot_ = 0;
};

struct WorldProbeGridConfig {
  std::array<std::uint32_t, 3> gridDims{11, 11, 11};
  std::array<float, 3> gridOrigin{-2.5f, -2.5f, -2.5f};
  float spacing = 0.5f;
  std::array<float, 3> volumeCenter{0.0f, 0.0f, 0.0f};
  float volumeHalfExtent = 3.0f;
  std::array<float, 3> volumeHalfExtents{0.0f, 0.0f, 0.0f};  // <=0 falls back to cubic volumeHalfExtent
  std::uint32_t romaResolution = 128;                        // 64, 96, or 128
  std::uint32_t maxSurfaceRects = 32;
  std::uint32_t surfaceAtlasRes = 32;
  std::uint32_t surfaceCount = 32;
  bool useSurfaceCache = false;
  std::uint32_t maxSurfaceRecords = 131072U;
  float dMax = 1.0f;
  float momentExponent = 16.0f;
  float chebyshevGamma = 2.0f;
  float varianceFloor = 0.0025f;
  float normalBias = 0.08f;
  float viewBias = 0.04f;
  float temporalTauSeconds = 0.15f;

  [[nodiscard]] static WorldProbeGridConfig bistroLocal128() noexcept {
    WorldProbeGridConfig c{};
    c.gridDims = {16, 8, 16};
    c.spacing = 1.0f;
    c.gridOrigin = {-7.5f, -3.5f, -7.5f};
    c.volumeCenter = {0.0f, 0.0f, 0.0f};
    c.volumeHalfExtent = 8.0f;
    c.volumeHalfExtents = {8.0f, 4.0f, 8.0f};
    c.romaResolution = 128U;
    c.maxSurfaceRects = 0U;
    c.surfaceAtlasRes = 0U;
    c.surfaceCount = 0U;
    c.useSurfaceCache = true;
    c.maxSurfaceRecords = 196608U;
    c.dMax = 2.0f;
    c.normalBias = 0.12f;
    c.viewBias = 0.06f;
    return c;
  }

  [[nodiscard]] static WorldProbeGridConfig bistroLocal96() noexcept {
    WorldProbeGridConfig c{};
    c.gridDims = {16, 8, 16};
    c.spacing = 0.75f;
    c.gridOrigin = {-5.625f, -2.625f, -5.625f};
    c.volumeCenter = {0.0f, 0.0f, 0.0f};
    c.volumeHalfExtent = 6.0f;
    c.volumeHalfExtents = {6.0f, 3.0f, 6.0f};
    c.romaResolution = 96U;
    c.maxSurfaceRects = 0U;
    c.surfaceAtlasRes = 0U;
    c.surfaceCount = 0U;
    c.useSurfaceCache = true;
    c.maxSurfaceRecords = 131072U;
    c.dMax = 1.5f;
    c.normalBias = 0.10f;
    c.viewBias = 0.05f;
    return c;
  }

  // Spec 0345 / ADR 0379 D2: mobile-friendly Near-only 64^3 ROMA-2Z preset (~2.82 MiB GPU VRAM, 864 probes).
  [[nodiscard]] static WorldProbeGridConfig mobileLocal64() noexcept {
    WorldProbeGridConfig c{};
    c.gridDims = {12, 6, 12};
    c.spacing = 1.0f;
    c.gridOrigin = {-5.5f, -2.5f, -5.5f};
    c.volumeCenter = {0.0f, 0.0f, 0.0f};
    c.volumeHalfExtent = 6.0f;
    c.volumeHalfExtents = {6.0f, 3.0f, 6.0f};
    c.romaResolution = 64U;
    c.maxSurfaceRects = 0U;
    c.surfaceAtlasRes = 0U;
    c.surfaceCount = 0U;
    c.useSurfaceCache = true;
    c.maxSurfaceRecords = 65536U;
    c.dMax = 1.5f;
    c.normalBias = 0.12f;
    c.viewBias = 0.06f;
    return c;
  }

  // Spec 0284 / ADR 0321: far-field second ROMA-2Z cascade (64x32x64 m, 4.0 m probe spacing, 64^3 ROMA).
  [[nodiscard]] static WorldProbeGridConfig bistroFar64() noexcept {
    WorldProbeGridConfig c{};
    c.gridDims = {16, 8, 16};
    c.spacing = 4.0f;
    c.gridOrigin = {-30.0f, -14.0f, -30.0f};
    c.volumeCenter = {0.0f, 0.0f, 0.0f};
    c.volumeHalfExtent = 32.0f;
    c.volumeHalfExtents = {32.0f, 16.0f, 32.0f};
    c.romaResolution = 64U;
    c.maxSurfaceRects = 0U;
    c.surfaceAtlasRes = 0U;
    c.surfaceCount = 0U;
    c.useSurfaceCache = true;
    c.maxSurfaceRecords = 65536U;
    c.dMax = 8.0f;
    c.normalBias = 0.40f;
    c.viewBias = 0.20f;
    return c;
  }

  [[nodiscard]] std::array<float, 3> effectiveHalfExtents() const noexcept {
    if (volumeHalfExtents[0] > 0.0f && volumeHalfExtents[1] > 0.0f && volumeHalfExtents[2] > 0.0f) {
      return volumeHalfExtents;
    }
    return {volumeHalfExtent, volumeHalfExtent, volumeHalfExtent};
  }
  [[nodiscard]] float maxHalfExtent() const noexcept {
    const auto he = effectiveHalfExtents();
    const float m = he[0] > he[1] ? he[0] : he[1];
    return m > he[2] ? m : he[2];
  }
  [[nodiscard]] std::uint32_t totalSlots() const noexcept { return gridDims[0] * gridDims[1] * gridDims[2]; }
  [[nodiscard]] std::uint32_t wordsPerColumn() const noexcept { return romaResolution / 32U; }
  [[nodiscard]] std::size_t bomBytes() const noexcept {
    return std::size_t{romaResolution} * romaResolution * wordsPerColumn() * sizeof(std::uint32_t);
  }
  [[nodiscard]] std::size_t romaBytes() const noexcept { return 16U * bomBytes(); }
  [[nodiscard]] std::size_t probeBufferBytes() const noexcept {
    return std::size_t{totalSlots()} * sizeof(WorldProbeSlotGpu);
  }
  [[nodiscard]] std::size_t surfaceAtlasBytes() const noexcept {
    return useSurfaceCache ? 0U : std::size_t{surfaceCount} * surfaceAtlasRes * surfaceAtlasRes * 8U;
  }
  [[nodiscard]] std::size_t columnOffsetsBytes() const noexcept {
    return useSurfaceCache ? std::size_t{romaResolution} * romaResolution * sizeof(std::uint32_t) : 0U;
  }
  [[nodiscard]] std::size_t surfaceStaticBytes() const noexcept {
    return useSurfaceCache ? std::size_t{maxSurfaceRecords} * sizeof(SurfaceVoxelStaticGpu) : 0U;
  }
  [[nodiscard]] std::size_t surfaceLitBytes() const noexcept {
    return useSurfaceCache ? std::size_t{maxSurfaceRecords} * sizeof(std::uint32_t) : 0U;
  }
};

// Spec 0340 / ADR 0374: incremental delta classification for same-generation Near Surface Cache updates.
enum class SurfaceCacheUpdateKind : std::uint8_t {
  Full = 0,
  IncrementalGeometry = 1,
  MaterialOnly = 2,
};

// CPU-built static scene voxel & compact surface-cache payload uploaded from Runtime to Renderer (Spec 0265).
struct SceneSurfaceCacheUpload {
  WorldProbeGridConfig config{};
  std::vector<std::uint32_t> bomWords;
  std::vector<RomaAxisGpu> axes;
  std::vector<std::uint32_t> columnOffsets;
  std::vector<SurfaceVoxelStaticGpu> surfaceStatic;
  std::vector<WorldProbeSlotGpu> initialSlots;
  std::uint64_t sceneGeneration = 0;
  std::uint64_t uploadRevision = 0;
  std::string_view refusal;
  std::shared_ptr<SceneSurfaceCacheUpload> farCascade;  // Spec 0284: optional far-field 64x32x64 m cascade
  std::shared_ptr<FarFieldSkyGiData> farField;          // Spec 0352: optional 2D dual-layer macro sky-vis & bounce field
  // Spec 0340 / ADR 0374: optional incremental Near update metadata (defaults to Full for backward compatibility).
  SurfaceCacheUpdateKind updateKind = SurfaceCacheUpdateKind::Full;
  std::array<float, 3> dirtyWorldMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> dirtyWorldMax{0.0f, 0.0f, 0.0f};
  std::uint32_t dirtyRecordOffset = 0;
  std::uint32_t dirtyRecordCount = 0;
};

// Per-frame borrowed inputs passed through DeferredFrameInput into Renderer::drawFrame().
struct DeferredProbeWorldGiInput {
  rhi::ComputePipeline* romaRotatePipeline = nullptr;  // nullptr or rotatePush.axisMask==0 skips rotation
  rhi::ComputePipeline& worldProbeUpdatePipeline;
  rhi::Pipeline* resolvePipeline = nullptr;            // null for Forward-only ProbeWorld GI (Spec 0345)
  rhi::Buffer& bomBuffer;
  rhi::Buffer& axisBuffer;
  rhi::Buffer& romaBuffer;
  rhi::Buffer* surfaceRectBuffer = nullptr;
  rhi::Buffer* surfaceAtlasBuffer = nullptr;
  rhi::Buffer& paramsBuffer;
  rhi::Buffer& prevProbeBuffer;
  rhi::Buffer& currProbeBuffer;
  rhi::ResourceState bomIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState romaIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState prevProbeIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currProbeIncoming = rhi::ResourceState::Undefined;
  RomaRotatePush rotatePush{};
  std::uint32_t probeSlotCount = 0;
  WorldProbeDebugMode debugMode = WorldProbeDebugMode::Final;
  bool readOnlyDebugFreeze = false;  // Spec 0385 R7 / ADR 0412: skip GI compute updates and composite converged buffers read-only.
  // Spec 0263 / ADR 0300 & Spec 0269 / ADR 0306: optional Screen Probe + filter resources (null in ProbeWorld).
  rhi::ComputePipeline* screenProbeUpdatePipeline = nullptr;
  rhi::ComputePipeline* screenProbeFilterPipeline = nullptr;
  rhi::Buffer* screenParamsBuffer = nullptr;
  rhi::Buffer* prevScreenProbeBuffer = nullptr;
  rhi::Buffer* currScreenProbeBuffer = nullptr;
  rhi::Buffer* filteredScreenProbeBuffer = nullptr;
  rhi::ResourceState prevScreenIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currScreenIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState filteredScreenIncoming = rhi::ResourceState::Undefined;
  std::uint32_t screenTilesX = 0;
  std::uint32_t screenTilesY = 0;
  // Spec 0265 / ADR 0302: optional real-scene surface-cache & sky escape resources.
  bool useSurfaceCache = false;
  rhi::ComputePipeline* lightSurfacesPipeline = nullptr;
  rhi::Buffer* columnOffsetsBuffer = nullptr;
  rhi::Buffer* surfaceStaticBuffer = nullptr;
  rhi::Buffer* surfaceLitBuffer = nullptr;
  rhi::SampledTexture* fallbackBlackCube = nullptr;
  rhi::Sampler* fallbackCubeSampler = nullptr;
  rhi::ResourceState surfaceLitIncoming = rhi::ResourceState::ComputeShaderRead;
  std::uint32_t surfaceRecordCount = 0;
  // Spec 0340 / ADR 0374: zero-waitIdle in-frame Near Surface Cache transfer spans recorded in RenderGraph.
  struct NearUploadInput {
    rhi::Buffer* stagingBuffer = nullptr;
    std::size_t bomSrcOffset = 0;
    std::size_t bomSizeBytes = 0;
    std::size_t colOffsetsSrcOffset = 0;
    std::size_t colOffsetsSizeBytes = 0;
    std::size_t surfaceStaticSrcOffset = 0;
    std::size_t surfaceStaticDstOffset = 0;
    std::size_t surfaceStaticSizeBytes = 0;
    std::size_t probesSrcOffset = 0;
    std::size_t probesSizeBytes = 0;
    bool writeBothProbeBuffers = false;
    bool clearSurfaceLit = false;
    std::size_t clearSurfaceLitOffset = 0;
    std::size_t clearSurfaceLitSizeBytes = 0;
  };
  NearUploadInput nearUpload{};
  // Spec 0284 / ADR 0321: optional far-field Cascade 1 compute inputs (disjoint slots [probeSlotCount..+farSlots-1]).
  struct FarCascadeInput {
    rhi::ComputePipeline* romaRotatePipeline = nullptr;  // nullptr or rotatePush.axisMask==0 skips rotation
    rhi::Buffer* bomBuffer = nullptr;
    rhi::Buffer* axisBuffer = nullptr;
    rhi::Buffer* romaBuffer = nullptr;
    rhi::Buffer* columnOffsetsBuffer = nullptr;
    rhi::Buffer* surfaceStaticBuffer = nullptr;
    rhi::Buffer* surfaceLitBuffer = nullptr;
    rhi::Buffer* paramsBuffer = nullptr;
    rhi::ResourceState bomIncoming = rhi::ResourceState::ComputeShaderRead;
    rhi::ResourceState romaIncoming = rhi::ResourceState::Undefined;
    rhi::ResourceState surfaceLitIncoming = rhi::ResourceState::ComputeShaderRead;
    RomaRotatePush rotatePush{};
    std::uint32_t probeSlotCount = 0;
    std::uint32_t surfaceRecordCount = 0;
  };
  FarCascadeInput farCascade{};
  // Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: optional persistent world-space Surfel GI compute inputs.
  struct SurfelInput {
    rhi::ComputePipeline* tileDepthPipeline = nullptr;
    rhi::ComputePipeline* maintainPipeline = nullptr;
    rhi::ComputePipeline* tilePrefixPipeline = nullptr;
    rhi::ComputePipeline* binScatterPipeline = nullptr;
    rhi::ComputePipeline* spawnPipeline = nullptr;
    rhi::ComputePipeline* lightPipeline = nullptr;
    rhi::ComputePipeline* spatialFilterPipeline = nullptr;
    rhi::Buffer* paramsBuffer = nullptr;
    rhi::Buffer* poolBuffer = nullptr;
    rhi::Buffer* metaBuffer = nullptr;
    rhi::Buffer* tileIndexBuffer = nullptr;
    rhi::Buffer* tileScratchBuffer = nullptr;
    rhi::Buffer* rawIrrBuffer = nullptr;
    rhi::Buffer* dynamicBodiesBuffer = nullptr;
    rhi::ResourceState poolIncoming = rhi::ResourceState::Undefined;
    rhi::ResourceState metaIncoming = rhi::ResourceState::Undefined;
    rhi::ResourceState tileIndexIncoming = rhi::ResourceState::Undefined;
    rhi::ResourceState tileScratchIncoming = rhi::ResourceState::Undefined;
    rhi::ResourceState rawIrrIncoming = rhi::ResourceState::Undefined;
    std::uint32_t tilesX = 0;
    std::uint32_t tilesY = 0;
    std::uint32_t maxSurfels = kSurfelMaxCount;
    std::uint32_t maxUpdatesPerFrame = kSurfelDefaultUpdates;
  };
  SurfelInput surfel{};
};

// Spec 0270 / ADR 0307 D2: pack/unpack signed int8 probe-grid shift (dx, dy, dz) in surfaceCacheInfo.w bits [8..31].
[[nodiscard]] constexpr std::uint32_t packProbeScrollShift(std::array<std::int32_t, 3> shift) noexcept {
  const auto byteOf = [](std::int32_t v) noexcept -> std::uint32_t {
    return static_cast<std::uint32_t>(static_cast<std::uint8_t>(v));
  };
  return (byteOf(shift[0]) << 8U) | (byteOf(shift[1]) << 16U) | (byteOf(shift[2]) << 24U);
}

[[nodiscard]] constexpr std::array<std::int32_t, 3> unpackProbeScrollShift(std::uint32_t flags) noexcept {
  const auto sbyte = [](std::uint32_t b) noexcept -> std::int32_t {
    const std::int32_t v = static_cast<std::int32_t>(b & 0xFFU);
    return v >= 128 ? (v - 256) : v;
  };
  return {sbyte(flags >> 8U), sbyte(flags >> 16U), sbyte(flags >> 24U)};
}

// Logical VRAM footprint estimate (excluding device alignment) used by budget guards and CPU tests.
[[nodiscard]] std::uint64_t estimateProbeWorldBudgetBytes(
    rhi::Extent2D extent, const WorldProbeGridConfig& config, bool enableScreenProbe = false,
    const WorldProbeGridConfig* farConfig = nullptr, bool enableSurfel = false,
    std::uint32_t maxSurfels = kSurfelMaxCount,
    std::uint32_t maxTileEntries = kSurfelMaxTileEntries,
    std::uint32_t farFieldSlotCount = 0U) noexcept;

// Owns GPU buffers, pipelines, and ping-pong state for ProbeWorld / ProbeHybrid GI (under kDeferredGiBudget).
struct ProbeWorldGiResources {
  WorldProbeGridConfig config{};
  rhi::Extent2D extent{};
  bool forwardOnly = false;
  bool screenProbeEnabled = false;
  bool useSurfaceCache = false;
  std::uint32_t surfaceRecordCount = 0;
  std::uint32_t traceMode = 0;        // 0 = ROMA-2Z, 1 = BOM-DDA ablation
  std::uint32_t staggeredStride = 4;  // steady-state World Probe rotation stride (1 = full, 4 = 1/4)
  float multiBounceBeta = 0.5f;       // Spec 0270 D3: energy-conserving multi-bounce default (0 = single-bounce)
  bool pendingCarryOverRefresh = false;
  std::array<std::int32_t, 3> pendingScrollShift{0, 0, 0};
  std::uint32_t screenTilesX = 0;
  std::uint32_t screenTilesY = 0;
  std::unique_ptr<rhi::ComputePipeline> romaRotatePipeline;
  std::unique_ptr<rhi::ComputePipeline> lightSurfacesPipeline;
  std::unique_ptr<rhi::ComputePipeline> worldProbeUpdatePipeline;
  std::unique_ptr<rhi::ComputePipeline> screenProbeUpdatePipeline;
  std::unique_ptr<rhi::ComputePipeline> screenProbeFilterPipeline;
  std::unique_ptr<rhi::Pipeline> resolvePipeline;
  std::unique_ptr<rhi::Buffer> bomBuffer;
  std::unique_ptr<rhi::Buffer> axisBuffer;
  std::unique_ptr<rhi::Buffer> romaBuffer;
  std::unique_ptr<rhi::Buffer> surfaceRectBuffer;
  std::unique_ptr<rhi::Buffer> surfaceAtlasBuffer;
  std::unique_ptr<rhi::Buffer> columnOffsetsBuffer;
  std::unique_ptr<rhi::Buffer> surfaceStaticBuffer;
  std::unique_ptr<rhi::Buffer> surfaceLitBuffer;
  std::unique_ptr<rhi::SampledTexture> fallbackBlackCube;
  std::unique_ptr<rhi::Sampler> fallbackCubeSampler;
  std::unique_ptr<rhi::Buffer> paramsBuffer;
  std::unique_ptr<rhi::Buffer> screenParamsBuffer;
  std::array<std::unique_ptr<rhi::Buffer>, 2> probeBuffers;
  std::array<std::unique_ptr<rhi::Buffer>, 2> screenProbeBuffers;
  std::unique_ptr<rhi::Buffer> filteredScreenProbeBuffer;
  bool bomUploaded = false;
  bool romaInitialized = false;
  bool surfaceLitInitialized = false;
  std::array<bool, 2> probeInitialized{};
  std::array<bool, 2> screenProbeInitialized{};
  bool filteredScreenInitialized = false;
  std::array<float, 16> previousViewProj{};
  std::array<float, 16> previousView{};
  std::array<float, 16> previousCameraWorld{};
  bool hasPreviousViewProj = false;
  std::uint64_t uploadedSceneGeneration = 0;
  std::uint64_t uploadedRevision = 0;
  std::uint64_t lastSceneGeneration = 0;
  std::uint64_t lastCameraIdentity = 0;
  std::uint32_t next = 0;
  std::uint32_t dirtyAxisMask = 0xFFFFU;
  // Spec 0340 / ADR 0374: dirty world AABB for incremental roma_rotate culling & lazy in-frame Near staging.
  bool romaDirtyAabbActive = false;
  std::array<float, 3> romaDirtyMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> romaDirtyMax{0.0f, 0.0f, 0.0f};
  std::unique_ptr<rhi::Buffer> nearStagingBuffer;
  std::uint64_t nearStagingBudgetRoom = 0;
  DeferredProbeWorldGiInput::NearUploadInput pendingNearUpload{};
  std::uint32_t frameIndex = 0;
  std::uint32_t lightingVersion = 1;
  std::uint32_t surfelRelightBoostFrames = 0;
  std::uint32_t worldProbeFastFrames = 0;
  bool dynamicLightingActive = false;
  // Spec 0284 / ADR 0321: optional far-field Cascade 1 state (allocated only when farCfg != nullptr).
  bool farCascadeEnabled = false;
  WorldProbeGridConfig farConfig{};
  std::uint32_t farSurfaceRecordCount = 0;
  std::uint32_t farStaggeredStride = 8;
  bool farPendingCarryOverRefresh = false;
  std::array<std::int32_t, 3> farPendingScrollShift{0, 0, 0};
  std::unique_ptr<rhi::Buffer> farBomBuffer;
  std::unique_ptr<rhi::Buffer> farAxisBuffer;
  std::unique_ptr<rhi::Buffer> farRomaBuffer;
  std::unique_ptr<rhi::Buffer> farColumnOffsetsBuffer;
  std::unique_ptr<rhi::Buffer> farSurfaceStaticBuffer;
  std::unique_ptr<rhi::Buffer> farSurfaceLitBuffer;
  std::unique_ptr<rhi::Buffer> farParamsBuffer;
  bool farBomUploaded = false;
  bool farRomaInitialized = false;
  bool farSurfaceLitInitialized = false;
  std::uint64_t farUploadedSceneGeneration = 0;
  std::uint64_t farUploadedRevision = 0;
  std::uint32_t farDirtyAxisMask = 0xFFFFU;
  std::uint32_t farFrameIndex = 0;
  // Spec 0352 / ADR 0386: optional packed Far-Field Sky Visibility & Macro-Bounce tail in probeBuffers[0/1].
  std::uint32_t farFieldSlotCount = 0;
  bool farFieldUploaded = false;
  std::uint64_t farFieldUploadedSceneGeneration = 0;
  std::uint64_t farFieldUploadedRevision = 0;
  std::uint32_t farFieldDimX = 0;
  std::uint32_t farFieldDimZ = 0;
  std::array<float, 2> farFieldBoundsMinXZ{0.0f, 0.0f};
  std::array<float, 2> farFieldBoundsMaxXZ{0.0f, 0.0f};
  float farFieldMinY = 0.0f;
  float farFieldMaxY = 0.0f;
  // Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: persistent world-space Surfel GI state.
  bool surfelEnabled = false;
  bool surfelResetPending = true;
  bool surfelCosineSupplement = true;
  bool surfelFreezeSpawn = false;
  bool readOnlyDebugFreeze = false;  // Spec 0385 R7: bind converged buffers read-only for same-state debug readback.
  std::uint32_t surfelMaxCount = kSurfelMaxCount;
  std::uint32_t surfelMaxTileEntries = kSurfelMaxTileEntries;
  std::uint32_t surfelMaxUpdates = kSurfelDefaultUpdates;
  std::uint32_t surfelWarmupUpdates = kSurfelWarmupUpdates;
  std::unique_ptr<rhi::ComputePipeline> surfelTileDepthPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelMaintainPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelTilePrefixPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelBinScatterPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelSpawnPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelLightPipeline;
  std::unique_ptr<rhi::ComputePipeline> surfelSpatialFilterPipeline;
  std::unique_ptr<rhi::Buffer> surfelParamsBuffer;
  std::unique_ptr<rhi::Buffer> surfelPoolBuffer;
  std::unique_ptr<rhi::Buffer> surfelMetaBuffer;
  std::unique_ptr<rhi::Buffer> surfelTileIndexBuffer;
  std::unique_ptr<rhi::Buffer> surfelTileScratchBuffer;
  std::unique_ptr<rhi::Buffer> surfelRawIrrBuffer;
  std::unique_ptr<rhi::Buffer> surfelDynamicBodiesBuffer;
  SurfelDynamicBodyTracker surfelDynamicBodies;
  std::vector<SurfelDynamicBodyInput> surfelDynamicInputsScratch;
  std::uint32_t surfelDynamicMaxSlot = 0;
  bool surfelHasNewlyPromotedBodies = false;
  bool surfelInitialized = false;
  std::uint32_t activeAreaLightCount = 0;
  std::uint32_t forwardDebugBits = 0;
  std::uint64_t bytes = 0;
  std::string_view refusal;

  [[nodiscard]] bool ready() const noexcept {
    const bool base = romaRotatePipeline && worldProbeUpdatePipeline && (forwardOnly || resolvePipeline) &&
                      bomBuffer && axisBuffer && romaBuffer && paramsBuffer && probeBuffers[0] && probeBuffers[1];
    if (!base) return false;
    const bool surfOk = useSurfaceCache
                            ? (lightSurfacesPipeline && columnOffsetsBuffer && surfaceStaticBuffer &&
                               surfaceLitBuffer && fallbackBlackCube && fallbackCubeSampler)
                            : (surfaceRectBuffer && surfaceAtlasBuffer);
    if (!surfOk) return false;
    if (farCascadeEnabled && (!farBomBuffer || !farAxisBuffer || !farRomaBuffer || !farColumnOffsetsBuffer ||
                              !farSurfaceStaticBuffer || !farSurfaceLitBuffer || !farParamsBuffer)) {
      return false;
    }
    if (surfelEnabled &&
        (!surfelTileDepthPipeline || !surfelMaintainPipeline || !surfelTilePrefixPipeline ||
         !surfelBinScatterPipeline || !surfelSpawnPipeline || !surfelLightPipeline || !surfelSpatialFilterPipeline ||
         !surfelParamsBuffer || !surfelPoolBuffer || !surfelMetaBuffer || !surfelTileIndexBuffer ||
         !surfelTileScratchBuffer || !surfelRawIrrBuffer || !surfelDynamicBodiesBuffer)) {
      return false;
    }
    return !screenProbeEnabled ||
           (screenProbeUpdatePipeline && screenProbeFilterPipeline && screenParamsBuffer &&
            screenProbeBuffers[0] && screenProbeBuffers[1] && filteredScreenProbeBuffer);
  }

  // Spec 0391 / ADR 0416 D4 (P2-1): readOnlyDebugFreeze is scoped strictly to converged Deferred ProbeWorld/ProbeSurfel.
  [[nodiscard]] bool canEnterReadOnlyDebugFreeze() const noexcept;

  void retire() { *this = {}; }

  [[nodiscard]] std::uint32_t farFieldSlotOffset() const noexcept {
    return config.totalSlots() + (farCascadeEnabled ? farConfig.totalSlots() : 0U);
  }

  // Allocates all GPU objects under maxBudgetBytes. On failure, leaves empty with refusal set.
  [[nodiscard]] bool prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D extent,
                             const WorldProbeGridConfig& cfg, unsigned lighting, bool withAo,
                             std::uint64_t maxBudgetBytes, bool enableScreenProbe = false, bool isolated = false,
                             const WorldProbeGridConfig* farCfg = nullptr, bool enableSurfel = false,
                             std::uint32_t maxSurfels = kSurfelMaxCount,
                             std::uint32_t maxTileEntries = kSurfelMaxTileEntries,
                             bool forwardOnly = false, std::uint32_t farFieldSlots = 0U);

  // Cornell analytical path upload (Wave 2/3).
  [[nodiscard]] bool uploadInitialState(rhi::Device& device, std::span<const std::uint32_t> bomWords,
                                        std::span<const RomaAxisGpu> axes,
                                        std::span<const CornellRectGpu> surfaceRects,
                                        std::span<const std::uint16_t> packedRgba16fAtlas,
                                        std::span<const WorldProbeSlotGpu> initialSlots);

  // Real-scene compact surface-cache upload (Spec 0265 / ADR 0302).
  [[nodiscard]] bool uploadSceneSurfaceCache(rhi::Device& device, const SceneSurfaceCacheUpload& upload);
  // Spec 0340 / ADR 0374: zero-waitIdle in-frame Near upload via lazy staging buffer + RenderGraph transfer pass.
  [[nodiscard]] bool stageInFrameNearUpload(rhi::Device& device, const SceneSurfaceCacheUpload& upload);

  void writeParams(const WorldProbeParamsGpu& params) noexcept;
  void writeFarParams(const WorldProbeParamsGpu& params) noexcept;
  void writeAreaLights(std::span<const AreaLightGpu> lights) noexcept;
  void writeFarFieldParams(const FarFieldLightingInput& lighting, bool hasSkyEnv) noexcept;
  void writeScreenParams(const ScreenProbeParamsGpu& params) noexcept;
  void writeSurfelParams(const SurfelParamsGpu& params) noexcept;
  void applyLightingChange(DiffuseGiLightingChange change) noexcept;
  void resetSurfelPool() noexcept {
    surfelResetPending = true;
    surfelDynamicBodies.reset();
    surfelDynamicMaxSlot = 0;
    surfelHasNewlyPromotedBodies = false;
    if (surfelDynamicBodiesBuffer && surfelDynamicBodiesBuffer->mappedData() != nullptr) {
      std::memset(surfelDynamicBodiesBuffer->mappedData(), 0, surfelDynamicBodiesBuffer->sizeBytes());
    }
  }
  void updateSurfelDynamicBodies(std::span<const DrawItem> drawItems, std::uint64_t sceneGeneration);
  [[nodiscard]] SurfelParamsGpu makeSurfelParams(const std::array<float, 16>& view,
                                                 const std::array<float, 16>& projection,
                                                 const std::array<float, 3>& camWorldPos,
                                                 std::uint64_t sceneGeneration = 0,
                                                 float constantOverride = -1.0f,
                                                 float surfelBlendScale = 1.0f,
                                                 bool hasMotionVectors = false) const noexcept;
  [[nodiscard]] WorldProbeParamsGpu makeSceneParams(bool hasSkyEnv, float temporalBlend = 0.75f,
                                                    float constantOverride = -1.0f) const noexcept;
  [[nodiscard]] WorldProbeParamsGpu makeFarSceneParams(bool hasSkyEnv, float temporalBlend = 0.80f,
                                                       float constantOverride = -1.0f) const noexcept;
  void resetScreenHistory() noexcept { hasPreviousViewProj = false; }
  void commitCameraHistory(const std::array<float, 16>& viewProj, const std::array<float, 16>& view,
                           const std::array<float, 16>& cameraWorld, std::uint64_t sceneGeneration = 0,
                           std::uint64_t cameraIdentity = 0) noexcept {
    previousViewProj = viewProj;
    previousView = view;
    previousCameraWorld = cameraWorld;
    lastSceneGeneration = sceneGeneration;
    lastCameraIdentity = cameraIdentity;
    hasPreviousViewProj = true;
  }

  [[nodiscard]] ScreenProbeParamsGpu makeScreenParams(const std::array<float, 16>& view,
                                                      const std::array<float, 16>& projection,
                                                      const std::array<float, 3>& camWorldPos, bool historyValid = true,
                                                      std::uint32_t rayCount = 8U, float temporalBlend = 0.70f,
                                                      float constantOverride = -1.0f,
                                                      float screenBlendScale = 1.0f) const noexcept;

  [[nodiscard]] DeferredProbeWorldGiInput makeFrameInput(
      WorldProbeDebugMode debugMode = WorldProbeDebugMode::Final) noexcept;

  // Spec 0391 / ADR 0416 D4 (P2-1): RAII scope guard for converged Deferred ProbeWorld/ProbeSurfel frozen debug reads.
  class ScopedReadOnlyDebugFreeze {
   public:
    explicit ScopedReadOnlyDebugFreeze(ProbeWorldGiResources& resources) noexcept : resources_(&resources) {
      if (resources_->canEnterReadOnlyDebugFreeze()) {
        prev_ = resources_->readOnlyDebugFreeze;
        resources_->readOnlyDebugFreeze = true;
        active_ = true;
      }
    }
    ScopedReadOnlyDebugFreeze(const ScopedReadOnlyDebugFreeze&) = delete;
    ScopedReadOnlyDebugFreeze& operator=(const ScopedReadOnlyDebugFreeze&) = delete;
    ~ScopedReadOnlyDebugFreeze() noexcept {
      if (active_ && resources_ != nullptr) {
        resources_->readOnlyDebugFreeze = prev_;
      }
    }
    [[nodiscard]] bool active() const noexcept { return active_; }
    explicit operator bool() const noexcept { return active_; }

   private:
    ProbeWorldGiResources* resources_ = nullptr;
    bool prev_ = false;
    bool active_ = false;
  };

  void advanceFrame() noexcept;
};

// Spec 0309 / ADR 0343: Hybrid Real-Time Specular GI GPU layouts & resources.
struct SpecularGiParamsGpu {
  std::array<float, 16> prevViewProj{};
  std::array<float, 16> prevClipFromCurrentView{};
  std::array<float, 4> viewRow0AndExposure{};
  std::array<float, 4> viewRow1AndMaxRough{};
  std::array<float, 4> viewRow2AndOverride{};
  std::array<float, 4> projection{};
  std::array<float, 4> camPosAndProjOffX{};
  std::array<std::uint32_t, 4> extentAndHalf{};
  std::array<std::uint32_t, 4> frameAndFlags{};
  std::array<float, 4> tuningAndProjOffY{};
};
static_assert(sizeof(SpecularGiParamsGpu) == 256);

struct SpecularComposePush {
  std::array<std::uint32_t, 4> extentAndHalf{};
  std::array<float, 4> projection{};
  std::array<float, 4> offsetAndMaxRough{};
  std::array<std::uint32_t, 4> flagsAndDebug{};
};
static_assert(sizeof(SpecularComposePush) == 64);

// Spec 0335 / ADR 0369: 16-byte push constant driving 2-pass variance-guided SVGF A-Trous filter.
struct SpecularFilterPush {
  std::uint32_t stepSize = 1;
  std::uint32_t passIndex = 0;
  std::uint32_t flags = 0;
  std::uint32_t pad = 0;
};
static_assert(sizeof(SpecularFilterPush) == 16);

struct DeferredSpecularGiInput {
  rhi::ComputePipeline& tracePipeline;
  rhi::ComputePipeline& filterPipeline;
  rhi::Pipeline& composePipeline;
  rhi::Buffer& paramsBuffer;
  rhi::Buffer* prevSpecBuffer = nullptr;
  rhi::Buffer& currSpecBuffer;
  rhi::Buffer& filteredSpecBuffer;
  rhi::Buffer* prevVarianceBuffer = nullptr;
  rhi::Buffer& currVarianceBuffer;
  rhi::Buffer& dummyWorldParamsBuffer;
  rhi::Buffer& dummyAxisBuffer;
  rhi::Buffer& dummyUintBuffer;
  rhi::Buffer& dummySlotBuffer;
  rhi::HdrColorTarget& composition;
  rhi::SampledTexture& fallbackBlackCube;
  rhi::Sampler& fallbackCubeSampler;
  rhi::Sampler& linearSampler;
  rhi::ResourceState prevSpecIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currSpecIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState filteredSpecIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState prevVarianceIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currVarianceIncoming = rhi::ResourceState::Undefined;
  rhi::Extent2D halfExtent{};
  SpecularComposePush composePush{};
  bool twoPassFilter = true;
};

[[nodiscard]] std::uint64_t estimateSpecularGiBudgetBytes(rhi::Extent2D extent,
                                                          std::uint32_t resolutionDivisor = 2U) noexcept;

struct SpecularGiResources {
  rhi::Extent2D extent{};
  rhi::Extent2D halfExtent{};
  std::unique_ptr<rhi::ComputePipeline> tracePipeline;
  std::unique_ptr<rhi::ComputePipeline> filterPipeline;
  std::unique_ptr<rhi::Pipeline> composePipeline;
  std::array<std::unique_ptr<rhi::Buffer>, 2> historyBuffers;
  std::array<std::unique_ptr<rhi::Buffer>, 2> varianceBuffers;
  std::unique_ptr<rhi::Buffer> filteredBuffer;
  std::unique_ptr<rhi::Buffer> paramsBuffer;
  std::unique_ptr<rhi::Buffer> dummyWorldParamsBuffer;
  std::unique_ptr<rhi::Buffer> dummyAxisBuffer;
  std::unique_ptr<rhi::Buffer> dummyUintBuffer;
  std::unique_ptr<rhi::Buffer> dummySlotBuffer;
  std::unique_ptr<rhi::HdrColorTarget> composition;
  std::unique_ptr<rhi::SampledTexture> fallbackBlackCube;
  std::unique_ptr<rhi::Sampler> fallbackCubeSampler;
  std::unique_ptr<rhi::Sampler> linearSampler;
  std::array<bool, 2> historyInitialized{};
  std::array<bool, 2> varianceInitialized{};
  bool filteredInitialized = false;
  std::uint32_t next = 0;
  std::uint32_t frameIndex = 0;
  std::uint32_t lightingVersion = 1;
  std::uint32_t dynamicLightingFramesLeft = 0;
  bool resetHistoryPending = true;
  bool hasPreviousViewProj = false;
  std::array<float, 16> previousViewProj{};
  std::array<float, 16> previousView{};
  std::array<float, 16> previousCameraWorld{};
  std::uint64_t lastSceneGeneration = 0;
  std::uint64_t lastCameraIdentity = 0;
  SpecularComposePush lastComposePush{};
  float maxRoughness = 0.60f;
  std::uint32_t maxSsrSteps = 24U;
  std::uint32_t resolutionDivisor = 2U;
  bool twoPassFilter = true;
  std::uint64_t bytes = 0;
  std::string_view refusal;

  [[nodiscard]] bool ready() const noexcept {
    return tracePipeline && filterPipeline && composePipeline && historyBuffers[0] && historyBuffers[1] &&
           varianceBuffers[0] && varianceBuffers[1] && filteredBuffer && paramsBuffer && dummyWorldParamsBuffer &&
           dummyAxisBuffer && dummyUintBuffer && dummySlotBuffer && composition && fallbackBlackCube &&
           fallbackCubeSampler && linearSampler;
  }

  void retire() { *this = {}; }

  [[nodiscard]] bool prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D ext,
                             std::uint64_t maxBudgetBytes, bool isolated = false,
                             std::uint32_t resolutionDivisor = 2U);

  void writeParams(const SpecularGiParamsGpu& params) noexcept;
  void applyLightingChange(DiffuseGiLightingChange change) noexcept;
  void pulseDynamicLighting(std::uint32_t frames = 6U) noexcept {
    if (frames > dynamicLightingFramesLeft) dynamicLightingFramesLeft = frames;
  }
  void resetHistory() noexcept {
    hasPreviousViewProj = false;
    resetHistoryPending = true;
  }
  void commitCameraHistory(const std::array<float, 16>& viewProj, const std::array<float, 16>& view,
                           const std::array<float, 16>& cameraWorld, std::uint64_t sceneGeneration = 0,
                           std::uint64_t cameraIdentity = 0) noexcept {
    previousViewProj = viewProj;
    previousView = view;
    previousCameraWorld = cameraWorld;
    lastSceneGeneration = sceneGeneration;
    lastCameraIdentity = cameraIdentity;
    hasPreviousViewProj = true;
  }

  [[nodiscard]] SpecularGiParamsGpu makeParams(const std::array<float, 16>& view,
                                               const std::array<float, 16>& projection,
                                               const std::array<float, 16>& prevClipFromCurrView,
                                               const std::array<float, 3>& camWorldPos, float exposureScale,
                                               bool hasSurfaceCache, bool hasFarCascade, bool hasSkyEnv,
                                               bool historyValid, bool colorHistoryValid,
                                               float constantOverride = -1.0f,
                                               bool hasMotionVectors = false) const noexcept;

  [[nodiscard]] SpecularComposePush makeComposePush(const std::array<float, 16>& projection, bool hasEnv, bool hasAo,
                                                    bool blackSky,
                                                    SpecularGiDebugMode debugMode = SpecularGiDebugMode::Final) const noexcept;

  [[nodiscard]] DeferredSpecularGiInput makeFrameInput(
      const SpecularComposePush& composePush) noexcept;

  void advanceFrame() noexcept;
};

}  // namespace atlantis::renderer
