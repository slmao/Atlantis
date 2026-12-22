#pragma once

#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/renderer/vfx_particles.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/runtime/vfx_evaluator.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::runtime {

// Pure-CPU per-view prepared particle plan (unit-testable without GPU; read-only on simulation state).
struct PreparedVfxBlendEntry {
  float sortDistanceSq = 0.0f;
  std::uint32_t instanceIndex = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  std::uint32_t textureHandle = 0U;
};

struct PreparedVfxAdditivePlan {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  std::uint32_t textureHandle = 0U;
};

struct PreparedVfxViewCpu {
  std::vector<renderer::VfxParticleInstance> instances;
  std::vector<PreparedVfxBlendEntry> blendEntries;
  std::vector<PreparedVfxAdditivePlan> additiveBatches;
  std::uint32_t visibleParticles = 0U;
  std::uint32_t culledParticles = 0U;
};

struct VfxRuntimeStats {
  std::uint32_t activeInstances = 0U;
  std::uint32_t activeEmitters = 0U;
  std::uint32_t liveParticles = 0U;
  std::uint32_t visibleParticles = 0U;
  std::uint32_t culledParticles = 0U;
  std::uint32_t peakLiveParticles = 0U;
  std::uint32_t lastBlendRuns = 0U;
  std::uint32_t lastAdditiveBatches = 0U;
  std::uint32_t uploadedBytes = 0U;
  std::uint64_t spawnRejected = 0U;
  std::uint64_t totalTicksStepped = 0U;
  std::uint64_t cumulativeParticleTicks = 0U;
};

// Runtime-owned VFX particle host (Spec 0278 R3 / ADR 0315 D2-D3).
// Owns generational compiled programs, generational RGBA8 sRGB textures, pure-CPU fixed-step
// VfxEvaluator, read-only per-view culling/sorting/batching, and lazy GPU resources (0 B until visible).
// Frame-thread-only; not thread-safe.
class VfxHost {
 public:
  static constexpr std::uint32_t kMaxPrograms = 128U;
  static constexpr std::uint32_t kMaxTextures = 128U;
  static constexpr std::uint32_t kMaxTextureDim = 2048U;

  void setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath);

  [[nodiscard]] std::optional<std::uint32_t> registerProgram(asset_system::VfxProgram program);
  [[nodiscard]] std::optional<std::uint32_t> registerProgramAvfx(std::span<const std::byte> avfxBytes);
  [[nodiscard]] bool releaseProgram(std::uint32_t handle) noexcept;
  [[nodiscard]] bool isValidProgramHandle(std::uint32_t handle) const noexcept;

  [[nodiscard]] std::optional<std::uint32_t> registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                  std::span<const std::uint8_t> rgbaPixels,
                                                                  bool nearestFilter = false);
  [[nodiscard]] bool releaseTexture(std::uint32_t handle, rhi::Device* device = nullptr);
  [[nodiscard]] bool isValidTextureHandle(std::uint32_t handle) const noexcept;

  void setSceneGeneration(std::uint64_t sceneGeneration) noexcept;
  void clearInstances() noexcept;

  [[nodiscard]] std::optional<std::uint64_t> playOneShot(std::uint32_t programHandle, const VfxTransform& transform,
                                                         std::uint32_t seedOverride = 0U,
                                                         bool useSeedOverride = false);
  [[nodiscard]] std::optional<std::uint64_t> playLooping(std::uint32_t programHandle, const VfxTransform& transform,
                                                         std::uint32_t seedOverride = 0U,
                                                         bool useSeedOverride = false);
  [[nodiscard]] bool stop(std::uint64_t instanceHandle, VfxStopMode mode);
  [[nodiscard]] bool setPaused(std::uint64_t instanceHandle, bool paused) noexcept;
  [[nodiscard]] bool setTransform(std::uint64_t instanceHandle, const VfxTransform& transform) noexcept;
  [[nodiscard]] bool setFloatParam(std::uint64_t instanceHandle, std::string_view paramId, float value) noexcept;
  [[nodiscard]] bool setColorParam(std::uint64_t instanceHandle, std::string_view paramId,
                                   const std::array<float, 3>& linearRgb) noexcept;

  void stepExactTicks(std::uint32_t tickCount);
  [[nodiscard]] std::uint32_t stepFixedSeconds(double deltaSeconds);

  [[nodiscard]] bool hasVisibleParticles() const noexcept { return evaluator_.snapshot().liveParticles > 0U; }
  [[nodiscard]] const VfxSimulationSnapshot& snapshot() const noexcept { return evaluator_.snapshot(); }
  [[nodiscard]] VfxEvaluator& evaluator() noexcept { return evaluator_; }
  [[nodiscard]] const VfxEvaluator& evaluator() const noexcept { return evaluator_; }
  [[nodiscard]] VfxRuntimeStats stats() const noexcept;

  // Pure-CPU per-view extraction (read-only on simulation state; never advances clocks or RNG).
  [[nodiscard]] PreparedVfxViewCpu buildPreparedViewCpu(
      const std::array<float, 3>& cameraWorldPosition,
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt) const;

  // Lazily allocates GPU quad/instance/pipeline resources and uploads this view's instances.
  // Returns std::nullopt with 0 B GPU allocations when no particles are visible.
  [[nodiscard]] std::optional<renderer::VfxRenderInput> prepareForFrame(
      rhi::Device& device, const std::array<float, 3>& cameraWorldPosition,
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt);

  void releaseGpuResources(rhi::Device* device = nullptr) noexcept;

 private:
  struct ProgramSlot {
    std::uint32_t generation = 1U;
    bool occupied = false;
    asset_system::VfxProgram program;
  };

  struct TextureSlot {
    std::uint32_t generation = 1U;
    bool occupied = false;
    bool nearestFilter = false;
    std::uint32_t width = 0U;
    std::uint32_t height = 0U;
    std::vector<std::uint8_t> pendingPixels;
    std::unique_ptr<rhi::SampledTexture> gpuTexture;
  };

  [[nodiscard]] static std::uint32_t encodeHandle(std::uint32_t index, std::uint32_t generation) noexcept {
    return (generation << 20U) | (index & 0xFFFFFU);
  }
  [[nodiscard]] static std::uint32_t handleIndex(std::uint32_t handle) noexcept { return handle & 0xFFFFFU; }
  [[nodiscard]] static std::uint32_t handleGeneration(std::uint32_t handle) noexcept { return handle >> 20U; }

  [[nodiscard]] bool ensureBaseGpuResources(rhi::Device& device);
  [[nodiscard]] bool ensurePipelinePools(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount);
  [[nodiscard]] bool ensureInstanceBuffer(rhi::Device& device, std::size_t instanceCount);
  [[nodiscard]] bool uploadPendingTexture(rhi::Device& device, TextureSlot& slot, const char* debugName);

  std::string vertexSpirvPath_;
  std::string fragmentSpirvPath_;

  std::array<ProgramSlot, kMaxPrograms> programSlots_{};
  std::array<TextureSlot, kMaxTextures> textureSlots_{};
  std::vector<std::unique_ptr<rhi::SampledTexture>> retiredTextures_;
  VfxEvaluator evaluator_{};

  // Scratch spans owned across the single Renderer::drawFrame() borrow.
  std::vector<renderer::VfxBlendParticleRef> scratchBlendRefs_;
  std::vector<renderer::VfxAdditiveBatch> scratchAdditiveBatches_;
  std::uint32_t lastVisibleParticles_ = 0U;
  std::uint32_t lastCulledParticles_ = 0U;
  std::uint32_t lastBlendRuns_ = 0U;
  std::uint32_t lastAdditiveBatches_ = 0U;
  std::uint32_t lastUploadedBytes_ = 0U;

  bool initFailed_ = false;
  std::vector<std::uint32_t> vertexSpirv_;
  std::vector<std::uint32_t> fragmentSpirv_;
  std::unique_ptr<rhi::SampledTexture> whiteTexture_;
  std::unique_ptr<rhi::Sampler> linearSampler_;
  std::unique_ptr<rhi::Sampler> nearestSampler_;
  std::unique_ptr<rhi::Buffer> quadVertexBuffer_;
  std::unique_ptr<rhi::Buffer> quadIndexBuffer_;
  std::unique_ptr<rhi::Buffer> instanceBuffer_;
  std::vector<std::unique_ptr<rhi::Pipeline>> blendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> additivePipelines_;
};

}  // namespace atlantis::runtime
