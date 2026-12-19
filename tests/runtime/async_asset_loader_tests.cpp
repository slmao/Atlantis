#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/runtime/async_asset_loader.h>

#include <catch2/catch_test_macros.hpp>

#include <chrono>
#include <thread>
#include <vector>

namespace {

using atlantis::asset_system::parseAssetGuid;
using atlantis::runtime::AsyncAssetKind;
using atlantis::runtime::AsyncAssetLoader;
using atlantis::runtime::CompletedAsyncAssetJob;

[[nodiscard]] std::vector<CompletedAsyncAssetJob> waitForCompletions(AsyncAssetLoader& loader, std::size_t expected) {
  std::vector<CompletedAsyncAssetJob> collected;
  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
  while (collected.size() < expected && std::chrono::steady_clock::now() < deadline) {
    auto batch = loader.popCompleted(0u);
    for (auto& job : batch) collected.push_back(std::move(job));
    if (collected.size() < expected) std::this_thread::sleep_for(std::chrono::milliseconds(2));
  }
  return collected;
}

}  // namespace

TEST_CASE("AsyncAssetLoader stays lazy until first enqueue and stops cleanly", "[async_asset_loader][runtime]") {
  AsyncAssetLoader loader(ATLANTIS_ASSET_CATALOG_PATH);
  CHECK_FALSE(loader.workerStarted());
  CHECK(loader.popCompleted(0u).empty());
  loader.stop();
  CHECK_FALSE(loader.workerStarted());
}

TEST_CASE("AsyncAssetLoader decodes Mesh, Material, and Scene off-thread and reports missing GUID failure",
          "[async_asset_loader][runtime]") {
  AsyncAssetLoader loader(ATLANTIS_ASSET_CATALOG_PATH);

  const auto meshGuid = parseAssetGuid("da09198f-d590-44f3-9049-ba5b43fe76cd");
  const auto matGuid = parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129");
  const auto sceneGuid = parseAssetGuid("263b35a6-e487-4380-aa77-5591d9911611");
  const auto missingGuid = parseAssetGuid("23200000-0000-4000-8000-00000000dead");
  REQUIRE(meshGuid.isOk());
  REQUIRE(matGuid.isOk());
  REQUIRE(sceneGuid.isOk());
  REQUIRE(missingGuid.isOk());

  loader.enqueue(1u, AsyncAssetKind::Mesh, meshGuid.value(), 0u, true);
  loader.enqueue(2u, AsyncAssetKind::Material, matGuid.value(), 0u, true);
  loader.enqueue(3u, AsyncAssetKind::Scene, sceneGuid.value(), 0u, false);
  loader.enqueue(4u, AsyncAssetKind::Mesh, missingGuid.value(), 0u, true);
  CHECK(loader.workerStarted());

  auto done = waitForCompletions(loader, 4u);
  REQUIRE(done.size() == 4u);

  bool sawMesh = false, sawMat = false, sawScene = false, sawMissing = false;
  for (const auto& j : done) {
    if (j.requestId == 1u) {
      sawMesh = true;
      REQUIRE(j.succeeded);
      REQUIRE(j.meshPayload.has_value());
      REQUIRE(j.meshPayload->mesh.has_value());
      CHECK(j.meshPayload->mesh->vertexCount() > 0u);
    } else if (j.requestId == 2u) {
      sawMat = true;
      REQUIRE(j.succeeded);
      REQUIRE(j.materialPayload.has_value());
    } else if (j.requestId == 3u) {
      sawScene = true;
      REQUIRE(j.succeeded);
      REQUIRE(j.scenePayload.has_value());
      REQUIRE(j.scenePayload->scene.has_value());
      CHECK(j.scenePayload->scene->nodeCount() == 6u);
      CHECK_FALSE(j.scenePayload->meshes.empty());
    } else if (j.requestId == 4u) {
      sawMissing = true;
      CHECK_FALSE(j.succeeded);
      CHECK_FALSE(j.cancelled);
      CHECK_FALSE(j.errorMessage.empty());
    }
  }
  CHECK(sawMesh);
  CHECK(sawMat);
  CHECK(sawScene);
  CHECK(sawMissing);

  // Enqueue and cancel immediately, then verify stop() joins cleanly without hanging.
  loader.enqueue(5u, AsyncAssetKind::Scene, sceneGuid.value(), 1u, true);
  (void)loader.cancelInFlight(5u);
  loader.stop();
}
