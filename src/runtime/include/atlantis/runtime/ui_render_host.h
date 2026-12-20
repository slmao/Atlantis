#pragma once

#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/ui_overlay.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

struct SafeAreaInsets {
  float left = 0.0f;
  float top = 0.0f;
  float right = 0.0f;
  float bottom = 0.0f;
};

struct UiSubmittedBatch {
  std::uint32_t firstIndex = 0;
  std::uint32_t indexCount = 0;
  std::uint32_t textureHandle = 0;  // 0 = internal 1x1 white texture
  atlantis::renderer::UiBatchBlendMode blendMode = atlantis::renderer::UiBatchBlendMode::AlphaBlend;
  std::int32_t clipX = 0;
  std::int32_t clipY = 0;
  std::uint32_t clipWidth = 0;
  std::uint32_t clipHeight = 0;
};

struct UiPlannedBatchGroup {
  atlantis::renderer::UiBatchBlendMode blendMode = atlantis::renderer::UiBatchBlendMode::AlphaBlend;
  std::array<std::uint32_t, atlantis::renderer::kUiBatchMaxTextureSlots> slotHandles{};
  std::vector<atlantis::renderer::UiBatchDrawCommand> commands;
};

// Generational 8-slot RenderGraph UI batch host with zero-cost empty skip (Spec 0238 R4 / ADR 0279).
// Frame-thread-only; not thread-safe.
class UiRenderHost {
 public:
  static constexpr std::uint32_t kMaxTextures = 256;
  static constexpr std::uint32_t kMaxTextureDim = 4096;
  static constexpr std::uint32_t kMaxVertices = 262144;
  static constexpr std::uint32_t kMaxIndices = 393216;
  static constexpr std::uint32_t kMaxBatches = 4096;

  void setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath);

  [[nodiscard]] std::optional<std::uint32_t> registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                  std::span<const std::uint8_t> rgbaPixels,
                                                                  bool nearestFilter = false);
  [[nodiscard]] bool releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device = nullptr);
  [[nodiscard]] bool isValidTextureHandle(std::uint32_t handle) const noexcept;
  [[nodiscard]] std::uint32_t liveTextureCount() const noexcept;

  // Atomically validates and stores one frame's UI batches; returns false without altering live state on error.
  [[nodiscard]] bool submitBatches(atlantis::rhi::Extent2D displayExtent,
                                   std::span<const atlantis::renderer::UiVertex> vertices,
                                   std::span<const std::uint32_t> indices,
                                   std::span<const UiSubmittedBatch> batches);
  void clearBatches() noexcept;
  [[nodiscard]] bool hasBatches() const noexcept { return !submittedBatches_.empty(); }
  [[nodiscard]] std::size_t batchCount() const noexcept { return submittedBatches_.size(); }

  void setSafeAreaInsetsOverride(std::optional<SafeAreaInsets> insets) noexcept { safeAreaOverride_ = insets; }
  [[nodiscard]] SafeAreaInsets safeAreaInsets() const noexcept {
    return safeAreaOverride_.value_or(SafeAreaInsets{});
  }

  // Pure-CPU batch grouper splitting ordered draws into <=7-texture groups per blend mode (unit-testable).
  [[nodiscard]] static std::vector<UiPlannedBatchGroup> planGroups(
      std::span<const UiSubmittedBatch> batches, atlantis::rhi::Extent2D clipBounds);

  [[nodiscard]] bool prepareForFormat(atlantis::rhi::Device& device, atlantis::rhi::Format targetFormat);

  void drawInto(atlantis::renderer::Renderer& renderer, atlantis::rhi::Device& device,
                atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState);

  void releaseGpuResources(atlantis::rhi::Device* device = nullptr) noexcept;

 private:
  struct TextureSlot {
    std::uint32_t generation = 1;
    bool occupied = false;
    bool nearestFilter = false;
    std::uint32_t width = 0;
    std::uint32_t height = 0;
    std::vector<std::uint8_t> pendingPixels;
    std::unique_ptr<atlantis::rhi::SampledTexture> gpuTexture;
  };

  struct FormatPipelines {
    std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> alphaPipelines;
    std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> premultPipelines;
  };

  [[nodiscard]] static std::uint32_t encodeHandle(std::uint32_t index, std::uint32_t generation) noexcept {
    return (generation << 20u) | (index & 0xFFFFFu);
  }
  [[nodiscard]] static std::uint32_t handleIndex(std::uint32_t handle) noexcept { return handle & 0xFFFFFu; }
  [[nodiscard]] static std::uint32_t handleGeneration(std::uint32_t handle) noexcept { return handle >> 20u; }

  [[nodiscard]] bool uploadPendingTexture(atlantis::rhi::Device& device, TextureSlot& slot, const char* debugName);
  [[nodiscard]] bool ensurePipelinePool(atlantis::rhi::Device& device, atlantis::rhi::Format format,
                                        std::size_t alphaCount, std::size_t premultCount);

  std::string vertexSpirvPath_;
  std::string fragmentSpirvPath_;
  std::array<TextureSlot, kMaxTextures> textureSlots_{};
  std::vector<std::unique_ptr<atlantis::rhi::SampledTexture>> retiredTextures_;

  atlantis::rhi::Extent2D submittedDisplay_{};
  std::vector<atlantis::renderer::UiVertex> submittedVertices_;
  std::vector<std::uint32_t> submittedIndices_;
  std::vector<UiSubmittedBatch> submittedBatches_;
  std::vector<UiPlannedBatchGroup> plannedGroups_;
  atlantis::renderer::UiBatchDrawList scratchDrawList_;
  std::optional<SafeAreaInsets> safeAreaOverride_;

  bool initFailed_ = false;
  std::vector<std::uint32_t> vertexSpirv_;
  std::vector<std::uint32_t> fragmentSpirv_;
  std::unique_ptr<atlantis::rhi::SampledTexture> whiteTexture_;
  std::unique_ptr<atlantis::rhi::Sampler> linearSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> nearestSampler_;
  std::unordered_map<atlantis::rhi::Format, FormatPipelines> pipelines_;
  std::unique_ptr<atlantis::rhi::Buffer> vertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> indexBuffer_;
};

}  // namespace atlantis::runtime
