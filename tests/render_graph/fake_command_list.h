#pragma once

#include <atlantis/rhi/command_list.h>

#include <atlantis/assert.h>

#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>

// Test-only rhi::CommandList implementation (Plan 0006 Section 13) that
// records which calls it received -- state, target identity, and order --
// for assertion, with no Vulkan device anywhere in this test binary.
namespace atlantis::render_graph::test {

struct RecordedTransition {
  const atlantis::rhi::RenderTarget* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

struct RecordedTextureTransition {
  const atlantis::rhi::Texture* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

struct RecordedSampledTextureTransition {
  const atlantis::rhi::SampledTexture* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

// Plan 0024 Milestone 2.
struct RecordedHdrColorTargetTransition {
  const atlantis::rhi::HdrColorTarget* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

// Plan 0027 Milestone 2 (ADR-0072 D-4).
struct RecordedShadowMapTransition {
  const atlantis::rhi::ShadowMap* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

struct RecordedBufferTransition {
  const atlantis::rhi::Buffer* target;
  atlantis::rhi::ResourceState before;
  atlantis::rhi::ResourceState after;
};

struct RecordedClear {
  const atlantis::rhi::RenderTarget* target;
  atlantis::rhi::ClearColorValue color;
};

struct RecordedCopyToBuffer {
  const atlantis::rhi::RenderTarget* source;
  const atlantis::rhi::Buffer* destination;
};

struct RecordedCopyBufferToTexture {
  const atlantis::rhi::Buffer* source;
  const atlantis::rhi::SampledTexture* destination;
};

struct RecordedBindTexture {
  std::uint32_t binding;
  const atlantis::rhi::SampledTexture* texture;
  const atlantis::rhi::Sampler* sampler;
};

// Plan 0024 Milestone 2.
struct RecordedHdrBindTexture {
  std::uint32_t binding;
  const atlantis::rhi::HdrColorTarget* texture;
  const atlantis::rhi::Sampler* sampler;
};

// Plan 0027 Milestone 2 (ADR-0072 D-4).
struct RecordedShadowMapBindTexture {
  std::uint32_t binding;
  const atlantis::rhi::ShadowMap* texture;
  const atlantis::rhi::Sampler* sampler;
};

// Also usable as a bindable "RenderTarget" stand-in in tests -- carries
// no real GPU resource, just an identity (label) and fixed extent/format
// so ResourceBinding::target has something concrete to point at.
class FakeRenderTarget final : public atlantis::rhi::RenderTarget {
 public:
  explicit FakeRenderTarget(std::string_view label, bool sampleable = false)
      : label_(label), sampleable_(sampleable) {}

  [[nodiscard]] atlantis::rhi::Extent2D extent() const override { return atlantis::rhi::Extent2D{1, 1}; }
  [[nodiscard]] atlantis::rhi::Format format() const override { return atlantis::rhi::Format::Bgra8Unorm; }
  [[nodiscard]] bool isSampleable() const noexcept override { return sampleable_; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
  bool sampleable_;
};

// Also usable as a bindable depth "Texture" stand-in in tests -- carries
// no real GPU resource, just an identity (label) and fixed extent/format.
class FakeTexture final : public atlantis::rhi::Texture {
 public:
  explicit FakeTexture(std::string_view label, bool sampled = false) : label_(label), sampled_(sampled) {}

  [[nodiscard]] atlantis::rhi::Extent2D extent() const override { return atlantis::rhi::Extent2D{1, 1}; }
  [[nodiscard]] atlantis::rhi::DepthFormat format() const override { return atlantis::rhi::DepthFormat::D32Sfloat; }
  [[nodiscard]] bool isSampleable() const override { return sampled_; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
  bool sampled_;
};

// Also usable as a bindable SampledTexture stand-in in tests -- carries
// no real GPU resource, just an identity (label) and fixed extent/format
// (Spec 0016).
class FakeSampledTexture final : public atlantis::rhi::SampledTexture {
 public:
  explicit FakeSampledTexture(std::string_view label) : label_(label) {}

  [[nodiscard]] atlantis::rhi::Extent2D extent() const override { return atlantis::rhi::Extent2D{1, 1}; }
  [[nodiscard]] atlantis::rhi::SampledTextureFormat format() const override {
    return atlantis::rhi::SampledTextureFormat::Rgba8Unorm;
  }
  [[nodiscard]] atlantis::rhi::SampledTextureDimension dimension() const override {
    return atlantis::rhi::SampledTextureDimension::Texture2D;
  }
  [[nodiscard]] std::uint32_t mipLevelCount() const override { return 1; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
};

// Also usable as a bindable HdrColorTarget stand-in in tests -- carries
// no real GPU resource, just an identity (label) and fixed extent/
// format (Plan 0024 Milestone 2).
class FakeHdrColorTarget final : public atlantis::rhi::HdrColorTarget {
 public:
  explicit FakeHdrColorTarget(std::string_view label, atlantis::rhi::Extent2D extent = {1, 1})
      : label_(label), extent_(extent) {}

  [[nodiscard]] atlantis::rhi::Extent2D extent() const override { return extent_; }
  [[nodiscard]] atlantis::rhi::HdrFormat format() const override { return atlantis::rhi::HdrFormat::Rgba16Float; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
  atlantis::rhi::Extent2D extent_;
};

// Also usable as a bindable ShadowMap stand-in in tests -- carries no
// real GPU resource, just an identity (label) and fixed extent/format
// (Plan 0027 Milestone 2).
class FakeShadowMap final : public atlantis::rhi::ShadowMap {
 public:
  explicit FakeShadowMap(std::string_view label) : label_(label) {}

  [[nodiscard]] atlantis::rhi::Extent2D extent() const override { return atlantis::rhi::Extent2D{1, 1}; }
  [[nodiscard]] atlantis::rhi::DepthFormat format() const override { return atlantis::rhi::DepthFormat::D32Sfloat; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
};

// Also usable as a bindable Sampler stand-in in tests -- carries no real
// GPU resource, just an identity (label) and fixed filter/address mode
// (Spec 0016).
class FakeSampler final : public atlantis::rhi::Sampler {
 public:
  explicit FakeSampler(std::string_view label) : label_(label) {}

  [[nodiscard]] atlantis::rhi::Filter filter() const override { return atlantis::rhi::Filter::Nearest; }
  [[nodiscard]] atlantis::rhi::AddressMode addressMode() const override {
    return atlantis::rhi::AddressMode::ClampToEdge;
  }
  [[nodiscard]] atlantis::rhi::MipFilter mipFilter() const override { return atlantis::rhi::MipFilter::Nearest; }
  [[nodiscard]] float minLod() const override { return 0.0F; }
  [[nodiscard]] float maxLod() const override { return 0.0F; }
  [[nodiscard]] std::string_view label() const { return label_; }

 private:
  std::string label_;
};

// Also usable as a bindable Buffer/Pipeline stand-in in tests -- carries
// no real GPU resource. FakeCommandList's own bind*()/pushConstant()/
// drawIndexed() overrides only ever record a call's pointer/byte
// arguments, never invoke a virtual method on the bound object, so these
// stand-ins never need a real backing allocation.
class FakeBuffer final : public atlantis::rhi::Buffer {
 public:
  // Spec 0039/ADR-0086: indexType defaults, so every existing
  // FakeBuffer(purpose, sizeBytes) construction -- all of them, here and
  // in tests/renderer/renderer_ownership_tests.cpp -- is unchanged.
  FakeBuffer(atlantis::rhi::BufferPurpose purpose, std::size_t sizeBytes,
             atlantis::rhi::IndexType indexType = atlantis::rhi::IndexType::Uint16)
      : purpose_(purpose), sizeBytes_(sizeBytes), indexType_(indexType) {
    storage_.resize(sizeBytes);
  }

  [[nodiscard]] atlantis::rhi::BufferPurpose purpose() const override { return purpose_; }
  [[nodiscard]] std::size_t sizeBytes() const override { return sizeBytes_; }
  [[nodiscard]] void* mappedData() override { return storage_.data(); }

  // Same precondition as the real VulkanBuffer's own accessor -- a fake
  // that answered where the real one aborts would hide exactly the
  // misuse ruling O2 exists to surface.
  [[nodiscard]] atlantis::rhi::IndexType indexType() const override {
    ATLANTIS_CHECK(purpose_ == atlantis::rhi::BufferPurpose::Index);
    return indexType_;
  }

 private:
  atlantis::rhi::BufferPurpose purpose_;
  std::size_t sizeBytes_;
  atlantis::rhi::IndexType indexType_;
  std::vector<std::byte> storage_;
};

class FakePipeline final : public atlantis::rhi::Pipeline {
 public:
  FakePipeline() = default;
};

struct RecordedBeginRendering {
  const atlantis::rhi::RenderTarget* color;
  const atlantis::rhi::Texture* depth;  // nullptr if this scope had no depth attachment
  atlantis::rhi::ClearColorValue colorClear;
  float depthClear;
  // Plan 0066 P3 (ADR-0133): Clear for the four-parameter call.
  atlantis::rhi::AttachmentLoad colorLoad = atlantis::rhi::AttachmentLoad::Clear;
  atlantis::rhi::AttachmentLoad depthLoad = atlantis::rhi::AttachmentLoad::Clear;
};

// Plan 0024 Milestone 2 -- the HdrColorTarget-shaped beginRendering()
// overload's own recording, kept separate from RecordedBeginRendering
// above (a distinct target type), mirroring RecordedSampledTextureTransition's
// own "separate struct, not a shared/variant one" precedent.
struct RecordedBeginRenderingHdr {
  const atlantis::rhi::HdrColorTarget* color;
  const atlantis::rhi::Texture* depth;
  atlantis::rhi::ClearColorValue colorClear;
  float depthClear;
  atlantis::rhi::AttachmentLoad colorLoad = atlantis::rhi::AttachmentLoad::Clear;
  bool readOnlyDepth = false;
};

// Plan 0027 Milestone 2 (ADR-0072 D-4) -- genuinely depth-only, unlike
// RecordedBeginRendering/RecordedBeginRenderingHdr above, which both
// always carry a color target.
struct RecordedBeginRenderingShadowMap {
  const atlantis::rhi::ShadowMap* depth;
  float depthClear;
};

struct RecordedPushConstant {
  std::size_t sizeBytes;
};

// Plan 0056 P4: the sampled-offscreen-target bindTexture() overload and the
// ranged drawIndexed().
struct RecordedRenderTargetBindTexture {
  std::uint32_t binding;
  const atlantis::rhi::RenderTarget* target;
  const atlantis::rhi::Sampler* sampler;
};
// Spec 0059 / ADR-0115: regions are logged apart from `events` (existing tests
// assert exact `events` sequences), each with the number of `events` recorded
// before it, so a test can relate a region to the commands around it.
struct RecordedRegionEvent {
  bool begin;
  std::string name;  // empty for an end
  std::size_t eventIndex;
};
struct RecordedRangedDraw {
  std::uint32_t indexCount;
  std::uint32_t firstIndex;
  std::int32_t vertexOffset;
};

// Spec 0007 / Plan 0007 Section 15: extended to record the new attachment-
// scoping and draw-call methods (beginRendering/endRendering/bindPipeline/
// bindVertexBuffer/bindIndexBuffer/bindUniformBuffer/pushConstant/
// drawIndexed) so GPU-independent tests (attachment_execution_tests.cpp,
// renderer_ownership_tests.cpp) can assert on them with no Vulkan device
// anywhere in this test binary.
class FakeCommandList final : public atlantis::rhi::CommandList {
 public:
  void beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::HdrColorTarget& response,
      atlantis::rhi::HdrColorTarget& fallback, atlantis::rhi::Texture& depth,
      atlantis::rhi::ClearColorValue clear, float depthClear) override {
    threeColorAttachments = {&color, &response, &fallback};
    beginRendering(color, &depth, clear, depthClear);
  }
  void beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::HdrColorTarget& second,
      atlantis::rhi::HdrColorTarget& third, atlantis::rhi::ClearColorValue clear) override {
    threeColorAttachments = {&color, &second, &third};
    beginRendering(color, nullptr, clear, 1.0f);
  }

  std::vector<atlantis::rhi::HdrColorTarget*> threeColorAttachments;
  void beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture& depth,
                                    atlantis::rhi::ClearColorValue clear) override {
    readOnlyDepth = &depth;
    beginRendering(color, &depth, clear, 1.0f);
  }
  void beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture& depth,
                                    atlantis::rhi::ClearColorValue clear,
                                    atlantis::rhi::AttachmentLoad colorLoad) override {
    readOnlyDepth = &depth;
    beginRenderingHdrCalls.push_back(RecordedBeginRenderingHdr{&color, &depth, clear, 1.0f, colorLoad, true});
    events.push_back(EventKind::BeginRenderingHdr);
  }

  atlantis::rhi::Texture* readOnlyDepth = nullptr;
  void transitionResource(atlantis::rhi::RenderTarget& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override {
    transitions.push_back(RecordedTransition{&target, before, after});
    events.push_back(EventKind::Transition);
  }

  void transitionResource(atlantis::rhi::Texture& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override {
    textureTransitions.push_back(RecordedTextureTransition{&target, before, after});
    events.push_back(EventKind::TextureTransition);
  }

  void transitionResource(atlantis::rhi::SampledTexture& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override {
    sampledTextureTransitions.push_back(RecordedSampledTextureTransition{&target, before, after});
    events.push_back(EventKind::SampledTextureTransition);
  }

  // Plan 0024 Milestone 2.
  void transitionResource(atlantis::rhi::HdrColorTarget& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override {
    hdrColorTargetTransitions.push_back(RecordedHdrColorTargetTransition{&target, before, after});
    events.push_back(EventKind::HdrColorTargetTransition);
  }

  // Plan 0027 Milestone 2.
  void transitionResource(atlantis::rhi::ShadowMap& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override {
    shadowMapTransitions.push_back(RecordedShadowMapTransition{&target, before, after});
    events.push_back(EventKind::ShadowMapTransition);
  }

  void transitionResource(atlantis::rhi::Buffer& target, atlantis::rhi::ResourceState before,
                          atlantis::rhi::ResourceState after) override {
    bufferTransitions.push_back(RecordedBufferTransition{&target, before, after});
    events.push_back(EventKind::BufferTransition);
  }

  void clearColor(atlantis::rhi::RenderTarget& target, atlantis::rhi::ClearColorValue color) override {
    clears.push_back(RecordedClear{&target, color});
    events.push_back(EventKind::Clear);
  }

  void beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear) override {
    beginRenderingCalls.push_back(RecordedBeginRendering{&color, depth, colorClear, depthClear});
    events.push_back(EventKind::BeginRendering);
  }

  // Plan 0066 P3 (ADR-0133 D1): recorded as the same event, with its loads.
  void beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear,
                       atlantis::rhi::AttachmentLoad colorLoad, atlantis::rhi::AttachmentLoad depthLoad) override {
    beginRenderingCalls.push_back(RecordedBeginRendering{&color, depth, colorClear, depthClear, colorLoad, depthLoad});
    events.push_back(EventKind::BeginRendering);
  }

  // Plan 0024 Milestone 2; widened by Spec 0330 for HdrColorTarget AttachmentLoad::Load.
  void beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear) override {
    beginRenderingHdrCalls.push_back(RecordedBeginRenderingHdr{&color, depth, colorClear, depthClear});
    events.push_back(EventKind::BeginRenderingHdr);
  }
  void beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear,
                       atlantis::rhi::AttachmentLoad colorLoad) override {
    beginRenderingHdrCalls.push_back(RecordedBeginRenderingHdr{&color, depth, colorClear, depthClear, colorLoad, false});
    events.push_back(EventKind::BeginRenderingHdr);
  }

  // Plan 0027 Milestone 2 -- depth-only, no color parameter at all.
  void beginRendering(atlantis::rhi::ShadowMap& depth, float depthClear) override {
    beginRenderingShadowMapCalls.push_back(RecordedBeginRenderingShadowMap{&depth, depthClear});
    events.push_back(EventKind::BeginRenderingShadowMap);
  }

  void endRendering() override { events.push_back(EventKind::EndRendering); }

  void bindPipeline(atlantis::rhi::Pipeline& pipeline) override {
    boundPipelines.push_back(&pipeline);
    events.push_back(EventKind::BindPipeline);
  }

  void bindVertexBuffer(atlantis::rhi::Buffer& buffer) override {
    boundVertexBuffers.push_back(&buffer);
    events.push_back(EventKind::BindVertexBuffer);
  }

  void bindIndexBuffer(atlantis::rhi::Buffer& buffer) override {
    boundIndexBuffers.push_back(&buffer);
    events.push_back(EventKind::BindIndexBuffer);
  }

  void bindUniformBuffer(atlantis::rhi::Buffer& buffer) override {
    boundUniformBuffers.push_back(&buffer);
    events.push_back(EventKind::BindUniformBuffer);
  }

  void bindTexture(std::uint32_t binding, const atlantis::rhi::SampledTexture& texture,
                   const atlantis::rhi::Sampler& sampler) override {
    boundTextures.push_back(RecordedBindTexture{binding, &texture, &sampler});
    events.push_back(EventKind::BindTexture);
  }

  // Plan 0024 Milestone 2.
  void bindTexture(std::uint32_t binding, const atlantis::rhi::HdrColorTarget& texture,
                   const atlantis::rhi::Sampler& sampler) override {
    boundHdrTextures.push_back(RecordedHdrBindTexture{binding, &texture, &sampler});
    events.push_back(EventKind::BindHdrTexture);
  }

  // Plan 0027 Milestone 2.
  void bindTexture(std::uint32_t binding, const atlantis::rhi::ShadowMap& texture,
                   const atlantis::rhi::Sampler& sampler) override {
    boundShadowMapTextures.push_back(RecordedShadowMapBindTexture{binding, &texture, &sampler});
    events.push_back(EventKind::BindShadowMapTexture);
  }

  void pushConstant(const void* data, std::size_t sizeBytes) override {
    const auto* bytes = static_cast<const std::byte*>(data);
    pushConstants.push_back(RecordedPushConstant{sizeBytes});
    pushConstantData.emplace_back(bytes, bytes + sizeBytes);
    events.push_back(EventKind::PushConstant);
  }

  void drawIndexed(std::uint32_t indexCount) override {
    drawIndexedCounts.push_back(indexCount);
    events.push_back(EventKind::DrawIndexed);
  }

  // Plan 0056 P4.
  void bindTexture(std::uint32_t binding, const atlantis::rhi::RenderTarget& sampledTarget,
                   const atlantis::rhi::Sampler& sampler) override {
    boundRenderTargetTextures.push_back(RecordedRenderTargetBindTexture{binding, &sampledTarget, &sampler});
    events.push_back(EventKind::BindRenderTargetTexture);
  }

  void bindDepthTexture(std::uint32_t binding, const atlantis::rhi::Texture& depth,
                        const atlantis::rhi::Sampler& sampler) override {
    boundDepthTextures.push_back({binding, &depth, &sampler});
  }

  struct RecordedDepthBindTexture {
    std::uint32_t binding;
    const atlantis::rhi::Texture* depth;
    const atlantis::rhi::Sampler* sampler;
  };
  std::vector<RecordedDepthBindTexture> boundDepthTextures;

  void setScissor(atlantis::rhi::Rect2D rect) override {
    scissors.push_back(rect);
    events.push_back(EventKind::SetScissor);
  }

  void setViewport(atlantis::rhi::Rect2D rect) override { viewports.push_back(rect); }

  std::vector<atlantis::rhi::Rect2D> viewports;

  void drawIndexed(std::uint32_t indexCount, std::uint32_t firstIndex, std::int32_t vertexOffset) override {
    rangedDraws.push_back(RecordedRangedDraw{indexCount, firstIndex, vertexOffset});
    events.push_back(EventKind::DrawIndexedRange);
  }

  struct RecordedInstancedDraw {
    std::uint32_t indexCount;
    std::uint32_t instanceCount;
    std::uint32_t firstIndex;
    std::int32_t vertexOffset;
    std::uint32_t firstInstance;
  };

  void bindInstanceBuffer(atlantis::rhi::Buffer& buffer) override {
    boundInstanceBuffers.push_back(&buffer);
    events.push_back(EventKind::BindInstanceBuffer);
  }

  void bindSecondaryVertexBuffer(atlantis::rhi::Buffer& buffer) override {
    boundSecondaryVertexBuffers.push_back(&buffer);
    events.push_back(EventKind::BindSecondaryVertexBuffer);
  }

  void bindStorageBuffer(atlantis::rhi::Buffer& buffer) override {
    boundStorageBuffers.push_back(&buffer);
    events.push_back(EventKind::BindStorageBuffer);
  }

  void drawIndexedInstanced(std::uint32_t indexCount, std::uint32_t instanceCount, std::uint32_t firstIndex,
                            std::int32_t vertexOffset, std::uint32_t firstInstance) override {
    instancedDraws.push_back(RecordedInstancedDraw{indexCount, instanceCount, firstIndex, vertexOffset, firstInstance});
    events.push_back(EventKind::DrawIndexedInstanced);
  }

  // Spec 0010: records source/destination identity only, exact mirror of
  // clearColor()'s own recording shape -- no real GPU resource, no copy
  // actually performed.
  void copyRenderTargetToBuffer(atlantis::rhi::RenderTarget& source, atlantis::rhi::Buffer& destination) override {
    copiesToBuffer.push_back(RecordedCopyToBuffer{&source, &destination});
    events.push_back(EventKind::CopyToBuffer);
  }

  // Spec 0016: records source/destination identity only, exact mirror of
  // copyRenderTargetToBuffer()'s own recording shape -- no real GPU
  // resource, no copy actually performed.
  void copyBufferToTexture(atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination) override {
    copiesBufferToTexture.push_back(RecordedCopyBufferToTexture{&source, &destination});
    events.push_back(EventKind::CopyBufferToTexture);
  }

  void copyBufferToTexture(atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination,
                           std::span<const atlantis::rhi::SampledTextureUploadRegion> regions) override {
    copiesBufferToTexture.push_back(RecordedCopyBufferToTexture{&source, &destination});
    copyBufferToTextureRegions.emplace_back(regions.begin(), regions.end());
    events.push_back(EventKind::CopyBufferToTexture);
  }

  // Spec 0059 / ADR-0115 D1.
  void beginRegion(std::string_view name) override { regionLog.push_back({true, std::string(name), events.size()}); }
  void endRegion() override { regionLog.push_back({false, {}, events.size()}); }
  void setDebugName(std::string_view name) override { debugName = std::string(name); }

  enum class EventKind {
    Transition,
    TextureTransition,
    SampledTextureTransition,
    HdrColorTargetTransition,  // Plan 0024 Milestone 2
    ShadowMapTransition,       // Plan 0027 Milestone 2
    Clear,
    BeginRendering,
    BeginRenderingHdr,        // Plan 0024 Milestone 2
    BeginRenderingShadowMap,  // Plan 0027 Milestone 2
    EndRendering,
    BindPipeline,
    BindVertexBuffer,
    BindIndexBuffer,
    BindUniformBuffer,
    BindTexture,
    BindHdrTexture,         // Plan 0024 Milestone 2
    BindShadowMapTexture,   // Plan 0027 Milestone 2
    PushConstant,
    DrawIndexed,
    CopyToBuffer,
    CopyBufferToTexture,
    BindRenderTargetTexture,  // Plan 0056 P4
    SetScissor,               // Plan 0056 P4
    DrawIndexedRange,         // Plan 0056 P4
    BindInstanceBuffer,         // Spec 0247
    BindSecondaryVertexBuffer,  // Spec 0251
    BindStorageBuffer,          // Spec 0251
    DrawIndexedInstanced,       // Spec 0247
    BufferTransition,           // Spec 0256
  };

  std::vector<RecordedTransition> transitions;
  std::vector<RecordedTextureTransition> textureTransitions;
  std::vector<RecordedSampledTextureTransition> sampledTextureTransitions;
  std::vector<RecordedHdrColorTargetTransition> hdrColorTargetTransitions;  // Plan 0024 Milestone 2
  std::vector<RecordedShadowMapTransition> shadowMapTransitions;            // Plan 0027 Milestone 2
  std::vector<RecordedBufferTransition> bufferTransitions;                  // Spec 0256
  std::vector<RecordedClear> clears;
  std::vector<RecordedBeginRendering> beginRenderingCalls;
  std::vector<RecordedBeginRenderingHdr> beginRenderingHdrCalls;              // Plan 0024 Milestone 2
  std::vector<RecordedBeginRenderingShadowMap> beginRenderingShadowMapCalls;  // Plan 0027 Milestone 2
  std::vector<const atlantis::rhi::Pipeline*> boundPipelines;
  std::vector<const atlantis::rhi::Buffer*> boundVertexBuffers;
  std::vector<const atlantis::rhi::Buffer*> boundInstanceBuffers;
  std::vector<const atlantis::rhi::Buffer*> boundSecondaryVertexBuffers;
  std::vector<const atlantis::rhi::Buffer*> boundStorageBuffers;
  std::vector<const atlantis::rhi::Buffer*> boundIndexBuffers;
  std::vector<const atlantis::rhi::Buffer*> boundUniformBuffers;
  std::vector<RecordedBindTexture> boundTextures;
  std::vector<RecordedHdrBindTexture> boundHdrTextures;                // Plan 0024 Milestone 2
  std::vector<RecordedShadowMapBindTexture> boundShadowMapTextures;    // Plan 0027 Milestone 2
  std::vector<RecordedPushConstant> pushConstants;
  std::vector<std::vector<std::byte>> pushConstantData;  // parallel to pushConstants -- the actual bytes copied
  std::vector<std::uint32_t> drawIndexedCounts;
  std::vector<RecordedCopyToBuffer> copiesToBuffer;
  std::vector<RecordedCopyBufferToTexture> copiesBufferToTexture;
  std::vector<std::vector<atlantis::rhi::SampledTextureUploadRegion>> copyBufferToTextureRegions;
  std::vector<RecordedRenderTargetBindTexture> boundRenderTargetTextures;  // Plan 0056 P4
  std::vector<atlantis::rhi::Rect2D> scissors;                             // Plan 0056 P4
  std::vector<RecordedRangedDraw> rangedDraws;                             // Plan 0056 P4
  std::vector<RecordedInstancedDraw> instancedDraws;                       // Spec 0247
  std::vector<EventKind> events;  // interleaved order across all recorded calls
  std::vector<RecordedRegionEvent> regionLog;                              // Spec 0059
  std::string debugName;                                                   // Spec 0059
};

}  // namespace atlantis::render_graph::test
