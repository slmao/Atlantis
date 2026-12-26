#pragma once

#include <cstddef>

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

}  // namespace atlantis::renderer
