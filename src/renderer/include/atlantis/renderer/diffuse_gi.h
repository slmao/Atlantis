#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <span>
#include <string_view>

namespace atlantis::renderer {

struct RenderPipelineShaderSet;

// Spec 0260 / ADR 0297 D1, extended by Spec 0263 / ADR 0300: diffuse GI mode switch.
enum class DiffuseGiMode : std::uint8_t {
  Legacy,
  ProbeWorld,
  ProbeHybrid,
};

enum class WorldProbeDebugMode : std::uint32_t {
  Final = 0,
  GiOnly = 1,
  WorldWeight = 2,
  ScreenWeight = 3,
  ScreenOnlyGi = 4,
};

// GPU layouts mirrored verbatim in shaders/diffuse_gi/roma_common.slang & world_probe_compose.frag.slang.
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
  std::uint32_t flags = 1U;  // bit 0: dualZ (ROMA-2Z)
};
static_assert(sizeof(RomaRotatePush) == 16);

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
};
static_assert(sizeof(WorldProbeParamsGpu) == 160);

struct WorldProbeComposePush {
  std::array<float, 4> projection{};
  std::array<std::uint32_t, 2> extent{};
  std::array<float, 2> projectionOffset{};
  std::uint32_t debugMode = 0;
  std::uint32_t blackEnvironment = 0;
  float exposureScale = 1.0f;
  std::uint32_t pad = 0;
};
static_assert(sizeof(WorldProbeComposePush) == 48);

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

struct WorldProbeGridConfig {
  std::array<std::uint32_t, 3> gridDims{11, 11, 11};
  std::array<float, 3> gridOrigin{-2.5f, -2.5f, -2.5f};
  float spacing = 0.5f;
  std::array<float, 3> volumeCenter{0.0f, 0.0f, 0.0f};
  float volumeHalfExtent = 3.0f;
  std::uint32_t romaResolution = 128;  // 64, 96, or 128
  std::uint32_t maxSurfaceRects = 32;
  std::uint32_t surfaceAtlasRes = 32;
  std::uint32_t surfaceCount = 32;
  float dMax = 1.0f;
  float momentExponent = 16.0f;
  float chebyshevGamma = 2.0f;
  float varianceFloor = 0.0025f;
  float normalBias = 0.08f;
  float viewBias = 0.04f;
  float temporalTauSeconds = 0.15f;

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
    return std::size_t{surfaceCount} * surfaceAtlasRes * surfaceAtlasRes * 8U;
  }
};

// Per-frame borrowed inputs passed through DeferredFrameInput into Renderer::drawFrame().
struct DeferredProbeWorldGiInput {
  rhi::ComputePipeline* romaRotatePipeline = nullptr;  // nullptr or rotatePush.axisMask==0 skips rotation
  rhi::ComputePipeline& worldProbeUpdatePipeline;
  rhi::Pipeline& compositionPipeline;
  rhi::Buffer& bomBuffer;
  rhi::Buffer& axisBuffer;
  rhi::Buffer& romaBuffer;
  rhi::Buffer& surfaceRectBuffer;
  rhi::Buffer& surfaceAtlasBuffer;
  rhi::Buffer& paramsBuffer;
  rhi::Buffer& prevProbeBuffer;
  rhi::Buffer& currProbeBuffer;
  rhi::HdrColorTarget& composition;
  rhi::ResourceState bomIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState romaIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState prevProbeIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currProbeIncoming = rhi::ResourceState::Undefined;
  RomaRotatePush rotatePush{};
  std::uint32_t probeSlotCount = 0;
  WorldProbeComposePush composePush{};
  // Spec 0263 / ADR 0300: optional Screen Probe resources (null in ProbeWorld).
  rhi::ComputePipeline* screenProbeUpdatePipeline = nullptr;
  rhi::Buffer* screenParamsBuffer = nullptr;
  rhi::Buffer* prevScreenProbeBuffer = nullptr;
  rhi::Buffer* currScreenProbeBuffer = nullptr;
  rhi::ResourceState prevScreenIncoming = rhi::ResourceState::ComputeShaderRead;
  rhi::ResourceState currScreenIncoming = rhi::ResourceState::Undefined;
  std::uint32_t screenTilesX = 0;
  std::uint32_t screenTilesY = 0;
};

// Logical VRAM footprint estimate (excluding device alignment) used by budget guards and CPU tests.
[[nodiscard]] std::uint64_t estimateProbeWorldBudgetBytes(rhi::Extent2D extent, const WorldProbeGridConfig& config,
                                                          bool enableScreenProbe = false) noexcept;

// Owns GPU buffers, pipelines, and ping-pong state for ProbeWorld / ProbeHybrid GI (under kDeferredGiBudget).
struct ProbeWorldGiResources {
  WorldProbeGridConfig config{};
  rhi::Extent2D extent{};
  bool screenProbeEnabled = false;
  std::uint32_t screenTilesX = 0;
  std::uint32_t screenTilesY = 0;
  std::unique_ptr<rhi::HdrColorTarget> composition;
  std::unique_ptr<rhi::ComputePipeline> romaRotatePipeline;
  std::unique_ptr<rhi::ComputePipeline> worldProbeUpdatePipeline;
  std::unique_ptr<rhi::ComputePipeline> screenProbeUpdatePipeline;
  std::unique_ptr<rhi::Pipeline> compositionPipeline;
  std::unique_ptr<rhi::Buffer> bomBuffer;
  std::unique_ptr<rhi::Buffer> axisBuffer;
  std::unique_ptr<rhi::Buffer> romaBuffer;
  std::unique_ptr<rhi::Buffer> surfaceRectBuffer;
  std::unique_ptr<rhi::Buffer> surfaceAtlasBuffer;
  std::unique_ptr<rhi::Buffer> paramsBuffer;
  std::unique_ptr<rhi::Buffer> screenParamsBuffer;
  std::array<std::unique_ptr<rhi::Buffer>, 2> probeBuffers;
  std::array<std::unique_ptr<rhi::Buffer>, 2> screenProbeBuffers;
  bool bomUploaded = false;
  bool romaInitialized = false;
  std::array<bool, 2> probeInitialized{};
  std::array<bool, 2> screenProbeInitialized{};
  std::array<float, 16> previousViewProj{};
  std::array<float, 16> previousView{};
  std::array<float, 16> previousCameraWorld{};
  bool hasPreviousViewProj = false;
  std::uint64_t lastSceneGeneration = 0;
  std::uint64_t lastCameraIdentity = 0;
  std::uint32_t next = 0;
  std::uint32_t dirtyAxisMask = 0xFFFFU;
  std::uint32_t frameIndex = 0;
  std::uint32_t lightingVersion = 1;
  std::uint64_t bytes = 0;
  std::string_view refusal;

  [[nodiscard]] bool ready() const noexcept {
    const bool base = composition && romaRotatePipeline && worldProbeUpdatePipeline && compositionPipeline &&
                      bomBuffer && axisBuffer && romaBuffer && surfaceRectBuffer && surfaceAtlasBuffer &&
                      paramsBuffer && probeBuffers[0] && probeBuffers[1];
    if (!base) return false;
    return !screenProbeEnabled ||
           (screenProbeUpdatePipeline && screenParamsBuffer && screenProbeBuffers[0] && screenProbeBuffers[1]);
  }

  void retire() { *this = {}; }

  // Allocates all GPU objects under maxBudgetBytes. On failure, leaves empty with refusal set.
  [[nodiscard]] bool prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D extent,
                             const WorldProbeGridConfig& cfg, bool withAo, std::uint64_t maxBudgetBytes,
                             bool enableScreenProbe = false);

  // Writes host-visible parameter/table buffers and uploads DeviceLocal BOM + initial probe slots via submitCompute().
  [[nodiscard]] bool uploadInitialState(rhi::Device& device, std::span<const std::uint32_t> bomWords,
                                        std::span<const RomaAxisGpu> axes,
                                        std::span<const CornellRectGpu> surfaceRects,
                                        std::span<const std::uint16_t> packedRgba16fAtlas,
                                        std::span<const WorldProbeSlotGpu> initialSlots);

  void writeParams(const WorldProbeParamsGpu& params) noexcept;
  void writeScreenParams(const ScreenProbeParamsGpu& params) noexcept;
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

  [[nodiscard]] DeferredProbeWorldGiInput makeFrameInput(const WorldProbeComposePush& composePush) noexcept;

  void advanceFrame() noexcept;
};

}  // namespace atlantis::renderer
