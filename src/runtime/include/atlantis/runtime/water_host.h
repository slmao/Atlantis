#pragma once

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

// Per-frame immediate-mode water surface command (Spec 0281 R3 / ADR 0318 D3).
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
  // Spec 0314 / ADR 0348: inline water SSR + IBL reflection controls (defaults preserve v1.15 legacy output).
  float reflectionStrength = 0.0f;
  float reflectionMaxDistance = 60.0f;
  float reflectionThickness = 1.2f;
  float reflectionDistortion = 0.35f;
  std::int32_t sortOrder = 0;
};

// Runtime-owned water surface host (Spec 0281 R3 / ADR 0318 D3).
// Owns atomic per-frame command list, pure-CPU frustum culling/packing, and lazy GPU resources
// (0 B allocated until water surfaces are submitted). Frame-thread-only; not thread-safe.
class WaterHost {
 public:
  static constexpr std::uint32_t kMaxWaterSurfaces = 16;

  void setShaderPaths(std::string waterVertexSpirvPath, std::string waterFragmentSpirvPath,
                      std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath,
                      std::string waterGiFragmentSpirvPath = {});

  // Atomically validates and replaces active water surfaces; leaves existing list untouched on failure.
  [[nodiscard]] bool setWaterSurfaces(std::span<const WaterSurfaceCommand> commands);
  void clearWaterSurfaces() noexcept;
  [[nodiscard]] bool hasWaterSurfaces() const noexcept { return !commands_.empty(); }
  [[nodiscard]] std::size_t waterSurfaceCount() const noexcept { return commands_.size(); }

  // Pure-CPU column-major surface transform helper (unit XZ plane [-0.5, 0.5]^2 -> world).
  static void composeSurfaceTransform(const std::array<float, 3>& position,
                                      const std::array<float, 3>& eulerRadians,
                                      const std::array<float, 2>& halfExtents,
                                      std::array<float, 16>& outSurfaceToWorld) noexcept;

  // Pure-CPU frustum culling and deterministic sortOrder packing (unit-testable without GPU).
  [[nodiscard]] std::vector<atlantis::renderer::WaterSurfaceGpuRecord> buildPreparedRecords(
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt) const;

  // Lazily creates/resizes GPU water resources and prepares a borrowed WaterSurfacesInput valid until
  // the next prepareForFrame() or releaseGpuResources() call. Returns nullopt when no visible surfaces exist.
  [[nodiscard]] std::optional<atlantis::renderer::WaterSurfacesInput> prepareForFrame(
      atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
      const std::array<float, 16>& cameraProjection,
      const std::optional<std::array<float, 16>>& primaryFrustumClip, bool needBlendContinuation,
      atlantis::rhi::HdrColorTarget* externalTransientHdr = nullptr);

  void releaseGpuResources(atlantis::rhi::Device* device = nullptr) noexcept;

 private:
  [[nodiscard]] bool ensureBaseGpuResources(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                                   bool needBlendContinuation);

  std::string waterVertexSpirvPath_;
  std::string waterFragmentSpirvPath_;
  std::string waterGiFragmentSpirvPath_;
  std::string copyVertexSpirvPath_;
  std::string copyFragmentSpirvPath_;

  std::vector<WaterSurfaceCommand> commands_;

  bool initFailed_ = false;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> nearestSampler_;
  std::unique_ptr<atlantis::rhi::SampledTexture> fallbackEnvironmentCube_;
  std::unique_ptr<atlantis::rhi::Buffer> gridVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> gridIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> instanceBuffer_;
  std::unique_ptr<atlantis::rhi::Pipeline> copyPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> blendCopyPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> waterPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> waterGiPipeline_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> waterHdrTarget_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> blendContinuationTarget_;
  atlantis::rhi::Extent2D targetExtent_{};
};

}  // namespace atlantis::runtime
