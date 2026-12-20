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

// Pure CPU conservative SAT voxelizer: builds BOM, columnOffsets, 16 B SurfaceVoxelStaticGpu, and WorldProbe slots.
// Retries once at 64^3 on surface overflow before returning refusal="probe-gi-surface-overflow" (never truncates).
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload voxelizeStaticScene(
    std::span<const VoxelMeshInstance> instances, const atlantis::renderer::WorldProbeGridConfig& config,
    std::uint64_t sceneGeneration, bool allowDowngrade64 = true);

// Collects opaque/mask renderables from a BakedScene and builds an auto-placed local volume surface cache.
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload buildSceneSurfaceCacheUpload(
    atlantis::world::BakedScene& baked,
    const std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry>& geometries,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& materials,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textures,
    std::uint64_t sceneGeneration,
    std::optional<atlantis::renderer::WorldProbeGridConfig> explicitConfig = std::nullopt);

}  // namespace atlantis::runtime::detail
