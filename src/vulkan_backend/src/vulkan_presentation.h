#pragma once

#include <optional>
#include <span>
#include <variant>
#include <vector>

#include <vulkan/vulkan_core.h>

#include <atlantis/result.h>
#include <atlantis/rhi/presentation.h>
#include <atlantis/rhi/types.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include "vulkan_device.h"

namespace atlantis::vulkan_backend::detail {

enum class RecreateAction { Skip, NoOp, Recreate };

// Structural dispatch for Presentation::recreateIfNeeded() (ADR-0016): a
// {0, 0} tracked extent always yields Skip, regardless of
// recreationNeeded -- the Vulkan-calling branch is unreachable from Skip
// by construction, not by caller discipline.
[[nodiscard]] inline RecreateAction decideRecreateAction(atlantis::rhi::Extent2D trackedExtent,
                                                          bool recreationNeeded) {
  if (trackedExtent.isZero()) return RecreateAction::Skip;
  if (!recreationNeeded) return RecreateAction::NoOp;
  return RecreateAction::Recreate;
}

enum class AcquireAction {
  Proceed,                 // VK_SUCCESS -- use the acquired image, no recreation flag change
  SkipAndAwaitNextCall,    // VK_ERROR_OUT_OF_DATE_KHR -- Ok(nullptr) this call, recreation marked needed
  ProceedButMarkRecreate,  // VK_SUBOPTIMAL_KHR -- use the acquired image, recreation marked needed for next call
  Fail,                    // any other non-VK_SUCCESS result -- Err(toAcquireFailureError(result))
};

// Structural dispatch for Presentation::acquireNextTarget()'s handling of
// vkAcquireNextImageKHR's own result (ADR-0019, Plan 0006 Section 10):
// never retries acquisition within the same call. result must be the
// direct return of vkAcquireNextImageKHR. Pure classification -- takes
// only an already-obtained VkResult, calls no Vulkan function, testable
// with literal VkResult enumerators and no device (same reasoning as
// decideRecreateAction() above).
[[nodiscard]] inline AcquireAction decideAcquireAction(VkResult result) {
  if (result == VK_SUCCESS) return AcquireAction::Proceed;
  if (result == VK_ERROR_OUT_OF_DATE_KHR) return AcquireAction::SkipAndAwaitNextCall;
  if (result == VK_SUBOPTIMAL_KHR) return AcquireAction::ProceedButMarkRecreate;
  return AcquireAction::Fail;
}

struct PresentDisposition {
  std::optional<atlantis::rhi::PresentOutcome> outcome;
  bool requestRecreation;
};

[[nodiscard]] constexpr PresentDisposition classifyPresent(VkResult result) noexcept {
  using atlantis::rhi::PresentOutcome;
  switch (result) {
    case VK_SUCCESS: return {PresentOutcome::Accepted, false};
    case VK_SUBOPTIMAL_KHR: return {PresentOutcome::Accepted, true};
    case VK_ERROR_OUT_OF_DATE_KHR: return {PresentOutcome::OutOfDate, true};
    default: return {std::nullopt, false};
  }
}

// The concrete-surface presentation-support check: supported is
// vkGetPhysicalDeviceSurfaceSupportKHR's own output parameter, examined
// here only after that call's own VkResult has already been checked by
// the caller.
[[nodiscard]] inline std::optional<PresentationCreateError> checkSurfaceSupported(bool supported) {
  if (!supported) return PresentationCreateError::UnsupportedDevice;
  return std::nullopt;
}

struct FormatSelection {
  VkFormat vkFormat;
  VkColorSpaceKHR colorSpace;
  atlantis::rhi::Format approvedFormat;
};

// Selects one of Atlantis's four RHI-approved (format, color space) pairs
// from the surface's own reported list -- see vulkan_presentation.cpp for
// the fixed backend-private preference order and the VK_FORMAT_UNDEFINED
// special case, which examines the surface's reported color space rather
// than assuming VK_COLOR_SPACE_SRGB_NONLINEAR_KHR unconditionally. GPU-
// independent and pure: takes only already-obtained data, calls no
// Vulkan function. Declared here (rather than kept file-local) so
// GPU-independent unit tests can exercise it directly.
[[nodiscard]] std::optional<FormatSelection> selectSurfaceFormat(const std::vector<VkSurfaceFormatKHR>& formats);

// True when capabilities reports support for the one swapchain image
// usage this module requires (VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) --
// Spec 0003's non-frame lifecycle needs nothing else (no transfer,
// storage, or sampled usage). GPU-independent and pure. Declared here for
// the same testability reason as selectSurfaceFormat() above. Unchanged
// by Plan 0006 -- see supportsClearColorImageUsage() below for the
// additional check Plan 0006's own clearColor() needs.
[[nodiscard]] bool supportsRequiredSwapchainUsage(const VkSurfaceCapabilitiesKHR& capabilities);

// True when capabilities also reports support for
// VK_IMAGE_USAGE_TRANSFER_DST_BIT -- required by vkCmdClearColorImage
// itself (VUID-vkCmdClearColorImage-image-00002), independent of any
// barrier layout choice; found via GPU testing that
// VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT alone (Spec 0003's own swapchain
// creation contract, unchanged by supportsRequiredSwapchainUsage() above)
// does not satisfy it. Checked, not assumed, before the swapchain is
// created with this additional usage bit requested -- COLOR_ATTACHMENT_BIT
// support is guaranteed for every WSI-compliant swapchain by the Vulkan
// spec, but TRANSFER_DST_BIT support is not. GPU-independent and pure.
[[nodiscard]] bool supportsClearColorImageUsage(const VkSurfaceCapabilitiesKHR& capabilities);

struct PresentModeSelection {
  VkPresentModeKHR vkMode = VK_PRESENT_MODE_FIFO_KHR;
  atlantis::rhi::PresentMode rhiMode = atlantis::rhi::PresentMode::Fifo;
};

// Pure-CPU swapchain present-mode fallback selector (Spec 0241 R1 / ADR 0282):
// Fifo -> FIFO unconditionally; Mailbox -> MAILBOX else FIFO;
// Immediate -> IMMEDIATE else MAILBOX else FIFO.
[[nodiscard]] PresentModeSelection selectPresentMode(atlantis::rhi::PresentMode requested,
                                                     std::span<const VkPresentModeKHR> available) noexcept;

[[nodiscard]] const char* presentModeLabel(atlantis::rhi::PresentMode mode) noexcept;

// Concrete Vulkan implementation of atlantis::rhi::Presentation
// (ADR-0014). Non-frame lifecycle per ADR-0016; frame lifecycle
// (acquireNextTarget()/present()) added by Plan 0006 per ADR-0019. See
// vulkan_presentation.cpp for the full recreateIfNeeded()/
// acquireNextTarget()/present() implementations.
//
// Exclusively owns its VkSurfaceKHR, (once one exists) its
// VkSwapchainKHR, and -- new in Plan 0006 -- a persistent acquire-
// complete VkSemaphore (created once at construction, reused every
// frame under the single-frame-in-flight discipline -- safe because
// Device::waitIdle()/submit()'s own retained-submission state machine
// guarantees no second acquire is ever in flight when this semaphore is
// reused; see vulkan_device.h). Holds a borrowed, non-owning reference to
// the VulkanDevice it was constructed from -- that device must outlive
// this object (caller-enforced; ADR-0003's explicit-ownership model,
// matching rhi::Presentation's own documented contract). Not copyable,
// not movable -- held exclusively behind
// std::unique_ptr<atlantis::rhi::Presentation>. Not internally
// thread-safe; every method here is caller-thread-only, the single
// Phase 1 logical frame thread (ADR-0004). No global mutable state.
class VulkanPresentation final : public atlantis::rhi::Presentation {
 public:
  // Takes ownership of an already-created surface; constructs in a
  // "recreation needed" state with no swapchain (Section 5's construction
  // sequence), and creates the persistent acquire-complete semaphore.
  // Otherwise makes no Vulkan call itself -- surface must already be a
  // valid VkSurfaceKHR the caller created and is transferring ownership
  // of.
  VulkanPresentation(VulkanDevice& device, VkSurfaceKHR surface,
                     atlantis::rhi::PresentMode preferredPresentMode = atlantis::rhi::PresentMode::Fifo);
  ~VulkanPresentation() override;

  VulkanPresentation(const VulkanPresentation&) = delete;
  VulkanPresentation& operator=(const VulkanPresentation&) = delete;
  VulkanPresentation(VulkanPresentation&&) = delete;
  VulkanPresentation& operator=(VulkanPresentation&&) = delete;

  void notifyResized(atlantis::rhi::Extent2D extent) override;
  void setPreferredPresentMode(atlantis::rhi::PresentMode mode) override;
  [[nodiscard]] atlantis::Result<std::monostate, atlantis::rhi::PresentationError> recreateIfNeeded() override;
  [[nodiscard]] atlantis::rhi::SwapchainMetadata metadata() const override;

  [[nodiscard]] atlantis::Result<std::unique_ptr<atlantis::rhi::RenderTarget>, atlantis::rhi::PresentationError>
  acquireNextTarget() override;
  [[nodiscard]] atlantis::Result<atlantis::rhi::PresentOutcome, atlantis::rhi::PresentationError> present(
      std::unique_ptr<atlantis::rhi::RenderTarget> target,
      std::unique_ptr<atlantis::rhi::SubmissionSignal> renderFinished) override;

 private:
  VulkanDevice& device_;
  VkSurfaceKHR surface_;
  VkSwapchainKHR swapchain_ = VK_NULL_HANDLE;
  atlantis::rhi::Extent2D trackedExtent_;
  atlantis::rhi::PresentMode preferredPresentMode_ = atlantis::rhi::PresentMode::Fifo;
  bool recreationNeeded_ = true;
  atlantis::rhi::SwapchainMetadata metadata_;
  std::vector<VkImage> images_;  // populated by recreateIfNeeded()'s Recreate branch; non-owning (swapchain owns them)
  // Spec 0007: one VK_IMAGE_VIEW_TYPE_2D color view per swapchain image,
  // owned by this class (unlike images_) -- Vulkan dynamic rendering's
  // VkRenderingAttachmentInfo requires a VkImageView, not a VkImage.
  // (Re)created alongside images_ in recreateIfNeeded()'s Recreate branch,
  // destroyed there (before recreating) and in this class's own
  // destructor -- same lifecycle as renderFinishedSemaphores_ below.
  std::vector<VkImageView> imageViews_;
  VkSemaphore acquireCompleteSemaphore_ = VK_NULL_HANDLE;
  // One owned semaphore per swapchain image, indexed by image index --
  // not a single shared semaphore (found via GPU testing; see
  // recreateIfNeeded()'s own comment on why). (Re)created alongside
  // images_ in recreateIfNeeded()'s Recreate branch; destroyed there
  // (before recreating) and in this class's own destructor.
  std::vector<VkSemaphore> renderFinishedSemaphores_;
};

}  // namespace atlantis::vulkan_backend::detail
