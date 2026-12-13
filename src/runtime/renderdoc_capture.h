#pragma once

#include <atlantis/connection/runtime_control.h>
#include <atlantis/result.h>

#include <cstdint>
#include <optional>
#include <string>

// Spec 0192 / ADR-0233 D2: executable-private Windows RenderDoc In-Application
// API bridge for atlantis_runtime. Resolves an already-loaded renderdoc.dll via
// GetModuleHandleW + RENDERDOC_GetAPI with zero compile-time or link-time
// RenderDoc dependency and zero RHI/VulkanBackend exposure.
namespace atlantis::runtime {

class RenderDocBridge {
 public:
  RenderDocBridge();
  ~RenderDocBridge() = default;
  RenderDocBridge(const RenderDocBridge&) = delete;
  RenderDocBridge& operator=(const RenderDocBridge&) = delete;

  // Must be called after Vulkan instance initialization so the Vulkan loader
  // has loaded VK_LAYER_RENDERDOC_Capture when ENABLE_VULKAN_RENDERDOC_CAPTURE=1.
  void initializeAfterVulkanInit();

  [[nodiscard]] bool available() const noexcept;
  [[nodiscard]] bool isCapturing() const noexcept;

  [[nodiscard]] atlantis::Result<std::monostate, atlantis::connection::RenderDocCaptureError> beginFrameCapture(
      const atlantis::connection::RenderDocCaptureRequest& request);

  [[nodiscard]] atlantis::Result<std::string, atlantis::connection::RenderDocCaptureError> endFrameCapture();

  void discardFrameCapture();

 private:
  void* api_ = nullptr;
  int apiMajor_ = 0;
  int apiMinor_ = 0;
  std::uint32_t capturesBefore_ = 0;
  bool active_ = false;
};

}  // namespace atlantis::runtime
