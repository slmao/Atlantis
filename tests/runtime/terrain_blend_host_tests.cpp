#include <atlantis/runtime/terrain_blend_host.h>

#include <limits>
#include <vector>

#include <catch2/catch_test_macros.hpp>

using atlantis::renderer::TerrainBaseBlendPushConstants;
using atlantis::runtime::TerrainBaseBlendConfig;
using atlantis::runtime::TerrainBlendHost;

TEST_CASE("TerrainBlendHost validates config and pixel buffers atomically", "[runtime][terrain_blend]") {
  static_assert(sizeof(TerrainBaseBlendPushConstants) == 112);

  TerrainBlendHost host;
  CHECK(!host.hasBaseBlend());

  TerrainBaseBlendConfig cfg{};
  cfg.boundsMinXZ = {-100.0f, -80.0f};
  cfg.boundsMaxXZ = {100.0f, 80.0f};
  cfg.heightMinY = -4.0f;
  cfg.heightMaxY = 16.0f;
  cfg.blendHeightMeters = 0.75f;
  cfg.blendStrength = 0.85f;
  cfg.noiseScale = 0.4f;
  cfg.contactDarkening = 0.25f;
  cfg.width = 4;
  cfg.height = 4;

  const std::vector<std::uint8_t> pixels(4u * 4u * 4u, 128u);
  REQUIRE(host.setBaseBlend(cfg, pixels, pixels));
  CHECK(host.hasBaseBlend());
  CHECK(host.config().width == 4u);
  CHECK(host.config().blendHeightMeters == 0.75f);

  // Invalid dimensions, inverted bounds, NaN, and buffer mismatch fail atomically without clearing active state.
  TerrainBaseBlendConfig badBounds = cfg;
  badBounds.boundsMinXZ[0] = 100.0f;
  CHECK(!host.setBaseBlend(badBounds, pixels, pixels));
  CHECK(host.hasBaseBlend());

  TerrainBaseBlendConfig badHeight = cfg;
  badHeight.heightMinY = 20.0f;
  CHECK(!host.setBaseBlend(badHeight, pixels, pixels));

  TerrainBaseBlendConfig badNan = cfg;
  badNan.blendStrength = std::numeric_limits<float>::quiet_NaN();
  CHECK(!host.setBaseBlend(badNan, pixels, pixels));

  TerrainBaseBlendConfig badDim = cfg;
  badDim.width = TerrainBlendHost::kMaxDimension + 1u;
  CHECK(!host.setBaseBlend(badDim, pixels, pixels));

  const std::vector<std::uint8_t> shortPixels(4u, 0u);
  CHECK(!host.setBaseBlend(cfg, shortPixels, pixels));
  CHECK(!host.setBaseBlend(cfg, pixels, shortPixels));
  CHECK(host.hasBaseBlend());

  host.clearBaseBlend();
  CHECK(!host.hasBaseBlend());
}
