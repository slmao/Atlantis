// atlantis_runtime_android's own android_main entry point -- the
// Android peer of atlantis_runtime's main.cpp (ADR-0077/ADR-0080).
// Performs asset extraction, injects this process's android_app* into
// Android Platform, builds the same BootstrapConfig shape main.cpp
// already builds (Android-specific path values only), and drives the
// same shouldContinue()/runFrame()/shutdown() loop, adapted to
// android_native_app_glue's own non-blocking, event-driven pacing.
//
// Reached via Atlantis::PlatformAndroidEntry (src/platform/CMakeLists.txt)
// for android_app_injection.h -- see that header's own top comment for
// why this cross-module include needs a dedicated CMake extension
// point rather than an ordinary target_include_directories(PUBLIC ...).
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/log.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/exit_reason.h>
#include <atlantis/runtime/init_error.h>
#include <atlantis/runtime/runtime_application.h>

#include "android_log_sink.h"
#include "asset_extraction.h"
#include <android_app_injection.h>

#include <android_native_app_glue.h>

#include <chrono>
#include <memory>
#include <string>
#include <thread>

using atlantis::runtime::BootstrapConfig;
using atlantis::runtime::createRuntimeApplication;
using atlantis::runtime::RuntimeApplication;
using atlantis::runtime::RuntimeExitReason;
using atlantis::runtime::android_detail::AndroidLogSink;
using atlantis::runtime::android_detail::extractAsset;
using atlantis::runtime::android_detail::extractCatalogClosure;
using atlantis::runtime::android_detail::extractShaderManifest;

namespace {

// The one, fixed sample scene this Milestone targets -- no
// scene-selection UI or command-line equivalent on Android (Plan 0034
// Milestone 5), matching atlantis_runtime's own default whitelist entry
// (main.cpp, Spec 0032 Requirement 2's own first/default row). Plan 0047
// P19: the scene is the closure catalog's integrated_showcase_demo record;
// ATLANTIS_RUNTIME_SCENE_GUID is generated from assets/asset_catalog.txt at
// configure time (src/runtime/CMakeLists.txt), and the closure catalog is
// packaged by android/app/build.gradle.
constexpr const char* kSceneCatalogRelativePath = "integrated_showcase_demo.catalog.txt";

}  // namespace

void android_main(struct android_app* app) {
  // The very first statement, before any other log call: Core's default
  // ConsoleLogSink is invisible on Android (see android_log_sink.h's own
  // comment) -- every ATLANTIS_LOG_* call below this line, in this file
  // and in every module createRuntimeApplication() reaches, must go
  // through the Android-visible sink instead.
  atlantis::log::initialize(std::make_shared<AndroidLogSink>());
  atlantis::log::setMinLevel(atlantis::LogLevel::Info);
  ATLANTIS_LOG_INFO("Atlantis Runtime (Android) starting");

  AAssetManager* const assetManager = app->activity->assetManager;
  const std::string internalDataPath = app->activity->internalDataPath;

  // Spec 0197 / ADR 0238 D3: extract shaders/shader_manifest.json and every
  // unique SPIR-V / reflection file in the "android" group, then pass the one
  // portable manifest path to BootstrapConfig.
  BootstrapConfig config;
  config.applicationName = "Atlantis Runtime";
  config.shaderManifestPath = extractShaderManifest(assetManager, internalDataPath, "shaders/shader_manifest.json");
  config.assetArtifactPath = extractAsset(assetManager, internalDataPath, "assets/meshes/minimal_cube.amesh");
  config.assetMetadataPath =
      extractAsset(assetManager, internalDataPath, "assets/meshes/minimal_cube.amesh.meta.txt");
  config.assetCatalogPath = extractCatalogClosure(assetManager, internalDataPath, kSceneCatalogRelativePath);
  const auto sceneGuid = atlantis::asset_system::parseAssetGuid(ATLANTIS_RUNTIME_SCENE_GUID);
  if (sceneGuid.isErr()) {
    ATLANTIS_LOG_ERROR("the generated ATLANTIS_RUNTIME_SCENE_GUID is not a valid GUID");
    return;
  }
  config.sceneAsset = sceneGuid.value();
  config.environmentArtifactPath = extractAsset(assetManager, internalDataPath, "assets/ibl_studio.aenv");
  config.environmentMetadataPath = extractAsset(assetManager, internalDataPath, "assets/ibl_studio.aenv.meta.txt");
  config.enableValidationLayers = true;

  // ADR-0077's own amendment: the only point in this sequence with
  // direct access to the android_app* android_main itself received --
  // must run before createRuntimeApplication() below, since that call
  // transitively reaches createPlatformSession()'s own
  // atlantis::platform::initialize().
  atlantis::platform::android_detail::setAndroidApp(app);

  auto appResult = createRuntimeApplication(config);
  if (appResult.isErr()) {
    ATLANTIS_LOG_ERROR("createRuntimeApplication() failed: {}", atlantis::runtime::toString(appResult.error()));
    return;
  }
  RuntimeApplication runtimeApp = std::move(appResult.value());
  ATLANTIS_LOG_INFO("Runtime initialized");

  // The same three-call shouldContinue()/runFrame()/shutdown() shape
  // main.cpp already uses (ADR-0080), adapted to Android's
  // non-blocking, event-driven pacing: runFrame() itself calls
  // Android Platform's processEvents() (a non-blocking
  // ALooper_pollOnce() drain, Plan 0034 Milestone 2), and once a real
  // window/Presentation exists, Presentation::present()'s own
  // FIFO-present-mode vsync block paces the loop exactly the way it
  // already does on Windows -- no new, Android-specific frame-pacing
  // mechanism is introduced. The one gap that scheme doesn't cover is
  // the brief window before the very first APP_CMD_INIT_WINDOW, where
  // no Presentation exists yet and runFrame() has nothing to block on;
  // a short sleep there only avoids busy-spinning while waiting for the
  // framework to hand over a window, never becoming part of any actual
  // frame's timing once one exists.
  while (runtimeApp.shouldContinue() && app->destroyRequested == 0) {
    runtimeApp.runFrame();
    if (app->window == nullptr) {
      std::this_thread::sleep_for(std::chrono::milliseconds(16));
    }
  }

  const RuntimeExitReason reason = runtimeApp.shutdown();
  ATLANTIS_LOG_INFO("Atlantis Runtime (Android) finished, exit reason {}", static_cast<int>(reason));
}
