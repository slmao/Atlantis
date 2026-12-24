// Spec 0289 R3 / ADR 0326 D3: GPU-independent unit tests for Runtime WindHost
// global wind validation/normalization, uniform/frame-param packing, MeshWindProfile CRUD,
// and automatic inheritance across MeshLodGroup LOD levels via LodHost.

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/runtime/lod_host.h>
#include <atlantis/runtime/wind_host.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <limits>

namespace {

using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::assetKey;
using atlantis::asset_system::parseAssetGuid;
using atlantis::renderer::DrawItem;
using atlantis::renderer::MeshLodGroup;
using atlantis::runtime::GlobalWindState;
using atlantis::runtime::LodHost;
using atlantis::runtime::MeshWindProfile;
using atlantis::runtime::WindHost;

[[nodiscard]] AssetGuid makeGuid(const char* text) {
  auto parsed = parseAssetGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

}  // namespace

TEST_CASE("Spec 0289: WindHost validates GlobalWindState and normalizes XZ direction atomically",
          "[runtime][wind_host][spec0289]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  const float kInf = std::numeric_limits<float>::infinity();

  WindHost host;
  CHECK_FALSE(host.isWindActive());

  // Calm wind (strength == 0) accepts (0, 0) direction and defaults direction to (1, 0).
  GlobalWindState calm{};
  calm.directionXZ = {0.0f, 0.0f};
  calm.strength = 0.0f;
  REQUIRE(host.setGlobalWind(calm));
  CHECK(host.globalWind().directionXZ[0] == Catch::Approx(1.0f));
  CHECK(host.globalWind().directionXZ[1] == Catch::Approx(0.0f));

  // Active wind normalizes (3, 4) -> (0.6, 0.8) and packs identical uniform & frame wind params.
  GlobalWindState gust{};
  gust.directionXZ = {3.0f, 4.0f};
  gust.strength = 1.4f;
  gust.timeSeconds = 2.75f;
  gust.gustFrequency = 1.8f;
  gust.gustSpatialScale = 0.35f;
  gust.flutterStrength = 0.22f;
  gust.heightScale = 2.5f;
  REQUIRE(host.setGlobalWind(gust));
  CHECK(host.globalWind().directionXZ[0] == Catch::Approx(0.6f).margin(1e-5f));
  CHECK(host.globalWind().directionXZ[1] == Catch::Approx(0.8f).margin(1e-5f));

  const auto ubo = host.toUniformData();
  const auto frame = host.toFrameWindParams();
  for (int i = 0; i < 4; ++i) {
    CHECK(ubo.directionStrengthTime[i] == Catch::Approx(frame.directionStrengthTime[i]));
    CHECK(ubo.params[i] == Catch::Approx(frame.params[i]));
  }
  CHECK(ubo.directionStrengthTime[2] == Catch::Approx(1.4f));
  CHECK(ubo.directionStrengthTime[3] == Catch::Approx(2.75f));
  CHECK(ubo.params[0] == Catch::Approx(1.8f));
  CHECK(ubo.params[3] == Catch::Approx(2.5f));
  CHECK(frame.active());

  // Refusals leave prior valid GlobalWindState intact.
  auto bad = gust;
  bad.directionXZ = {0.0f, 0.0f};
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.strength = -0.1f;
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.gustFrequency = -1.0f;
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.gustSpatialScale = -0.01f;
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.flutterStrength = kNaN;
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.heightScale = 0.0f;
  CHECK_FALSE(host.setGlobalWind(bad));
  bad = gust;
  bad.timeSeconds = kInf;
  CHECK_FALSE(host.setGlobalWind(bad));

  CHECK(host.globalWind().strength == Catch::Approx(1.4f));
  CHECK(host.globalWind().directionXZ[0] == Catch::Approx(0.6f).margin(1e-5f));
}

TEST_CASE("Spec 0289: WindHost registers, replaces, unregisters, and inherits MeshWindProfile across MeshLodGroup",
          "[runtime][wind_host][spec0289]") {
  const AssetGuid baseGuid = makeGuid("11111111-1111-4111-8111-111111111111");
  const AssetGuid lod1Guid = makeGuid("22222222-2222-4222-8222-222222222222");
  const AssetGuid lod2Guid = makeGuid("33333333-3333-4333-8333-333333333333");
  const AssetGuid otherGuid = makeGuid("44444444-4444-4444-8444-444444444444");

  const auto baseId = assetKey(baseGuid);
  const auto lod1Id = assetKey(lod1Guid);
  const auto lod2Id = assetKey(lod2Guid);
  const auto otherId = assetKey(otherGuid);

  WindHost windHost;
  LodHost lodHost;
  MeshLodGroup group{};
  group.levelCount = 3u;
  (void)lodHost.registerResolvedGroup(baseId, group, {baseId, lod1Id, lod2Id});

  // Invalid profile refusals.
  CHECK_FALSE(windHost.registerMeshProfile(MeshWindProfile{AssetGuid{}, 0.2f, 0.3f, 1.0f}));
  CHECK_FALSE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, -0.1f, 0.3f, 1.0f}));
  CHECK_FALSE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, 0.2f, std::numeric_limits<float>::quiet_NaN(), 1.0f}));
  CHECK_FALSE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, 0.2f, 0.3f, 0.0f}));
  CHECK(windHost.profileCount() == 0u);

  // Register profile on base mesh only; LOD1 and LOD2 inherit it via LodHost.
  REQUIRE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, 0.35f, 0.45f, 1.25f}));
  CHECK(windHost.hasProfiles());
  CHECK(windHost.profileCount() == 1u);

  for (const auto id : {baseId, lod1Id, lod2Id}) {
    const auto resolved = windHost.findProfile(id, &lodHost);
    REQUIRE(resolved.has_value());
    CHECK(resolved->amplitude == Catch::Approx(0.35f));
    CHECK(resolved->heightAnchor == Catch::Approx(0.45f));
    CHECK(resolved->frequencyScale == Catch::Approx(1.25f));
  }
  CHECK_FALSE(windHost.findProfile(otherId, &lodHost).has_value());

  // Attach onto DrawItems: LOD1 receives wind fields; unrelated mesh stays inert.
  DrawItem lodItem{};
  windHost.attachToDrawItem(lod1Id, lodItem, &lodHost);
  CHECK(lodItem.windAmplitude == Catch::Approx(0.35f));
  CHECK(lodItem.windHeightAnchor == Catch::Approx(0.45f));
  CHECK(lodItem.windFrequency == Catch::Approx(1.25f));

  DrawItem otherItem{};
  windHost.attachToDrawItem(otherId, otherItem, &lodHost);
  CHECK(otherItem.windAmplitude == Catch::Approx(0.0f));
  CHECK(otherItem.windHeightAnchor == Catch::Approx(0.0f));
  CHECK(otherItem.windFrequency == Catch::Approx(1.0f));

  // Replace existing profile in place.
  REQUIRE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, 0.6f, 0.2f, 1.5f}));
  CHECK(windHost.profileCount() == 1u);
  CHECK(windHost.findProfile(lod2Id, &lodHost)->amplitude == Catch::Approx(0.6f));

  // Active flag requires both positive global wind strength AND registered profiles.
  GlobalWindState activeWind{};
  activeWind.directionXZ = {1.0f, 0.0f};
  activeWind.strength = 1.0f;
  REQUIRE(windHost.setGlobalWind(activeWind));
  CHECK(windHost.isWindActive());

  // Unregister returns true once, then false; isWindActive drops to false.
  CHECK(windHost.unregisterMeshProfile(baseGuid));
  CHECK_FALSE(windHost.unregisterMeshProfile(baseGuid));
  CHECK_FALSE(windHost.unregisterMeshProfile(AssetGuid{}));
  CHECK_FALSE(windHost.isWindActive());

  // Re-register and test clearAll().
  REQUIRE(windHost.registerMeshProfile(MeshWindProfile{baseGuid, 0.25f, 0.1f, 1.0f}));
  windHost.clearAll();
  CHECK_FALSE(windHost.hasProfiles());
  CHECK(windHost.globalWind().strength == Catch::Approx(0.0f));
}
