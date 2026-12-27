#pragma once

#include <algorithm>
#include <array>
#include <bit>
#include <cstddef>
#include <cstdint>

namespace atlantis::renderer {

// Spec 0313 / ADR 0347: normative 128-byte push-constant layout for
// MaterialPushConstantLayout::PbrTerrainSplat (mirrors TerrainSplatPushConstants
// in shaders/common/terrain_splat.slang; within Vulkan 1.0's 128 B minimum guarantee).
struct PbrTerrainSplatPushConstants {
  float objectToWorld[16] = {};
  float layerTiling[4] = {0.2f, 0.2f, 0.2f, 0.2f};
  // x: heightContrast, y: macroStrength, z: normalStrength, w: materialClass (Deferred G-Buffer)
  float splatParams[4] = {0.2f, 1.0f, 1.0f, 1.0f};
  float baseColorFactor[4] = {1.0f, 1.0f, 1.0f, 1.0f};
  // x: metallicFactor, y: roughnessFactor, z: tilingMode (0=world_xz, 1=mesh_uv), w: reserved
  float pbrFactors[4] = {1.0f, 1.0f, 0.0f, 0.0f};
};

static_assert(sizeof(PbrTerrainSplatPushConstants) == 128);
static_assert(offsetof(PbrTerrainSplatPushConstants, objectToWorld) == 0);
static_assert(offsetof(PbrTerrainSplatPushConstants, layerTiling) == 64);
static_assert(offsetof(PbrTerrainSplatPushConstants, splatParams) == 80);
static_assert(offsetof(PbrTerrainSplatPushConstants, baseColorFactor) == 96);
static_assert(offsetof(PbrTerrainSplatPushConstants, pbrFactors) == 112);

// Spec 0336 / ADR 0370: 128 B push-constant layout for 8-layer Texture2DArray terrain splatting.
struct PbrTerrainSplatArrayPushConstants {
  float objectToWorld[16] = {};
  std::uint32_t layerTilingHalfPacked[4] = {};
  // x: heightContrast, y: macroStrength, z: normalStrength, w: materialClass (Deferred G-Buffer)
  float splatParams[4] = {0.2f, 1.0f, 1.0f, 1.0f};
  // x: antiTileStrength, y: slopeTriplanarStrength, z: slopeTriplanarThreshold, w: slopeLayerIndex
  float terrainFeatures[4] = {0.0f, 0.0f, 0.72f, 0.0f};
  // x: metallicFactor, y: roughnessFactor, z: tilingMode (0=world_xz, 1=mesh_uv), w: layerCount
  float pbrFactors[4] = {1.0f, 1.0f, 0.0f, 4.0f};
};

static_assert(sizeof(PbrTerrainSplatArrayPushConstants) == 128);
static_assert(offsetof(PbrTerrainSplatArrayPushConstants, objectToWorld) == 0);
static_assert(offsetof(PbrTerrainSplatArrayPushConstants, layerTilingHalfPacked) == 64);
static_assert(offsetof(PbrTerrainSplatArrayPushConstants, splatParams) == 80);
static_assert(offsetof(PbrTerrainSplatArrayPushConstants, terrainFeatures) == 96);
static_assert(offsetof(PbrTerrainSplatArrayPushConstants, pbrFactors) == 112);

[[nodiscard]] inline std::uint16_t terrainFloatToHalf(float value) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16U) & 0x8000U;
  const std::int32_t exp = static_cast<std::int32_t>((bits >> 23U) & 0xFFU) - 127;
  const std::uint32_t mant = bits & 0x007FFFFFU;
  if (exp > 15) return static_cast<std::uint16_t>(sign | 0x7BFFU);
  if (exp < -14) {
    if (exp < -24) return static_cast<std::uint16_t>(sign);
    const std::uint32_t sub = (0x00800000U | mant) >> static_cast<std::uint32_t>(-exp - 1);
    return static_cast<std::uint16_t>(sign | ((sub + 0x00000FFFU) >> 13U));
  }
  const std::uint32_t halfExp = static_cast<std::uint32_t>(exp + 15) << 10U;
  const std::uint32_t halfMant = (mant + 0x00001000U) >> 13U;
  return static_cast<std::uint16_t>(sign | std::min<std::uint32_t>(halfExp + halfMant, 0x7BFFU));
}

inline void packTerrainTilingHalves(const std::array<float, 8>& tilings, std::uint32_t (&packed)[4]) noexcept {
  for (std::size_t i = 0; i < 4; ++i) {
    const std::uint32_t lo = terrainFloatToHalf(tilings[2 * i]);
    const std::uint32_t hi = terrainFloatToHalf(tilings[2 * i + 1]);
    packed[i] = lo | (hi << 16U);
  }
}

}  // namespace atlantis::renderer
