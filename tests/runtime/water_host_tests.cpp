#include <atlantis/runtime/water_host.h>

#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/planar_reflection.h>

#include <cmath>
#include <limits>
#include <vector>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

using atlantis::renderer::WaterSurfaceGpuRecord;
using atlantis::renderer::WaterSurfacePushConstants;
using atlantis::runtime::WaterHost;
using atlantis::runtime::WaterSurfaceCommand;

namespace {

std::array<float, 16> makePerspective(float fovYRad, float aspect, float nearZ, float farZ) {
  const float f = 1.0f / std::tan(fovYRad * 0.5f);
  return {
      f / aspect, 0.0f, 0.0f, 0.0f,
      0.0f, -f, 0.0f, 0.0f,
      0.0f, 0.0f, farZ / (nearZ - farZ), -1.0f,
      0.0f, 0.0f, (farZ * nearZ) / (nearZ - farZ), 0.0f,
  };
}

std::array<float, 16> makeIdentity() {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
}

}  // namespace

TEST_CASE("WaterHost validates water surface commands atomically and enforces capacity", "[runtime][water]") {
  static_assert(sizeof(WaterSurfaceGpuRecord) == 240);
  static_assert(sizeof(WaterSurfacePushConstants) == 96);
  static_assert(sizeof(atlantis::renderer::DeferredFrameConstants) == 128);

  WaterHost host;
  CHECK(!host.hasWaterSurfaces());
  CHECK(host.waterSurfaceCount() == 0u);

  WaterSurfaceCommand valid{};
  valid.position = {0.0f, -1.5f, -12.0f};
  valid.halfExtents = {20.0f, 20.0f};
  REQUIRE(host.setWaterSurfaces(std::span(&valid, 1)));
  CHECK(host.hasWaterSurfaces());
  CHECK(host.waterSurfaceCount() == 1u);

  // Exceeding capacity fails atomically without altering existing surfaces.
  std::vector<WaterSurfaceCommand> tooMany(WaterHost::kMaxWaterSurfaces + 1u, valid);
  CHECK(!host.setWaterSurfaces(tooMany));
  CHECK(host.waterSurfaceCount() == 1u);

  // Non-positive halfExtents rejected atomically.
  WaterSurfaceCommand badExtent = valid;
  badExtent.halfExtents = {0.0f, 10.0f};
  CHECK(!host.setWaterSurfaces(std::span(&badExtent, 1)));
  CHECK(host.waterSurfaceCount() == 1u);

  // Non-finite field rejected atomically.
  WaterSurfaceCommand badNan = valid;
  badNan.timeSeconds = std::numeric_limits<float>::quiet_NaN();
  CHECK(!host.setWaterSurfaces(std::span(&badNan, 1)));
  CHECK(host.waterSurfaceCount() == 1u);

  // Out-of-range maxOpacity / fresnelBias / roughness rejected atomically.
  WaterSurfaceCommand badOpacity = valid;
  badOpacity.maxOpacity = 1.2f;
  CHECK(!host.setWaterSurfaces(std::span(&badOpacity, 1)));
  WaterSurfaceCommand badFresnel = valid;
  badFresnel.fresnelBias = -0.1f;
  CHECK(!host.setWaterSurfaces(std::span(&badFresnel, 1)));
  WaterSurfaceCommand badRough = valid;
  badRough.roughness = 1.5f;
  CHECK(!host.setWaterSurfaces(std::span(&badRough, 1)));
  // Spec 0314 reflection parameter range validation (atomic rejection).
  WaterSurfaceCommand badReflStrength = valid;
  badReflStrength.reflectionStrength = 1.25f;
  CHECK(!host.setWaterSurfaces(std::span(&badReflStrength, 1)));
  WaterSurfaceCommand badReflDist = valid;
  badReflDist.reflectionMaxDistance = 0.0f;
  CHECK(!host.setWaterSurfaces(std::span(&badReflDist, 1)));
  WaterSurfaceCommand badReflThick = valid;
  badReflThick.reflectionThickness = -0.5f;
  CHECK(!host.setWaterSurfaces(std::span(&badReflThick, 1)));
  WaterSurfaceCommand badReflDistort = valid;
  badReflDistort.reflectionDistortion = 1.1f;
  CHECK(!host.setWaterSurfaces(std::span(&badReflDistort, 1)));
  CHECK(host.waterSurfaceCount() == 1u);

  // Valid reflection parameters pack verbatim into WaterSurfaceGpuRecord::reflectionParams.
  WaterSurfaceCommand reflective = valid;
  reflective.reflectionStrength = 0.85f;
  reflective.reflectionMaxDistance = 75.0f;
  reflective.reflectionThickness = 1.6f;
  reflective.reflectionDistortion = 0.25f;
  REQUIRE(host.setWaterSurfaces(std::span(&reflective, 1)));
  const auto packed = host.buildPreparedRecords(std::nullopt);
  REQUIRE(packed.size() == 1u);
  CHECK(packed[0].reflectionParams[0] == Catch::Approx(0.85f));
  CHECK(packed[0].reflectionParams[1] == Catch::Approx(75.0f));
  CHECK(packed[0].reflectionParams[2] == Catch::Approx(1.6f));
  CHECK(packed[0].reflectionParams[3] == Catch::Approx(0.25f));

  host.clearWaterSurfaces();
  CHECK(!host.hasWaterSurfaces());
  CHECK(host.waterSurfaceCount() == 0u);
}

TEST_CASE("WaterHost composes surface transform, sorts by sortOrder, and frustum-culls cleanly", "[runtime][water]") {
  WaterHost host;

  std::array<float, 16> m{};
  WaterHost::composeSurfaceTransform({4.0f, -2.5f, 8.0f}, {0.0f, 0.0f, 0.0f}, {15.0f, 25.0f}, m);
  CHECK(m[0] == Catch::Approx(30.0f));
  CHECK(m[5] == Catch::Approx(1.0f));
  CHECK(m[10] == Catch::Approx(50.0f));
  CHECK(m[12] == Catch::Approx(4.0f));
  CHECK(m[13] == Catch::Approx(-2.5f));
  CHECK(m[14] == Catch::Approx(8.0f));

  WaterSurfaceCommand front{};
  front.position = {0.0f, 0.0f, -10.0f};
  front.halfExtents = {4.0f, 4.0f};
  front.sortOrder = 5;
  front.timeSeconds = 2.0f;

  WaterSurfaceCommand back{};
  back.position = {0.0f, 0.0f, -15.0f};
  back.halfExtents = {4.0f, 4.0f};
  back.sortOrder = -3;
  back.timeSeconds = 1.0f;

  WaterSurfaceCommand behindCamera{};
  behindCamera.position = {0.0f, 0.0f, 40.0f};
  behindCamera.halfExtents = {2.0f, 2.0f};
  behindCamera.sortOrder = 0;

  const std::array<WaterSurfaceCommand, 3> cmds{front, back, behindCamera};
  REQUIRE(host.setWaterSurfaces(cmds));

  // Unculled: all 3 present, ordered by sortOrder (-3, 0, 5).
  const auto all = host.buildPreparedRecords(std::nullopt);
  REQUIRE(all.size() == 3u);
  CHECK(all[0].lightingAndTime[2] == Catch::Approx(1.0f));  // sortOrder -3
  CHECK(all[2].lightingAndTime[2] == Catch::Approx(2.0f));  // sortOrder 5

  // Frustum culled from camera at origin looking down -Z: behindCamera is culled.
  const auto clip = atlantis::renderer::cameraViewProjection(makeIdentity(), makePerspective(1.0f, 1.0f, 0.1f, 100.0f));
  const auto visible = host.buildPreparedRecords(clip);
  REQUIRE(visible.size() == 2u);
  CHECK(visible[0].surfaceToWorld[14] == Catch::Approx(-15.0f));
  CHECK(visible[1].surfaceToWorld[14] == Catch::Approx(-10.0f));
}

TEST_CASE("Spec 0335: WaterHost manages textures, batches, planar requests, and wetness bounds",
          "[runtime][water][spec0335]") {
  WaterHost host;
  const std::array<std::uint8_t, 16> px2x2{
      128, 128, 255, 255, 128, 128, 255, 255,
      128, 128, 255, 255, 128, 128, 255, 255,
  };
  CHECK(!host.registerTextureRgba8(0u, 2u, px2x2).has_value());
  CHECK(!host.registerTextureRgba8(2u, 2u, std::span<const std::uint8_t>(px2x2.data(), 8u)).has_value());

  const auto h1 = host.registerTextureRgba8(2u, 2u, px2x2, true);
  const auto h2 = host.registerTextureRgba8(2u, 2u, px2x2, false);
  REQUIRE((h1.has_value() && h2.has_value()));
  CHECK(host.isValidTextureHandle(*h1));
  CHECK(host.liveTextureCount() == 2u);

  // Stale handle invalidation & generation bump on slot reuse.
  REQUIRE(host.releaseTexture(*h1));
  CHECK(!host.isValidTextureHandle(*h1));
  CHECK(!host.releaseTexture(*h1));
  CHECK(host.liveTextureCount() == 1u);
  const auto h1Reused = host.registerTextureRgba8(2u, 2u, px2x2, true);
  REQUIRE(h1Reused.has_value());
  CHECK(*h1Reused != *h1);

  WaterSurfaceCommand base{};
  base.position = {10.0f, 1.25f, -20.0f};
  base.halfExtents = {15.0f, 30.0f};
  base.normalMapTextureHandle = *h1Reused;
  base.normalMapStrength = 0.45f;
  base.planarReflectionStrength = 0.85f;
  base.wetnessHeightMeters = 0.75f;
  base.wetnessDarkening = 0.50f;
  base.wetnessRoughnessCap = 0.14f;
  base.causticsStrength = 0.30f;
  REQUIRE(host.setWaterSurfaces(std::span(&base, 1)));

  // Atomic validation rejects invalid Spec 0335 ranges & stale handles without clobbering active surfaces.
  WaterSurfaceCommand bad = base;
  bad.normalMapTextureHandle = *h1;  // released stale handle
  CHECK(!host.setWaterSurfaces(std::span(&bad, 1)));
  bad = base;
  bad.normalMapStrength = 2.5f;
  CHECK(!host.setWaterSurfaces(std::span(&bad, 1)));
  bad = base;
  bad.planarReflectionStrength = 1.2f;
  CHECK(!host.setWaterSurfaces(std::span(&bad, 1)));
  bad = base;
  bad.wetnessDarkening = 0.95f;
  CHECK(!host.setWaterSurfaces(std::span(&bad, 1)));
  bad = base;
  bad.wetnessRoughnessCap = 0.01f;
  CHECK(!host.setWaterSurfaces(std::span(&bad, 1)));
  CHECK(host.waterSurfaceCount() == 1u);

  // Batch coalescing + planar/wetness selection (tilted surface skipped for planar reflection).
  WaterSurfaceCommand sameTex = base;
  sameTex.sortOrder = 1;
  WaterSurfaceCommand diffFlow = base;
  diffFlow.sortOrder = 2;
  diffFlow.flowMapTextureHandle = *h2;
  WaterSurfaceCommand tilted = base;
  tilted.sortOrder = -5;
  tilted.eulerRadians = {0.3f, 0.0f, 0.0f};
  tilted.wetnessHeightMeters = 0.0f;
  const std::array<WaterSurfaceCommand, 4> cmds{diffFlow, sameTex, tilted, base};
  REQUIRE(host.setWaterSurfaces(cmds));

  const auto cpu = host.buildPreparedBatches(std::nullopt);
  REQUIRE(cpu.records.size() == 4u);
  REQUIRE(cpu.batches.size() == 2u);  // tilted + base + sameTex share (h1Reused, 0); diffFlow has (h1Reused, h2)
  CHECK(cpu.batches[0].firstInstance == 0u);
  CHECK(cpu.batches[0].instanceCount == 3u);
  CHECK(cpu.batches[1].firstInstance == 3u);
  CHECK(cpu.batches[1].instanceCount == 1u);
  CHECK(cpu.records[1].normalMapParams[1] == Catch::Approx(0.45f));
  CHECK(cpu.records[1].flowMapParams[3] == Catch::Approx(0.30f));
  CHECK(cpu.records[1].planarAndCausticsParams[0] == Catch::Approx(0.85f));

  const auto planarReq = host.primaryPlanarRequest();
  REQUIRE(planarReq.has_value());
  CHECK(planarReq->waterLevelY == Catch::Approx(1.25f));

  const auto wet = host.primaryWetnessState();
  CHECK(wet.waterLevelY == Catch::Approx(1.25f));
  CHECK(wet.heightMeters == Catch::Approx(0.75f));
  CHECK(wet.minX == Catch::Approx(-5.0f));
  CHECK(wet.maxX == Catch::Approx(25.0f));
  CHECK(wet.minZ == Catch::Approx(-50.0f));
  CHECK(wet.maxZ == Catch::Approx(10.0f));

  // Spec 0360: rainRippleIntensity packs into planarAndCausticsParams[3] (0.0 default, clamped [0, 2]).
  CHECK(cpu.records[0].planarAndCausticsParams[3] == Catch::Approx(0.0f));
  const auto rainy = host.buildPreparedBatches(std::nullopt, 1.35f);
  REQUIRE(rainy.records.size() == 4u);
  CHECK(rainy.records[0].planarAndCausticsParams[3] == Catch::Approx(1.35f));
  CHECK(rainy.records[3].planarAndCausticsParams[3] == Catch::Approx(1.35f));
  const auto clampedRain = host.buildPreparedRecords(std::nullopt, 5.0f);
  CHECK(clampedRain[0].planarAndCausticsParams[3] == Catch::Approx(2.0f));
}
