#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/runtime/scene_load.h>
#include <atlantis/world/scene_instantiation.h>

#include <array>
#include <cstdint>
#include <optional>
#include <span>
#include <unordered_map>

namespace atlantis::runtime::detail {

struct VoxelMeshInstance {
  const PickMeshGeometry* geometry = nullptr;
  std::array<float, 16> worldMatrix{};
  std::array<float, 3> linearAlbedo{0.73f, 0.73f, 0.73f};
  std::array<float, 3> linearEmissive{0.0f, 0.0f, 0.0f};
  std::array<float, 3> worldMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> worldMax{0.0f, 0.0f, 0.0f};
  bool hasWorldBounds = false;
  bool pureMetal = false;
  bool blendTransparent = false;
};

// Decodes linear RGB diffuse reflectance from lowest mip (Rgba8 or 1x1 BC7) * baseColorFactor * (1 - metallic).
[[nodiscard]] std::array<float, 3> decodeRepresentativeTextureColor(
    const atlantis::asset_system::TextureAssetData& texture) noexcept;

// Generates deterministic 16 stratified hemisphere axes with box-projected step sizes (du, dv, dw).
[[nodiscard]] std::vector<atlantis::renderer::RomaAxisGpu> generateBoxProjectedRomaAxes(
    std::uint32_t resolution, const std::array<float, 3>& center,
    const std::array<float, 3>& halfExtents, std::uint32_t seed = 20261220U);

// Computes the camera-ahead local GI focus point from a column-major camera world matrix.
[[nodiscard]] std::array<float, 3> computeDiffuseGiFocus(const std::array<float, 16>& cameraWorldMatrix) noexcept;

// Pure CPU conservative SAT voxelizer: builds BOM, columnOffsets, 16 B SurfaceVoxelStaticGpu, and WorldProbe slots.
// Downgrades 128^3 -> 96^3 -> 64^3 on surface overflow before returning refusal="probe-gi-surface-overflow".
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload voxelizeStaticScene(
    std::span<const VoxelMeshInstance> instances, const atlantis::renderer::WorldProbeGridConfig& config,
    std::uint64_t sceneGeneration, bool allowDowngrade = true, std::uint64_t uploadRevision = 1U);

struct DynamicVoxelTransformUpdate {
  atlantis::world::ecs::EntityId entity{};
  std::array<float, 16> worldMatrix{};
};

// Re-voxelizes AABB-overlapping instances around `targetCenter` (snapping to spacing when `snapCenter` is true).
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload recenterVoxelScene(
    const StaticVoxelSceneCache& cache, const std::array<float, 3>& targetCenter, std::uint64_t sceneGeneration,
    std::uint64_t uploadRevision, bool snapCenter = true,
    const atlantis::renderer::WorldProbeGridConfig* overrideConfig = nullptr);

// Spec 0270 R4: returns an updated immutable snapshot (sharing `meshes`) if any in-volume instance moved >= threshold
// or rotated/scaled >= 0.05; returns nullptr with zero heap allocations when all in-volume transforms are unchanged.
[[nodiscard]] std::shared_ptr<StaticVoxelSceneCache> updateDynamicVoxelInstances(
    const StaticVoxelSceneCache& current, std::span<const DynamicVoxelTransformUpdate> updates,
    const std::array<float, 3>& activeCenter, const std::array<float, 3>& activeHalfExtents,
    float moveThreshold = 0.25f);

// Collects opaque/mask renderables from a BakedScene and builds an auto-placed local volume surface cache
// plus an optional scrollable StaticVoxelSceneCache (populated for large scenes only).
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload buildSceneSurfaceCacheUpload(
    atlantis::world::BakedScene& baked,
    const std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry>& geometries,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& materials,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textures,
    std::uint64_t sceneGeneration,
    std::optional<atlantis::renderer::WorldProbeGridConfig> explicitConfig = std::nullopt,
    StaticVoxelSceneCache* outScrollCache = nullptr, std::uint64_t uploadRevision = 1U);

}  // namespace atlantis::runtime::detail
