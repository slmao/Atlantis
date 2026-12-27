#pragma once

#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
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

// Spec 0341 R4 / ADR 0375: per-species procedural multi-blade foliage scatter parameters.
struct FoliageSpeciesConfig {
  float widthMeters = 0.45f;
  float heightMinMeters = 0.25f;
  float heightMaxMeters = 0.55f;
  float fadeStartMeters = 90.0f;
  float maxDistanceMeters = 140.0f;
  float windAmplitude = 0.22f;
  float rootTerrainBlend = 0.65f;
  float densityScale = 1.0f;
  std::array<float, 3> baseColorLinear{0.08f, 0.12f, 0.05f};
  std::array<float, 3> tipColorLinear{0.18f, 0.24f, 0.09f};
  float roughness = 0.72f;
  std::uint32_t bladeStyle = 0u;  // 0=meadow, 1=reed, 2=weed, 3=wheat
};

// Spec 0341 R4 / ADR 0375: CPU-side field descriptor for GPU compute-culled foliage scatter.
struct FoliageFieldConfig {
  std::array<float, 2> boundsMinXZ{0.0f, 0.0f};
  std::array<float, 2> boundsMaxXZ{1.0f, 1.0f};
  float heightMinY = 0.0f;
  float heightMaxY = 1.0f;
  float gridSpacingMeters = 0.60f;
  std::uint32_t gridHalfCells = 128u;
  std::uint32_t maxInstances = 65536u;
  float globalDensity = 1.0f;
  float normalUpBias = 0.65f;
  float rootAo = 0.42f;
  float windScale = 1.0f;
  std::uint32_t seed = 1337u;
  std::uint32_t width = 0u;
  std::uint32_t height = 0u;
  std::array<FoliageSpeciesConfig, 4> species{};
};

// Owns GPU height/density/albedo maps, static tuft VB/IB, compute/draw pipelines, and indirect buffers;
// steady-state per-frame update writes only the 400 B UBO (0 B heap allocation).
class FoliageFieldHost {
 public:
  static constexpr std::uint32_t kMaxDimension = 4096u;
  static constexpr std::uint32_t kMaxInstancesHardCap = 65536u;
  static constexpr std::uint32_t kMaxGridHalfCells = 256u;
  static constexpr std::uint32_t kTuftIndexCount = 63u;

  void setShaderPaths(std::string cullComputeSpirvPath, std::string vertexSpirvPath,
                      std::string deferredFragmentSpirvPath, std::string forwardFragmentSpirvPath);

  [[nodiscard]] bool setFoliageField(const FoliageFieldConfig& config,
                                     std::span<const std::uint8_t> heightMaskRgba8,
                                     std::span<const std::uint8_t> densityRgba8,
                                     std::span<const std::uint8_t> groundAlbedoSrgbRgba8);
  void clearFoliageField() noexcept;
  [[nodiscard]] bool hasFoliageField() const noexcept { return active_; }
  [[nodiscard]] const FoliageFieldConfig& config() const noexcept { return config_; }

  [[nodiscard]] std::optional<atlantis::renderer::DeferredFoliageScatterInput> prepareForFrame(
      atlantis::rhi::Device& device, const std::array<float, 16>& view, const std::array<float, 16>& projection,
      const std::array<float, 3>& cameraWorldPos);

  void releaseGpuResources(atlantis::rhi::Device* device) noexcept;

 private:
  [[nodiscard]] bool ensurePipelinesAndTuftMesh(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensureFieldBuffersAndTextures(atlantis::rhi::Device& device);

  std::string cullComputeSpirvPath_;
  std::string vertexSpirvPath_;
  std::string deferredFragmentSpirvPath_;
  std::string forwardFragmentSpirvPath_;
  bool initFailed_ = false;
  bool active_ = false;
  bool uploadDirty_ = false;
  FoliageFieldConfig config_{};
  std::vector<std::uint8_t> pendingHeightMask_;
  std::vector<std::uint8_t> pendingDensity_;
  std::vector<std::uint8_t> pendingAlbedo_;

  std::unique_ptr<atlantis::rhi::ComputePipeline> cullPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> deferredPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> forwardPipeline_;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::Buffer> tuftVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> tuftIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> fieldUniformBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> instanceBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> indirectBuffer_;
  std::uint32_t allocatedMaxInstances_ = 0u;
  std::unique_ptr<atlantis::rhi::SampledTexture> heightMaskMap_;
  std::unique_ptr<atlantis::rhi::SampledTexture> densityMap_;
  std::unique_ptr<atlantis::rhi::SampledTexture> groundAlbedoMap_;
};

}  // namespace atlantis::runtime
