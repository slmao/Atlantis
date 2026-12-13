#include "renderdoc_capture.h"

#include <atlantis/log.h>

#include <chrono>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <string>
#include <string_view>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace atlantis::runtime {

namespace {

#if defined(_WIN32)
// Minimal ABI-exact C function-pointer table matching RenderDoc's public
// MIT-licensed renderdoc_app.h (RENDERDOC_API_1_1_2 .. 1_6_0). No build-time
// RenderDoc SDK header or link dependency is required (ADR-0233 D2).
constexpr int kRenderDocVersion112 = 10102;
constexpr int kRenderDocVersion140 = 10400;
constexpr int kRenderDocVersion160 = 10600;
constexpr std::uint32_t kRenderDocOverlayNone = 0u;

using RenderDocGetApiVersionFn = void (*)(int*, int*, int*);
using RenderDocMaskOverlayBitsFn = void (*)(std::uint32_t, std::uint32_t);
using RenderDocSetCaptureFilePathTemplateFn = void (*)(const char*);
using RenderDocGetNumCapturesFn = std::uint32_t (*)();
using RenderDocGetCaptureFn = std::uint32_t (*)(std::uint32_t, char*, std::uint32_t*, std::uint64_t*);
using RenderDocStartFrameCaptureFn = void (*)(void*, void*);
using RenderDocIsFrameCapturingFn = std::uint32_t (*)();
using RenderDocEndFrameCaptureFn = std::uint32_t (*)(void*, void*);
using RenderDocDiscardFrameCaptureFn = std::uint32_t (*)(void*, void*);
using RenderDocSetCaptureTitleFn = void (*)(const char*);
using RenderDocGetApiFn = int (*)(int, void**);

struct RenderDocApiTable {
  RenderDocGetApiVersionFn getApiVersion;
  void* setCaptureOptionU32;
  void* setCaptureOptionF32;
  void* getCaptureOptionU32;
  void* getCaptureOptionF32;
  void* setFocusToggleKeys;
  void* setCaptureKeys;
  void* getOverlayBits;
  RenderDocMaskOverlayBitsFn maskOverlayBits;
  void* removeHooks;
  void* unloadCrashHandler;
  RenderDocSetCaptureFilePathTemplateFn setCaptureFilePathTemplate;
  void* getCaptureFilePathTemplate;
  RenderDocGetNumCapturesFn getNumCaptures;
  RenderDocGetCaptureFn getCapture;
  void* triggerCapture;
  void* isTargetControlConnected;
  void* launchReplayUi;
  void* setActiveWindow;
  RenderDocStartFrameCaptureFn startFrameCapture;
  RenderDocIsFrameCapturingFn isFrameCapturing;
  RenderDocEndFrameCaptureFn endFrameCapture;
  void* triggerMultiFrameCapture;       // 1.1.0
  void* setCaptureFileComments;         // 1.2.0
  RenderDocDiscardFrameCaptureFn discardFrameCapture;  // 1.4.0
  void* showReplayUi;                   // 1.5.0
  RenderDocSetCaptureTitleFn setCaptureTitle;          // 1.6.0
};

static_assert(offsetof(RenderDocApiTable, maskOverlayBits) == 8 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, setCaptureFilePathTemplate) == 11 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, getNumCaptures) == 13 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, getCapture) == 14 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, startFrameCapture) == 19 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, isFrameCapturing) == 20 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, endFrameCapture) == 21 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, discardFrameCapture) == 24 * sizeof(void*));
static_assert(offsetof(RenderDocApiTable, setCaptureTitle) == 26 * sizeof(void*));

[[nodiscard]] bool validOptionalText(const std::optional<std::string>& text, bool allowEmpty) {
  if (!text.has_value()) return true;
  if (!allowEmpty && text->empty()) return false;
  if (text->size() > 2048) return false;
  for (const unsigned char ch : *text) {
    if (ch < 0x20u || ch == 0x7Fu) return false;
  }
  return true;
}

[[nodiscard]] std::string defaultCapturePrefix() {
  std::error_code ec;
  std::filesystem::path base = std::filesystem::temp_directory_path(ec);
  if (ec || base.empty()) base = std::filesystem::current_path(ec);
  const std::filesystem::path dir = base / "atlantis_editor" / "renderdoc";
  std::filesystem::create_directories(dir, ec);
  const auto epochSeconds = std::chrono::duration_cast<std::chrono::seconds>(
      std::chrono::system_clock::now().time_since_epoch()).count();
  return (dir / ("atlantis_" + std::to_string(epochSeconds))).string();
}

[[nodiscard]] bool ensureParentDirectory(const std::string& prefix) {
  std::error_code ec;
  const std::filesystem::path path(prefix);
  const std::filesystem::path parent = path.parent_path();
  if (parent.empty()) return true;
  std::filesystem::create_directories(parent, ec);
  return !ec;
}
#endif

}  // namespace

RenderDocBridge::RenderDocBridge() = default;

void RenderDocBridge::initializeAfterVulkanInit() {
#if defined(_WIN32)
  if (api_ != nullptr) return;
  HMODULE module = ::GetModuleHandleW(L"renderdoc.dll");
  if (module == nullptr) return;
  auto getApi = reinterpret_cast<RenderDocGetApiFn>(::GetProcAddress(module, "RENDERDOC_GetAPI"));
  if (getApi == nullptr) return;

  void* table = nullptr;
  int resolved = 0;
  if (getApi(kRenderDocVersion160, &table) == 1 && table != nullptr) {
    resolved = kRenderDocVersion160;
  } else if (getApi(kRenderDocVersion140, &table) == 1 && table != nullptr) {
    resolved = kRenderDocVersion140;
  } else if (getApi(kRenderDocVersion112, &table) == 1 && table != nullptr) {
    resolved = kRenderDocVersion112;
  }
  if (resolved == 0 || table == nullptr) return;

  const auto* api = static_cast<const RenderDocApiTable*>(table);
  if (api->startFrameCapture == nullptr || api->endFrameCapture == nullptr ||
      api->getNumCaptures == nullptr || api->getCapture == nullptr) {
    return;
  }

  int major = resolved / 10000;
  int minor = (resolved / 100) % 100;
  int patch = resolved % 100;
  if (api->getApiVersion != nullptr) {
    api->getApiVersion(&major, &minor, &patch);
  }
  api_ = table;
  apiMajor_ = major;
  apiMinor_ = minor;

  // Spec 0192 R1.2 / ADR-0233 D2: keep the embedded Editor viewport clean by
  // hiding RenderDoc's green FPS/capture HUD overlay when attached.
  if (api->maskOverlayBits != nullptr) {
    api->maskOverlayBits(kRenderDocOverlayNone, kRenderDocOverlayNone);
  }
  ATLANTIS_LOG_INFO("RenderDoc In-Application API {}.{}.{} attached", major, minor, patch);
#endif
}

bool RenderDocBridge::available() const noexcept { return api_ != nullptr; }

bool RenderDocBridge::isCapturing() const noexcept {
#if defined(_WIN32)
  if (api_ == nullptr) return false;
  const auto* api = static_cast<const RenderDocApiTable*>(api_);
  return active_ || (api->isFrameCapturing != nullptr && api->isFrameCapturing() != 0u);
#else
  return false;
#endif
}

atlantis::Result<std::monostate, atlantis::connection::RenderDocCaptureError> RenderDocBridge::beginFrameCapture(
    const atlantis::connection::RenderDocCaptureRequest& request) {
  using E = atlantis::connection::RenderDocCaptureError;
  using R = atlantis::Result<std::monostate, E>;
#if defined(_WIN32)
  if (api_ == nullptr) return R::Err(E::NotAttached);
  if (!validOptionalText(request.outputPathPrefix, false) || !validOptionalText(request.title, true)) {
    return R::Err(E::InvalidRequest);
  }
  if (isCapturing()) return R::Err(E::Busy);

  const auto* api = static_cast<const RenderDocApiTable*>(api_);
  const std::string prefix = request.outputPathPrefix.has_value() ? *request.outputPathPrefix : defaultCapturePrefix();
  if (!ensureParentDirectory(prefix)) return R::Err(E::CaptureFailed);
  if (api->setCaptureFilePathTemplate != nullptr) {
    api->setCaptureFilePathTemplate(prefix.c_str());
  }
  capturesBefore_ = api->getNumCaptures();
  api->startFrameCapture(nullptr, nullptr);
  active_ = true;
  if (request.title.has_value() && !request.title->empty() &&
      (apiMajor_ > 1 || (apiMajor_ == 1 && apiMinor_ >= 6)) && api->setCaptureTitle != nullptr) {
    api->setCaptureTitle(request.title->c_str());
  }
  return R::Ok(std::monostate{});
#else
  (void)request;
  return R::Err(E::Unsupported);
#endif
}

atlantis::Result<std::string, atlantis::connection::RenderDocCaptureError> RenderDocBridge::endFrameCapture() {
  using E = atlantis::connection::RenderDocCaptureError;
  using R = atlantis::Result<std::string, E>;
#if defined(_WIN32)
  if (api_ == nullptr || !active_) return R::Err(E::CaptureFailed);
  const auto* api = static_cast<const RenderDocApiTable*>(api_);
  active_ = false;
  const std::uint32_t ok = api->endFrameCapture(nullptr, nullptr);
  const std::uint32_t capturesAfter = api->getNumCaptures();
  if (ok == 0u || capturesAfter <= capturesBefore_) {
    return R::Err(E::CaptureFailed);
  }
  const std::uint32_t index = capturesAfter - 1u;
  std::uint32_t length = 0;
  if (api->getCapture(index, nullptr, &length, nullptr) == 0u || length == 0u) {
    return R::Err(E::CaptureFailed);
  }
  std::string path(length, '\0');
  if (api->getCapture(index, path.data(), &length, nullptr) == 0u) {
    return R::Err(E::CaptureFailed);
  }
  while (!path.empty() && path.back() == '\0') path.pop_back();
  std::error_code ec;
  const std::filesystem::path fsPath(
      std::u8string_view(reinterpret_cast<const char8_t*>(path.data()), path.size()));
  if (path.empty() || !std::filesystem::is_regular_file(fsPath, ec)) {
    return R::Err(E::CaptureFailed);
  }
  return R::Ok(std::move(path));
#else
  return R::Err(E::Unsupported);
#endif
}

void RenderDocBridge::discardFrameCapture() {
#if defined(_WIN32)
  if (api_ == nullptr || !active_) return;
  const auto* api = static_cast<const RenderDocApiTable*>(api_);
  active_ = false;
  if ((apiMajor_ > 1 || (apiMajor_ == 1 && apiMinor_ >= 4)) && api->discardFrameCapture != nullptr) {
    (void)api->discardFrameCapture(nullptr, nullptr);
  } else {
    (void)api->endFrameCapture(nullptr, nullptr);
  }
#endif
}

}  // namespace atlantis::runtime
