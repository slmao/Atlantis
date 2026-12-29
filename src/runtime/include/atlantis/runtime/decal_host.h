#pragma once

#include <atlantis/renderer/projected_decals.h>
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

// Per-frame immediate-mode projected ground decal command (Spec 0274 R4 / ADR 0311 D3).
// `eulerRadians` follows world::Transform (pitch X, yaw Y, roll Z, composed as Ry * Rx * Rz).
struct ProjectedDecalCommand {
  std::array<float, 3> position{};
  std::array<float, 3> eulerRadians{};
  std::array<float, 3> halfExtents{0.5f, 0.5f, 0.5f};
  std::array<float, 4> color{1.0f, 1.0f, 1.0f, 1.0f};  // linear HDR RGB + straight alpha [0, 1]
  std::array<float, 3> shapeParams{};
  float normalFadeMin = 0.25f;
  float verticalFade = 0.15f;
  std::array<float, 2> uvScale{1.0f, 1.0f};
  atlantis::renderer::DecalShape shape = atlantis::renderer::DecalShape::Quad;
  atlantis::renderer::DecalBlendMode blendMode = atlantis::renderer::DecalBlendMode::AlphaBlend;
  std::uint32_t textureHandle = 0;  // 0 = built-in 1x1 white sRGB texture
  std::int32_t sortOrder = 0;
};

struct PreparedDecalBatchPlan {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  atlantis::renderer::DecalBlendMode blendMode = atlantis::renderer::DecalBlendMode::AlphaBlend;
  std::uint32_t textureHandle = 0;
};

struct PreparedDecalCpuData {
  std::vector<atlantis::renderer::DecalGpuRecord> records;
  std::vector<PreparedDecalBatchPlan> batches;
};

// Spec 0346 / ADR 0380: Deferred PBR G-Buffer decal command (Albedo + Normal + Roughness/Metallic/AO).
struct DeferredPbrDecalCommand {
  std::array<float, 3> position{};
  std::array<float, 3> eulerRadians{};
  std::array<float, 3> halfExtents{0.5f, 0.5f, 0.5f};
  std::array<float, 4> baseColor{1.0f, 1.0f, 1.0f, 1.0f};  // linear albedo RGB + master opacity [0, 1]
  std::array<float, 3> shapeParams{};
  float normalFadeMin = 0.25f;
  float verticalFade = 0.15f;
  std::array<float, 2> uvScale{1.0f, 1.0f};
  float roughness = 0.8f;
  float metallic = 0.0f;
  float aoStrength = 1.0f;
  float normalStrength = 1.0f;
  float albedoWeight = 1.0f;
  float normalWeight = 1.0f;
  float pbrWeight = 1.0f;
  atlantis::renderer::DecalShape shape = atlantis::renderer::DecalShape::Quad;
  std::uint32_t receiverMask = atlantis::renderer::kDecalReceiverDefault;
  std::uint32_t albedoTextureHandle = 0;  // 0 = built-in 1x1 white sRGB
  std::uint32_t normalTextureHandle = 0;  // 0 = built-in 1x1 flat linear normal
  std::uint32_t armTextureHandle = 0;     // 0 = built-in 1x1 white linear (AO=1, R=1, M=1)
  std::int32_t sortOrder = 0;
};

struct PreparedPbrDecalBatchPlan {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  std::uint32_t albedoTextureHandle = 0;
  std::uint32_t normalTextureHandle = 0;
  std::uint32_t armTextureHandle = 0;
};

struct PreparedPbrDecalCpuData {
  std::vector<atlantis::renderer::PbrDecalGpuRecord> records;
  std::vector<PreparedPbrDecalBatchPlan> batches;
};

// Runtime-owned projected & Deferred PBR decal host (Spec 0274 / Spec 0346).
// Owns generational RGBA8 sRGB/linear decal textures, atomic per-frame command lists, pure-CPU OBB
// matrix/frustum/batch builders, and lazy GPU resources (0 B allocated until decals are submitted).
// Frame-thread-only; not thread-safe.
class DecalHost {
 public:
  static constexpr std::uint32_t kMaxTextures = 256;
  static constexpr std::uint32_t kMaxTextureDim = 2048;
  static constexpr std::uint32_t kMaxDecals = 2048;

  void setShaderPaths(std::string decalVertexSpirvPath, std::string decalFragmentSpirvPath,
                      std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath);
  void setDeferredPbrShaderPaths(std::string accumVertexSpirvPath, std::string accumFragmentSpirvPath,
                                 std::string fullscreenVertexSpirvPath, std::string applySurfaceFragmentSpirvPath,
                                 std::string applyShadingFragmentSpirvPath);

  [[nodiscard]] std::optional<std::uint32_t> registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                  std::span<const std::uint8_t> rgbaPixels,
                                                                  bool nearestFilter = false,
                                                                  bool linearColorSpace = false);
  [[nodiscard]] bool releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device = nullptr);
  [[nodiscard]] bool isValidTextureHandle(std::uint32_t handle) const noexcept;
  [[nodiscard]] std::uint32_t liveTextureCount() const noexcept;

  // Atomically validates and replaces the active decal list; leaves existing decals untouched on failure.
  [[nodiscard]] bool setDecals(std::span<const ProjectedDecalCommand> commands);
  void clearDecals() noexcept;
  [[nodiscard]] bool hasDecals() const noexcept { return !commands_.empty(); }
  [[nodiscard]] std::size_t decalCount() const noexcept { return commands_.size(); }

  // Atomically validates and replaces the active Deferred PBR decal list (Spec 0346).
  [[nodiscard]] bool setPbrDecals(std::span<const DeferredPbrDecalCommand> commands);
  void clearPbrDecals() noexcept;
  [[nodiscard]] bool hasPbrDecals() const noexcept { return !pbrCommands_.empty(); }
  [[nodiscard]] std::size_t pbrDecalCount() const noexcept { return pbrCommands_.size(); }

  // Pure-CPU OBB transform & analytical inverse helper (unit-testable without GPU).
  static void composeObbTransforms(const std::array<float, 3>& position, const std::array<float, 3>& eulerRadians,
                                   const std::array<float, 3>& halfExtents, std::array<float, 16>& outDecalToWorld,
                                   std::array<float, 16>& outWorldToDecal) noexcept;

  // Pure-CPU frustum culling, deterministic (sortOrder, blendMode, textureHandle) sorting, and batch coalescing.
  [[nodiscard]] PreparedDecalCpuData buildPreparedBatches(
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt) const;
  [[nodiscard]] PreparedPbrDecalCpuData buildPreparedPbrBatches(
      const std::optional<std::array<float, 16>>& primaryFrustumClip = std::nullopt) const;

  // Lazily creates/resizes GPU decal resources and prepares a borrowed ProjectedDecalsInput valid until
  // the next prepareForFrame() or releaseGpuResources() call. Returns nullopt when no visible decals exist.
  [[nodiscard]] std::optional<atlantis::renderer::ProjectedDecalsInput> prepareForFrame(
      atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
      const std::array<float, 16>& cameraProjection,
      const std::optional<std::array<float, 16>>& primaryFrustumClip, bool needBlendContinuation,
      atlantis::rhi::HdrColorTarget* externalTransientHdr = nullptr);

  // Lazily prepares Deferred PBR DBuffer GPU resources (Spec 0346). Supplies at most 2 lazy RGBA16F targets when
  // externalThirdTarget is provided (aliased with SceneRenderPipeline's HdrTransientPool).
  [[nodiscard]] std::optional<atlantis::renderer::DeferredPbrDecalsInput> prepareDeferredPbrForFrame(
      atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
      const std::array<float, 16>& cameraProjection,
      const std::optional<std::array<float, 16>>& primaryFrustumClip,
      atlantis::rhi::HdrColorTarget* externalThirdTarget = nullptr);

  void releaseGpuResources(atlantis::rhi::Device* device = nullptr) noexcept;

 private:
  struct TextureSlot {
    std::uint32_t generation = 1;
    bool occupied = false;
    bool nearestFilter = false;
    bool linearColorSpace = false;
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

  [[nodiscard]] bool uploadPendingTexture(atlantis::rhi::Device& device, TextureSlot& slot, const char* debugName);
  [[nodiscard]] bool ensureSharedGpuResources(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensureBaseGpuResources(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensurePipelinePools(atlantis::rhi::Device& device, std::size_t alphaCount,
                                         std::size_t additiveCount);
  [[nodiscard]] bool ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                                   bool needBlendContinuation);
  [[nodiscard]] bool ensureInstanceBuffer(atlantis::rhi::Device& device, std::size_t recordCount);
  [[nodiscard]] bool ensurePbrGpuResources(atlantis::rhi::Device& device);
  [[nodiscard]] bool ensurePbrAccumPool(atlantis::rhi::Device& device, std::size_t batchCount);
  [[nodiscard]] bool ensurePbrTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                                      bool needThirdTarget);
  [[nodiscard]] bool ensurePbrInstanceBuffer(atlantis::rhi::Device& device, std::size_t recordCount);

  std::string decalVertexSpirvPath_;
  std::string decalFragmentSpirvPath_;
  std::string copyVertexSpirvPath_;
  std::string copyFragmentSpirvPath_;
  std::string pbrAccumVertexSpirvPath_;
  std::string pbrAccumFragmentSpirvPath_;
  std::string pbrFullscreenVertexSpirvPath_;
  std::string pbrApplySurfaceFragmentSpirvPath_;
  std::string pbrApplyShadingFragmentSpirvPath_;

  std::array<TextureSlot, kMaxTextures> textureSlots_{};
  std::vector<std::unique_ptr<atlantis::rhi::SampledTexture>> retiredTextures_;
  std::vector<ProjectedDecalCommand> commands_;
  std::vector<DeferredPbrDecalCommand> pbrCommands_;

  // Reused per-frame scratch buffers (steady-state 0 heap allocations once warmed).
  std::vector<atlantis::renderer::ProjectedDecalBatch> scratchBatches_;
  std::vector<atlantis::renderer::DeferredPbrDecalBatch> scratchPbrBatches_;

  bool initFailed_ = false;
  bool pbrInitFailed_ = false;
  std::vector<std::uint32_t> decalVertexSpirv_;
  std::vector<std::uint32_t> decalFragmentSpirv_;
  std::vector<std::uint32_t> pbrAccumVertexSpirv_;
  std::vector<std::uint32_t> pbrAccumFragmentSpirv_;
  std::unique_ptr<atlantis::rhi::SampledTexture> whiteTexture_;
  std::unique_ptr<atlantis::rhi::SampledTexture> flatNormalTexture_;
  std::unique_ptr<atlantis::rhi::SampledTexture> linearWhiteTexture_;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> nearestSampler_;
  std::unique_ptr<atlantis::rhi::Buffer> cubeVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> cubeIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> instanceBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> pbrInstanceBuffer_;
  std::unique_ptr<atlantis::rhi::Pipeline> copyPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> blendCopyPipeline_;
  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> alphaPipelines_;
  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> additivePipelines_;
  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> pbrAccumPipelines_;
  std::unique_ptr<atlantis::rhi::Pipeline> pbrApplySurfacePipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> pbrApplyShadingPipeline_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> decalHdrTarget_;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> blendContinuationTarget_;
  std::array<std::unique_ptr<atlantis::rhi::HdrColorTarget>, 3> pbrDbufTargets_{};
  atlantis::rhi::Extent2D targetExtent_{};
  atlantis::rhi::Extent2D pbrTargetExtent_{};
};

}  // namespace atlantis::runtime
