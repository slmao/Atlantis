#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/runtime_application.h>

#include <catch2/catch_test_macros.hpp>

#include <filesystem>

// Spec 0327 R4 / ADR 0361 D4: cross-platform headless RuntimeApplication frame + PNG capture smoke test.
TEST_CASE("Headless RuntimeApplication renders frames and captures PNG without Presentation",
          "[runtime][gpu][headless]") {
  atlantis::runtime::BootstrapConfig config;
  config.applicationName = "Atlantis Headless Runtime GPU Test";
  config.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  config.assetArtifactPath = ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH;
  config.assetMetadataPath = ATLANTIS_RUNTIME_ASSET_METADATA_PATH;
  config.assetCatalogPath = ATLANTIS_ASSET_CATALOG_PATH;
  auto guidRes = atlantis::asset_system::parseAssetGuid(ATLANTIS_RUNTIME_SCENE_GUID);
  REQUIRE(guidRes.isOk());
  config.sceneAsset = guidRes.value();
  config.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  config.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  config.previewStudioArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  config.previewStudioMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  config.enableValidationLayers = true;
  config.headless = true;
  config.requestedClientWidth = 320u;
  config.requestedClientHeight = 180u;

  auto appResult = atlantis::runtime::createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  atlantis::runtime::RuntimeApplication app = std::move(appResult.value());

  REQUIRE(app.shouldContinue());
  app.runFrame();
  app.runFrame();
  CHECK(app.lastRenderStats().frameIndex >= 2u);
  CHECK(app.lastRenderStats().viewportWidth == 320u);
  CHECK(app.lastRenderStats().viewportHeight == 180u);

  const auto outDir = std::filesystem::temp_directory_path() / "atlantis_headless_runtime_gpu_test";
  std::error_code ec;
  std::filesystem::remove_all(outDir, ec);
  std::filesystem::create_directories(outDir, ec);
  const auto outPng = (outDir / "capture.png").generic_string();

  auto cap = app.captureImage(outPng);
  REQUIRE(cap.isOk());
  CHECK(cap.value().width == 320u);
  CHECK(cap.value().height == 180u);
  CHECK(std::filesystem::is_regular_file(outPng, ec));
  CHECK(std::filesystem::file_size(outPng, ec) > 64u);
  std::filesystem::remove_all(outDir, ec);

  CHECK(app.shutdown() == atlantis::runtime::RuntimeExitReason::Success);
}
