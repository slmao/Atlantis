#include <atlantis/runtime/ui_render_host.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <limits>
#include <vector>

namespace {
using namespace atlantis::runtime;
using atlantis::renderer::UiBatchBlendMode;
using atlantis::renderer::UiVertex;
}  // namespace

TEST_CASE("UiRenderHost generational texture handles and atomic batch validation", "[runtime][ui]") {
  UiRenderHost host;
  CHECK(!host.hasBatches());
  CHECK(host.isValidTextureHandle(0u));
  CHECK(host.liveTextureCount() == 0u);

  const std::vector<std::uint8_t> rgba(4u * 4u * 4u, 255u);
  const auto h1 = host.registerTextureRgba8(4u, 4u, rgba, false);
  REQUIRE(h1.has_value());
  CHECK(*h1 != 0u);
  CHECK(host.isValidTextureHandle(*h1));
  CHECK(host.liveTextureCount() == 1u);

  // Release invalidates old handle; re-registration increments generation.
  REQUIRE(host.releaseTexture(*h1));
  CHECK(!host.isValidTextureHandle(*h1));
  CHECK(!host.releaseTexture(*h1));
  const auto h2 = host.registerTextureRgba8(4u, 4u, rgba, true);
  REQUIRE(h2.has_value());
  CHECK(*h2 != *h1);
  CHECK(host.isValidTextureHandle(*h2));

  const std::vector<UiVertex> verts = {
      {0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f, 1.0f},
      {100.0f, 0.0f, 1.0f, 0.0f, 1.0f, 1.0f, 1.0f, 1.0f},
      {100.0f, 50.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f},
      {0.0f, 50.0f, 0.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f},
  };
  const std::vector<std::uint32_t> idxs = {0u, 1u, 2u, 0u, 2u, 3u};
  const std::vector<UiSubmittedBatch> okBatches = {
      {.firstIndex = 0u, .indexCount = 6u, .textureHandle = *h2, .blendMode = UiBatchBlendMode::AlphaBlend,
       .clipX = 0, .clipY = 0, .clipWidth = 1280u, .clipHeight = 720u},
  };
  REQUIRE(host.submitBatches({1280u, 720u}, verts, idxs, okBatches));
  CHECK(host.hasBatches());

  // NaN vertex and stale handle must fail without clearing prior valid batches.
  auto badVerts = verts;
  badVerts[0].x = std::numeric_limits<float>::quiet_NaN();
  CHECK(!host.submitBatches({1280u, 720u}, badVerts, idxs, okBatches));
  CHECK(host.hasBatches());

  auto staleBatches = okBatches;
  staleBatches[0].textureHandle = *h1;
  CHECK(!host.submitBatches({1280u, 720u}, verts, idxs, staleBatches));
  CHECK(host.hasBatches());

  // Empty submission clears batches cleanly.
  REQUIRE(host.submitBatches({1280u, 720u}, {}, {}, {}));
  CHECK(!host.hasBatches());

  // Safe area defaults to zero and honors overrides.
  CHECK(host.safeAreaInsets().left == Catch::Approx(0.0f));
  host.setSafeAreaInsetsOverride(SafeAreaInsets{88.0f, 0.0f, 88.0f, 34.0f});
  CHECK(host.safeAreaInsets().left == Catch::Approx(88.0f));
  CHECK(host.safeAreaInsets().bottom == Catch::Approx(34.0f));
  host.setSafeAreaInsetsOverride(std::nullopt);
  CHECK(host.safeAreaInsets().left == Catch::Approx(0.0f));
}

TEST_CASE("UiRenderHost::planGroups splits >7 distinct textures and blend mode changes in order", "[runtime][ui]") {
  std::vector<UiSubmittedBatch> batches;
  for (std::uint32_t i = 1u; i <= 9u; ++i) {
    batches.push_back(UiSubmittedBatch{
        .firstIndex = 0u, .indexCount = 6u, .textureHandle = i, .blendMode = UiBatchBlendMode::AlphaBlend,
        .clipX = 0, .clipY = 0, .clipWidth = 1920u, .clipHeight = 1080u});
  }
  batches.push_back(UiSubmittedBatch{
      .firstIndex = 0u, .indexCount = 6u, .textureHandle = 1u, .blendMode = UiBatchBlendMode::PremultipliedAlpha,
      .clipX = 10, .clipY = 10, .clipWidth = 200u, .clipHeight = 100u});

  const auto groups = UiRenderHost::planGroups(batches, {1920u, 1080u});
  REQUIRE(groups.size() == 3u);
  CHECK(groups[0].blendMode == UiBatchBlendMode::AlphaBlend);
  CHECK(groups[0].commands.size() == 7u);
  CHECK(groups[1].blendMode == UiBatchBlendMode::AlphaBlend);
  CHECK(groups[1].commands.size() == 2u);
  CHECK(groups[2].blendMode == UiBatchBlendMode::PremultipliedAlpha);
  CHECK(groups[2].commands.size() == 1u);
}
