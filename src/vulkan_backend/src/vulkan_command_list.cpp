#include "vulkan_command_list.h"

#include <atlantis/assert.h>
#include <atlantis/profile.h>

#include <algorithm>
#include <cstdint>
#include <utility>

#include "resource_state_mapping.h"
#include "vulkan_buffer.h"
#include "vulkan_compute_pipeline.h"
#include "vulkan_hdr_color_target.h"
#include "vulkan_offscreen_render_target.h"
#include "vulkan_pipeline.h"
#include "vulkan_render_target.h"
#include "vulkan_render_target_access.h"
#include "vulkan_sampled_texture.h"
#include "vulkan_sampler.h"
#include "vulkan_shadow_map.h"
#include "vulkan_texture.h"
#include "vulkan_tracy_context.h"

namespace atlantis::vulkan_backend::detail {

namespace {

[[nodiscard]] VkImageSubresourceRange fullColorResourceRange() {
  return VkImageSubresourceRange{
      .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
      .baseMipLevel = 0,
      .levelCount = 1,
      .baseArrayLayer = 0,
      .layerCount = 1,
  };
}

[[nodiscard]] VkImageSubresourceRange fullDepthResourceRange() {
  return VkImageSubresourceRange{
      .aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT,
      .baseMipLevel = 0,
      .levelCount = 1,
      .baseArrayLayer = 0,
      .layerCount = 1,
  };
}

}  // namespace

VulkanCommandList::VulkanCommandList(VkDevice device, VkCommandPool commandPool, VkCommandBuffer commandBuffer,
                                      PFN_vkCmdBeginRenderingKHR cmdBeginRendering,
                                      PFN_vkCmdEndRenderingKHR cmdEndRendering, DebugUtils debugUtils,
                                     GpuProfilingResources profiling)
    : device_(device),
      commandPool_(commandPool),
      commandBuffer_(commandBuffer),
      cmdBeginRendering_(cmdBeginRendering),
      cmdEndRendering_(cmdEndRendering),
      debugUtils_(debugUtils),
      profiling_(profiling) {}

VulkanCommandList::~VulkanCommandList() {
  vkFreeCommandBuffers(device_, commandPool_, 1, &commandBuffer_);
  if (isolated()) vkDestroyDescriptorPool(device_, isolatedPool_, nullptr);
  for (VkDescriptorPool pool : computeDescriptorPools_) {
    vkDestroyDescriptorPool(device_, pool, nullptr);
  }
}

void VulkanCommandList::takeIsolatedBindings(VkDescriptorPool pool, IsolatedSets sets) {
  ATLANTIS_CHECK(!isolated() && pool != VK_NULL_HANDLE);
  profiling_ = {};
  isolatedPool_ = pool;
  isolatedSets_ = std::move(sets);
}

void VulkanCommandList::beginRegion(std::string_view name) {
#if defined(ATLANTIS_GPU_MARKERS)
  debugUtils_.beginLabel(commandBuffer_, name);
#endif
#if defined(ATLANTIS_PROFILING)
  gpuRegions_.begin(profiling_.timing, commandBuffer_, name, renderingActive_);
  if (profiling_.tracy != nullptr) profiling_.tracy->begin(commandBuffer_, name);
#endif
#if !defined(ATLANTIS_GPU_MARKERS) && !defined(ATLANTIS_PROFILING)
  static_cast<void>(name);
#endif
}

void VulkanCommandList::endRegion() {
#if defined(ATLANTIS_PROFILING)
  if (profiling_.tracy != nullptr) profiling_.tracy->end();
  gpuRegions_.end(profiling_.timing, commandBuffer_);
#endif
#if defined(ATLANTIS_GPU_MARKERS)
  debugUtils_.endLabel(commandBuffer_);
#endif
}

void VulkanCommandList::beginFrameTiming() {
  if (profiling_.frameTimestampPool == VK_NULL_HANDLE || isolated() || renderingActive_ || frameTimingBegun_) {
    return;
  }
  vkCmdResetQueryPool(commandBuffer_, profiling_.frameTimestampPool, 0, 2);
  vkCmdWriteTimestamp(commandBuffer_, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, profiling_.frameTimestampPool, 0);
  frameTimingBegun_ = true;
}

void VulkanCommandList::endFrameTiming() {
  if (!frameTimingBegun_ || frameTimingEnded_ || profiling_.frameTimestampPool == VK_NULL_HANDLE || renderingActive_) {
    return;
  }
  vkCmdWriteTimestamp(commandBuffer_, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, profiling_.frameTimestampPool, 1);
  frameTimingEnded_ = true;
}

void VulkanCommandList::setDebugName(std::string_view name) {
#if defined(ATLANTIS_GPU_MARKERS)
  debugUtils_.name(device_, VK_OBJECT_TYPE_COMMAND_BUFFER, handleValue(commandBuffer_), name);
#else
  static_cast<void>(name);
#endif
}

void VulkanCommandList::transitionResource(atlantis::rhi::RenderTarget& target, atlantis::rhi::ResourceState before,
                                            atlantis::rhi::ResourceState after) {
  // Pointer-form, exception-free (Spec 0010/ADR-0038): target may now be
  // a VulkanRenderTarget or a VulkanOffscreenRenderTarget -- a mismatched
  // type here is a programmer error, caught by this assertion, never by
  // a thrown std::bad_cast reaching the render path.
  auto* access = dynamic_cast<VulkanRenderTargetAccess*>(&target);
  ATLANTIS_CHECK_MSG(access != nullptr, "transitionResource() received a RenderTarget not produced by this module");
  const ImageBarrierPlan plan = planTransition(before, after);

  const VkImageMemoryBarrier barrier{
      .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
      .pNext = nullptr,
      .srcAccessMask = plan.srcAccessMask,
      .dstAccessMask = plan.dstAccessMask,
      .oldLayout = plan.oldLayout,
      .newLayout = plan.newLayout,
      .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .image = access->image(),
      .subresourceRange = fullColorResourceRange(),
  };

  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 0, nullptr, 1, &barrier);
}

void VulkanCommandList::transitionResource(atlantis::rhi::Texture& target, atlantis::rhi::ResourceState before,
                                            atlantis::rhi::ResourceState after) {
  auto& vulkanTexture = static_cast<VulkanTexture&>(target);
  const ImageBarrierPlan plan = planTransition(before, after);

  const VkImageMemoryBarrier barrier{
      .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
      .pNext = nullptr,
      .srcAccessMask = plan.srcAccessMask,
      .dstAccessMask = plan.dstAccessMask,
      .oldLayout = plan.oldLayout,
      .newLayout = plan.newLayout,
      .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .image = vulkanTexture.image(),
      .subresourceRange = fullDepthResourceRange(),
  };

  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 0, nullptr, 1, &barrier);
}

void VulkanCommandList::transitionResource(atlantis::rhi::SampledTexture& target, atlantis::rhi::ResourceState before,
                                            atlantis::rhi::ResourceState after) {
  // Single real implementer -- static_cast, matching VulkanSampledTexture's
  // own header comment (Spec 0016).
  auto& vulkanTexture = static_cast<VulkanSampledTexture&>(target);
  const ImageBarrierPlan plan = planTransition(before, after);

  const VkImageMemoryBarrier barrier{
      .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
      .pNext = nullptr,
      .srcAccessMask = plan.srcAccessMask,
      .dstAccessMask = plan.dstAccessMask,
      .oldLayout = plan.oldLayout,
      .newLayout = plan.newLayout,
      .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .image = vulkanTexture.image(),
      .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, vulkanTexture.mipLevelCount(), 0,
                           vulkanTexture.arrayLayerCount()},
  };

  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 0, nullptr, 1, &barrier);
}

// Plan 0024 Milestone 2: single real implementer -- static_cast,
// matching transitionResource(SampledTexture&, ...)'s own identical
// precedent immediately above.
void VulkanCommandList::transitionResource(atlantis::rhi::HdrColorTarget& target, atlantis::rhi::ResourceState before,
                                            atlantis::rhi::ResourceState after) {
  auto& vulkanHdrColorTarget = static_cast<VulkanHdrColorTarget&>(target);
  const ImageBarrierPlan plan = planTransition(before, after);

  const VkImageMemoryBarrier barrier{
      .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
      .pNext = nullptr,
      .srcAccessMask = plan.srcAccessMask,
      .dstAccessMask = plan.dstAccessMask,
      .oldLayout = plan.oldLayout,
      .newLayout = plan.newLayout,
      .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .image = vulkanHdrColorTarget.image(),
      .subresourceRange = fullColorResourceRange(),
  };

  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 0, nullptr, 1, &barrier);
}

// Plan 0027 Milestone 2 (ADR-0072 D-4): mirrors transitionResource(Texture&, ...)
// above -- fullDepthResourceRange(), not fullColorResourceRange() (ShadowMap
// is a depth image, like Texture, unlike HdrColorTarget).
void VulkanCommandList::transitionResource(atlantis::rhi::ShadowMap& target, atlantis::rhi::ResourceState before,
                                            atlantis::rhi::ResourceState after) {
  auto& vulkanShadowMap = static_cast<VulkanShadowMap&>(target);
  const ImageBarrierPlan plan = planTransition(before, after);

  const VkImageMemoryBarrier barrier{
      .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
      .pNext = nullptr,
      .srcAccessMask = plan.srcAccessMask,
      .dstAccessMask = plan.dstAccessMask,
      .oldLayout = plan.oldLayout,
      .newLayout = plan.newLayout,
      .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
      .image = vulkanShadowMap.image(),
      .subresourceRange = fullDepthResourceRange(),
  };

  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 0, nullptr, 1, &barrier);
}

void VulkanCommandList::clearColor(atlantis::rhi::RenderTarget& target, atlantis::rhi::ClearColorValue color) {
  // Pointer-form, exception-free -- same rationale as transitionResource()
  // above. Fixed here too even though this spec's own headless path never
  // calls clearColor(), for internal consistency of this already-shared,
  // already-affected class -- leaving this cast unfixed would leave a
  // latent, identical-shape undefined-behavior trap for any future caller
  // that legitimately calls it against an offscreen target.
  auto* access = dynamic_cast<VulkanRenderTargetAccess*>(&target);
  ATLANTIS_CHECK_MSG(access != nullptr, "clearColor() received a RenderTarget not produced by this module");

  // Precondition, enforced by render_graph::execute()'s own algorithm,
  // not re-checked here: target must already be in
  // VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL (ResourceState::ColorAttachmentWrite)
  // when this is called -- see resource_state_mapping.h's own note.
  const VkClearColorValue vkClearColor{.float32 = {color.r, color.g, color.b, color.a}};
  const VkImageSubresourceRange range = fullColorResourceRange();

  vkCmdClearColorImage(commandBuffer_, access->image(), VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &vkClearColor, 1,
                        &range);
}

void VulkanCommandList::beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                                        atlantis::rhi::ClearColorValue colorClear, float depthClear) {
  beginRendering(color, depth, colorClear, depthClear, atlantis::rhi::AttachmentLoad::Clear,
                 atlantis::rhi::AttachmentLoad::Clear);
}

void VulkanCommandList::beginRendering(atlantis::rhi::RenderTarget& color, atlantis::rhi::Texture* depth,
                                        atlantis::rhi::ClearColorValue colorClear, float depthClear,
                                        atlantis::rhi::AttachmentLoad colorLoad,
                                        atlantis::rhi::AttachmentLoad depthLoad) {
  // Plan 0066 P3 (ADR-0133 D2): a loaded attachment keeps what an earlier
  // scope stored; the clear value is then unused.
  const auto loadOp = [](atlantis::rhi::AttachmentLoad load) {
    return load == atlantis::rhi::AttachmentLoad::Load ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR;
  };
  // Pointer-form, exception-free -- same rationale as transitionResource()
  // above.
  auto* access = dynamic_cast<VulkanRenderTargetAccess*>(&color);
  ATLANTIS_CHECK_MSG(access != nullptr, "beginRendering() received a RenderTarget not produced by this module");

  VkRenderingAttachmentInfo colorAttachment{};
  colorAttachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
  colorAttachment.imageView = access->imageView();
  colorAttachment.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
  colorAttachment.loadOp = loadOp(colorLoad);
  colorAttachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
  colorAttachment.clearValue.color = VkClearColorValue{.float32 = {colorClear.r, colorClear.g, colorClear.b, colorClear.a}};

  VkRenderingAttachmentInfo depthAttachment{};
  if (depth != nullptr) {
    auto& vulkanDepth = static_cast<VulkanTexture&>(*depth);
    depthAttachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
    depthAttachment.imageView = vulkanDepth.imageView();
    // See resource_state_mapping.cpp's undefinedToDepthAttachmentReadWrite()
    // for why the combined depth/stencil layout is used here rather than
    // the depth-only layout -- this attachment's own transitionResource()
    // call already brought the image to this exact layout, so
    // beginRendering() must name the same one.
    depthAttachment.imageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
    depthAttachment.loadOp = loadOp(depthLoad);
    depthAttachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    depthAttachment.clearValue.depthStencil = VkClearDepthStencilValue{depthClear, 0};
  }

  // extent() is part of RenderTarget's own public interface, already
  // polymorphic -- called directly on color, no cast needed.
  const atlantis::rhi::Extent2D extent = color.extent();
  VkRenderingInfo renderingInfo{};
  renderingInfo.sType = VK_STRUCTURE_TYPE_RENDERING_INFO;
  renderingInfo.renderArea = VkRect2D{{0, 0}, {extent.width, extent.height}};
  renderingInfo.layerCount = 1;
  renderingInfo.colorAttachmentCount = 1;
  renderingInfo.pColorAttachments = &colorAttachment;
  renderingInfo.pDepthAttachment = depth != nullptr ? &depthAttachment : nullptr;

  ATLANTIS_CHECK(cmdBeginRendering_ != nullptr);
  cmdBeginRendering_(commandBuffer_, &renderingInfo);
  renderingActive_ = true;
  resetPassBindState();

  // Pipeline (Section 3/ADR-0025) fixes VK_DYNAMIC_STATE_VIEWPORT/SCISSOR
  // as dynamic state specifically so it survives a resize without
  // recreation -- but that means *something* must actually set them
  // before any draw call each time attachment scope begins, or every
  // vkCmdDraw* call inside it is undefined behavior. beginRendering() is
  // the one place that already knows the target's current extent
  // (renderArea, just above), so it sets both here, once per attachment
  // scope, covering every draw call recorded until the matching
  // endRendering().
  const VkViewport viewport{
      .x = 0.0f,
      .y = 0.0f,
      .width = static_cast<float>(extent.width),
      .height = static_cast<float>(extent.height),
      .minDepth = 0.0f,
      .maxDepth = 1.0f,
  };
  vkCmdSetViewport(commandBuffer_, 0, 1, &viewport);
  vkCmdSetScissor(commandBuffer_, 0, 1, &renderingInfo.renderArea);
  renderArea_ = renderingInfo.renderArea.extent;
}

// Plan 0024 Milestone 2: a direct copy of beginRendering(RenderTarget&,
// ...) above, with VulkanHdrColorTarget substituted via static_cast
// (single real implementer, no dynamic_cast/VulkanRenderTargetAccess --
// HdrColorTarget is not a RenderTarget).
void VulkanCommandList::beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                                        atlantis::rhi::ClearColorValue colorClear, float depthClear) {
  beginHdrRendering(color, depth, colorClear, depthClear, false);
}

void VulkanCommandList::beginRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
                                        atlantis::rhi::ClearColorValue colorClear, float depthClear,
                                        atlantis::rhi::AttachmentLoad colorLoad) {
  beginHdrRendering(color, depth, colorClear, depthClear, false, nullptr, colorLoad);
}

void VulkanCommandList::beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color,
    atlantis::rhi::Texture& depth, atlantis::rhi::ClearColorValue colorClear) {
  beginHdrRendering(color, &depth, colorClear, 1.0f, true);
}

void VulkanCommandList::beginRenderingReadOnlyDepth(atlantis::rhi::HdrColorTarget& color,
    atlantis::rhi::Texture& depth, atlantis::rhi::ClearColorValue colorClear,
    atlantis::rhi::AttachmentLoad colorLoad) {
  beginHdrRendering(color, &depth, colorClear, 1.0f, true, nullptr, colorLoad);
}

void VulkanCommandList::beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color,
    atlantis::rhi::HdrColorTarget& second, atlantis::rhi::HdrColorTarget& third,
    atlantis::rhi::Texture& depth, atlantis::rhi::ClearColorValue colorClear, float depthClear) {
  using atlantis::rhi::DepthFormat;
  using atlantis::rhi::HdrFormat;
  if (&color == &second || &color == &third || &second == &third ||
      color.extent() != second.extent() || color.extent() != third.extent() ||
      color.extent() != depth.extent() || color.format() != HdrFormat::Rgba16Float ||
      second.format() != color.format() || third.format() != color.format() ||
      depth.format() != DepthFormat::D32Sfloat) {
    ATLANTIS_CHECK_MSG(false, "invalid ordered HDR attachments");
    recordingValid_ = false;
    return;
  }
  std::array<VkRenderingAttachmentInfo, 3> attachments{};
  const std::array targets{&color, &second, &third};
  for (std::size_t i = 0; i < targets.size(); ++i) {
    auto& attachment = attachments[i];
    attachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
    attachment.imageView = static_cast<VulkanHdrColorTarget&>(*targets[i]).imageView();
    attachment.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
  }
  attachments[0].clearValue.color = {.float32 = {colorClear.r, colorClear.g, colorClear.b, colorClear.a}};
  beginHdrRendering(color, &depth, colorClear, depthClear, false, attachments.data());
}

void VulkanCommandList::beginThreeColorRendering(atlantis::rhi::HdrColorTarget& color,
    atlantis::rhi::HdrColorTarget& second, atlantis::rhi::HdrColorTarget& third,
    atlantis::rhi::ClearColorValue colorClear) {
  using atlantis::rhi::HdrFormat;
  if (&color == &second || &color == &third || &second == &third ||
      color.extent() != second.extent() || color.extent() != third.extent() ||
      color.format() != HdrFormat::Rgba16Float || second.format() != color.format() ||
      third.format() != color.format()) {
    ATLANTIS_CHECK_MSG(false, "invalid depthless ordered HDR attachments");
    recordingValid_ = false;
    return;
  }
  std::array<VkRenderingAttachmentInfo, 3> attachments{};
  const std::array targets{&color, &second, &third};
  for (std::size_t i = 0; i < targets.size(); ++i) {
    auto& attachment = attachments[i];
    attachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
    attachment.imageView = static_cast<VulkanHdrColorTarget&>(*targets[i]).imageView();
    attachment.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    attachment.clearValue.color = {.float32 = {colorClear.r, colorClear.g, colorClear.b, colorClear.a}};
  }
  beginHdrRendering(color, nullptr, colorClear, 1.0f, false, attachments.data());
}

void VulkanCommandList::beginHdrRendering(atlantis::rhi::HdrColorTarget& color, atlantis::rhi::Texture* depth,
    atlantis::rhi::ClearColorValue colorClear, float depthClear, bool readOnly,
    const VkRenderingAttachmentInfo* attachments, atlantis::rhi::AttachmentLoad colorLoad) {
  auto& vulkanHdrColorTarget = static_cast<VulkanHdrColorTarget&>(color);

  VkRenderingAttachmentInfo colorAttachment{};
  colorAttachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
  colorAttachment.imageView = vulkanHdrColorTarget.imageView();
  colorAttachment.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
  colorAttachment.loadOp =
      colorLoad == atlantis::rhi::AttachmentLoad::Load ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR;
  colorAttachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
  colorAttachment.clearValue.color = VkClearColorValue{.float32 = {colorClear.r, colorClear.g, colorClear.b, colorClear.a}};

  VkRenderingAttachmentInfo depthAttachment{};
  if (depth != nullptr) {
    auto& vulkanDepth = static_cast<VulkanTexture&>(*depth);
    depthAttachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
    depthAttachment.imageView = vulkanDepth.imageView();
    depthAttachment.imageLayout = readOnly ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                                           : VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
    depthAttachment.loadOp = readOnly ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR;
    depthAttachment.storeOp = readOnly ? VK_ATTACHMENT_STORE_OP_NONE : VK_ATTACHMENT_STORE_OP_STORE;
    depthAttachment.clearValue.depthStencil = VkClearDepthStencilValue{depthClear, 0};
  }

  const atlantis::rhi::Extent2D extent = color.extent();
  VkRenderingInfo renderingInfo{};
  renderingInfo.sType = VK_STRUCTURE_TYPE_RENDERING_INFO;
  renderingInfo.renderArea = VkRect2D{{0, 0}, {extent.width, extent.height}};
  renderingInfo.layerCount = 1;
  renderingInfo.pColorAttachments = attachments ? attachments : &colorAttachment;
  renderingInfo.colorAttachmentCount = attachments ? 3 : 1;
  renderingInfo.pDepthAttachment = depth != nullptr ? &depthAttachment : nullptr;
  threeColorRendering_ = attachments != nullptr;

  ATLANTIS_CHECK(cmdBeginRendering_ != nullptr);
  cmdBeginRendering_(commandBuffer_, &renderingInfo);
  renderingActive_ = true;
  resetPassBindState();

  // See beginRendering(RenderTarget&, ...)'s own identical comment
  // above for why this viewport/scissor set is required here.
  const VkViewport viewport{
      .x = 0.0f,
      .y = 0.0f,
      .width = static_cast<float>(extent.width),
      .height = static_cast<float>(extent.height),
      .minDepth = 0.0f,
      .maxDepth = 1.0f,
  };
  vkCmdSetViewport(commandBuffer_, 0, 1, &viewport);
  vkCmdSetScissor(commandBuffer_, 0, 1, &renderingInfo.renderArea);
  renderArea_ = renderingInfo.renderArea.extent;
}

// Plan 0027 Milestone 2 (ADR-0072 D-2/D-4): a genuinely new depth-only
// scope, not a parameterization of either beginRendering() overload
// above -- both of those unconditionally attach a color image and
// hard-code colorAttachmentCount = 1. Modeled on their own structure
// with the color portion omitted entirely, matching the shadow-casting
// Pipeline's own hasColorAttachment == false shape.
void VulkanCommandList::beginRendering(atlantis::rhi::ShadowMap& depth, float depthClear) {
  auto& vulkanShadowMap = static_cast<VulkanShadowMap&>(depth);

  VkRenderingAttachmentInfo depthAttachment{};
  depthAttachment.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;
  depthAttachment.imageView = vulkanShadowMap.imageView();
  // See beginRendering(RenderTarget&, ...)'s own identical comment on
  // depthAttachment.imageLayout -- this attachment's own
  // transitionResource() call already brought the image to this exact
  // layout, so this must name the same one.
  depthAttachment.imageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
  depthAttachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
  depthAttachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
  depthAttachment.clearValue.depthStencil = VkClearDepthStencilValue{depthClear, 0};

  const atlantis::rhi::Extent2D extent = depth.extent();
  VkRenderingInfo renderingInfo{};
  renderingInfo.sType = VK_STRUCTURE_TYPE_RENDERING_INFO;
  renderingInfo.renderArea = VkRect2D{{0, 0}, {extent.width, extent.height}};
  renderingInfo.layerCount = 1;
  renderingInfo.colorAttachmentCount = 0;
  renderingInfo.pColorAttachments = nullptr;
  renderingInfo.pDepthAttachment = &depthAttachment;

  ATLANTIS_CHECK(cmdBeginRendering_ != nullptr);
  cmdBeginRendering_(commandBuffer_, &renderingInfo);
  renderingActive_ = true;
  resetPassBindState();

  // See beginRendering(RenderTarget&, ...)'s own identical comment above
  // for why this viewport/scissor set is required here -- sized to the
  // ShadowMap's own extent, independent of the frame's final-target
  // extent (ADR-0072 D-1).
  const VkViewport viewport{
      .x = 0.0f,
      .y = 0.0f,
      .width = static_cast<float>(extent.width),
      .height = static_cast<float>(extent.height),
      .minDepth = 0.0f,
      .maxDepth = 1.0f,
  };
  vkCmdSetViewport(commandBuffer_, 0, 1, &viewport);
  vkCmdSetScissor(commandBuffer_, 0, 1, &renderingInfo.renderArea);
  renderArea_ = renderingInfo.renderArea.extent;
}

void VulkanCommandList::endRendering() {
  ATLANTIS_CHECK(cmdEndRendering_ != nullptr);
  cmdEndRendering_(commandBuffer_);
  threeColorRendering_ = false;
  renderingActive_ = false;
  resetPassBindState();
}

void VulkanCommandList::resetPassBindState() noexcept {
  activeVkPipeline_ = VK_NULL_HANDLE;
  activeVertexBuffer_ = VK_NULL_HANDLE;
  activeInstanceBuffer_ = VK_NULL_HANDLE;
  activeSecondaryVertexBuffer_ = VK_NULL_HANDLE;
  activeIndexBuffer_ = VK_NULL_HANDLE;
  activeIndexType_ = VK_INDEX_TYPE_UINT16;
  hasActiveIndexBuffer_ = false;
  activeDescriptorSet_ = VK_NULL_HANDLE;
  activeDescriptorPipelineLayout_ = VK_NULL_HANDLE;
  descriptorBindRequested_ = false;
  descriptorWritesDirty_ = false;
}

void VulkanCommandList::bindPipeline(atlantis::rhi::Pipeline& pipeline) {
  auto& vulkanPipeline = static_cast<VulkanPipeline&>(pipeline);
  if (threeColorRendering_ != vulkanPipeline.hasThreeColorAttachments()) {
    ATLANTIS_CHECK_MSG(false, "pipeline and colour attachment layouts do not match");
    recordingValid_ = false;
    return;
  }
  const VkPipeline vkPipeline = vulkanPipeline.vkPipeline();
  auto descriptor = vulkanPipeline.descriptorSet();
  if (isolated()) {
    const auto it = isolatedSets_.find(vkPipeline);
    if (it == isolatedSets_.end()) {
      recordingValid_ = false;
      isolatedSet_ = nullptr;
      return;
    }
    isolatedSet_ = &it->second;
    descriptor = isolatedSet_->descriptor;
  } else if (descriptor == VK_NULL_HANDLE) {
    recordingValid_ = false;
    return;
  }
  if (!isolated() && vkPipeline == activeVkPipeline_) {
    return;
  }
  vkCmdBindPipeline(commandBuffer_, VK_PIPELINE_BIND_POINT_GRAPHICS, vkPipeline);
  ATL_PROFILE_ADD("pipeline_binds", 1);
  activeVkPipeline_ = vkPipeline;
  boundPipelineLayout_ = vulkanPipeline.pipelineLayout();
  boundDescriptorSet_ = descriptor;
  boundSampledTextureFirstBinding_ = vulkanPipeline.sampledTextureFirstBinding();
  boundSampledTextureBindingCount_ = vulkanPipeline.sampledTextureBindingCount();
  boundHasVertexStorageBuffer_ = vulkanPipeline.hasVertexStorageBuffer();
  boundFragmentStorageBufferCount_ = vulkanPipeline.fragmentStorageBufferCount();
  // Switching pipelines invalidates pass-scoped descriptor bind tracking
  // (Vulkan Spec 14.2.2 pipeline layout compatibility).
  activeDescriptorSet_ = VK_NULL_HANDLE;
  activeDescriptorPipelineLayout_ = VK_NULL_HANDLE;
  descriptorBindRequested_ = false;
  descriptorWritesDirty_ = false;
}

void VulkanCommandList::setIsolatedUniform(VkBuffer buffer) {
  if (!recordingValid_) return;
  if (isolatedSet_ == nullptr || boundSampledTextureFirstBinding_ != 1) {
    recordingValid_ = false;
    return;
  }
  if (isolatedSet_->uniform == buffer) return;
  if (isolatedSet_->sealed) {
    recordingValid_ = false;
    return;
  }
  const VkDescriptorBufferInfo info{buffer, 0, VK_WHOLE_SIZE};
  VkWriteDescriptorSet write{};
  write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
  write.dstSet = isolatedSet_->descriptor;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
  write.pBufferInfo = &info;
  vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
  isolatedSet_->uniform = buffer;
}

void VulkanCommandList::setIsolatedStorage(VkBuffer buffer) {
  if (!recordingValid_) return;
  if (isolatedSet_ == nullptr || !boundHasVertexStorageBuffer_) {
    recordingValid_ = false;
    return;
  }
  if (isolatedSet_->storage == buffer) return;
  if (isolatedSet_->sealed) {
    recordingValid_ = false;
    return;
  }
  const VkDescriptorBufferInfo info{buffer, 0, VK_WHOLE_SIZE};
  VkWriteDescriptorSet write{};
  write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
  write.dstSet = isolatedSet_->descriptor;
  write.dstBinding = atlantis::rhi::kVertexStorageBufferBinding;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
  write.pBufferInfo = &info;
  vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
  isolatedSet_->storage = buffer;
}

void VulkanCommandList::setIsolatedFragmentStorage(std::uint32_t binding, VkBuffer buffer) {
  if (!recordingValid_) return;
  if (isolatedSet_ == nullptr || binding < atlantis::rhi::kFragmentStorageBufferBaseBinding ||
      binding - atlantis::rhi::kFragmentStorageBufferBaseBinding >= boundFragmentStorageBufferCount_) {
    recordingValid_ = false;
    return;
  }
  const std::uint32_t slot = binding - atlantis::rhi::kFragmentStorageBufferBaseBinding;
  if (isolatedSet_->fragmentStorage[slot] == buffer) return;
  if (isolatedSet_->sealed) {
    recordingValid_ = false;
    return;
  }
  const VkDescriptorBufferInfo info{buffer, 0, VK_WHOLE_SIZE};
  VkWriteDescriptorSet write{};
  write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
  write.dstSet = isolatedSet_->descriptor;
  write.dstBinding = binding;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
  write.pBufferInfo = &info;
  vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
  isolatedSet_->fragmentStorage[slot] = buffer;
}

void VulkanCommandList::setIsolatedImage(std::uint32_t binding, const VkDescriptorImageInfo& image) {
  if (!recordingValid_) return;
  if (isolatedSet_ == nullptr || !isSampledTextureBindingInRange(
      boundSampledTextureFirstBinding_, boundSampledTextureBindingCount_, binding)) {
    recordingValid_ = false;
    return;
  }
  auto& previous = isolatedSet_->images[binding - boundSampledTextureFirstBinding_];
  if (previous.imageView == image.imageView && previous.sampler == image.sampler &&
      previous.imageLayout == image.imageLayout) return;
  if (isolatedSet_->sealed) {
    recordingValid_ = false;
    return;
  }
  VkWriteDescriptorSet write{};
  write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
  write.dstSet = isolatedSet_->descriptor;
  write.dstBinding = binding;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
  write.pImageInfo = &image;
  vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
  previous = image;
}

bool VulkanCommandList::bindIsolatedDrawSet() {
  if (!recordingValid_) return false;
  if (!isolated()) return true;
  if (isolatedSet_ == nullptr || (boundSampledTextureFirstBinding_ == 1 && isolatedSet_->uniform == VK_NULL_HANDLE) ||
      (boundHasVertexStorageBuffer_ && isolatedSet_->storage == VK_NULL_HANDLE)) {
    recordingValid_ = false;
    return false;
  }
  for (std::uint32_t i = 0; i < boundSampledTextureBindingCount_; ++i) {
    if (isolatedSet_->images[i].imageView == VK_NULL_HANDLE) {
      recordingValid_ = false;
      return false;
    }
  }
  for (std::uint32_t i = 0; i < boundFragmentStorageBufferCount_; ++i) {
    if (isolatedSet_->fragmentStorage[i] == VK_NULL_HANDLE) {
      recordingValid_ = false;
      return false;
    }
  }
  vkCmdBindDescriptorSets(commandBuffer_, VK_PIPELINE_BIND_POINT_GRAPHICS, boundPipelineLayout_, 0, 1,
                          &isolatedSet_->descriptor, 0, nullptr);
  isolatedSet_->sealed = true;
  return true;
}

bool VulkanCommandList::flushDrawDescriptors() {
  if (isolated()) return bindIsolatedDrawSet();
  if (!recordingValid_) return false;
  if (!descriptorBindRequested_) return true;
  if (activeDescriptorSet_ != boundDescriptorSet_ ||
      activeDescriptorPipelineLayout_ != boundPipelineLayout_ ||
      descriptorWritesDirty_) {
    vkCmdBindDescriptorSets(commandBuffer_, VK_PIPELINE_BIND_POINT_GRAPHICS, boundPipelineLayout_, 0, 1,
                            &boundDescriptorSet_, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_set_binds", 1);
    activeDescriptorSet_ = boundDescriptorSet_;
    activeDescriptorPipelineLayout_ = boundPipelineLayout_;
    descriptorWritesDirty_ = false;
  }
  return true;
}

void VulkanCommandList::bindVertexBuffer(atlantis::rhi::Buffer& buffer) {
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Vertex);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);
  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (vkBuffer == activeVertexBuffer_) return;
  const VkDeviceSize offset = 0;
  vkCmdBindVertexBuffers(commandBuffer_, 0, 1, &vkBuffer, &offset);
  ATL_PROFILE_ADD("vertex_buffer_binds", 1);
  activeVertexBuffer_ = vkBuffer;
}

void VulkanCommandList::bindInstanceBuffer(atlantis::rhi::Buffer& buffer) {
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Vertex);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);
  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (vkBuffer == activeInstanceBuffer_) return;
  const VkDeviceSize offset = 0;
  vkCmdBindVertexBuffers(commandBuffer_, 1, 1, &vkBuffer, &offset);
  ATL_PROFILE_ADD("instance_buffer_binds", 1);
  activeInstanceBuffer_ = vkBuffer;
}

void VulkanCommandList::bindSecondaryVertexBuffer(atlantis::rhi::Buffer& buffer) {
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Vertex);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);
  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (vkBuffer == activeSecondaryVertexBuffer_) return;
  const VkDeviceSize offset = 0;
  vkCmdBindVertexBuffers(commandBuffer_, 2, 1, &vkBuffer, &offset);
  ATL_PROFILE_ADD("secondary_vertex_buffer_binds", 1);
  activeSecondaryVertexBuffer_ = vkBuffer;
}

void VulkanCommandList::bindStorageBuffer(atlantis::rhi::Buffer& buffer) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Storage ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(boundHasVertexStorageBuffer_);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);
  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (isolated()) {
    setIsolatedStorage(vkBuffer);
    return;
  }
  if (auto [it, inserted] = storageBufferMemo_.try_emplace(boundDescriptorSet_, vkBuffer);
      inserted || it->second != vkBuffer) {
    VkDescriptorBufferInfo bufferInfo{};
    bufferInfo.buffer = vkBuffer;
    bufferInfo.offset = 0;
    bufferInfo.range = VK_WHOLE_SIZE;

    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = atlantis::rhi::kVertexStorageBufferBinding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
    write.pBufferInfo = &bufferInfo;

    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    it->second = vkBuffer;
    descriptorWritesDirty_ = true;
  }
  descriptorBindRequested_ = true;
}

void VulkanCommandList::bindFragmentStorageBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Storage ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(binding >= atlantis::rhi::kFragmentStorageBufferBaseBinding &&
                 binding - atlantis::rhi::kFragmentStorageBufferBaseBinding < boundFragmentStorageBufferCount_);
  const VkBuffer vkBuffer = static_cast<VulkanBuffer&>(buffer).vkBuffer();
  if (isolated()) {
    setIsolatedFragmentStorage(binding, vkBuffer);
    return;
  }
  const std::uint32_t slot = binding - atlantis::rhi::kFragmentStorageBufferBaseBinding;
  auto& slots = fragmentStorageMemos_[boundDescriptorSet_];
  if (slots[slot] != vkBuffer) {
    const VkDescriptorBufferInfo bufferInfo{vkBuffer, 0, VK_WHOLE_SIZE};
    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = binding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
    write.pBufferInfo = &bufferInfo;
    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    slots[slot] = vkBuffer;
    descriptorWritesDirty_ = true;
  }
  descriptorBindRequested_ = true;
}

void VulkanCommandList::transitionResource(atlantis::rhi::Buffer& target, atlantis::rhi::ResourceState before,
                                           atlantis::rhi::ResourceState after) {
  ATLANTIS_CHECK_MSG(!renderingActive_, "transitionResource(Buffer&) cannot be recorded inside a rendering scope");
  const BufferBarrierPlan plan = planBufferTransition(before, after);
  VkBufferMemoryBarrier barrier{};
  barrier.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER;
  barrier.srcAccessMask = plan.srcAccessMask;
  barrier.dstAccessMask = plan.dstAccessMask;
  barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
  barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
  barrier.buffer = static_cast<VulkanBuffer&>(target).vkBuffer();
  barrier.offset = 0;
  barrier.size = VK_WHOLE_SIZE;
  vkCmdPipelineBarrier(commandBuffer_, plan.srcStage, plan.dstStage, 0, 0, nullptr, 1, &barrier, 0, nullptr);
}

void VulkanCommandList::copyBuffer(atlantis::rhi::Buffer& source, atlantis::rhi::Buffer& destination,
                                   std::size_t sizeBytes, std::size_t sourceOffset, std::size_t destinationOffset) {
  ATLANTIS_CHECK_MSG(!renderingActive_, "copyBuffer() cannot be recorded inside a rendering scope");
  ATLANTIS_CHECK(sizeBytes > 0 && sourceOffset + sizeBytes <= source.sizeBytes() &&
                 destinationOffset + sizeBytes <= destination.sizeBytes());
  ATLANTIS_CHECK(source.purpose() == atlantis::rhi::BufferPurpose::Staging ||
                 source.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 source.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  ATLANTIS_CHECK(destination.purpose() == atlantis::rhi::BufferPurpose::Readback ||
                 destination.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 destination.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  const VkBufferCopy region{sourceOffset, destinationOffset, sizeBytes};
  vkCmdCopyBuffer(commandBuffer_, static_cast<VulkanBuffer&>(source).vkBuffer(),
                  static_cast<VulkanBuffer&>(destination).vkBuffer(), 1, &region);
}

void VulkanCommandList::fillBuffer(atlantis::rhi::Buffer& destination, std::size_t offsetBytes, std::size_t sizeBytes,
                                   std::uint32_t value) {
  ATLANTIS_CHECK_MSG(!renderingActive_, "fillBuffer() cannot be recorded inside a rendering scope");
  ATLANTIS_CHECK(sizeBytes > 0 && (offsetBytes % 4) == 0 && (sizeBytes % 4) == 0 &&
                 offsetBytes + sizeBytes <= destination.sizeBytes());
  ATLANTIS_CHECK(destination.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 destination.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage ||
                 destination.purpose() == atlantis::rhi::BufferPurpose::Readback);
  vkCmdFillBuffer(commandBuffer_, static_cast<VulkanBuffer&>(destination).vkBuffer(), offsetBytes, sizeBytes, value);
}

std::size_t VulkanCommandList::findComputeBindingSlot(std::uint32_t binding,
                                                      atlantis::rhi::ComputeDescriptorType type) const {
  ATLANTIS_CHECK_MSG(boundComputePipeline_ != nullptr, "compute binding recorded before bindComputePipeline()");
  const auto& bindings = boundComputePipeline_->bindings();
  for (std::size_t i = 0; i < bindings.size(); ++i) {
    if (bindings[i].binding == binding) {
      ATLANTIS_CHECK_MSG(bindings[i].type == type, "compute descriptor type mismatch for binding");
      return i;
    }
  }
  ATLANTIS_CHECK_MSG(false, "compute binding index not declared by bound ComputePipeline");
  return atlantis::rhi::kMaxComputeBindings;
}

void VulkanCommandList::stageComputeImage(std::uint32_t binding, VkImageView view, VkSampler sampler) {
  const std::size_t slot = findComputeBindingSlot(binding, atlantis::rhi::ComputeDescriptorType::SampledTexture);
  if (slot >= atlantis::rhi::kMaxComputeBindings) return;
  stagedComputeBindings_[slot] = StagedComputeBinding{
      .bound = true,
      .type = atlantis::rhi::ComputeDescriptorType::SampledTexture,
      .buffer = {},
      .image = VkDescriptorImageInfo{sampler, view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},
  };
}

VkDescriptorSet VulkanCommandList::allocateComputeDescriptorSet(VkDescriptorSetLayout layout) {
  auto tryAlloc = [&](VkDescriptorPool pool) -> VkDescriptorSet {
    VkDescriptorSetAllocateInfo allocInfo{};
    allocInfo.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
    allocInfo.descriptorPool = pool;
    allocInfo.descriptorSetCount = 1;
    allocInfo.pSetLayouts = &layout;
    VkDescriptorSet set = VK_NULL_HANDLE;
    return vkAllocateDescriptorSets(device_, &allocInfo, &set) == VK_SUCCESS ? set : VK_NULL_HANDLE;
  };
  if (!computeDescriptorPools_.empty()) {
    if (VkDescriptorSet set = tryAlloc(computeDescriptorPools_.back()); set != VK_NULL_HANDLE) return set;
  }
  constexpr std::uint32_t kChunkSets = 32U;
  const std::array<VkDescriptorPoolSize, 3> poolSizes = {{
      {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, kChunkSets * 4U},
      {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, kChunkSets * 10U},
      {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, kChunkSets * 12U},
  }};
  VkDescriptorPoolCreateInfo poolInfo{};
  poolInfo.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
  poolInfo.maxSets = kChunkSets;
  poolInfo.poolSizeCount = static_cast<std::uint32_t>(poolSizes.size());
  poolInfo.pPoolSizes = poolSizes.data();
  VkDescriptorPool pool = VK_NULL_HANDLE;
  if (vkCreateDescriptorPool(device_, &poolInfo, nullptr, &pool) != VK_SUCCESS) {
    recordingValid_ = false;
    return VK_NULL_HANDLE;
  }
  computeDescriptorPools_.push_back(pool);
  VkDescriptorSet set = tryAlloc(pool);
  if (set == VK_NULL_HANDLE) recordingValid_ = false;
  return set;
}

void VulkanCommandList::bindComputePipeline(atlantis::rhi::ComputePipeline& pipeline) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK_MSG(!renderingActive_, "bindComputePipeline() cannot be recorded inside a rendering scope");
  boundComputePipeline_ = &static_cast<const VulkanComputePipeline&>(pipeline);
  stagedComputeBindings_ = {};
  vkCmdBindPipeline(commandBuffer_, VK_PIPELINE_BIND_POINT_COMPUTE, boundComputePipeline_->vkPipeline());
  ATL_PROFILE_ADD("pipeline_binds", 1);
}

void VulkanCommandList::bindComputeUniformBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Uniform);
  const std::size_t slot = findComputeBindingSlot(binding, atlantis::rhi::ComputeDescriptorType::UniformBuffer);
  if (slot >= atlantis::rhi::kMaxComputeBindings) return;
  stagedComputeBindings_[slot] = StagedComputeBinding{
      .bound = true,
      .type = atlantis::rhi::ComputeDescriptorType::UniformBuffer,
      .buffer = VkDescriptorBufferInfo{static_cast<VulkanBuffer&>(buffer).vkBuffer(), 0, VK_WHOLE_SIZE},
      .image = {},
  };
}

void VulkanCommandList::bindComputeStorageBuffer(std::uint32_t binding, atlantis::rhi::Buffer& buffer) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Storage ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::StorageReadWrite ||
                 buffer.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  const std::size_t slot = findComputeBindingSlot(binding, atlantis::rhi::ComputeDescriptorType::StorageBuffer);
  if (slot >= atlantis::rhi::kMaxComputeBindings) return;
  stagedComputeBindings_[slot] = StagedComputeBinding{
      .bound = true,
      .type = atlantis::rhi::ComputeDescriptorType::StorageBuffer,
      .buffer = VkDescriptorBufferInfo{static_cast<VulkanBuffer&>(buffer).vkBuffer(), 0, VK_WHOLE_SIZE},
      .image = {},
  };
}

void VulkanCommandList::bindComputeTexture(std::uint32_t binding, const atlantis::rhi::SampledTexture& texture,
                                           const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  stageComputeImage(binding, static_cast<const VulkanSampledTexture&>(texture).imageView(),
                    static_cast<const VulkanSampler&>(sampler).sampler());
}

void VulkanCommandList::bindComputeTexture(std::uint32_t binding, const atlantis::rhi::HdrColorTarget& texture,
                                           const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  stageComputeImage(binding, static_cast<const VulkanHdrColorTarget&>(texture).imageView(),
                    static_cast<const VulkanSampler&>(sampler).sampler());
}

void VulkanCommandList::bindComputeTexture(std::uint32_t binding, const atlantis::rhi::ShadowMap& texture,
                                           const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  stageComputeImage(binding, static_cast<const VulkanShadowMap&>(texture).imageView(),
                    static_cast<const VulkanSampler&>(sampler).sampler());
}

void VulkanCommandList::bindComputeDepthTexture(std::uint32_t binding, const atlantis::rhi::Texture& texture,
                                                const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  const auto& depth = static_cast<const VulkanTexture&>(texture);
  ATLANTIS_CHECK_MSG(depth.isSampleable(), "bindComputeDepthTexture() requires a sampleable depth texture");
  stageComputeImage(binding, depth.imageView(), static_cast<const VulkanSampler&>(sampler).sampler());
}

void VulkanCommandList::pushComputeConstant(const void* data, std::size_t sizeBytes) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK_MSG(!renderingActive_, "pushComputeConstant() cannot be recorded inside a rendering scope");
  ATLANTIS_CHECK(boundComputePipeline_ != nullptr && sizeBytes <= boundComputePipeline_->pushConstantSizeBytes());
  vkCmdPushConstants(commandBuffer_, boundComputePipeline_->pipelineLayout(), VK_SHADER_STAGE_COMPUTE_BIT, 0,
                     static_cast<std::uint32_t>(sizeBytes), data);
  ATL_PROFILE_ADD("push_constants", 1);
}

void VulkanCommandList::dispatch(std::uint32_t groupCountX, std::uint32_t groupCountY, std::uint32_t groupCountZ) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK_MSG(!renderingActive_, "dispatch() cannot be recorded inside a rendering scope");
  ATLANTIS_CHECK(boundComputePipeline_ != nullptr && groupCountX > 0 && groupCountY > 0 && groupCountZ > 0);
  const auto& bindings = boundComputePipeline_->bindings();
  if (!bindings.empty()) {
    const VkDescriptorSet set = allocateComputeDescriptorSet(boundComputePipeline_->descriptorSetLayout());
    if (set == VK_NULL_HANDLE) return;
    std::array<VkWriteDescriptorSet, atlantis::rhi::kMaxComputeBindings> writes{};
    for (std::size_t i = 0; i < bindings.size(); ++i) {
      const auto& staged = stagedComputeBindings_[i];
      ATLANTIS_CHECK_MSG(staged.bound, "dispatch() called with an unbound compute descriptor slot");
      if (!staged.bound) {
        recordingValid_ = false;
        return;
      }
      auto& w = writes[i];
      w.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
      w.dstSet = set;
      w.dstBinding = bindings[i].binding;
      w.descriptorCount = 1;
      switch (bindings[i].type) {
        case atlantis::rhi::ComputeDescriptorType::UniformBuffer:
          w.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
          w.pBufferInfo = &staged.buffer;
          break;
        case atlantis::rhi::ComputeDescriptorType::SampledTexture:
          w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
          w.pImageInfo = &staged.image;
          break;
        case atlantis::rhi::ComputeDescriptorType::StorageBuffer:
          w.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
          w.pBufferInfo = &staged.buffer;
          break;
      }
    }
    vkUpdateDescriptorSets(device_, static_cast<std::uint32_t>(bindings.size()), writes.data(), 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", static_cast<double>(bindings.size()));
    vkCmdBindDescriptorSets(commandBuffer_, VK_PIPELINE_BIND_POINT_COMPUTE, boundComputePipeline_->pipelineLayout(), 0,
                            1, &set, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_set_binds", 1);
  }
  vkCmdDispatch(commandBuffer_, groupCountX, groupCountY, groupCountZ);
}

void VulkanCommandList::bindIndexBuffer(atlantis::rhi::Buffer& buffer) {
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Index);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);

  // Spec 0039/ADR-0086: the whole of this backend's index-width surface.
  // The type is a property of the Buffer, fixed when its bytes were
  // written, so this call site cannot disagree with its own contents. No
  // default label, deliberately -- /w14062 then fails the build if
  // rhi::IndexType ever gains a third enumerator.
  VkIndexType vkIndexType = VK_INDEX_TYPE_UINT16;
  switch (vulkanBuffer.indexType()) {
    case atlantis::rhi::IndexType::Uint16:
      vkIndexType = VK_INDEX_TYPE_UINT16;
      break;
    case atlantis::rhi::IndexType::Uint32:
      vkIndexType = VK_INDEX_TYPE_UINT32;
      break;
  }

  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (hasActiveIndexBuffer_ && vkBuffer == activeIndexBuffer_ && vkIndexType == activeIndexType_) return;
  vkCmdBindIndexBuffer(commandBuffer_, vkBuffer, 0, vkIndexType);
  ATL_PROFILE_ADD("index_buffer_binds", 1);
  activeIndexBuffer_ = vkBuffer;
  activeIndexType_ = vkIndexType;
  hasActiveIndexBuffer_ = true;
}

void VulkanCommandList::bindUniformBuffer(atlantis::rhi::Buffer& buffer) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(buffer.purpose() == atlantis::rhi::BufferPurpose::Uniform);
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(buffer);
  const VkBuffer vkBuffer = vulkanBuffer.vkBuffer();
  if (isolated()) {
    setIsolatedUniform(vkBuffer);
    return;
  }

  // See this class's own header comment on uniformBufferMemo_ for why
  // this call is skipped, and only this call, when it would be an exact
  // redundant repeat: Vulkan invalidates a command buffer if a
  // VkDescriptorSet already bound via vkCmdBindDescriptorSets earlier in
  // this same recording is written again via vkUpdateDescriptorSets (no
  // UPDATE_AFTER_BIND, Section 10). Keyed by the set itself (2026-09-14
  // fix) so a non-consecutive revisit of the same set still finds its
  // own already-written value, not whatever a different, intervening
  // set's own touch last left behind.
  if (auto [it, inserted] = uniformBufferMemo_.try_emplace(boundDescriptorSet_, vkBuffer);
      inserted || it->second != vkBuffer) {
    VkDescriptorBufferInfo bufferInfo{};
    bufferInfo.buffer = vkBuffer;
    bufferInfo.offset = 0;
    bufferInfo.range = VK_WHOLE_SIZE;

    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = 0;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
    write.pBufferInfo = &bufferInfo;

    // vkUpdateDescriptorSets returns void -- no VkResult exists for this
    // call (Plan 0007 Section 10).
    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    it->second = vkBuffer;
    descriptorWritesDirty_ = true;
  }

  descriptorBindRequested_ = true;
}

void VulkanCommandList::bindTexture(std::uint32_t binding, const atlantis::rhi::SampledTexture& texture,
                                     const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(isSampledTextureBindingInRange(boundSampledTextureFirstBinding_,
                                                boundSampledTextureBindingCount_, binding));
  ATLANTIS_CHECK(binding < kMaxTextureBindingSlots);
  const auto& vulkanTexture = static_cast<const VulkanSampledTexture&>(texture);
  const auto& vulkanSampler = static_cast<const VulkanSampler&>(sampler);

  VkDescriptorImageInfo imageInfo{};
  imageInfo.sampler = vulkanSampler.sampler();
  imageInfo.imageView = vulkanTexture.imageView();
  // Precondition, enforced by render_graph::execute()'s own algorithm, not
  // re-checked here: texture must already be in
  // VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL (ResourceState::ShaderRead)
  // when this is called -- see resource_state_mapping.h's own note.
  imageInfo.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  if (isolated()) {
    setIsolatedImage(binding, imageInfo);
    return;
  }

  // Same redundant-write memo as bindUniformBuffer() above, and for the
  // same reason and the same 2026-09-14 fix (this class's own header
  // comment on uniformBufferMemo_/textureDescriptorMemos_): a textured
  // Material shared by multiple DrawItems in one frame calls
  // bindTexture() again for every item, each with byte-identical
  // VkDescriptorImageInfo contents, so the redundant vkUpdateDescriptorSets
  // call (and only that call) is skipped when this exact
  // (SampledTexture, Sampler) pair already sits at this (descriptor
  // set, binding) slot, however many other sets were touched in between.
  TextureBindingMemo& memo = textureDescriptorMemos_[boundDescriptorSet_][binding];
  if (&vulkanTexture != memo.colorSource || &vulkanSampler != memo.sampler) {
    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = binding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &imageInfo;

    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    memo.colorSource = &vulkanTexture;
    memo.shadowMap = nullptr;
    memo.depthTexture = nullptr;
    memo.sampler = &vulkanSampler;
    descriptorWritesDirty_ = true;
  }

  descriptorBindRequested_ = true;
}

// Plan 0024 Milestone 2 (ADR-0068 D-10): used only by the output-
// transform pass, which draws the fullscreen triangle exactly once per
// frame -- unlike bindTexture(SampledTexture&, ...) above (called
// repeatedly for multiple DrawItems sharing one Material in the same
// recording), there is no repeated-call redundancy to memoize here, so
// this overload always issues the descriptor write unconditionally.
// dstBinding = 0, not 1 -- the output-transform descriptor contract's
// own sole binding (no uniform buffer at binding 0, unlike every
// MaterialKind contract), matching outputTransformExpectedDescriptorContract().
void VulkanCommandList::bindTexture(std::uint32_t binding, const atlantis::rhi::HdrColorTarget& texture,
                                     const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(isSampledTextureBindingInRange(boundSampledTextureFirstBinding_,
                                                boundSampledTextureBindingCount_, binding));
  const auto& vulkanHdrColorTarget = static_cast<const VulkanHdrColorTarget&>(texture);
  const auto& vulkanSampler = static_cast<const VulkanSampler&>(sampler);

  VkDescriptorImageInfo imageInfo{};
  imageInfo.sampler = vulkanSampler.sampler();
  imageInfo.imageView = vulkanHdrColorTarget.imageView();
  // Precondition, enforced by render_graph::execute()'s own algorithm,
  // not re-checked here: texture must already be in
  // VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL (ResourceState::ShaderRead)
  // when this is called.
  imageInfo.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  if (isolated()) {
    setIsolatedImage(binding, imageInfo);
    return;
  }

  VkWriteDescriptorSet write{};
  write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
  write.dstSet = boundDescriptorSet_;
  write.dstBinding = binding;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
  write.pImageInfo = &imageInfo;

  vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
  ATL_PROFILE_ADD("descriptor_writes", 1);
  descriptorWritesDirty_ = true;
  descriptorBindRequested_ = true;
}

void VulkanCommandList::bindDepthTexture(std::uint32_t binding, const atlantis::rhi::Texture& texture,
                                     const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(texture.isSampleable());
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(isSampledTextureBindingInRange(boundSampledTextureFirstBinding_,
                                                boundSampledTextureBindingCount_, binding));
  ATLANTIS_CHECK(binding < kMaxTextureBindingSlots);
  const auto& vulkanDepth = static_cast<const VulkanTexture&>(texture);
  const auto& vulkanSampler = static_cast<const VulkanSampler&>(sampler);

  VkDescriptorImageInfo imageInfo{};
  imageInfo.sampler = vulkanSampler.sampler();
  imageInfo.imageView = vulkanDepth.imageView();
  // Precondition, enforced by render_graph::execute()'s own algorithm,
  // not re-checked here: texture must already be in
  // VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL (ResourceState::ShaderRead)
  // when this is called.
  imageInfo.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  if (isolated()) {
    setIsolatedImage(binding, imageInfo);
    return;
  }

  // Memoize identical (depthTexture, sampler) writes per (descriptor set,
  // binding), matching bindTexture(SampledTexture&) and bindTexture(ShadowMap&):
  // soft VFX sprite/ribbon runs and projected decals sharing one pipeline
  // re-bind the same scene depth texture for every draw in a recording, and
  // re-writing a non-UPDATE_AFTER_BIND descriptor set invalidates the
  // recording VkCommandBuffer (VUID-vkCmdPushConstants-commandBuffer-recording).
  TextureBindingMemo& memo = textureDescriptorMemos_[boundDescriptorSet_][binding];
  if (&vulkanDepth != memo.depthTexture || &vulkanSampler != memo.sampler) {
    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = binding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &imageInfo;

    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    memo.colorSource = nullptr;
    memo.shadowMap = nullptr;
    memo.depthTexture = &vulkanDepth;
    memo.sampler = &vulkanSampler;
    descriptorWritesDirty_ = true;
  }

  descriptorBindRequested_ = true;
}

// Plan 0027 Milestone 2 (ADR-0072 D-4/D-7): memoized, like
// bindTexture(SampledTexture&, ...) above -- not like
// bindTexture(HdrColorTarget&, ...) just above, which is unconditional
// (drawn once per frame). The shadow-map binding is re-issued once per
// PbrDirectLit/pbr_ibl DrawItem, the same repeated-per-draw pattern the
// base-color sampler already has.
void VulkanCommandList::bindTexture(std::uint32_t binding, const atlantis::rhi::ShadowMap& texture,
                                     const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(isSampledTextureBindingInRange(boundSampledTextureFirstBinding_,
                                                boundSampledTextureBindingCount_, binding));
  ATLANTIS_CHECK(binding < kMaxTextureBindingSlots);
  const auto& vulkanShadowMap = static_cast<const VulkanShadowMap&>(texture);
  const auto& vulkanSampler = static_cast<const VulkanSampler&>(sampler);

  VkDescriptorImageInfo imageInfo{};
  imageInfo.sampler = vulkanSampler.sampler();
  imageInfo.imageView = vulkanShadowMap.imageView();
  // Precondition, enforced by render_graph::execute()'s own algorithm,
  // not re-checked here: texture must already be in
  // VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL (ResourceState::ShaderRead)
  // when this is called.
  imageInfo.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  if (isolated()) {
    setIsolatedImage(binding, imageInfo);
    return;
  }

  // Same redundant-write memo as bindTexture(SampledTexture&, ...)
  // above, and for the same reason and the same 2026-09-14 fix -- a
  // PbrDirectLit/pbr_ibl Material shared by multiple DrawItems in one
  // frame calls this again for every item, each with byte-identical
  // VkDescriptorImageInfo contents (the one shared ShadowMap/Sampler
  // pair for the whole frame).
  TextureBindingMemo& memo = textureDescriptorMemos_[boundDescriptorSet_][binding];
  if (&vulkanShadowMap != memo.shadowMap || &vulkanSampler != memo.sampler) {
    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = binding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &imageInfo;

    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    memo.colorSource = nullptr;
    memo.shadowMap = &vulkanShadowMap;
    memo.depthTexture = nullptr;
    memo.sampler = &vulkanSampler;
    descriptorWritesDirty_ = true;
  }

  descriptorBindRequested_ = true;
}

void VulkanCommandList::pushConstant(const void* data, std::size_t sizeBytes) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(boundPipelineLayout_ != VK_NULL_HANDLE);
  // Plan 0023 Milestone 3 (ADR-0067 D-4): matches this Pipeline's own
  // widened VkPushConstantRange::stageFlags (vulkan_device.cpp) --
  // VERTEX | FRAGMENT unconditionally, for every Pipeline. Vulkan
  // requires this call's stageFlags to exactly match the range it
  // targets.
  vkCmdPushConstants(commandBuffer_, boundPipelineLayout_, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                      0, static_cast<std::uint32_t>(sizeBytes), data);
  ATL_PROFILE_ADD("push_constants", 1);
}

void VulkanCommandList::drawIndexed(std::uint32_t indexCount) {
  if (!flushDrawDescriptors()) return;
  vkCmdDrawIndexed(commandBuffer_, indexCount, 1, 0, 0, 0);
  ATL_PROFILE_ADD("draw_calls", 1);
  ATL_PROFILE_ADD("triangles", indexCount / 3);
}

// Plan 0056 P4 (ADR-0108 D3, J2): the ranged draw. drawIndexed(indexCount)
// above is this with firstIndex = 0, vertexOffset = 0.
void VulkanCommandList::drawIndexed(std::uint32_t indexCount, std::uint32_t firstIndex, std::int32_t vertexOffset) {
  if (!flushDrawDescriptors()) return;
  vkCmdDrawIndexed(commandBuffer_, indexCount, 1, firstIndex, vertexOffset, 0);
  ATL_PROFILE_ADD("draw_calls", 1);
  ATL_PROFILE_ADD("triangles", indexCount / 3);
}

void VulkanCommandList::drawIndexedInstanced(std::uint32_t indexCount, std::uint32_t instanceCount,
                                             std::uint32_t firstIndex, std::int32_t vertexOffset,
                                             std::uint32_t firstInstance) {
  ATLANTIS_CHECK(instanceCount > 0);
  if (!flushDrawDescriptors()) return;
  vkCmdDrawIndexed(commandBuffer_, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
  ATL_PROFILE_ADD("draw_calls", 1);
  ATL_PROFILE_ADD("triangles",
                  static_cast<double>(static_cast<std::uint64_t>(indexCount / 3) * instanceCount));
}

void VulkanCommandList::drawIndexedIndirect(atlantis::rhi::Buffer& indirectBuffer, std::size_t offsetBytes) {
  ATLANTIS_CHECK(indirectBuffer.purpose() == atlantis::rhi::BufferPurpose::IndirectStorage);
  ATLANTIS_CHECK((offsetBytes % 4U) == 0U && offsetBytes + 20U <= indirectBuffer.sizeBytes());
  if (!flushDrawDescriptors()) return;
  vkCmdDrawIndexedIndirect(commandBuffer_, static_cast<VulkanBuffer&>(indirectBuffer).vkBuffer(), offsetBytes, 1U, 20U);
  ATL_PROFILE_ADD("draw_calls", 1);
}

// Plan 0056 P4 (ADR-0108 D3 "scissored triangles", J2): clamped to the current
// render area, so a rectangle partly or wholly outside it is legal (an empty
// intersection scissors everything away).
void VulkanCommandList::setScissor(atlantis::rhi::Rect2D rect) {
  const auto areaWidth = static_cast<std::int64_t>(renderArea_.width);
  const auto areaHeight = static_cast<std::int64_t>(renderArea_.height);
  const std::int64_t x0 = std::clamp<std::int64_t>(rect.x, 0, areaWidth);
  const std::int64_t y0 = std::clamp<std::int64_t>(rect.y, 0, areaHeight);
  const std::int64_t x1 = std::clamp<std::int64_t>(static_cast<std::int64_t>(rect.x) + rect.extent.width, x0, areaWidth);
  const std::int64_t y1 = std::clamp<std::int64_t>(static_cast<std::int64_t>(rect.y) + rect.extent.height, y0, areaHeight);
  const VkRect2D scissor{{static_cast<std::int32_t>(x0), static_cast<std::int32_t>(y0)},
                         {static_cast<std::uint32_t>(x1 - x0), static_cast<std::uint32_t>(y1 - y0)}};
  vkCmdSetScissor(commandBuffer_, 0, 1, &scissor);
}

void VulkanCommandList::setViewport(atlantis::rhi::Rect2D rect) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(renderingActive_);
  ATLANTIS_CHECK(rect.x >= 0 && rect.y >= 0 && rect.extent.width > 0 && rect.extent.height > 0);
  ATLANTIS_CHECK(static_cast<std::uint64_t>(rect.x) + rect.extent.width <= renderArea_.width &&
                 static_cast<std::uint64_t>(rect.y) + rect.extent.height <= renderArea_.height);
  const VkViewport viewport{
      static_cast<float>(rect.x), static_cast<float>(rect.y),
      static_cast<float>(rect.extent.width), static_cast<float>(rect.extent.height), 0.0f, 1.0f};
  vkCmdSetViewport(commandBuffer_, 0, 1, &viewport);
}

// The evaluated visibility is sampled by every draw sharing an AO pipeline.
// Repeated identical binds must leave the non-update-after-bind set intact.
void VulkanCommandList::bindTexture(std::uint32_t binding, const atlantis::rhi::RenderTarget& sampledTarget,
                                     const atlantis::rhi::Sampler& sampler) {
  if (!recordingValid_) return;
  ATLANTIS_CHECK(boundDescriptorSet_ != VK_NULL_HANDLE);
  ATLANTIS_CHECK(isSampledTextureBindingInRange(boundSampledTextureFirstBinding_,
                                                boundSampledTextureBindingCount_, binding));
  ATLANTIS_CHECK(binding < kMaxTextureBindingSlots);
  const auto* offscreen = dynamic_cast<const VulkanOffscreenRenderTarget*>(&sampledTarget);
  ATLANTIS_CHECK_MSG(offscreen != nullptr && offscreen->isSampleable(),
                     "bindTexture() received a RenderTarget that is not a sampled offscreen target");
  if (offscreen == nullptr || !offscreen->isSampleable()) return;
  const auto& vulkanSampler = static_cast<const VulkanSampler&>(sampler);

  VkDescriptorImageInfo imageInfo{};
  imageInfo.sampler = vulkanSampler.sampler();
  imageInfo.imageView = offscreen->imageView();
  // Precondition, not re-checked here: the target is in
  // VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL (ResourceState::ShaderRead).
  imageInfo.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  if (isolated()) {
    setIsolatedImage(binding, imageInfo);
    return;
  }

  TextureBindingMemo& memo = textureDescriptorMemos_[boundDescriptorSet_][binding];
  if (offscreen != memo.colorSource || &vulkanSampler != memo.sampler) {
    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = boundDescriptorSet_;
    write.dstBinding = binding;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &imageInfo;

    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    ATL_PROFILE_ADD("descriptor_writes", 1);
    memo.colorSource = offscreen;
    memo.shadowMap = nullptr;
    memo.depthTexture = nullptr;
    memo.sampler = &vulkanSampler;
    descriptorWritesDirty_ = true;
  }
  descriptorBindRequested_ = true;
}

void VulkanCommandList::copyRenderTargetToBuffer(atlantis::rhi::RenderTarget& source,
                                                  atlantis::rhi::Buffer& destination) {
  // Pointer-form, exception-free -- same rationale as transitionResource()
  // above.
  auto* access = dynamic_cast<VulkanRenderTargetAccess*>(&source);
  ATLANTIS_CHECK_MSG(access != nullptr,
                      "copyRenderTargetToBuffer() received a RenderTarget not produced by this module");
  // Only one concrete Buffer implementation exists in Phase 1 (ADR-0001) --
  // this plan does not add a second one, so no dynamic_cast is needed here,
  // unlike source above.
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(destination);
  const atlantis::rhi::Extent2D sourceExtent = source.extent();

  VkBufferImageCopy region{};
  region.bufferOffset = 0;
  region.bufferRowLength = 0;    // 0 = tightly packed (ADR-0040)
  region.bufferImageHeight = 0;  // 0 = tightly packed (ADR-0040)
  region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
  region.imageOffset = {0, 0, 0};
  region.imageExtent = {sourceExtent.width, sourceExtent.height, 1};
  // No additional vkCmdPipelineBarrier for host-visibility is added here --
  // destination's memory is host-coherent (ADR-0023), and
  // Device::waitIdle()'s existing vkDeviceWaitIdle() call already
  // establishes the device-to-host visibility guarantee the Vulkan
  // specification's host-write-ordering rules provide for a fully-drained
  // device, matching this codebase's existing precedent (the camera
  // uniform Buffer's own write-timing argument, ADR-0023).
  vkCmdCopyImageToBuffer(commandBuffer_, access->image(), VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                          vulkanBuffer.vkBuffer(), 1, &region);
}

void VulkanCommandList::copyBufferToTexture(atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination) {
  const atlantis::rhi::SampledTextureUploadRegion region{.extent = destination.extent()};
  copyBufferToTexture(source, destination, std::span<const atlantis::rhi::SampledTextureUploadRegion>(&region, 1));
}

void VulkanCommandList::copyBufferToTexture(
    atlantis::rhi::Buffer& source, atlantis::rhi::SampledTexture& destination,
    std::span<const atlantis::rhi::SampledTextureUploadRegion> regions) {
  ATLANTIS_CHECK(source.purpose() == atlantis::rhi::BufferPurpose::Staging);
  // Only one concrete Buffer implementation exists in Phase 1 (ADR-0001) --
  // no dynamic_cast needed, matching copyRenderTargetToBuffer()'s own note
  // on destination there.
  auto& vulkanBuffer = static_cast<VulkanBuffer&>(source);
  auto& vulkanTexture = static_cast<VulkanSampledTexture&>(destination);
  ATLANTIS_CHECK(!regions.empty());
  std::vector<VkBufferImageCopy> vkRegions;
  vkRegions.reserve(regions.size());
  for (const atlantis::rhi::SampledTextureUploadRegion& sourceRegion : regions) {
    ATLANTIS_CHECK(isValidSampledTextureUploadRegion(destination.extent(), destination.format(),
                                                     destination.dimension(), destination.mipLevelCount(),
                                                     source.sizeBytes(), sourceRegion,
                                                     destination.arrayLayerCount()));
    VkBufferImageCopy region{};
    region.bufferOffset = sourceRegion.bufferOffsetBytes;
    region.bufferRowLength = 0;
    region.bufferImageHeight = 0;
    region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, sourceRegion.mipLevel, sourceRegion.arrayLayer, 1};
    region.imageOffset = {0, 0, 0};
    region.imageExtent = {sourceRegion.extent.width, sourceRegion.extent.height, 1};
    vkRegions.push_back(region);
  }
  // Precondition, enforced by buildTextureUploadPass() (Spec 0016 D4), not
  // re-checked here: destination must already be in
  // VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL (ResourceState::TransferDestination)
  // when this is called.
  vkCmdCopyBufferToImage(commandBuffer_, vulkanBuffer.vkBuffer(), vulkanTexture.image(),
                          VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, static_cast<std::uint32_t>(vkRegions.size()),
                          vkRegions.data());
  ATL_PROFILE_ADD("upload_bytes", source.sizeBytes());
}

}  // namespace atlantis::vulkan_backend::detail
