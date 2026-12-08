#include "../../src/runtime/src/deferred_probe_math.h"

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
  const auto inverse = atlantis::runtime::inverseProbeRelativeProjection(value);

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
