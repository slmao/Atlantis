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

  // Every packaged relative path (relative to the assets root Gradle's
  // packaging task copies into, android/app/build.gradle) BootstrapConfig
  // needs by name -- mirrors main.cpp's own CMake-macro-sourced path
  // construction field-for-field, substituting fixed relative-path
  // string literals for CMake compile definitions, since Android's own
  // CMake configure never runs the shader/asset-cooking subtree that
  // defines those macros (Plan 0034 Milestone 1's own host/target
  // build-graph exclusion). Each literal below was verified, at
  // Plan-implementation time, to exist under the Windows build tree
  // this Spec's own packaging task reads from.
  BootstrapConfig config;
  config.applicationName = "Atlantis Runtime";
  config.vertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/minimal_renderer/minimal_mesh.vert.spv");
  config.vertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/minimal_renderer/minimal_mesh.vert.refl.json");
  config.fragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/minimal_renderer/minimal_mesh.frag.spv");
  config.fragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/minimal_renderer/minimal_mesh.frag.refl.json");
  config.assetArtifactPath = extractAsset(assetManager, internalDataPath, "assets/meshes/minimal_cube.amesh");
  config.assetMetadataPath =
      extractAsset(assetManager, internalDataPath, "assets/meshes/minimal_cube.amesh.meta.txt");
  // extractCatalogClosure(), not extractAsset(): the catalog's listed
  // artifacts and sidecars are extracted with it, at their catalog-relative
  // locations.
  config.assetCatalogPath = extractCatalogClosure(assetManager, internalDataPath, kSceneCatalogRelativePath);
  const auto sceneGuid = atlantis::asset_system::parseAssetGuid(ATLANTIS_RUNTIME_SCENE_GUID);
  if (sceneGuid.isErr()) {
    ATLANTIS_LOG_ERROR("the generated ATLANTIS_RUNTIME_SCENE_GUID is not a valid GUID");
    return;
  }
  config.sceneAsset = sceneGuid.value();
  config.unlitTexturedVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/textured_quad/textured_quad.vert.spv");
  config.unlitTexturedVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/textured_quad/textured_quad.vert.refl.json");
  config.unlitTexturedFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/textured_quad/textured_quad.frag.spv");
  config.unlitTexturedFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/textured_quad/textured_quad.frag.refl.json");
  config.litTexturedVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/lit_textured/lit_textured.vert.spv");
  config.litTexturedVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/lit_textured/lit_textured.vert.refl.json");
  config.litTexturedFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/lit_textured/lit_textured.frag.spv");
  config.litTexturedFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/lit_textured/lit_textured.frag.refl.json");
  config.pbrDirectLitVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_direct_lit/pbr_direct_lit.vert.spv");
  config.pbrDirectLitVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_direct_lit/pbr_direct_lit.vert.refl.json");
  config.pbrDirectLitFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_direct_lit/pbr_direct_lit.frag.spv");
  config.pbrDirectLitFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_direct_lit/pbr_direct_lit.frag.refl.json");
  config.pbrDirectLitNormalMapVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.vert.spv");
  config.pbrDirectLitNormalMapVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.vert.refl.json");
  config.pbrDirectLitMetallicRoughnessFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_metallic_roughness/pbr_direct_lit_metallic_roughness.frag.spv");
  config.pbrDirectLitNormalMapMetallicRoughnessFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_normal_map_metallic_roughness/pbr_direct_lit_normal_map_metallic_roughness.frag.spv");
  config.pbrDirectLitNormalMapFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.frag.spv");
  config.pbrDirectLitNormalMapFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.frag.refl.json");
  config.environmentArtifactPath = extractAsset(assetManager, internalDataPath, "assets/ibl_studio.aenv");
  config.environmentMetadataPath = extractAsset(assetManager, internalDataPath, "assets/ibl_studio.aenv.meta.txt");
  config.pbrIblVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl/pbr_ibl.vert.spv");
  config.pbrIblVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl/pbr_ibl.vert.refl.json");
  config.pbrIblOcclusionFragmentShaderSpirvPath = extractAsset(assetManager, internalDataPath,
      "shaders/pbr_ibl/pbr_ibl_occlusion.frag.spv");
  config.pbrIblOcclusionPackedFragmentShaderSpirvPath = extractAsset(assetManager, internalDataPath,
      "shaders/pbr_ibl/pbr_ibl_occlusion_packed.frag.spv");
  config.pbrIblOcclusionNormalFragmentShaderSpirvPath = extractAsset(assetManager, internalDataPath,
      "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map_occlusion.frag.spv");
  config.pbrIblOcclusionNormalPackedFragmentShaderSpirvPath = extractAsset(assetManager, internalDataPath,
      "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map_occlusion_packed.frag.spv");
  config.pbrIblFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl/pbr_ibl.frag.spv");
  config.pbrIblFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl/pbr_ibl.frag.refl.json");
  config.pbrIblNormalMapVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.vert.spv");
  config.pbrIblNormalMapVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.vert.refl.json");
  config.pbrIblNormalMapFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.frag.spv");
  config.pbrIblNormalMapFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.frag.refl.json");
  config.skyVertexShaderSpirvPath = extractAsset(assetManager, internalDataPath, "shaders/sky/sky.vert.spv");
  config.skyVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/sky/sky.vert.refl.json");
  config.skyFragmentShaderSpirvPath = extractAsset(assetManager, internalDataPath, "shaders/sky/sky.frag.spv");
  config.skyFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/sky/sky.frag.refl.json");
  config.shadowCastVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/shadow_cast/shadow_cast.vert.spv");
  config.shadowCastVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/shadow_cast/shadow_cast.vert.refl.json");
  config.shadowCastFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/shadow_cast/shadow_cast.frag.spv");
  config.shadowCastFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/shadow_cast/shadow_cast.frag.refl.json");
  // Renderer variants are loaded lazily from the extracted shader directory.
  for (const char* shader : {"local_shadow_cast", "local_shadow_lit_textured",
       "local_shadow_pbr_direct_lit", "local_shadow_pbr_direct_lit_metallic_roughness",
       "local_shadow_pbr_direct_lit_normal_map", "local_shadow_pbr_direct_lit_normal_map_metallic_roughness",
       "local_shadow_pbr_ibl", "local_shadow_pbr_ibl_occlusion", "local_shadow_pbr_ibl_occlusion_packed",
       "local_shadow_pbr_ibl_normal_map", "local_shadow_pbr_ibl_normal_map_occlusion",
       "local_shadow_pbr_ibl_normal_map_occlusion_packed"}) {
    const auto base = std::string("shaders/local_shadow/") + shader;
    static_cast<void>(extractAsset(assetManager, internalDataPath, base + ".vert.spv"));
    static_cast<void>(extractAsset(assetManager, internalDataPath, base + ".frag.spv"));
  }
  config.shadowGradeUnormFragmentSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_unorm/shadow_grade_unorm.frag.spv");
  config.shadowGradeSrgbFragmentSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_srgb/shadow_grade_srgb.frag.spv");
  config.outputTransformUnormVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_unorm/output_transform_unorm.vert.spv");
  config.outputTransformUnormVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_unorm/output_transform_unorm.vert.refl.json");
  config.outputTransformUnormFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_unorm/output_transform_unorm.frag.spv");
  config.outputTransformUnormFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_unorm/output_transform_unorm.frag.refl.json");
  config.outputTransformSrgbVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_srgb/output_transform_srgb.vert.spv");
  config.outputTransformSrgbVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_srgb/output_transform_srgb.vert.refl.json");
  config.outputTransformSrgbFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_srgb/output_transform_srgb.frag.spv");
  config.outputTransformSrgbFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/output_transform_srgb/output_transform_srgb.frag.refl.json");
  // Plan 0044 P9 (ruling O5): the three bloom shader pairs, set as a group.
  config.bloomDownsampleVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_downsample/bloom_downsample.vert.spv");
  config.bloomDownsampleVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_downsample/bloom_downsample.vert.refl.json");
  config.bloomDownsampleFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_downsample/bloom_downsample.frag.spv");
  config.bloomDownsampleFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_downsample/bloom_downsample.frag.refl.json");
  config.bloomUpsampleVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_upsample/bloom_upsample.vert.spv");
  config.bloomUpsampleVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_upsample/bloom_upsample.vert.refl.json");
  config.bloomUpsampleFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_upsample/bloom_upsample.frag.spv");
  config.bloomUpsampleFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_upsample/bloom_upsample.frag.refl.json");
  config.bloomCompositeVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_composite/bloom_composite.vert.spv");
  config.bloomCompositeVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_composite/bloom_composite.vert.refl.json");
  config.bloomCompositeFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_composite/bloom_composite.frag.spv");
  config.bloomCompositeFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/bloom_composite/bloom_composite.frag.refl.json");
  // Plan 0035 Milestone 6 (asset lock-step): PbrClearcoat/PbrSheen/
  // PbrAnisotropic's own six IBL-lit shader pairs -- populated
  // unconditionally here, same shape as every shader pair above and
  // main.cpp's own identical unconditional-population precedent
  // (main.cpp:141-209), regardless of whether integrated_showcase_demo
  // (this file's own fixed default scene) currently uses any of these
  // three MaterialKinds.
  config.pbrClearcoatIblVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl.vert.spv");
  config.pbrClearcoatIblVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl.vert.refl.json");
  config.pbrClearcoatIblFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl.frag.spv");
  config.pbrClearcoatIblFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl.frag.refl.json");
  config.pbrClearcoatIblNormalMapVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_clearcoat_ibl_normal_map/pbr_clearcoat_ibl_normal_map.vert.spv");
  config.pbrClearcoatIblNormalMapVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_clearcoat_ibl_normal_map/pbr_clearcoat_ibl_normal_map.vert.refl.json");
  config.pbrClearcoatIblNormalMapFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_clearcoat_ibl_normal_map/pbr_clearcoat_ibl_normal_map.frag.spv");
  config.pbrClearcoatIblNormalMapFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_clearcoat_ibl_normal_map/pbr_clearcoat_ibl_normal_map.frag.refl.json");
  config.pbrSheenIblVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_sheen_ibl/pbr_sheen_ibl.vert.spv");
  config.pbrSheenIblVertexShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_sheen_ibl/pbr_sheen_ibl.vert.refl.json");
  config.pbrSheenIblFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_sheen_ibl/pbr_sheen_ibl.frag.spv");
  config.pbrSheenIblFragmentShaderReflectionPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_sheen_ibl/pbr_sheen_ibl.frag.refl.json");
  config.pbrSheenIblNormalMapVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_sheen_ibl_normal_map/pbr_sheen_ibl_normal_map.vert.spv");
  config.pbrSheenIblNormalMapVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_sheen_ibl_normal_map/pbr_sheen_ibl_normal_map.vert.refl.json");
  config.pbrSheenIblNormalMapFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_sheen_ibl_normal_map/pbr_sheen_ibl_normal_map.frag.spv");
  config.pbrSheenIblNormalMapFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_sheen_ibl_normal_map/pbr_sheen_ibl_normal_map.frag.refl.json");
  config.pbrAnisotropicIblVertexShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl.vert.spv");
  config.pbrAnisotropicIblVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl.vert.refl.json");
  config.pbrAnisotropicIblFragmentShaderSpirvPath =
      extractAsset(assetManager, internalDataPath, "shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl.frag.spv");
  config.pbrAnisotropicIblFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath, "shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl.frag.refl.json");
  config.pbrAnisotropicIblNormalMapVertexShaderSpirvPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_anisotropic_ibl_normal_map/pbr_anisotropic_ibl_normal_map.vert.spv");
  config.pbrAnisotropicIblNormalMapVertexShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_anisotropic_ibl_normal_map/pbr_anisotropic_ibl_normal_map.vert.refl.json");
  config.pbrAnisotropicIblNormalMapFragmentShaderSpirvPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_anisotropic_ibl_normal_map/pbr_anisotropic_ibl_normal_map.frag.spv");
  config.pbrAnisotropicIblNormalMapFragmentShaderReflectionPath = extractAsset(
      assetManager, internalDataPath,
      "shaders/pbr_anisotropic_ibl_normal_map/pbr_anisotropic_ibl_normal_map.frag.refl.json");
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
