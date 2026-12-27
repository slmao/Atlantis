#pragma once

#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>

#include <array>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <vector>

namespace atlantis::runtime {

// Spec 0336 R5 / ADR 0370: CPU-side descriptor for Deferred mesh-to-terrain base blending.
struct TerrainBaseBlendConfig {
  std::array<float, 2> boundsMinXZ{0.0f, 0.0f};
  std::array<float, 2> boundsMaxXZ{1.0f, 1.0f};
  float heightMinY = 0.0f;
  float heightMaxY = 1.0f;
  float blendHeightMeters = 0.6f;
  float blendStrength = 0.85f;
  float noiseScale = 0.35f;
  float contactDarkening = 0.25f;
  std::uint32_t width = 0;
  std::uint32_t height = 0;
};

// Owns GPU height/albedo maps and pre-resolve blend pipeline; zero steady-state per-frame alloc.
class TerrainBlendHost {
 public:
  static constexpr std::uint32_t kMaxDimension = 4096u;

  void setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath);

  [[nodiscard]] bool setBaseBlend(const TerrainBaseBlendConfig& config,
                                  std::span<const std::uint8_t> heightMaskRgba8,
                                  std::span<const std::uint8_t> albedoSrgbRgba8);
  void clearBaseBlend() noexcept;
  [[nodiscard]] bool hasBaseBlend() const noexcept { return active_; }
  [[nodiscard]] const TerrainBaseBlendConfig& config() const noexcept { return config_; }

  [[nodiscard]] std::optional<atlantis::renderer::DeferredTerrainBaseBlendInput> prepareForFrame(
      atlantis::rhi::Device& device);

  void releaseGpuResources(atlantis::rhi::Device* device) noexcept;

 private:
  [[nodiscard]] bool ensurePipelineAndSampler(atlantis::rhi::Device& device);
  [[nodiscard]] bool uploadPendingTextures(atlantis::rhi::Device& device);

  std::string vertexSpirvPath_;
  std::string fragmentSpirvPath_;
  bool initFailed_ = false;
  bool active_ = false;
  bool uploadDirty_ = false;
  TerrainBaseBlendConfig config_{};
  std::vector<std::uint8_t> pendingHeightMask_;
  std::vector<std::uint8_t> pendingAlbedo_;

  std::unique_ptr<atlantis::rhi::Pipeline> pipeline_;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::SampledTexture> heightMap_;
  std::unique_ptr<atlantis::rhi::SampledTexture> albedoMap_;
};

}  // namespace atlantis::runtime
