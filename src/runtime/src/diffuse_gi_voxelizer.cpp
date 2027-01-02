#include "diffuse_gi_voxelizer.h"

#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/runtime/scene_extraction.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <vector>

namespace atlantis::runtime::detail {

namespace {

using atlantis::asset_system::MaterialAlphaMode;
using atlantis::asset_system::MaterialAssetData;
using atlantis::asset_system::TextureAssetData;
using atlantis::asset_system::TextureColorSpace;
using atlantis::asset_system::TextureDataLayout;
using atlantis::renderer::RomaAxisGpu;
using atlantis::renderer::SceneSurfaceCacheUpload;
using atlantis::renderer::SurfaceVoxelStaticGpu;
using atlantis::renderer::WorldProbeGridConfig;
using atlantis::renderer::WorldProbeSlotGpu;

constexpr double kPi = 3.14159265358979323846;

struct Vec3f {
  float x = 0.0f;
  float y = 0.0f;
  float z = 0.0f;
};

Vec3f operator+(Vec3f a, Vec3f b) noexcept { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
Vec3f operator-(Vec3f a, Vec3f b) noexcept { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
Vec3f operator*(Vec3f a, float s) noexcept { return {a.x * s, a.y * s, a.z * s}; }
float dot(Vec3f a, Vec3f b) noexcept { return a.x * b.x + a.y * b.y + a.z * b.z; }
Vec3f cross(Vec3f a, Vec3f b) noexcept {
  return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
float length(Vec3f v) noexcept { return std::sqrt(dot(v, v)); }
Vec3f normalize(Vec3f v) noexcept {
  const float len = length(v);
  return len > 1e-7f ? v * (1.0f / len) : Vec3f{0.0f, 1.0f, 0.0f};
}

Vec3f transformPoint(const std::array<float, 16>& m, const std::array<float, 3>& p) noexcept {
  return {m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12], m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
          m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14]};
}

float srgbToLinear(float c) noexcept {
  c = std::clamp(c, 0.0f, 1.0f);
  return c <= 0.04045f ? (c / 12.92f) : std::pow((c + 0.055f) / 1.055f, 2.4f);
}

std::uint32_t readBits128(const std::uint8_t* blk, int bitOffset, int bitCount) noexcept {
  std::uint32_t out = 0;
  for (int i = 0; i < bitCount; ++i) {
    const int pos = bitOffset + i;
    const std::uint32_t bit = (blk[pos >> 3] >> (pos & 7)) & 1U;
    out |= (bit << i);
  }
  return out;
}

std::uint32_t packOctNormal16Cpu(Vec3f n) noexcept {
  n = normalize(n);
  const float invL1 = 1.0f / std::max(std::fabs(n.x) + std::fabs(n.y) + std::fabs(n.z), 1e-6f);
  float px = n.x * invL1;
  float py = n.y * invL1;
  if (n.z < 0.0f) {
    const float ox = px;
    const float oy = py;
    px = (1.0f - std::fabs(oy)) * (ox >= 0.0f ? 1.0f : -1.0f);
    py = (1.0f - std::fabs(ox)) * (oy >= 0.0f ? 1.0f : -1.0f);
  }
  const float ux = std::clamp(px * 0.5f + 0.5f, 0.0f, 1.0f);
  const float uy = std::clamp(py * 0.5f + 0.5f, 0.0f, 1.0f);
  const std::uint32_t ix = static_cast<std::uint32_t>(std::lround(ux * 65535.0f)) & 0xFFFFU;
  const std::uint32_t iy = static_cast<std::uint32_t>(std::lround(uy * 65535.0f)) & 0xFFFFU;
  return ix | (iy << 16U);
}

std::uint32_t packRgb9e5Cpu(Vec3f rgb) noexcept {
  const float r = std::clamp(std::max(rgb.x, 0.0f), 0.0f, 65408.0f);
  const float g = std::clamp(std::max(rgb.y, 0.0f), 0.0f, 65408.0f);
  const float b = std::clamp(std::max(rgb.z, 0.0f), 0.0f, 65408.0f);
  const float maxC = std::max({r, g, b});
  if (maxC <= 1e-7f) return 0U;
  int expShared = std::clamp(std::max(-16, static_cast<int>(std::floor(std::log2(maxC)))) + 16, 0, 31);
  float denom = std::exp2(static_cast<float>(expShared - 24));
  if (static_cast<int>(std::floor(maxC / denom + 0.5f)) == 512 && expShared < 31) {
    ++expShared;
    denom *= 2.0f;
  }
  const std::uint32_t rm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(r / denom + 0.5f)), 511U);
  const std::uint32_t gm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(g / denom + 0.5f)), 511U);
  const std::uint32_t bm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(b / denom + 0.5f)), 511U);
  return rm | (gm << 9U) | (bm << 18U) | (static_cast<std::uint32_t>(expShared) << 27U);
}

std::uint16_t floatToHalfCpu(float value) noexcept {
  if (!std::isfinite(value)) return 0U;
  value = std::clamp(value, -65504.0f, 65504.0f);
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16U) & 0x8000U;
  const std::int32_t exp = static_cast<std::int32_t>((bits >> 23U) & 0xFFU) - 127 + 15;
  const std::uint32_t mant = bits & 0x007FFFFFU;
  if (exp <= 0) {
    if (exp < -10) return static_cast<std::uint16_t>(sign);
    const std::uint32_t shifted = (mant | 0x00800000U) >> static_cast<std::uint32_t>(14 - exp);
    return static_cast<std::uint16_t>(sign | ((shifted + 1U) >> 1U));
  }
  if (exp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFU);
  const std::uint32_t rounded = mant + 0x00001000U;
  if ((rounded & 0x00800000U) != 0U) {
    const std::int32_t nextExp = exp + 1;
    if (nextExp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFU);
    return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(nextExp) << 10U));
  }
  return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(exp) << 10U) | (rounded >> 13U));
}

std::uint32_t packHalf2Cpu(float a, float b) noexcept {
  return static_cast<std::uint32_t>(floatToHalfCpu(a)) | (static_cast<std::uint32_t>(floatToHalfCpu(b)) << 16U);
}

std::uint32_t quantizeUnorm8(float v) noexcept {
  return static_cast<std::uint32_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f)) & 0xFFU;
}

bool satAxisTest(Vec3f axis, Vec3f v0, Vec3f v1, Vec3f v2, Vec3f half) noexcept {
  const float p0 = dot(v0, axis);
  const float p1 = dot(v1, axis);
  const float p2 = dot(v2, axis);
  const float r = half.x * std::fabs(axis.x) + half.y * std::fabs(axis.y) + half.z * std::fabs(axis.z);
  const float lo = std::min({p0, p1, p2});
  const float hi = std::max({p0, p1, p2});
  return !(lo > r + 1e-6f || hi < -r - 1e-6f);
}

// Conservative 13-axis Separating Axis Theorem triangle-AABB overlap test.
bool triangleOverlapsBox(Vec3f a, Vec3f b, Vec3f c, Vec3f center, Vec3f half) noexcept {
  const Vec3f v0 = a - center;
  const Vec3f v1 = b - center;
  const Vec3f v2 = c - center;
  if (std::min({v0.x, v1.x, v2.x}) > half.x || std::max({v0.x, v1.x, v2.x}) < -half.x) return false;
  if (std::min({v0.y, v1.y, v2.y}) > half.y || std::max({v0.y, v1.y, v2.y}) < -half.y) return false;
  if (std::min({v0.z, v1.z, v2.z}) > half.z || std::max({v0.z, v1.z, v2.z}) < -half.z) return false;

  const Vec3f e0 = v1 - v0;
  const Vec3f e1 = v2 - v1;
  const Vec3f e2 = v0 - v2;
  if (!satAxisTest(cross(e0, e1), v0, v1, v2, half)) return false;

  const std::array<Vec3f, 3> edges{e0, e1, e2};
  for (const Vec3f e : edges) {
    if (!satAxisTest({0.0f, -e.z, e.y}, v0, v1, v2, half)) return false;
    if (!satAxisTest({e.z, 0.0f, -e.x}, v0, v1, v2, half)) return false;
    if (!satAxisTest({-e.y, e.x, 0.0f}, v0, v1, v2, half)) return false;
  }
  return true;
}

std::uint32_t xorshift32(std::uint32_t& state) noexcept {
  state ^= state << 13U;
  state ^= state >> 17U;
  state ^= state << 5U;
  return state;
}

double nextUniform01(std::uint32_t& state) noexcept {
  return static_cast<double>(xorshift32(state) & 0x00FFFFFFU) / static_cast<double>(0x01000000U);
}

struct VoxelAccum {
  Vec3f normalSum{};
  Vec3f albedoSum{};
  Vec3f emissiveSum{};
  float areaSum = 0.0f;
  std::uint8_t flags = 0;  // bit0 = doubleSided, bit1 = conflict
};

}  // namespace

namespace {

std::array<float, 4> decodeRepresentativeTextureRgba(const TextureAssetData& texture,
                                                     std::uint32_t layerIndex) noexcept {
  if (texture.width == 0 || texture.height == 0 || texture.mipCount == 0 || texture.pixelBytes.empty()) {
    return {1.0f, 1.0f, 1.0f, 1.0f};
  }
  const auto mips = atlantis::asset_system::textureMipLevels(texture.width, texture.height, texture.layout,
                                                             texture.mipCount);
  if (mips.empty()) return {1.0f, 1.0f, 1.0f, 1.0f};
  std::uint64_t layerOffset = 0;
  if (layerIndex > 0U) {
    const std::uint32_t layers = texture.isArray ? std::max<std::uint32_t>(1U, texture.arrayLayers) : 1U;
    if (layerIndex >= layers) return {1.0f, 1.0f, 1.0f, 1.0f};
    std::uint64_t perLayerBytes = 0;
    for (const auto& lv : mips) perLayerBytes += lv.sizeBytes;
    layerOffset = perLayerBytes * layerIndex;
  }
  const auto& last = mips.back();
  const std::uint64_t offset = layerOffset + last.offsetBytes;
  if (offset + last.sizeBytes > texture.pixelBytes.size()) return {1.0f, 1.0f, 1.0f, 1.0f};

  std::array<float, 4> rgba{1.0f, 1.0f, 1.0f, 1.0f};
  if (texture.layout == TextureDataLayout::Rgba8) {
    const std::size_t pxCount = static_cast<std::size_t>(last.width) * last.height;
    if (pxCount == 0 || last.sizeBytes < pxCount * 4U) return rgba;
    double sr = 0.0, sg = 0.0, sb = 0.0, sa = 0.0;
    const auto* src = texture.pixelBytes.data() + offset;
    for (std::size_t i = 0; i < pxCount; ++i) {
      float r = static_cast<float>(src[i * 4U + 0U]) / 255.0f;
      float g = static_cast<float>(src[i * 4U + 1U]) / 255.0f;
      float b = static_cast<float>(src[i * 4U + 2U]) / 255.0f;
      const float a = static_cast<float>(src[i * 4U + 3U]) / 255.0f;
      if (texture.colorSpace == TextureColorSpace::Srgb) {
        r = srgbToLinear(r);
        g = srgbToLinear(g);
        b = srgbToLinear(b);
      }
      sr += r;
      sg += g;
      sb += b;
      sa += a;
    }
    const double inv = 1.0 / static_cast<double>(pxCount);
    return {static_cast<float>(sr * inv), static_cast<float>(sg * inv), static_cast<float>(sb * inv),
            static_cast<float>(sa * inv)};
  }

  if (texture.layout == TextureDataLayout::Bc7 && last.sizeBytes >= 16U) {
    const auto* blk = texture.pixelBytes.data() + offset;
    const int mode = blk[0] == 0 ? 8 : std::countr_zero(blk[0]);
    if (mode > 7) return rgba;
    static constexpr int kPartBits[8] = {4, 6, 6, 6, 0, 0, 0, 6};
    static constexpr int kRotBits[8] = {0, 0, 0, 0, 2, 2, 0, 0};
    static constexpr int kIdxSelBits[8] = {0, 0, 0, 0, 1, 0, 0, 0};
    static constexpr int kColorBits[8] = {4, 6, 5, 7, 5, 7, 7, 5};
    static constexpr int kAlphaBits[8] = {0, 0, 0, 0, 6, 8, 7, 5};
    static constexpr int kNumEp[8] = {6, 4, 6, 4, 2, 2, 2, 4};

    const int rot = kRotBits[mode] > 0 ? static_cast<int>(readBits128(blk, mode + 1, kRotBits[mode])) : 0;
    const int base = (mode + 1) + kPartBits[mode] + kRotBits[mode] + kIdxSelBits[mode];
    const int cb = kColorBits[mode];
    const int ab = kAlphaBits[mode];
    const int ne = kNumEp[mode];
    const float invC = 1.0f / static_cast<float>((1U << cb) - 1U);
    float r = static_cast<float>(readBits128(blk, base, cb)) * invC;
    float g = static_cast<float>(readBits128(blk, base + ne * cb, cb)) * invC;
    float b = static_cast<float>(readBits128(blk, base + 2 * ne * cb, cb)) * invC;
    float a = (ab > 0) ? (static_cast<float>(readBits128(blk, base + 3 * ne * cb, ab)) /
                          static_cast<float>((1U << ab) - 1U))
                       : 1.0f;
    if (rot != 0 && ab > 0) {
      if (rot == 1) std::swap(r, a);
      else if (rot == 2) std::swap(g, a);
      else if (rot == 3) std::swap(b, a);
    }
    if (texture.colorSpace == TextureColorSpace::Srgb) {
      r = srgbToLinear(r);
      g = srgbToLinear(g);
      b = srgbToLinear(b);
    }
    return {r, g, b, a};
  }
  return rgba;
}

}  // namespace

std::array<float, 3> decodeRepresentativeTextureColor(const TextureAssetData& texture) noexcept {
  const auto c = decodeRepresentativeTextureRgba(texture, 0U);
  return {c[0], c[1], c[2]};
}

std::array<float, 3> resolveRepresentativeMaterialAlbedo(
    const MaterialAssetData& m,
    const std::unordered_map<atlantis::asset_system::AssetId, TextureAssetData>& textures,
    std::unordered_map<atlantis::asset_system::AssetId, std::array<float, 3>>& texColorCache) noexcept {
  auto resolveTex = [&](atlantis::asset_system::AssetId texId) -> std::array<float, 3> {
    if (texId == 0) return {1.0f, 1.0f, 1.0f};
    if (const auto cit = texColorCache.find(texId); cit != texColorCache.end()) return cit->second;
    std::array<float, 3> c{1.0f, 1.0f, 1.0f};
    if (const auto tit = textures.find(texId); tit != textures.end()) c = decodeRepresentativeTextureColor(tit->second);
    texColorCache.emplace(texId, c);
    return c;
  };

  const float metal = std::clamp(m.metallicFactor, 0.0f, 1.0f);
  const float diffScale = 1.0f - metal;

  if (m.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat ||
      m.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) {
    // Terrain splat materials bind splat weights to m.textureAsset; sample actual layer albedo + macro tint instead.
    std::array<float, 3> baseC{0.35f, 0.35f, 0.35f};
    if (m.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat) {
      if (m.layerAlbedoHeightAtlas != 0) baseC = resolveTex(m.layerAlbedoHeightAtlas);
    } else if (const auto ait = textures.find(m.layerAlbedoHeightArray); ait != textures.end()) {
      const TextureAssetData& arr = ait->second;
      const std::uint32_t maxLayers = arr.isArray ? std::max<std::uint32_t>(1U, arr.arrayLayers) : 1U;
      const std::uint32_t nLayers =
          std::clamp<std::uint32_t>(static_cast<std::uint32_t>(m.layerCount), 1U, std::min<std::uint32_t>(8U, maxLayers));
      std::array<float, 8> w{};
      if (const auto w0it = textures.find(m.textureAsset); w0it != textures.end()) {
        const auto w0 = decodeRepresentativeTextureRgba(w0it->second, 0U);
        for (std::uint32_t i = 0; i < 4U && i < nLayers; ++i) w[i] = std::max(0.0f, w0[i]);
      }
      if (nLayers > 4U && m.splatWeightMap1 != 0) {
        if (const auto w1it = textures.find(m.splatWeightMap1); w1it != textures.end()) {
          const auto w1 = decodeRepresentativeTextureRgba(w1it->second, 0U);
          for (std::uint32_t i = 4U; i < nLayers; ++i) w[i] = std::max(0.0f, w1[i - 4U]);
        }
      }
      float wSum = 0.0f;
      for (std::uint32_t i = 0; i < nLayers; ++i) wSum += w[i];
      if (wSum <= 1e-4f) {
        const float eq = 1.0f / static_cast<float>(nLayers);
        for (std::uint32_t i = 0; i < nLayers; ++i) w[i] = eq;
      } else {
        const float inv = 1.0f / wSum;
        for (std::uint32_t i = 0; i < nLayers; ++i) w[i] *= inv;
      }
      baseC = {0.0f, 0.0f, 0.0f};
      for (std::uint32_t i = 0; i < nLayers; ++i) {
        if (w[i] <= 1e-4f) continue;
        const auto lc = decodeRepresentativeTextureRgba(arr, i);
        baseC[0] += w[i] * lc[0];
        baseC[1] += w[i] * lc[1];
        baseC[2] += w[i] * lc[2];
      }
    }
    if (m.macroTintMap != 0) {
      const float ms = std::clamp(m.macroStrength, 0.0f, 1.0f);
      const auto mc = resolveTex(m.macroTintMap);
      for (int c = 0; c < 3; ++c) {
        baseC[c] *= (1.0f - ms) + ms * (mc[c] * 2.0f);
      }
    }
    return {std::clamp(m.baseColorFactor[0] * baseC[0] * diffScale, 0.0f, 1.0f),
            std::clamp(m.baseColorFactor[1] * baseC[1] * diffScale, 0.0f, 1.0f),
            std::clamp(m.baseColorFactor[2] * baseC[2] * diffScale, 0.0f, 1.0f)};
  }

  const auto texC = resolveTex(m.textureAsset);
  return {m.baseColorFactor[0] * texC[0] * diffScale, m.baseColorFactor[1] * texC[1] * diffScale,
          m.baseColorFactor[2] * texC[2] * diffScale};
}

std::vector<RomaAxisGpu> generateBoxProjectedRomaAxes(std::uint32_t resolution, const std::array<float, 3>& center,
                                                      const std::array<float, 3>& halfExtents,
                                                      std::uint32_t seed) {
  // Centered Fibonacci hemisphere sorted by azimuth per 4-axis elevation band (Spec 0382 / ADR 0410):
  // minimizes covering holes while keeping ScreenProbe's 4x4 8-ray checkerboard parities balanced.
  constexpr std::uint32_t kDefaultSeed = 20261220U;
  constexpr double kGoldenAngle = 2.39996322972865332223;
  double seedTwist = 0.0;
  if (seed != kDefaultSeed) {
    std::uint32_t rng = seed == 0U ? 1U : seed;
    seedTwist = 2.0 * kPi * nextUniform01(rng);
  }

  struct AxisDir {
    double wx = 0.0;
    double wy = 0.0;
    double wz = 0.0;
    double az = 0.0;
  };
  std::array<AxisDir, 16U> dirs{};
  for (std::size_t k = 0; k < 16U; ++k) {
    const double cosTheta = (static_cast<double>(k) + 0.5) / 16.0;
    const double sinTheta = std::sqrt(std::max(0.0, 1.0 - cosTheta * cosTheta));
    const double phi = (static_cast<double>(k) + 0.5) * kGoldenAngle;
    const double wx = sinTheta * std::cos(phi);
    const double wy = cosTheta;
    const double wz = sinTheta * std::sin(phi);
    dirs[k] = AxisDir{wx, wy, wz, std::atan2(wz, wx)};
  }
  for (std::size_t band = 0; band < 4U; ++band) {
    std::sort(dirs.begin() + static_cast<std::ptrdiff_t>(band * 4U),
              dirs.begin() + static_cast<std::ptrdiff_t>((band + 1U) * 4U),
              [](const AxisDir& a, const AxisDir& b) { return a.az < b.az; });
  }
  if (seedTwist != 0.0) {
    // Spec 0384 R6 / ADR 0411: rotate azimuth after band sorting so 8-ray checkerboard parities stay invariant across seeds.
    const double ct = std::cos(seedTwist);
    const double st = std::sin(seedTwist);
    for (AxisDir& d : dirs) {
      const double rx = d.wx * ct - d.wz * st;
      const double rz = d.wx * st + d.wz * ct;
      d.wx = rx;
      d.wz = rz;
    }
  }

  std::vector<RomaAxisGpu> axes;
  axes.reserve(16U);
  const double invN = 1.0 / static_cast<double>(std::max(resolution, 1U));
  const float maxH = std::max({halfExtents[0], halfExtents[1], halfExtents[2]});
  auto boxSpan = [&](double ax, double ay, double az) -> float {
    const double extent =
        2.0 * (std::fabs(ax) * halfExtents[0] + std::fabs(ay) * halfExtents[1] + std::fabs(az) * halfExtents[2]);
    return static_cast<float>(extent * invN);
  };
  for (const AxisDir& d : dirs) {
    const double wx = d.wx;
    const double wy = d.wy;
    const double wz = d.wz;
    const double upX = std::fabs(wy) < 0.9 ? 0.0 : 1.0;
    const double upY = std::fabs(wy) < 0.9 ? 1.0 : 0.0;
    const double upZ = 0.0;
    double ux = upY * wz - upZ * wy;
    double uy = upZ * wx - upX * wz;
    double uz = upX * wy - upY * wx;
    const double uLen = std::sqrt(ux * ux + uy * uy + uz * uz);
    ux /= uLen;
    uy /= uLen;
    uz /= uLen;
    const double vx = wy * uz - wz * uy;
    const double vy = wz * ux - wx * uz;
    const double vz = wx * uy - wy * ux;

    axes.push_back(RomaAxisGpu{
        .uAndDu = {static_cast<float>(ux), static_cast<float>(uy), static_cast<float>(uz), boxSpan(ux, uy, uz)},
        .vAndDv = {static_cast<float>(vx), static_cast<float>(vy), static_cast<float>(vz), boxSpan(vx, vy, vz)},
        .wAndDw = {static_cast<float>(wx), static_cast<float>(wy), static_cast<float>(wz), boxSpan(wx, wy, wz)},
        .centerAndHalf = {center[0], center[1], center[2], maxH},
    });
  }
  return axes;
}

std::array<float, 3> computeDiffuseGiFocus(const std::array<float, 16>& m) noexcept {
  const Vec3f fwd = normalize({-m[8], -m[9], -m[10]});
  return {m[12] + 3.0f * fwd.x, m[13] + 0.5f, m[14] + 3.0f * fwd.z};
}

SceneSurfaceCacheUpload voxelizeStaticScene(std::span<const VoxelMeshInstance> instances,
                                            const WorldProbeGridConfig& inputCfg, std::uint64_t sceneGeneration,
                                            bool allowDowngrade, std::uint64_t uploadRevision) {
  ATL_PROFILE_SCOPE("DiffuseGiVoxelizeStatic");
  WorldProbeGridConfig cfg = inputCfg;
  cfg.useSurfaceCache = true;
  const std::uint32_t n = cfg.romaResolution;
  const std::uint32_t wpc = cfg.wordsPerColumn();
  const auto he = cfg.effectiveHalfExtents();
  const Vec3f volCenter{cfg.volumeCenter[0], cfg.volumeCenter[1], cfg.volumeCenter[2]};
  const Vec3f volHalf{he[0], he[1], he[2]};
  const Vec3f volMin = volCenter - volHalf;
  const Vec3f volMax = volCenter + volHalf;
  const Vec3f cellSize{(2.0f * volHalf.x) / static_cast<float>(n), (2.0f * volHalf.y) / static_cast<float>(n),
                       (2.0f * volHalf.z) / static_cast<float>(n)};
  const Vec3f cellHalf = cellSize * 0.5f;
  const Vec3f invCell{1.0f / cellSize.x, 1.0f / cellSize.y, 1.0f / cellSize.z};

  const std::size_t totalVoxels = std::size_t{n} * n * n;
  std::vector<std::uint32_t> bomWords(std::size_t{n} * n * wpc, 0U);
  std::vector<std::int32_t> voxelToAccum(totalVoxels, -1);
  std::vector<VoxelAccum> accums;
  accums.reserve(std::min<std::size_t>(cfg.maxSurfaceRecords, 65536U));

  for (const auto& inst : instances) {
    if (inst.blendTransparent || inst.geometry == nullptr || inst.geometry->positions.empty() ||
        inst.geometry->indices.size() < 3U) {
      continue;
    }
    // Coarse world AABB reject before touching triangles (reuses precomputed bounds when available).
    Vec3f instMin{};
    Vec3f instMax{};
    if (inst.hasWorldBounds) {
      instMin = {inst.worldMin[0], inst.worldMin[1], inst.worldMin[2]};
      instMax = {inst.worldMax[0], inst.worldMax[1], inst.worldMax[2]};
    } else {
      instMin = {std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
                 std::numeric_limits<float>::max()};
      instMax = {std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
                 std::numeric_limits<float>::lowest()};
      for (int corner = 0; corner < 8; ++corner) {
        const std::array<float, 3> p{(corner & 1) ? inst.geometry->localMax[0] : inst.geometry->localMin[0],
                                     (corner & 2) ? inst.geometry->localMax[1] : inst.geometry->localMin[1],
                                     (corner & 4) ? inst.geometry->localMax[2] : inst.geometry->localMin[2]};
        const Vec3f wp = transformPoint(inst.worldMatrix, p);
        instMin.x = std::min(instMin.x, wp.x);
        instMin.y = std::min(instMin.y, wp.y);
        instMin.z = std::min(instMin.z, wp.z);
        instMax.x = std::max(instMax.x, wp.x);
        instMax.y = std::max(instMax.y, wp.y);
        instMax.z = std::max(instMax.z, wp.z);
      }
    }
    if (instMax.x < volMin.x || instMin.x > volMax.x || instMax.y < volMin.y || instMin.y > volMax.y ||
        instMax.z < volMin.z || instMin.z > volMax.z) {
      continue;
    }

    const Vec3f matAlbedo = inst.pureMetal ? Vec3f{0.0f, 0.0f, 0.0f}
                                           : Vec3f{std::clamp(inst.linearAlbedo[0], 0.0f, 0.95f),
                                                   std::clamp(inst.linearAlbedo[1], 0.0f, 0.95f),
                                                   std::clamp(inst.linearAlbedo[2], 0.0f, 0.95f)};
    const Vec3f matEmissive{std::max(inst.linearEmissive[0], 0.0f), std::max(inst.linearEmissive[1], 0.0f),
                            std::max(inst.linearEmissive[2], 0.0f)};

    const auto& pos = inst.geometry->positions;
    const auto& idx = inst.geometry->indices;
    const std::size_t triCount = idx.size() / 3U;
    for (std::size_t t = 0; t < triCount; ++t) {
      const std::uint32_t i0 = idx[t * 3U + 0U];
      const std::uint32_t i1 = idx[t * 3U + 1U];
      const std::uint32_t i2 = idx[t * 3U + 2U];
      if (i0 >= pos.size() || i1 >= pos.size() || i2 >= pos.size()) continue;
      const Vec3f v0 = transformPoint(inst.worldMatrix, pos[i0]);
      const Vec3f v1 = transformPoint(inst.worldMatrix, pos[i1]);
      const Vec3f v2 = transformPoint(inst.worldMatrix, pos[i2]);

      const Vec3f triMin{std::min({v0.x, v1.x, v2.x}), std::min({v0.y, v1.y, v2.y}), std::min({v0.z, v1.z, v2.z})};
      const Vec3f triMax{std::max({v0.x, v1.x, v2.x}), std::max({v0.y, v1.y, v2.y}), std::max({v0.z, v1.z, v2.z})};
      if (triMax.x < volMin.x || triMin.x > volMax.x || triMax.y < volMin.y || triMin.y > volMax.y ||
          triMax.z < volMin.z || triMin.z > volMax.z) {
        continue;
      }

      const Vec3f rawN = cross(v1 - v0, v2 - v0);
      const float dblArea = length(rawN);
      if (dblArea < 1e-8f) continue;
      const float area = 0.5f * dblArea;
      const Vec3f unitN = rawN * (1.0f / dblArea);

      const int x0 = std::clamp(static_cast<int>(std::floor((triMin.x - volMin.x) * invCell.x)), 0, static_cast<int>(n) - 1);
      const int x1 = std::clamp(static_cast<int>(std::floor((triMax.x - volMin.x) * invCell.x)), 0, static_cast<int>(n) - 1);
      const int y0 = std::clamp(static_cast<int>(std::floor((triMin.y - volMin.y) * invCell.y)), 0, static_cast<int>(n) - 1);
      const int y1 = std::clamp(static_cast<int>(std::floor((triMax.y - volMin.y) * invCell.y)), 0, static_cast<int>(n) - 1);
      const int z0 = std::clamp(static_cast<int>(std::floor((triMin.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);
      const int z1 = std::clamp(static_cast<int>(std::floor((triMax.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);

      for (int y = y0; y <= y1; ++y) {
        const float cy = volMin.y + (static_cast<float>(y) + 0.5f) * cellSize.y;
        for (int x = x0; x <= x1; ++x) {
          const float cx = volMin.x + (static_cast<float>(x) + 0.5f) * cellSize.x;
          const std::size_t colBase = (static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y)) * wpc;
          for (int z = z0; z <= z1; ++z) {
            const float cz = volMin.z + (static_cast<float>(z) + 0.5f) * cellSize.z;
            if (!triangleOverlapsBox(v0, v1, v2, {cx, cy, cz}, cellHalf)) continue;
            bomWords[colBase + (static_cast<std::size_t>(z) >> 5U)] |= (1U << (static_cast<std::uint32_t>(z) & 31U));
            const std::size_t flat = static_cast<std::size_t>(x) + n * (static_cast<std::size_t>(y) + n * static_cast<std::size_t>(z));
            std::int32_t slot = voxelToAccum[flat];
            if (slot < 0) {
              slot = static_cast<std::int32_t>(accums.size());
              voxelToAccum[flat] = slot;
              accums.push_back(VoxelAccum{});
            }
            VoxelAccum& acc = accums[static_cast<std::size_t>(slot)];
            if (acc.areaSum > 0.0f && dot(normalize(acc.normalSum), unitN) < -0.25f) {
              acc.flags |= 3U;  // doubleSided + conflict
            }
            if (inst.isPureGiCard) acc.flags |= 4U;  // kSurfaceVoxelFlagPureGiCard (Spec 0363 / ADR 0396 D2)
            acc.normalSum = acc.normalSum + unitN * area;
            acc.albedoSum = acc.albedoSum + matAlbedo * area;
            acc.emissiveSum = acc.emissiveSum + matEmissive * area;
            acc.areaSum += area;
          }
        }
      }
    }
  }

  if (accums.size() > cfg.maxSurfaceRecords) {
    if (allowDowngrade && cfg.romaResolution > 64U) {
      WorldProbeGridConfig downgraded = cfg;
      downgraded.romaResolution = (cfg.romaResolution == 128U) ? 96U : 64U;
      ATLANTIS_LOG_WARN("Diffuse GI voxelizer occupied={} exceeds maxSurfaceRecords={} at {}^3; downgrading to {}^3",
                        accums.size(), cfg.maxSurfaceRecords, cfg.romaResolution, downgraded.romaResolution);
      return voxelizeStaticScene(instances, downgraded, sceneGeneration, downgraded.romaResolution > 64U,
                                 uploadRevision);
    }
    SceneSurfaceCacheUpload refused{};
    refused.config = cfg;
    refused.sceneGeneration = sceneGeneration;
    refused.uploadRevision = uploadRevision;
    refused.refusal = "probe-gi-surface-overflow";
    return refused;
  }

  std::vector<std::uint32_t> columnOffsets(std::size_t{n} * n, 0U);
  std::vector<SurfaceVoxelStaticGpu> surfaceStatic;
  surfaceStatic.reserve(accums.size());
  for (std::uint32_t y = 0; y < n; ++y) {
    for (std::uint32_t x = 0; x < n; ++x) {
      const std::size_t col = static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y);
      columnOffsets[col] = static_cast<std::uint32_t>(surfaceStatic.size());
      const std::size_t colBase = col * wpc;
      for (std::uint32_t z = 0; z < n; ++z) {
        if (((bomWords[colBase + (z >> 5U)] >> (z & 31U)) & 1U) == 0U) continue;
        const std::size_t flat = static_cast<std::size_t>(x) + n * (static_cast<std::size_t>(y) + n * static_cast<std::size_t>(z));
        const VoxelAccum& acc = accums[static_cast<std::size_t>(voxelToAccum[flat])];
        const float invA = acc.areaSum > 1e-8f ? (1.0f / acc.areaSum) : 1.0f;
        const Vec3f avgAlbedo = acc.albedoSum * invA;
        const Vec3f avgEmissive = acc.emissiveSum * invA;
        const std::uint32_t r8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.x, 0.0f, 1.0f) * 255.0f));
        const std::uint32_t g8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.y, 0.0f, 1.0f) * 255.0f));
        const std::uint32_t b8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.z, 0.0f, 1.0f) * 255.0f));
        const std::uint32_t conf8 = (acc.flags & 2U) ? 153U : 255U;
        surfaceStatic.push_back(SurfaceVoxelStaticGpu{
            .octNormal = packOctNormal16Cpu(acc.normalSum),
            .albedoAndFlags = r8 | (g8 << 8U) | (b8 << 16U) | (static_cast<std::uint32_t>(acc.flags) << 24U),
            .emissiveRgb9e5 = packRgb9e5Cpu(avgEmissive),
            .packedVoxelCoord = x | (y << 8U) | (z << 16U) | (conf8 << 24U),
        });
      }
    }
  }

  auto isOccupied = [&](int vx, int vy, int vz) noexcept -> bool {
    if (vx < 0 || vx >= static_cast<int>(n) || vy < 0 || vy >= static_cast<int>(n) || vz < 0 ||
        vz >= static_cast<int>(n)) {
      return false;
    }
    const std::size_t colBase = (static_cast<std::size_t>(vx) + n * static_cast<std::size_t>(vy)) * wpc;
    return ((bomWords[colBase + (static_cast<std::size_t>(vz) >> 5U)] >> (static_cast<std::uint32_t>(vz) & 31U)) & 1U) != 0U;
  };

  std::vector<WorldProbeSlotGpu> slots(cfg.totalSlots());
  const float maxNudge = 0.25f * cfg.spacing;
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz) {
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy) {
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        Vec3f pos{cfg.gridOrigin[0] + static_cast<float>(gx) * cfg.spacing,
                  cfg.gridOrigin[1] + static_cast<float>(gy) * cfg.spacing,
                  cfg.gridOrigin[2] + static_cast<float>(gz) * cfg.spacing};
        const int vx = std::clamp(static_cast<int>(std::floor((pos.x - volMin.x) * invCell.x)), 0, static_cast<int>(n) - 1);
        const int vy = std::clamp(static_cast<int>(std::floor((pos.y - volMin.y) * invCell.y)), 0, static_cast<int>(n) - 1);
        const int vz = std::clamp(static_cast<int>(std::floor((pos.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);
        bool active = !isOccupied(vx, vy, vz);
        if (!active) {
          // Probe sits on a surface voxel: try nudging into an adjacent air voxel within 0.25*spacing.
          static constexpr std::array<std::array<int, 3>, 6> kDirs{{
              {0, 1, 0}, {1, 0, 0}, {-1, 0, 0}, {0, 0, 1}, {0, 0, -1}, {0, -1, 0},
          }};
          for (const auto& d : kDirs) {
            if (!isOccupied(vx + d[0], vy + d[1], vz + d[2])) {
              pos.x += std::clamp(static_cast<float>(d[0]) * cellSize.x, -maxNudge, maxNudge);
              pos.y += std::clamp(static_cast<float>(d[1]) * cellSize.y, -maxNudge, maxNudge);
              pos.z += std::clamp(static_cast<float>(d[2]) * cellSize.z, -maxNudge, maxNudge);
              active = true;
              break;
            }
          }
        }
        slots[idx].posAndFlags = {pos.x, pos.y, pos.z, std::bit_cast<float>(active ? 1U : 0U)};
      }
    }
  }

  SceneSurfaceCacheUpload out{};
  out.config = cfg;
  out.bomWords = std::move(bomWords);
  out.axes = generateBoxProjectedRomaAxes(n, cfg.volumeCenter, he);
  out.columnOffsets = std::move(columnOffsets);
  out.surfaceStatic = std::move(surfaceStatic);
  out.initialSlots = std::move(slots);
  out.sceneGeneration = sceneGeneration;
  out.uploadRevision = uploadRevision;
  return out;
}

SceneSurfaceCacheUpload updateIncrementalNearVoxelScene(
    IncrementalNearVoxelState& state, const StaticVoxelSceneCache& cache, const std::array<float, 3>& targetCenter,
    bool snapCenter, std::uint64_t sceneGeneration, std::uint64_t uploadRevision, bool geometryDirty,
    bool materialDirty, const std::array<float, 3>& dirtyMin, const std::array<float, 3>& dirtyMax) {
  ATL_PROFILE_SCOPE("DiffuseGiVoxelizeIncremental");
  WorldProbeGridConfig cfg = cache.baseConfig;
  const float spacing = std::max(cfg.spacing, 1e-3f);
  if (snapCenter && cache.scrollable) {
    const auto snap = [spacing](float v) { return std::round(v / spacing) * spacing; };
    cfg.volumeCenter = {snap(targetCenter[0]), snap(targetCenter[1]), snap(targetCenter[2])};
  } else {
    cfg.volumeCenter = targetCenter;
  }
  cfg.gridOrigin = {
      cfg.volumeCenter[0] - 0.5f * static_cast<float>(cfg.gridDims[0] - 1U) * cfg.spacing,
      cfg.volumeCenter[1] - 0.5f * static_cast<float>(cfg.gridDims[1] - 1U) * cfg.spacing,
      cfg.volumeCenter[2] - 0.5f * static_cast<float>(cfg.gridDims[2] - 1U) * cfg.spacing,
  };

  auto fullFallback = [&]() -> SceneSurfaceCacheUpload {
    auto full = recenterVoxelScene(cache, targetCenter, sceneGeneration, uploadRevision, snapCenter);
    if (full.refusal.empty() && !full.bomWords.empty()) state.captureFrom(full);
    return full;
  };

  const auto sameVec3 = [](const std::array<float, 3>& a, const std::array<float, 3>& b) noexcept {
    return std::fabs(a[0] - b[0]) <= 1e-4f && std::fabs(a[1] - b[1]) <= 1e-4f && std::fabs(a[2] - b[2]) <= 1e-4f;
  };
  const auto he = cfg.effectiveHalfExtents();
  const bool validDirtyBox = dirtyMin[0] <= dirtyMax[0] && dirtyMin[1] <= dirtyMax[1] && dirtyMin[2] <= dirtyMax[2];
  if (!state.valid() || !cache.meshes || !validDirtyBox || state.sceneGeneration != sceneGeneration ||
      state.config.romaResolution != cfg.romaResolution || state.config.gridDims != cfg.gridDims ||
      std::fabs(state.config.spacing - cfg.spacing) > 1e-4f || !sameVec3(state.config.volumeCenter, cfg.volumeCenter) ||
      !sameVec3(state.config.effectiveHalfExtents(), he)) {
    return fullFallback();
  }

  const std::uint32_t n = state.config.romaResolution;
  const std::uint32_t wpc = state.config.wordsPerColumn();
  const Vec3f volCenter{state.config.volumeCenter[0], state.config.volumeCenter[1], state.config.volumeCenter[2]};
  const Vec3f volHalf{he[0], he[1], he[2]};
  const Vec3f volMin = volCenter - volHalf;
  const Vec3f volMax = volCenter + volHalf;
  const Vec3f cellSize{(2.0f * volHalf.x) / static_cast<float>(n), (2.0f * volHalf.y) / static_cast<float>(n),
                       (2.0f * volHalf.z) / static_cast<float>(n)};
  const Vec3f cellHalf = cellSize * 0.5f;
  const Vec3f invCell{1.0f / cellSize.x, 1.0f / cellSize.y, 1.0f / cellSize.z};

  const int pad = geometryDirty ? 1 : 0;
  const int colX0 = std::clamp(static_cast<int>(std::floor((dirtyMin[0] - volMin.x) * invCell.x)) - pad, 0,
                               static_cast<int>(n) - 1);
  const int colX1 = std::clamp(static_cast<int>(std::floor((dirtyMax[0] - volMin.x) * invCell.x)) + pad, 0,
                               static_cast<int>(n) - 1);
  const int colY0 = std::clamp(static_cast<int>(std::floor((dirtyMin[1] - volMin.y) * invCell.y)) - pad, 0,
                               static_cast<int>(n) - 1);
  const int colY1 = std::clamp(static_cast<int>(std::floor((dirtyMax[1] - volMin.y) * invCell.y)) + pad, 0,
                               static_cast<int>(n) - 1);
  const std::uint32_t dW = static_cast<std::uint32_t>(colX1 - colX0 + 1);
  const std::uint32_t dH = static_cast<std::uint32_t>(colY1 - colY0 + 1);
  if (static_cast<std::size_t>(dW) * dH > (std::size_t{n} * n) / 2U) {
    return fullFallback();
  }

  // Dirty XY slab spanning full Z so every dirty column matches full voxelizeStaticScene() bit-for-bit.
  const std::array<float, 3> slabMin{volMin.x + static_cast<float>(colX0) * cellSize.x,
                                     volMin.y + static_cast<float>(colY0) * cellSize.y, volMin.z};
  const std::array<float, 3> slabMax{volMin.x + static_cast<float>(colX1 + 1) * cellSize.x,
                                     volMin.y + static_cast<float>(colY1 + 1) * cellSize.y, volMax.z};

  std::vector<std::uint32_t> dirtyBom(std::size_t{dW} * dH * wpc, 0U);
  std::vector<std::int32_t> localVoxelToAccum(std::size_t{dW} * dH * n, -1);
  std::vector<VoxelAccum> localAccums;
  localAccums.reserve(std::min<std::size_t>(std::size_t{dW} * dH * 8U, 16384U));

  for (const auto& inst : cache.instances) {
    if (inst.worldMax[0] < slabMin[0] || inst.worldMin[0] > slabMax[0] || inst.worldMax[1] < slabMin[1] ||
        inst.worldMin[1] > slabMax[1] || inst.worldMax[2] < slabMin[2] || inst.worldMin[2] > slabMax[2]) {
      continue;
    }
    const auto git = cache.meshes->find(inst.meshAsset);
    if (git == cache.meshes->end() || git->second.positions.empty() || git->second.indices.size() < 3U) continue;

    const Vec3f matAlbedo = inst.pureMetal ? Vec3f{0.0f, 0.0f, 0.0f}
                                           : Vec3f{std::clamp(inst.linearAlbedo[0], 0.0f, 0.95f),
                                                   std::clamp(inst.linearAlbedo[1], 0.0f, 0.95f),
                                                   std::clamp(inst.linearAlbedo[2], 0.0f, 0.95f)};
    const Vec3f matEmissive{std::max(inst.linearEmissive[0], 0.0f), std::max(inst.linearEmissive[1], 0.0f),
                            std::max(inst.linearEmissive[2], 0.0f)};
    const auto& pos = git->second.positions;
    const auto& idx = git->second.indices;
    const std::size_t triCount = idx.size() / 3U;
    for (std::size_t t = 0; t < triCount; ++t) {
      const std::uint32_t i0 = idx[t * 3U + 0U];
      const std::uint32_t i1 = idx[t * 3U + 1U];
      const std::uint32_t i2 = idx[t * 3U + 2U];
      if (i0 >= pos.size() || i1 >= pos.size() || i2 >= pos.size()) continue;
      const Vec3f v0 = transformPoint(inst.worldMatrix, pos[i0]);
      const Vec3f v1 = transformPoint(inst.worldMatrix, pos[i1]);
      const Vec3f v2 = transformPoint(inst.worldMatrix, pos[i2]);

      const Vec3f triMin{std::min({v0.x, v1.x, v2.x}), std::min({v0.y, v1.y, v2.y}), std::min({v0.z, v1.z, v2.z})};
      const Vec3f triMax{std::max({v0.x, v1.x, v2.x}), std::max({v0.y, v1.y, v2.y}), std::max({v0.z, v1.z, v2.z})};
      if (triMax.x < slabMin[0] || triMin.x > slabMax[0] || triMax.y < slabMin[1] || triMin.y > slabMax[1] ||
          triMax.z < slabMin[2] || triMin.z > slabMax[2]) {
        continue;
      }

      const Vec3f rawN = cross(v1 - v0, v2 - v0);
      const float dblArea = length(rawN);
      if (dblArea < 1e-8f) continue;
      const float area = 0.5f * dblArea;
      const Vec3f unitN = rawN * (1.0f / dblArea);

      const int x0 = std::max(colX0, std::clamp(static_cast<int>(std::floor((triMin.x - volMin.x) * invCell.x)), 0,
                                                static_cast<int>(n) - 1));
      const int x1 = std::min(colX1, std::clamp(static_cast<int>(std::floor((triMax.x - volMin.x) * invCell.x)), 0,
                                                static_cast<int>(n) - 1));
      const int y0 = std::max(colY0, std::clamp(static_cast<int>(std::floor((triMin.y - volMin.y) * invCell.y)), 0,
                                                static_cast<int>(n) - 1));
      const int y1 = std::min(colY1, std::clamp(static_cast<int>(std::floor((triMax.y - volMin.y) * invCell.y)), 0,
                                                static_cast<int>(n) - 1));
      const int z0 =
          std::clamp(static_cast<int>(std::floor((triMin.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);
      const int z1 =
          std::clamp(static_cast<int>(std::floor((triMax.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);

      for (int y = y0; y <= y1; ++y) {
        const float cy = volMin.y + (static_cast<float>(y) + 0.5f) * cellSize.y;
        const std::size_t ly = static_cast<std::size_t>(y - colY0);
        for (int x = x0; x <= x1; ++x) {
          const float cx = volMin.x + (static_cast<float>(x) + 0.5f) * cellSize.x;
          const std::size_t lx = static_cast<std::size_t>(x - colX0);
          const std::size_t localCol = lx + dW * ly;
          const std::size_t localBomBase = localCol * wpc;
          for (int z = z0; z <= z1; ++z) {
            const float cz = volMin.z + (static_cast<float>(z) + 0.5f) * cellSize.z;
            if (!triangleOverlapsBox(v0, v1, v2, {cx, cy, cz}, cellHalf)) continue;
            dirtyBom[localBomBase + (static_cast<std::size_t>(z) >> 5U)] |=
                (1U << (static_cast<std::uint32_t>(z) & 31U));
            const std::size_t localFlat = localCol * n + static_cast<std::size_t>(z);
            std::int32_t slot = localVoxelToAccum[localFlat];
            if (slot < 0) {
              slot = static_cast<std::int32_t>(localAccums.size());
              localVoxelToAccum[localFlat] = slot;
              localAccums.push_back(VoxelAccum{});
            }
            VoxelAccum& acc = localAccums[static_cast<std::size_t>(slot)];
            if (acc.areaSum > 0.0f && dot(normalize(acc.normalSum), unitN) < -0.25f) {
              acc.flags |= 3U;
            }
            if (inst.isPureGiCard) acc.flags |= 4U;  // kSurfaceVoxelFlagPureGiCard (Spec 0363 / ADR 0396 D2)
            acc.normalSum = acc.normalSum + unitN * area;
            acc.albedoSum = acc.albedoSum + matAlbedo * area;
            acc.emissiveSum = acc.emissiveSum + matEmissive * area;
            acc.areaSum += area;
          }
        }
      }
    }
  }

  auto packRecord = [&](std::uint32_t x, std::uint32_t y, std::uint32_t z, const VoxelAccum& acc) noexcept {
    const float invA = acc.areaSum > 1e-8f ? (1.0f / acc.areaSum) : 1.0f;
    const Vec3f avgAlbedo = acc.albedoSum * invA;
    const Vec3f avgEmissive = acc.emissiveSum * invA;
    const std::uint32_t r8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.x, 0.0f, 1.0f) * 255.0f));
    const std::uint32_t g8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.y, 0.0f, 1.0f) * 255.0f));
    const std::uint32_t b8 = static_cast<std::uint32_t>(std::lround(std::clamp(avgAlbedo.z, 0.0f, 1.0f) * 255.0f));
    const std::uint32_t conf8 = (acc.flags & 2U) ? 153U : 255U;
    return SurfaceVoxelStaticGpu{
        .octNormal = packOctNormal16Cpu(acc.normalSum),
        .albedoAndFlags = r8 | (g8 << 8U) | (b8 << 16U) | (static_cast<std::uint32_t>(acc.flags) << 24U),
        .emissiveRgb9e5 = packRgb9e5Cpu(avgEmissive),
        .packedVoxelCoord = x | (y << 8U) | (z << 16U) | (conf8 << 24U),
    };
  };

  bool bomIdentical = !geometryDirty && materialDirty;
  if (bomIdentical) {
    for (int y = colY0; bomIdentical && y <= colY1; ++y) {
      const std::size_t ly = static_cast<std::size_t>(y - colY0);
      for (int x = colX0; bomIdentical && x <= colX1; ++x) {
        const std::size_t lx = static_cast<std::size_t>(x - colX0);
        const std::size_t localBase = (lx + dW * ly) * wpc;
        const std::size_t globalBase = (static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y)) * wpc;
        for (std::uint32_t w = 0; w < wpc; ++w) {
          if (dirtyBom[localBase + w] != state.bomWords[globalBase + w]) {
            bomIdentical = false;
            break;
          }
        }
      }
    }
  }

  const std::array<float, 3> paddedDirtyMin{
      std::max(volMin.x, dirtyMin[0] - cellSize.x),
      std::max(volMin.y, dirtyMin[1] - cellSize.y),
      std::max(volMin.z, dirtyMin[2] - cellSize.z),
  };
  const std::array<float, 3> paddedDirtyMax{
      std::min(volMax.x, dirtyMax[0] + cellSize.x),
      std::min(volMax.y, dirtyMax[1] + cellSize.y),
      std::min(volMax.z, dirtyMax[2] + cellSize.z),
  };

  if (bomIdentical) {
    std::uint32_t firstRec = static_cast<std::uint32_t>(state.surfaceStatic.size());
    std::uint32_t lastRec = 0U;
    bool anyRec = false;
    for (int y = colY0; y <= colY1; ++y) {
      const std::size_t ly = static_cast<std::size_t>(y - colY0);
      for (int x = colX0; x <= colX1; ++x) {
        const std::size_t lx = static_cast<std::size_t>(x - colX0);
        const std::size_t localCol = lx + dW * ly;
        const std::size_t globalCol = static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y);
        const std::size_t localBomBase = localCol * wpc;
        std::uint32_t recIdx = state.columnOffsets[globalCol];
        for (std::uint32_t z = 0; z < n; ++z) {
          if (((dirtyBom[localBomBase + (z >> 5U)] >> (z & 31U)) & 1U) == 0U) continue;
          const std::int32_t slot = localVoxelToAccum[localCol * n + z];
          if (slot >= 0 && recIdx < state.surfaceStatic.size()) {
            state.surfaceStatic[recIdx] =
                packRecord(static_cast<std::uint32_t>(x), static_cast<std::uint32_t>(y), z,
                           localAccums[static_cast<std::size_t>(slot)]);
            firstRec = std::min(firstRec, recIdx);
            lastRec = std::max(lastRec, recIdx);
            anyRec = true;
          }
          ++recIdx;
        }
      }
    }
    SceneSurfaceCacheUpload out{};
    out.config = state.config;
    out.bomWords = state.bomWords;
    out.axes = state.axes;
    out.columnOffsets = state.columnOffsets;
    out.surfaceStatic = state.surfaceStatic;
    out.initialSlots = state.initialSlots;
    out.sceneGeneration = sceneGeneration;
    out.uploadRevision = uploadRevision;
    out.updateKind = renderer::SurfaceCacheUpdateKind::MaterialOnly;
    out.dirtyWorldMin = paddedDirtyMin;
    out.dirtyWorldMax = paddedDirtyMax;
    out.dirtyRecordOffset = anyRec ? firstRec : 0U;
    out.dirtyRecordCount = anyRec ? (lastRec - firstRec + 1U) : 0U;
    return out;
  }

  // IncrementalGeometry: splice dirty columns into BOM, columnOffsets, and surfaceStatic; re-nudge local probes.
  const std::size_t totalCols = std::size_t{n} * n;
  const std::size_t firstDirtyCol = static_cast<std::size_t>(colX0) + n * static_cast<std::size_t>(colY0);
  const std::uint32_t firstDirtyRec = state.columnOffsets[firstDirtyCol];

  std::size_t oldDirtyRecs = 0U;
  for (int y = colY0; y <= colY1; ++y) {
    for (int x = colX0; x <= colX1; ++x) {
      const std::size_t col = static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y);
      const std::uint32_t start = state.columnOffsets[col];
      const std::uint32_t end =
          (col + 1U < totalCols) ? state.columnOffsets[col + 1U] : static_cast<std::uint32_t>(state.surfaceStatic.size());
      oldDirtyRecs += static_cast<std::size_t>(end - start);
    }
  }
  const std::size_t newTotalRecs = state.surfaceStatic.size() - oldDirtyRecs + localAccums.size();
  if (newTotalRecs > state.config.maxSurfaceRecords) {
    return fullFallback();
  }

  for (int y = colY0; y <= colY1; ++y) {
    const std::size_t ly = static_cast<std::size_t>(y - colY0);
    for (int x = colX0; x <= colX1; ++x) {
      const std::size_t lx = static_cast<std::size_t>(x - colX0);
      const std::size_t localBase = (lx + dW * ly) * wpc;
      const std::size_t globalBase = (static_cast<std::size_t>(x) + n * static_cast<std::size_t>(y)) * wpc;
      for (std::uint32_t w = 0; w < wpc; ++w) state.bomWords[globalBase + w] = dirtyBom[localBase + w];
    }
  }

  std::vector<SurfaceVoxelStaticGpu> nextStatic;
  nextStatic.reserve(newTotalRecs);
  nextStatic.insert(nextStatic.end(), state.surfaceStatic.begin(), state.surfaceStatic.begin() + firstDirtyRec);
  std::vector<std::uint32_t> nextOffsets = state.columnOffsets;

  const std::size_t afterDirtyRowCol = static_cast<std::size_t>(colY1 + 1) * n;
  for (std::size_t col = firstDirtyCol; col < std::min(afterDirtyRowCol, totalCols); ++col) {
    nextOffsets[col] = static_cast<std::uint32_t>(nextStatic.size());
    const int x = static_cast<int>(col % n);
    const int y = static_cast<int>(col / n);
    if (x >= colX0 && x <= colX1 && y >= colY0 && y <= colY1) {
      const std::size_t localCol = static_cast<std::size_t>(x - colX0) + dW * static_cast<std::size_t>(y - colY0);
      const std::size_t localBomBase = localCol * wpc;
      for (std::uint32_t z = 0; z < n; ++z) {
        if (((dirtyBom[localBomBase + (z >> 5U)] >> (z & 31U)) & 1U) == 0U) continue;
        const std::int32_t slot = localVoxelToAccum[localCol * n + z];
        nextStatic.push_back(packRecord(static_cast<std::uint32_t>(x), static_cast<std::uint32_t>(y), z,
                                        localAccums[static_cast<std::size_t>(slot)]));
      }
    } else {
      const std::uint32_t start = state.columnOffsets[col];
      const std::uint32_t end =
          (col + 1U < totalCols) ? state.columnOffsets[col + 1U] : static_cast<std::uint32_t>(state.surfaceStatic.size());
      nextStatic.insert(nextStatic.end(), state.surfaceStatic.begin() + start, state.surfaceStatic.begin() + end);
    }
  }
  if (afterDirtyRowCol < totalCols) {
    const std::uint32_t oldTailStart = state.columnOffsets[afterDirtyRowCol];
    const std::int64_t delta = static_cast<std::int64_t>(nextStatic.size()) - static_cast<std::int64_t>(oldTailStart);
    for (std::size_t col = afterDirtyRowCol; col < totalCols; ++col) {
      nextOffsets[col] = static_cast<std::uint32_t>(static_cast<std::int64_t>(state.columnOffsets[col]) + delta);
    }
    nextStatic.insert(nextStatic.end(), state.surfaceStatic.begin() + oldTailStart, state.surfaceStatic.end());
  }
  state.columnOffsets = std::move(nextOffsets);
  state.surfaceStatic = std::move(nextStatic);

  // Re-nudge only probe slots whose voxel or 6-neighbors touch the dirty world AABB.
  auto isOccupied = [&](int vx, int vy, int vz) noexcept -> bool {
    if (vx < 0 || vx >= static_cast<int>(n) || vy < 0 || vy >= static_cast<int>(n) || vz < 0 ||
        vz >= static_cast<int>(n)) {
      return false;
    }
    const std::size_t colBase = (static_cast<std::size_t>(vx) + n * static_cast<std::size_t>(vy)) * wpc;
    return ((state.bomWords[colBase + (static_cast<std::size_t>(vz) >> 5U)] >> (static_cast<std::uint32_t>(vz) & 31U)) &
            1U) != 0U;
  };
  const float invSp = 1.0f / std::max(state.config.spacing, 1e-4f);
  const float probeMargin = std::max({cellSize.x, cellSize.y, cellSize.z}) * 2.0f + state.config.spacing * 0.5f;
  const int gx0 = std::clamp(
      static_cast<int>(std::floor((paddedDirtyMin[0] - probeMargin - state.config.gridOrigin[0]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[0]) - 1);
  const int gx1 = std::clamp(
      static_cast<int>(std::ceil((paddedDirtyMax[0] + probeMargin - state.config.gridOrigin[0]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[0]) - 1);
  const int gy0 = std::clamp(
      static_cast<int>(std::floor((paddedDirtyMin[1] - probeMargin - state.config.gridOrigin[1]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[1]) - 1);
  const int gy1 = std::clamp(
      static_cast<int>(std::ceil((paddedDirtyMax[1] + probeMargin - state.config.gridOrigin[1]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[1]) - 1);
  const int gz0 = std::clamp(
      static_cast<int>(std::floor((paddedDirtyMin[2] - probeMargin - state.config.gridOrigin[2]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[2]) - 1);
  const int gz1 = std::clamp(
      static_cast<int>(std::ceil((paddedDirtyMax[2] + probeMargin - state.config.gridOrigin[2]) * invSp)), 0,
      static_cast<int>(state.config.gridDims[2]) - 1);
  const float maxNudge = 0.25f * state.config.spacing;
  for (int gz = gz0; gz <= gz1; ++gz) {
    for (int gy = gy0; gy <= gy1; ++gy) {
      for (int gx = gx0; gx <= gx1; ++gx) {
        const std::uint32_t idx =
            static_cast<std::uint32_t>(gx) +
            state.config.gridDims[0] * (static_cast<std::uint32_t>(gy) + state.config.gridDims[1] * static_cast<std::uint32_t>(gz));
        Vec3f pos{state.config.gridOrigin[0] + static_cast<float>(gx) * state.config.spacing,
                  state.config.gridOrigin[1] + static_cast<float>(gy) * state.config.spacing,
                  state.config.gridOrigin[2] + static_cast<float>(gz) * state.config.spacing};
        const int vx = std::clamp(static_cast<int>(std::floor((pos.x - volMin.x) * invCell.x)), 0, static_cast<int>(n) - 1);
        const int vy = std::clamp(static_cast<int>(std::floor((pos.y - volMin.y) * invCell.y)), 0, static_cast<int>(n) - 1);
        const int vz = std::clamp(static_cast<int>(std::floor((pos.z - volMin.z) * invCell.z)), 0, static_cast<int>(n) - 1);
        bool active = !isOccupied(vx, vy, vz);
        if (!active) {
          static constexpr std::array<std::array<int, 3>, 6> kDirs{{
              {0, 1, 0}, {1, 0, 0}, {-1, 0, 0}, {0, 0, 1}, {0, 0, -1}, {0, -1, 0},
          }};
          for (const auto& d : kDirs) {
            if (!isOccupied(vx + d[0], vy + d[1], vz + d[2])) {
              pos.x += std::clamp(static_cast<float>(d[0]) * cellSize.x, -maxNudge, maxNudge);
              pos.y += std::clamp(static_cast<float>(d[1]) * cellSize.y, -maxNudge, maxNudge);
              pos.z += std::clamp(static_cast<float>(d[2]) * cellSize.z, -maxNudge, maxNudge);
              active = true;
              break;
            }
          }
        }
        state.initialSlots[idx].posAndFlags = {pos.x, pos.y, pos.z, std::bit_cast<float>(active ? 1U : 0U)};
      }
    }
  }

  SceneSurfaceCacheUpload out{};
  out.config = state.config;
  out.bomWords = state.bomWords;
  out.axes = state.axes;
  out.columnOffsets = state.columnOffsets;
  out.surfaceStatic = state.surfaceStatic;
  out.initialSlots = state.initialSlots;
  out.sceneGeneration = sceneGeneration;
  out.uploadRevision = uploadRevision;
  out.updateKind = renderer::SurfaceCacheUpdateKind::IncrementalGeometry;
  out.dirtyWorldMin = paddedDirtyMin;
  out.dirtyWorldMax = paddedDirtyMax;
  out.dirtyRecordOffset = firstDirtyRec;
  out.dirtyRecordCount = static_cast<std::uint32_t>(state.surfaceStatic.size() - firstDirtyRec);
  return out;
}

namespace {
[[nodiscard]] std::uint64_t voxelEntityKey(atlantis::world::ecs::EntityId e) noexcept {
  return (static_cast<std::uint64_t>(e.generation()) << 32U) | static_cast<std::uint64_t>(e.index());
}

[[nodiscard]] std::uint64_t voxelInstanceKey(const StaticVoxelInstance& inst) noexcept {
  return inst.syntheticKey != 0U ? inst.syntheticKey : voxelEntityKey(inst.entity);
}

[[nodiscard]] bool aabbOverlaps(const std::array<float, 3>& aMin, const std::array<float, 3>& aMax,
                                const std::array<float, 3>& bMin, const std::array<float, 3>& bMax) noexcept {
  return !(aMax[0] < bMin[0] || aMin[0] > bMax[0] || aMax[1] < bMin[1] || aMin[1] > bMax[1] ||
           aMax[2] < bMin[2] || aMin[2] > bMax[2]);
}

void computeTransformedBounds(const PickMeshGeometry& geom, const std::array<float, 16>& worldMatrix,
                              std::array<float, 3>& outMin, std::array<float, 3>& outMax) noexcept {
  Vec3f iMin{std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
             std::numeric_limits<float>::max()};
  Vec3f iMax{std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
             std::numeric_limits<float>::lowest()};
  for (int corner = 0; corner < 8; ++corner) {
    const std::array<float, 3> p{(corner & 1) ? geom.localMax[0] : geom.localMin[0],
                                 (corner & 2) ? geom.localMax[1] : geom.localMin[1],
                                 (corner & 4) ? geom.localMax[2] : geom.localMin[2]};
    const Vec3f wp = transformPoint(worldMatrix, p);
    iMin.x = std::min(iMin.x, wp.x);
    iMin.y = std::min(iMin.y, wp.y);
    iMin.z = std::min(iMin.z, wp.z);
    iMax.x = std::max(iMax.x, wp.x);
    iMax.y = std::max(iMax.y, wp.y);
    iMax.z = std::max(iMax.z, wp.z);
  }
  outMin = {iMin.x, iMin.y, iMin.z};
  outMax = {iMax.x, iMax.y, iMax.z};
}
}  // namespace

SceneSurfaceCacheUpload recenterVoxelScene(const StaticVoxelSceneCache& cache, const std::array<float, 3>& targetCenter,
                                           std::uint64_t sceneGeneration, std::uint64_t uploadRevision,
                                           bool snapCenter, const WorldProbeGridConfig* overrideConfig) {
  WorldProbeGridConfig cfg = overrideConfig != nullptr ? *overrideConfig : cache.baseConfig;
  const float spacing = std::max(cfg.spacing, 1e-3f);
  if (snapCenter && cache.scrollable) {
    const auto snap = [spacing](float v) { return std::round(v / spacing) * spacing; };
    cfg.volumeCenter = {snap(targetCenter[0]), snap(targetCenter[1]), snap(targetCenter[2])};
  } else {
    cfg.volumeCenter = targetCenter;
  }
  cfg.gridOrigin = {
      cfg.volumeCenter[0] - 0.5f * static_cast<float>(cfg.gridDims[0] - 1U) * cfg.spacing,
      cfg.volumeCenter[1] - 0.5f * static_cast<float>(cfg.gridDims[1] - 1U) * cfg.spacing,
      cfg.volumeCenter[2] - 0.5f * static_cast<float>(cfg.gridDims[2] - 1U) * cfg.spacing,
  };
  const auto he = cfg.effectiveHalfExtents();
  const std::array<float, 3> volMin{cfg.volumeCenter[0] - he[0], cfg.volumeCenter[1] - he[1],
                                    cfg.volumeCenter[2] - he[2]};
  const std::array<float, 3> volMax{cfg.volumeCenter[0] + he[0], cfg.volumeCenter[1] + he[1],
                                    cfg.volumeCenter[2] + he[2]};

  std::vector<VoxelMeshInstance> active;
  if (cache.meshes) {
    active.reserve(cache.instances.size());
    for (const auto& inst : cache.instances) {
      if (!aabbOverlaps(inst.worldMin, inst.worldMax, volMin, volMax)) continue;
      const auto git = cache.meshes->find(inst.meshAsset);
      if (git == cache.meshes->end() || git->second.positions.empty()) continue;
      active.push_back(VoxelMeshInstance{
          .geometry = &git->second,
          .worldMatrix = inst.worldMatrix,
          .linearAlbedo = inst.linearAlbedo,
          .linearEmissive = inst.linearEmissive,
          .worldMin = inst.worldMin,
          .worldMax = inst.worldMax,
          .hasWorldBounds = true,
          .pureMetal = inst.pureMetal,
          .isPureGiCard = inst.isPureGiCard,
      });
    }
  }
  auto result = voxelizeStaticScene(active, cfg, sceneGeneration, true, uploadRevision);
  ATLANTIS_LOG_INFO("Diffuse GI volume {} resolution={}^3 active_instances={}/{} records={} center=({:.2f},{:.2f},{:.2f}) refusal={}",
                    snapCenter ? "scroll" : "refresh", result.config.romaResolution, active.size(),
                    cache.instances.size(), result.surfaceStatic.size(), result.config.volumeCenter[0],
                    result.config.volumeCenter[1], result.config.volumeCenter[2],
                    result.refusal.empty() ? "none" : result.refusal);
  return result;
}

std::shared_ptr<StaticVoxelSceneCache> updateDynamicVoxelInstances(
    const StaticVoxelSceneCache& current, std::span<const DynamicVoxelTransformUpdate> updates,
    const std::array<float, 3>& activeCenter, const std::array<float, 3>& activeHalfExtents, float moveThreshold) {
  if (!current.meshes || current.instances.empty() || updates.empty()) return nullptr;
  const std::array<float, 3> volMin{activeCenter[0] - activeHalfExtents[0], activeCenter[1] - activeHalfExtents[1],
                                    activeCenter[2] - activeHalfExtents[2]};
  const std::array<float, 3> volMax{activeCenter[0] + activeHalfExtents[0], activeCenter[1] + activeHalfExtents[1],
                                    activeCenter[2] + activeHalfExtents[2]};
  const float moveThreshSq = moveThreshold * moveThreshold;

  std::shared_ptr<StaticVoxelSceneCache> next;
  for (const auto& upd : updates) {
    const auto idxIt = current.entityToIndex.find(voxelEntityKey(upd.entity));
    if (idxIt == current.entityToIndex.end() || idxIt->second >= current.instances.size()) continue;
    const auto& curInst = current.instances[idxIt->second];
    const float dx = upd.worldMatrix[12] - curInst.worldMatrix[12];
    const float dy = upd.worldMatrix[13] - curInst.worldMatrix[13];
    const float dz = upd.worldMatrix[14] - curInst.worldMatrix[14];
    const bool transMoved = (dx * dx + dy * dy + dz * dz) >= moveThreshSq;
    bool matChanged = transMoved;
    if (!matChanged) {
      for (std::size_t k = 0; k < 12U; ++k) {
        if (std::abs(upd.worldMatrix[k] - curInst.worldMatrix[k]) >= 0.05f) {
          matChanged = true;
          break;
        }
      }
    }
    if (!matChanged) continue;
    const auto meshIt = current.meshes->find(curInst.meshAsset);
    if (meshIt == current.meshes->end()) continue;
    std::array<float, 3> newMin{}, newMax{};
    computeTransformedBounds(meshIt->second, upd.worldMatrix, newMin, newMax);
    if (!aabbOverlaps(curInst.worldMin, curInst.worldMax, volMin, volMax) &&
        !aabbOverlaps(newMin, newMax, volMin, volMax)) {
      continue;
    }
    if (!next) next = std::make_shared<StaticVoxelSceneCache>(current);
    auto& dst = next->instances[idxIt->second];
    dst.worldMatrix = upd.worldMatrix;
    dst.worldMin = newMin;
    dst.worldMax = newMax;
  }
  return next;
}

DynamicVoxelSyncResult syncDynamicVoxelScene(
    const StaticVoxelSceneCache& current, std::span<const StaticVoxelInstance> liveInputs,
    const std::array<float, 3>& nearCenter, const std::array<float, 3>& nearHalfExtents,
    const std::array<float, 3>* farCenter, const std::array<float, 3>* farHalfExtents,
    const StaticVoxelMeshMap* extraMeshes, std::vector<std::uint8_t>* seenScratch,
    float nearMoveThreshold, float farMoveThreshold) {
  DynamicVoxelSyncResult out{};
  const std::array<float, 3> nearMin{nearCenter[0] - nearHalfExtents[0], nearCenter[1] - nearHalfExtents[1],
                                     nearCenter[2] - nearHalfExtents[2]};
  const std::array<float, 3> nearMax{nearCenter[0] + nearHalfExtents[0], nearCenter[1] + nearHalfExtents[1],
                                     nearCenter[2] + nearHalfExtents[2]};
  const bool hasFar = (farCenter != nullptr && farHalfExtents != nullptr);
  const std::array<float, 3> farMin = hasFar ? std::array<float, 3>{(*farCenter)[0] - (*farHalfExtents)[0],
                                                                    (*farCenter)[1] - (*farHalfExtents)[1],
                                                                    (*farCenter)[2] - (*farHalfExtents)[2]}
                                             : std::array<float, 3>{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> farMax = hasFar ? std::array<float, 3>{(*farCenter)[0] + (*farHalfExtents)[0],
                                                                    (*farCenter)[1] + (*farHalfExtents)[1],
                                                                    (*farCenter)[2] + (*farHalfExtents)[2]}
                                             : std::array<float, 3>{0.0f, 0.0f, 0.0f};
  const float nearThreshSq = nearMoveThreshold * nearMoveThreshold;
  const float farThreshSq = farMoveThreshold * farMoveThreshold;

  std::vector<std::uint8_t> localSeen;
  std::vector<std::uint8_t>& seen = seenScratch != nullptr ? *seenScratch : localSeen;
  const std::size_t origCount = current.instances.size();
  seen.assign(origCount, 0U);

  std::shared_ptr<StaticVoxelMeshMap> clonedMeshes;
  auto findGeometry = [&](atlantis::asset_system::AssetId meshId) -> const PickMeshGeometry* {
    if (clonedMeshes) {
      if (const auto it = clonedMeshes->find(meshId); it != clonedMeshes->end() && !it->second.positions.empty()) {
        return &it->second;
      }
    } else if (current.meshes) {
      if (const auto it = current.meshes->find(meshId); it != current.meshes->end() && !it->second.positions.empty()) {
        return &it->second;
      }
    }
    if (extraMeshes != nullptr) {
      if (const auto it = extraMeshes->find(meshId); it != extraMeshes->end() && !it->second.positions.empty()) {
        return &it->second;
      }
    }
    return nullptr;
  };
  auto ensureNext = [&]() {
    if (!out.nextCache) out.nextCache = std::make_shared<StaticVoxelSceneCache>(current);
  };
  auto ensureMeshInNext = [&](atlantis::asset_system::AssetId meshId, const PickMeshGeometry& geom) {
    if (clonedMeshes) {
      if (!clonedMeshes->contains(meshId)) clonedMeshes->emplace(meshId, geom);
      return;
    }
    if (current.meshes && current.meshes->contains(meshId)) return;
    clonedMeshes = current.meshes ? std::make_shared<StaticVoxelMeshMap>(*current.meshes)
                                  : std::make_shared<StaticVoxelMeshMap>();
    clonedMeshes->emplace(meshId, geom);
    out.nextCache->meshes = clonedMeshes;
  };

  auto expandNearDirtyBounds = [&](const std::array<float, 3>& bMin, const std::array<float, 3>& bMax) noexcept {
    if (!aabbOverlaps(bMin, bMax, nearMin, nearMax)) return;
    const std::array<float, 3> cMin{std::max(bMin[0], nearMin[0]), std::max(bMin[1], nearMin[1]),
                                    std::max(bMin[2], nearMin[2])};
    const std::array<float, 3> cMax{std::min(bMax[0], nearMax[0]), std::min(bMax[1], nearMax[1]),
                                    std::min(bMax[2], nearMax[2])};
    if (!out.hasNearDirtyBounds) {
      out.nearDirtyMin = cMin;
      out.nearDirtyMax = cMax;
      out.hasNearDirtyBounds = true;
    } else {
      for (std::size_t a = 0; a < 3U; ++a) {
        out.nearDirtyMin[a] = std::min(out.nearDirtyMin[a], cMin[a]);
        out.nearDirtyMax[a] = std::max(out.nearDirtyMax[a], cMax[a]);
      }
    }
  };

  for (const auto& in : liveInputs) {
    const std::uint64_t key = voxelInstanceKey(in);
    const auto idxIt = current.entityToIndex.find(key);
    if (idxIt != current.entityToIndex.end() && idxIt->second < origCount) {
      const std::size_t idx = idxIt->second;
      seen[idx] = 1U;
      const auto& cur = current.instances[idx];
      const bool meshChanged = (in.meshAsset != cur.meshAsset);
      bool matChanged = (in.pureMetal != cur.pureMetal) || (in.isPureGiCard != cur.isPureGiCard);
      for (std::size_t c = 0; !matChanged && c < 3U; ++c) {
        if (std::abs(in.linearAlbedo[c] - cur.linearAlbedo[c]) >= 0.02f ||
            std::abs(in.linearEmissive[c] - cur.linearEmissive[c]) >= 0.02f) {
          matChanged = true;
        }
      }
      const float dx = in.worldMatrix[12] - cur.worldMatrix[12];
      const float dy = in.worldMatrix[13] - cur.worldMatrix[13];
      const float dz = in.worldMatrix[14] - cur.worldMatrix[14];
      const float transSq = dx * dx + dy * dy + dz * dz;
      bool rotScaleChanged = false;
      for (std::size_t k = 0; k < 12U; ++k) {
        if (std::abs(in.worldMatrix[k] - cur.worldMatrix[k]) >= 0.025f) {
          rotScaleChanged = true;
          break;
        }
      }
      const bool nearGeomDelta = meshChanged || rotScaleChanged || (transSq >= nearThreshSq);
      const bool farGeomDelta = hasFar && (meshChanged || rotScaleChanged || (transSq >= farThreshSq));
      const bool nearDelta = nearGeomDelta || matChanged;
      const bool farDelta = farGeomDelta || (hasFar && matChanged);
      if (!nearDelta && !farDelta) continue;

      std::array<float, 3> newMin = cur.worldMin;
      std::array<float, 3> newMax = cur.worldMax;
      const PickMeshGeometry* geom = nullptr;
      if (meshChanged || rotScaleChanged || transSq > 0.0f) {
        geom = findGeometry(in.meshAsset);
        if (geom == nullptr) continue;
        computeTransformedBounds(*geom, in.worldMatrix, newMin, newMax);
      }
      const bool nearOverlap =
          aabbOverlaps(cur.worldMin, cur.worldMax, nearMin, nearMax) || aabbOverlaps(newMin, newMax, nearMin, nearMax);
      const bool farOverlap =
          hasFar &&
          (aabbOverlaps(cur.worldMin, cur.worldMax, farMin, farMax) || aabbOverlaps(newMin, newMax, farMin, farMax));
      const bool nearHit = nearDelta && nearOverlap;
      const bool farHit = farDelta && farOverlap;
      if (!nearHit && !farHit) continue;

      ensureNext();
      if (meshChanged && geom != nullptr) ensureMeshInNext(in.meshAsset, *geom);
      auto& dst = out.nextCache->instances[idx];
      dst.meshAsset = in.meshAsset;
      dst.worldMatrix = in.worldMatrix;
      dst.worldMin = newMin;
      dst.worldMax = newMax;
      dst.linearAlbedo = in.linearAlbedo;
      dst.linearEmissive = in.linearEmissive;
      dst.pureMetal = in.pureMetal;
      dst.isPureGiCard = in.isPureGiCard;
      out.nearDirty |= nearHit;
      out.farDirty |= farHit;
      if (nearHit) {
        out.nearGeometryDirty |= nearGeomDelta;
        out.nearMaterialDirty |= matChanged;
        expandNearDirtyBounds(cur.worldMin, cur.worldMax);
        expandNearDirtyBounds(newMin, newMax);
      }
      if (farHit) {
        out.farGeometryDirty |= farGeomDelta;
        out.farMaterialDirty |= matChanged;
      }
    } else {
      const PickMeshGeometry* geom = findGeometry(in.meshAsset);
      if (geom == nullptr) continue;
      std::array<float, 3> newMin{}, newMax{};
      computeTransformedBounds(*geom, in.worldMatrix, newMin, newMax);
      const bool nearHit = aabbOverlaps(newMin, newMax, nearMin, nearMax);
      const bool farHit = hasFar && aabbOverlaps(newMin, newMax, farMin, farMax);
      if (!nearHit && !farHit) continue;

      ensureNext();
      if (out.nextCache->entityToIndex.contains(key)) continue;
      ensureMeshInNext(in.meshAsset, *geom);
      StaticVoxelInstance added = in;
      added.worldMin = newMin;
      added.worldMax = newMax;
      const std::size_t newIdx = out.nextCache->instances.size();
      out.nextCache->instances.push_back(added);
      out.nextCache->entityToIndex.emplace(key, newIdx);
      out.nearDirty |= nearHit;
      out.farDirty |= farHit;
      if (nearHit) {
        out.nearGeometryDirty = true;
        expandNearDirtyBounds(newMin, newMax);
      }
      if (farHit) out.farGeometryDirty = true;
    }
  }

  bool anyRemoved = false;
  for (std::size_t idx = 0; idx < origCount; ++idx) {
    if (seen[idx] != 0U) continue;
    const auto& cur = current.instances[idx];
    const bool nearHit = aabbOverlaps(cur.worldMin, cur.worldMax, nearMin, nearMax);
    const bool farHit = hasFar && aabbOverlaps(cur.worldMin, cur.worldMax, farMin, farMax);
    if (!nearHit && !farHit) continue;
    ensureNext();
    seen[idx] = 2U;
    anyRemoved = true;
    out.nearDirty |= nearHit;
    out.farDirty |= farHit;
    if (nearHit) {
      out.nearGeometryDirty = true;
      expandNearDirtyBounds(cur.worldMin, cur.worldMax);
    }
    if (farHit) out.farGeometryDirty = true;
  }

  if (anyRemoved && out.nextCache) {
    std::vector<StaticVoxelInstance> compacted;
    compacted.reserve(out.nextCache->instances.size());
    for (std::size_t idx = 0; idx < out.nextCache->instances.size(); ++idx) {
      if (idx < origCount && seen[idx] == 2U) continue;
      compacted.push_back(out.nextCache->instances[idx]);
    }
    out.nextCache->instances = std::move(compacted);
    out.nextCache->entityToIndex.clear();
    out.nextCache->entityToIndex.reserve(out.nextCache->instances.size());
    for (std::size_t idx = 0; idx < out.nextCache->instances.size(); ++idx) {
      out.nextCache->entityToIndex.emplace(voxelInstanceKey(out.nextCache->instances[idx]), idx);
    }
  }
  return out;
}

SceneSurfaceCacheUpload buildSceneSurfaceCacheUpload(
    atlantis::world::BakedScene& baked,
    const std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry>& geometries,
    const std::unordered_map<atlantis::asset_system::AssetId, MaterialAssetData>& materials,
    const std::unordered_map<atlantis::asset_system::AssetId, TextureAssetData>& textures,
    std::uint64_t sceneGeneration, std::optional<WorldProbeGridConfig> explicitConfig,
    StaticVoxelSceneCache* outScrollCache, std::uint64_t uploadRevision, bool mobilePreset) {
  std::unordered_map<atlantis::asset_system::AssetId, std::array<float, 3>> texColorCache;
  auto resolveTexColor = [&](atlantis::asset_system::AssetId texId) -> std::array<float, 3> {
    if (texId == 0) return {1.0f, 1.0f, 1.0f};
    if (auto it = texColorCache.find(texId); it != texColorCache.end()) return it->second;
    std::array<float, 3> c{1.0f, 1.0f, 1.0f};
    if (auto it = textures.find(texId); it != textures.end()) c = decodeRepresentativeTextureColor(it->second);
    texColorCache.emplace(texId, c);
    return c;
  };

  const auto renderables = collectRenderables(baked);
  std::vector<VoxelMeshInstance> instances;
  instances.reserve(renderables.size());
  std::vector<StaticVoxelInstance> cachedInstances;
  if (outScrollCache != nullptr) cachedInstances.reserve(renderables.size());
  Vec3f sceneMin{std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
                 std::numeric_limits<float>::max()};
  Vec3f sceneMax{std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
                 std::numeric_limits<float>::lowest()};
  bool hasBounds = false;

  for (const auto& item : renderables) {
    const auto git = geometries.find(item.renderable.meshAsset);
    if (git == geometries.end() || git->second.positions.empty()) continue;
    VoxelMeshInstance inst{};
    inst.geometry = &git->second;
    inst.worldMatrix = item.worldMatrix;
    if (item.renderable.materialAsset.has_value()) {
      if (const auto mit = materials.find(*item.renderable.materialAsset); mit != materials.end()) {
        const MaterialAssetData& m = mit->second;
        if (m.alphaMode == MaterialAlphaMode::Blend || m.alphaMode == MaterialAlphaMode::Additive) {
          inst.blendTransparent = true;
          continue;
        }
        const float metal = std::clamp(m.metallicFactor, 0.0f, 1.0f);
        inst.pureMetal = (metal > 0.95f);
        inst.doubleSided = (m.mirrorBackfaceNormal == atlantis::asset_system::MirrorBackfaceSwitch::On);
        inst.linearAlbedo = resolveRepresentativeMaterialAlbedo(m, textures, texColorCache);
        const auto emissiveTexC = resolveTexColor(m.emissiveTexture);
        inst.linearEmissive = {m.emissiveFactor[0] * emissiveTexC[0], m.emissiveFactor[1] * emissiveTexC[1],
                               m.emissiveFactor[2] * emissiveTexC[2]};
      }
    }
    if (item.renderable.emissiveOverride) {
      inst.linearEmissive = item.renderable.emissiveColor;
    }
    Vec3f iMin{std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
               std::numeric_limits<float>::max()};
    Vec3f iMax{std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
               std::numeric_limits<float>::lowest()};
    for (int corner = 0; corner < 8; ++corner) {
      const std::array<float, 3> p{(corner & 1) ? git->second.localMax[0] : git->second.localMin[0],
                                   (corner & 2) ? git->second.localMax[1] : git->second.localMin[1],
                                   (corner & 4) ? git->second.localMax[2] : git->second.localMin[2]};
      const Vec3f wp = transformPoint(item.worldMatrix, p);
      iMin.x = std::min(iMin.x, wp.x);
      iMin.y = std::min(iMin.y, wp.y);
      iMin.z = std::min(iMin.z, wp.z);
      iMax.x = std::max(iMax.x, wp.x);
      iMax.y = std::max(iMax.y, wp.y);
      iMax.z = std::max(iMax.z, wp.z);
      sceneMin.x = std::min(sceneMin.x, wp.x);
      sceneMin.y = std::min(sceneMin.y, wp.y);
      sceneMin.z = std::min(sceneMin.z, wp.z);
      sceneMax.x = std::max(sceneMax.x, wp.x);
      sceneMax.y = std::max(sceneMax.y, wp.y);
      sceneMax.z = std::max(sceneMax.z, wp.z);
      hasBounds = true;
    }
    inst.worldMin = {iMin.x, iMin.y, iMin.z};
    inst.worldMax = {iMax.x, iMax.y, iMax.z};
    inst.hasWorldBounds = true;
    if (outScrollCache != nullptr) {
      cachedInstances.push_back(StaticVoxelInstance{
          .entity = item.entity,
          .meshAsset = item.renderable.meshAsset,
          .worldMatrix = inst.worldMatrix,
          .worldMin = inst.worldMin,
          .worldMax = inst.worldMax,
          .linearAlbedo = inst.linearAlbedo,
          .linearEmissive = inst.linearEmissive,
          .pureMetal = inst.pureMetal,
          .doubleSided = inst.doubleSided,
      });
    }
    instances.push_back(inst);
  }

  WorldProbeGridConfig cfg =
      explicitConfig.value_or(mobilePreset ? WorldProbeGridConfig::mobileLocal64()
                                           : WorldProbeGridConfig::bistroLocal128());
  WorldProbeGridConfig farCfg{};
  bool scrollable = false;
  bool hasFarCascade = false;
  bool buildFarField = false;
  std::array<float, 2> farFieldFocusXZ{0.0f, 0.0f};
  if (!explicitConfig.has_value()) {
    const Vec3f span = hasBounds ? (sceneMax - sceneMin) : Vec3f{16.0f, 8.0f, 16.0f};
    if (mobilePreset) {
      // Spec 0345 / ADR 0379 D2: Near-only mobileLocal64() (~2.82 MiB VRAM, 12x6x12 probes, 64^3 ROMA-2Z).
      cfg = WorldProbeGridConfig::mobileLocal64();
      if (hasBounds && span.x <= 12.0f && span.y <= 8.0f && span.z <= 12.0f) {
        const Vec3f c = (sceneMin + sceneMax) * 0.5f;
        const Vec3f he{std::max(0.5f * span.x + 0.5f, 2.0f), std::max(0.5f * span.y + 0.5f, 2.0f),
                       std::max(0.5f * span.z + 0.5f, 2.0f)};
        cfg.volumeCenter = {c.x, c.y, c.z};
        cfg.volumeHalfExtents = {he.x, he.y, he.z};
        cfg.volumeHalfExtent = std::max({he.x, he.y, he.z});
        cfg.spacing = std::max({(2.0f * he.x) / static_cast<float>(cfg.gridDims[0]),
                                (2.0f * he.y) / static_cast<float>(cfg.gridDims[1]),
                                (2.0f * he.z) / static_cast<float>(cfg.gridDims[2])});
        cfg.gridOrigin = {c.x - 0.5f * static_cast<float>(cfg.gridDims[0] - 1U) * cfg.spacing,
                          c.y - 0.5f * static_cast<float>(cfg.gridDims[1] - 1U) * cfg.spacing,
                          c.z - 0.5f * static_cast<float>(cfg.gridDims[2] - 1U) * cfg.spacing};
        cfg.dMax = 2.0f * cfg.spacing;
      } else {
        scrollable = true;
        buildFarField = true;
        std::array<float, 3> focus{0.0f, 2.0f, 0.0f};
        if (const auto cam = collectActiveCamera(baked); cam.has_value()) {
          focus = computeDiffuseGiFocus(cam->worldMatrix);
        }
        farFieldFocusXZ = {focus[0], focus[2]};
        const float spacing = std::max(cfg.spacing, 1e-3f);
        const auto snap = [spacing](float v) { return std::round(v / spacing) * spacing; };
        cfg.volumeCenter = {snap(focus[0]), snap(focus[1]), snap(focus[2])};
        cfg.gridOrigin = {cfg.volumeCenter[0] - 0.5f * static_cast<float>(cfg.gridDims[0] - 1U) * cfg.spacing,
                          cfg.volumeCenter[1] - 0.5f * static_cast<float>(cfg.gridDims[1] - 1U) * cfg.spacing,
                          cfg.volumeCenter[2] - 0.5f * static_cast<float>(cfg.gridDims[2] - 1U) * cfg.spacing};
      }
    } else if (hasBounds && span.x <= 12.0f && span.y <= 8.0f && span.z <= 12.0f) {
      // Small scene: tightly clamp local box around scene bounds (no scrolling needed).
      cfg = WorldProbeGridConfig::bistroLocal96();
      const Vec3f c = (sceneMin + sceneMax) * 0.5f;
      const Vec3f he{std::max(0.5f * span.x + 0.5f, 2.0f), std::max(0.5f * span.y + 0.5f, 2.0f),
                     std::max(0.5f * span.z + 0.5f, 2.0f)};
      cfg.volumeCenter = {c.x, c.y, c.z};
      cfg.volumeHalfExtents = {he.x, he.y, he.z};
      cfg.volumeHalfExtent = std::max({he.x, he.y, he.z});
      cfg.gridDims = {12, 12, 12};
      cfg.spacing = (2.0f * cfg.volumeHalfExtent) / 12.0f;
      cfg.gridOrigin = {c.x - 5.5f * cfg.spacing, c.y - 5.5f * cfg.spacing, c.z - 5.5f * cfg.spacing};
      cfg.dMax = 2.0f * cfg.spacing;
    } else {
      // Large scene (e.g. Bistro): 16x8x16m 128^3 Near + 64x32x64m 64^3 Far scrollable volumes snapped to spacing.
      scrollable = true;
      hasFarCascade = true;
      buildFarField = true;
      std::array<float, 3> focus{0.0f, 2.0f, 0.0f};
      if (const auto cam = collectActiveCamera(baked); cam.has_value()) {
        focus = computeDiffuseGiFocus(cam->worldMatrix);
      }
      farFieldFocusXZ = {focus[0], focus[2]};
      const float spacing = std::max(cfg.spacing, 1e-3f);
      const auto snap = [spacing](float v) { return std::round(v / spacing) * spacing; };
      cfg.volumeCenter = {snap(focus[0]), snap(focus[1]), snap(focus[2])};
      cfg.gridOrigin = {cfg.volumeCenter[0] - 0.5f * static_cast<float>(cfg.gridDims[0] - 1U) * cfg.spacing,
                        cfg.volumeCenter[1] - 0.5f * static_cast<float>(cfg.gridDims[1] - 1U) * cfg.spacing,
                        cfg.volumeCenter[2] - 0.5f * static_cast<float>(cfg.gridDims[2] - 1U) * cfg.spacing};

      farCfg = WorldProbeGridConfig::bistroFar64();
      const float farSpacing = std::max(farCfg.spacing, 1e-3f);
      const auto snapFar = [farSpacing](float v) { return std::round(v / farSpacing) * farSpacing; };
      farCfg.volumeCenter = {snapFar(focus[0]), snapFar(focus[1]), snapFar(focus[2])};
      farCfg.gridOrigin = {farCfg.volumeCenter[0] - 0.5f * static_cast<float>(farCfg.gridDims[0] - 1U) * farCfg.spacing,
                           farCfg.volumeCenter[1] - 0.5f * static_cast<float>(farCfg.gridDims[1] - 1U) * farCfg.spacing,
                           farCfg.volumeCenter[2] - 0.5f * static_cast<float>(farCfg.gridDims[2] - 1U) * farCfg.spacing};
    }
  }

  auto result = voxelizeStaticScene(instances, cfg, sceneGeneration, true, uploadRevision);
  if (hasFarCascade && result.refusal.empty()) {
    auto farRes = voxelizeStaticScene(instances, farCfg, sceneGeneration, false, 1U);
    if (farRes.refusal.empty() && !farRes.bomWords.empty()) {
      result.farCascade = std::make_shared<SceneSurfaceCacheUpload>(std::move(farRes));
    } else {
      hasFarCascade = false;
      ATLANTIS_LOG_WARN("Diffuse GI far-cascade voxelization refused ({}); continuing with near cascade only",
                        farRes.refusal.empty() ? "empty" : farRes.refusal);
    }
  }

  bool farFieldScrollable = false;
  const std::uint32_t farFieldDim = mobilePreset ? 64U : 128U;
  if (buildFarField && result.refusal.empty()) {
    result.farField = buildFarFieldSkyGi(instances, farFieldDim, farFieldFocusXZ, sceneGeneration, 1U,
                                         &farFieldScrollable);
  }

  if (outScrollCache != nullptr) {
    outScrollCache->scrollable = scrollable;
    outScrollCache->hasFarCascade = hasFarCascade;
    outScrollCache->farFieldScrollable = farFieldScrollable;
    outScrollCache->farFieldDim = result.farField ? farFieldDim : 0U;
    outScrollCache->baseConfig = cfg;
    outScrollCache->baseFarConfig = hasFarCascade ? farCfg : WorldProbeGridConfig{};
    outScrollCache->instances = std::move(cachedInstances);
    outScrollCache->entityToIndex.clear();
    outScrollCache->entityToIndex.reserve(outScrollCache->instances.size());
    for (std::size_t idx = 0; idx < outScrollCache->instances.size(); ++idx) {
      outScrollCache->entityToIndex.emplace(voxelInstanceKey(outScrollCache->instances[idx]), idx);
    }
  }

  ATLANTIS_LOG_INFO(
      "Diffuse GI static voxelization resolution={}^3 records={} far_records={} far_field={}x{} "
      "active_volume=({:.2f},{:.2f},{:.2f}) half=({:.2f},{:.2f},{:.2f}) scrollable={} far={} refusal={}",
      result.config.romaResolution, result.surfaceStatic.size(),
      result.farCascade ? result.farCascade->surfaceStatic.size() : std::size_t{0},
      result.farField ? result.farField->dimX : 0U, result.farField ? result.farField->dimZ : 0U,
      result.config.volumeCenter[0], result.config.volumeCenter[1], result.config.volumeCenter[2],
      result.config.effectiveHalfExtents()[0], result.config.effectiveHalfExtents()[1],
      result.config.effectiveHalfExtents()[2], scrollable ? "on" : "off", hasFarCascade ? "on" : "off",
      result.refusal.empty() ? "none" : result.refusal);
  return result;
}

std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> buildFarFieldSkyGi(
    std::span<const VoxelMeshInstance> instances, std::uint32_t dim, const std::array<float, 2>& focusXZ,
    std::uint64_t sceneGeneration, std::uint64_t uploadRevision, bool* outNeedsScrolling) {
  ATL_PROFILE_SCOPE("DiffuseGiBuildFarFieldSkyGi");
  if (outNeedsScrolling != nullptr) *outNeedsScrolling = false;
  if (dim < 8U || instances.empty()) return nullptr;

  Vec3f sMin{std::numeric_limits<float>::max(), std::numeric_limits<float>::max(), std::numeric_limits<float>::max()};
  Vec3f sMax{std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
             std::numeric_limits<float>::lowest()};
  bool hasAny = false;
  for (const auto& inst : instances) {
    if (inst.blendTransparent || inst.geometry == nullptr || inst.geometry->positions.empty()) continue;
    std::array<float, 3> iMin{}, iMax{};
    if (inst.hasWorldBounds) {
      iMin = inst.worldMin;
      iMax = inst.worldMax;
    } else {
      computeTransformedBounds(*inst.geometry, inst.worldMatrix, iMin, iMax);
    }
    sMin.x = std::min(sMin.x, iMin[0]);
    sMin.y = std::min(sMin.y, iMin[1]);
    sMin.z = std::min(sMin.z, iMin[2]);
    sMax.x = std::max(sMax.x, iMax[0]);
    sMax.y = std::max(sMax.y, iMax[1]);
    sMax.z = std::max(sMax.z, iMax[2]);
    hasAny = true;
  }
  if (!hasAny) return nullptr;

  const float rawSpan = std::max(sMax.x - sMin.x, sMax.z - sMin.z);
  const float coveredSpan = std::clamp(rawSpan * (static_cast<float>(dim) / static_cast<float>(dim - 2U)), 64.0f, 512.0f);
  const float cellSize = coveredSpan / static_cast<float>(dim);
  const float invCell = 1.0f / cellSize;
  const float cellArea = cellSize * cellSize;

  const bool needsScroll = rawSpan > 512.0f;
  if (outNeedsScrolling != nullptr) *outNeedsScrolling = needsScroll;
  float centerX = 0.5f * (sMin.x + sMax.x);
  float centerZ = 0.5f * (sMin.z + sMax.z);
  if (needsScroll) {
    centerX = std::round(focusXZ[0] * invCell) * cellSize;
    centerZ = std::round(focusXZ[1] * invCell) * cellSize;
  }
  const float minX = centerX - 0.5f * coveredSpan;
  const float minZ = centerZ - 0.5f * coveredSpan;
  const float maxX = minX + coveredSpan;
  const float maxZ = minZ + coveredSpan;

  struct CellAccum {
    float groundY = std::numeric_limits<float>::max();
    float minAnyY = std::numeric_limits<float>::max();
    float maxTopY = std::numeric_limits<float>::lowest();
    float maxHorizY = std::numeric_limits<float>::lowest();
    float negNormalArea = 0.0f;
    float posHorizArea = 0.0f;
    float canopyArea = 0.0f;
    float totalArea = 0.0f;
    Vec3f albedoSum{};
    float albedoArea = 0.0f;
    bool hasGeom = false;
  };
  const std::size_t cellCount = std::size_t{dim} * dim;
  std::vector<CellAccum> accum(cellCount);
  std::vector<Vec3f> worldVerts;

  const auto edgeFn2D = [](float ax, float az, float bx, float bz, float px, float pz) noexcept -> float {
    return (px - ax) * (bz - az) - (pz - az) * (bx - ax);
  };

  for (const auto& inst : instances) {
    if (inst.blendTransparent || inst.geometry == nullptr || inst.geometry->positions.empty()) continue;
    std::array<float, 3> iMin{}, iMax{};
    if (inst.hasWorldBounds) {
      iMin = inst.worldMin;
      iMax = inst.worldMax;
    } else {
      computeTransformedBounds(*inst.geometry, inst.worldMatrix, iMin, iMax);
    }
    if (iMax[0] < minX || iMin[0] > maxX || iMax[2] < minZ || iMin[2] > maxZ) continue;

    const auto& pos = inst.geometry->positions;
    const auto& idx = inst.geometry->indices;
    if (idx.size() < 3U) continue;
    worldVerts.resize(pos.size());
    for (std::size_t vi = 0; vi < pos.size(); ++vi) {
      worldVerts[vi] = transformPoint(inst.worldMatrix, pos[vi]);
    }
    const Vec3f alb{std::clamp(inst.linearAlbedo[0], 0.0f, 1.0f), std::clamp(inst.linearAlbedo[1], 0.0f, 1.0f),
                    std::clamp(inst.linearAlbedo[2], 0.0f, 1.0f)};

    for (std::size_t ti = 0; ti + 2U < idx.size(); ti += 3U) {
      const std::uint32_t i0 = idx[ti], i1 = idx[ti + 1U], i2 = idx[ti + 2U];
      if (i0 >= worldVerts.size() || i1 >= worldVerts.size() || i2 >= worldVerts.size()) continue;
      const Vec3f& v0 = worldVerts[i0];
      const Vec3f& v1 = worldVerts[i1];
      const Vec3f& v2 = worldVerts[i2];
      const float tMinX = std::min({v0.x, v1.x, v2.x});
      const float tMaxX = std::max({v0.x, v1.x, v2.x});
      const float tMinZ = std::min({v0.z, v1.z, v2.z});
      const float tMaxZ = std::max({v0.z, v1.z, v2.z});
      if (tMaxX < minX || tMinX > maxX || tMaxZ < minZ || tMinZ > maxZ) continue;

      const Vec3f fn = cross(v1 - v0, v2 - v0);
      const float fnLen = length(fn);
      if (fnLen < 1e-6f) continue;
      const float triArea = 0.5f * fnLen;
      const Vec3f n = fn * (1.0f / fnLen);
      const float tMinY = std::min({v0.y, v1.y, v2.y});
      const float tMaxY = std::max({v0.y, v1.y, v2.y});

      const int ix0 = std::clamp(static_cast<int>(std::floor((tMinX - minX) * invCell)), 0, static_cast<int>(dim) - 1);
      const int ix1 = std::clamp(static_cast<int>(std::floor((tMaxX - minX) * invCell)), 0, static_cast<int>(dim) - 1);
      const int iz0 = std::clamp(static_cast<int>(std::floor((tMinZ - minZ) * invCell)), 0, static_cast<int>(dim) - 1);
      const int iz1 = std::clamp(static_cast<int>(std::floor((tMaxZ - minZ) * invCell)), 0, static_cast<int>(dim) - 1);

      const float area2D = edgeFn2D(v0.x, v0.z, v1.x, v1.z, v2.x, v2.z);
      const bool hasProj2D = std::fabs(n.y) >= 0.15f && std::fabs(area2D) > 1e-5f;

      if (ix0 == ix1 && iz0 == iz1) {
        auto& c = accum[static_cast<std::size_t>(iz0) * dim + static_cast<std::size_t>(ix0)];
        c.hasGeom = true;
        c.minAnyY = std::min(c.minAnyY, tMinY);
        c.maxTopY = std::max(c.maxTopY, tMaxY);
        if (n.y > 0.25f || inst.doubleSided) {
          c.groundY = std::min(c.groundY, tMinY);
          c.posHorizArea += triArea * std::max(std::fabs(n.y), 0.25f);
        }
        if (n.y < -0.25f) c.negNormalArea += triArea * (-n.y);
        if (std::fabs(n.y) >= 0.25f || inst.doubleSided) c.maxHorizY = std::max(c.maxHorizY, tMaxY);
        if (inst.doubleSided) c.canopyArea += triArea;
        c.totalArea += triArea;
        c.albedoSum = c.albedoSum + alb * triArea;
        c.albedoArea += triArea;
        continue;
      }

      if (!hasProj2D) {
        // Near-vertical wall/cliff: stamp covered cells along the projected segment without counting as roof slab.
        const int coveredCells = std::max((ix1 - ix0 + 1) * (iz1 - iz0 + 1), 1);
        const float perCellArea = triArea / static_cast<float>(coveredCells);
        const float halfDiag = 0.72f * cellSize;
        const auto distPointSegSq = [](float px, float pz, float ax, float az, float bx, float bz) noexcept {
          const float abx = bx - ax, abz = bz - az;
          const float len2 = abx * abx + abz * abz;
          const float t = len2 > 1e-8f ? std::clamp(((px - ax) * abx + (pz - az) * abz) / len2, 0.0f, 1.0f) : 0.0f;
          const float dx = px - (ax + abx * t), dz = pz - (az + abz * t);
          return dx * dx + dz * dz;
        };
        for (int iz = iz0; iz <= iz1; ++iz) {
          const float cz = minZ + (static_cast<float>(iz) + 0.5f) * cellSize;
          for (int ix = ix0; ix <= ix1; ++ix) {
            const float cx = minX + (static_cast<float>(ix) + 0.5f) * cellSize;
            const float d2 = std::min({distPointSegSq(cx, cz, v0.x, v0.z, v1.x, v1.z),
                                       distPointSegSq(cx, cz, v1.x, v1.z, v2.x, v2.z),
                                       distPointSegSq(cx, cz, v2.x, v2.z, v0.x, v0.z)});
            if (d2 > halfDiag * halfDiag) continue;
            auto& c = accum[static_cast<std::size_t>(iz) * dim + static_cast<std::size_t>(ix)];
            c.hasGeom = true;
            c.minAnyY = std::min(c.minAnyY, tMinY);
            c.maxTopY = std::max(c.maxTopY, tMaxY);
            if (inst.doubleSided) c.canopyArea += perCellArea;
            c.totalArea += perCellArea;
            c.albedoSum = c.albedoSum + alb * perCellArea;
            c.albedoArea += perCellArea;
          }
        }
        continue;
      }

      const float invArea2D = 1.0f / area2D;
      const float sign2D = area2D > 0.0f ? 1.0f : -1.0f;
      const float e0Len = std::hypot(v2.x - v1.x, v2.z - v1.z);
      const float e1Len = std::hypot(v0.x - v2.x, v0.z - v2.z);
      const float e2Len = std::hypot(v1.x - v0.x, v1.z - v0.z);
      const float tol0 = -0.55f * cellSize * e0Len;
      const float tol1 = -0.55f * cellSize * e1Len;
      const float tol2 = -0.55f * cellSize * e2Len;
      const float sampleArea = std::min(triArea, cellArea);
      const float horizContrib = sampleArea * std::max(std::fabs(n.y), 0.25f);

      for (int iz = iz0; iz <= iz1; ++iz) {
        const float cz = minZ + (static_cast<float>(iz) + 0.5f) * cellSize;
        for (int ix = ix0; ix <= ix1; ++ix) {
          const float cx = minX + (static_cast<float>(ix) + 0.5f) * cellSize;
          const float w0 = edgeFn2D(v1.x, v1.z, v2.x, v2.z, cx, cz) * sign2D;
          const float w1 = edgeFn2D(v2.x, v2.z, v0.x, v0.z, cx, cz) * sign2D;
          const float w2 = edgeFn2D(v0.x, v0.z, v1.x, v1.z, cx, cz) * sign2D;
          if (w0 < tol0 || w1 < tol1 || w2 < tol2) continue;
          const float b0 = std::clamp(w0 * sign2D * invArea2D, 0.0f, 1.0f);
          const float b1 = std::clamp(w1 * sign2D * invArea2D, 0.0f, 1.0f);
          const float b2 = std::clamp(1.0f - b0 - b1, 0.0f, 1.0f);
          const float y = std::clamp(b0 * v0.y + b1 * v1.y + b2 * v2.y, tMinY, tMaxY);

          auto& c = accum[static_cast<std::size_t>(iz) * dim + static_cast<std::size_t>(ix)];
          c.hasGeom = true;
          c.minAnyY = std::min(c.minAnyY, y);
          c.maxTopY = std::max(c.maxTopY, y);
          if (n.y > 0.25f || inst.doubleSided) {
            c.groundY = std::min(c.groundY, y);
            c.posHorizArea += horizContrib;
          }
          if (n.y < -0.25f) c.negNormalArea += sampleArea * (-n.y);
          if (std::fabs(n.y) >= 0.25f || inst.doubleSided) c.maxHorizY = std::max(c.maxHorizY, y);
          if (inst.doubleSided) c.canopyArea += sampleArea;
          c.totalArea += sampleArea;
          c.albedoSum = c.albedoSum + alb * sampleArea;
          c.albedoArea += sampleArea;
        }
      }
    }
  }

  // Finalize per-cell dual-layer heights, overhang roof coverage, canopy density, and albedo.
  std::vector<float> groundYArr(cellCount, 0.0f);
  std::vector<float> roofTopYArr(cellCount, 0.0f);
  std::vector<float> roofCovArr(cellCount, 0.0f);
  std::vector<float> canopyArr(cellCount, 0.0f);
  std::vector<std::uint8_t> geomArr(cellCount, 0U);
  for (std::size_t i = 0; i < cellCount; ++i) {
    const auto& c = accum[i];
    if (!c.hasGeom) continue;
    geomArr[i] = 1U;
    const float gY = std::isfinite(c.groundY) && c.groundY < 1e30f ? c.groundY : c.minAnyY;
    const float topY = std::max(c.maxTopY, gY);
    const float horizTop = (c.maxHorizY > -1e30f) ? c.maxHorizY : topY;
    groundYArr[i] = gY;
    roofTopYArr[i] = topY;

    const float canopyFrac = (c.totalArea > 1e-5f) ? std::clamp(c.canopyArea / c.totalArea, 0.0f, 1.0f) : 0.0f;
    canopyArr[i] = canopyFrac;
    const float clearance = horizTop - gY;
    float roofCov = 0.0f;
    if (clearance > 1.2f) {
      if (c.negNormalArea > 0.15f * cellArea) {
        // Explicit downward-facing ceiling / box roof above ground.
        const float solidCov = std::clamp(c.negNormalArea / (0.60f * cellArea), 0.35f, 1.0f);
        roofCov = canopyFrac > 0.45f ? std::clamp(solidCov * 0.62f, 0.30f, 0.72f) : solidCov;
      } else if (c.posHorizArea > 1.25f * cellArea) {
        // Two overlapping upward layers (e.g. ground + single-sided roof slab or tree canopy).
        const float extraLayer = std::clamp((c.posHorizArea - cellArea) / (0.60f * cellArea), 0.35f, 1.0f);
        roofCov = canopyFrac > 0.40f ? std::clamp(extraLayer * 0.62f, 0.30f, 0.72f) : extraLayer;
      }
    }
    roofCovArr[i] = roofCov;
  }

  // 8-azimuth macro horizon ray-march (E, NE, N, NW, W, SW, S, SE) computing analytical V_sky_open & V_sky_under.
  static constexpr int kDx[8] = {1, 1, 0, -1, -1, -1, 0, 1};
  static constexpr int kDz[8] = {0, 1, 1, 1, 0, -1, -1, -1};
  static constexpr float kStepScale[8] = {1.0f, 1.41421356f, 1.0f, 1.41421356f, 1.0f, 1.41421356f, 1.0f, 1.41421356f};
  static constexpr int kHorizonRadius = 24;
  static constexpr int kSideOpenRadius = 8;

  auto out = std::make_shared<atlantis::renderer::FarFieldSkyGiData>();
  out->dimX = dim;
  out->dimZ = dim;
  out->boundsMinXZ = {minX, minZ};
  out->boundsMaxXZ = {maxX, maxZ};
  out->minY = sMin.y;
  out->maxY = sMax.y;
  out->sceneGeneration = sceneGeneration;
  out->uploadRevision = uploadRevision;
  out->cells.assign(cellCount, std::array<std::uint32_t, 4>{0U, 0U, 0U, 0U});

  for (int iz = 0; iz < static_cast<int>(dim); ++iz) {
    for (int ix = 0; ix < static_cast<int>(dim); ++ix) {
      const std::size_t idx = static_cast<std::size_t>(iz) * dim + static_cast<std::size_t>(ix);
      if (geomArr[idx] == 0U) continue;
      const float yRef = groundYArr[idx] + 0.35f;
      const float roofCov = roofCovArr[idx];
      float skyVisOpenSum = 0.0f;
      float sideOpenSum = 0.0f;
      std::uint32_t horizonNibbles = 0U;

      for (int k = 0; k < 8; ++k) {
        const float stepWorld = cellSize * kStepScale[k];
        float maxSin = 0.0f;
        int roofExitStep = 0;
        for (int r = 1; r <= kHorizonRadius; ++r) {
          const int nx = ix + r * kDx[k];
          const int nz = iz + r * kDz[k];
          if (nx < 0 || nz < 0 || nx >= static_cast<int>(dim) || nz >= static_cast<int>(dim)) {
            if (roofExitStep == 0 && r <= kSideOpenRadius) roofExitStep = r;
            break;
          }
          const std::size_t nIdx = static_cast<std::size_t>(nz) * dim + static_cast<std::size_t>(nx);
          if (geomArr[nIdx] != 0U) {
            // An adjacent overhang/canopy cell has open air underneath; only solid terrain/walls block low horizon rays.
            const bool neighborIsOverhang = (roofCovArr[nIdx] >= 0.25f);
            float occTopY = roofTopYArr[nIdx];
            if (neighborIsOverhang) {
              occTopY = (roofCov >= 0.25f)
                            ? groundYArr[nIdx]
                            : (groundYArr[nIdx] + (roofTopYArr[nIdx] - groundYArr[nIdx]) *
                                                      std::clamp(roofCovArr[nIdx], 0.0f, 1.0f));
            }
            const float dy = occTopY - yRef;
            if (dy > 0.0f) {
              const float distXZ = static_cast<float>(r) * stepWorld;
              const float s = dy / std::sqrt(distXZ * distXZ + dy * dy);
              if (s > maxSin) maxSin = s;
            }
            if (roofExitStep == 0 && r <= kSideOpenRadius && !neighborIsOverhang) {
              // Neighbor cell is open overhead and not blocked by a solid wall at roof height.
              if (roofTopYArr[nIdx] <= yRef + 1.5f) roofExitStep = r;
            }
          } else if (roofExitStep == 0 && r <= kSideOpenRadius) {
            roofExitStep = r;
          }
        }
        maxSin = std::clamp(maxSin, 0.0f, 1.0f);
        const std::uint32_t q = static_cast<std::uint32_t>(std::lround(maxSin * 15.0f)) & 0xFU;
        horizonNibbles |= (q << static_cast<std::uint32_t>(k * 4));
        const float cosSq = 1.0f - maxSin * maxSin;
        skyVisOpenSum += cosSq;
        if (roofCov > 0.01f && roofExitStep > 0) {
          sideOpenSum += (1.0f / static_cast<float>(roofExitStep)) * cosSq;
        }
      }

      const float skyVisOpen = std::clamp(skyVisOpenSum * 0.125f, 0.0f, 1.0f);
      float skyVisUnder = skyVisOpen;
      if (roofCov > 0.01f) {
        const float sideOpen = std::clamp(sideOpenSum * 0.125f, 0.0f, 1.0f);
        skyVisUnder = std::clamp(skyVisOpen * (1.0f - roofCov * (1.0f - 0.30f * sideOpen)), 0.0f, 1.0f);
      }

      const auto& c = accum[idx];
      const Vec3f alb =
          c.albedoArea > 1e-6f ? (c.albedoSum * (1.0f / c.albedoArea)) : Vec3f{0.5f, 0.5f, 0.5f};
      const std::uint32_t canopy7 =
          static_cast<std::uint32_t>(std::lround(std::clamp(canopyArr[idx], 0.0f, 1.0f) * 127.0f)) & 0x7FU;
      const std::uint32_t word0 = packHalf2Cpu(groundYArr[idx], roofTopYArr[idx]);
      const std::uint32_t word1 = quantizeUnorm8(skyVisOpen) | (quantizeUnorm8(skyVisUnder) << 8U) |
                                  (quantizeUnorm8(roofCov) << 16U) | (((1U) | (canopy7 << 1U)) << 24U);
      const std::uint32_t word2 =
          quantizeUnorm8(alb.x) | (quantizeUnorm8(alb.y) << 8U) | (quantizeUnorm8(alb.z) << 16U);
      out->cells[idx] = {word0, word1, word2, horizonNibbles};
    }
  }
  return out;
}

std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> recenterFarFieldSkyGi(
    const StaticVoxelSceneCache& cache, const std::array<float, 2>& focusXZ, std::uint64_t sceneGeneration,
    std::uint64_t uploadRevision) {
  if (!cache.meshes || cache.instances.empty() || cache.farFieldDim < 8U) return nullptr;
  std::vector<VoxelMeshInstance> active;
  active.reserve(cache.instances.size());
  for (const auto& inst : cache.instances) {
    const auto git = cache.meshes->find(inst.meshAsset);
    if (git == cache.meshes->end() || git->second.positions.empty()) continue;
    active.push_back(VoxelMeshInstance{
        .geometry = &git->second,
        .worldMatrix = inst.worldMatrix,
        .linearAlbedo = inst.linearAlbedo,
        .linearEmissive = inst.linearEmissive,
        .worldMin = inst.worldMin,
        .worldMax = inst.worldMax,
        .hasWorldBounds = true,
        .pureMetal = inst.pureMetal,
        .doubleSided = inst.doubleSided,
    });
  }
  return buildFarFieldSkyGi(active, cache.farFieldDim, focusXZ, sceneGeneration, uploadRevision);
}

}  // namespace atlantis::runtime::detail
