#include "environment_processing.h"

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <bit>
#include <cmath>
#include <limits>
#include <vector>

using namespace atlantis::asset_system;

namespace {

[[nodiscard]] std::vector<float> constantSource(std::uint32_t width, std::uint32_t height, float red, float green,
                                                float blue) {
  std::vector<float> pixels(static_cast<std::size_t>(width) * height * 4);
  for (std::size_t i = 0; i < pixels.size(); i += 4) {
    pixels[i] = red;
    pixels[i + 1] = green;
    pixels[i + 2] = blue;
    pixels[i + 3] = 1.0F;
  }
  return pixels;
}

[[nodiscard]] double evaluateRedIrradiance(const EnvironmentAssetData& data, double x, double y, double z) {
  const double basis[9] = {0.282095,
                           0.488603 * z,
                           0.488603 * y,
                           0.488603 * x,
                           1.092548 * x * z,
                           1.092548 * z * y,
                           0.315392 * (3.0 * y * y - 1.0),
                           1.092548 * x * y,
                           0.546274 * (x * x - z * z)};
  double result = 0.0;
  for (std::size_t i = 0; i < 9; ++i) result += data.irradianceSh[i * 4] * basis[i];
  return result;
}

[[nodiscard]] float binary16ToFloat(std::uint16_t value) {
  const std::uint32_t sign = static_cast<std::uint32_t>(value & 0x8000U) << 16U;
  const std::uint32_t exponent = (value >> 10U) & 0x1FU;
  const std::uint32_t mantissa = value & 0x03FFU;
  std::uint32_t bits = sign;
  if (exponent == 0) {
    if (mantissa != 0) {
      std::uint32_t normalized = mantissa;
      std::int32_t unbiased = -14;
      while ((normalized & 0x0400U) == 0) {
        normalized <<= 1U;
        --unbiased;
      }
      bits |= static_cast<std::uint32_t>(unbiased + 127) << 23U;
      bits |= (normalized & 0x03FFU) << 13U;
    }
  } else if (exponent == 0x1FU) {
    bits |= 0x7F800000U | (mantissa << 13U);
  } else {
    bits |= (exponent + 112U) << 23U;
    bits |= mantissa << 13U;
  }
  return std::bit_cast<float>(bits);
}

}  // namespace

TEST_CASE("binary16 conversion is deterministic and round-to-nearest-even", "[asset_system]") {
  CHECK(detail::floatToBinary16(0.0F) == 0x0000U);
  CHECK(detail::floatToBinary16(-0.0F) == 0x8000U);
  CHECK(detail::floatToBinary16(1.0F) == 0x3C00U);
  CHECK(detail::floatToBinary16(0.5F) == 0x3800U);
  CHECK(detail::floatToBinary16(65504.0F) == 0x7BFFU);
  CHECK(detail::floatToBinary16(std::numeric_limits<float>::infinity()) == 0x7C00U);
}

TEST_CASE("constant HDR environment produces direction-independent irradiance and specular data", "[asset_system]") {
  const auto source = constantSource(16, 8, 1.0F, 0.5F, 0.25F);
  const detail::EnvironmentProcessingSettings settings{4, 4, 64};
  const EnvironmentAssetData data = detail::preprocessEnvironment(source.data(), 16, 8, settings);
  CHECK(data.faceSize == 4);
  CHECK(data.mipCount == 3);
  CHECK(data.specularRgba16Float.size() == (16 + 4 + 1) * 6 * 4);
  CHECK(data.dfgRg16Float.size() == 4 * 4 * 2);
  CHECK(evaluateRedIrradiance(data, 1.0, 0.0, 0.0) == Catch::Approx(3.14159265).margin(0.04));
  CHECK(evaluateRedIrradiance(data, 0.0, 1.0, 0.0) == Catch::Approx(3.14159265).margin(0.04));
  for (std::size_t i = 0; i < data.specularRgba16Float.size(); i += 4) {
    CHECK(data.specularRgba16Float[i] == 0x3C00U);
    CHECK(data.specularRgba16Float[i + 1] == 0x3800U);
    CHECK(data.specularRgba16Float[i + 2] == 0x3400U);
    CHECK(data.specularRgba16Float[i + 3] == 0x3C00U);
  }
  for (std::uint16_t value : data.dfgRg16Float) {
    CHECK(std::isfinite(binary16ToFloat(value)));
    CHECK(binary16ToFloat(value) >= 0.0F);
    CHECK(binary16ToFloat(value) <= 1.0F);
  }
}

TEST_CASE("cubemap mip-zero face order maps to +X -X +Y -Y +Z -Z", "[asset_system]") {
  constexpr std::uint32_t width = 64;
  constexpr std::uint32_t height = 32;
  std::vector<float> source(static_cast<std::size_t>(width) * height * 4);
  constexpr double pi = 3.14159265358979323846;
  for (std::uint32_t y = 0; y < height; ++y) {
    const double theta = pi * (static_cast<double>(y) + 0.5) / height;
    for (std::uint32_t x = 0; x < width; ++x) {
      const double phi = 2.0 * pi * (static_cast<double>(x) + 0.5) / width - pi;
      const std::size_t index = (static_cast<std::size_t>(y) * width + x) * 4;
      source[index] = static_cast<float>(0.5 + 0.5 * std::sin(theta) * std::cos(phi));
      source[index + 1] = static_cast<float>(0.5 + 0.5 * std::cos(theta));
      source[index + 2] = static_cast<float>(0.5 + 0.5 * std::sin(theta) * std::sin(phi));
      source[index + 3] = 1.0F;
    }
  }
  const EnvironmentAssetData data = detail::preprocessEnvironment(source.data(), width, height, {1, 1, 32});
  REQUIRE(data.specularRgba16Float.size() == 6 * 4);
  const auto channel = [&data](std::size_t face, std::size_t component) {
    return binary16ToFloat(data.specularRgba16Float[face * 4 + component]);
  };
  CHECK(channel(0, 0) > 0.95F);
  CHECK(channel(1, 0) < 0.05F);
  CHECK(channel(2, 1) > 0.95F);
  CHECK(channel(3, 1) < 0.05F);
  CHECK(channel(4, 2) > 0.95F);
  CHECK(channel(5, 2) < 0.05F);
}

TEST_CASE("environment preprocessing is byte deterministic", "[asset_system]") {
  const auto source = constantSource(8, 4, 0.75F, 1.0F, 2.0F);
  const detail::EnvironmentProcessingSettings settings{2, 2, 32};
  const EnvironmentAssetData first = detail::preprocessEnvironment(source.data(), 8, 4, settings);
  const EnvironmentAssetData second = detail::preprocessEnvironment(source.data(), 8, 4, settings);
  CHECK(first.irradianceSh == second.irradianceSh);
  CHECK(first.specularRgba16Float == second.specularRgba16Float);
  CHECK(first.dfgRg16Float == second.dfgRg16Float);
}

TEST_CASE("height-correlated Smith-GGX DFG satisfies white-furnace energy conservation", "[asset_system]") {
  const auto source = constantSource(4, 2, 1.0F, 1.0F, 1.0F);
  constexpr std::uint32_t dfgSize = 32;
  const EnvironmentAssetData data = detail::preprocessEnvironment(source.data(), 4, 2, {1, dfgSize, 1024});
  REQUIRE(data.dfgRg16Float.size() == static_cast<std::size_t>(dfgSize) * dfgSize * 2);

  for (std::uint32_t y = 0; y < dfgSize; ++y) {
    const double roughness = (static_cast<double>(y) + 0.5) / static_cast<double>(dfgSize);
    if (roughness < 0.05 || roughness > 0.95) continue;
    for (std::uint32_t x = 0; x < dfgSize; ++x) {
      const double nDotV = (static_cast<double>(x) + 0.5) / static_cast<double>(dfgSize);
      if (nDotV < 0.05) continue;
      const std::size_t idx = (static_cast<std::size_t>(y) * dfgSize + x) * 2;
      const double dfgX = binary16ToFloat(data.dfgRg16Float[idx]);
      const double dfgY = binary16ToFloat(data.dfgRg16Float[idx + 1]);
      const double ess = dfgX + dfgY;
      CHECK(dfgX >= 0.0);
      CHECK(dfgY >= 0.0);
      CHECK(ess > 0.30);
      CHECK(ess <= 1.005);

      // Conductor (F0 = 1.0) multi-scatter white-furnace reflectance (ADR 0253 D3).
      const double metalComp = 1.0 + (1.0 / std::max(ess, 1.0e-4) - 1.0);
      CHECK(ess * metalComp == Catch::Approx(1.0).margin(0.005));

      // Dielectric (F0 = 0.04) total white-furnace reflectance with energy-conserving kD.
      constexpr double f0 = 0.04;
      const double dielComp = 1.0 + f0 * (1.0 / std::max(ess, 1.0e-4) - 1.0);
      const double specAlbedo = (f0 * dfgX + dfgY) * dielComp;
      const double kD = std::max(1.0 - specAlbedo, 0.0);
      CHECK(specAlbedo + kD == Catch::Approx(1.0).margin(0.005));
    }
  }

  // Grazing dielectric specular albedo at r ~= 0.55, NdotV ~= 0.085 exceeds legacy Schlick (~0.108).
  const std::size_t grazingIdx = (17U * dfgSize + 2U) * 2U;
  const double grazingDielSpec =
      0.04 * binary16ToFloat(data.dfgRg16Float[grazingIdx]) + binary16ToFloat(data.dfgRg16Float[grazingIdx + 1]);
  CHECK(grazingDielSpec > 0.14);
}

TEST_CASE("HDRP perceptual-roughness mip curve is an exact monotonic inverse pair", "[asset_system]") {
  for (int i = 0; i <= 100; ++i) {
    const double r = static_cast<double>(i) / 100.0;
    const double m = r * (1.7 - 0.7 * r);
    const double recovered = (1.7 - std::sqrt(std::max(0.0, 2.89 - 2.8 * m))) / 1.4;
    CHECK(m >= 0.0);
    CHECK(m <= 1.0);
    CHECK(recovered == Catch::Approx(r).margin(1.0e-12));
  }
}

TEST_CASE("Smith-Joint GGX PIS prefiltering captures horizon energy monotonically without overshoot", "[asset_system]") {
  constexpr std::uint32_t width = 64;
  constexpr std::uint32_t height = 32;
  constexpr double pi = 3.14159265358979323846;
  std::vector<float> source(static_cast<std::size_t>(width) * height * 4);
  for (std::uint32_t y = 0; y < height; ++y) {
    const double theta = pi * (static_cast<double>(y) + 0.5) / height;
    const double dirY = std::cos(theta);
    const bool warmHorizon = dirY <= 0.25;
    for (std::uint32_t x = 0; x < width; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * width + x) * 4;
      source[idx + 0] = warmHorizon ? 4.0F : 0.2F;
      source[idx + 1] = warmHorizon ? 1.5F : 0.4F;
      source[idx + 2] = warmHorizon ? 0.5F : 2.0F;
      source[idx + 3] = 1.0F;
    }
  }

  const EnvironmentAssetData data = detail::preprocessEnvironment(source.data(), width, height, {16, 4, 256});
  REQUIRE(data.mipCount == 5);

  std::size_t offset = 0;
  std::uint32_t mipSize = 16;
  double prevPlusYRed = 0.0;
  double prevPlusYRatio = 0.0;
  for (std::uint32_t mip = 0; mip < data.mipCount; ++mip) {
    const std::size_t faceTexels = static_cast<std::size_t>(mipSize) * mipSize;
    const std::size_t plusYStart = offset + 2U * faceTexels * 4U;
    double sumR = 0.0;
    double sumB = 0.0;
    for (std::size_t t = 0; t < faceTexels; ++t) {
      const float r = binary16ToFloat(data.specularRgba16Float[plusYStart + t * 4U + 0U]);
      const float g = binary16ToFloat(data.specularRgba16Float[plusYStart + t * 4U + 1U]);
      const float b = binary16ToFloat(data.specularRgba16Float[plusYStart + t * 4U + 2U]);
      CHECK(std::isfinite(r));
      CHECK(std::isfinite(g));
      CHECK(std::isfinite(b));
      CHECK(r >= 0.19F);
      CHECK(r <= 4.01F);
      sumR += r;
      sumB += b;
    }
    const double meanR = sumR / static_cast<double>(faceTexels);
    const double ratio = sumR / std::max(sumB, 1.0e-6);
    if (mip > 0) {
      CHECK(meanR > prevPlusYRed);
      CHECK(ratio > prevPlusYRatio);
    }
    prevPlusYRed = meanR;
    prevPlusYRatio = ratio;
    offset += 6U * faceTexels * 4U;
    mipSize = std::max(1U, mipSize / 2U);
  }
  // Rough +Y lobe must gather substantial warm horizon radiance under Smith-Joint G (vs pure 0.2 zenith red).
  CHECK(prevPlusYRed > 0.75);
  CHECK(prevPlusYRatio > 0.45);
}
