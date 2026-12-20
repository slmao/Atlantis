#include <atlantis/runtime/ui_render_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>

namespace atlantis::runtime {

namespace {

std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return {};
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4u);
  in.seekg(0, std::ios::beg);
  if (!in.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

bool isFiniteVertex(const atlantis::renderer::UiVertex& v) noexcept {
  return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.u) && std::isfinite(v.v) && std::isfinite(v.r) &&
         std::isfinite(v.g) && std::isfinite(v.b) && std::isfinite(v.a);
}

atlantis::rhi::Rect2D clampClipRect(const UiSubmittedBatch& b, atlantis::rhi::Extent2D bounds) noexcept {
  if (bounds.width == 0 || bounds.height == 0 || b.clipWidth == 0 || b.clipHeight == 0) return {0, 0, {0, 0}};
  const std::int64_t x0 = std::clamp<std::int64_t>(b.clipX, 0, bounds.width);
  const std::int64_t y0 = std::clamp<std::int64_t>(b.clipY, 0, bounds.height);
  const std::int64_t x1 = std::clamp<std::int64_t>(static_cast<std::int64_t>(b.clipX) + b.clipWidth, x0, bounds.width);
  const std::int64_t y1 = std::clamp<std::int64_t>(static_cast<std::int64_t>(b.clipY) + b.clipHeight, y0, bounds.height);
  return {static_cast<std::int32_t>(x0), static_cast<std::int32_t>(y0),
          {static_cast<std::uint32_t>(x1 - x0), static_cast<std::uint32_t>(y1 - y0)}};
}

}  // namespace

void UiRenderHost::setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath) {
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  fragmentSpirvPath_ = std::move(fragmentSpirvPath);
}

std::optional<std::uint32_t> UiRenderHost::registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                std::span<const std::uint8_t> rgbaPixels,
                                                                bool nearestFilter) {
  if (width == 0 || height == 0 || width > kMaxTextureDim || height > kMaxTextureDim) return std::nullopt;
  const std::size_t expectedBytes = static_cast<std::size_t>(width) * static_cast<std::size_t>(height) * 4u;
  if (rgbaPixels.size() != expectedBytes) return std::nullopt;

  for (std::uint32_t i = 0; i < kMaxTextures; ++i) {
    TextureSlot& slot = textureSlots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.nearestFilter = nearestFilter;
    slot.width = width;
    slot.height = height;
    slot.pendingPixels.assign(rgbaPixels.begin(), rgbaPixels.end());
    slot.gpuTexture.reset();
    return encodeHandle(i + 1u, slot.generation);
  }
  return std::nullopt;
}

bool UiRenderHost::releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device) {
  if (!isValidTextureHandle(handle)) return false;
  const std::uint32_t idx = handleIndex(handle) - 1u;
  TextureSlot& slot = textureSlots_[idx];
  if (slot.gpuTexture) {
    if (device != nullptr) {
      static_cast<void>(device->waitIdle());
      slot.gpuTexture.reset();
    } else {
      retiredTextures_.push_back(std::move(slot.gpuTexture));
    }
  }
  slot.pendingPixels.clear();
  slot.occupied = false;
  slot.width = 0;
  slot.height = 0;
  slot.generation = (slot.generation + 1u) & 0xFFFu;
  if (slot.generation == 0u) slot.generation = 1u;
  return true;
}

bool UiRenderHost::isValidTextureHandle(std::uint32_t handle) const noexcept {
  if (handle == 0u) return true;
  const std::uint32_t rawIdx = handleIndex(handle);
  if (rawIdx == 0u || rawIdx > kMaxTextures) return false;
  const TextureSlot& slot = textureSlots_[rawIdx - 1u];
  return slot.occupied && slot.generation == handleGeneration(handle);
}

std::uint32_t UiRenderHost::liveTextureCount() const noexcept {
  std::uint32_t count = 0;
  for (const TextureSlot& slot : textureSlots_)
    if (slot.occupied) ++count;
  return count;
}

bool UiRenderHost::submitBatches(atlantis::rhi::Extent2D displayExtent,
                                 std::span<const atlantis::renderer::UiVertex> vertices,
                                 std::span<const std::uint32_t> indices,
                                 std::span<const UiSubmittedBatch> batches) {
  if (batches.empty()) {
    clearBatches();
    return true;
  }
  if (vertices.empty() || indices.empty() || vertices.size() > kMaxVertices || indices.size() > kMaxIndices ||
      batches.size() > kMaxBatches) {
    return false;
  }
  for (const atlantis::renderer::UiVertex& v : vertices) {
    if (!isFiniteVertex(v)) return false;
  }
  const auto vertCount = static_cast<std::uint32_t>(vertices.size());
  for (std::uint32_t idx : indices) {
    if (idx >= vertCount) return false;
  }
  for (const UiSubmittedBatch& b : batches) {
    if (static_cast<std::size_t>(b.firstIndex) + b.indexCount > indices.size()) return false;
    if (b.blendMode != atlantis::renderer::UiBatchBlendMode::AlphaBlend &&
        b.blendMode != atlantis::renderer::UiBatchBlendMode::PremultipliedAlpha) {
      return false;
    }
    if (!isValidTextureHandle(b.textureHandle)) return false;
  }

  submittedDisplay_ = displayExtent;
  submittedVertices_.assign(vertices.begin(), vertices.end());
  submittedIndices_.assign(indices.begin(), indices.end());
  submittedBatches_.assign(batches.begin(), batches.end());
  return true;
}

void UiRenderHost::clearBatches() noexcept {
  submittedVertices_.clear();
  submittedIndices_.clear();
  submittedBatches_.clear();
  plannedGroups_.clear();
}

std::vector<UiPlannedBatchGroup> UiRenderHost::planGroups(std::span<const UiSubmittedBatch> batches,
                                                          atlantis::rhi::Extent2D clipBounds) {
  std::vector<UiPlannedBatchGroup> groups;
  for (const UiSubmittedBatch& b : batches) {
    if (b.indexCount == 0u) continue;
    const atlantis::rhi::Rect2D clip = clampClipRect(b, clipBounds);
    if (clip.extent.width == 0u || clip.extent.height == 0u) continue;

    auto findOrAddSlot = [](UiPlannedBatchGroup& g, std::uint32_t handle) -> std::optional<std::uint32_t> {
      if (handle == 0u) return 0u;
      for (std::uint32_t s = 1u; s < atlantis::renderer::kUiBatchMaxTextureSlots; ++s) {
        if (g.slotHandles[s] == handle) return s;
        if (g.slotHandles[s] == 0u) {
          g.slotHandles[s] = handle;
          return s;
        }
      }
      return std::nullopt;
    };

    if (groups.empty() || groups.back().blendMode != b.blendMode) {
      UiPlannedBatchGroup next;
      next.blendMode = b.blendMode;
      groups.push_back(std::move(next));
    }
    std::optional<std::uint32_t> slot = findOrAddSlot(groups.back(), b.textureHandle);
    if (!slot.has_value()) {
      UiPlannedBatchGroup next;
      next.blendMode = b.blendMode;
      slot = findOrAddSlot(next, b.textureHandle);
      groups.push_back(std::move(next));
    }
    groups.back().commands.push_back(atlantis::renderer::UiBatchDrawCommand{
        .firstIndex = b.firstIndex,
        .indexCount = b.indexCount,
        .textureSlot = *slot,
        .clip = clip,
    });
  }
  return groups;
}

bool UiRenderHost::uploadPendingTexture(atlantis::rhi::Device& device, TextureSlot& slot, const char* debugName) {
  (void)debugName;
  if (slot.pendingPixels.empty()) return slot.gpuTexture != nullptr;
  auto tex = device.createSampledTexture(
      {.extent = {slot.width, slot.height},
       .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
       .debugName = ATL_DEBUG_NAME(debugName)});
  auto staging = device.createBuffer(
      {.purpose = atlantis::rhi::BufferPurpose::Staging,
       .sizeBytes = slot.pendingPixels.size(),
       .debugName = ATL_DEBUG_NAME("ui_tex_staging")});
  auto submitTarget =
      device.createOffscreenTarget({.extent = {1u, 1u}, .debugName = ATL_DEBUG_NAME("ui_upload_target")});
  auto cmdList = device.createCommandList();
  if (tex.isErr() || staging.isErr() || submitTarget.isErr() || cmdList.isErr()) return false;

  std::memcpy(staging.value()->mappedData(), slot.pendingPixels.data(), slot.pendingPixels.size());
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("ui-tex-upload");
  const auto pass = builder.declarePass("ui-tex-upload");
  builder.writes(pass, res, atlantis::rhi::ResourceState::TransferDestination);
  atlantis::rhi::Buffer& stagingRef = *staging.value();
  atlantis::rhi::SampledTexture& destRef = *tex.value();
  builder.setExecute(pass, [&stagingRef, &destRef](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(stagingRef, destRef);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = &destRef,
                                    .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                  *cmdList.value());
  if (device.submit(std::move(cmdList.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr())
    return false;

  slot.gpuTexture = std::move(tex.value());
  slot.pendingPixels.clear();
  return true;
}

bool UiRenderHost::ensurePipelinePool(atlantis::rhi::Device& device, atlantis::rhi::Format format,
                                      std::size_t alphaCount, std::size_t premultCount) {
  FormatPipelines& pool = pipelines_[format];
  auto grow = [&](std::vector<std::unique_ptr<atlantis::rhi::Pipeline>>& vec, std::size_t needed,
                  atlantis::rhi::ColorBlendMode mode, const char* name) -> bool {
    (void)name;
    while (vec.size() < needed) {
      auto pipe = device.createPipeline(
          {.vertexShader = {.spirvWords = vertexSpirv_.data(), .wordCount = vertexSpirv_.size()},
           .fragmentShader = {.spirvWords = fragmentSpirv_.data(), .wordCount = fragmentSpirv_.size()},
           .vertexInputLayout = atlantis::renderer::uiVertexInputLayout(),
           .colorFormat = format,
           .pushConstantSizeBytes = atlantis::renderer::kUiBatchPushConstantSizeBytes,
           .sampledTextureBindingCount = atlantis::renderer::kUiBatchMaxTextureSlots,
           .hasCameraUniformBinding = false,
           .hasDepthAttachment = false,
           .colorBlendMode = mode,
           .debugName = ATL_DEBUG_NAME(name)});
      if (pipe.isErr()) return false;
      vec.push_back(std::move(pipe.value()));
    }
    return true;
  };
  return grow(pool.alphaPipelines, alphaCount, atlantis::rhi::ColorBlendMode::AlphaBlend, "pipeline:ui_batch_alpha") &&
         grow(pool.premultPipelines, premultCount, atlantis::rhi::ColorBlendMode::PremultipliedAlpha,
              "pipeline:ui_batch_premult");
}

bool UiRenderHost::prepareForFormat(atlantis::rhi::Device& device, atlantis::rhi::Format targetFormat) {
  if (submittedBatches_.empty() || initFailed_) return false;
  if (!retiredTextures_.empty()) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
  }

  if (!whiteTexture_) {
    vertexSpirv_ = loadSpirvWords(vertexSpirvPath_);
    fragmentSpirv_ = loadSpirvWords(fragmentSpirvPath_);
    if (vertexSpirv_.empty() || fragmentSpirv_.empty()) {
      ATLANTIS_LOG_WARN("UiRenderHost: ui_batch SPIR-V missing; batched UI disabled");
      initFailed_ = true;
      return false;
    }

    auto lin = device.createSampler({.filter = atlantis::rhi::Filter::Linear,
                                     .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                                     .debugName = ATL_DEBUG_NAME("ui_batch_linear_sampler")});
    auto near = device.createSampler({.filter = atlantis::rhi::Filter::Nearest,
                                      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                                      .debugName = ATL_DEBUG_NAME("ui_batch_nearest_sampler")});
    if (lin.isErr() || near.isErr()) {
      initFailed_ = true;
      return false;
    }
    TextureSlot whiteSlot;
    whiteSlot.width = 1u;
    whiteSlot.height = 1u;
    whiteSlot.pendingPixels = {255u, 255u, 255u, 255u};
    if (!uploadPendingTexture(device, whiteSlot, "ui_batch_white_1x1")) {
      initFailed_ = true;
      return false;
    }
    whiteTexture_ = std::move(whiteSlot.gpuTexture);
    linearSampler_ = std::move(lin.value());
    nearestSampler_ = std::move(near.value());
  }

  for (TextureSlot& slot : textureSlots_) {
    if (slot.occupied && !slot.pendingPixels.empty()) {
      if (!uploadPendingTexture(device, slot, "ui_batch_texture")) {
        ATLANTIS_LOG_WARN("UiRenderHost: failed uploading UI texture");
        return false;
      }
    }
  }

  // Ensure at least one pipeline exists for this format (pool grows dynamically during drawInto if >7 textures).
  if (!ensurePipelinePool(device, targetFormat, 1u, 0u)) {
    initFailed_ = true;
    return false;
  }
  return true;
}

void UiRenderHost::drawInto(atlantis::renderer::Renderer& renderer, atlantis::rhi::Device& device,
                            atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                            atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState) {
  if (submittedBatches_.empty() || !whiteTexture_ || !linearSampler_ || !nearestSampler_) return;

  const atlantis::rhi::Extent2D clipBounds = target.extent();
  plannedGroups_ = planGroups(submittedBatches_, clipBounds);
  if (plannedGroups_.empty()) return;

  std::size_t alphaNeed = 0;
  std::size_t premultNeed = 0;
  for (const UiPlannedBatchGroup& g : plannedGroups_) {
    if (g.blendMode == atlantis::renderer::UiBatchBlendMode::PremultipliedAlpha) ++premultNeed;
    else ++alphaNeed;
  }
  if (!ensurePipelinePool(device, target.format(), alphaNeed, premultNeed)) return;

  scratchDrawList_.display = submittedDisplay_.width > 0 ? submittedDisplay_ : clipBounds;
  scratchDrawList_.vertices = submittedVertices_;
  scratchDrawList_.indices = submittedIndices_;
  scratchDrawList_.groups.clear();
  scratchDrawList_.groups.reserve(plannedGroups_.size());

  FormatPipelines& pool = pipelines_.at(target.format());
  std::size_t alphaIdx = 0;
  std::size_t premultIdx = 0;
  for (const UiPlannedBatchGroup& pg : plannedGroups_) {
    atlantis::renderer::UiBatchGroup out;
    out.blendMode = pg.blendMode;
    out.pipeline = pg.blendMode == atlantis::renderer::UiBatchBlendMode::PremultipliedAlpha
                       ? pool.premultPipelines[premultIdx++].get()
                       : pool.alphaPipelines[alphaIdx++].get();
    for (std::uint32_t s = 0; s < atlantis::renderer::kUiBatchMaxTextureSlots; ++s) {
      const std::uint32_t h = pg.slotHandles[s];
      if (h != 0u && isValidTextureHandle(h)) {
        const TextureSlot& ts = textureSlots_[handleIndex(h) - 1u];
        out.textures[s] = ts.gpuTexture ? ts.gpuTexture.get() : whiteTexture_.get();
        out.samplers[s] = ts.nearestFilter ? nearestSampler_.get() : linearSampler_.get();
      } else {
        out.textures[s] = whiteTexture_.get();
        out.samplers[s] = linearSampler_.get();
      }
    }
    out.commands = pg.commands;
    scratchDrawList_.groups.push_back(std::move(out));
  }

  const auto ensureBuffer = [&](std::unique_ptr<atlantis::rhi::Buffer>& buf, atlantis::rhi::BufferPurpose purpose,
                                atlantis::rhi::IndexType indexType, std::size_t needed, const char* name) -> bool {
    (void)name;
    const std::size_t required = std::max<std::size_t>(needed, 4096u);
    if (buf && buf->sizeBytes() >= required) return true;
    std::size_t cap = buf ? buf->sizeBytes() : std::size_t{64 * 1024};
    while (cap < required) cap *= 2;
    auto created = device.createBuffer(
        {.purpose = purpose, .sizeBytes = cap, .indexType = indexType, .debugName = ATL_DEBUG_NAME(name)});
    if (created.isErr()) return false;
    buf = std::move(created.value());
    return true;
  };
  if (!ensureBuffer(vertexBuffer_, atlantis::rhi::BufferPurpose::Vertex, atlantis::rhi::IndexType::Uint16,
                    atlantis::renderer::uiBatchVertexBytes(scratchDrawList_), "ui_batch_vertices") ||
      !ensureBuffer(indexBuffer_, atlantis::rhi::BufferPurpose::Index, atlantis::rhi::IndexType::Uint32,
                    atlantis::renderer::uiBatchIndexBytes(scratchDrawList_), "ui_batch_indices")) {
    return;
  }

  const atlantis::renderer::UiBatchPassResources resources{
      .vertexBuffer = *vertexBuffer_,
      .indexBuffer = *indexBuffer_,
      .linearizeVertexColors = atlantis::renderer::SceneRenderPipeline::isSrgbFormat(target.format()),
  };
  renderer.drawUiBatches(commandList, target, incomingState, finalState, scratchDrawList_, resources);
}

void UiRenderHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr) static_cast<void>(device->waitIdle());
  indexBuffer_.reset();
  vertexBuffer_.reset();
  pipelines_.clear();
  retiredTextures_.clear();
  for (TextureSlot& slot : textureSlots_) {
    slot.gpuTexture.reset();
    slot.pendingPixels.clear();
    slot.occupied = false;
  }
  nearestSampler_.reset();
  linearSampler_.reset();
  whiteTexture_.reset();
  vertexSpirv_.clear();
  fragmentSpirv_.clear();
  clearBatches();
  initFailed_ = false;
}

}  // namespace atlantis::runtime
