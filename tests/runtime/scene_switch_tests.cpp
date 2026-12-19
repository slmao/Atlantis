#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/scene_load.h>

#include <catch2/catch_test_macros.hpp>

#include <string>
#include <unordered_map>

namespace {

using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::AssetId;
using atlantis::asset_system::CatalogAssetType;
using atlantis::asset_system::loadAssetCatalog;
using atlantis::asset_system::parseAssetGuid;
using atlantis::runtime::decodeCatalogScene;
using atlantis::runtime::RuntimeInitError;
using atlantis::runtime::SceneSwitchError;
using atlantis::runtime::toString;

}  // namespace

TEST_CASE("SceneSwitchError strings and catalog scene lookup/decode contract", "[scene_switch][runtime]") {
  CHECK(std::string(toString(SceneSwitchError::NotFound)) == "NotFound");
  CHECK(std::string(toString(SceneSwitchError::Busy)) == "Busy");
  CHECK(std::string(toString(SceneSwitchError::PreparationFailed)) == "PreparationFailed");
  CHECK(std::string(toString(SceneSwitchError::DeviceFailed)) == "DeviceFailed");

  const auto catalog = loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());

  // Known catalog scenes decode cleanly for switching.
  const auto sceneB = parseAssetGuid("263b35a6-e487-4380-aa77-5591d9911611");  // scenes/emissive_demo.scene.txt
  REQUIRE(sceneB.isOk());
  const auto* recB = catalog.value().find(sceneB.value());
  REQUIRE(recB != nullptr);
  CHECK(recB->type == CatalogAssetType::Scene);
  const auto decodedB = decodeCatalogScene(catalog.value(), sceneB.value());
  REQUIRE(decodedB.isOk());
  CHECK(decodedB.value().nodeCount() == 6u);

  // Unknown GUID and non-scene (mesh) GUID are rejected with SceneNotInCatalog.
  const auto missing = parseAssetGuid("21500000-0000-4000-8000-00000000dead");
  REQUIRE(missing.isOk());
  const auto decodedMissing = decodeCatalogScene(catalog.value(), missing.value());
  REQUIRE(decodedMissing.isErr());
  CHECK(decodedMissing.error() == RuntimeInitError::SceneNotInCatalog);

  const auto meshGuid = parseAssetGuid("da09198f-d590-44f3-9049-ba5b43fe76cd");  // static mesh, not a scene
  REQUIRE(meshGuid.isOk());
  const auto decodedMesh = decodeCatalogScene(catalog.value(), meshGuid.value());
  REQUIRE(decodedMesh.isErr());
  CHECK(decodedMesh.error() == RuntimeInitError::SceneNotInCatalog);
}
