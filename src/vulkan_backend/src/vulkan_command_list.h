#pragma once

#include <vulkan/vulkan_core.h>

#include <atlantis/rhi/command_list.h>

#include "vulkan_debug_utils.h"
#include "vulkan_gpu_timing.h"

#include <array>
#include <cstddef>
#include <unordered_map>
#include <vector>

// Concrete Vulkan implementation of atlantis::rhi::CommandList
// (ADR-0020). See vulkan_device.cpp for where this is constructed
// (VulkanDevice::createCommandList()).
namespace atlantis::vulkan_backend::detail {

class GpuTimingPool;
class TracyGpuContext;
class VulkanSampledTexture;
class VulkanSampler;
class VulkanHdrColorTarget;
class VulkanShadowMap;
class VulkanTexture;
class VulkanComputePipeline;

// Spec 0059 / ADR-0115 D3: borrowed from the Device that creates the list; both
// null in a build without ATLANTIS_PROFILING.
struct GpuProfilingResources {
  const GpuTimingPool* timing = nullptr;
  TracyGpuContext* tracy = nullptr;
  // Spec 0243 R2 / ADR 0284: optional 2-query frame timestamp pool (null when disabled).
  VkQueryPool frameTimestampPool = VK_NULL_HANDLE;
};

// Owns its VkCommandBuffer's allocation from device/commandPool (frees it
// in its destructor via vkFreeCommandBuffers) but does not own device or
// commandPool themselves -- both must outlive this object (caller-
// enforced; VulkanDevice's own single-retained-submission state machine
// is what guarantees this in practice, see VulkanDevice's header
// comment). transitionResource()/clearColor()/beginRendering()/
// copyRenderTargetToBuffer()'s rhi::RenderTarget& argument may be either
// of this module's two concrete RenderTarget implementations
// (VulkanRenderTarget, VulkanOffscreenRenderTarget, Spec 0010/ADR-0038)
// -- each resolves it via a checked pointer-form dynamic_cast to the
// shared private VulkanRenderTargetAccess interface, never a static_cast
// (only Vulkan Backend ever constructs a RenderTarget in Phase 1,
// ADR-0001's single-backend constraint, but which of the two concrete
// types is no longer assumable at compile time). Caller-owned only while
// being recorded into; ownership transfers to VulkanDevice at submit() --
// a caller never destroys one it has submitted. Not copyable, not
// movable, not thread-safe.
class VulkanCommandList final : public atlantis::rhi::CommandList {
 public:
  struct IsolatedSet {
    VkDescriptorSet descriptor = VK_NULL_HANDLE;
    VkBuffer uniform = VK_NULL_HANDLE;
    VkBuffer storage = VK_NULL_HANDLE;
    std::array<VkBuffer, atlantis::rhi::kMaxFragmentStorageBuffers> fragmentStorage{};
    std::array<VkDescriptorImageInfo, 9> images{};
    bool sealed = false;
  };
  using IsolatedSets = std::unordered_map<VkPipeline, IsolatedSet>;
  // cmdBeginRendering/cmdEndRendering: VulkanDevice's own resolved
  // dynamic-rendering entry points (Section 8/10 -- whichever of the
  // Core/Extension path that Device selected), borrowed for this
  // CommandList's whole lifetime; VulkanDevice must outlive it (same
  // caller-enforced tier as device/commandPool below).
  VulkanCommandList(VkDevice device, VkCommandPool commandPool, VkCommandBuffer commandBuffer,
                     PFN_vkCmdBeginRenderingKHR cmdBeginRendering, PFN_vkCmdEndRenderingKHR cmdEndRendering,
                     DebugUtils debugUtils = {}, GpuProfilingResources profiling = {});
  ~VulkanCommandList() override;

  VulkanCommandList(const VulkanCommandList&) = delete;
  VulkanCommandList& operator=(const VulkanCommandList&) = delete;
  VulkanCommandList(VulkanCommandList&&) = delete;
  VulkanCommandList& operator=(VulkanCommandList&&) = delete;

  void transitionResource(atlantis::rhi::RenderTarget& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override;
  void transitionResource(atlantis::rhi::Texture& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override;
  void transitionResource(atlantis::rhi::SampledTexture& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override;
  void clearColor(atlantis::rhi::RenderTarget& target, atlantis::rhi::ClearColorValue color) override;

  void beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear) override;
  // Plan 0066 P3 (ADR-0133 D2): Load is VK_ATTACHMENT_LOAD_OP_LOAD; the
  // four-parameter call above is this one with both Clear.
  void beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear,
                       atlantis::rhi::AttachmentLoad colorLoad, atlantis::rhi::AttachmentLoad depthLoad) override;
  void endRendering() override;

  void bindPipeline(atlantis::rhi::Pipeline& pipeline) override;
  void bindVertexBuffer(atlantis::rhi::Buffer& buffer) override;
  void bindIndexBuffer(atlantis::rhi::Buffer& buffer) override;
  void bindUniformBuffer(atlantis::rhi::Buffer& buffer) override;
  // Renderer calls this immediately after bindUniformBuffer() for a
  // textured Material's draw items (Spec 0016/D3) -- see this method's
  // own .cpp body comment for why that order is safe. const&, matching
  // CommandList's own interface declaration -- see that header's own
  // comment for why (only const-qualified accessors are ever read here).
  void bindTexture(std::uint32_t binding, const atlantis::rhi::SampledTexture& texture,
                   const atlantis::rhi::Sampler& sampler) override;
  void pushConstant(const void* data, std::size_t sizeBytes) override;
  void drawIndexed(std::uint32_t indexCount) override;
  void copyRenderTargetToBuffer(atlantis::rhi::RenderTarget& source, atlantis::rhi::Buffer& destination) override;
  void copyBufferToTexture(atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination) override;
  void copyBufferToTexture(atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination,
                           std::span<const atlantis::rhi::SampledTextureUploadRegion> regions) override;

  // Plan 0024 Milestone 2 (ADR-0068 D-1/D-3): three new/overloaded
  // methods for HdrColorTarget -- a fourth transitionResource()
  // overload, a second beginRendering() overload (used only for the
  // geometry pass writing into an HdrColorTarget), and a second
  // bindTexture() overload (used only by the output-transform pass to
  // sample it, at binding 0 -- the output-transform descriptor
  // contract's own sole binding, unlike the material contracts' own
  // binding 1, ADR-0068 D-10).
  void transitionResource(atlantis::rhi::HdrColorTarget& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override;
  void beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear) override;
  void beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                       atlantis::rhi::ClearColorValue colorClear, float depthClear,
                       atlantis::rhi::AttachmentLoad colorLoad) override;
  void bindDepthTexture(std::uint32_t binding, const atlantis::rhi::Texture& texture,
                        const atlantis::rhi::Sampler& sampler) override;
  void beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture& depth,
                                    atlantis::rhi::ClearColorValue colorClear) override;
  void beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture& depth,
                                    atlantis::rhi::ClearColorValue colorClear,
                                    atlantis::rhi::AttachmentLoad colorLoad) override;
  void beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::HdrColorTarget& response,
      atlantis::rhi::HdrColorTarget& fallback, atlantis::rhi::Texture& depth,
      atlantis::rhi::ClearColorValue colorClear, float depthClear) override;
  void beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::HdrColorTarget& second,
      atlantis::rhi::HdrColorTarget& third, atlantis::rhi::ClearColorValue colorClear) override;
  void beginHdrRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
      atlantis::rhi::ClearColorValue colorClear, float depthClear, bool readOnly,
      const VkRenderingAttachmentInfo* attachments = nullptr,
      atlantis::rhi::AttachmentLoad colorLoad = atlantis::rhi::AttachmentLoad::Clear);
  void bindTexture(std::uint32_t binding, const atlantis::rhi::HdrColorTarget& texture,
                   const atlantis::rhi::Sampler& sampler) override;

  // Plan 0027 Milestone 2 (ADR-0072 D-4): three new/overloaded methods
  // for ShadowMap -- a fifth transitionResource() overload, a genuinely
  // depth-only beginRendering() overload (no color attachment at all,
  // unlike every overload above), and a third bindTexture() overload
  // (memoized like the SampledTexture one -- the shadow-map binding is
  // re-issued once per PbrDirectLit/pbr_ibl DrawItem, not once per
  // frame like the HdrColorTarget overload above).
  void transitionResource(atlantis::rhi::ShadowMap& target, atlantis::rhi::ResourceState before,
                           atlantis::rhi::ResourceState after) override;
  void beginRendering(atlantis::rhi::ShadowMap& depth, float depthClear) override;
  void bindTexture(std::uint32_t binding, const atlantis::rhi::ShadowMap& texture,
                   const atlantis::rhi::Sampler& sampler) override;

  // Plan 0056 P4 (ADR-0108 D3, J2): a sampled offscreen target, the scissor,
  // and the ranged indexed draw.
  void bindTexture(std::uint32_t binding, const atlantis::rhi::RenderTarget& sampledTarget,
                   const atlantis::rhi::Sampler& sampler) override;
  void setScissor(atlantis::rhi::Rect2D rect) override;
  void setViewport(atlantis::rhi::Rect2D rect) override;
  void drawIndexed(std::uint32_t indexCount, std::uint32_t firstIndex, std::int32_t vertexOffset) override;
  void bindInstanceBuffer(atlantis::rhi::Buffer& buffer) override;
  void bindSecondaryVertexBuffer(atlantis::rhi::Buffer& buffer) override;
  void bindStorageBuffer(atlantis::rhi::Buffer& buffer) override;
  void transitionResource(atlantis::rhi::Buffer& target, atlantis::rhi::ResourceState before,
                          atlantis::rhi::ResourceState after) override;
  void copyBuffer(atlantis::rhi::Buffer& source, atlantis::rhi::Buffer& destination, std::size_t sizeBytes,
                  std::size_t sourceOffset = 0, std::size_t destinationOffset = 0) override;
  void fillBuffer(atlantis::rhi::Buffer& destination, std::size_t offsetBytes, std::size_t sizeBytes,
                  std::uint32_t value) override;
  void bindFragmentStorageBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) override;
  void bindComputePipeline(atlantis::rhi::ComputePipeline& pipeline) override;
  void bindComputeUniformBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) override;
  void bindComputeStorageBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) override;
  void bindComputeTexture(std::uint32_t binding, const atlantis::rhi::SampledTexture& texture,
                          const atlantis::rhi::Sampler& sampler) override;
  void bindComputeTexture(std::uint32_t binding, const atlantis::rhi::HdrColorTarget& texture,
                          const atlantis::rhi::Sampler& sampler) override;
  void bindComputeTexture(std::uint32_t binding, const atlantis::rhi::ShadowMap& texture,
                          const atlantis::rhi::Sampler& sampler) override;
  void bindComputeDepthTexture(std::uint32_t binding, const atlantis::rhi::Texture& texture,
                               const atlantis::rhi::Sampler& sampler) override;
  void pushComputeConstant(const void* data, std::size_t sizeBytes) override;
  void dispatch(std::uint32_t groupCountX, std::uint32_t groupCountY, std::uint32_t groupCountZ) override;
  void drawIndexedInstanced(std::uint32_t indexCount, std::uint32_t instanceCount, std::uint32_t firstIndex,
                            std::int32_t vertexOffset, std::uint32_t firstInstance) override;
  void drawIndexedIndirect(atlantis::rhi::Buffer& indirectBuffer, std::size_t offsetBytes) override;

  // Spec 0059 / ADR-0115 D1-D2: a region is a debug label (debug utils) and, in a
  // profiling build, a GPU timestamp pair (Plan 0059 M6).
  void beginRegion(std::string_view name) override;
  void endRegion() override;
  void beginFrameTiming() override;
  void endFrameTiming() override;
  void setDebugName(std::string_view name) override;

  // Spec 0059 M6: the regions this list timed, handed to the Device at submit().
  [[nodiscard]] PendingGpuFrame takeGpuRegions() noexcept { return gpuRegions_.take(); }
  [[nodiscard]] bool hasCompletedFrameTiming() const noexcept { return frameTimingBegun_ && frameTimingEnded_; }

  // Exists solely for VulkanDevice::submit() (vkEndCommandBuffer,
  // vkQueueSubmit) -- never reached from RHI's public surface.
  [[nodiscard]] VkCommandBuffer commandBuffer() const noexcept { return commandBuffer_; }
  [[nodiscard]] bool recordingValid() const noexcept override { return recordingValid_; }
  [[nodiscard]] bool isolated() const noexcept { return isolatedPool_ != VK_NULL_HANDLE; }
  void takeIsolatedBindings(VkDescriptorPool pool, IsolatedSets sets);

 private:
  void resetPassBindState() noexcept;
  void setIsolatedUniform(VkBuffer buffer);
  void setIsolatedStorage(VkBuffer buffer);
  void setIsolatedFragmentStorage(std::uint32_t binding, VkBuffer buffer);
  void setIsolatedImage(std::uint32_t binding, const VkDescriptorImageInfo& image);
  [[nodiscard]] bool bindIsolatedDrawSet();
  [[nodiscard]] bool flushDrawDescriptors();
  [[nodiscard]] std::size_t findComputeBindingSlot(std::uint32_t binding, atlantis::rhi::ComputeDescriptorType type) const;
  void stageComputeImage(std::uint32_t binding, VkImageView view, VkSampler sampler);
  [[nodiscard]] VkDescriptorSet allocateComputeDescriptorSet(VkDescriptorSetLayout layout);

  VkDevice device_;
  VkCommandPool commandPool_;
  VkCommandBuffer commandBuffer_;
  PFN_vkCmdBeginRenderingKHR cmdBeginRendering_;
  PFN_vkCmdEndRenderingKHR cmdEndRendering_;
  DebugUtils debugUtils_;
  GpuProfilingResources profiling_;
  GpuRegionRecorder gpuRegions_;
  bool threeColorRendering_ = false;
  bool renderingActive_ = false;  // between beginRendering() and endRendering()
  bool frameTimingBegun_ = false;
  bool frameTimingEnded_ = false;

  // Set by bindPipeline(), read by bindUniformBuffer()/pushConstant() --
  // the currently-bound Pipeline's own VkPipelineLayout/VkDescriptorSet
  // (Section 10). Non-owning; null until the first bindPipeline() call in
  // this recording. A programmer error (ATLANTIS_CHECK) to call
  // bindUniformBuffer()/pushConstant() before any bindPipeline().
  VkPipelineLayout boundPipelineLayout_ = VK_NULL_HANDLE;
  VkDescriptorSet boundDescriptorSet_ = VK_NULL_HANDLE;
  std::uint32_t boundSampledTextureFirstBinding_ = 0;
  std::uint32_t boundSampledTextureBindingCount_ = 0;
  bool boundHasVertexStorageBuffer_ = false;
  std::uint32_t boundFragmentStorageBufferCount_ = 0;
  // Spec 0198 / ADR 0239 D3: pass-scoped active Vulkan bind state, reset at
  // every beginRendering*() and endRendering().
  VkPipeline activeVkPipeline_ = VK_NULL_HANDLE;
  VkBuffer activeVertexBuffer_ = VK_NULL_HANDLE;
  VkBuffer activeInstanceBuffer_ = VK_NULL_HANDLE;
  VkBuffer activeSecondaryVertexBuffer_ = VK_NULL_HANDLE;
  VkBuffer activeIndexBuffer_ = VK_NULL_HANDLE;
  VkIndexType activeIndexType_ = VK_INDEX_TYPE_UINT16;
  bool hasActiveIndexBuffer_ = false;
  VkDescriptorSet activeDescriptorSet_ = VK_NULL_HANDLE;
  VkPipelineLayout activeDescriptorPipelineLayout_ = VK_NULL_HANDLE;
  bool descriptorBindRequested_ = false;
  bool descriptorWritesDirty_ = false;
  VkDescriptorPool isolatedPool_ = VK_NULL_HANDLE;
  IsolatedSets isolatedSets_;
  IsolatedSet* isolatedSet_ = nullptr;
  bool recordingValid_ = true;
  // Plan 0056 P4: the current attachment scope's render area, set by every
  // beginRendering() overload -- setScissor() clamps to it.
  VkExtent2D renderArea_{0, 0};

  // Implementation-forced addition, discovered by Plan 0007 Section 15's
  // own multi-DrawItem GPU test: Vulkan invalidates a command buffer if
  // vkUpdateDescriptorSets() is called again on a VkDescriptorSet that
  // was already vkCmdBindDescriptorSets()'d earlier in the *same*
  // not-yet-submitted command buffer recording (its layout has no
  // VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT, per Section 10's fixed,
  // minimal design). The real, load-bearing invariant this memo must
  // maintain is: **a given VkDescriptorSet's binding N may be written by
  // vkUpdateDescriptorSets() at most once per recording, no matter how
  // many other sets are bound in between** -- not the narrower "the two
  // most recent calls happened to touch the same set back-to-back"
  // reading a single last-touched scalar/slot can only approximate.
  //
  // Found the hard way, 2026-09-14 (Plan 0035 Milestone 5): the original
  // implementation here tracked only the SINGLE most-recently-touched
  // (VkDescriptorSet, resource) pair per binding, on the unstated
  // assumption that multiple DrawItems sharing one Material are always
  // drawn back-to-back. Plan 0035's own ~28-sphere showcase scene was
  // the first real draw order to violate that assumption -- 28 pedestal
  // nodes sharing one Material, each interleaved with a *different*
  // sphere Material's DrawItem in between -- so every revisit of the
  // shared pedestal set found the memo already overwritten by the
  // intervening sphere set, concluded (wrongly) that the pedestal set
  // had never been written this recording, and re-issued
  // vkUpdateDescriptorSets() on a set already bound earlier in this same
  // recording: VUID-vkCmdBindDescriptorSets-commandBuffer-recording,
  // observed as a real Validation Layer FATAL. Keying the memo by the
  // VkDescriptorSet itself (below), not merely by "was it the last one
  // touched," is what actually keeps this invariant regardless of draw
  // order/interleaving -- a real correctness fix, not a cache-eviction
  // tuning knob.
  //
  // Still per-recording only (not per-frame, not cross-CommandList,
  // never persisted): every VulkanCommandList instance owns exactly one
  // VkCommandBuffer allocation for its entire lifetime (VulkanDevice::
  // createCommandList() always calls vkAllocateCommandBuffers() fresh,
  // never vkResetCommandBuffer() on a reused instance -- see that
  // function's own body), so this member's own default-empty
  // construction already *is* "clear all memos at the start of every
  // recording" -- no separate reset step exists or is needed. Holds no
  // GPU resource, still never the general resource cache Section 10/
  // ADR-0025 deliberately avoids -- it remembers state already written
  // into a set this CommandList itself owns for this recording, nothing
  // shared or outliving it. bindUniformBuffer() still skips only the
  // exact redundant vkUpdateDescriptorSets() call, never the
  // vkCmdBindDescriptorSets() call itself (always re-issued, matching
  // Section 10's own stated "re-binds every draw item regardless, for
  // simplicity" design).
  std::unordered_map<VkDescriptorSet, VkBuffer> uniformBufferMemo_;
  std::unordered_map<VkDescriptorSet, VkBuffer> storageBufferMemo_;
  std::unordered_map<VkDescriptorSet, std::array<VkBuffer, atlantis::rhi::kMaxFragmentStorageBuffers>>
      fragmentStorageMemos_;

  // Spec 0256 / ADR 0294: per-CommandList compute state and lazy transient descriptor pools.
  struct StagedComputeBinding {
    bool bound = false;
    atlantis::rhi::ComputeDescriptorType type = atlantis::rhi::ComputeDescriptorType::StorageBuffer;
    VkDescriptorBufferInfo buffer{};
    VkDescriptorImageInfo image{};
  };
  const VulkanComputePipeline* boundComputePipeline_ = nullptr;
  std::array<StagedComputeBinding, atlantis::rhi::kMaxComputeBindings> stagedComputeBindings_{};
  std::vector<VkDescriptorPool> computeDescriptorPools_;

  // Same memo pattern and the same 2026-09-14 fix as uniformBufferMemo_
  // above, for bindTexture() (Spec 0016/D3) -- a textured Material
  // shared by multiple DrawItems calls bindTexture() again for every
  // item, each with byte-identical VkDescriptorImageInfo contents (the
  // one shared SampledTexture/Sampler pair), and the same non-
  // consecutive-revisit hazard applies per binding. Pointer identity
  // only, matching the buffer memo's own VkBuffer-handle-identity
  // comparison; no pointer here is ever dereferenced.
  struct TextureBindingMemo {
    const void* colorSource = nullptr;
    // Plan 0027 Milestone 2 (ADR-0072 D-4/D-7): a binding index is always
    // exclusively one resource kind for any given Pipeline's own
    // descriptor layout (the shadow-map and depth-texture slots never
    // coincide with a SampledTexture binding), so these parallel fields
    // share the same per-binding memo slot rather than needing extra arrays.
    const VulkanShadowMap* shadowMap = nullptr;
    const VulkanTexture* depthTexture = nullptr;
    const VulkanSampler* sampler = nullptr;
  };
  // Plan 0027 Milestone 6 (ADR-0072 D-7): widened from 4 to 5 --
  // pbr_ibl's own new shadow-map slot is binding 4, which fails
  // ATLANTIS_CHECK(binding < kMaxTextureBindingSlots) in bindTexture()
  // at the old size. ADR-0072 D-7's own Accepted Amendment, 2026-09-06
  // (Plan 0029 Section P10): widened again to 6 -- pbr_ibl_normal_map's
  // own new normal-map slot is binding 5. ADR-0096 (Plan 0046 Milestone 1,
  // the ADR-0072 D-7 precedent): widened again to 7 -- pbr_ibl_normal_map's
  // emissive-texture slot is binding 6.
  static constexpr std::size_t kMaxTextureBindingSlots = 10;
  // Outer key: the VkDescriptorSet itself (2026-09-14 fix, see
  // uniformBufferMemo_'s own comment above for the full reasoning) --
  // default-constructed to an all-nullptr array of kMaxTextureBindingSlots
  // memo slots the first time any given set is touched this recording.
  std::unordered_map<VkDescriptorSet, std::array<TextureBindingMemo, kMaxTextureBindingSlots>>
      textureDescriptorMemos_;
};

}  // namespace atlantis::vulkan_backend::detail
