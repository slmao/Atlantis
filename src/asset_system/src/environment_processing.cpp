#include "environment_processing.h"

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <limits>
#include <vector>

namespace atlantis::asset_system::detail {

namespace {

constexpr double kPi = 3.14159265358979323846264338327950288;

struct Vec3 {
  double x;
  double y;
  double z;
};

[[nodiscard]] Vec3 operator+(Vec3 a, Vec3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
[[nodiscard]] Vec3 operator*(Vec3 value, double scale) { return {value.x * scale, value.y * scale, value.z * scale}; }
[[nodiscard]] double dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
[[nodiscard]] Vec3 cross(Vec3 a, Vec3 b) {
  return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
[[nodiscard]] Vec3 normalize(Vec3 value) {
  const double inverseLength = 1.0 / std::sqrt(dot(value, value));
  return value * inverseLength;
}

[[nodiscard]] Vec3 cubeDirection(std::uint32_t face, std::uint32_t x, std::uint32_t y, std::uint32_t size) {
  const double u = 2.0 * (static_cast<double>(x) + 0.5) / static_cast<double>(size) - 1.0;
  const double v = 2.0 * (static_cast<double>(y) + 0.5) / static_cast<double>(size) - 1.0;
  switch (face) {
    case 0:
      return normalize({1.0, -v, -u});
    case 1:
      return normalize({-1.0, -v, u});
    case 2:
      return normalize({u, 1.0, v});
    case 3:
      return normalize({u, -1.0, -v});
    case 4:
      return normalize({u, -v, 1.0});
    case 5:
      return normalize({-u, -v, -1.0});
  }
  return {0.0, 1.0, 0.0};
}

[[nodiscard]] std::array<double, 3> sampleEquirectangular(const float* pixels, std::uint32_t width,
                                                           std::uint32_t height, Vec3 direction) {
  double u = std::atan2(direction.z, direction.x) / (2.0 * kPi) + 0.5;
  u -= std::floor(u);
  const double v = std::acos(std::clamp(direction.y, -1.0, 1.0)) / kPi;
  const double sourceX = u * static_cast<double>(width) - 0.5;
  const double sourceY = v * static_cast<double>(height) - 0.5;
  const std::int64_t x0Unwrapped = static_cast<std::int64_t>(std::floor(sourceX));
  const std::int64_t y0Unclamped = static_cast<std::int64_t>(std::floor(sourceY));
  const double tx = sourceX - std::floor(sourceX);
  const double ty = sourceY - std::floor(sourceY);
  const auto wrapX = [width](std::int64_t x) {
    const std::int64_t width64 = static_cast<std::int64_t>(width);
    return static_cast<std::uint32_t>((x % width64 + width64) % width64);
  };
  const auto clampY = [height](std::int64_t y) {
    return static_cast<std::uint32_t>(std::clamp<std::int64_t>(y, 0, static_cast<std::int64_t>(height) - 1));
  };
  const std::uint32_t xs[2] = {wrapX(x0Unwrapped), wrapX(x0Unwrapped + 1)};
  const std::uint32_t ys[2] = {clampY(y0Unclamped), clampY(y0Unclamped + 1)};
  std::array<double, 3> result{};
  for (std::uint32_t iy = 0; iy < 2; ++iy) {
    for (std::uint32_t ix = 0; ix < 2; ++ix) {
      const double weight = (ix == 0 ? 1.0 - tx : tx) * (iy == 0 ? 1.0 - ty : ty);
      const std::size_t index = (static_cast<std::size_t>(ys[iy]) * width + xs[ix]) * 4;
      for (std::size_t channel = 0; channel < 3; ++channel) result[channel] += pixels[index + channel] * weight;
    }
  }
  return result;
}

[[nodiscard]] std::array<double, 9> shBasis(Vec3 d) {
  return {0.282095,
          0.488603 * d.z,
          0.488603 * d.y,
          0.488603 * d.x,
          1.092548 * d.x * d.z,
          1.092548 * d.z * d.y,
          0.315392 * (3.0 * d.y * d.y - 1.0),
          1.092548 * d.x * d.y,
          0.546274 * (d.x * d.x - d.z * d.z)};
}

void projectIrradianceSh(const float* pixels, std::uint32_t width, std::uint32_t height,
                         std::array<float, 36>& output) {
  std::array<std::array<double, 3>, 9> sums{};
  double weightSum = 0.0;
  for (std::uint32_t y = 0; y < height; ++y) {
    const double theta = kPi * (static_cast<double>(y) + 0.5) / static_cast<double>(height);
    const double weight = std::sin(theta);
    for (std::uint32_t x = 0; x < width; ++x) {
      const double phi = 2.0 * kPi * (static_cast<double>(x) + 0.5) / static_cast<double>(width) - kPi;
      const Vec3 direction{std::sin(theta) * std::cos(phi), std::cos(theta), std::sin(theta) * std::sin(phi)};
      const auto basis = shBasis(direction);
      const std::size_t source = (static_cast<std::size_t>(y) * width + x) * 4;
      for (std::size_t coefficient = 0; coefficient < basis.size(); ++coefficient) {
        for (std::size_t channel = 0; channel < 3; ++channel) {
          sums[coefficient][channel] += static_cast<double>(pixels[source + channel]) * basis[coefficient] * weight;
        }
      }
      weightSum += weight;
    }
  }
  const double solidAngleScale = 4.0 * kPi / weightSum;
  for (std::size_t coefficient = 0; coefficient < sums.size(); ++coefficient) {
    const double convolution = coefficient == 0 ? kPi : (coefficient <= 3 ? 2.0 * kPi / 3.0 : kPi / 4.0);
    for (std::size_t channel = 0; channel < 3; ++channel) {
      output[coefficient * 4 + channel] = static_cast<float>(sums[coefficient][channel] * solidAngleScale * convolution);
    }
    output[coefficient * 4 + 3] = 0.0F;
  }
}

[[nodiscard]] double radicalInverse(std::uint32_t bits) {
  bits = (bits << 16U) | (bits >> 16U);
  bits = ((bits & 0x55555555U) << 1U) | ((bits & 0xAAAAAAAAU) >> 1U);
  bits = ((bits & 0x33333333U) << 2U) | ((bits & 0xCCCCCCCCU) >> 2U);
  bits = ((bits & 0x0F0F0F0FU) << 4U) | ((bits & 0xF0F0F0F0U) >> 4U);
  bits = ((bits & 0x00FF00FFU) << 8U) | ((bits & 0xFF00FF00U) >> 8U);
  return static_cast<double>(bits) * 2.3283064365386963e-10;
}

[[nodiscard]] Vec3 importanceSampleGgx(std::uint32_t sample, std::uint32_t sampleCount, double alpha, Vec3 normal) {
  const double xiX = static_cast<double>(sample) / static_cast<double>(sampleCount);
  const double xiY = radicalInverse(sample);
  const double phi = 2.0 * kPi * xiX;
  const double alphaSquared = alpha * alpha;
  const double cosTheta = std::sqrt((1.0 - xiY) / (1.0 + (alphaSquared - 1.0) * xiY));
  const double sinTheta = std::sqrt(std::max(0.0, 1.0 - cosTheta * cosTheta));
  const Vec3 tangentH{std::cos(phi) * sinTheta, std::sin(phi) * sinTheta, cosTheta};
  const Vec3 up = std::abs(normal.z) < 0.999 ? Vec3{0.0, 0.0, 1.0} : Vec3{1.0, 0.0, 0.0};
  const Vec3 tangent = normalize(cross(up, normal));
  const Vec3 bitangent = cross(normal, tangent);
  return normalize(tangent * tangentH.x + bitangent * tangentH.y + normal * tangentH.z);
}

struct CubeMip {
  std::uint32_t size = 0;
  std::vector<std::array<double, 3>> texels;
};

[[nodiscard]] std::vector<CubeMip> buildCubemapPyramid(const float* pixels, std::uint32_t width, std::uint32_t height,
                                                       std::uint32_t faceSize, std::uint32_t mipCount) {
  std::vector<CubeMip> pyramid;
  pyramid.reserve(mipCount);

  CubeMip base;
  base.size = faceSize;
  base.texels.resize(static_cast<std::size_t>(6U) * faceSize * faceSize);
  for (std::uint32_t face = 0; face < 6; ++face) {
    const std::size_t faceOffset = static_cast<std::size_t>(face) * faceSize * faceSize;
    for (std::uint32_t y = 0; y < faceSize; ++y) {
      for (std::uint32_t x = 0; x < faceSize; ++x) {
        base.texels[faceOffset + static_cast<std::size_t>(y) * faceSize + x] =
            sampleEquirectangular(pixels, width, height, cubeDirection(face, x, y, faceSize));
      }
    }
  }
  pyramid.push_back(std::move(base));

  for (std::uint32_t mip = 1; mip < mipCount; ++mip) {
    const CubeMip& prev = pyramid.back();
    const std::uint32_t prevSize = prev.size;
    const std::uint32_t nextSize = std::max(1U, prevSize / 2U);
    CubeMip next;
    next.size = nextSize;
    next.texels.resize(static_cast<std::size_t>(6U) * nextSize * nextSize);
    for (std::uint32_t face = 0; face < 6; ++face) {
      const std::size_t prevFace = static_cast<std::size_t>(face) * prevSize * prevSize;
      const std::size_t nextFace = static_cast<std::size_t>(face) * nextSize * nextSize;
      for (std::uint32_t y = 0; y < nextSize; ++y) {
        const std::uint32_t py0 = std::min(y * 2U, prevSize - 1U);
        const std::uint32_t py1 = std::min(py0 + 1U, prevSize - 1U);
        for (std::uint32_t x = 0; x < nextSize; ++x) {
          const std::uint32_t px0 = std::min(x * 2U, prevSize - 1U);
          const std::uint32_t px1 = std::min(px0 + 1U, prevSize - 1U);
          const auto& c00 = prev.texels[prevFace + static_cast<std::size_t>(py0) * prevSize + px0];
          const auto& c10 = prev.texels[prevFace + static_cast<std::size_t>(py0) * prevSize + px1];
          const auto& c01 = prev.texels[prevFace + static_cast<std::size_t>(py1) * prevSize + px0];
          const auto& c11 = prev.texels[prevFace + static_cast<std::size_t>(py1) * prevSize + px1];
          auto& dst = next.texels[nextFace + static_cast<std::size_t>(y) * nextSize + x];
          for (std::size_t channel = 0; channel < 3; ++channel) {
            dst[channel] = 0.25 * (c00[channel] + c10[channel] + c01[channel] + c11[channel]);
          }
        }
      }
    }
    pyramid.push_back(std::move(next));
  }
  return pyramid;
}

[[nodiscard]] std::array<double, 3> sampleCubemapLevel(const CubeMip& level, Vec3 direction) {
  const double ax = std::abs(direction.x);
  const double ay = std::abs(direction.y);
  const double az = std::abs(direction.z);
  std::uint32_t face = 0;
  double u = 0.0;
  double v = 0.0;
  if (ax >= ay && ax >= az) {
    const double inv = 1.0 / std::max(ax, 1.0e-12);
    if (direction.x >= 0.0) {
      face = 0;
      u = -direction.z * inv;
      v = -direction.y * inv;
    } else {
      face = 1;
      u = direction.z * inv;
      v = -direction.y * inv;
    }
  } else if (ay >= az) {
    const double inv = 1.0 / std::max(ay, 1.0e-12);
    if (direction.y >= 0.0) {
      face = 2;
      u = direction.x * inv;
      v = direction.z * inv;
    } else {
      face = 3;
      u = direction.x * inv;
      v = -direction.z * inv;
    }
  } else {
    const double inv = 1.0 / std::max(az, 1.0e-12);
    if (direction.z >= 0.0) {
      face = 4;
      u = direction.x * inv;
      v = -direction.y * inv;
    } else {
      face = 5;
      u = -direction.x * inv;
      v = -direction.y * inv;
    }
  }

  const std::uint32_t size = level.size;
  const std::size_t faceOffset = static_cast<std::size_t>(face) * size * size;
  if (size <= 1U) return level.texels[faceOffset];

  const double u01 = std::clamp(u * 0.5 + 0.5, 0.0, 1.0);
  const double v01 = std::clamp(v * 0.5 + 0.5, 0.0, 1.0);
  const double maxCoord = static_cast<double>(size - 1U);
  const double fx = std::clamp(u01 * static_cast<double>(size) - 0.5, 0.0, maxCoord);
  const double fy = std::clamp(v01 * static_cast<double>(size) - 0.5, 0.0, maxCoord);
  const std::uint32_t x0 = static_cast<std::uint32_t>(std::floor(fx));
  const std::uint32_t y0 = static_cast<std::uint32_t>(std::floor(fy));
  const std::uint32_t x1 = std::min(x0 + 1U, size - 1U);
  const std::uint32_t y1 = std::min(y0 + 1U, size - 1U);
  const double tx = fx - static_cast<double>(x0);
  const double ty = fy - static_cast<double>(y0);

  const auto& c00 = level.texels[faceOffset + static_cast<std::size_t>(y0) * size + x0];
  const auto& c10 = level.texels[faceOffset + static_cast<std::size_t>(y0) * size + x1];
  const auto& c01 = level.texels[faceOffset + static_cast<std::size_t>(y1) * size + x0];
  const auto& c11 = level.texels[faceOffset + static_cast<std::size_t>(y1) * size + x1];
  const double w00 = (1.0 - tx) * (1.0 - ty);
  const double w10 = tx * (1.0 - ty);
  const double w01 = (1.0 - tx) * ty;
  const double w11 = tx * ty;
  return {
      c00[0] * w00 + c10[0] * w10 + c01[0] * w01 + c11[0] * w11,
      c00[1] * w00 + c10[1] * w10 + c01[1] * w01 + c11[1] * w11,
      c00[2] * w00 + c10[2] * w10 + c01[2] * w01 + c11[2] * w11,
  };
}

[[nodiscard]] std::array<double, 3> sampleCubemapTrilinear(const std::vector<CubeMip>& pyramid, Vec3 direction,
                                                           double lod) {
  const std::uint32_t maxMip = static_cast<std::uint32_t>(pyramid.size() - 1U);
  const double clampedLod = std::clamp(lod, 0.0, static_cast<double>(maxMip));
  const std::uint32_t m0 = static_cast<std::uint32_t>(std::floor(clampedLod));
  const std::uint32_t m1 = std::min(m0 + 1U, maxMip);
  const double frac = clampedLod - static_cast<double>(m0);
  const auto c0 = sampleCubemapLevel(pyramid[m0], direction);
  if (m0 == m1 || frac <= 0.0) return c0;
  const auto c1 = sampleCubemapLevel(pyramid[m1], direction);
  return {
      c0[0] * (1.0 - frac) + c1[0] * frac,
      c0[1] * (1.0 - frac) + c1[1] * frac,
      c0[2] * (1.0 - frac) + c1[2] * frac,
  };
}

// Inverse of evaluatePbrEnvironmentMipLevel: r * (1.7 - 0.7 * r) * maxMip (ADR 0277 D2).
[[nodiscard]] double mipmapLevelToPerceptualRoughness(std::uint32_t mip, std::uint32_t mipCount) {
  if (mipCount <= 1U || mip == 0U) return 0.0;
  const double m = std::clamp(static_cast<double>(mip) / static_cast<double>(mipCount - 1U), 0.0, 1.0);
  return std::clamp((1.7 - std::sqrt(std::max(0.0, 2.89 - 2.8 * m))) / 1.4, 0.0, 1.0);
}

struct PrefilterTap {
  Vec3 localLight;
  double weight;
  double sampleLod;
};

[[nodiscard]] std::vector<PrefilterTap> buildPrefilterTaps(double roughness, std::uint32_t sampleCount,
                                                           std::uint32_t faceSize, std::uint32_t mipCount) {
  const double alpha = std::max(roughness * roughness, 1.0e-3);
  const double a2 = alpha * alpha;
  const double invOmegaP = (6.0 * static_cast<double>(faceSize) * static_cast<double>(faceSize)) / (4.0 * kPi);
  const double maxMip = static_cast<double>(mipCount > 0U ? mipCount - 1U : 0U);
  std::vector<PrefilterTap> taps;
  taps.reserve(sampleCount);
  for (std::uint32_t sample = 0; sample < sampleCount; ++sample) {
    const double xiX = static_cast<double>(sample) / static_cast<double>(sampleCount);
    const double xiY = radicalInverse(sample);
    const double phi = 2.0 * kPi * xiX;
    const double cosTheta = std::sqrt((1.0 - xiY) / (1.0 + (a2 - 1.0) * xiY));
    const double sinTheta = std::sqrt(std::max(0.0, 1.0 - cosTheta * cosTheta));
    const double hx = std::cos(phi) * sinTheta;
    const double hy = std::sin(phi) * sinTheta;
    const double hz = cosTheta;
    // For V == N == (0, 0, 1), L = 2 * (N.H) * H - N.
    const double lx = 2.0 * hz * hx;
    const double ly = 2.0 * hz * hy;
    const double lz = 2.0 * hz * hz - 1.0;
    if (lz <= 0.0) continue;

    // Height-correlated Smith-Joint GGX visibility weight for V == N (ADR 0277 D2).
    const double lambdaL = std::sqrt(a2 + (1.0 - a2) * lz * lz);
    const double weight = (0.5 * lz) / (lz + lambdaL);

    // GPU Gems 3 Prefiltered Importance Sampling mip level (ImageBasedLighting.hlsl).
    const double denomD = hz * hz * (a2 - 1.0) + 1.0;
    const double ndf = a2 / (kPi * denomD * denomD);
    const double pdf = std::max(0.25 * ndf, 1.0e-12);
    const double omegaS = 1.0 / (static_cast<double>(sampleCount) * pdf);
    const double sampleLod = std::clamp(0.5 * std::log2(omegaS * invOmegaP) + alpha, 0.0, maxMip);
    taps.push_back({{lx, ly, lz}, weight, sampleLod});
  }
  return taps;
}

[[nodiscard]] std::array<double, 3> prefilterDirection(const std::vector<CubeMip>& pyramid, Vec3 direction,
                                                       const std::vector<PrefilterTap>& taps) {
  const Vec3 up = std::abs(direction.z) < 0.999 ? Vec3{0.0, 0.0, 1.0} : Vec3{1.0, 0.0, 0.0};
  const Vec3 tangent = normalize(cross(up, direction));
  const Vec3 bitangent = cross(direction, tangent);
  std::array<double, 3> sum{};
  double weightSum = 0.0;
  for (const PrefilterTap& tap : taps) {
    const Vec3 light =
        tangent * tap.localLight.x + bitangent * tap.localLight.y + direction * tap.localLight.z;
    const auto radiance = sampleCubemapTrilinear(pyramid, light, tap.sampleLod);
    for (std::size_t channel = 0; channel < 3; ++channel) sum[channel] += radiance[channel] * tap.weight;
    weightSum += tap.weight;
  }
  if (weightSum > 0.0) {
    for (double& channel : sum) channel /= weightSum;
  }
  return sum;
}

[[nodiscard]] std::array<double, 2> integrateDfg(double nDotV, double roughness, std::uint32_t sampleCount) {
  const Vec3 normal{0.0, 0.0, 1.0};
  const Vec3 view{std::sqrt(std::max(0.0, 1.0 - nDotV * nDotV)), 0.0, nDotV};
  const double alpha = std::max(roughness * roughness, 1.0e-3);
  const double a2 = alpha * alpha;
  const double lambdaVTerm = std::sqrt(a2 + (1.0 - a2) * nDotV * nDotV);
  std::array<double, 2> result{};
  for (std::uint32_t sample = 0; sample < sampleCount; ++sample) {
    const Vec3 halfVector = importanceSampleGgx(sample, sampleCount, alpha, normal);
    const Vec3 light = normalize(halfVector * (2.0 * dot(view, halfVector)) + view * -1.0);
    const double nDotL = std::max(light.z, 0.0);
    const double nDotH = std::max(halfVector.z, 0.0);
    const double vDotH = std::max(dot(view, halfVector), 0.0);
    if (nDotL <= 0.0 || nDotH <= 0.0 || vDotH <= 0.0) continue;
    // Height-correlated Smith-GGX visibility weight with NdotV cancelled analytically (ADR 0253 D2).
    const double lambdaLTerm = std::sqrt(a2 + (1.0 - a2) * nDotL * nDotL);
    const double visibility =
        (2.0 * nDotL * vDotH) / std::max(nDotH * (nDotL * lambdaVTerm + nDotV * lambdaLTerm), 1.0e-12);
    const double fresnel = std::pow(1.0 - vDotH, 5.0);
    result[0] += (1.0 - fresnel) * visibility;
    result[1] += fresnel * visibility;
  }
  result[0] /= sampleCount;
  result[1] /= sampleCount;
  return result;
}

}  // namespace

std::uint16_t floatToBinary16(float value) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16U) & 0x8000U;
  const std::uint32_t exponent = (bits >> 23U) & 0xFFU;
  const std::uint32_t mantissa = bits & 0x7FFFFFU;
  if (exponent == 0xFFU) return static_cast<std::uint16_t>(sign | 0x7C00U | (mantissa != 0 ? 0x0200U : 0U));
  const std::int32_t halfExponent = static_cast<std::int32_t>(exponent) - 127 + 15;
  if (halfExponent >= 31) return static_cast<std::uint16_t>(sign | 0x7C00U);
  if (halfExponent <= 0) {
    if (halfExponent < -10) return static_cast<std::uint16_t>(sign);
    const std::uint32_t significand = mantissa | 0x800000U;
    const std::uint32_t shift = static_cast<std::uint32_t>(14 - halfExponent);
    std::uint32_t rounded = significand >> shift;
    const std::uint32_t remainder = significand & ((1U << shift) - 1U);
    const std::uint32_t halfway = 1U << (shift - 1U);
    if (remainder > halfway || (remainder == halfway && (rounded & 1U) != 0)) ++rounded;
    return static_cast<std::uint16_t>(sign | rounded);
  }
  std::uint32_t roundedMantissa = mantissa >> 13U;
  const std::uint32_t remainder = mantissa & 0x1FFFU;
  if (remainder > 0x1000U || (remainder == 0x1000U && (roundedMantissa & 1U) != 0)) {
    ++roundedMantissa;
    if (roundedMantissa == 0x400U) {
      roundedMantissa = 0;
      if (halfExponent + 1 >= 31) return static_cast<std::uint16_t>(sign | 0x7C00U);
      return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(halfExponent + 1) << 10U));
    }
  }
  return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(halfExponent) << 10U) | roundedMantissa);
}

EnvironmentAssetData preprocessEnvironment(const float* rgbaPixels, std::uint32_t width, std::uint32_t height,
                                           const EnvironmentProcessingSettings& settings) {
  EnvironmentAssetData data;
  data.faceSize = settings.faceSize;
  data.mipCount = 0;
  for (std::uint32_t size = settings.faceSize; size != 0; size >>= 1U) ++data.mipCount;
  data.dfgWidth = settings.dfgSize;
  data.dfgHeight = settings.dfgSize;
  projectIrradianceSh(rgbaPixels, width, height, data.irradianceSh);

  const std::vector<CubeMip> sourcePyramid =
      buildCubemapPyramid(rgbaPixels, width, height, settings.faceSize, data.mipCount);

  for (const auto& radiance : sourcePyramid[0].texels) {
    for (double channel : radiance) data.specularRgba16Float.push_back(floatToBinary16(static_cast<float>(channel)));
    data.specularRgba16Float.push_back(floatToBinary16(1.0F));
  }

  for (std::uint32_t mip = 1, mipSize = std::max(1U, settings.faceSize / 2U); mip < data.mipCount;
       ++mip, mipSize = std::max(1U, mipSize / 2U)) {
    const double roughness = mipmapLevelToPerceptualRoughness(mip, data.mipCount);
    const std::vector<PrefilterTap> taps =
        buildPrefilterTaps(roughness, settings.sampleCount, settings.faceSize, data.mipCount);
    for (std::uint32_t face = 0; face < 6; ++face) {
      for (std::uint32_t y = 0; y < mipSize; ++y) {
        for (std::uint32_t x = 0; x < mipSize; ++x) {
          const auto radiance = prefilterDirection(sourcePyramid, cubeDirection(face, x, y, mipSize), taps);
          for (double channel : radiance) data.specularRgba16Float.push_back(floatToBinary16(static_cast<float>(channel)));
          data.specularRgba16Float.push_back(floatToBinary16(1.0F));
        }
      }
    }
  }

  for (std::uint32_t y = 0; y < settings.dfgSize; ++y) {
    const double roughness = (static_cast<double>(y) + 0.5) / static_cast<double>(settings.dfgSize);
    for (std::uint32_t x = 0; x < settings.dfgSize; ++x) {
      const double nDotV = std::max((static_cast<double>(x) + 0.5) / static_cast<double>(settings.dfgSize), 1.0e-4);
      const auto dfg = integrateDfg(nDotV, roughness, settings.sampleCount);
      data.dfgRg16Float.push_back(floatToBinary16(static_cast<float>(dfg[0])));
      data.dfgRg16Float.push_back(floatToBinary16(static_cast<float>(dfg[1])));
    }
  }
  return data;
}

}  // namespace atlantis::asset_system::detail
