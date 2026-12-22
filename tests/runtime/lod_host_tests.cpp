// Spec 0283 R3 / ADR 0320: GPU-independent unit tests for Runtime LodHost validation,
// group registration/replacement/unregistration, per-entity hysteresis slots, and stats.

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/runtime/lod_host.h>
#include <atlantis/world/scene_instantiation.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <limits>
#include <vector>

namespace {

using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::assetKey;
using atlantis::asset_system::parseAssetGuid;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FrameDrawStats;
using atlantis::renderer::kInvalidLodHysteresisSlot;
using atlantis::renderer::MeshLodGroup;
using atlantis::runtime::LodHost;
using atlantis::runtime::MeshLodGroupRegistration;
using atlantis::world::ecs::EntityId;

[[nodiscard]] AssetGuid makeGuid(const char* text) {
  auto parsed = parseAssetGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

}  // namespace

TEST_CASE("Spec 0283: LodHost validates registration parameters and global bias bounds", "[runtime][lod_host]") {
  const AssetGuid g0 = makeGuid("11111111-1111-4111-8111-111111111111");
  const AssetGuid g1 = makeGuid("22222222-2222-4222-8222-222222222222");
  const AssetGuid g2 = makeGuid("33333333-3333-4333-8333-333333333333");

  MeshLodGroupRegistration reg{};
  reg.baseMeshGuid = g0;
  reg.levelMeshGuids = {g0, g1, g2, AssetGuid{}};
  reg.minScreenHeights = {0.15f, 0.05f, 0.0f, 0.0f};
  reg.levelCount = 3;
  reg.shadowLodBias = 1;
  reg.hysteresis = 0.02f;
  reg.cullScreenHeight = 0.01f;
  reg.boundingRadiusOverride = 1.2f;
  CHECK(LodHost::validateRegistration(reg));

  // Nil base GUID rejected
  auto bad = reg;
  bad.baseMeshGuid = AssetGuid{};
  CHECK_FALSE(LodHost::validateRegistration(bad));

  // levelCount 0 or > 4 rejected
  bad = reg;
  bad.levelCount = 0;
  CHECK_FALSE(LodHost::validateRegistration(bad));
  bad.levelCount = 5;
  CHECK_FALSE(LodHost::validateRegistration(bad));

  // Nil level mesh GUID rejected
  bad = reg;
  bad.levelMeshGuids[2] = AssetGuid{};
  CHECK_FALSE(LodHost::validateRegistration(bad));

  // Ascending (non-descending) thresholds rejected
  bad = reg;
  bad.minScreenHeights = {0.05f, 0.15f, 0.0f, 0.0f};
  CHECK_FALSE(LodHost::validateRegistration(bad));

  // Negative / NaN / out-of-range hysteresis, cull, radius, or shadowLodBias rejected
  bad = reg;
  bad.hysteresis = -0.01f;
  CHECK_FALSE(LodHost::validateRegistration(bad));
  bad.hysteresis = 0.6f;
  CHECK_FALSE(LodHost::validateRegistration(bad));
  bad = reg;
  bad.cullScreenHeight = std::numeric_limits<float>::quiet_NaN();
  CHECK_FALSE(LodHost::validateRegistration(bad));
  bad = reg;
  bad.shadowLodBias = 4;
  CHECK_FALSE(LodHost::validateRegistration(bad));

  CHECK(LodHost::validateGlobalBias(0.0f, -1));
  CHECK(LodHost::validateGlobalBias(2.5f, 2));
  CHECK_FALSE(LodHost::validateGlobalBias(9.0f, -1));
  CHECK_FALSE(LodHost::validateGlobalBias(std::numeric_limits<float>::infinity(), -1));
  CHECK_FALSE(LodHost::validateGlobalBias(0.0f, -2));
  CHECK_FALSE(LodHost::validateGlobalBias(0.0f, 4));
}

TEST_CASE("Spec 0283: LodHost tracks groups, pins, hysteresis slots, camera params, and frame stats", "[runtime][lod_host]") {
  LodHost host;
  CHECK_FALSE(host.hasGroups());
  CHECK(host.groupCount() == 0U);

  const auto baseId = assetKey(makeGuid("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
  const auto lod1Id = assetKey(makeGuid("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"));
  const auto lod2Id = assetKey(makeGuid("cccccccc-cccc-4ccc-8ccc-cccccccccccc"));

  MeshLodGroup g{};
  g.levelCount = 2;
  g.hysteresis = 0.02f;
  const auto prev0 = host.registerResolvedGroup(baseId, g, {baseId, lod1Id});
  CHECK(prev0.empty());
  CHECK(host.hasGroups());
  CHECK(host.groupCount() == 1U);
  REQUIRE(host.findGroup(baseId) != nullptr);
  CHECK(host.findGroup(baseId)->levelCount == 2U);

  // Attaching to DrawItem assigns stable pointer to hysteresis slot when trackHysteresis == true.
  atlantis::world::BakedScene scene;
  const EntityId e1 = scene.world.createEntity();
  const EntityId e2 = scene.world.createEntity();
  DrawItem item1{};
  DrawItem item2{};
  host.attachToDrawItem(e1, baseId, item1, true);
  host.attachToDrawItem(e2, baseId, item2, true);
  REQUIRE(item1.lodGroup == host.findGroup(baseId));
  REQUIRE(item1.lodHysteresisSlot != nullptr);
  REQUIRE(item2.lodHysteresisSlot != nullptr);
  CHECK(item1.lodHysteresisSlot != item2.lodHysteresisSlot);
  CHECK(*item1.lodHysteresisSlot == kInvalidLodHysteresisSlot);
  *item1.lodHysteresisSlot = 1U;

  // Capture mode (trackHysteresis == false) attaches group without mutating/creating hysteresis slot.
  DrawItem captureItem{};
  host.attachToDrawItem(e1, baseId, captureItem, false);
  CHECK(captureItem.lodGroup == host.findGroup(baseId));
  CHECK(captureItem.lodHysteresisSlot == nullptr);

  // Replacement returns old pinned IDs and resets hysteresis slots.
  MeshLodGroup gReplaced{};
  gReplaced.levelCount = 3;
  const auto prev1 = host.registerResolvedGroup(baseId, gReplaced, {baseId, lod1Id, lod2Id});
  REQUIRE(prev1.size() == 2U);
  CHECK(prev1[0] == baseId);
  CHECK(prev1[1] == lod1Id);
  CHECK(host.findGroup(baseId)->levelCount == 3U);

  // Global bias & camera params propagation
  REQUIRE(host.setGlobalBias(1.25f, 2));
  const std::array<float, 16> proj{1.5f, 0, 0, 0, 0, -2.4f, 0, 0, 0, 0, -1, -1, 0, 0, -0.2f, 0};
  const auto cam = host.makeCameraParams({3.0f, 4.0f, 5.0f}, proj);
  CHECK(cam.projectionYScale == Catch::Approx(2.4f));
  CHECK(cam.lodBias == Catch::Approx(1.25f));
  CHECK(cam.forcedLod == 2);

  // Frame stats recording
  FrameDrawStats drawStats{};
  drawStats.primaryLodCounts = {4U, 8U, 12U, 0U};
  drawStats.primaryLodCulled = 3U;
  host.recordFrameStats(drawStats);
  const auto st = host.stats();
  CHECK(st.registeredGroups == 1U);
  CHECK(st.primaryLodCounts == std::array<std::uint32_t, 4>{4U, 8U, 12U, 0U});
  CHECK(st.primaryLodCulled == 3U);
  CHECK(st.globalLodBias == Catch::Approx(1.25f));
  CHECK(st.forcedLod == 2);

  // Unregister returns released pins and zeroes stats when empty.
  std::vector<atlantis::asset_system::AssetId> released;
  CHECK(host.unregisterGroup(baseId, released));
  REQUIRE(released.size() == 3U);
  CHECK_FALSE(host.hasGroups());
  CHECK(host.stats().registeredGroups == 0U);
  CHECK(host.stats().primaryLodCounts[0] == 0U);
  CHECK_FALSE(host.unregisterGroup(baseId, released));
}
