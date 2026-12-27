#include <atlantis/runtime/foliage_field_host.h>

#include <limits>
#include <vector>

#include <catch2/catch_test_macros.hpp>

using atlantis::renderer::FoliageDrawIndexedIndirectCommand;
using atlantis::renderer::FoliageFieldUniformGpu;
using atlantis::renderer::FoliageInstanceGpu;
using atlantis::renderer::FoliageScatterPushConstants;
using atlantis::renderer::FoliageSpeciesGpu;
using atlantis::runtime::FoliageFieldConfig;
using atlantis::runtime::FoliageFieldHost;

TEST_CASE("FoliageFieldHost validates config, species, and pixel buffers atomically", "[runtime][foliage_scatter]") {
  static_assert(sizeof(FoliageSpeciesGpu) == 64);
  static_assert(sizeof(FoliageFieldUniformGpu) == 400);
  static_assert(sizeof(FoliageInstanceGpu) == 32);
  static_assert(sizeof(FoliageDrawIndexedIndirectCommand) == 20);
  static_assert(sizeof(FoliageScatterPushConstants) == 32);

  FoliageFieldHost host;
  CHECK(!host.hasFoliageField());

  FoliageFieldConfig cfg{};
  cfg.boundsMinXZ = {-112.0f, -88.0f};
  cfg.boundsMaxXZ = {112.0f, 88.0f};
  cfg.heightMinY = -3.0f;
  cfg.heightMaxY = 12.0f;
  cfg.gridSpacingMeters = 0.65f;
  cfg.gridHalfCells = 128u;
  cfg.maxInstances = 65536u;
  cfg.width = 4u;
  cfg.height = 4u;
  cfg.species[1].bladeStyle = 1u;
  cfg.species[2].bladeStyle = 2u;
  cfg.species[3].bladeStyle = 3u;

  const std::vector<std::uint8_t> pixels(4u * 4u * 4u, 180u);
  REQUIRE(host.setFoliageField(cfg, pixels, pixels, pixels));
  CHECK(host.hasFoliageField());
  CHECK(host.config().maxInstances == 65536u);

  // Invalid bounds, spacing, hard cap, blade style, NaN, and buffer sizes reject atomically.
  FoliageFieldConfig badBounds = cfg;
  badBounds.boundsMinXZ[0] = 112.0f;
  CHECK(!host.setFoliageField(badBounds, pixels, pixels, pixels));

  FoliageFieldConfig badSpacing = cfg;
  badSpacing.gridSpacingMeters = 0.05f;
  CHECK(!host.setFoliageField(badSpacing, pixels, pixels, pixels));

  FoliageFieldConfig badCap = cfg;
  badCap.maxInstances = FoliageFieldHost::kMaxInstancesHardCap + 1u;
  CHECK(!host.setFoliageField(badCap, pixels, pixels, pixels));

  FoliageFieldConfig badStyle = cfg;
  badStyle.species[2].bladeStyle = 4u;
  CHECK(!host.setFoliageField(badStyle, pixels, pixels, pixels));

  FoliageFieldConfig badNan = cfg;
  badNan.species[0].windAmplitude = std::numeric_limits<float>::quiet_NaN();
  CHECK(!host.setFoliageField(badNan, pixels, pixels, pixels));

  const std::vector<std::uint8_t> shortBuf(8u, 0u);
  CHECK(!host.setFoliageField(cfg, shortBuf, pixels, pixels));
  CHECK(!host.setFoliageField(cfg, pixels, shortBuf, pixels));
  CHECK(!host.setFoliageField(cfg, pixels, pixels, shortBuf));
  CHECK(host.hasFoliageField());

  host.clearFoliageField();
  CHECK(!host.hasFoliageField());
}
