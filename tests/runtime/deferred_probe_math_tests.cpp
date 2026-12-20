#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/temporal_reprojection.h>
#include <atlantis/runtime/scene_extraction.h>

#include <catch2/catch_test_macros.hpp>

#include <array>
#include <bit>
#include <cmath>
#include <cstdint>

namespace {
using Vec4 = std::array<float, 4>;
using atlantis::runtime::Mat4;

Vec4 transform(const Mat4& matrix, Vec4 value) {
  Vec4 result{};
  for (unsigned row = 0; row < 4; ++row) {
    for (unsigned column = 0; column < 4; ++column)
      result[row] += matrix[column * 4 + row] * value[column];
  }
  return result;
}
}

TEST_CASE("Opaque probe inverts the registered camera at pixel centers", "[runtime][opaque-probe]") {
  const Mat4 world{0.9304084F, 0.0F, 0.3665245F, 0.0F, 0.0734027F, 0.9797414F, -0.1863300F, 0.0F,
                   -0.3590992F, 0.2002669F, 0.9115596F, 0.0F, -1.3811182F, 2.3853681F, 3.1399017F, 1.0F};
  const auto camera = atlantis::runtime::extractCameraMatrices(world, 0.80285146F, 0.05F, 100.0F, 1920.0F / 1080.0F);
  REQUIRE(camera.isOk());
  const auto& value = camera.value();
  const auto inverse = atlantis::renderer::inverseRelativeProjection(value.view, value.projection);

  for (const auto sample : std::array{
           Vec4{950.5F, 649.5F, 0.98916125F, 1.0F}, Vec4{20.5F, 90.5F, 0.998F, 1.0F},
           Vec4{1888.5F, 1001.5F, 0.52F, 1.0F}}) {
    const Vec4 clip{2.0F * sample[0] / 1920.0F - 1.0F, 2.0F * sample[1] / 1080.0F - 1.0F, sample[2], 1.0F};
    const float distance = value.projection[14] / (clip[2] + value.projection[10]);
    REQUIRE(distance > 0.0F);
    auto relative = transform(inverse, {clip[0], clip[1], 0.0F, 1.0F});
    for (float& component : relative) component *= distance;
    // Reproject the reconstructed displacement before adding the translation.
    // A second subtraction of the camera position loses bits near the near plane.
    auto eye = transform(value.view, relative);
    eye[3] = 1.0F;
    const auto projected = transform(value.projection, eye);
    CHECK(std::abs((projected[0] / projected[3] * 0.5F + 0.5F) * 1920.0F - sample[0]) <= 0.1F);
    CHECK(std::abs((projected[1] / projected[3] * 0.5F + 0.5F) * 1080.0F - sample[1]) <= 0.1F);
    const auto actual = std::bit_cast<std::int32_t>(projected[2] / projected[3]);
    const auto expected = std::bit_cast<std::int32_t>(sample[2]);
    CHECK(std::abs(actual - expected) <= 2);
  }
}

TEST_CASE("Deferred reprojection and AO coverage enclose every TAA phase", "[runtime][opaque-probe][taa]") {
  using namespace atlantis::runtime;
  constexpr float width = 1920.0F;
  constexpr float height = 1080.0F;
  const Mat4 world{0.9304084F, 0.0F, 0.3665245F, 0.0F, 0.0734027F, 0.9797414F, -0.1863300F, 0.0F,
                   -0.3590992F, 0.2002669F, 0.9115596F, 0.0F, -1.3811182F, 2.3853681F, 3.1399017F, 1.0F};
  const auto camera = extractCameraMatrices(world, 0.80285146F, 0.05F, 100.0F, width / height);
  REQUIRE(camera.isOk());
  static_assert(sizeof(atlantis::renderer::TemporalResolveConstants) == 112);
  CHECK(atlantis::renderer::kTemporalJitterAmplitude == 1.0F);
  const auto padded = atlantis::renderer::temporalFrustumClip(camera.value().projection, width, height);

  for (unsigned phase = 1; phase <= 8; ++phase) {
    auto current = camera.value();
    const float jx = atlantis::renderer::kTemporalJitterAmplitude *
                     (atlantis::renderer::temporalHalton(phase, 2) - 0.4453125F);
    const float jy = atlantis::renderer::kTemporalJitterAmplitude *
                     (atlantis::renderer::temporalHalton(phase, 3) - 0.5000000F);
    CHECK(std::abs(jx) < 0.5F);
    CHECK(std::abs(jy) < 0.5F);
    current.projection[8] -= 2.0F * jx / width;
    current.projection[9] -= 2.0F * jy / height;
    const auto inverse = atlantis::renderer::offsetRelativeProjection(
        atlantis::renderer::inverseRelativeProjection(current.view, current.projection), current.projection);
    for (float x : {-1.0F, 1.0F}) {
      for (float y : {-1.0F, 1.0F}) {
        auto eye = transform(current.view, transform(inverse, {x, y, 0.0F, 1.0F}));
        eye[3] = 1.0F;
        const auto pixel = transform(current.projection, eye);
        CHECK(std::abs(pixel[0] / pixel[3] - x) * width * 0.5F < 0.003F);
        CHECK(std::abs(pixel[1] / pixel[3] - y) * height * 0.5F < 0.003F);
        const auto conservative = transform(padded, eye);
        CHECK(std::abs(conservative[0]) <= conservative[3]);
        CHECK(std::abs(conservative[1]) <= conservative[3]);
      }
    }
  }
}
