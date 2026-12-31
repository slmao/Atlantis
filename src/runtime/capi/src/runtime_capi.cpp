#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include "capi_error_internal.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/connection/runtime_connection.h>
#include <atlantis/connection/viewport_overlay.h>
#include <atlantis/log.h>
#include <atlantis/platform/platform_event.h>
#include <atlantis/remote/remote_server.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/runtime_control_host.h>
#include <atlantis/schema.h>
#include <atlantis/shader_system/shader_manifest.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <exception>
#include <filesystem>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <variant>
#include <vector>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#elif defined(__ANDROID__)
#include <android/native_window.h>
#include <android/native_window_jni.h>
#include <android_external_host.h>
#include "android_log_sink.h"
#elif defined(__linux__) && !defined(__ANDROID__)
#include <dlfcn.h>
#endif

namespace {

thread_local std::string g_lastError;

void clearLastError() { atlantis::capi::detail::clearLastError(); }

int32_t failWith(AtlantisResult code, std::string message) {
  return atlantis::capi::detail::failWith(code, std::move(message));
}

[[nodiscard]] bool isNonEmpty(const char* text) noexcept { return text != nullptr && text[0] != '\0'; }

[[nodiscard]] std::filesystem::path utf8Path(std::string_view text) {
  return std::filesystem::path(std::u8string(text.begin(), text.end()));
}

[[nodiscard]] atlantis::asset_system::GuidBytes toGuidBytes(const AtlantisGuid& guid) noexcept {
  atlantis::asset_system::GuidBytes out{};
  for (std::size_t i = 0; i < 16; ++i) out[i] = static_cast<std::byte>(guid.bytes[i]);
  return out;
}

// Resolves this DLL's own directory so sibling SDK lookup works even when hosted by dotnet.exe.
[[nodiscard]] std::optional<std::filesystem::path> detectDllDirectory() {
#ifdef _WIN32
  HMODULE module = nullptr;
  if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                          reinterpret_cast<LPCWSTR>(&detectDllDirectory), &module)) {
    return std::nullopt;
  }
  std::wstring buf(MAX_PATH, L'\0');
  for (;;) {
    const DWORD len = GetModuleFileNameW(module, buf.data(), static_cast<DWORD>(buf.size()));
    if (len == 0) return std::nullopt;
    if (len < buf.size() - 1) {
      buf.resize(len);
      break;
    }
    buf.resize(buf.size() * 2);
  }
  return std::filesystem::path(buf).parent_path();
#elif defined(__linux__) && !defined(__ANDROID__)
  Dl_info info{};
  if (dladdr(reinterpret_cast<const void*>(&detectDllDirectory), &info) == 0 || info.dli_fname == nullptr ||
      info.dli_fname[0] == '\0') {
    return std::nullopt;
  }
  std::error_code ec;
  const std::filesystem::path soPath = std::filesystem::weakly_canonical(std::filesystem::path(info.dli_fname), ec);
  return ec ? std::filesystem::path(info.dli_fname).parent_path() : soPath.parent_path();
#else
  return std::nullopt;
#endif
}

[[nodiscard]] std::optional<std::filesystem::path> detectSdkRoot(const char* explicitSdkRoot) {
  std::error_code ec;
  if (isNonEmpty(explicitSdkRoot)) {
    const std::filesystem::path root = utf8Path(explicitSdkRoot);
    if (std::filesystem::is_directory(root, ec)) return root;
  }
  if (const auto dllDir = detectDllDirectory()) {
    if (std::filesystem::is_regular_file(*dllDir / "shaders" / "shader_manifest.json", ec)) return *dllDir;
    const std::filesystem::path parent = dllDir->parent_path();
    if (std::filesystem::is_regular_file(parent / "sdk_manifest.json", ec) ||
        std::filesystem::is_regular_file(parent / "shaders" / "shader_manifest.json", ec)) {
      return parent;
    }
  }
  return std::nullopt;
}

[[nodiscard]] bool finite3(const float v[3]) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

constexpr uint16_t kMaxKeyBits = 128;

void setBit(uint64_t mask[2], uint16_t key, bool value) noexcept {
  if (key >= kMaxKeyBits) return;
  const std::size_t word = key / 64u;
  const uint64_t bit = uint64_t{1} << (key % 64u);
  if (value) mask[word] |= bit;
  else mask[word] &= ~bit;
}

[[nodiscard]] bool getBit(const uint64_t mask[2], uint16_t key) noexcept {
  if (key >= kMaxKeyBits) return false;
  return (mask[key / 64u] & (uint64_t{1} << (key % 64u))) != 0u;
}

struct InputTracker {
  uint64_t keysDown[2]{0, 0};
  uint64_t keysPressed[2]{0, 0};
  uint64_t keysReleased[2]{0, 0};
  float pointerX = 0.0f;
  float pointerY = 0.0f;
  float pointerDx = 0.0f;
  float pointerDy = 0.0f;
  float wheelDx = 0.0f;
  float wheelDy = 0.0f;
  uint8_t pointerButtons = 0;
  bool hasPointerPosition = false;
  bool windowFocused = true;

  struct TouchSlot {
    bool active = false;
    int32_t touchId = 0;
    uint8_t phase = ATLANTIS_TOUCH_BEGAN;
    float x = 0.0f;
    float y = 0.0f;
    float dx = 0.0f;
    float dy = 0.0f;
    float pressure = 1.0f;
  };
  std::array<TouchSlot, ATLANTIS_MAX_TOUCHES> touches{};

  void recordTouch(int32_t touchId, uint8_t phase, float x, float y, float pressure) noexcept {
    TouchSlot* slot = nullptr;
    for (TouchSlot& s : touches) {
      if (s.active && s.touchId == touchId) {
        slot = &s;
        break;
      }
    }
    if (slot == nullptr) {
      for (TouchSlot& s : touches) {
        if (!s.active) {
          slot = &s;
          break;
        }
      }
      if (slot == nullptr) return;
      slot->active = true;
      slot->touchId = touchId;
      slot->phase = phase;
      slot->x = x;
      slot->y = y;
      slot->dx = 0.0f;
      slot->dy = 0.0f;
      slot->pressure = pressure;
      return;
    }
    slot->dx += x - slot->x;
    slot->dy += y - slot->y;
    slot->x = x;
    slot->y = y;
    slot->pressure = pressure;
    // Preserve Began until consumed so quick Began+Moved within one tick still fires Began edge.
    if (!(slot->phase == ATLANTIS_TOUCH_BEGAN && phase == ATLANTIS_TOUCH_MOVED)) {
      slot->phase = phase;
    }
  }

  void clearTouches() noexcept {
    for (TouchSlot& s : touches) s.active = false;
  }

  void pollTouches(bool consumeEdges, AtlantisTouchSnapshot& out) noexcept {
    out.struct_size = sizeof(AtlantisTouchSnapshot);
    out.count = 0u;
    for (TouchSlot& s : touches) {
      if (!s.active) continue;
      if (out.count < ATLANTIS_MAX_TOUCHES) {
        AtlantisTouchPoint& dst = out.touches[out.count++];
        dst.struct_size = sizeof(AtlantisTouchPoint);
        dst.touch_id = s.touchId;
        dst.phase = s.phase;
        dst.reserved[0] = dst.reserved[1] = dst.reserved[2] = 0u;
        dst.x = s.x;
        dst.y = s.y;
        dst.dx = s.dx;
        dst.dy = s.dy;
        dst.pressure = s.pressure;
      }
      if (consumeEdges) {
        s.dx = 0.0f;
        s.dy = 0.0f;
        if (s.phase == ATLANTIS_TOUCH_ENDED || s.phase == ATLANTIS_TOUCH_CANCELLED) {
          s.active = false;
        } else if (s.phase == ATLANTIS_TOUCH_BEGAN || s.phase == ATLANTIS_TOUCH_MOVED) {
          s.phase = ATLANTIS_TOUCH_STATIONARY;
        }
      }
    }
  }

  void recordKey(uint16_t key, bool down) noexcept {
    if (key >= kMaxKeyBits) return;
    const bool wasDown = getBit(keysDown, key);
    if (down && !wasDown) setBit(keysPressed, key, true);
    if (!down && wasDown) setBit(keysReleased, key, true);
    setBit(keysDown, key, down);
  }

  void onEvent(const atlantis::platform::PlatformEvent& event) noexcept {
    if (const auto* k = std::get_if<atlantis::platform::KeyChanged>(&event)) {
      recordKey(static_cast<uint16_t>(k->key), k->down);
    } else if (const auto* p = std::get_if<atlantis::platform::PointerMoved>(&event)) {
      if (hasPointerPosition) {
        pointerDx += p->x - pointerX;
        pointerDy += p->y - pointerY;
      }
      pointerX = p->x;
      pointerY = p->y;
      hasPointerPosition = true;
    } else if (const auto* b = std::get_if<atlantis::platform::PointerButtonChanged>(&event)) {
      const uint8_t bit = static_cast<uint8_t>(1u << static_cast<unsigned>(b->button));
      if (b->down) pointerButtons = static_cast<uint8_t>(pointerButtons | bit);
      else pointerButtons = static_cast<uint8_t>(pointerButtons & ~bit);
      pointerX = b->x;
      pointerY = b->y;
      hasPointerPosition = true;
    } else if (const auto* w = std::get_if<atlantis::platform::WheelScrolled>(&event)) {
      wheelDx += w->dx;
      wheelDy += w->dy;
    } else if (const auto* tc = std::get_if<atlantis::platform::TouchChanged>(&event)) {
      recordTouch(tc->touchId, static_cast<uint8_t>(tc->phase), tc->x, tc->y, tc->pressure);
    } else if (std::holds_alternative<atlantis::platform::FocusGained>(event)) {
      windowFocused = true;
    } else if (std::holds_alternative<atlantis::platform::FocusLost>(event) ||
               std::holds_alternative<atlantis::platform::ApplicationPause>(event)) {
      windowFocused = false;
      keysReleased[0] |= keysDown[0];
      keysReleased[1] |= keysDown[1];
      keysDown[0] = 0;
      keysDown[1] = 0;
      pointerButtons = 0;
      hasPointerPosition = false;
      clearTouches();
    } else if (std::holds_alternative<atlantis::platform::ApplicationResume>(event)) {
      windowFocused = true;
    }
  }
};

#ifdef __ANDROID__
struct AndroidWindowHolder {
  std::mutex mutex;
  ANativeWindow* window = nullptr;
};

AndroidWindowHolder& androidWindowHolder() {
  static AndroidWindowHolder holder;
  return holder;
}
#endif

}  // namespace

struct AtlantisRuntime {
  std::thread::id ownerThread;
  std::unique_ptr<atlantis::runtime::RuntimeApplication> app;
  std::unique_ptr<atlantis::connection::RuntimeConnection> connection;
  std::unique_ptr<atlantis::runtime::RuntimeControlHost> control;
  std::unique_ptr<atlantis::remote::RemoteServer> server;
  std::filesystem::path sessionPath;
  bool sessionPending = false;
  bool hasParentWindow = false;
  bool shutDown = false;
  std::atomic<bool> paused{false};
  std::atomic<bool> surfaceReady{true};
  bool surfaceDestroyObserved = false;
  mutable std::mutex inputMutex;
  InputTracker input;
  mutable std::vector<atlantis::asset_system::EntityGuid> guidScratch;
  mutable std::vector<atlantis::world::access::BulkTransformValue> transformScratch;
  mutable std::vector<atlantis::runtime::EntityBindingStateBatchItem> bindingStateScratch;
  std::vector<atlantis::runtime::LifecycleBatchOp> lifecycleScratch;
  std::vector<atlantis::runtime::PlayAnimationBatchItem> animPlayBatchScratch;
  std::vector<atlantis::runtime::AnimationPoseCommand> animPoseBatchScratch;
  std::vector<atlantis::runtime::AnimationLayeredPoseCommand> animLayeredPoseScratch;

  [[nodiscard]] bool onOwnerThread() const noexcept { return std::this_thread::get_id() == ownerThread; }
};

namespace {

void observePlatformEvent(const atlantis::platform::PlatformEvent& event, void* userData) {
  auto* rt = static_cast<AtlantisRuntime*>(userData);
  if (rt == nullptr) return;
  {
    std::lock_guard<std::mutex> lock(rt->inputMutex);
    rt->input.onEvent(event);
  }
  if (std::holds_alternative<atlantis::platform::ApplicationPause>(event)) {
    rt->paused.store(true, std::memory_order_release);
  } else if (std::holds_alternative<atlantis::platform::ApplicationResume>(event)) {
    rt->paused.store(false, std::memory_order_release);
  } else if (std::holds_alternative<atlantis::platform::SurfaceCreated>(event)) {
    rt->surfaceReady.store(true, std::memory_order_release);
  } else if (std::holds_alternative<atlantis::platform::SurfaceDestroyed>(event)) {
    rt->surfaceReady.store(false, std::memory_order_release);
    rt->surfaceDestroyObserved = true;
  }
}

[[nodiscard]] int32_t checkHandle(const AtlantisRuntime* rt) {
  if (rt == nullptr || !rt->app || !rt->connection) {
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "null or destroyed AtlantisRuntime handle");
  }
  if (!rt->onOwnerThread()) {
    return failWith(ATLANTIS_RESULT_REFUSED, "AtlantisRuntime API must be called on the creating frame thread");
  }
  return ATLANTIS_RESULT_OK;
}

[[nodiscard]] atlantis::Result<atlantis::asset_system::EntityGuid, int32_t> parseGuidArg(const AtlantisGuid* guid) {
  using R = atlantis::Result<atlantis::asset_system::EntityGuid, int32_t>;
  if (guid == nullptr) return R::Err(failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "guid pointer is null"));
  auto parsed = atlantis::asset_system::entityGuidFromBytes(toGuidBytes(*guid));
  if (parsed.isErr()) return R::Err(failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "entity GUID is nil"));
  return R::Ok(parsed.value());
}

[[nodiscard]] int32_t createRuntimeInternal(const AtlantisRuntimeConfig* config,
                                            const AtlantisRenderOptions* render_options,
                                            AtlantisRuntime** out_rt) {
  clearLastError();
  try {
    if (out_rt == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_rt is null");
    *out_rt = nullptr;
    if (config == nullptr || config->struct_size != sizeof(AtlantisRuntimeConfig)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "config is null or struct_size mismatch");
    }
    std::optional<atlantis::runtime::RenderPath> requestedRenderPath;
    atlantis::runtime::DiffuseGiMode requestedDiffuseGi = atlantis::runtime::DiffuseGiMode::Legacy;
    atlantis::runtime::SpecularGiMode requestedSpecularGi = atlantis::runtime::SpecularGiMode::Off;
    std::optional<atlantis::runtime::GiQualityTier> requestedGiQuality;
    bool requestedHeadless = false;
    uint32_t requestedHeadlessWidth = 0u;
    uint32_t requestedHeadlessHeight = 0u;
    if (render_options != nullptr) {
      constexpr uint32_t kRenderOptionsV124Size = static_cast<uint32_t>(offsetof(AtlantisRenderOptions, flags));
      constexpr uint32_t kRenderOptionsV126Size =
          static_cast<uint32_t>(offsetof(AtlantisRenderOptions, gi_quality_tier));
      const bool isV124 = render_options->struct_size == kRenderOptionsV124Size;
      const bool isV126 = render_options->struct_size == kRenderOptionsV126Size;
      const bool isV128 = render_options->struct_size == sizeof(AtlantisRenderOptions);
      if (!isV124 && !isV126 && !isV128) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.struct_size mismatch");
      }
      switch (render_options->render_path) {
        case ATLANTIS_RENDER_PATH_DEFAULT:
          requestedRenderPath = std::nullopt;
          break;
        case ATLANTIS_RENDER_PATH_FORWARD:
          requestedRenderPath = atlantis::runtime::RenderPath::Forward;
          break;
        case ATLANTIS_RENDER_PATH_DEFERRED:
          requestedRenderPath = atlantis::runtime::RenderPath::Deferred;
          break;
        default:
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.render_path out of range");
      }
      switch (render_options->diffuse_gi_mode) {
        case ATLANTIS_DIFFUSE_GI_LEGACY:
          requestedDiffuseGi = atlantis::runtime::DiffuseGiMode::Legacy;
          break;
        case ATLANTIS_DIFFUSE_GI_PROBE_WORLD:
          requestedDiffuseGi = atlantis::runtime::DiffuseGiMode::ProbeWorld;
          break;
        case ATLANTIS_DIFFUSE_GI_PROBE_HYBRID:
          requestedDiffuseGi = atlantis::runtime::DiffuseGiMode::ProbeHybrid;
          break;
        case ATLANTIS_DIFFUSE_GI_PROBE_SURFEL:
          requestedDiffuseGi = atlantis::runtime::DiffuseGiMode::ProbeSurfel;
          break;
        default:
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.diffuse_gi_mode out of range");
      }
      switch (render_options->specular_gi_mode) {
        case ATLANTIS_SPECULAR_GI_OFF:
          requestedSpecularGi = atlantis::runtime::SpecularGiMode::Off;
          break;
        case ATLANTIS_SPECULAR_GI_HYBRID:
          requestedSpecularGi = atlantis::runtime::SpecularGiMode::Hybrid;
          break;
        default:
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.specular_gi_mode out of range");
      }
      if (isV126 || isV128) {
        if ((render_options->flags & ~ATLANTIS_RENDER_OPTION_HEADLESS) != 0u) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.flags contains unknown bits");
        }
        requestedHeadless = (render_options->flags & ATLANTIS_RENDER_OPTION_HEADLESS) != 0u;
        requestedHeadlessWidth = render_options->headless_width;
        requestedHeadlessHeight = render_options->headless_height;
        if ((requestedHeadlessWidth == 0u) != (requestedHeadlessHeight == 0u) ||
            requestedHeadlessWidth > 16384u || requestedHeadlessHeight > 16384u) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options headless dimensions out of range");
        }
      }
#if defined(__ANDROID__) || !defined(ATLANTIS_DEFERRED_FRAME)
      const bool deferredSupported = false;
#else
      const bool deferredSupported = (requestedRenderPath == atlantis::runtime::RenderPath::Deferred);
#endif
      if (isV128) {
        switch (render_options->gi_quality_tier) {
          case ATLANTIS_GI_QUALITY_DEFAULT:
            requestedGiQuality = std::nullopt;
            break;
          case ATLANTIS_GI_QUALITY_OFF:
            requestedGiQuality = atlantis::runtime::GiQualityTier::Off;
            break;
          case ATLANTIS_GI_QUALITY_LOW:
            requestedGiQuality = atlantis::runtime::GiQualityTier::Low;
            break;
          case ATLANTIS_GI_QUALITY_MEDIUM:
            requestedGiQuality = atlantis::runtime::GiQualityTier::Medium;
            break;
          case ATLANTIS_GI_QUALITY_HIGH:
            requestedGiQuality = atlantis::runtime::GiQualityTier::High;
            break;
          default:
            return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "render_options.gi_quality_tier out of range");
        }
        if (requestedGiQuality.has_value()) {
          if (requestedDiffuseGi != atlantis::runtime::DiffuseGiMode::Legacy ||
              requestedSpecularGi != atlantis::runtime::SpecularGiMode::Off) {
            return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                            "render_options.gi_quality_tier cannot be combined with explicit diffuse_gi_mode or specular_gi_mode");
          }
          if ((*requestedGiQuality == atlantis::runtime::GiQualityTier::Medium ||
               *requestedGiQuality == atlantis::runtime::GiQualityTier::High) &&
              !deferredSupported) {
            return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                            "GI quality tiers Medium/High require ATLANTIS_RENDER_PATH_DEFERRED");
          }
        }
      }
      if (!requestedGiQuality.has_value()) {
        if ((requestedDiffuseGi == atlantis::runtime::DiffuseGiMode::ProbeHybrid ||
             requestedDiffuseGi == atlantis::runtime::DiffuseGiMode::ProbeSurfel) &&
            !deferredSupported) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                          "ProbeHybrid/ProbeSurfel diffuse GI requires ATLANTIS_RENDER_PATH_DEFERRED");
        }
        if (requestedSpecularGi != atlantis::runtime::SpecularGiMode::Off &&
            !deferredSupported) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                          "Hybrid specular GI requires ATLANTIS_RENDER_PATH_DEFERRED");
        }
      }
    }
    if (!isNonEmpty(config->catalog_path)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "config.catalog_path is required");
    }
    auto sceneGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(config->scene_guid));
    if (sceneGuid.isErr()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "config.scene_guid is nil");
    }

    const auto sdkRoot = detectSdkRoot(config->sdk_root);
    const auto resolveSdk = [&](const char* explicitPath, std::string_view rel) -> std::string {
      if (isNonEmpty(explicitPath)) return std::string(explicitPath);
      if (sdkRoot.has_value()) {
        const std::filesystem::path candidate = *sdkRoot / std::filesystem::path(rel);
        std::error_code ec;
        if (std::filesystem::is_regular_file(candidate, ec)) return candidate.generic_string();
      }
      return {};
    };

    atlantis::runtime::BootstrapConfig boot;
    boot.applicationName = isNonEmpty(config->application_name) ? config->application_name : "Atlantis Game";
    boot.shaderManifestPath = resolveSdk(config->shader_manifest_path, "shaders/shader_manifest.json");
    if (boot.shaderManifestPath.empty()) {
      return failWith(ATLANTIS_RESULT_INIT_FAILED, "unable to locate shaders/shader_manifest.json");
    }
    boot.renderPath = requestedRenderPath;
    boot.giQualityTier = requestedGiQuality;
    if (requestedGiQuality.has_value()) {
      const auto profile = atlantis::renderer::giQualityProfile(*requestedGiQuality);
      boot.diffuseGiMode = profile.diffuseMode;
      boot.specularGiMode = profile.specularMode;
    } else {
      boot.diffuseGiMode = requestedDiffuseGi;
      boot.specularGiMode = requestedSpecularGi;
    }
    boot.assetArtifactPath = resolveSdk(nullptr, "assets/minimal_cube.amesh");
    boot.assetMetadataPath = resolveSdk(nullptr, "assets/minimal_cube.amesh.meta");
    boot.assetCatalogPath = config->catalog_path;
    boot.sceneAsset = sceneGuid.value();

    const std::string envArt = resolveSdk(config->default_environment_path, "assets/default_environment.aenv");
    const std::string envMeta = resolveSdk(config->default_environment_meta_path, "assets/default_environment.aenv.meta");
    if (envArt.empty() != envMeta.empty()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "default_environment_path and default_environment_meta_path must be paired");
    }
    if (!envArt.empty()) {
      boot.environmentArtifactPath = envArt;
      boot.environmentMetadataPath = envMeta;
      boot.previewStudioArtifactPath = envArt;
      boot.previewStudioMetadataPath = envMeta;
    }
    boot.enableValidationLayers = config->enable_validation_layers != 0u;
    if (config->parent_window_handle != 0u) boot.parentWindow = config->parent_window_handle;
#if defined(__linux__) && !defined(__ANDROID__)
    if (config->parent_window_handle != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "parent_window_handle is unsupported on Stage 1 headless Linux builds");
    }
    requestedHeadless = true;
#endif
    if (requestedHeadless && config->parent_window_handle != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "ATLANTIS_RENDER_OPTION_HEADLESS may not be combined with parent_window_handle");
    }
    boot.headless = requestedHeadless;
    if (requestedHeadless && requestedHeadlessWidth > 0u && requestedHeadlessHeight > 0u) {
      boot.requestedClientWidth = requestedHeadlessWidth;
      boot.requestedClientHeight = requestedHeadlessHeight;
    }
    if (config->enable_remote != 0u) boot.retainPickGeometry = true;

    auto catalog = atlantis::asset_system::loadAssetCatalog(boot.assetCatalogPath);
    if (catalog.isErr()) {
      return failWith(ATLANTIS_RESULT_INIT_FAILED, "cannot load asset catalog: " + boot.assetCatalogPath);
    }
    auto catalogPtr = std::make_shared<const atlantis::asset_system::AssetCatalog>(std::move(catalog.value()));
    if (const auto* rec = catalogPtr->find(boot.sceneAsset);
        rec == nullptr || rec->type != atlantis::asset_system::CatalogAssetType::Scene) {
      return failWith(ATLANTIS_RESULT_INIT_FAILED, "scene_guid is not a scene record in catalog");
    }
    boot.assetCatalogSnapshot = std::move(catalogPtr);

#ifdef __ANDROID__
    atlantis::log::initialize(std::make_shared<atlantis::runtime::android_detail::AndroidLogSink>());
    atlantis::platform::android_detail::enableAndroidExternalHost();
#endif
    atlantis::log::setMinLevel(atlantis::LogLevel::Info);
    auto appResult = atlantis::runtime::createRuntimeApplication(boot);
    if (appResult.isErr()) {
      return failWith(ATLANTIS_RESULT_INIT_FAILED,
                      "createRuntimeApplication failed: " + std::string(atlantis::runtime::toString(appResult.error())));
    }

    auto rt = std::make_unique<AtlantisRuntime>();
    rt->ownerThread = std::this_thread::get_id();
#ifdef __ANDROID__
    rt->surfaceReady.store(false, std::memory_order_release);
#else
    rt->surfaceReady.store(true, std::memory_order_release);
#endif
    rt->app = std::make_unique<atlantis::runtime::RuntimeApplication>(std::move(appResult.value()));
    rt->app->setPlatformEventObserver(&observePlatformEvent, rt.get());
    // Lazily register ViewportOverlay shader paths so atlantis_rt_set_debug_lines draws via RenderGraph (Spec 0350 R4).
    if (const auto manifest = atlantis::shader_system::loadShaderManifest(boot.shaderManifestPath); manifest.isOk()) {
      const auto dirOf = [&](std::string_view id) -> std::string {
        if (const auto frag = manifest.value().resolveFragmentSpirv(id)) return frag->parent_path().generic_string();
        return {};
      };
      const std::string ovDir = dirOf("viewport_overlay");
      const std::string maskDir = dirOf("selection_mask");
      const std::string outDir = dirOf("selection_outline");
      if (!ovDir.empty() && !maskDir.empty() && !outDir.empty()) {
        rt->app->enableViewportOverlay(atlantis::runtime::ViewportOverlayShaderPaths{ovDir, maskDir, outDir});
      }
    }
    rt->connection = rt->app->openConnection();
    rt->hasParentWindow = config->parent_window_handle != 0u;

    if (config->enable_remote != 0u) {
      auto target = atlantis::runtime::RuntimeControlHost::forApplication(*rt->app);
      rt->control = std::make_unique<atlantis::runtime::RuntimeControlHost>(
          std::move(target), atlantis::runtime::RuntimeControlHost::Options{});
      auto listening = atlantis::remote::RemoteServer::listen(
          config->remote_port, atlantis::remote::generateToken(), rt->app->sceneGuid(),
          [app = rt->app.get()] { return app->openConnection(); }, rt->control.get());
      if (listening.isErr()) {
        rt->connection.reset();
        rt->control.reset();
        (void)rt->app->shutdown();
        return failWith(ATLANTIS_RESULT_INIT_FAILED,
                        "RemoteServer::listen failed: " + std::string(atlantis::remote::toString(listening.error())));
      }
      rt->server = std::move(listening.value());
      rt->sessionPath = isNonEmpty(config->session_file_path) ? utf8Path(config->session_file_path)
                                                              : atlantis::remote::defaultSessionPath();
      if (!rt->hasParentWindow) {
        if (atlantis::remote::writeSessionFile(rt->sessionPath, rt->server->session()).isErr()) {
          rt->server.reset();
          rt->connection.reset();
          rt->control.reset();
          (void)rt->app->shutdown();
          return failWith(ATLANTIS_RESULT_INIT_FAILED, "failed to write remote session file");
        }
      } else {
        rt->sessionPending = true;
      }
    }

    *out_rt = rt.release();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_create");
  }
}

}  // namespace

namespace atlantis::capi::detail {

void clearLastError() noexcept { g_lastError.clear(); }

int32_t failWith(AtlantisResult code, std::string message) {
  g_lastError = std::move(message);
  return static_cast<int32_t>(code);
}

}  // namespace atlantis::capi::detail

extern "C" {

void atlantis_rt_abi_version(uint32_t* out_major, uint32_t* out_minor, uint32_t* out_patch) {
  if (out_major != nullptr) *out_major = ATLANTIS_CAPI_VERSION_MAJOR;
  if (out_minor != nullptr) *out_minor = ATLANTIS_CAPI_VERSION_MINOR;
  if (out_patch != nullptr) *out_patch = ATLANTIS_CAPI_VERSION_PATCH;
}

const char* atlantis_rt_last_error(void) { return g_lastError.c_str(); }

void atlantis_rt_log(int32_t level, const char* utf8_message) {
  if (utf8_message == nullptr) return;
  if (level >= static_cast<int32_t>(ATLANTIS_LOG_ERROR)) {
    ATLANTIS_LOG_ERROR("[GameHost] {}", utf8_message);
  } else if (level == static_cast<int32_t>(ATLANTIS_LOG_WARN)) {
    ATLANTIS_LOG_WARN("[GameHost] {}", utf8_message);
  } else {
    ATLANTIS_LOG_INFO("[GameHost] {}", utf8_message);
  }
}

int32_t atlantis_rt_create(const AtlantisRuntimeConfig* config, AtlantisRuntime** out_rt) {
  return createRuntimeInternal(config, nullptr, out_rt);
}

int32_t atlantis_rt_create_ex(const AtlantisRuntimeConfig* config, const AtlantisRenderOptions* render_options,
                              AtlantisRuntime** out_rt) {
  return createRuntimeInternal(config, render_options, out_rt);
}

uint8_t atlantis_rt_should_continue(const AtlantisRuntime* rt) {
  if (rt == nullptr || !rt->app || rt->shutDown || !rt->onOwnerThread()) return 0u;
  return rt->app->shouldContinue() ? 1u : 0u;
}

int32_t atlantis_rt_apply_world_commands(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (rt->shutDown) return failWith(ATLANTIS_RESULT_REFUSED, "runtime is already shut down");
    rt->app->applyPendingWorldCommands();
    const auto failures = rt->connection->drainFailures();
    if (!failures.empty()) {
      return failWith(ATLANTIS_RESULT_REFUSED,
                      "world command refused: " + std::string(atlantis::world::access::toString(failures.front().error)));
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_apply_world_commands");
  }
}

int32_t atlantis_rt_run_frame(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (rt->shutDown || !rt->app->shouldContinue()) return failWith(ATLANTIS_RESULT_REFUSED, "runtime cannot run frame");
    if (rt->control) rt->control->beforeFrame();
    rt->surfaceDestroyObserved = false;
    rt->app->runFrame();
#ifdef __ANDROID__
    if (rt->surfaceDestroyObserved) {
      atlantis::platform::android_detail::notifySurfaceDestroyedAck();
    }
#endif
    if (rt->control) rt->control->afterFrame();
    if (rt->sessionPending && rt->server && rt->app->windowHandle().has_value()) {
      atlantis::remote::SessionInfo info = rt->server->session();
      info.window = static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(rt->app->windowHandle()->value0));
      (void)atlantis::remote::writeSessionFile(rt->sessionPath, info);
      rt->sessionPending = false;
    }
    if (rt->server) rt->server->poll();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_run_frame");
  }
}

int32_t atlantis_rt_request_close(AtlantisRuntime* rt) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  rt->app->requestClose();
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_shutdown(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (rt == nullptr) return ATLANTIS_RESULT_OK;
    if (!rt->onOwnerThread()) {
      return failWith(ATLANTIS_RESULT_REFUSED, "atlantis_rt_shutdown must be called on the creating frame thread");
    }
    if (rt->shutDown) return ATLANTIS_RESULT_OK;
    rt->shutDown = true;
    if (rt->app) rt->app->setPlatformEventObserver(nullptr, nullptr);
    if (rt->server) {
      rt->server.reset();
      if (!rt->sessionPath.empty()) atlantis::remote::removeSessionFile(rt->sessionPath);
    }
    rt->control.reset();
    rt->connection.reset();
    if (rt->app) (void)rt->app->shutdown();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_shutdown");
  }
}

void atlantis_rt_destroy(AtlantisRuntime* rt) {
  if (rt == nullptr) return;
  (void)atlantis_rt_shutdown(rt);
  delete rt;
}

int32_t atlantis_rt_find_entity(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint8_t* out_found) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_found == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_found is null");
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    *out_found = rt->connection->findEntity(entity.value()) ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_find_entity");
  }
}

int32_t atlantis_rt_get_entity_transform(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                         AtlantisTransform* out_transform) {
  return atlantis_rt_get_entity_transforms(rt, guid, out_transform, 1u);
}

int32_t atlantis_rt_set_entity_transform(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                         const AtlantisTransform* transform) {
  return atlantis_rt_set_entity_transforms(rt, guid, transform, 1u);
}

int32_t atlantis_rt_get_entity_transforms(const AtlantisRuntime* rt, const AtlantisGuid* guids,
                                          AtlantisTransform* out_transforms, uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (guids == nullptr || out_transforms == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "guids or out_transforms is null");
    }

    rt->guidScratch.resize(count);
    rt->transformScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      if (out_transforms[i].struct_size != sizeof(AtlantisTransform)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_transforms[" + std::to_string(i) + "] struct_size mismatch");
      }
      auto entity = parseGuidArg(&guids[i]);
      if (entity.isErr()) return entity.error();
      rt->guidScratch[i] = entity.value();
    }

    const auto res = rt->app->getEntityTransformsBatch(rt->guidScratch, rt->transformScratch);
    if (res.isErr()) {
      const auto err = res.error();
      const std::string msg = "getEntityTransformsBatch failed: " + std::string(atlantis::runtime::toString(err));
      if (err == atlantis::runtime::EntityLifecycleError::InvalidArgument) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, msg);
      if (err == atlantis::runtime::EntityLifecycleError::NotFound) return failWith(ATLANTIS_RESULT_NOT_FOUND, msg);
      return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, msg);
    }

    for (uint32_t i = 0; i < count; ++i) {
      const auto& src = rt->transformScratch[i];
      out_transforms[i].struct_size = sizeof(AtlantisTransform);
      std::memcpy(out_transforms[i].position, src.localPosition.data(), sizeof(float) * 3);
      std::memcpy(out_transforms[i].euler_radians, src.localEulerAnglesRadians.data(), sizeof(float) * 3);
      std::memcpy(out_transforms[i].scale, src.localScale.data(), sizeof(float) * 3);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_transforms");
  }
}

int32_t atlantis_rt_set_entity_transforms(AtlantisRuntime* rt, const AtlantisGuid* guids,
                                          const AtlantisTransform* transforms, uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (guids == nullptr || transforms == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "guids or transforms is null");
    }

    rt->guidScratch.resize(count);
    rt->transformScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      if (transforms[i].struct_size != sizeof(AtlantisTransform)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "transforms[" + std::to_string(i) + "] struct_size mismatch");
      }
      if (!finite3(transforms[i].position) || !finite3(transforms[i].euler_radians) || !finite3(transforms[i].scale)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "transform contains non-finite values");
      }
      auto entity = parseGuidArg(&guids[i]);
      if (entity.isErr()) return entity.error();
      rt->guidScratch[i] = entity.value();
      rt->transformScratch[i] = atlantis::world::access::BulkTransformValue{
          .localPosition = {transforms[i].position[0], transforms[i].position[1], transforms[i].position[2]},
          .localEulerAnglesRadians = {transforms[i].euler_radians[0], transforms[i].euler_radians[1],
                                      transforms[i].euler_radians[2]},
          .localScale = {transforms[i].scale[0], transforms[i].scale[1], transforms[i].scale[2]},
      };
    }

    const auto res = rt->app->setEntityTransformsBatch(rt->guidScratch, rt->transformScratch);
    if (res.isErr()) {
      const auto err = res.error();
      const std::string msg = "setEntityTransformsBatch failed: " + std::string(atlantis::runtime::toString(err));
      if (err == atlantis::runtime::EntityLifecycleError::InvalidArgument) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, msg);
      if (err == atlantis::runtime::EntityLifecycleError::NotFound) return failWith(ATLANTIS_RESULT_NOT_FOUND, msg);
      if (err == atlantis::runtime::EntityLifecycleError::Refused) return failWith(ATLANTIS_RESULT_REFUSED, msg);
      return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, msg);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_entity_transforms");
  }
}

int32_t atlantis_rt_get_entity_world_matrix(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                            float out_col_major_16[16]) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_col_major_16 == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_col_major_16 is null");
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");

    const auto matrixType = atlantis::schema::typeId("world::WorldMatrix");
    constexpr std::array<std::string_view, 4> kCols{"column0", "column1", "column2", "column3"};
    for (std::size_t c = 0; c < 4; ++c) {
      const auto res = rt->connection->getProperty(
          {entity.value(), matrixType, atlantis::schema::fieldId("world::WorldMatrix", kCols[c])});
      if (res.isErr()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity has no WorldMatrix component");
      const auto* vec = std::get_if<std::array<float, 4>>(&res.value());
      if (vec == nullptr) return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unexpected WorldMatrix column type");
      std::memcpy(out_col_major_16 + c * 4, vec->data(), sizeof(float) * 4);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_world_matrix");
  }
}

int32_t atlantis_rt_set_entity_world_matrix(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                            const float col_major_16[16]) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (col_major_16 == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "col_major_16 is null");
    for (int i = 0; i < 16; ++i) {
      if (!std::isfinite(col_major_16[i])) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world matrix contains non-finite value");
      }
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");

    const auto matrixType = atlantis::schema::typeId("world::WorldMatrix");
    constexpr std::array<std::string_view, 4> kCols{"column0", "column1", "column2", "column3"};
    std::vector<atlantis::world::access::Command> tx;
    tx.reserve(4);
    for (std::size_t c = 0; c < 4; ++c) {
      const float* p = col_major_16 + c * 4;
      tx.emplace_back(atlantis::world::access::SetProperty{
          {entity.value(), matrixType, atlantis::schema::fieldId("world::WorldMatrix", kCols[c])},
          std::array<float, 4>{p[0], p[1], p[2], p[3]}});
    }
    (void)rt->connection->submitTransaction(std::move(tx));
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_entity_world_matrix");
  }
}

int32_t atlantis_rt_poll_input(AtlantisRuntime* rt, uint8_t consume_edges, AtlantisInputSnapshot* out_snapshot) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  if (out_snapshot == nullptr || out_snapshot->struct_size != sizeof(AtlantisInputSnapshot)) {
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_snapshot is null or struct_size mismatch");
  }
  std::lock_guard<std::mutex> lock(rt->inputMutex);
  out_snapshot->keys_down[0] = rt->input.keysDown[0];
  out_snapshot->keys_down[1] = rt->input.keysDown[1];
  out_snapshot->keys_pressed[0] = rt->input.keysPressed[0];
  out_snapshot->keys_pressed[1] = rt->input.keysPressed[1];
  out_snapshot->keys_released[0] = rt->input.keysReleased[0];
  out_snapshot->keys_released[1] = rt->input.keysReleased[1];
  out_snapshot->pointer_x = rt->input.pointerX;
  out_snapshot->pointer_y = rt->input.pointerY;
  out_snapshot->pointer_dx = rt->input.pointerDx;
  out_snapshot->pointer_dy = rt->input.pointerDy;
  out_snapshot->wheel_dx = rt->input.wheelDx;
  out_snapshot->wheel_dy = rt->input.wheelDy;
  out_snapshot->pointer_buttons = rt->input.pointerButtons;
  out_snapshot->window_focused = rt->input.windowFocused ? 1u : 0u;
  out_snapshot->reserved[0] = 0;
  out_snapshot->reserved[1] = 0;
  if (consume_edges != 0u) {
    rt->input.keysPressed[0] = 0;
    rt->input.keysPressed[1] = 0;
    rt->input.keysReleased[0] = 0;
    rt->input.keysReleased[1] = 0;
    rt->input.pointerDx = 0.0f;
    rt->input.pointerDy = 0.0f;
    rt->input.wheelDx = 0.0f;
    rt->input.wheelDy = 0.0f;
  }
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_inject_key(AtlantisRuntime* rt, uint16_t key, uint8_t down) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  if (key >= kMaxKeyBits) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "key ordinal out of range");
  std::lock_guard<std::mutex> lock(rt->inputMutex);
  rt->input.recordKey(key, down != 0u);
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_get_animation_clip_count(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint32_t* out_count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_count == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_count is null");
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    *out_count = rt->app->animationClipCount(entity.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_animation_clip_count");
  }
}

int32_t atlantis_rt_get_animation_clip_info(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint32_t clip_index,
                                            AtlantisAnimationClipInfo* out_info) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_info == nullptr || out_info->struct_size != sizeof(AtlantisAnimationClipInfo)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_info is null or struct_size mismatch");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    const auto info = rt->app->animationClipInfo(entity.value(), clip_index);
    if (!info.has_value()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "animation clip index not found");
    std::memset(out_info->name, 0, sizeof(out_info->name));
    const std::size_t copyLen = std::min(info->name.size(), sizeof(out_info->name) - 1u);
    std::memcpy(out_info->name, info->name.data(), copyLen);
    out_info->duration_seconds = info->durationSeconds;
    out_info->is_skinned = info->isSkinned ? 1u : 0u;
    out_info->reserved[0] = 0;
    out_info->reserved[1] = 0;
    out_info->reserved[2] = 0;
    out_info->joint_count = info->jointCount;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_animation_clip_info");
  }
}

int32_t atlantis_rt_play_animation(AtlantisRuntime* rt, const AtlantisGuid* guid, const char* clip_name_utf8,
                                   uint8_t loop, float speed, float blend_duration_seconds) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!isNonEmpty(clip_name_utf8) || !std::isfinite(speed) || !std::isfinite(blend_duration_seconds) ||
        blend_duration_seconds < 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid animation clip_name, speed, or blend_duration");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    if (!rt->app->playAnimation(entity.value(), clip_name_utf8, loop != 0u, speed, blend_duration_seconds)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "animation clip not found on entity");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_play_animation");
  }
}

int32_t atlantis_rt_play_animation_batch(AtlantisRuntime* rt, const AtlantisAnimationPlayBatchItem* items,
                                         uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (items == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "items is null with non-zero count");
    }
    rt->animPlayBatchScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisAnimationPlayBatchItem& src = items[i];
      if (!std::isfinite(src.start_time_seconds) || src.start_time_seconds < 0.0f ||
          !std::isfinite(src.speed) || !std::isfinite(src.blend_duration_seconds) ||
          src.blend_duration_seconds < 0.0f) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                        "items[" + std::to_string(i) + "] has invalid start_time, speed, or blend_duration");
      }
      auto entity = parseGuidArg(&src.entity);
      if (entity.isErr()) return entity.error();
      rt->animPlayBatchScratch[i] = atlantis::runtime::PlayAnimationBatchItem{
          .entity = entity.value(),
          .clipIndex = src.clip_index,
          .startTimeSeconds = src.start_time_seconds,
          .speed = src.speed,
          .blendDurationSeconds = src.blend_duration_seconds,
          .loop = src.loop != 0u,
          .restartIfSameClip = src.restart_if_same_clip != 0u,
      };
    }
    if (!rt->app->playAnimationBatch(rt->animPlayBatchScratch)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity or animation clip not found in batch");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_play_animation_batch");
  }
}

int32_t atlantis_rt_stop_animation(AtlantisRuntime* rt, const AtlantisGuid* guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    (void)rt->app->stopAnimation(entity.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_stop_animation");
  }
}

int32_t atlantis_rt_step_animations(AtlantisRuntime* rt, float delta_seconds) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!std::isfinite(delta_seconds) || delta_seconds < 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "delta_seconds must be finite and >= 0");
    }
    rt->app->stepAnimations(delta_seconds);
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_step_animations");
  }
}

int32_t atlantis_rt_get_animation_state(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                        AtlantisAnimationState* out_state) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_state == nullptr || out_state->struct_size != sizeof(AtlantisAnimationState)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_state is null or struct_size mismatch");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    const auto state = rt->app->animationState(entity.value());
    out_state->playing = (state && state->playing) ? 1u : 0u;
    out_state->looping = (state && state->looping) ? 1u : 0u;
    out_state->reserved[0] = 0;
    out_state->reserved[1] = 0;
    out_state->clip_index = state ? state->clipIndex : 0u;
    out_state->time_seconds = state ? state->timeSeconds : 0.0f;
    out_state->duration_seconds = state ? state->durationSeconds : 0.0f;
    out_state->speed = state ? state->speed : 1.0f;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_animation_state");
  }
}

int32_t atlantis_rt_get_viewport_extent(const AtlantisRuntime* rt, uint32_t* out_width, uint32_t* out_height) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_width == nullptr || out_height == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_width or out_height is null");
    }
    const auto ext = rt->app->presentationExtent();
    *out_width = ext.has_value() ? ext->width : 1280u;
    *out_height = ext.has_value() ? ext->height : 720u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_viewport_extent");
  }
}

int32_t atlantis_rt_set_hud_commands(AtlantisRuntime* rt, const AtlantisHudCommand* commands, uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->setHudCommands({});
      return ATLANTIS_RESULT_OK;
    }
    if (commands == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands pointer is null");
    if (count > atlantis::runtime::HudHost::kMaxCommands) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "HUD command count exceeds limit");
    }
    std::vector<atlantis::runtime::HudCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisHudCommand& c = commands[i];
      if (c.struct_size != sizeof(AtlantisHudCommand)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisHudCommand struct_size mismatch");
      }
      if (c.kind > static_cast<uint32_t>(ATLANTIS_HUD_TEXT) || !std::isfinite(c.x) || !std::isfinite(c.y) ||
          !std::isfinite(c.w) || !std::isfinite(c.h) || !std::isfinite(c.thickness_or_scale) ||
          !std::isfinite(c.color[0]) || !std::isfinite(c.color[1]) || !std::isfinite(c.color[2]) ||
          !std::isfinite(c.color[3])) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "HUD command contains invalid kind or non-finite values");
      }
      atlantis::runtime::HudCommand out;
      out.kind = static_cast<atlantis::runtime::HudCommandKind>(c.kind);
      out.x = c.x;
      out.y = c.y;
      out.w = c.w;
      out.h = c.h;
      out.thicknessOrScale = c.thickness_or_scale;
      out.color = {c.color[0], c.color[1], c.color[2], c.color[3]};
      if (out.kind == atlantis::runtime::HudCommandKind::Text) {
        std::size_t len = 0;
        while (len < sizeof(c.text_utf8) && c.text_utf8[len] != '\0') ++len;
        out.text.assign(c.text_utf8, len);
      }
      converted.push_back(std::move(out));
    }
    rt->app->setHudCommands(std::move(converted));
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_hud_commands");
  }
}

int32_t atlantis_rt_audio_load_wav(AtlantisRuntime* rt, const char* path_utf8, uint32_t* out_clip_id) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!isNonEmpty(path_utf8) || out_clip_id == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "path_utf8 or out_clip_id is null/empty");
    }
    const auto id = rt->app->loadAudioWav(path_utf8);
    if (!id.has_value()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "failed loading WAV audio file");
    *out_clip_id = *id;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_load_wav");
  }
}

int32_t atlantis_rt_audio_unload(AtlantisRuntime* rt, uint32_t clip_id) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!rt->app->unloadAudioClip(clip_id)) return failWith(ATLANTIS_RESULT_NOT_FOUND, "audio clip not found");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_unload");
  }
}

int32_t atlantis_rt_audio_play_sfx(AtlantisRuntime* rt, uint32_t clip_id, float volume, float pitch) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!std::isfinite(volume) || !std::isfinite(pitch) || volume < 0.0f || pitch <= 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid SFX volume or pitch");
    }
    if (!rt->app->playAudioSfx(clip_id, volume, pitch)) return failWith(ATLANTIS_RESULT_NOT_FOUND, "SFX clip not found");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_play_sfx");
  }
}

int32_t atlantis_rt_audio_play_sfx_panned(AtlantisRuntime* rt, uint32_t clip_id, float volume, float pitch, float pan) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!std::isfinite(volume) || !std::isfinite(pitch) || !std::isfinite(pan) || volume < 0.0f || pitch <= 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid SFX volume, pitch, or pan");
    }
    if (!rt->app->playAudioSfx(clip_id, volume, pitch, pan)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "SFX clip not found");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_play_sfx_panned");
  }
}

int32_t atlantis_rt_audio_play_bgm(AtlantisRuntime* rt, uint32_t clip_id, uint8_t loop, float volume) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!std::isfinite(volume) || volume < 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid BGM volume");
    }
    if (!rt->app->playAudioBgm(clip_id, loop != 0u, volume)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "BGM clip not found");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_play_bgm");
  }
}

int32_t atlantis_rt_audio_stop_bgm(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->stopAudioBgm();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_stop_bgm");
  }
}

int32_t atlantis_rt_audio_set_bus_volume(AtlantisRuntime* rt, uint32_t bus, float volume) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (bus > static_cast<uint32_t>(ATLANTIS_AUDIO_BUS_BGM) || !std::isfinite(volume) || volume < 0.0f) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid audio bus or volume");
    }
    if (!rt->app->setAudioBusVolume(static_cast<atlantis::runtime::AudioBus>(bus), volume)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "failed setting audio bus volume");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_set_bus_volume");
  }
}

int32_t atlantis_rt_audio_get_status(const AtlantisRuntime* rt, AtlantisAudioStatus* out_status) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_status == nullptr || out_status->struct_size != sizeof(AtlantisAudioStatus)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_status is null or struct_size mismatch");
    }
    const auto st = rt->app->audioStatus();
    out_status->has_hardware_device = st.hasHardwareDevice ? 1u : 0u;
    out_status->bgm_playing = st.bgmPlaying ? 1u : 0u;
    out_status->reserved[0] = 0;
    out_status->reserved[1] = 0;
    out_status->active_sfx_voices = st.activeSfxVoices;
    out_status->master_volume = st.masterVolume;
    out_status->sfx_volume = st.sfxVolume;
    out_status->bgm_volume = st.bgmVolume;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_audio_get_status");
  }
}

int32_t atlantis_rt_get_scene_state(const AtlantisRuntime* rt, AtlantisSceneState* out_state) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_state == nullptr || out_state->struct_size != sizeof(AtlantisSceneState)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_state is null or struct_size mismatch");
    }
    const auto& guid = rt->app->sceneGuid();
    out_state->reserved = 0u;
    for (std::size_t i = 0; i < 16; ++i) out_state->scene_guid.bytes[i] = static_cast<uint8_t>(guid.bytes[i]);
    out_state->generation = rt->app->sceneGeneration();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_scene_state");
  }
}

int32_t atlantis_rt_has_scene(const AtlantisRuntime* rt, const AtlantisGuid* scene_guid, uint8_t* out_found) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (scene_guid == nullptr || out_found == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "scene_guid or out_found is null");
    }
    auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*scene_guid));
    if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "scene_guid is nil");
    *out_found = rt->app->hasCatalogScene(parsed.value()) ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_has_scene");
  }
}

int32_t atlantis_rt_load_scene(AtlantisRuntime* rt, const AtlantisGuid* scene_guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (scene_guid == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "scene_guid is null");
    auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*scene_guid));
    if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "scene_guid is nil");
    auto switched = rt->app->switchToCatalogScene(parsed.value());
    if (switched.isErr()) {
      const auto err = switched.error();
      const std::string msg = std::string("switchToCatalogScene failed: ") + atlantis::runtime::toString(err);
      if (err == atlantis::runtime::SceneSwitchError::NotFound) return failWith(ATLANTIS_RESULT_NOT_FOUND, msg);
      if (err == atlantis::runtime::SceneSwitchError::Busy) return failWith(ATLANTIS_RESULT_REFUSED, msg);
      return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, msg);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_load_scene");
  }
}

namespace {

[[nodiscard]] int32_t mapLifecycleError(atlantis::runtime::EntityLifecycleError err, std::string_view context) {
  const std::string msg = std::string(context) + ": " + atlantis::runtime::toString(err);
  switch (err) {
    case atlantis::runtime::EntityLifecycleError::InvalidArgument:
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, msg);
    case atlantis::runtime::EntityLifecycleError::NotFound:
      return failWith(ATLANTIS_RESULT_NOT_FOUND, msg);
    case atlantis::runtime::EntityLifecycleError::Refused:
      return failWith(ATLANTIS_RESULT_REFUSED, msg);
    case atlantis::runtime::EntityLifecycleError::RuntimeError:
      return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, msg);
  }
  return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, msg);
}

}  // namespace

int32_t atlantis_rt_get_entity_generation(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint8_t* out_alive,
                                          uint64_t* out_generation) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_alive == nullptr || out_generation == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_alive or out_generation is null");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto gen = rt->app->entityGeneration(entity.value());
    if (gen.has_value()) {
      *out_alive = 1u;
      *out_generation = *gen;
    } else {
      *out_alive = 0u;
      *out_generation = 0u;
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_generation");
  }
}

int32_t atlantis_rt_get_entity_active(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint8_t* out_active) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_active == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_active is null");
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto active = rt->app->isEntityActive(entity.value());
    if (!active.has_value()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    *out_active = *active ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_active");
  }
}

int32_t atlantis_rt_set_entity_active(AtlantisRuntime* rt, const AtlantisGuid* guid, uint8_t active,
                                      uint64_t expected_generation) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto res = rt->app->setEntityActive(entity.value(), active != 0u, expected_generation);
    if (res.isErr()) return mapLifecycleError(res.error(), "setEntityActive failed");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_entity_active");
  }
}

int32_t atlantis_rt_spawn_entity(AtlantisRuntime* rt, const AtlantisSpawnEntityDesc* desc, uint64_t* out_generation) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisSpawnEntityDesc)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "desc is null or struct_size mismatch");
    }
    if (desc->transform.struct_size != sizeof(AtlantisTransform)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "desc.transform.struct_size mismatch");
    }
    if (!finite3(desc->transform.position) || !finite3(desc->transform.euler_radians) ||
        !finite3(desc->transform.scale)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn transform contains non-finite values");
    }
    auto entity = parseGuidArg(&desc->entity_guid);
    if (entity.isErr()) return entity.error();

    std::optional<atlantis::asset_system::AssetGuid> meshGuid;
    if (desc->has_mesh != 0u) {
      auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(desc->mesh_guid));
      if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn mesh_guid is nil");
      meshGuid = parsed.value();
    }
    std::optional<atlantis::asset_system::AssetGuid> materialGuid;
    if (desc->has_material != 0u) {
      auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(desc->material_guid));
      if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn material_guid is nil");
      materialGuid = parsed.value();
    }

    const atlantis::world::Transform transform{
        .localPosition = {desc->transform.position[0], desc->transform.position[1], desc->transform.position[2]},
        .localEulerAnglesRadians = {desc->transform.euler_radians[0], desc->transform.euler_radians[1],
                                    desc->transform.euler_radians[2]},
        .localScale = {desc->transform.scale[0], desc->transform.scale[1], desc->transform.scale[2]},
    };
    const auto spawned =
        rt->app->spawnEntity(entity.value(), transform, meshGuid, materialGuid, desc->active != 0u);
    if (spawned.isErr()) return mapLifecycleError(spawned.error(), "spawnEntity failed");
    if (out_generation != nullptr) *out_generation = spawned.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_spawn_entity");
  }
}

int32_t atlantis_rt_destroy_entity(AtlantisRuntime* rt, const AtlantisGuid* guid, uint64_t expected_generation) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto res = rt->app->destroyEntity(entity.value(), expected_generation);
    if (res.isErr()) return mapLifecycleError(res.error(), "destroyEntity failed");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_destroy_entity");
  }
}

int32_t atlantis_rt_get_entity_states(const AtlantisRuntime* rt, const AtlantisGuid* guids, uint8_t* out_flags,
                                      AtlantisTransform* out_transforms, uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (guids == nullptr || out_flags == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "guids or out_flags is null");
    }

    rt->guidScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      if (out_transforms != nullptr && out_transforms[i].struct_size != sizeof(AtlantisTransform)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_transforms[" + std::to_string(i) + "] struct_size mismatch");
      }
      auto entity = parseGuidArg(&guids[i]);
      if (entity.isErr()) return entity.error();
      rt->guidScratch[i] = entity.value();
    }

    std::span<atlantis::world::access::BulkTransformValue> trSpan;
    if (out_transforms != nullptr) {
      rt->transformScratch.resize(count);
      trSpan = rt->transformScratch;
    }
    const auto res = rt->app->getEntityStatesBatch(rt->guidScratch, std::span{out_flags, count}, trSpan);
    if (res.isErr()) return mapLifecycleError(res.error(), "getEntityStatesBatch failed");

    if (out_transforms != nullptr) {
      for (uint32_t i = 0; i < count; ++i) {
        const auto& src = rt->transformScratch[i];
        out_transforms[i].struct_size = sizeof(AtlantisTransform);
        std::memcpy(out_transforms[i].position, src.localPosition.data(), sizeof(float) * 3);
        std::memcpy(out_transforms[i].euler_radians, src.localEulerAnglesRadians.data(), sizeof(float) * 3);
        std::memcpy(out_transforms[i].scale, src.localScale.data(), sizeof(float) * 3);
      }
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_states");
  }
}

int32_t atlantis_rt_execute_lifecycle_batch(AtlantisRuntime* rt, const AtlantisLifecycleCommand* commands,
                                            uint8_t* out_applied, uint32_t count) {
  static_assert(sizeof(AtlantisLifecycleCommand) == 112u, "AtlantisLifecycleCommand C11/C# layout size mismatch");
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr || out_applied == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands or out_applied is null");
    }

    rt->lifecycleScratch.clear();
    rt->lifecycleScratch.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisLifecycleCommand& c = commands[i];
      if (c.struct_size != sizeof(AtlantisLifecycleCommand)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands[" + std::to_string(i) + "] struct_size mismatch");
      }
      if (c.kind > static_cast<uint32_t>(ATLANTIS_LIFECYCLE_CHECK_EXISTS)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid lifecycle command kind");
      }
      auto entity = parseGuidArg(&c.entity_guid);
      if (entity.isErr()) return entity.error();

      atlantis::runtime::LifecycleBatchOp op{};
      op.kind = static_cast<atlantis::runtime::LifecycleBatchOpKind>(c.kind);
      op.entity = entity.value();
      op.expectedGeneration = c.expected_generation;
      op.active = c.active != 0u;
      if (op.kind == atlantis::runtime::LifecycleBatchOpKind::Spawn) {
        if (c.transform.struct_size != sizeof(AtlantisTransform) || !finite3(c.transform.position) ||
            !finite3(c.transform.euler_radians) || !finite3(c.transform.scale)) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn transform invalid or non-finite");
        }
        op.transform = atlantis::world::Transform{
            .localPosition = {c.transform.position[0], c.transform.position[1], c.transform.position[2]},
            .localEulerAnglesRadians = {c.transform.euler_radians[0], c.transform.euler_radians[1],
                                        c.transform.euler_radians[2]},
            .localScale = {c.transform.scale[0], c.transform.scale[1], c.transform.scale[2]},
        };
        if (c.has_mesh != 0u) {
          auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(c.mesh_guid));
          if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn mesh_guid is nil");
          op.meshGuid = parsed.value();
        }
        if (c.has_material != 0u) {
          auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(c.material_guid));
          if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "spawn material_guid is nil");
          op.materialGuid = parsed.value();
        }
      }
      rt->lifecycleScratch.push_back(op);
    }

    const auto res = rt->app->executeLifecycleBatch(rt->lifecycleScratch, std::span{out_applied, count});
    if (res.isErr()) return mapLifecycleError(res.error(), "executeLifecycleBatch failed");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_execute_lifecycle_batch");
  }
}

int32_t atlantis_rt_asset_load_async(AtlantisRuntime* rt, const AtlantisGuid* asset_guid, uint32_t kind,
                                     uint8_t cancel_on_scene_switch, uint64_t* out_request_id) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (asset_guid == nullptr || out_request_id == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "asset_guid or out_request_id is null");
    }
    if (kind > static_cast<uint32_t>(ATLANTIS_ASYNC_ASSET_SCENE)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid async asset kind");
    }
    auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*asset_guid));
    if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "asset_guid is nil");
    const auto res = rt->app->beginAsyncAssetLoad(
        parsed.value(), static_cast<atlantis::runtime::AsyncAssetKind>(kind), cancel_on_scene_switch != 0u);
    if (res.isErr()) return mapLifecycleError(res.error(), "beginAsyncAssetLoad failed");
    *out_request_id = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_load_async");
  }
}

int32_t atlantis_rt_asset_pump_loads(AtlantisRuntime* rt, uint32_t max_commits, uint32_t* out_committed_count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    const uint32_t committed = rt->app->pumpAsyncAssetLoads(max_commits);
    if (out_committed_count != nullptr) *out_committed_count = committed;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_pump_loads");
  }
}

int32_t atlantis_rt_asset_get_status(const AtlantisRuntime* rt, uint64_t request_id, uint32_t* out_status) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_status == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_status is null");
    *out_status = static_cast<uint32_t>(rt->app->asyncAssetLoadStatus(request_id));
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_get_status");
  }
}

int32_t atlantis_rt_asset_cancel(AtlantisRuntime* rt, uint64_t request_id, uint8_t* out_cancelled) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    const bool cancelled = rt->app->cancelAsyncAssetLoad(request_id);
    if (out_cancelled != nullptr) *out_cancelled = cancelled ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_cancel");
  }
}

int32_t atlantis_rt_asset_release(AtlantisRuntime* rt, uint64_t request_id, uint8_t* out_released) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    const bool released = rt->app->releaseAsyncAsset(request_id);
    if (out_released != nullptr) *out_released = released ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_release");
  }
}

int32_t atlantis_rt_asset_is_resident(const AtlantisRuntime* rt, const AtlantisGuid* asset_guid, uint32_t kind,
                                      uint8_t* out_resident) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (asset_guid == nullptr || out_resident == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "asset_guid or out_resident is null");
    }
    if (kind > static_cast<uint32_t>(ATLANTIS_ASYNC_ASSET_SCENE)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid async asset kind");
    }
    auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*asset_guid));
    if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "asset_guid is nil");
    *out_resident =
        rt->app->isAssetResident(parsed.value(), static_cast<atlantis::runtime::AsyncAssetKind>(kind)) ? 1u : 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_asset_is_resident");
  }
}

int32_t atlantis_rt_poll_touches(AtlantisRuntime* rt, uint8_t consume_edges, AtlantisTouchSnapshot* out_touches) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_touches == nullptr || out_touches->struct_size != sizeof(AtlantisTouchSnapshot)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_touches is null or struct_size mismatch");
    }
    std::lock_guard<std::mutex> lock(rt->inputMutex);
    rt->input.pollTouches(consume_edges != 0u, *out_touches);
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_poll_touches");
  }
}

int32_t atlantis_rt_inject_touch(AtlantisRuntime* rt, int32_t touch_id, uint8_t phase, float x, float y,
                                 float pressure) {
  clearLastError();
  try {
    if (phase > static_cast<uint8_t>(ATLANTIS_TOUCH_CANCELLED) || !std::isfinite(x) || !std::isfinite(y) ||
        !std::isfinite(pressure)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid touch phase or non-finite touch coordinates");
    }
#ifdef __ANDROID__
    if (rt == nullptr) {
      atlantis::platform::android_detail::pushExternalPlatformEvent(atlantis::platform::TouchChanged{
          touch_id, static_cast<atlantis::platform::TouchPhase>(phase), x, y, pressure});
      return ATLANTIS_RESULT_OK;
    }
#endif
    if (rt == nullptr || !rt->app) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "null or destroyed AtlantisRuntime handle");
    }
    std::lock_guard<std::mutex> lock(rt->inputMutex);
    rt->input.recordTouch(touch_id, phase, x, y, pressure);
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_inject_touch");
  }
}

int32_t atlantis_rt_get_lifecycle_state(const AtlantisRuntime* rt, uint32_t* out_flags) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_flags == nullptr) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_flags is null");
    uint32_t flags = 0u;
    if (rt->paused.load(std::memory_order_acquire)) flags |= static_cast<uint32_t>(ATLANTIS_LIFECYCLE_PAUSED);
    if (rt->surfaceReady.load(std::memory_order_acquire)) flags |= static_cast<uint32_t>(ATLANTIS_LIFECYCLE_SURFACE_READY);
    *out_flags = flags;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_lifecycle_state");
  }
}

int32_t atlantis_rt_notify_lifecycle(AtlantisRuntime* rt, uint32_t event_kind) {
  clearLastError();
  try {
    if (event_kind > static_cast<uint32_t>(ATLANTIS_LIFECYCLE_EVENT_QUIT)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid lifecycle event_kind");
    }
#ifdef __ANDROID__
    if (rt == nullptr) {
      using namespace atlantis::platform;
      switch (static_cast<AtlantisLifecycleEventKind>(event_kind)) {
        case ATLANTIS_LIFECYCLE_EVENT_PAUSE:
          android_detail::pushExternalPlatformEvent(ApplicationPause{});
          break;
        case ATLANTIS_LIFECYCLE_EVENT_RESUME:
          android_detail::pushExternalPlatformEvent(ApplicationResume{});
          break;
        case ATLANTIS_LIFECYCLE_EVENT_FOCUS_LOST:
          android_detail::pushExternalPlatformEvent(FocusLost{});
          break;
        case ATLANTIS_LIFECYCLE_EVENT_FOCUS_GAINED:
          android_detail::pushExternalPlatformEvent(FocusGained{});
          break;
        case ATLANTIS_LIFECYCLE_EVENT_QUIT:
          android_detail::pushExternalPlatformEvent(Quit{});
          break;
      }
      return ATLANTIS_RESULT_OK;
    }
#endif
    if (rt == nullptr || !rt->app) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "null or destroyed AtlantisRuntime handle");
    }
    switch (static_cast<AtlantisLifecycleEventKind>(event_kind)) {
      case ATLANTIS_LIFECYCLE_EVENT_PAUSE:
        rt->paused.store(true, std::memory_order_release);
        {
          std::lock_guard<std::mutex> lock(rt->inputMutex);
          rt->input.onEvent(atlantis::platform::ApplicationPause{});
        }
        rt->app->setAudioPaused(true);
        break;
      case ATLANTIS_LIFECYCLE_EVENT_RESUME:
        rt->paused.store(false, std::memory_order_release);
        {
          std::lock_guard<std::mutex> lock(rt->inputMutex);
          rt->input.onEvent(atlantis::platform::ApplicationResume{});
        }
        rt->app->setAudioPaused(false);
        break;
      case ATLANTIS_LIFECYCLE_EVENT_FOCUS_LOST: {
        std::lock_guard<std::mutex> lock(rt->inputMutex);
        rt->input.onEvent(atlantis::platform::FocusLost{});
        break;
      }
      case ATLANTIS_LIFECYCLE_EVENT_FOCUS_GAINED: {
        std::lock_guard<std::mutex> lock(rt->inputMutex);
        rt->input.onEvent(atlantis::platform::FocusGained{});
        break;
      }
      case ATLANTIS_LIFECYCLE_EVENT_QUIT:
        rt->app->requestClose();
        break;
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_notify_lifecycle");
  }
}

int32_t atlantis_rt_android_attach_surface(void* jni_env, void* java_surface) {
  clearLastError();
#ifdef __ANDROID__
  if (jni_env == nullptr || java_surface == nullptr) {
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "jni_env and java_surface are required");
  }
  ANativeWindow* win = ANativeWindow_fromSurface(static_cast<JNIEnv*>(jni_env), static_cast<jobject>(java_surface));
  if (win == nullptr) {
    return failWith(ATLANTIS_RESULT_INIT_FAILED, "ANativeWindow_fromSurface returned null");
  }
  {
    auto& holder = androidWindowHolder();
    std::lock_guard<std::mutex> lock(holder.mutex);
    if (holder.window != nullptr) ANativeWindow_release(holder.window);
    holder.window = win;
  }
  atlantis::platform::android_detail::enableAndroidExternalHost();
  atlantis::platform::android_detail::pushExternalPlatformEvent(atlantis::platform::SurfaceCreated{
      atlantis::platform::NativeWindowHandle{atlantis::platform::PlatformKind::Android, win, nullptr}});
  return ATLANTIS_RESULT_OK;
#else
  (void)jni_env;
  (void)java_surface;
  return failWith(ATLANTIS_RESULT_REFUSED, "atlantis_rt_android_attach_surface is Android-only");
#endif
}

int32_t atlantis_rt_android_surface_changed(uint32_t width, uint32_t height) {
  clearLastError();
#ifdef __ANDROID__
  atlantis::platform::android_detail::pushExternalPlatformEvent(atlantis::platform::WindowResize{
      atlantis::platform::WindowExtent{width, height}, atlantis::platform::WindowExtent{width, height}});
  return ATLANTIS_RESULT_OK;
#else
  (void)width;
  (void)height;
  return failWith(ATLANTIS_RESULT_REFUSED, "atlantis_rt_android_surface_changed is Android-only");
#endif
}

int32_t atlantis_rt_android_detach_surface(void) {
  clearLastError();
#ifdef __ANDROID__
  atlantis::platform::android_detail::beginSurfaceDestroyedWait();
  atlantis::platform::android_detail::pushExternalPlatformEvent(atlantis::platform::SurfaceDestroyed{});
  (void)atlantis::platform::android_detail::waitSurfaceDestroyedAck(2000u);
  {
    auto& holder = androidWindowHolder();
    std::lock_guard<std::mutex> lock(holder.mutex);
    if (holder.window != nullptr) {
      ANativeWindow_release(holder.window);
      holder.window = nullptr;
    }
  }
  return ATLANTIS_RESULT_OK;
#else
  return failWith(ATLANTIS_RESULT_REFUSED, "atlantis_rt_android_detach_surface is Android-only");
#endif
}

int32_t atlantis_rt_ui_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                            const uint8_t* rgba_pixels, uint32_t byte_count, uint32_t filter,
                                            uint32_t* out_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (rgba_pixels == nullptr || out_handle == nullptr || byte_count == 0u)
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid UI texture upload argument");
    if (filter != ATLANTIS_UI_FILTER_LINEAR && filter != ATLANTIS_UI_FILTER_NEAREST)
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid UI texture filter");
    const auto handle = rt->app->registerUiTextureRgba8(
        width, height, std::span<const std::uint8_t>(rgba_pixels, byte_count), filter == ATLANTIS_UI_FILTER_NEAREST);
    if (!handle.has_value())
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "UI texture registration failed (bounds or capacity)");
    *out_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_ui_upload_texture_rgba8");
  }
}

int32_t atlantis_rt_ui_release_texture(AtlantisRuntime* rt, uint32_t handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (handle == 0u || !rt->app->releaseUiTexture(handle))
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "invalid or already released UI texture handle");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_ui_release_texture");
  }
}

int32_t atlantis_rt_ui_submit_batches(AtlantisRuntime* rt, const AtlantisUiBatchSubmission* submission) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (submission == nullptr) {
      static_cast<void>(rt->app->submitUiBatches({0u, 0u}, {}, {}, {}));
      return ATLANTIS_RESULT_OK;
    }
    if (submission->struct_size != sizeof(AtlantisUiBatchSubmission))
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisUiBatchSubmission struct_size mismatch");
    if (submission->batch_count == 0u) {
      static_cast<void>(rt->app->submitUiBatches({submission->display_width, submission->display_height}, {}, {}, {}));
      return ATLANTIS_RESULT_OK;
    }
    if (submission->vertices == nullptr || submission->indices == nullptr || submission->batches == nullptr)
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "null UI batch buffer pointer");

    static_assert(sizeof(AtlantisUiVertex) == sizeof(atlantis::renderer::UiVertex));
    static_assert(offsetof(AtlantisUiVertex, a) == offsetof(atlantis::renderer::UiVertex, a));
    const auto* verts = reinterpret_cast<const atlantis::renderer::UiVertex*>(submission->vertices);
    std::vector<atlantis::runtime::UiSubmittedBatch> batches;
    batches.reserve(submission->batch_count);
    for (uint32_t i = 0; i < submission->batch_count; ++i) {
      const AtlantisUiBatchCommand& src = submission->batches[i];
      if (src.blend_mode != ATLANTIS_UI_BLEND_ALPHA && src.blend_mode != ATLANTIS_UI_BLEND_PREMULTIPLIED)
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid UI batch blend mode");
      batches.push_back(atlantis::runtime::UiSubmittedBatch{
          .firstIndex = src.first_index,
          .indexCount = src.index_count,
          .textureHandle = src.texture_handle,
          .blendMode = src.blend_mode == ATLANTIS_UI_BLEND_PREMULTIPLIED
                           ? atlantis::renderer::UiBatchBlendMode::PremultipliedAlpha
                           : atlantis::renderer::UiBatchBlendMode::AlphaBlend,
          .clipX = src.clip_x,
          .clipY = src.clip_y,
          .clipWidth = src.clip_width,
          .clipHeight = src.clip_height,
      });
    }
    if (!rt->app->submitUiBatches(
            {submission->display_width, submission->display_height},
            std::span<const atlantis::renderer::UiVertex>(verts, submission->vertex_count),
            std::span<const std::uint32_t>(submission->indices, submission->index_count), batches)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid UI batch geometry, indices, or texture handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_ui_submit_batches");
  }
}

int32_t atlantis_rt_get_safe_area_insets(const AtlantisRuntime* rt, AtlantisSafeAreaInsets* out_insets) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  if (out_insets == nullptr || out_insets->struct_size != sizeof(AtlantisSafeAreaInsets))
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_insets null or struct_size mismatch");
  const atlantis::runtime::SafeAreaInsets s = rt->app->safeAreaInsets();
  out_insets->left = s.left;
  out_insets->top = s.top;
  out_insets->right = s.right;
  out_insets->bottom = s.bottom;
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_set_safe_area_insets_override(AtlantisRuntime* rt, uint8_t enabled,
                                                  const AtlantisSafeAreaInsets* insets) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  if (enabled == 0u) {
    rt->app->setSafeAreaInsetsOverride(std::nullopt);
    return ATLANTIS_RESULT_OK;
  }
  if (insets == nullptr || insets->struct_size != sizeof(AtlantisSafeAreaInsets))
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "insets null or struct_size mismatch");
  if (!std::isfinite(insets->left) || !std::isfinite(insets->top) || !std::isfinite(insets->right) ||
      !std::isfinite(insets->bottom) || insets->left < 0.0f || insets->top < 0.0f || insets->right < 0.0f ||
      insets->bottom < 0.0f) {
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "safe area insets must be finite and >= 0");
  }
  rt->app->setSafeAreaInsetsOverride(
      atlantis::runtime::SafeAreaInsets{insets->left, insets->top, insets->right, insets->bottom});
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_set_present_mode(AtlantisRuntime* rt, uint32_t present_mode) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    atlantis::rhi::PresentMode mode = atlantis::rhi::PresentMode::Fifo;
    switch (present_mode) {
      case ATLANTIS_PRESENT_MODE_FIFO: mode = atlantis::rhi::PresentMode::Fifo; break;
      case ATLANTIS_PRESENT_MODE_MAILBOX: mode = atlantis::rhi::PresentMode::Mailbox; break;
      case ATLANTIS_PRESENT_MODE_IMMEDIATE: mode = atlantis::rhi::PresentMode::Immediate; break;
      default:
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid AtlantisPresentMode value");
    }
    rt->app->setPreferredPresentMode(mode);
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_present_mode");
  }
}

int32_t atlantis_rt_set_gpu_timing_enabled(AtlantisRuntime* rt, uint8_t enabled) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  rt->app->setFrameGpuTimingEnabled(enabled != 0u);
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_get_render_stats(const AtlantisRuntime* rt, AtlantisRenderStats* out_stats) {
  clearLastError();
  if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
  static_assert(sizeof(AtlantisRenderStats) == 80u);
  if (out_stats == nullptr || out_stats->struct_size != sizeof(AtlantisRenderStats)) {
    return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_stats is null or struct_size mismatch");
  }
  const atlantis::runtime::RenderFrameStats stats = rt->app->lastRenderStats();
  uint32_t mode = ATLANTIS_PRESENT_MODE_FIFO;
  switch (stats.activePresentMode) {
    case atlantis::rhi::PresentMode::Mailbox: mode = ATLANTIS_PRESENT_MODE_MAILBOX; break;
    case atlantis::rhi::PresentMode::Immediate: mode = ATLANTIS_PRESENT_MODE_IMMEDIATE; break;
    case atlantis::rhi::PresentMode::Fifo:
    default: mode = ATLANTIS_PRESENT_MODE_FIFO; break;
  }
  out_stats->active_present_mode = mode;
  out_stats->frame_index = stats.frameIndex;
  out_stats->viewport_width = stats.viewportWidth;
  out_stats->viewport_height = stats.viewportHeight;
  out_stats->submitted_draw_items = stats.submittedDrawItems;
  out_stats->main_pass_draws = stats.mainPassDraws;
  out_stats->main_pass_culled = stats.mainPassCulled;
  out_stats->shadow_pass_draws = stats.shadowPassDraws;
  out_stats->shadow_pass_culled = stats.shadowPassCulled;
  out_stats->ui_batch_count = stats.uiBatchCount;
  out_stats->hud_command_count = stats.hudCommandCount;
  out_stats->active_directional_lights = stats.activeDirectionalLights;
  out_stats->active_point_lights = stats.activePointLights;
  out_stats->gpu_timing_supported = stats.gpuTimingSupported ? 1u : 0u;
  out_stats->gpu_timing_valid = stats.gpuTimingValid ? 1u : 0u;
  out_stats->reserved[0] = 0u;
  out_stats->reserved[1] = 0u;
  out_stats->cpu_frame_ms = stats.cpuFrameMs;
  out_stats->cpu_record_submit_ms = stats.cpuRecordSubmitMs;
  out_stats->present_wait_ms = stats.presentWaitMs;
  out_stats->gpu_frame_ms = stats.gpuFrameMs;
  return ATLANTIS_RESULT_OK;
}

int32_t atlantis_rt_capture_frame_png(AtlantisRuntime* rt, const char* path_utf8,
                                      uint32_t* out_width, uint32_t* out_height) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!isNonEmpty(path_utf8)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "path_utf8 is null or empty");
    }
    const std::string_view pathView(path_utf8);
    if (pathView.size() > 2048u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "path_utf8 exceeds 2048 bytes");
    }
    const std::filesystem::path target = utf8Path(pathView);
    if (target.empty() || target.filename().empty()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "path_utf8 must specify a file name");
    }
    if (target.has_parent_path()) {
      std::error_code ec;
      std::filesystem::create_directories(target.parent_path(), ec);
      if (ec) {
        return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "failed to create capture directory: " + ec.message());
      }
    }
    const auto captured = rt->app->captureImage(std::string(pathView));
    if (captured.isErr()) {
      if (captured.error() == atlantis::connection::ControlError::NotRendering) {
        return failWith(ATLANTIS_RESULT_REFUSED, "cannot capture frame before rendering has started");
      }
      return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "frame capture failed");
    }
    if (out_width != nullptr) *out_width = captured.value().width;
    if (out_height != nullptr) *out_height = captured.value().height;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_capture_frame_png");
  }
}

int32_t atlantis_rt_decal_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                               const uint8_t* rgba_pixels, uint32_t byte_count, uint32_t filter,
                                               uint32_t* out_handle) {
  return atlantis_rt_decal_upload_texture_rgba8_ex(rt, width, height, rgba_pixels, byte_count, filter,
                                                   ATLANTIS_DECAL_COLOR_SPACE_SRGB, out_handle);
}

int32_t atlantis_rt_decal_upload_texture_rgba8_ex(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                  const uint8_t* rgba_pixels, uint32_t byte_count, uint32_t filter,
                                                  uint32_t color_space, uint32_t* out_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (rgba_pixels == nullptr || out_handle == nullptr || byte_count == 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid decal texture upload argument");
    }
    if (filter != ATLANTIS_UI_FILTER_LINEAR && filter != ATLANTIS_UI_FILTER_NEAREST) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid decal texture filter");
    }
    if (color_space != ATLANTIS_DECAL_COLOR_SPACE_SRGB && color_space != ATLANTIS_DECAL_COLOR_SPACE_LINEAR) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid decal texture color_space");
    }
    const auto handle = rt->app->registerDecalTextureRgba8(
        width, height, std::span<const std::uint8_t>(rgba_pixels, byte_count), filter == ATLANTIS_UI_FILTER_NEAREST,
        color_space == ATLANTIS_DECAL_COLOR_SPACE_LINEAR);
    if (!handle.has_value()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "decal texture registration failed (bounds or capacity)");
    }
    *out_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_decal_upload_texture_rgba8_ex");
  }
}

int32_t atlantis_rt_set_pbr_decals(AtlantisRuntime* rt, const AtlantisPbrDecalV1* decals, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisPbrDecalV1) == 136u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearPbrDecals();
      return ATLANTIS_RESULT_OK;
    }
    if (decals == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "pbr decals pointer is null");
    }
    if (count > atlantis::runtime::DecalHost::kMaxDecals) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "pbr decal count exceeds limit");
    }
    std::vector<atlantis::runtime::DeferredPbrDecalCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisPbrDecalV1& src = decals[i];
      if (src.struct_size != sizeof(AtlantisPbrDecalV1)) {
        return failWith(ATLANTIS_RESULT_ABI_MISMATCH, "AtlantisPbrDecalV1 struct_size mismatch");
      }
      if (src.shape > static_cast<uint32_t>(ATLANTIS_DECAL_SHAPE_DASHED_STRIP)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid pbr decal shape");
      }
      converted.push_back(atlantis::runtime::DeferredPbrDecalCommand{
          .position = {src.position[0], src.position[1], src.position[2]},
          .eulerRadians = {src.euler_radians[0], src.euler_radians[1], src.euler_radians[2]},
          .halfExtents = {src.half_extents[0], src.half_extents[1], src.half_extents[2]},
          .baseColor = {src.base_color[0], src.base_color[1], src.base_color[2], src.base_color[3]},
          .shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]},
          .normalFadeMin = src.normal_fade_min,
          .verticalFade = src.vertical_fade,
          .uvScale = {src.uv_scale[0], src.uv_scale[1]},
          .roughness = src.roughness,
          .metallic = src.metallic,
          .aoStrength = src.ao_strength,
          .normalStrength = src.normal_strength,
          .albedoWeight = src.albedo_weight,
          .normalWeight = src.normal_weight,
          .pbrWeight = src.pbr_weight,
          .shape = static_cast<atlantis::renderer::DecalShape>(src.shape),
          .receiverMask = src.receiver_mask,
          .albedoTextureHandle = src.albedo_texture,
          .normalTextureHandle = src.normal_texture,
          .armTextureHandle = src.arm_texture,
          .sortOrder = src.sort_order,
      });
    }
    if (!rt->app->setPbrDecals(converted)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "pbr decal contains invalid range, non-finite field, receiver mask, or texture handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_pbr_decals");
  }
}

int32_t atlantis_rt_decal_release_texture(AtlantisRuntime* rt, uint32_t handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (handle == 0u || !rt->app->releaseDecalTexture(handle)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "invalid or already released decal texture handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_decal_release_texture");
  }
}

int32_t atlantis_rt_set_projected_decals(AtlantisRuntime* rt, const AtlantisProjectedDecal* decals, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisProjectedDecal) == 100u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearProjectedDecals();
      return ATLANTIS_RESULT_OK;
    }
    if (decals == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "decals pointer is null");
    }
    if (count > atlantis::runtime::DecalHost::kMaxDecals) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "projected decal count exceeds limit");
    }
    std::vector<atlantis::runtime::ProjectedDecalCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisProjectedDecal& src = decals[i];
      if (src.struct_size != sizeof(AtlantisProjectedDecal)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisProjectedDecal struct_size mismatch");
      }
      if (src.shape > static_cast<uint32_t>(ATLANTIS_DECAL_SHAPE_DASHED_STRIP) ||
          src.blend_mode > static_cast<uint32_t>(ATLANTIS_DECAL_BLEND_ADDITIVE)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid decal shape or blend mode");
      }
      converted.push_back(atlantis::runtime::ProjectedDecalCommand{
          .position = {src.position[0], src.position[1], src.position[2]},
          .eulerRadians = {src.euler_radians[0], src.euler_radians[1], src.euler_radians[2]},
          .halfExtents = {src.half_extents[0], src.half_extents[1], src.half_extents[2]},
          .color = {src.color[0], src.color[1], src.color[2], src.color[3]},
          .shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]},
          .normalFadeMin = src.normal_fade_min,
          .verticalFade = src.vertical_fade,
          .uvScale = {src.uv_scale[0], src.uv_scale[1]},
          .shape = static_cast<atlantis::renderer::DecalShape>(src.shape),
          .blendMode = static_cast<atlantis::renderer::DecalBlendMode>(src.blend_mode),
          .textureHandle = src.texture_handle,
          .sortOrder = src.sort_order,
      });
    }
    if (!rt->app->setProjectedDecals(converted)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "projected decal contains non-finite field, non-positive extents, bad alpha, or invalid texture");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_projected_decals");
  }
}

int32_t atlantis_rt_submit_animation_poses(AtlantisRuntime* rt, const AtlantisAnimationPoseCommand* commands,
                                           uint32_t count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands is null with non-zero count");
    }
    rt->animPoseBatchScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisAnimationPoseCommand& src = commands[i];
      if (src.struct_size != sizeof(AtlantisAnimationPoseCommand)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAnimationPoseCommand struct_size mismatch");
      }
      if (src.sample_count > ATLANTIS_ANIM_POSE_MAX_SAMPLES) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "sample_count exceeds ATLANTIS_ANIM_POSE_MAX_SAMPLES (4)");
      }
      auto entity = parseGuidArg(&src.entity);
      if (entity.isErr()) return entity.error();
      atlantis::runtime::AnimationPoseCommand dst{};
      dst.entity = entity.value();
      dst.sampleCount = src.sample_count;
      dst.forceDynamicPath = (src.flags & ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC) != 0u;
      for (uint32_t s = 0; s < src.sample_count; ++s) {
        const AtlantisAnimationPoseSample& smp = src.samples[s];
        if (!std::isfinite(smp.time_seconds) || smp.time_seconds < 0.0f ||
            !std::isfinite(smp.weight) || smp.weight < 0.0f) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "pose sample has invalid time_seconds or weight");
        }
        dst.samples[s] = atlantis::runtime::AnimationPoseSample{
            .clipIndex = smp.clip_index,
            .timeSeconds = smp.time_seconds,
            .weight = smp.weight,
            .looping = (smp.flags & ATLANTIS_ANIM_POSE_SAMPLE_LOOP) != 0u,
        };
      }
      rt->animPoseBatchScratch[i] = dst;
    }
    if (!rt->app->submitAnimationPoses(rt->animPoseBatchScratch)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity or animation clip invalid in pose batch");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_submit_animation_poses");
  }
}

int32_t atlantis_rt_set_water_surfaces(AtlantisRuntime* rt, const AtlantisWaterSurface* surfaces, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisWaterSurface) == 152u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearWaterSurfaces();
      return ATLANTIS_RESULT_OK;
    }
    if (surfaces == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surfaces pointer is null");
    }
    if (count > atlantis::runtime::WaterHost::kMaxWaterSurfaces) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surface count exceeds limit");
    }
    std::vector<atlantis::runtime::WaterSurfaceCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisWaterSurface& src = surfaces[i];
      if (src.struct_size != sizeof(AtlantisWaterSurface)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisWaterSurface struct_size mismatch");
      }
      converted.push_back(atlantis::runtime::WaterSurfaceCommand{
          .position = {src.position[0], src.position[1], src.position[2]},
          .eulerRadians = {src.euler_radians[0], src.euler_radians[1], src.euler_radians[2]},
          .halfExtents = {src.half_extents[0], src.half_extents[1]},
          .shallowColor = {src.shallow_color[0], src.shallow_color[1], src.shallow_color[2]},
          .shallowDepthMeters = src.shallow_depth_meters,
          .deepColor = {src.deep_color[0], src.deep_color[1], src.deep_color[2]},
          .maxOpacity = src.max_opacity,
          .foamColor = {src.foam_color[0], src.foam_color[1], src.foam_color[2]},
          .foamIntensity = src.foam_intensity,
          .depthAbsorption = src.depth_absorption,
          .foamDepthMeters = src.foam_depth_meters,
          .foamScale = src.foam_scale,
          .shoreWashSpeed = src.shore_wash_speed,
          .waveScale = src.wave_scale,
          .waveStrength = src.wave_strength,
          .waveSpeed = src.wave_speed,
          .vertexWaveAmplitude = src.vertex_wave_amplitude,
          .flowDirection = {src.flow_direction[0], src.flow_direction[1]},
          .refractionStrength = src.refraction_strength,
          .fresnelBias = src.fresnel_bias,
          .roughness = src.roughness,
          .sunSpecularStrength = src.sun_specular_strength,
          .timeSeconds = src.time_seconds,
          .edgeFadeDepth = src.edge_fade_depth,
          .sortOrder = src.sort_order,
      });
    }
    if (!rt->app->setWaterSurfaces(converted)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "water surface contains non-finite field, non-positive extents, or out-of-range optical parameter");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_water_surfaces");
  }
}

int32_t atlantis_rt_get_animation_joint_info(const AtlantisRuntime* rt, const AtlantisGuid* guid, uint32_t joint_index,
                                             AtlantisAnimationJointInfo* out_info) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisAnimationJointInfo) == 140u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_info == nullptr || out_info->struct_size != sizeof(AtlantisAnimationJointInfo)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_info is null or struct_size mismatch");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto info = rt->app->animationJointInfo(entity.value(), joint_index);
    if (!info.has_value()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity or joint index not found");
    std::memset(out_info->name, 0, sizeof(out_info->name));
    const std::size_t copyLen = std::min(info->name.size(), sizeof(out_info->name) - 1u);
    if (copyLen > 0u) std::memcpy(out_info->name, info->name.data(), copyLen);
    out_info->parent_index = info->parentIndex;
    out_info->reserved = 0u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_animation_joint_info");
  }
}

int32_t atlantis_rt_set_animation_bone_mask(AtlantisRuntime* rt, uint32_t mask_id, const float* joint_weights,
                                            uint32_t joint_count) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (mask_id == 0u) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "mask_id must be non-zero");
    if (joint_count > 0u && joint_weights == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "joint_weights is null with non-zero joint_count");
    }
    std::span<const float> weights =
        (joint_count > 0u) ? std::span<const float>(joint_weights, joint_count) : std::span<const float>{};
    if (!rt->app->setAnimationBoneMask(mask_id, weights)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid bone mask count or non-finite weight");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_animation_bone_mask");
  }
}

int32_t atlantis_rt_submit_animation_layered_poses(AtlantisRuntime* rt,
                                                   const AtlantisAnimationLayeredPoseCommand* commands,
                                                   uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisAnimationLayeredPoseCommand) == 144u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands is null with non-zero count");
    }
    rt->animLayeredPoseScratch.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisAnimationLayeredPoseCommand& src = commands[i];
      if (src.struct_size != sizeof(AtlantisAnimationLayeredPoseCommand)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAnimationLayeredPoseCommand struct_size mismatch");
      }
      if (src.base_sample_count > ATLANTIS_ANIM_POSE_MAX_SAMPLES ||
          src.overlay_sample_count > ATLANTIS_ANIM_OVERLAY_MAX_SAMPLES ||
          src.overlay_mode != ATLANTIS_ANIM_OVERLAY_MODE_OVERRIDE ||
          !std::isfinite(src.overlay_weight) || src.overlay_weight < 0.0f || src.overlay_weight > 1.0f) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "layered pose command has invalid counts, mode, or weight");
      }
      auto entity = parseGuidArg(&src.entity);
      if (entity.isErr()) return entity.error();
      atlantis::runtime::AnimationLayeredPoseCommand dst{};
      dst.entity = entity.value();
      dst.baseSampleCount = src.base_sample_count;
      dst.forceDynamicPath = (src.flags & ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC) != 0u;
      for (uint32_t s = 0; s < src.base_sample_count; ++s) {
        const AtlantisAnimationPoseSample& smp = src.base_samples[s];
        if (!std::isfinite(smp.time_seconds) || smp.time_seconds < 0.0f ||
            !std::isfinite(smp.weight) || smp.weight < 0.0f) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base pose sample has invalid time_seconds or weight");
        }
        dst.baseSamples[s] = atlantis::runtime::AnimationPoseSample{
            .clipIndex = smp.clip_index,
            .timeSeconds = smp.time_seconds,
            .weight = smp.weight,
            .looping = (smp.flags & ATLANTIS_ANIM_POSE_SAMPLE_LOOP) != 0u,
        };
      }
      dst.overlaySampleCount = src.overlay_sample_count;
      dst.overlayMaskId = src.overlay_mask_id;
      dst.overlayWeight = src.overlay_weight;
      for (uint32_t s = 0; s < src.overlay_sample_count; ++s) {
        const AtlantisAnimationPoseSample& smp = src.overlay_samples[s];
        if (!std::isfinite(smp.time_seconds) || smp.time_seconds < 0.0f ||
            !std::isfinite(smp.weight) || smp.weight < 0.0f) {
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "overlay pose sample has invalid time_seconds or weight");
        }
        dst.overlaySamples[s] = atlantis::runtime::AnimationPoseSample{
            .clipIndex = smp.clip_index,
            .timeSeconds = smp.time_seconds,
            .weight = smp.weight,
            .looping = (smp.flags & ATLANTIS_ANIM_POSE_SAMPLE_LOOP) != 0u,
        };
      }
      rt->animLayeredPoseScratch[i] = dst;
    }
    if (!rt->app->submitAnimationLayeredPoses(rt->animLayeredPoseScratch)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity, clip, or bone mask invalid in layered pose batch");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_submit_animation_layered_poses");
  }
}

int32_t atlantis_rt_set_animation_socket(AtlantisRuntime* rt, const AtlantisAnimationSocketDesc* desc) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisAnimationSocketDesc) == 128u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisAnimationSocketDesc)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "desc is null or struct_size mismatch");
    }
    auto entity = parseGuidArg(&desc->entity);
    if (entity.isErr()) return entity.error();
    std::size_t nameLen = 0;
    while (nameLen < sizeof(desc->socket_name) && desc->socket_name[nameLen] != '\0') ++nameLen;
    if (nameLen == 0u) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "socket_name is empty");
    atlantis::runtime::AnimationSocketDesc native{};
    native.entity = entity.value();
    native.socketName.assign(desc->socket_name, nameLen);
    native.jointIndex = desc->joint_index;
    native.localOffset.translation = {desc->local_position[0], desc->local_position[1], desc->local_position[2]};
    native.localOffset.rotation = {desc->local_rotation_xyzw[0], desc->local_rotation_xyzw[1],
                                   desc->local_rotation_xyzw[2], desc->local_rotation_xyzw[3]};
    native.localOffset.scale = {desc->local_scale[0], desc->local_scale[1], desc->local_scale[2]};
    if (!rt->app->setAnimationSocket(native)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity, skin, joint index, or socket offset invalid");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_animation_socket");
  }
}

int32_t atlantis_rt_remove_animation_socket(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                            const char* socket_name_utf8) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!isNonEmpty(socket_name_utf8)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "socket_name_utf8 is null or empty");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    return rt->app->removeAnimationSocket(entity.value(), socket_name_utf8)
               ? ATLANTIS_RESULT_OK
               : failWith(ATLANTIS_RESULT_NOT_FOUND, "socket not found");
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_remove_animation_socket");
  }
}

int32_t atlantis_rt_get_animation_socket_pose(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                              const char* socket_name_utf8, AtlantisAnimationSocketPose* out_pose) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisAnimationSocketPose) == 112u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!isNonEmpty(socket_name_utf8) || out_pose == nullptr ||
        out_pose->struct_size != sizeof(AtlantisAnimationSocketPose)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid socket_name_utf8 or out_pose struct_size");
    }
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    const auto pose = rt->app->animationSocketPose(entity.value(), socket_name_utf8);
    if (!pose.has_value() || !pose->valid) {
      out_pose->valid = 0u;
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "socket pose unavailable");
    }
    out_pose->transform.struct_size = sizeof(AtlantisTransform);
    out_pose->transform.position[0] = pose->transform.localPosition.x;
    out_pose->transform.position[1] = pose->transform.localPosition.y;
    out_pose->transform.position[2] = pose->transform.localPosition.z;
    out_pose->transform.euler_radians[0] = pose->transform.localEulerAnglesRadians.x;
    out_pose->transform.euler_radians[1] = pose->transform.localEulerAnglesRadians.y;
    out_pose->transform.euler_radians[2] = pose->transform.localEulerAnglesRadians.z;
    out_pose->transform.scale[0] = pose->transform.localScale.x;
    out_pose->transform.scale[1] = pose->transform.localScale.y;
    out_pose->transform.scale[2] = pose->transform.localScale.z;
    std::memcpy(out_pose->world_matrix, pose->worldMatrix.data(), sizeof(out_pose->world_matrix));
    out_pose->valid = 1u;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_animation_socket_pose");
  }
}

int32_t atlantis_rt_attach_entity_to_socket(AtlantisRuntime* rt, const AtlantisGuid* host_guid,
                                            const char* socket_name_utf8, const AtlantisGuid* attached_guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    auto attached = parseGuidArg(attached_guid);
    if (attached.isErr()) return attached.error();
    atlantis::asset_system::EntityGuid host{};
    std::string_view sockName;
    if (host_guid != nullptr && isNonEmpty(socket_name_utf8)) {
      auto parsedHost = parseGuidArg(host_guid);
      if (parsedHost.isErr()) return parsedHost.error();
      host = parsedHost.value();
      sockName = socket_name_utf8;
    }
    return rt->app->attachEntityToAnimationSocket(host, sockName, attached.value())
               ? ATLANTIS_RESULT_OK
               : failWith(ATLANTIS_RESULT_NOT_FOUND, "host socket or attached entity not found");
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_attach_entity_to_socket");
  }
}

int32_t atlantis_rt_lod_register_mesh_group(AtlantisRuntime* rt, const AtlantisMeshLodGroupDesc* desc) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisMeshLodGroupDesc) == 120u);
    static_assert(sizeof(AtlantisLodStats) == 36u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisMeshLodGroupDesc)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisMeshLodGroupDesc is null or struct_size mismatch");
    }
    if (desc->level_count == 0u || desc->level_count > ATLANTIS_LOD_MAX_LEVELS) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "level_count must be in [1..4]");
    }
    auto baseGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(desc->base_mesh_guid));
    if (baseGuid.isErr()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is nil");
    }

    atlantis::runtime::MeshLodGroupRegistration reg{};
    reg.baseMeshGuid = baseGuid.value();
    reg.levelCount = desc->level_count;
    reg.shadowLodBias = desc->shadow_lod_bias;
    reg.hysteresis = desc->hysteresis;
    reg.cullScreenHeight = desc->cull_screen_height;
    reg.boundingRadiusOverride = desc->bounding_radius_override;
    for (uint32_t i = 0; i < desc->level_count; ++i) {
      auto lvlGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(desc->level_mesh_guids[i]));
      if (lvlGuid.isErr()) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "level_mesh_guids entry is nil");
      }
      reg.levelMeshGuids[i] = lvlGuid.value();
      reg.minScreenHeights[i] = desc->min_screen_heights[i];
    }

    const auto res = rt->app->registerMeshLodGroup(reg);
    if (res.isErr()) {
      return mapLifecycleError(res.error(), "registerMeshLodGroup failed");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_lod_register_mesh_group");
  }
}

int32_t atlantis_rt_lod_unregister_mesh_group(AtlantisRuntime* rt, const AtlantisGuid* base_mesh_guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (base_mesh_guid == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is null");
    }
    auto baseGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*base_mesh_guid));
    if (baseGuid.isErr()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is nil");
    }
    if (!rt->app->unregisterMeshLodGroup(baseGuid.value())) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "mesh LOD group not registered");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_lod_unregister_mesh_group");
  }
}

int32_t atlantis_rt_lod_set_global_bias(AtlantisRuntime* rt, float lod_bias, int32_t forced_lod) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!rt->app->setGlobalLodBias(lod_bias, forced_lod)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid lod_bias or forced_lod");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_lod_set_global_bias");
  }
}

int32_t atlantis_rt_lod_get_stats(const AtlantisRuntime* rt, AtlantisLodStats* out_stats) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_stats == nullptr || out_stats->struct_size != sizeof(AtlantisLodStats)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_stats is null or struct_size mismatch");
    }
    const atlantis::runtime::RuntimeLodStats st = rt->app->lodStats();
    out_stats->registered_groups = st.registeredGroups;
    for (uint32_t i = 0; i < ATLANTIS_LOD_MAX_LEVELS; ++i) {
      out_stats->primary_lod_counts[i] = st.primaryLodCounts[i];
    }
    out_stats->primary_lod_culled = st.primaryLodCulled;
    out_stats->global_lod_bias = st.globalLodBias;
    out_stats->forced_lod = st.forcedLod;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_lod_get_stats");
  }
}

int32_t atlantis_rt_vfx_register_program_avfx(AtlantisRuntime* rt, const uint8_t* avfx_bytes, uint32_t byte_count,
                                              uint32_t* out_program_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (avfx_bytes == nullptr || byte_count == 0u || out_program_handle == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid VFX program registration argument");
    }
    const auto span = std::span<const std::byte>(reinterpret_cast<const std::byte*>(avfx_bytes), byte_count);
    const auto handle = rt->app->registerVfxProgramAvfx(span);
    if (!handle.has_value()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "failed to decode or register .avfx program");
    }
    *out_program_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_register_program_avfx");
  }
}

int32_t atlantis_rt_vfx_register_program_asset(AtlantisRuntime* rt, const AtlantisGuid* vfx_asset_guid,
                                               uint32_t* out_program_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (vfx_asset_guid == nullptr || out_program_handle == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "vfx_asset_guid and out_program_handle are required");
    }
    auto parsed = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*vfx_asset_guid));
    if (parsed.isErr()) return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "vfx_asset_guid is nil");
    const auto handle = rt->app->registerVfxProgramAsset(parsed.value());
    if (!handle.has_value()) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "failed to load or register catalog VFX asset");
    }
    *out_program_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_register_program_asset");
  }
}

int32_t atlantis_rt_vfx_release_program(AtlantisRuntime* rt, uint32_t program_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (program_handle == 0u || !rt->app->releaseVfxProgram(program_handle)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "invalid or already released VFX program handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_release_program");
  }
}

int32_t atlantis_rt_vfx_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                             const uint8_t* rgba_pixels, uint32_t byte_count, uint32_t filter,
                                             uint32_t* out_texture_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (rgba_pixels == nullptr || out_texture_handle == nullptr || byte_count == 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid VFX texture upload argument");
    }
    if (filter != ATLANTIS_UI_FILTER_LINEAR && filter != ATLANTIS_UI_FILTER_NEAREST) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid VFX texture filter");
    }
    const auto handle = rt->app->registerVfxTextureRgba8(
        width, height, std::span<const std::uint8_t>(rgba_pixels, byte_count), filter == ATLANTIS_UI_FILTER_NEAREST);
    if (!handle.has_value()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "VFX texture registration failed (bounds or capacity)");
    }
    *out_texture_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_upload_texture_rgba8");
  }
}

int32_t atlantis_rt_vfx_release_texture(AtlantisRuntime* rt, uint32_t texture_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (texture_handle == 0u || !rt->app->releaseVfxTexture(texture_handle)) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "invalid or already released VFX texture handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_release_texture");
  }
}

int32_t atlantis_rt_vfx_submit_commands(AtlantisRuntime* rt, const AtlantisVfxCommand* commands, uint32_t count,
                                        AtlantisVfxCommandResult* out_results) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisVfxCommand) == 128u);
    static_assert(sizeof(AtlantisVfxCommandResult) == 16u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "commands pointer is null");
    }
    if (count > 4096u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "VFX command batch exceeds 4096 limit");
    }

    auto& vfx = rt->app->vfxHost();
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisVfxCommand& c = commands[i];
      AtlantisVfxCommandResult res{0u, ATLANTIS_RESULT_OK, 0u};
      if (c.struct_size != sizeof(AtlantisVfxCommand)) {
        res.result = ATLANTIS_RESULT_INVALID_ARGUMENT;
        if (out_results != nullptr) out_results[i] = res;
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisVfxCommand struct_size mismatch");
      }

      const auto paramName = [&]() -> std::string_view {
        std::size_t len = 0u;
        while (len < sizeof(c.param_id) && c.param_id[len] != '\0') ++len;
        return std::string_view(c.param_id, len);
      };

      switch (static_cast<AtlantisVfxCommandKind>(c.kind)) {
        case ATLANTIS_VFX_CMD_PLAY_ONESHOT:
        case ATLANTIS_VFX_CMD_PLAY_LOOPING: {
          const atlantis::runtime::VfxTransform tr{
              .position = {c.position[0], c.position[1], c.position[2]},
              .normal = {c.normal[0], c.normal[1], c.normal[2]},
              .scale = c.scale > 0.0f ? c.scale : 1.0f,
          };
          const bool looping = c.kind == static_cast<uint32_t>(ATLANTIS_VFX_CMD_PLAY_LOOPING);
          const auto h = looping ? vfx.playLooping(c.program_handle, tr, c.seed, c.use_seed_override != 0u)
                                 : vfx.playOneShot(c.program_handle, tr, c.seed, c.use_seed_override != 0u);
          if (h.has_value()) {
            res.instance_handle = *h;
            res.result = ATLANTIS_RESULT_OK;
          } else {
            res.result = ATLANTIS_RESULT_REFUSED;
          }
          break;
        }
        case ATLANTIS_VFX_CMD_STOP: {
          const auto mode = c.stop_mode == static_cast<uint8_t>(ATLANTIS_VFX_STOP_KILL)
                                ? atlantis::runtime::VfxStopMode::Kill
                                : atlantis::runtime::VfxStopMode::Drain;
          res.instance_handle = c.instance_handle;
          if (mode == atlantis::runtime::VfxStopMode::Kill) {
            static_cast<void>(rt->app->detachVfxFromEntity(c.instance_handle));
          }
          res.result = vfx.stop(c.instance_handle, mode) ? ATLANTIS_RESULT_OK : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        case ATLANTIS_VFX_CMD_SET_TRANSFORM: {
          const atlantis::runtime::VfxTransform tr{
              .position = {c.position[0], c.position[1], c.position[2]},
              .normal = {c.normal[0], c.normal[1], c.normal[2]},
              .scale = c.scale > 0.0f ? c.scale : 1.0f,
          };
          res.instance_handle = c.instance_handle;
          res.result = vfx.setTransform(c.instance_handle, tr) ? ATLANTIS_RESULT_OK : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        case ATLANTIS_VFX_CMD_SET_FLOAT_PARAM: {
          res.instance_handle = c.instance_handle;
          res.result = vfx.setFloatParam(c.instance_handle, paramName(), c.param_values[0]) ? ATLANTIS_RESULT_OK
                                                                                            : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        case ATLANTIS_VFX_CMD_SET_COLOR_PARAM: {
          res.instance_handle = c.instance_handle;
          res.result =
              vfx.setColorParam(c.instance_handle, paramName(),
                                {c.param_values[0], c.param_values[1], c.param_values[2]})
                  ? ATLANTIS_RESULT_OK
                  : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        case ATLANTIS_VFX_CMD_STEP_TICKS: {
          rt->app->syncAttachedVfxInstances();
          vfx.stepExactTicks(c.step_ticks);
          res.result = ATLANTIS_RESULT_OK;
          break;
        }
        case ATLANTIS_VFX_CMD_STEP_SECONDS: {
          rt->app->syncAttachedVfxInstances();
          static_cast<void>(vfx.stepFixedSeconds(static_cast<double>(c.step_seconds)));
          res.result = ATLANTIS_RESULT_OK;
          break;
        }
        case ATLANTIS_VFX_CMD_CLEAR_ALL: {
          rt->app->clearVfxEntityAttachments();
          vfx.clearInstances();
          res.result = ATLANTIS_RESULT_OK;
          break;
        }
        case ATLANTIS_VFX_CMD_ATTACH_ENTITY: {
          atlantis::asset_system::GuidBytes guidBytes{};
          for (std::size_t b = 0u; b < 16u; ++b) {
            guidBytes[b] = static_cast<std::byte>(static_cast<uint8_t>(c.param_id[b]));
          }
          const atlantis::asset_system::EntityGuid entityGuid{guidBytes};
          const float scale = c.scale > 0.0f ? c.scale : 1.0f;
          res.instance_handle = c.instance_handle;
          res.result = rt->app->attachVfxToEntity(
                           c.instance_handle, entityGuid, {c.position[0], c.position[1], c.position[2]}, scale,
                           c.use_seed_override != 0u, c.stop_mode != 0u)
                           ? ATLANTIS_RESULT_OK
                           : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        case ATLANTIS_VFX_CMD_DETACH_ENTITY: {
          res.instance_handle = c.instance_handle;
          res.result = rt->app->detachVfxFromEntity(c.instance_handle) ? ATLANTIS_RESULT_OK : ATLANTIS_RESULT_NOT_FOUND;
          break;
        }
        default: {
          res.result = ATLANTIS_RESULT_INVALID_ARGUMENT;
          if (out_results != nullptr) out_results[i] = res;
          return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "unknown AtlantisVfxCommandKind");
        }
      }

      if (out_results != nullptr) out_results[i] = res;
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_submit_commands");
  }
}

int32_t atlantis_rt_vfx_get_stats(const AtlantisRuntime* rt, AtlantisVfxStats* out_stats) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisVfxStats) == 64u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_stats == nullptr || out_stats->struct_size != sizeof(AtlantisVfxStats)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_stats is null or struct_size mismatch");
    }
    const auto st = rt->app->vfxHost().stats();
    out_stats->active_instances = st.activeInstances;
    out_stats->active_emitters = st.activeEmitters;
    out_stats->live_particles = st.liveParticles;
    out_stats->visible_particles = st.visibleParticles;
    out_stats->culled_particles = st.culledParticles;
    out_stats->peak_live_particles = st.peakLiveParticles;
    out_stats->last_blend_runs = st.lastBlendRuns;
    out_stats->last_additive_batches = st.lastAdditiveBatches;
    out_stats->uploaded_bytes = st.uploadedBytes;
    out_stats->spawn_rejected = st.spawnRejected;
    out_stats->total_ticks_stepped = st.totalTicksStepped;
    out_stats->cumulative_particle_ticks = st.cumulativeParticleTicks;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_vfx_get_stats");
  }
}

int32_t atlantis_rt_set_dynamic_lights(AtlantisRuntime* rt, const AtlantisDynamicLight* lights, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisDynamicLight) == 64u);
    static_assert(sizeof(AtlantisAtmosphereOverride) == 64u);
    static_assert(sizeof(AtlantisGlobalWind) == 36u);
    static_assert(sizeof(AtlantisMeshWindProfile) == 32u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearDynamicLights();
      return ATLANTIS_RESULT_OK;
    }
    if (lights == nullptr || count > ATLANTIS_DYNAMIC_LIGHT_MAX_COUNT) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "lights is null or count exceeds ATLANTIS_DYNAMIC_LIGHT_MAX_COUNT");
    }
    std::array<atlantis::runtime::DynamicLightCommand, ATLANTIS_DYNAMIC_LIGHT_MAX_COUNT> commands{};
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisDynamicLight& src = lights[i];
      if (src.struct_size != sizeof(AtlantisDynamicLight)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisDynamicLight struct_size mismatch");
      }
      if (src.kind != ATLANTIS_DYNAMIC_LIGHT_POINT && src.kind != ATLANTIS_DYNAMIC_LIGHT_SPOT) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid AtlantisDynamicLight kind");
      }
      auto& dst = commands[i];
      dst.kind = src.kind == ATLANTIS_DYNAMIC_LIGHT_SPOT ? atlantis::runtime::DynamicLightKind::Spot
                                                         : atlantis::runtime::DynamicLightKind::Point;
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.range = src.range;
      dst.color = {src.color[0], src.color[1], src.color[2]};
      dst.intensity = src.intensity;
      dst.direction = {src.direction[0], src.direction[1], src.direction[2]};
      dst.innerConeRadians = src.inner_cone_radians;
      dst.outerConeRadians = src.outer_cone_radians;
      dst.priority = src.priority;
    }
    if (!rt->app->setDynamicLights(std::span<const atlantis::runtime::DynamicLightCommand>(commands.data(), count))) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid dynamic light parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_dynamic_lights");
  }
}

int32_t atlantis_rt_set_atmosphere_override(AtlantisRuntime* rt, const AtlantisAtmosphereOverride* override_desc) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (override_desc == nullptr) {
      rt->app->clearAtmosphereOverride();
      return ATLANTIS_RESULT_OK;
    }
    if (override_desc->struct_size != sizeof(AtlantisAtmosphereOverride)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAtmosphereOverride struct_size mismatch");
    }
    atlantis::runtime::AtmosphereOverrideCommand cmd{};
    cmd.overrideSunColorIntensity = override_desc->override_sun_color_intensity != 0u;
    cmd.sunColor = {override_desc->sun_color[0], override_desc->sun_color[1], override_desc->sun_color[2]};
    cmd.sunIntensity = override_desc->sun_intensity;
    cmd.overrideSunDirection = override_desc->override_sun_direction != 0u;
    cmd.sunDirection = {override_desc->sun_direction[0], override_desc->sun_direction[1],
                        override_desc->sun_direction[2]};
    cmd.overrideFog = override_desc->override_fog != 0u;
    cmd.fogColor = {override_desc->fog_color[0], override_desc->fog_color[1], override_desc->fog_color[2]};
    cmd.fogDensity = override_desc->fog_density;
    cmd.fogHeight = override_desc->fog_height;
    cmd.fogHeightFalloff = override_desc->fog_height_falloff;
    cmd.fogMaxOpacity = override_desc->fog_max_opacity;
    if (!rt->app->setAtmosphereOverride(cmd)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid atmosphere override parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_atmosphere_override");
  }
}

int32_t atlantis_rt_wind_set_global(AtlantisRuntime* rt, const AtlantisGlobalWind* wind) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (wind == nullptr || wind->struct_size != sizeof(AtlantisGlobalWind)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisGlobalWind is null or struct_size mismatch");
    }
    atlantis::runtime::GlobalWindState state{};
    state.directionXZ = {wind->direction_xz[0], wind->direction_xz[1]};
    state.strength = wind->strength;
    state.timeSeconds = wind->time_seconds;
    state.gustFrequency = wind->gust_frequency;
    state.gustSpatialScale = wind->gust_spatial_scale;
    state.flutterStrength = wind->flutter_strength;
    state.heightScale = wind->height_scale;
    if (!rt->app->setGlobalWind(state)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid global wind parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_wind_set_global");
  }
}

int32_t atlantis_rt_wind_register_mesh_profile(AtlantisRuntime* rt, const AtlantisMeshWindProfile* profile) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (profile == nullptr || profile->struct_size != sizeof(AtlantisMeshWindProfile)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisMeshWindProfile is null or struct_size mismatch");
    }
    auto baseGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(profile->base_mesh_guid));
    if (baseGuid.isErr()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is nil");
    }
    atlantis::runtime::MeshWindProfile reg{};
    reg.baseMeshGuid = baseGuid.value();
    reg.amplitude = profile->amplitude;
    reg.heightAnchor = profile->height_anchor;
    reg.frequencyScale = profile->frequency_scale;
    if (!rt->app->registerMeshWindProfile(reg)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid mesh wind profile parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_wind_register_mesh_profile");
  }
}

int32_t atlantis_rt_wind_unregister_mesh_profile(AtlantisRuntime* rt, const AtlantisGuid* base_mesh_guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (base_mesh_guid == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is null");
    }
    auto baseGuid = atlantis::asset_system::assetGuidFromBytes(toGuidBytes(*base_mesh_guid));
    if (baseGuid.isErr()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "base_mesh_guid is nil");
    }
    if (!rt->app->unregisterMeshWindProfile(baseGuid.value())) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "mesh wind profile not registered");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_wind_unregister_mesh_profile");
  }
}

int32_t atlantis_rt_animation_get_clip_identity(const AtlantisRuntime* rt, const AtlantisGuid* entity,
                                                uint32_t clip_index, char* out_clip_id, uint32_t clip_id_cap,
                                                char* out_source_guid, uint32_t source_guid_cap) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if ((out_clip_id != nullptr && clip_id_cap == 0u) || (out_source_guid != nullptr && source_guid_cap == 0u)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "non-null output buffer requires positive capacity");
    }
    auto entityGuid = parseGuidArg(entity);
    if (entityGuid.isErr()) return entityGuid.error();
    if (!rt->connection->findEntity(entityGuid.value())) return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    const auto info = rt->app->animationClipInfo(entityGuid.value(), clip_index);
    if (!info.has_value()) return failWith(ATLANTIS_RESULT_NOT_FOUND, "animation clip index not found");
    if (out_clip_id != nullptr) {
      const std::size_t n = std::min(info->clipId.size(), static_cast<std::size_t>(clip_id_cap) - 1u);
      if (n > 0u) std::memcpy(out_clip_id, info->clipId.data(), n);
      out_clip_id[n] = '\0';
    }
    if (out_source_guid != nullptr) {
      const std::size_t n = std::min(info->sourceGuid.size(), static_cast<std::size_t>(source_guid_cap) - 1u);
      if (n > 0u) std::memcpy(out_source_guid, info->sourceGuid.data(), n);
      out_source_guid[n] = '\0';
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_animation_get_clip_identity");
  }
}

int32_t atlantis_rt_animation_get_stats(const AtlantisRuntime* rt, AtlantisAnimationStats* out_stats) {
  static_assert(sizeof(AtlantisAnimationStats) == 72u);
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_stats == nullptr || out_stats->struct_size != sizeof(AtlantisAnimationStats)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAnimationStats is null or has invalid struct_size");
    }
    const atlantis::runtime::AnimationHostStats st = rt->app->animationStats();
    out_stats->active_roots = st.activeRoots;
    out_stats->crowd_cached_entities = st.crowdCachedEntities;
    out_stats->shared_palette_parts = st.sharedPaletteParts;
    out_stats->frame_pose_evaluations = st.framePoseEvaluations;
    out_stats->frame_pose_cache_hits = st.framePoseCacheHits;
    out_stats->registered_sockets = st.registeredSockets;
    out_stats->active_socket_attachments = st.activeSocketAttachments;
    out_stats->socket_order_rebuilds = st.socketOrderRebuilds;
    out_stats->reserved = 0u;
    out_stats->crowd_bake_count = st.crowdBakeCount;
    out_stats->total_pose_evaluations = st.totalPoseEvaluations;
    out_stats->total_pose_cache_hits = st.totalPoseCacheHits;
    out_stats->palette_capacity_bytes = st.paletteCapacityBytes;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_animation_get_stats");
  }
}

int32_t atlantis_rt_set_water_surfaces_v2(AtlantisRuntime* rt, const AtlantisWaterSurfaceV2* surfaces, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisWaterSurfaceV2) == 168u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearWaterSurfaces();
      return ATLANTIS_RESULT_OK;
    }
    if (surfaces == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surfaces pointer is null");
    }
    if (count > atlantis::runtime::WaterHost::kMaxWaterSurfaces) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surface count exceeds limit");
    }
    std::vector<atlantis::runtime::WaterSurfaceCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisWaterSurfaceV2& src = surfaces[i];
      if (src.struct_size != sizeof(AtlantisWaterSurfaceV2)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisWaterSurfaceV2 struct_size mismatch");
      }
      converted.push_back(atlantis::runtime::WaterSurfaceCommand{
          .position = {src.position[0], src.position[1], src.position[2]},
          .eulerRadians = {src.euler_radians[0], src.euler_radians[1], src.euler_radians[2]},
          .halfExtents = {src.half_extents[0], src.half_extents[1]},
          .shallowColor = {src.shallow_color[0], src.shallow_color[1], src.shallow_color[2]},
          .shallowDepthMeters = src.shallow_depth_meters,
          .deepColor = {src.deep_color[0], src.deep_color[1], src.deep_color[2]},
          .maxOpacity = src.max_opacity,
          .foamColor = {src.foam_color[0], src.foam_color[1], src.foam_color[2]},
          .foamIntensity = src.foam_intensity,
          .depthAbsorption = src.depth_absorption,
          .foamDepthMeters = src.foam_depth_meters,
          .foamScale = src.foam_scale,
          .shoreWashSpeed = src.shore_wash_speed,
          .waveScale = src.wave_scale,
          .waveStrength = src.wave_strength,
          .waveSpeed = src.wave_speed,
          .vertexWaveAmplitude = src.vertex_wave_amplitude,
          .flowDirection = {src.flow_direction[0], src.flow_direction[1]},
          .refractionStrength = src.refraction_strength,
          .fresnelBias = src.fresnel_bias,
          .roughness = src.roughness,
          .sunSpecularStrength = src.sun_specular_strength,
          .timeSeconds = src.time_seconds,
          .edgeFadeDepth = src.edge_fade_depth,
          .reflectionStrength = src.reflection_strength,
          .reflectionMaxDistance = src.reflection_max_distance,
          .reflectionThickness = src.reflection_thickness,
          .reflectionDistortion = src.reflection_distortion,
          .sortOrder = src.sort_order,
      });
    }
    if (!rt->app->setWaterSurfaces(converted)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "water surface v2 contains non-finite field, non-positive extents, or out-of-range optical/reflection parameter");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_water_surfaces_v2");
  }
}

int32_t atlantis_rt_set_contact_shadows(AtlantisRuntime* rt, const AtlantisContactShadowSettings* settings) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisContactShadowSettings) == 24u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (settings == nullptr) {
      rt->app->clearContactShadows();
      return ATLANTIS_RESULT_OK;
    }
    if (settings->struct_size != sizeof(AtlantisContactShadowSettings)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisContactShadowSettings struct_size mismatch");
    }
    if (settings->flags != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisContactShadowSettings flags must be 0");
    }
    const atlantis::runtime::ContactShadowSettings cmd{
        .strength = settings->strength,
        .lengthMeters = settings->length_meters,
        .thicknessMeters = settings->thickness_meters,
        .distanceScale = settings->distance_scale,
    };
    if (!rt->app->setContactShadows(cmd)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid contact shadow parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_contact_shadows");
  }
}

int32_t atlantis_rt_set_water_surfaces_v3(AtlantisRuntime* rt, const AtlantisWaterSurfaceV3* surfaces, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisWaterSurfaceV3) == 232u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->clearWaterSurfaces();
      return ATLANTIS_RESULT_OK;
    }
    if (surfaces == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surfaces v3 pointer is null");
    }
    if (count > atlantis::runtime::WaterHost::kMaxWaterSurfaces) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water surface count exceeds limit");
    }
    std::vector<atlantis::runtime::WaterSurfaceCommand> converted;
    converted.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisWaterSurfaceV3& src = surfaces[i];
      if (src.struct_size != sizeof(AtlantisWaterSurfaceV3)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisWaterSurfaceV3 struct_size mismatch");
      }
      converted.push_back(atlantis::runtime::WaterSurfaceCommand{
          .position = {src.position[0], src.position[1], src.position[2]},
          .eulerRadians = {src.euler_radians[0], src.euler_radians[1], src.euler_radians[2]},
          .halfExtents = {src.half_extents[0], src.half_extents[1]},
          .shallowColor = {src.shallow_color[0], src.shallow_color[1], src.shallow_color[2]},
          .shallowDepthMeters = src.shallow_depth_meters,
          .deepColor = {src.deep_color[0], src.deep_color[1], src.deep_color[2]},
          .maxOpacity = src.max_opacity,
          .foamColor = {src.foam_color[0], src.foam_color[1], src.foam_color[2]},
          .foamIntensity = src.foam_intensity,
          .depthAbsorption = src.depth_absorption,
          .foamDepthMeters = src.foam_depth_meters,
          .foamScale = src.foam_scale,
          .shoreWashSpeed = src.shore_wash_speed,
          .waveScale = src.wave_scale,
          .waveStrength = src.wave_strength,
          .waveSpeed = src.wave_speed,
          .vertexWaveAmplitude = src.vertex_wave_amplitude,
          .flowDirection = {src.flow_direction[0], src.flow_direction[1]},
          .refractionStrength = src.refraction_strength,
          .fresnelBias = src.fresnel_bias,
          .roughness = src.roughness,
          .sunSpecularStrength = src.sun_specular_strength,
          .timeSeconds = src.time_seconds,
          .edgeFadeDepth = src.edge_fade_depth,
          .reflectionStrength = src.reflection_strength,
          .reflectionMaxDistance = src.reflection_max_distance,
          .reflectionThickness = src.reflection_thickness,
          .reflectionDistortion = src.reflection_distortion,
          .sortOrder = src.sort_order,
          .normalMapScale = src.normal_map_scale,
          .normalMapStrength = src.normal_map_strength,
          .normalDetailScale = src.normal_detail_scale,
          .normalFlowSpeed = src.normal_flow_speed,
          .normalMapTextureHandle = src.normal_map_texture_handle,
          .flowMapTextureHandle = src.flow_map_texture_handle,
          .flowMapStrength = src.flow_map_strength,
          .flowCycleSpeed = src.flow_cycle_speed,
          .flowFoamBoost = src.flow_foam_boost,
          .planarReflectionStrength = src.planar_reflection_strength,
          .planarReflectionDistortion = src.planar_reflection_distortion,
          .wetnessHeightMeters = src.wetness_height_meters,
          .wetnessDarkening = src.wetness_darkening,
          .wetnessRoughnessCap = src.wetness_roughness_cap,
          .causticsStrength = src.caustics_strength,
          .causticsScale = src.caustics_scale,
      });
    }
    if (!rt->app->setWaterSurfaces(converted)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "water surface v3 contains invalid optical, normal, flowmap, planar, wetness, or texture handle field");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_water_surfaces_v3");
  }
}

int32_t atlantis_rt_register_water_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                 const uint8_t* rgba_pixels, uint32_t byte_count, uint32_t flags,
                                                 uint32_t* out_handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_handle == nullptr || rgba_pixels == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water texture pixels or out_handle is null");
    }
    if ((flags & ~1u) != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water texture flags only supports bit 0 (disable mipmaps)");
    }
    const bool generateMips = (flags & 1u) == 0u;
    const auto handle =
        rt->app->registerWaterTextureRgba8(width, height, std::span<const uint8_t>(rgba_pixels, byte_count), generateMips);
    if (!handle.has_value()) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "water texture dimensions, byte count, or capacity invalid");
    }
    *out_handle = *handle;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_register_water_texture_rgba8");
  }
}

int32_t atlantis_rt_release_water_texture(AtlantisRuntime* rt, uint32_t handle) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (!rt->app->releaseWaterTexture(handle)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "unknown or already released water texture handle");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_release_water_texture");
  }
}

int32_t atlantis_rt_set_gi_quality_tier(AtlantisRuntime* rt, uint32_t gi_quality_tier) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    atlantis::runtime::GiQualityTier tier = atlantis::runtime::GiQualityTier::Off;
    switch (gi_quality_tier) {
      case ATLANTIS_GI_QUALITY_OFF:
        tier = atlantis::runtime::GiQualityTier::Off;
        break;
      case ATLANTIS_GI_QUALITY_LOW:
        tier = atlantis::runtime::GiQualityTier::Low;
        break;
      case ATLANTIS_GI_QUALITY_MEDIUM:
        tier = atlantis::runtime::GiQualityTier::Medium;
        break;
      case ATLANTIS_GI_QUALITY_HIGH:
        tier = atlantis::runtime::GiQualityTier::High;
        break;
      default:
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                        "gi_quality_tier must be ATLANTIS_GI_QUALITY_OFF..ATLANTIS_GI_QUALITY_HIGH");
    }
    if (!rt->app->setGiQualityTier(tier)) {
      return failWith(ATLANTIS_RESULT_REFUSED,
                      "GI quality tiers Low/Medium/High require Deferred render path and scene mesh geometry");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_gi_quality_tier");
  }
}

int32_t atlantis_rt_get_gi_quality_tier(const AtlantisRuntime* rt, uint32_t* out_gi_quality_tier) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_gi_quality_tier == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_gi_quality_tier is null");
    }
    const auto active = rt->app->giQualityTier();
    if (!active.has_value()) {
      *out_gi_quality_tier = ATLANTIS_GI_QUALITY_DEFAULT;
      return ATLANTIS_RESULT_OK;
    }
    switch (*active) {
      case atlantis::runtime::GiQualityTier::Off:
        *out_gi_quality_tier = ATLANTIS_GI_QUALITY_OFF;
        break;
      case atlantis::runtime::GiQualityTier::Low:
        *out_gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;
        break;
      case atlantis::runtime::GiQualityTier::Medium:
        *out_gi_quality_tier = ATLANTIS_GI_QUALITY_MEDIUM;
        break;
      case atlantis::runtime::GiQualityTier::High:
        *out_gi_quality_tier = ATLANTIS_GI_QUALITY_HIGH;
        break;
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_gi_quality_tier");
  }
}

int32_t atlantis_rt_set_terrain_base_blend(AtlantisRuntime* rt, const AtlantisTerrainBaseBlendV1* config) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (config == nullptr) {
      rt->app->clearTerrainBaseBlend();
      return ATLANTIS_RESULT_OK;
    }
    if (config->struct_size != sizeof(AtlantisTerrainBaseBlendV1)) {
      return failWith(ATLANTIS_RESULT_ABI_MISMATCH, "AtlantisTerrainBaseBlendV1 struct_size mismatch");
    }
    if (config->height_mask_rgba8 == nullptr || config->albedo_srgb_rgba8 == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "terrain base blend height/albedo buffer is null");
    }
    if (config->width < 2u || config->height < 2u || config->width > atlantis::runtime::TerrainBlendHost::kMaxDimension ||
        config->height > atlantis::runtime::TerrainBlendHost::kMaxDimension) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "terrain base blend map dimensions out of range");
    }
    const std::size_t byteCount =
        static_cast<std::size_t>(config->width) * static_cast<std::size_t>(config->height) * 4u;
    const atlantis::runtime::TerrainBaseBlendConfig hostCfg{
        .boundsMinXZ = {config->bounds_min_xz[0], config->bounds_min_xz[1]},
        .boundsMaxXZ = {config->bounds_max_xz[0], config->bounds_max_xz[1]},
        .heightMinY = config->height_min_y,
        .heightMaxY = config->height_max_y,
        .blendHeightMeters = config->blend_height_meters,
        .blendStrength = config->blend_strength,
        .noiseScale = config->noise_scale,
        .contactDarkening = config->contact_darkening,
        .width = config->width,
        .height = config->height,
    };
    if (!rt->app->setTerrainBaseBlend(hostCfg, std::span<const std::uint8_t>(config->height_mask_rgba8, byteCount),
                                      std::span<const std::uint8_t>(config->albedo_srgb_rgba8, byteCount))) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "terrain base blend parameters invalid");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_terrain_base_blend");
  }
}

int32_t atlantis_rt_clear_terrain_base_blend(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearTerrainBaseBlend();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_terrain_base_blend");
  }
}

int32_t atlantis_rt_set_entity_emissive(AtlantisRuntime* rt, const AtlantisGuid* entity_guid,
                                        const float* linear_rgb3_or_null) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    const auto parsedGuid = parseGuidArg(entity_guid);
    if (parsedGuid.isErr()) return parsedGuid.error();
    std::optional<std::array<float, 3>> rgb;
    if (linear_rgb3_or_null != nullptr) {
      rgb = std::array<float, 3>{linear_rgb3_or_null[0], linear_rgb3_or_null[1], linear_rgb3_or_null[2]};
    }
    const auto res = rt->app->setEntityEmissive(parsedGuid.value(), rgb);
    if (res.isErr()) return mapLifecycleError(res.error(), "atlantis_rt_set_entity_emissive");
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_entity_emissive");
  }
}

int32_t atlantis_rt_get_entity_emissive(const AtlantisRuntime* rt, const AtlantisGuid* entity_guid,
                                        uint8_t* out_has_override, float* out_linear_rgb3) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_has_override == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_has_override is null");
    }
    const auto parsedGuid = parseGuidArg(entity_guid);
    if (parsedGuid.isErr()) return parsedGuid.error();
    const auto res = rt->app->entityEmissive(parsedGuid.value());
    if (res.isErr()) return mapLifecycleError(res.error(), "atlantis_rt_get_entity_emissive");
    if (res.value().has_value()) {
      *out_has_override = 1u;
      if (out_linear_rgb3 != nullptr) {
        out_linear_rgb3[0] = (*res.value())[0];
        out_linear_rgb3[1] = (*res.value())[1];
        out_linear_rgb3[2] = (*res.value())[2];
      }
    } else {
      *out_has_override = 0u;
      if (out_linear_rgb3 != nullptr) {
        out_linear_rgb3[0] = 0.0f;
        out_linear_rgb3[1] = 0.0f;
        out_linear_rgb3[2] = 0.0f;
      }
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_emissive");
  }
}

int32_t atlantis_rt_set_foliage_field(AtlantisRuntime* rt, const AtlantisFoliageFieldV1* config) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisFoliageSpeciesV1) == 64u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (config == nullptr) {
      rt->app->clearFoliageField();
      return ATLANTIS_RESULT_OK;
    }
    if (config->struct_size != sizeof(AtlantisFoliageFieldV1)) {
      return failWith(ATLANTIS_RESULT_ABI_MISMATCH, "AtlantisFoliageFieldV1 struct_size mismatch");
    }
    if (config->height_mask_rgba8 == nullptr || config->density_rgba8 == nullptr ||
        config->ground_albedo_srgb_rgba8 == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "foliage field height/density/albedo buffer is null");
    }
    if (config->width < 2u || config->height < 2u || config->width > atlantis::runtime::FoliageFieldHost::kMaxDimension ||
        config->height > atlantis::runtime::FoliageFieldHost::kMaxDimension) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "foliage field map dimensions out of range");
    }
    const std::size_t byteCount =
        static_cast<std::size_t>(config->width) * static_cast<std::size_t>(config->height) * 4u;
    atlantis::runtime::FoliageFieldConfig hostCfg{
        .boundsMinXZ = {config->bounds_min_xz[0], config->bounds_min_xz[1]},
        .boundsMaxXZ = {config->bounds_max_xz[0], config->bounds_max_xz[1]},
        .heightMinY = config->height_min_y,
        .heightMaxY = config->height_max_y,
        .gridSpacingMeters = config->grid_spacing_meters,
        .gridHalfCells = config->grid_half_cells,
        .maxInstances = config->max_instances,
        .globalDensity = config->global_density,
        .normalUpBias = config->normal_up_bias,
        .rootAo = config->root_ao,
        .windScale = config->wind_scale,
        .seed = config->seed,
        .width = config->width,
        .height = config->height,
    };
    for (std::size_t i = 0u; i < 4u; ++i) {
      const auto& s = config->species[i];
      hostCfg.species[i] = atlantis::runtime::FoliageSpeciesConfig{
          .widthMeters = s.width_meters,
          .heightMinMeters = s.height_min_meters,
          .heightMaxMeters = s.height_max_meters,
          .fadeStartMeters = s.fade_start_meters,
          .maxDistanceMeters = s.max_distance_meters,
          .windAmplitude = s.wind_amplitude,
          .rootTerrainBlend = s.root_terrain_blend,
          .densityScale = s.density_scale,
          .baseColorLinear = {s.base_color_linear[0], s.base_color_linear[1], s.base_color_linear[2]},
          .tipColorLinear = {s.tip_color_linear[0], s.tip_color_linear[1], s.tip_color_linear[2]},
          .roughness = s.roughness,
          .bladeStyle = s.blade_style,
      };
    }
    if (!rt->app->setFoliageField(
            hostCfg, std::span<const std::uint8_t>(config->height_mask_rgba8, byteCount),
            std::span<const std::uint8_t>(config->density_rgba8, byteCount),
            std::span<const std::uint8_t>(config->ground_albedo_srgb_rgba8, byteCount))) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "foliage field parameters invalid");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_foliage_field");
  }
}

int32_t atlantis_rt_clear_foliage_field(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearFoliageField();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_foliage_field");
  }
}

int32_t atlantis_rt_set_area_lights(AtlantisRuntime* rt, const AtlantisAreaLight* lights, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisAreaLight) == 80u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count > ATLANTIS_AREA_LIGHT_MAX_COUNT) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "area light count exceeds ATLANTIS_AREA_LIGHT_MAX_COUNT (16)");
    }
    if (count == 0u) {
      rt->app->clearAreaLights();
      return ATLANTIS_RESULT_OK;
    }
    if (lights == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "lights pointer is null with non-zero count");
    }
    std::vector<atlantis::runtime::AreaLightCommand> commands;
    commands.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
      const AtlantisAreaLight& s = lights[i];
      if (s.struct_size != sizeof(AtlantisAreaLight)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAreaLight struct_size mismatch");
      }
      if (s.reserved != 0u) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisAreaLight reserved must be 0");
      }
      commands.push_back(atlantis::runtime::AreaLightCommand{
          .position = {s.position[0], s.position[1], s.position[2]},
          .range = s.range,
          .right = {s.right[0], s.right[1], s.right[2]},
          .halfWidth = s.half_width,
          .up = {s.up[0], s.up[1], s.up[2]},
          .halfHeight = s.half_height,
          .color = {s.color[0], s.color[1], s.color[2]},
          .intensity = s.intensity,
          .flags = s.flags,
          .priority = s.priority,
      });
    }
    if (!rt->app->setAreaLights(commands)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "area light contains invalid range, half extents, basis vectors, color, intensity, or flags");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_area_lights");
  }
}

int32_t atlantis_rt_set_color_grading(AtlantisRuntime* rt, const AtlantisColorGradingV1* settings) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisColorGradingV1) == 80u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (settings == nullptr) {
      rt->app->clearColorGrading();
      return ATLANTIS_RESULT_OK;
    }
    if (settings->struct_size != sizeof(AtlantisColorGradingV1)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisColorGradingV1::struct_size mismatch");
    }
    if (settings->flags != 0u || settings->reserved != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisColorGradingV1 reserved flags must be 0");
    }
    const atlantis::runtime::ColorGradingSettings hostSettings{
        .toneMapOperator = static_cast<atlantis::runtime::RuntimeToneMapOperator>(settings->tone_map_operator),
        .exposureBiasEv = settings->exposure_bias_ev,
        .contrast = settings->contrast,
        .saturation = settings->saturation,
        .temperature = settings->temperature,
        .tint = settings->tint,
        .agxPunchy = settings->agx_punchy,
        .liftRgb = {settings->lift_rgb[0], settings->lift_rgb[1], settings->lift_rgb[2]},
        .fogSunInscatter = settings->fog_sun_inscatter,
        .gammaRgb = {settings->gamma_rgb[0], settings->gamma_rgb[1], settings->gamma_rgb[2]},
        .gainRgb = {settings->gain_rgb[0], settings->gain_rgb[1], settings->gain_rgb[2]},
    };
    if (!rt->app->setColorGrading(hostSettings)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "color grading parameters out of range");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_color_grading");
  }
}

int32_t atlantis_rt_clear_color_grading(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearColorGrading();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_color_grading");
  }
}

int32_t atlantis_rt_set_volumetric_fog(AtlantisRuntime* rt, const AtlantisVolumetricFogV1* settings) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisVolumetricFogV1) == 80u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (settings == nullptr) {
      rt->app->clearVolumetricFog();
      return ATLANTIS_RESULT_OK;
    }
    if (settings->struct_size != sizeof(AtlantisVolumetricFogV1)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisVolumetricFogV1::struct_size mismatch");
    }
    if (settings->enabled > 1u || settings->flags != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisVolumetricFogV1 enabled/flags out of range");
    }
    const atlantis::runtime::VolumetricFogSettings hostSettings{
        .enabled = settings->enabled != 0u,
        .density = settings->density,
        .anisotropy = settings->anisotropy,
        .albedoRgb = {settings->albedo_rgb[0], settings->albedo_rgb[1], settings->albedo_rgb[2]},
        .extinctionScale = settings->extinction_scale,
        .heightBase = settings->height_base,
        .heightFalloff = settings->height_falloff,
        .maxDistance = settings->max_distance,
        .giContribution = settings->gi_contribution,
        .sunScatteringScale = settings->sun_scattering_scale,
        .localLightScatteringScale = settings->local_light_scattering_scale,
        .temporalBlend = settings->temporal_blend,
        .affectSky = settings->affect_sky,
        .ambientEmissionRgb = {settings->ambient_emission_rgb[0], settings->ambient_emission_rgb[1],
                               settings->ambient_emission_rgb[2]},
    };
    if (!rt->app->setVolumetricFog(hostSettings)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "volumetric fog parameters out of range");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_volumetric_fog");
  }
}

int32_t atlantis_rt_clear_volumetric_fog(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearVolumetricFog();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_volumetric_fog");
  }
}

int32_t atlantis_rt_set_debug_lines(AtlantisRuntime* rt, const AtlantisDebugLineV1* lines, uint32_t count) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisDebugLineV1) == 40u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) {
      rt->app->setViewportOverlay(std::nullopt);
      return ATLANTIS_RESULT_OK;
    }
    if (lines == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "lines must not be null when count > 0");
    }
    if (count > atlantis::connection::kMaxOverlaySegments) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "debug line count exceeds ViewportOverlay segment limit");
    }
    atlantis::connection::OverlayGroup group{};
    group.segments.reserve(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisDebugLineV1& l = lines[i];
      if (!std::isfinite(l.a[0]) || !std::isfinite(l.a[1]) || !std::isfinite(l.a[2]) || !std::isfinite(l.b[0]) ||
          !std::isfinite(l.b[1]) || !std::isfinite(l.b[2]) || !std::isfinite(l.color[0]) ||
          !std::isfinite(l.color[1]) || !std::isfinite(l.color[2]) || !std::isfinite(l.color[3])) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "debug line contains non-finite value");
      }
      const auto clamp01 = [](float v) noexcept { return std::clamp(v, 0.0f, 1.0f); };
      atlantis::connection::OverlaySegment seg{};
      seg.a = {l.a[0], l.a[1], l.a[2]};
      seg.b = {l.b[0], l.b[1], l.b[2]};
      seg.color = {clamp01(l.color[0]), clamp01(l.color[1]), clamp01(l.color[2]), clamp01(l.color[3])};
      seg.depth = atlantis::connection::OverlayDepth::Tested;
      seg.widthPixels = 1.5f;
      group.segments.push_back(seg);
    }
    atlantis::connection::ViewportOverlay overlay{};
    overlay.groups.push_back(std::move(group));
    rt->app->setViewportOverlay(std::move(overlay));
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_debug_lines");
  }
}

int32_t atlantis_rt_get_entity_parent(const AtlantisRuntime* rt,
                                      const AtlantisGuid* guid,
                                      uint8_t* out_has_parent,
                                      AtlantisGuid* out_parent_guid) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_has_parent == nullptr || out_parent_guid == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_has_parent and out_parent_guid must not be null");
    }
    *out_has_parent = 0u;
    std::memset(out_parent_guid->bytes, 0, 16u);
    auto entity = parseGuidArg(guid);
    if (entity.isErr()) return entity.error();
    if (!rt->connection->findEntity(entity.value())) {
      return failWith(ATLANTIS_RESULT_NOT_FOUND, "entity not found");
    }
    const auto parent = rt->app->entityParent(entity.value());
    if (parent.has_value()) {
      *out_has_parent = 1u;
      for (std::size_t i = 0; i < 16u; ++i) {
        out_parent_guid->bytes[i] = static_cast<uint8_t>(parent->bytes[i]);
      }
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_parent");
  }
}

int32_t atlantis_rt_set_sky_atmosphere(AtlantisRuntime* rt, const AtlantisSkyAtmosphereV1* settings) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisSkyAtmosphereV1) == 112u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (settings == nullptr) {
      rt->app->clearSkyAtmosphere();
      return ATLANTIS_RESULT_OK;
    }
    if (settings->struct_size != sizeof(AtlantisSkyAtmosphereV1)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisSkyAtmosphereV1 struct_size mismatch");
    }
    constexpr uint32_t kValidFlags = ATLANTIS_SKY_ATMOSPHERE_FLAG_ENABLED | ATLANTIS_SKY_ATMOSPHERE_FLAG_DRIVE_AMBIENT_SH;
    if ((settings->flags & ~kValidFlags) != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "unknown AtlantisSkyAtmosphereV1 flags");
    }
    atlantis::runtime::SkyAtmosphereSettings s{};
    s.enabled = (settings->flags & ATLANTIS_SKY_ATMOSPHERE_FLAG_ENABLED) != 0u;
    s.driveAmbientSh = (settings->flags & ATLANTIS_SKY_ATMOSPHERE_FLAG_DRIVE_AMBIENT_SH) != 0u;
    s.turbidity = settings->turbidity;
    s.rayleighScale = settings->rayleigh_scale;
    s.mieScale = settings->mie_scale;
    s.mieG = settings->mie_g;
    s.sunDiskIntensity = settings->sun_disk_intensity;
    s.sunDiskAngularRadiusDeg = settings->sun_disk_angular_radius_deg;
    s.exposure = settings->exposure;
    s.zenithTint = {settings->zenith_tint[0], settings->zenith_tint[1], settings->zenith_tint[2]};
    s.groundHorizonBlend = settings->ground_horizon_blend;
    s.horizonTint = {settings->horizon_tint[0], settings->horizon_tint[1], settings->horizon_tint[2]};
    s.cloudLayerOpacity = settings->cloud_layer_opacity;
    s.groundAlbedo = {settings->ground_albedo[0], settings->ground_albedo[1], settings->ground_albedo[2]};
    s.cloudSilverLining = settings->cloud_silver_lining;
    s.cloudCoverage = settings->cloud_coverage;
    s.cloudShadowStrength = settings->cloud_shadow_strength;
    s.cloudScaleMeters = settings->cloud_scale_meters;
    s.cloudSharpness = settings->cloud_sharpness;
    s.cloudAltitudeMeters = settings->cloud_altitude_meters;
    s.cloudWindOffsetXZ = {settings->cloud_wind_offset_xz[0], settings->cloud_wind_offset_xz[1]};
    if (!rt->app->setSkyAtmosphere(s)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid sky atmosphere parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_sky_atmosphere");
  }
}

int32_t atlantis_rt_clear_sky_atmosphere(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearSkyAtmosphere();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_sky_atmosphere");
  }
}

int32_t atlantis_rt_set_gi_debug_view(AtlantisRuntime* rt, uint32_t debug_view) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (debug_view > ATLANTIS_GI_DEBUG_VIEW_SPECULAR_HIT_SOURCE) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                      "debug_view must be ATLANTIS_GI_DEBUG_VIEW_OFF..ATLANTIS_GI_DEBUG_VIEW_SPECULAR_HIT_SOURCE");
    }
    rt->app->setGiDebugView(static_cast<atlantis::runtime::GiDebugView>(debug_view));
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_gi_debug_view");
  }
}

int32_t atlantis_rt_get_gi_debug_view(const AtlantisRuntime* rt, uint32_t* out_debug_view) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_debug_view == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_debug_view is null");
    }
    *out_debug_view = static_cast<uint32_t>(rt->app->giDebugView());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_gi_debug_view");
  }
}

int32_t atlantis_rt_get_gi_stats(const AtlantisRuntime* rt, AtlantisGiStatsV1* out_stats) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (out_stats == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_stats is null");
    }
    if (out_stats->struct_size != sizeof(AtlantisGiStatsV1)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_stats.struct_size mismatch");
    }
    const atlantis::runtime::LiveViewGiStats gs = rt->app->giStats();
    uint32_t tierOut = ATLANTIS_GI_QUALITY_DEFAULT;
    if (const auto activeTier = rt->app->giQualityTier(); activeTier.has_value()) {
      switch (*activeTier) {
        case atlantis::runtime::GiQualityTier::Off: tierOut = ATLANTIS_GI_QUALITY_OFF; break;
        case atlantis::runtime::GiQualityTier::Low: tierOut = ATLANTIS_GI_QUALITY_LOW; break;
        case atlantis::runtime::GiQualityTier::Medium: tierOut = ATLANTIS_GI_QUALITY_MEDIUM; break;
        case atlantis::runtime::GiQualityTier::High: tierOut = ATLANTIS_GI_QUALITY_HIGH; break;
      }
    }
    *out_stats = AtlantisGiStatsV1{
        .struct_size = sizeof(AtlantisGiStatsV1),
        .render_path = gs.deferredActive ? 1u : 0u,
        .gi_quality_tier = tierOut,
        .diffuse_gi_mode = static_cast<uint32_t>(gs.diffuseMode),
        .specular_gi_mode = static_cast<uint32_t>(gs.specularMode),
        .debug_view = static_cast<uint32_t>(gs.debugView),
        .active_flags = gs.activeFlags,
        .near_roma_resolution = gs.nearRomaResolution,
        .diffuse_gi_vram_bytes = gs.diffuseGiVramBytes,
        .specular_gi_vram_bytes = gs.specularGiVramBytes,
        .near_surface_records = gs.nearSurfaceRecords,
        .far_surface_records = gs.farSurfaceRecords,
        .far_field_dim_x = gs.farFieldDimX,
        .far_field_dim_z = gs.farFieldDimZ,
        .far_field_slots = gs.farFieldSlots,
        .surfel_capacity = gs.surfelCapacity,
        .area_light_count = gs.areaLightCount,
        .reserved = 0u,
    };
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_gi_stats");
  }
}

int32_t atlantis_rt_set_surface_realism(AtlantisRuntime* rt, const AtlantisSurfaceRealismV1* settings) {
  clearLastError();
  try {
    static_assert(sizeof(AtlantisSurfaceRealismV1) == 24u);
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (settings == nullptr || settings->struct_size != sizeof(AtlantisSurfaceRealismV1)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisSurfaceRealismV1 is null or struct_size mismatch");
    }
    if (settings->flags != 0u) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "AtlantisSurfaceRealismV1.flags must be 0");
    }
    atlantis::runtime::SurfaceRealismSettings s{};
    s.shadowSoftnessTan = settings->shadow_softness_tan;
    s.shadowMaxPenumbraTexels = settings->shadow_max_penumbra_texels;
    s.foliageTranslucency = settings->foliage_translucency;
    s.waterRainIntensity = settings->water_rain_intensity;
    if (!rt->app->setSurfaceRealism(s)) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "invalid surface realism parameters");
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_set_surface_realism");
  }
}

int32_t atlantis_rt_clear_surface_realism(AtlantisRuntime* rt) {
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    rt->app->clearSurfaceRealism();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_clear_surface_realism");
  }
}

int32_t atlantis_rt_get_entity_binding_states(const AtlantisRuntime* rt, const AtlantisGuid* guids,
                                              AtlantisEntityBindingStateV1* out_states, uint32_t count) {
  static_assert(sizeof(AtlantisEntityBindingStateV1) == 104u,
                "AtlantisEntityBindingStateV1 C11/C# layout size mismatch");
  clearLastError();
  try {
    if (const int32_t rc = checkHandle(rt); rc != ATLANTIS_RESULT_OK) return rc;
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (guids == nullptr || out_states == nullptr) {
      return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "guids or out_states is null");
    }

    rt->guidScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      if (out_states[i].struct_size != sizeof(AtlantisEntityBindingStateV1)) {
        return failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                        "out_states[" + std::to_string(i) + "] struct_size mismatch");
      }
      auto entity = parseGuidArg(&guids[i]);
      if (entity.isErr()) return entity.error();
      rt->guidScratch[i] = entity.value();
    }

    rt->bindingStateScratch.resize(count);
    const auto res = rt->app->getEntityBindingStatesBatch(rt->guidScratch, rt->bindingStateScratch);
    if (res.isErr()) return mapLifecycleError(res.error(), "getEntityBindingStatesBatch failed");

    for (uint32_t i = 0u; i < count; ++i) {
      const auto& src = rt->bindingStateScratch[i];
      AtlantisEntityBindingStateV1& dst = out_states[i];
      dst.struct_size = sizeof(AtlantisEntityBindingStateV1);
      dst.flags = src.flags;
      dst.generation = src.generation;
      for (std::size_t b = 0u; b < 16u; ++b) {
        dst.parent_guid.bytes[b] = static_cast<uint8_t>(src.parentGuid.bytes[b]);
      }
      std::memcpy(dst.parent_world_col_major, src.parentWorldColMajor.data(), sizeof(float) * 16u);
      dst.reserved[0] = 0u;
      dst.reserved[1] = 0u;
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& e) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, e.what());
  } catch (...) {
    return failWith(ATLANTIS_RESULT_RUNTIME_ERROR, "unknown C++ exception in atlantis_rt_get_entity_binding_states");
  }
}

}  // extern "C"
