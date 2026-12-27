#include "resource_state_mapping.h"

#include <utility>

#include <atlantis/assert.h>

namespace atlantis::vulkan_backend::detail {

namespace {

using atlantis::rhi::ResourceState;

// The three Undefined -> X entries below are the first barrier a frame
// records on an acquired swapchain image (the scene's output transform, the
// UI pass, Spec 0006's clear, or a frame that only presents). Their layout
// transition writes the image, so it must not start before the presentation
// engine has finished with it. submit() waits on the acquire semaphore at
// VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT (vulkan_device.cpp); a
// barrier whose source stage is that same stage chains onto the wait, while
// TOP_OF_PIPE leaves the transition unordered against it -- the
// WRITE_AFTER_READ synchronization validation reports against
// vkAcquireNextImageKHR. So the source stage is COLOR_ATTACHMENT_OUTPUT (no
// source access: the old contents are discarded). For an offscreen target,
// which has no semaphore, this only adds an execution dependency on earlier
// colour output. kAcquireWaitStage is declared in resource_state_mapping.h.

[[nodiscard]] ImageBarrierPlan undefinedToColorAttachmentWrite() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
      .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
      .srcAccessMask = 0,
      .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
      .srcStage = kAcquireWaitStage,
      .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan colorAttachmentWriteToPresentSource() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
      .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
      .dstAccessMask = 0,
      .srcStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
      .dstStage = VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan undefinedToPresentSource() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
      .newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
      .srcAccessMask = 0,
      .dstAccessMask = 0,
      .srcStage = kAcquireWaitStage,
      .dstStage = VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
  };
}

// Spec 0007 / ADR-0025: the real graphics-pipeline color-attachment-output
// write state -- deliberately distinct from undefinedToColorAttachmentWrite()
// above (Spec 0006's transfer-dst-based clearColor() state).
[[nodiscard]] ImageBarrierPlan undefinedToColorAttachmentOutput() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
      .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .srcAccessMask = 0,
      .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .srcStage = kAcquireWaitStage,
      .dstStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan colorAttachmentOutputToPresentSource() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
      .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = 0,
      .srcStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
      .dstStage = VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
  };
}

// Spec 0010/ADR-0040: the one and only new table entry this spec's design
// adds -- direct structural sibling of colorAttachmentOutputToPresentSource()
// above (same source layout/access/stage), destined for
// vkCmdCopyImageToBuffer() instead of vkQueuePresentKHR.
[[nodiscard]] ImageBarrierPlan colorAttachmentOutputToTransferSource() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
      .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
      .srcStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
      .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan undefinedToDepthAttachmentReadWrite() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
      // VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL (depth-only) requires
      // Vulkan 1.2 core or VK_KHR_separate_depth_stencil_layouts, neither
      // of which this Plan's instance/device creation raises/enables
      // (Section 8: apiVersion stays VK_API_VERSION_1_0). The combined
      // depth/stencil layout below has been valid, unconditionally, since
      // Vulkan 1.0 core and is correct here even though this round's one
      // DepthFormat (D32Sfloat) carries no stencil aspect.
      .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
      .srcAccessMask = 0,
      .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
      .srcStage = VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
      .dstStage = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
  };
}

// Spec 0016/D5: SampledTexture's own upload-destination state. Same
// concrete layout/access/stage values as undefinedToColorAttachmentWrite()
// above (both are "first write, from nothing, via a transfer-style copy"),
// kept as a separate named function since the two states
// (ColorAttachmentWrite vs. TransferDestination) mean different things and
// are never interchangeable in the table dispatch below.
[[nodiscard]] ImageBarrierPlan undefinedToTransferDestination() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
      .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
      .srcAccessMask = 0,
      .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
      .srcStage = VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
      .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
  };
}

// Spec 0016/D5: the buffer-to-image copy destination becoming available for
// fragment-shader sampling. Destination stage is fragment-shader-only --
// this Spec's fixed, single-purpose combined-image-sampler binding is
// VK_SHADER_STAGE_FRAGMENT_BIT only (PipelineCreateParams::
// sampledTextureBindingCount's own descriptor-set-layout range, Spec 0025).
[[nodiscard]] ImageBarrierPlan transferDestinationToShaderRead() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
      .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
      .srcStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
      .dstStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
  };
}

// Plan 0024 Milestone 2 (ADR-0068 D-3): the output-transform pass's own
// read of the HDR intermediate the geometry pass just wrote --
// discovered missing from this table during real-GPU testing
// (Milestone 7), even though execution.cpp's own dispatch and this
// exact transition were already specified in Milestone 2's own text.
// Source layout/access/stage mirror colorAttachmentOutputToTransferSource()
// above (same "just-written color attachment" starting point);
// destination layout/access/stage mirror transferDestinationToShaderRead()
// above (same "about to be sampled in the fragment shader" ending
// point) -- never a new combination invented for this entry.
[[nodiscard]] ImageBarrierPlan colorAttachmentOutputToShaderRead() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
      .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
      .srcStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
      .dstStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
  };
}

// Plan 0027 Milestone 2 (ADR-0072 D-4): the main draw pass's own read of
// the ShadowMap the shadow-casting pass just wrote -- discovered during
// Implementation (not explicitly listed by the Plan's own text), the
// same "found missing from this table during real work" pattern
// colorAttachmentOutputToShaderRead() above already discloses. Source
// layout/access mirror undefinedToDepthAttachmentReadWrite()'s own
// destination exactly (the same depth/stencil-attachment-optimal layout,
// both fragment-test stages, since either could be the last to write);
// destination layout/access/stage mirror colorAttachmentOutputToShaderRead()'s
// own destination exactly (the same "about to be sampled in the
// fragment shader" ending point).
// Plan 0056 M6: a sampled image read back after its last sampling -- the
// Viewport target's test-only readback (tests/runtime/runtime_smoke_gpu_tests.cpp).
[[nodiscard]] ImageBarrierPlan shaderReadToTransferSource() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
      .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
      .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
      .srcStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
      .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan depthAttachmentReadWriteToShaderRead() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
      .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
      .srcStage = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
      .dstStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
  };
}

// Plan 0066 P3 (ADR-0133 D2): the two same-state entries. Neither changes a
// layout; each makes an earlier scope's attachment writes available to a
// scope that loads the attachment (the load reads, the draws write again).
[[nodiscard]] ImageBarrierPlan colorAttachmentOutputToColorAttachmentOutput() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
      .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
      .srcStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
      .dstStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
  };
}

[[nodiscard]] ImageBarrierPlan depthAttachmentReadWriteToDepthAttachmentReadWrite() {
  return ImageBarrierPlan{
      .oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
      .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
      .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
      .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
      .srcStage = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
      .dstStage = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
  };
}

}  // namespace

ImageBarrierPlan planTransition(ResourceState before, ResourceState after) {
  // Plan 0066 P3 (ADR-0133 D2): before == after only for the two same-state
  // entries, which execute() records before a pass on a loaded attachment.
  if (before == ResourceState::ColorAttachmentOutput && after == ResourceState::ColorAttachmentOutput) {
    return colorAttachmentOutputToColorAttachmentOutput();
  }
  if (before == ResourceState::DepthAttachmentReadWrite && after == ResourceState::DepthAttachmentReadWrite) {
    return depthAttachmentReadWriteToDepthAttachmentReadWrite();
  }
  constexpr auto depthStages = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
  if (before == ResourceState::ShaderRead && after == ResourceState::DepthAttachmentReadOnly) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | depthStages, .dstStage = depthStages};
  }
  if ((before == ResourceState::DepthAttachmentReadOnly || before == ResourceState::ShaderRead) &&
      after == ResourceState::DepthAttachmentReadWrite) {
    return {.oldLayout = before == ResourceState::ShaderRead ? VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
                                                            : VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
            .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            .srcStage = depthStages | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, .dstStage = depthStages};
  }
  if (before == ResourceState::ShaderRead && after == ResourceState::ColorAttachmentOutput) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
            .srcStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, .dstStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT};
  }
  ATLANTIS_CHECK_MSG(before != after,
                     "planTransition() called with before == after outside the two same-state entries (ADR-0133)");

  if (before == ResourceState::Undefined && after == ResourceState::ColorAttachmentWrite) {
    return undefinedToColorAttachmentWrite();
  }
  if (before == ResourceState::ColorAttachmentWrite && after == ResourceState::PresentSource) {
    return colorAttachmentWriteToPresentSource();
  }
  if (before == ResourceState::Undefined && after == ResourceState::PresentSource) {
    return undefinedToPresentSource();
  }
  if (before == ResourceState::Undefined && after == ResourceState::ColorAttachmentOutput) {
    return undefinedToColorAttachmentOutput();
  }
  if (before == ResourceState::ColorAttachmentOutput && after == ResourceState::PresentSource) {
    return colorAttachmentOutputToPresentSource();
  }
  if (before == ResourceState::ColorAttachmentOutput && after == ResourceState::TransferSource) {
    return colorAttachmentOutputToTransferSource();
  }
  if (before == ResourceState::Undefined && after == ResourceState::DepthAttachmentReadWrite) {
    return undefinedToDepthAttachmentReadWrite();
  }
  if (before == ResourceState::Undefined && after == ResourceState::TransferDestination) {
    return undefinedToTransferDestination();
  }
  if (before == ResourceState::TransferDestination && after == ResourceState::ShaderRead) {
    return transferDestinationToShaderRead();
  }
  if (before == ResourceState::ColorAttachmentOutput && after == ResourceState::ShaderRead) {
    return colorAttachmentOutputToShaderRead();
  }
  if (before == ResourceState::DepthAttachmentReadWrite && after == ResourceState::ShaderRead) {
    return depthAttachmentReadWriteToShaderRead();
  }
  if (before == ResourceState::DepthAttachmentReadWrite && after == ResourceState::DepthAttachmentReadOnly) {
    return {.oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT,
            .srcStage = depthStages,
            .dstStage = depthStages};
  }
  if (before == ResourceState::DepthAttachmentReadOnly && after == ResourceState::ShaderRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = depthStages,
            .dstStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT};
  }
  if (before == ResourceState::ShaderRead && after == ResourceState::TransferSource) {
    return shaderReadToTransferSource();
  }
  // Spec 0256 / ADR 0294: compute sampled-image transitions (VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL).
  if (before == ResourceState::ColorAttachmentOutput && after == ResourceState::ComputeShaderSampledRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
            .dstStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT};
  }
  if (before == ResourceState::DepthAttachmentReadWrite && after == ResourceState::ComputeShaderSampledRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = depthStages,
            .dstStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT};
  }
  if (before == ResourceState::DepthAttachmentReadOnly && after == ResourceState::ComputeShaderSampledRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = depthStages,
            .dstStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT};
  }
  if (before == ResourceState::TransferDestination && after == ResourceState::ComputeShaderSampledRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_TRANSFER_BIT,
            .dstStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::ShaderRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT};
  }
  if (before == ResourceState::ShaderRead && after == ResourceState::ComputeShaderSampledRead) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
            .dstStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::ColorAttachmentOutput) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::DepthAttachmentReadWrite) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = depthStages};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::DepthAttachmentReadOnly) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = depthStages};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::TransferSource) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT};
  }
  if (before == ResourceState::ComputeShaderSampledRead && after == ResourceState::TransferDestination) {
    return {.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
            .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            .srcStage = VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            .dstStage = VK_PIPELINE_STAGE_TRANSFER_BIT};
  }

  ATLANTIS_CHECK_MSG(false, "planTransition() called with a (before, after) pair this round does not define");
  return undefinedToColorAttachmentWrite();
}

BufferBarrierPlan planBufferTransition(ResourceState before, ResourceState after) {
  auto stageAndAccess = [](ResourceState state, bool isSrc) -> std::pair<VkPipelineStageFlags, VkAccessFlags> {
    switch (state) {
      case ResourceState::Undefined:
        return {VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0};
      case ResourceState::TransferDestination:
        return {VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT};
      case ResourceState::TransferSource:
        return {VK_PIPELINE_STAGE_TRANSFER_BIT,
                isSrc ? VkAccessFlags{0} : static_cast<VkAccessFlags>(VK_ACCESS_TRANSFER_READ_BIT)};
      case ResourceState::ComputeShaderRead:
        return {VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                isSrc ? VkAccessFlags{0} : static_cast<VkAccessFlags>(VK_ACCESS_SHADER_READ_BIT)};
      case ResourceState::ComputeShaderWrite:
        return {VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                isSrc ? static_cast<VkAccessFlags>(VK_ACCESS_SHADER_WRITE_BIT)
                      : static_cast<VkAccessFlags>(VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT)};
      case ResourceState::FragmentStorageRead:
        return {VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                isSrc ? VkAccessFlags{0} : static_cast<VkAccessFlags>(VK_ACCESS_SHADER_READ_BIT)};
      case ResourceState::VertexStorageRead:
        return {VK_PIPELINE_STAGE_VERTEX_SHADER_BIT,
                isSrc ? VkAccessFlags{0} : static_cast<VkAccessFlags>(VK_ACCESS_SHADER_READ_BIT)};
      case ResourceState::IndirectArgumentRead:
        return {VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT,
                isSrc ? VkAccessFlags{0} : static_cast<VkAccessFlags>(VK_ACCESS_INDIRECT_COMMAND_READ_BIT)};
      default:
        return {0, 0};
    }
  };

  const auto [srcStage, srcAccess] = stageAndAccess(before, true);
  const auto [dstStage, dstAccess] = stageAndAccess(after, false);
  const bool valid = srcStage != 0 && dstStage != 0 && after != ResourceState::Undefined &&
                     !(before == ResourceState::Undefined && after == ResourceState::TransferSource);
  ATLANTIS_CHECK_MSG(valid, "planBufferTransition() called with an unsupported buffer state transition");
  if (!valid) {
    return {.srcAccessMask = 0,
            .dstAccessMask = 0,
            .srcStage = VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
            .dstStage = VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT};
  }
  return {.srcAccessMask = srcAccess, .dstAccessMask = dstAccess, .srcStage = srcStage, .dstStage = dstStage};
}

}  // namespace atlantis::vulkan_backend::detail
