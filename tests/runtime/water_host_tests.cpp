#include <atlantis/runtime/water_host.h>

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
  static_assert(sizeof(WaterSurfaceGpuRecord) == 192);
  static_assert(sizeof(WaterSurfacePushConstants) == 80);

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
