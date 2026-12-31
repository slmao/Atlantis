#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <string_view>

namespace atlantis::renderer {

struct RenderPipelineShaderSet;
struct ViewCameraState;

// Spec 0349 / ADR 0383 D2: hard VRAM ceiling for Froxel SSBOs (128x72x64 x 3 x 8 B = 13.50 MiB).
inline constexpr std::uint64_t kVolumetricFogBudget = 16ULL * 1024 * 1024;
inline constexpr std::uint32_t kVolumetricFogGridZ = 64U;

inline constexpr std::uint32_t kVolFogFlagHasShadowMap = 1U << 0;
inline constexpr std::uint32_t kVolFogFlagHasLocalShadow = 1U << 1;
inline constexpr std::uint32_t kVolFogFlagHasWorldProbe = 1U << 2;
inline constexpr std::uint32_t kVolFogFlagHistoryValid = 1U << 3;
inline constexpr std::uint32_t kVolFogFlagBlackSky = 1U << 4;
inline constexpr std::uint32_t kVolFogFlagHasBom = 1U << 5;

struct ViewVolumetricFogSettings {
  bool enabled = false;
  float density = 0.0f;
  float anisotropy = 0.65f;
  std::array<float, 3> albedoRgb{0.90f, 0.92f, 0.96f};
  float extinctionScale = 1.0f;
  float heightBase = 0.0f;
  float heightFalloff = 0.15f;
  float maxDistance = 64.0f;
  float giContribution = 1.0f;
  float sunScatteringScale = 1.0f;
  float localLightScatteringScale = 1.0f;
  float temporalBlend = 0.85f;
  float affectSky = 1.0f;
  std::array<float, 3> ambientEmissionRgb{0.0f, 0.0f, 0.0f};

  [[nodiscard]] bool active() const noexcept { return enabled && density > 0.0f; }
};

struct VolumetricFogParamsGpu {
  std::array<float, 16> prevViewProj{};
  std::array<float, 16> currView{};
  std::array<float, 4> projParams{};
  std::array<float, 4> camPosAndMaxDist{};
  std::array<std::uint32_t, 4> gridAndFrame{};
  std::array<std::uint32_t, 4> flagsAndSlots{};
  std::array<float, 4> albedoAndDensity{};
  std::array<float, 4> heightAndPhase{};
  std::array<float, 4> scalesAndTemporal{};
  std::array<float, 4> ambientEmissionAndPad{};
};
static_assert(sizeof(VolumetricFogParamsGpu) == 256);

struct VolumetricFogComposePush {
  std::array<std::uint32_t, 4> gridAndFrame{};
  std::array<float, 4> depthParams{};
  std::array<float, 4> screenAndSky{};
  std::array<std::uint32_t, 4> flagsAndPad{};
};
static_assert(sizeof(VolumetricFogComposePush) == 64);

struct VolumetricFogRenderInput {
  rhi::ComputePipeline& injectPipeline;
  rhi::ComputePipeline& integratePipeline;
  rhi::Pipeline& composePipeline;
  rhi::Sampler& depthSampler;
  rhi::Buffer& paramsBuffer;
  rhi::Buffer& dummyWorldParamsBuffer;
  rhi::Buffer& dummyWorldSlotBuffer;
  rhi::Buffer& prevScatteringBuffer;
  rhi::Buffer& currScatteringBuffer;
  rhi::Buffer& integratedBuffer;
  rhi::ResourceState prevIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState currIncoming = rhi::ResourceState::Undefined;
  rhi::ResourceState integratedIncoming = rhi::ResourceState::Undefined;
  std::uint32_t gridX = 0;
  std::uint32_t gridY = 0;
  std::uint32_t gridZ = kVolumetricFogGridZ;
  VolumetricFogComposePush composePush{};
};

struct VolumetricFogGridDims {
  std::uint32_t x = 32;
  std::uint32_t y = 16;
  std::uint32_t z = kVolumetricFogGridZ;
};

[[nodiscard]] constexpr VolumetricFogGridDims computeVolumetricFogGridDims(rhi::Extent2D extent) noexcept {
  const auto align8 = [](std::uint32_t v) noexcept -> std::uint32_t { return (v + 7U) & ~7U; };
  const std::uint32_t rawX = (std::max(extent.width, 1U) + 11U) / 12U;
  const std::uint32_t rawY = (std::max(extent.height, 1U) + 11U) / 12U;
  return VolumetricFogGridDims{
      .x = std::clamp(align8(rawX), 32U, 128U),
      .y = std::clamp(align8(rawY), 16U, 72U),
      .z = kVolumetricFogGridZ,
  };
}

struct VolumetricFogResources {
  rhi::Extent2D extent{};
  VolumetricFogGridDims grid{};
  std::unique_ptr<rhi::ComputePipeline> injectPipeline;
  std::unique_ptr<rhi::ComputePipeline> integratePipeline;
  std::unique_ptr<rhi::Pipeline> composePipeline;
  std::unique_ptr<rhi::Sampler> depthSampler;
  std::unique_ptr<rhi::Buffer> paramsBuffer;
  std::unique_ptr<rhi::Buffer> dummyWorldParamsBuffer;
  std::unique_ptr<rhi::Buffer> dummyWorldSlotBuffer;
  std::array<std::unique_ptr<rhi::Buffer>, 2> scatteringBuffers;
  std::unique_ptr<rhi::Buffer> integratedBuffer;

  std::array<bool, 2> scatteringInitialized{};
  bool integratedInitialized = false;
  std::uint32_t writeIndex = 0;
  std::uint32_t frameIndex = 0;
  bool historyValid = false;
  std::array<float, 16> prevViewProj{};
  std::array<float, 16> prevWorld{};
  std::uint64_t lastSceneGeneration = 0;
  std::uint64_t lastCameraIdentity = 0;
  std::uint64_t bytes = 0;
  bool unavailable = false;
  std::string_view refusal;

  [[nodiscard]] bool ready() const noexcept {
    return injectPipeline != nullptr && integratePipeline != nullptr && composePipeline != nullptr &&
           depthSampler != nullptr && paramsBuffer != nullptr && dummyWorldParamsBuffer != nullptr &&
           dummyWorldSlotBuffer != nullptr && scatteringBuffers[0] != nullptr && scatteringBuffers[1] != nullptr &&
           integratedBuffer != nullptr;
  }

  void retire() noexcept {
    injectPipeline.reset();
    integratePipeline.reset();
    composePipeline.reset();
    depthSampler.reset();
    paramsBuffer.reset();
    dummyWorldParamsBuffer.reset();
    dummyWorldSlotBuffer.reset();
    scatteringBuffers[0].reset();
    scatteringBuffers[1].reset();
    integratedBuffer.reset();
    extent = {};
    grid = {};
    scatteringInitialized = {};
    integratedInitialized = false;
    writeIndex = 0;
    frameIndex = 0;
    historyValid = false;
    prevViewProj = {};
    prevWorld = {};
    lastSceneGeneration = 0;
    lastCameraIdentity = 0;
    bytes = 0;
    unavailable = false;
    refusal = {};
  }

  void resetHistory() noexcept {
    historyValid = false;
    frameIndex = 0;
  }

  [[nodiscard]] bool prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D ext,
                             bool isolated = false);

  [[nodiscard]] VolumetricFogRenderInput prepareFrame(const ViewVolumetricFogSettings& settings,
                                                      const ViewCameraState& unjitteredCamera,
                                                      rhi::Extent2D viewportExtent, bool hasShadowMap,
                                                      bool hasLocalShadow, bool hasWorldProbe, bool blackSkyBackground,
                                                      std::uint64_t sceneGeneration, std::uint64_t cameraIdentity,
                                                      bool allowTemporal, bool hasBom = false);

  void commitFrame(const ViewCameraState& unjitteredCamera, std::uint64_t sceneGeneration,
                   std::uint64_t cameraIdentity) noexcept;
};

}  // namespace atlantis::renderer
