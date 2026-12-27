#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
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

TEST_CASE("Headless RuntimeApplication previews mesh and mesh-material via shaderManifestPath",
          "[runtime][gpu][headless][preview]") {
  namespace as = atlantis::asset_system;
  namespace ac = atlantis::connection::assets;

  atlantis::runtime::BootstrapConfig config;
  config.applicationName = "Atlantis Headless Preview Manifest Test";
  config.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  config.assetArtifactPath = ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH;
  config.assetMetadataPath = ATLANTIS_RUNTIME_ASSET_METADATA_PATH;
  config.assetCatalogPath = ATLANTIS_ASSET_CATALOG_PATH;
  auto sceneGuid = as::parseAssetGuid(ATLANTIS_RUNTIME_SCENE_GUID);
  REQUIRE(sceneGuid.isOk());
  config.sceneAsset = sceneGuid.value();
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
  app.runFrame();
  REQUIRE(app.shouldContinue());

  const auto catalog = as::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());
  const auto meshGuid = as::parseAssetGuid("58e57a64-ad60-4925-b6d6-6561540e8476").value();
  const auto materialGuid = as::parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129").value();
  const auto* meshRecord = catalog.value().find(meshGuid);
  const auto* materialRecord = catalog.value().find(materialGuid);
  REQUIRE(meshRecord != nullptr);
  REQUIRE(materialRecord != nullptr);
  const auto mesh = as::loadStaticMeshPreviewAsset(*meshRecord);
  const auto material = as::loadPreviewMaterialAsset(*materialRecord);
  REQUIRE(mesh.isOk());
  REQUIRE(material.isOk());
  const auto* textureRecord = catalog.value().find(material.value().textureAsset);
  REQUIRE(textureRecord != nullptr);
  const auto texture = as::loadPreviewBaseColorTexture(*textureRecord);
  REQUIRE(texture.isOk());

  // Pass manifest-only BootstrapConfig (legacy per-shader paths intentionally empty, matching main.cpp).
  REQUIRE(config.vertexShaderSpirvPath.empty());
  const auto preview = app.previewMesh(config, meshGuid, mesh.value());
  REQUIRE(preview.isOk());
  CHECK(preview.value().width == ac::kPreviewDimension);
  CHECK(preview.value().height == ac::kPreviewDimension);
  CHECK(preview.value().png.size() > 33u);
  CHECK(preview.value().png.size() <= ac::kPreviewPngMaxBytes);

  const auto pair = app.previewMeshMaterial(config, meshGuid, materialGuid, mesh.value(), material.value(),
                                            texture.value());
  REQUIRE(pair.isOk());
  CHECK(pair.value().width == ac::kPreviewDimension);
  CHECK(pair.value().height == ac::kPreviewDimension);
  CHECK(pair.value().png.size() > 33u);
  const bool distinctPreview = pair.value().png != preview.value().png;
  CHECK(distinctPreview);

  // Invalid manifest path fails cleanly without poisoning the live runtime.
  atlantis::runtime::BootstrapConfig badManifest = config;
  badManifest.shaderManifestPath = "/nonexistent/shader_manifest.json";
  const auto badPreview = app.previewMesh(badManifest, meshGuid, mesh.value());
  REQUIRE(badPreview.isErr());
  CHECK(badPreview.error() == ac::PreviewError::RenderFailed);
  CHECK(app.shouldContinue());

  CHECK(app.shutdown() == atlantis::runtime::RuntimeExitReason::Success);
}
