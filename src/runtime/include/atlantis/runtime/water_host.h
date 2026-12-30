#pragma once

#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/water_surfaces.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <vector>

namespace atlantis::runtime {

// Per-frame immediate-mode water surface command (Spec 0281 / 0321 / 0335).
// `eulerRadians` follows world::Transform (pitch X, yaw Y, roll Z, composed as Ry * Rx * Rz).
struct WaterSurfaceCommand {
  std::array<float, 3> position{};
  std::array<float, 3> eulerRadians{};
  std::array<float, 2> halfExtents{16.0f, 16.0f};
  std::array<float, 3> shallowColor{0.08f, 0.34f, 0.38f};  // linear HDR RGB
  float shallowDepthMeters = 1.4f;
  std::array<float, 3> deepColor{0.02f, 0.08f, 0.14f};  // linear HDR RGB
  float maxOpacity = 0.94f;                             // [0, 1]
  std::array<float, 3> foamColor{0.82f, 0.88f, 0.92f};  // linear HDR RGB
  float foamIntensity = 0.85f;
  float depthAbsorption = 0.75f;
  float foamDepthMeters = 0.65f;
  float foamScale = 0.38f;
  float shoreWashSpeed = 2.2f;
  float waveScale = 0.32f;
  float waveStrength = 0.28f;
  float waveSpeed = 1.15f;
  float vertexWaveAmplitude = 0.04f;
  std::array<float, 2> flowDirection{0.0f, -1.0f};
  float refractionStrength = 0.018f;
  float fresnelBias = 0.02f;
  float roughness = 0.08f;
  float sunSpecularStrength = 1.35f;
  float timeSeconds = 0.0f;
  float edgeFadeDepth = 0.14f;
  // Spec 0321: inline SSR + IBL reflection controls (defaults preserve v1.15 output).
  float reflectionStrength = 0.0f;
  float reflectionMaxDistance = 60.0f;
  float reflectionThickness = 1.2f;
  float reflectionDistortion = 0.35f;
  std::int32_t sortOrder = 0;
  // Spec 0335 / ADR 0369: ripple normal map, flowmap, planar reflection, shore wetness & caustics.
  float normalMapScale = 0.18f;
  float normalMapStrength = 0.0f;
  float normalDetailScale = 1.73f;
  float normalFlowSpeed = 0.45f;
  std::uint32_t normalMapTextureHandle = 0;  // 0 = built-in 256x256 tileable ripple normal map
  std::uint32_t flowMapTextureHandle = 0;    // 0 = 1x1 neutral flow map
  float flowMapStrength = 0.0f;
  float flowCycleSpeed = 0.25f;
  float flowFoamBoost = 0.0f;
  float planarReflectionStrength = 0.0f;
  float planarReflectionDistortion = 0.035f;
  float wetnessHeightMeters = 0.0f;
  float wetnessDarkening = 0.45f;
  float wetnessRoughnessCap = 0.16f;
  float causticsStrength = 0.0f;
  float causticsScale = 0.45f;
};

struct PreparedWaterBatchPlan {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  std::uint32_t normalMapTextureHandle = 0;
  std::uint32_t flowMapTextureHandle = 0;
};

struct PreparedWaterCpuData {
  std::vector<atlantis::renderer::WaterSurfaceGpuRecord> records;
  std::vector<PreparedWaterBatchPlan> batches;
};

// Runtime-owned water host: generational linear textures, CPU culling/batching, and lazy GPU resources.
class WaterHost {
 public:
  static constexpr std::uint32_t kMaxWaterSurfaces = 16;
  static constexpr std::uint32_t kMaxTextures = 64;
  static constexpr std::uint32_t kMaxTextureDim = 2048;

  void setShaderPaths(std::string waterVertexSpirvPath, std::string waterFragmentSpirvPath,
                      std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath,
                      std::string waterGiFragmentSpirvPath = {});

  [[nodiscard]] std::optional<std::uint32_t> registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                  std::span<const std::uint8_t> rgbaPixels,
                                                                  bool generateMips = true);
  [[nodiscard]] bool releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device = nullptr);
  [[nodiscard]] bool isValidTextureHandle(std::uint32_t handle) const noexcept;
  [[nodiscard]] std::uint32_t liveTextureCount() const noexcept;

  [[nodiscard]] bool setWaterSurfaces(std::span<const WaterSurfaceCommand> commands);
  void clearWaterSurfaces() noexcept;
  [[nodiscard]] bool hasWaterSurfaces() const noexcept { return !commands_.empty(); }
  [[nodiscard]] std::size_t waterSurfaceCount() const noexcept { return commands_.size(); }

  static void composeSurfaceTransform(const std::array<float, 3>& position,
                                      const std::array<float, 3>& eulerRadians,
                                      const std::array<float, 2>& halfExtents,
                                      std::array<float, 16>& outSurfaceToWorld) noexcept;

  [[nodiscard]] PreparedWaterCpuData buildPreparedBatches(
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt,
      float rainRippleIntensity = 0.0f) const;
  [[nodiscard]] std::vector<atlantis::renderer::WaterSurfaceGpuRecord> buildPreparedRecords(
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt,
      float rainRippleIntensity = 0.0f) const;

  // Primary horizontal water plane requesting half-res planar reflection (Spec 0335 R4).
  [[nodiscard]] std::optional<atlantis::renderer::WaterPlanarRequest> primaryPlanarRequest() const noexcept;
  // Primary shoreline wetness band parameters for DeferredResolve (Spec 0335 R5).
  [[nodiscard]] atlantis::renderer::ViewWaterWetnessSettings primaryWetnessState() const noexcept;

  [[nodiscard]] std::optional<atlantis::renderer::WaterSurfacesInput> prepareForFrame(
      atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
      const std::array<float, 16>& cameraProjection,
      const std::optional<std::array<float, 16>>& primaryFrustumClip, bool needBlendContinuation,
      atlantis::rhi::HdrColorTarget* externalTransientHdr = nullptr,
      const std::array<float, 4>& planarScreenToUv = {}, float rainRippleIntensity = 0.0f);

  void releaseGpuResources(atlantis::rhi::Device* device = nullptr) noexcept;

 private:
  struct TextureSlot {
    std::uint32_t generation = 1;
    bool occupied = false;
    bool generateMips = true;
    std::uint32_t width = 0;
    std::uint32_t height = 0;
    std::vector<std::uint8_t> pendingPixels;
    std::unique_ptr<atlantis::rhi::SampledTexture> gpuTexture;
  };

  [[nodiscard]] static std::uint32_t encodeHandle(std::uint32_t index, std::uint32_t generation) noexcept {
    return (generation << 20u) | (index & 0xFFFFFu);
  }
  [[nodiscard]] static std::uint32_t handleIndex(std::uint32_t handle) noexcept { return handle & 0xFFFFFu; }
  [[nodiscard]] static std::uint32_t handleGeneration(std::uint32_t handle) noexcept { return handle >> 20u; }

  [[nodiscard]] bool uploadLinearTexture(atlantis::rhi::Device& device, std::uint32_t width, std::uint32_t height,
                                         std::span<const std::uint8_t> rgbaPixels, bool generateMips,
                                         bool renormalizeNormals, const char* debugName,
                                         std::unique_ptr<atlantis::rhi::SampledTexture>& outTexture);
  [[nodiscard]] bool ensureBaseGpuResources(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensurePipelinePools(atlantis::rhi::Device& device, std::size_t batchCount);
  [[nodiscard]] bool ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                                   bool needBlendContinuation);

  std::string waterVertexSpirvPath_;
  std::string waterFragmentSpirvPath_;
  std::string waterGiFragmentSpirvPath_;
  std::string copyVertexSpirvPath_;
  std::string copyFragmentSpirvPath_;

  std::array<TextureSlot, kMaxTextures> textureSlots_{};
  std::vector<std::unique_ptr<atlantis::rhi::SampledTexture>> retiredTextures_;
  std::vector<WaterSurfaceCommand> commands_;
  std::vector<atlantis::renderer::WaterSurfaceBatch> scratchBatches_;

  bool initFailed_ = false;
  std::vector<std::uint32_t> waterVertexSpirv_;
  std::vector<std::uint32_t> waterFragmentSpirv_;
  std::vector<std::uint32_t> waterGiFragmentSpirv_;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> repeatLinearSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> nearestSampler_;
  std::unique_ptr<atlantis::rhi::SampledTexture> fallbackEnvironmentCube_;
  std::unique_ptr<atlantis::rhi::SampledTexture> defaultNormalMap_;
  std::unique_ptr<atlantis::rhi::SampledTexture> defaultFlowMap_;
  std::unique_ptr<atlantis::rhi::Buffer> gridVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> gridIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> instanceBuffer_;
  std::unique_ptr<atlantis::rhi::Pipeline> copyPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> blendCopyPipeline_;
  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> waterPipelines_;
  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> waterGiPipelines_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> waterHdrTarget_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> blendContinuationTarget_;
  atlantis::rhi::Extent2D targetExtent_{};
};

}  // namespace atlantis::runtime
