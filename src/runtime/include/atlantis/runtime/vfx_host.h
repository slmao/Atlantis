#pragma once

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/renderer/vfx_particles.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/runtime/vfx_evaluator.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Pure-CPU per-view prepared particle & ribbon plan (unit-testable without GPU; read-only on simulation state).
struct PreparedVfxBlendEntry {
  float sortDistanceSq = 0.0f;
  std::uint32_t instanceIndex = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  std::uint32_t textureHandle = 0U;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

struct PreparedVfxAdditivePlan {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  std::uint32_t textureHandle = 0U;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

struct PreparedVfxRibbonPlan {
  float sortDistanceSq = 0.0f;
  std::uint32_t firstIndex = 0U;
  std::uint32_t indexCount = 0U;
  bool premultipliedAlpha = true;
  bool softDepthFade = false;
  std::uint32_t textureHandle = 0U;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

struct PreparedVfxMeshPlan {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  asset_system::VfxMeshShape meshShape = asset_system::VfxMeshShape::Cube;
  asset_system::AssetGuid customMeshAssetGuid{};
  bool premultipliedAlpha = true;
  std::uint32_t textureHandle = 0U;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

struct PreparedVfxViewCpu {
  std::vector<renderer::VfxParticleInstance> instances;
  std::vector<PreparedVfxBlendEntry> blendEntries;
  std::vector<PreparedVfxAdditivePlan> additiveBatches;
  std::vector<PreparedVfxBlendEntry> softBlendEntries;
  std::vector<PreparedVfxAdditivePlan> softAdditiveBatches;

  std::vector<renderer::VfxRibbonVertex> ribbonVertices;
  std::vector<std::uint32_t> ribbonIndices;
  std::vector<PreparedVfxRibbonPlan> blendRibbonBatches;
  std::vector<PreparedVfxRibbonPlan> additiveRibbonBatches;
  std::vector<PreparedVfxRibbonPlan> softBlendRibbonBatches;
  std::vector<PreparedVfxRibbonPlan> softAdditiveRibbonBatches;

  std::vector<renderer::VfxMeshInstance> meshInstances;
  std::vector<PreparedVfxMeshPlan> blendMeshBatches;
  std::vector<PreparedVfxMeshPlan> additiveMeshBatches;

  std::uint32_t visibleParticles = 0U;
  std::uint32_t culledParticles = 0U;
  std::uint32_t visibleRibbonStrips = 0U;
  std::uint32_t visibleMeshParticles = 0U;
  bool softParticlesDegraded = false;
};

enum class VfxGpuFallbackReason : std::uint8_t {
  None = 0,
  NoShaderPaths = 1,
  DeviceComputeUnsupported = 2,
  DepthNotSampleable = 3,
  ShaderLoadFailed = 4,
  PipelineInitFailed = 5,
  PoolCapacityExceeded = 6,
};

struct VfxGpuPoolFreeRange {
  std::uint32_t offset = 0U;
  std::uint32_t count = 0U;
};

struct VfxGpuPoolSlot {
  std::uint32_t slotOffset = 0U;
  std::uint32_t slotCapacity = 0U;
  std::uint32_t programHandle = 0U;
  bool forceReset = true;
};

// Bounded coalescing first-fit GPU particle pool allocator (Spec 0302 R2 / ADR 0337 D2).
// Pure-CPU and unit-testable without a Vulkan device.
class VfxGpuPoolAllocator {
 public:
  static constexpr std::uint32_t kDefaultMaxSlots = 262144U;

  explicit VfxGpuPoolAllocator(std::uint32_t maxSlots = kDefaultMaxSlots) noexcept
      : maxSlots_(maxSlots > 0U ? maxSlots : 1U) {}

  void setMaxSlots(std::uint32_t maxSlots) noexcept { maxSlots_ = maxSlots > 0U ? maxSlots : 1U; }
  [[nodiscard]] std::uint32_t maxSlots() const noexcept { return maxSlots_; }

  void pruneDeadKeys(const std::unordered_map<std::uint64_t, bool>& aliveKeys);
  void releaseProgramSlots(std::uint32_t programHandle);
  [[nodiscard]] std::uint32_t survivingStateHighWater() const noexcept;
  [[nodiscard]] VfxGpuPoolSlot* acquireOrFind(std::uint64_t key, std::uint32_t programHandle,
                                              std::uint32_t slotCapacity);
  [[nodiscard]] const VfxGpuPoolSlot* find(std::uint64_t key) const noexcept;
  [[nodiscard]] std::uint32_t highWater() const noexcept { return highWater_; }
  [[nodiscard]] std::size_t activeSlotCount() const noexcept { return slots_.size(); }
  [[nodiscard]] std::size_t freeRangeCount() const noexcept { return freeRanges_.size(); }
  [[nodiscard]] std::uint32_t activeAllocatedSlots() const noexcept;
  void markAllForceReset() noexcept;
  void clear() noexcept;

 private:
  void returnRange(std::uint32_t offset, std::uint32_t count);

  std::uint32_t maxSlots_ = kDefaultMaxSlots;
  std::uint32_t highWater_ = 0U;
  std::unordered_map<std::uint64_t, VfxGpuPoolSlot> slots_;
  std::vector<VfxGpuPoolFreeRange> freeRanges_;
};

struct VfxRuntimeStats {
  std::uint32_t activeInstances = 0U;
  std::uint32_t activeEmitters = 0U;
  std::uint32_t liveParticles = 0U;
  std::uint32_t liveRibbonPoints = 0U;
  std::uint32_t visibleParticles = 0U;
  std::uint32_t culledParticles = 0U;
  std::uint32_t peakLiveParticles = 0U;
  std::uint32_t lastBlendRuns = 0U;
  std::uint32_t lastAdditiveBatches = 0U;
  std::uint32_t lastRibbonBatches = 0U;
  std::uint32_t lastMeshBatches = 0U;
  std::uint32_t uploadedBytes = 0U;
  std::uint64_t spawnRejected = 0U;
  std::uint64_t subEmitterSpawns = 0U;
  std::uint64_t collisionEvents = 0U;
  std::uint64_t totalTicksStepped = 0U;
  std::uint64_t cumulativeParticleTicks = 0U;
  bool softParticlesDegraded = false;
  // Spec 0302 R2/R5/R7: Explicit CPU vs GPU particle counts, pool telemetry, and fallback reason.
  std::uint32_t cpuLiveParticles = 0U;
  std::uint32_t gpuEstimatedLiveParticles = 0U;
  std::uint32_t cpuVisibleParticles = 0U;
  std::uint32_t gpuEstimatedVisibleParticles = 0U;
  std::uint32_t gpuPoolHighWater = 0U;
  std::uint32_t gpuPoolCapacity = 0U;
  std::uint32_t gpuPoolReallocCount = 0U;
  std::uint32_t gpuPoolRejectedEmitters = 0U;
  VfxGpuFallbackReason gpuFallbackReason = VfxGpuFallbackReason::None;
};

// Spec 0323 R1 / ADR 0357 D1: Reserved meta1.y flag bits for frozen 560 B VfxGpuEmitterParams.
inline constexpr std::uint32_t kVfxGpuFlagWorldSpace = 1U << 0U;
inline constexpr std::uint32_t kVfxGpuFlagReset = 1U << 1U;
inline constexpr std::uint32_t kVfxGpuFlagStretched = 1U << 2U;
inline constexpr std::uint32_t kVfxGpuFlagDepthValid = 1U << 3U;
inline constexpr std::uint32_t kVfxGpuFlagFlipbookBlend = 1U << 4U;

// Pure-CPU GPU emitter parameter packer (unit-testable without a Vulkan device).
[[nodiscard]] renderer::VfxGpuEmitterParams packVfxGpuEmitterParams(
    const VfxSnapshotGpuEmitter& dispatch, std::uint32_t slotCapacity, bool doReset, rhi::Extent2D renderExtent,
    bool depthSampleable) noexcept;

// Runtime-owned VFX particle & ribbon host (Spec 0284 R3 / Spec 0285 R2-R5 / ADR 0321-0322).
// Owns generational compiled programs, generational RGBA8 sRGB textures, pure-CPU fixed-step
// VfxEvaluator, read-only per-view culling/sorting/tessellation, and lazy GPU resources (0 B until visible).
// Frame-thread-only; not thread-safe.
class VfxHost {
 public:
  static constexpr std::uint32_t kMaxPrograms = 128U;
  static constexpr std::uint32_t kMaxTextures = 128U;
  static constexpr std::uint32_t kMaxTextureDim = 2048U;

  void setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath);
  void setF2ShaderPaths(std::string softVertexSpirvPath, std::string softFragmentSpirvPath,
                        std::string ribbonVertexSpirvPath, std::string ribbonFragmentSpirvPath,
                        std::string ribbonSoftVertexSpirvPath, std::string ribbonSoftFragmentSpirvPath,
                        std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath);
  void setMeshShaderPaths(std::string meshVertexSpirvPath, std::string meshFragmentSpirvPath);
  void setGpuShaderPaths(std::string simComputeSpirvPath, std::string particleVertexSpirvPath,
                         std::string particleFragmentSpirvPath);
  // Spec 0336 / ADR 0370 D3: optional Windows-deferred WorldProbe GI fragment SPIR-V paths (b10/b11 Frag RO SSBOs).
  void setGiFragmentPaths(std::string particleGiFragmentSpirvPath, std::string particleSoftGiFragmentSpirvPath,
                          std::string ribbonGiFragmentSpirvPath, std::string ribbonSoftGiFragmentSpirvPath,
                          std::string meshGiFragmentSpirvPath, std::string gpuParticleGiFragmentSpirvPath);
  void configureDeviceCapabilities(bool computeSupported);
  void setMaxGpuPoolSlots(std::uint32_t maxSlots) noexcept { gpuPool_.setMaxSlots(maxSlots); }
  void setAssetCatalogPath(std::string catalogPath);

  [[nodiscard]] std::optional<std::uint32_t> registerProgram(asset_system::VfxProgram program);
  [[nodiscard]] std::optional<std::uint32_t> registerProgramAvfx(std::span<const std::byte> avfxBytes);
  [[nodiscard]] std::optional<std::uint32_t> registerProgramFromCatalog(
      const asset_system::AssetCatalog& catalog, const std::filesystem::path& catalogDir,
      const asset_system::AssetGuid& assetGuid);
  // Spec 0292 R1: Atomic live .avfx hot-reload (validates before swapping; preserves last-good program on error).
  [[nodiscard]] bool reloadProgram(std::uint32_t handle, asset_system::VfxProgram program);
  [[nodiscard]] bool reloadProgramAvfx(std::uint32_t handle, std::span<const std::byte> avfxBytes);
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

  [[nodiscard]] bool hasVisibleParticles() const noexcept {
    return evaluator_.snapshot().liveParticles > 0U || !evaluator_.snapshot().ribbons.empty() ||
           !evaluator_.snapshot().gpuEmitters.empty();
  }
  [[nodiscard]] bool hasSoftVfx() const noexcept { return evaluator_.snapshot().hasSoftVfx; }
  [[nodiscard]] bool hasGpuComputeVfx() const noexcept { return evaluator_.snapshot().hasGpuComputeVfx; }
  [[nodiscard]] bool needsSampleableDepth() const noexcept { return hasSoftVfx() || hasGpuComputeVfx(); }
  [[nodiscard]] const VfxSimulationSnapshot& snapshot() const noexcept { return evaluator_.snapshot(); }
  [[nodiscard]] VfxEvaluator& evaluator() noexcept { return evaluator_; }
  [[nodiscard]] const VfxEvaluator& evaluator() const noexcept { return evaluator_; }
  [[nodiscard]] const VfxGpuPoolAllocator& gpuPool() const noexcept { return gpuPool_; }
  [[nodiscard]] VfxGpuFallbackReason gpuFallbackReason() const noexcept { return gpuFallbackReason_; }
  [[nodiscard]] VfxRuntimeStats stats() const noexcept;

  // Pure-CPU per-view extraction & ribbon tessellation (read-only on simulation state; never advances clocks or RNG).
  [[nodiscard]] PreparedVfxViewCpu buildPreparedViewCpu(
      const std::array<float, 3>& cameraWorldPosition,
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt,
      bool depthSampleable = true) const;

  // Lazily allocates GPU resources and uploads this view's instances & ribbons.
  // Returns std::nullopt with 0 B GPU allocations when no visible VFX work exists.
  [[nodiscard]] std::optional<renderer::VfxRenderInput> prepareForFrame(
      rhi::Device& device, const std::array<float, 3>& cameraWorldPosition,
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt,
      rhi::Extent2D renderExtent = {0U, 0U}, bool depthSampleable = false,
      rhi::HdrColorTarget* externalTransientHdr = nullptr, bool enableProbeGi = false);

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

  struct ProceduralMeshGpu {
    std::unique_ptr<rhi::Buffer> vertexBuffer;
    std::unique_ptr<rhi::Buffer> indexBuffer;
    std::uint32_t indexCount = 0U;
  };

  struct CustomMeshCacheEntry {
    bool loadAttempted = false;
    ProceduralMeshGpu gpu;
  };

  [[nodiscard]] bool ensureBaseGpuResources(rhi::Device& device);
  [[nodiscard]] bool ensurePipelinePools(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount,
                                         bool enableProbeGi);
  [[nodiscard]] bool ensureSoftPipelinePools(rhi::Device& device, rhi::Extent2D extent, std::size_t softBlendCount,
                                             std::size_t softAdditiveCount, bool allocateHdrTarget = true,
                                             bool enableProbeGi = false);
  [[nodiscard]] bool ensureRibbonPipelinePools(rhi::Device& device, std::size_t hardBlendCount,
                                               std::size_t hardAddCount, std::size_t softBlendCount,
                                               std::size_t softAddCount, bool enableProbeGi = false);
  [[nodiscard]] bool ensureMeshGpuResources(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount,
                                            std::size_t instanceCount, std::uint32_t neededShapeMask,
                                            bool enableProbeGi = false);
  [[nodiscard]] const ProceduralMeshGpu* resolveCustomMeshGpu(rhi::Device& device,
                                                              const asset_system::AssetGuid& meshGuid);
  [[nodiscard]] bool ensureGpuComputeResources(rhi::Device& device, rhi::Extent2D extent, std::size_t emitterCount,
                                               std::uint32_t totalSlots, std::size_t blendTexCount,
                                               std::size_t addTexCount, std::uint32_t survivingHighWater,
                                               rhi::Buffer*& outPrevStateBuffer,
                                               rhi::ResourceState& outPrevStateIncoming,
                                               std::size_t& outMigrateBytes, bool& outBuffersRecreated,
                                               bool allocateHdrTarget = true, bool enableProbeGi = false);
  [[nodiscard]] bool ensureInstanceBuffer(rhi::Device& device, std::size_t instanceCount);
  [[nodiscard]] bool ensureRibbonBuffers(rhi::Device& device, std::size_t vertexCount, std::size_t indexCount);
  [[nodiscard]] bool uploadPendingTexture(rhi::Device& device, TextureSlot& slot, const char* debugName);
  [[nodiscard]] bool hasSoftShaderPaths() const noexcept {
    return !softVertexSpirvPath_.empty() && !softFragmentSpirvPath_.empty() &&
           !copyVertexSpirvPath_.empty() && !copyFragmentSpirvPath_.empty();
  }
  [[nodiscard]] bool hasMeshShaderPaths() const noexcept {
    return !meshVertexSpirvPath_.empty() && !meshFragmentSpirvPath_.empty();
  }
  [[nodiscard]] bool hasGpuShaderPaths() const noexcept {
    return !gpuSimComputeSpirvPath_.empty() && !gpuParticleVertexSpirvPath_.empty() &&
           !gpuParticleFragmentSpirvPath_.empty() && !copyVertexSpirvPath_.empty() && !copyFragmentSpirvPath_.empty();
  }

  std::string vertexSpirvPath_;
  std::string fragmentSpirvPath_;
  std::string softVertexSpirvPath_;
  std::string softFragmentSpirvPath_;
  std::string ribbonVertexSpirvPath_;
  std::string ribbonFragmentSpirvPath_;
  std::string ribbonSoftVertexSpirvPath_;
  std::string ribbonSoftFragmentSpirvPath_;
  std::string copyVertexSpirvPath_;
  std::string copyFragmentSpirvPath_;
  std::string meshVertexSpirvPath_;
  std::string meshFragmentSpirvPath_;
  std::string gpuSimComputeSpirvPath_;
  std::string gpuParticleVertexSpirvPath_;
  std::string gpuParticleFragmentSpirvPath_;
  std::string particleGiFragmentSpirvPath_;
  std::string softGiFragmentSpirvPath_;
  std::string ribbonGiFragmentSpirvPath_;
  std::string ribbonSoftGiFragmentSpirvPath_;
  std::string meshGiFragmentSpirvPath_;
  std::string gpuParticleGiFragmentSpirvPath_;
  std::string assetCatalogPath_;
  std::optional<asset_system::AssetCatalog> cachedCatalog_;

  std::array<ProgramSlot, kMaxPrograms> programSlots_{};
  std::array<TextureSlot, kMaxTextures> textureSlots_{};
  std::vector<std::unique_ptr<rhi::SampledTexture>> retiredTextures_;
  VfxEvaluator evaluator_{};

  // Scratch spans owned across the single Renderer::drawFrame() borrow.
  std::vector<renderer::VfxBlendParticleRef> scratchBlendRefs_;
  std::vector<renderer::VfxAdditiveBatch> scratchAdditiveBatches_;
  std::vector<renderer::VfxBlendParticleRef> scratchSoftBlendRefs_;
  std::vector<renderer::VfxAdditiveBatch> scratchSoftAdditiveBatches_;
  std::vector<renderer::VfxRibbonBatch> scratchBlendRibbonBatches_;
  std::vector<renderer::VfxRibbonBatch> scratchAdditiveRibbonBatches_;
  std::vector<renderer::VfxRibbonBatch> scratchSoftBlendRibbonBatches_;
  std::vector<renderer::VfxRibbonBatch> scratchSoftAdditiveRibbonBatches_;
  std::vector<renderer::VfxMeshBatch> scratchBlendMeshBatches_;
  std::vector<renderer::VfxMeshBatch> scratchAdditiveMeshBatches_;
  std::vector<renderer::VfxGpuComputeBatch> scratchGpuBatches_;
  std::vector<renderer::VfxGpuEmitterParams> scratchGpuParams_;

  std::uint32_t lastVisibleParticles_ = 0U;
  std::uint32_t lastCpuVisibleParticles_ = 0U;
  std::uint32_t lastGpuEstimatedVisibleParticles_ = 0U;
  std::uint32_t lastCulledParticles_ = 0U;
  std::uint32_t lastBlendRuns_ = 0U;
  std::uint32_t lastAdditiveBatches_ = 0U;
  std::uint32_t lastRibbonBatches_ = 0U;
  std::uint32_t lastMeshBatches_ = 0U;
  std::uint32_t lastUploadedBytes_ = 0U;
  bool lastSoftDegraded_ = false;
  bool deviceComputeSupported_ = true;
  VfxGpuFallbackReason gpuFallbackReason_ = VfxGpuFallbackReason::NoShaderPaths;

  bool initFailed_ = false;
  bool softInitFailed_ = false;
  bool ribbonInitFailed_ = false;
  bool meshInitFailed_ = false;
  bool gpuInitFailed_ = false;
  std::vector<std::uint32_t> vertexSpirv_;
  std::vector<std::uint32_t> fragmentSpirv_;
  std::vector<std::uint32_t> softVertexSpirv_;
  std::vector<std::uint32_t> softFragmentSpirv_;
  std::vector<std::uint32_t> ribbonVertexSpirv_;
  std::vector<std::uint32_t> ribbonFragmentSpirv_;
  std::vector<std::uint32_t> ribbonSoftVertexSpirv_;
  std::vector<std::uint32_t> ribbonSoftFragmentSpirv_;
  std::vector<std::uint32_t> copyVertexSpirv_;
  std::vector<std::uint32_t> copyFragmentSpirv_;
  std::vector<std::uint32_t> meshVertexSpirv_;
  std::vector<std::uint32_t> meshFragmentSpirv_;
  std::vector<std::uint32_t> gpuSimComputeSpirv_;
  std::vector<std::uint32_t> gpuParticleVertexSpirv_;
  std::vector<std::uint32_t> gpuParticleFragmentSpirv_;
  std::vector<std::uint32_t> particleGiFragmentSpirv_;
  std::vector<std::uint32_t> softGiFragmentSpirv_;
  std::vector<std::uint32_t> ribbonGiFragmentSpirv_;
  std::vector<std::uint32_t> ribbonSoftGiFragmentSpirv_;
  std::vector<std::uint32_t> meshGiFragmentSpirv_;
  std::vector<std::uint32_t> gpuParticleGiFragmentSpirv_;

  std::unique_ptr<rhi::SampledTexture> whiteTexture_;
  std::unique_ptr<rhi::Sampler> linearSampler_;
  std::unique_ptr<rhi::Sampler> nearestSampler_;
  std::unique_ptr<rhi::Buffer> quadVertexBuffer_;
  std::unique_ptr<rhi::Buffer> quadIndexBuffer_;
  std::unique_ptr<rhi::Buffer> instanceBuffer_;
  std::unique_ptr<rhi::Buffer> ribbonVertexBuffer_;
  std::unique_ptr<rhi::Buffer> ribbonIndexBuffer_;
  std::unique_ptr<rhi::Buffer> meshInstanceBuffer_;
  std::array<ProceduralMeshGpu, 5U> proceduralMeshes_{};  // indexed by static_cast<size_t>(VfxMeshShape)
  std::unordered_map<asset_system::AssetId, CustomMeshCacheEntry> customMeshes_;

  std::vector<std::unique_ptr<rhi::Pipeline>> blendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> additivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> softBlendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> softAdditivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonBlendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonAdditivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonSoftBlendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonSoftAdditivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> meshBlendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> meshAdditivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> blendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> additiveGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> softBlendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> softAdditiveGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonBlendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonAdditiveGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonSoftBlendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> ribbonSoftAdditiveGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> meshBlendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> meshAdditiveGiPipelines_;

  std::unique_ptr<rhi::Pipeline> softCopyPipeline_;
  std::unique_ptr<rhi::HdrColorTarget> softHdrTarget_;
  rhi::Extent2D softTargetExtent_{0U, 0U};

  // Spec 0291 R4 / Spec 0292 R2: lazy GPU compute simulation + indirect draw resources (0 B until visible).
  std::unique_ptr<rhi::ComputePipeline> gpuSimPipeline_;
  std::unique_ptr<rhi::Buffer> gpuParamsBuffer_;
  std::unique_ptr<rhi::Buffer> gpuStateBuffer_;
  std::unique_ptr<rhi::Buffer> retiredGpuStateBuffer_;
  std::unique_ptr<rhi::Buffer> gpuInstanceBuffer_;
  std::unique_ptr<rhi::Buffer> gpuIndirectBuffer_;
  std::unique_ptr<rhi::Buffer> gpuIndirectInitBuffer_;
  std::size_t gpuIndirectCapacity_ = 0U;
  std::uint32_t gpuPoolCapacity_ = 0U;
  std::uint32_t gpuPoolReallocCount_ = 0U;
  std::uint32_t gpuPoolRejectedEmitters_ = 0U;
  rhi::ResourceState gpuStateIncoming_ = rhi::ResourceState::Undefined;
  VfxGpuPoolAllocator gpuPool_{};
  std::unique_ptr<rhi::Pipeline> gpuCopyPipeline_;
  std::unique_ptr<rhi::HdrColorTarget> gpuHdrTarget_;
  rhi::Extent2D gpuTargetExtent_{0U, 0U};
  std::vector<std::unique_ptr<rhi::Pipeline>> gpuBlendPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> gpuAdditivePipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> gpuBlendGiPipelines_;
  std::vector<std::unique_ptr<rhi::Pipeline>> gpuAdditiveGiPipelines_;
};

}  // namespace atlantis::runtime
