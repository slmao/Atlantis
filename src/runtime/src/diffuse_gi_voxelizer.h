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
  bool doubleSided = false;
  bool isPureGiCard = false;  // Spec 0363 / ADR 0396 D2: sets SurfaceVoxelStatic::albedoAndFlags bit 2 (4u).
};

// Decodes linear RGB diffuse reflectance from lowest mip (Rgba8 or 1x1 BC7) * baseColorFactor * (1 - metallic).
[[nodiscard]] std::array<float, 3> decodeRepresentativeTextureColor(
    const atlantis::asset_system::TextureAssetData& texture) noexcept;

// Resolves representative linear diffuse albedo for GI voxelization, using terrain splat layers + macro tint instead of splat weights.
[[nodiscard]] std::array<float, 3> resolveRepresentativeMaterialAlbedo(
    const atlantis::asset_system::MaterialAssetData& material,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textures,
    std::unordered_map<atlantis::asset_system::AssetId, std::array<float, 3>>& texColorCache) noexcept;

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

struct DynamicVoxelSyncResult {
  std::shared_ptr<StaticVoxelSceneCache> nextCache;
  bool nearDirty = false;
  bool farDirty = false;
  // Spec 0340 / ADR 0374: incremental dirty classification & world-space dirty union for Near cascade.
  bool nearGeometryDirty = false;
  bool nearMaterialDirty = false;
  bool farGeometryDirty = false;
  bool farMaterialDirty = false;
  bool hasNearDirtyBounds = false;
  std::array<float, 3> nearDirtyMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> nearDirtyMax{0.0f, 0.0f, 0.0f};
};

// Spec 0340 / ADR 0374: worker-retained Near Surface Cache snapshot enabling dirty-column incremental rebuilds.
struct IncrementalNearVoxelState {
  std::uint64_t sceneGeneration = 0;
  atlantis::renderer::WorldProbeGridConfig config{};
  std::vector<std::uint32_t> bomWords;
  std::vector<atlantis::renderer::RomaAxisGpu> axes;
  std::vector<std::uint32_t> columnOffsets;
  std::vector<atlantis::renderer::SurfaceVoxelStaticGpu> surfaceStatic;
  std::vector<atlantis::renderer::WorldProbeSlotGpu> initialSlots;

  [[nodiscard]] bool valid() const noexcept {
    return !bomWords.empty() && !columnOffsets.empty() && !axes.empty() && !initialSlots.empty();
  }
  void captureFrom(const atlantis::renderer::SceneSurfaceCacheUpload& upload) {
    sceneGeneration = upload.sceneGeneration;
    config = upload.config;
    bomWords = upload.bomWords;
    axes = upload.axes;
    columnOffsets = upload.columnOffsets;
    surfaceStatic = upload.surfaceStatic;
    initialSlots = upload.initialSlots;
  }
  void reset() noexcept { *this = {}; }
};

// Updates only dirty XY columns of `state` when the Near volume center/config is unchanged and dirty coverage <= 50%,
// emitting bit-identical MaterialOnly or IncrementalGeometry payloads; falls back cleanly to Full recenterVoxelScene().
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload updateIncrementalNearVoxelScene(
    IncrementalNearVoxelState& state, const StaticVoxelSceneCache& cache, const std::array<float, 3>& targetCenter,
    bool snapCenter, std::uint64_t sceneGeneration, std::uint64_t uploadRevision, bool geometryDirty,
    bool materialDirty, const std::array<float, 3>& dirtyMin, const std::array<float, 3>& dirtyMax);

// Spec 0287 / ADR 0324 D2: single-pass Near+Far dynamic sync covering spawn, despawn/inactive, transform,
// mesh/material swap, transparent alpha flips (omitted from `liveInputs`), and albedo/emissive/metallic edits.
// Returns {nullptr, false, false} with zero heap allocations in steady state when `seenScratch` is reused.
[[nodiscard]] DynamicVoxelSyncResult syncDynamicVoxelScene(
    const StaticVoxelSceneCache& current, std::span<const StaticVoxelInstance> liveInputs,
    const std::array<float, 3>& nearCenter, const std::array<float, 3>& nearHalfExtents,
    const std::array<float, 3>* farCenter = nullptr, const std::array<float, 3>* farHalfExtents = nullptr,
    const StaticVoxelMeshMap* extraMeshes = nullptr, std::vector<std::uint8_t>* seenScratch = nullptr,
    float nearMoveThreshold = 0.25f, float farMoveThreshold = 1.0f);

// Spec 0352 / ADR 0386: CPU dual-layer elevation + 8-azimuth horizon Far-Field Sky Visibility & Macro-Bounce builder.
[[nodiscard]] std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> buildFarFieldSkyGi(
    std::span<const VoxelMeshInstance> instances, std::uint32_t dim, const std::array<float, 2>& focusXZ,
    std::uint64_t sceneGeneration, std::uint64_t uploadRevision = 1U, bool* outNeedsScrolling = nullptr);

[[nodiscard]] std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> recenterFarFieldSkyGi(
    const StaticVoxelSceneCache& cache, const std::array<float, 2>& focusXZ, std::uint64_t sceneGeneration,
    std::uint64_t uploadRevision);

// Collects opaque/mask renderables from a BakedScene and builds an auto-placed local volume surface cache
// plus an optional scrollable StaticVoxelSceneCache (populated for large scenes only).
[[nodiscard]] atlantis::renderer::SceneSurfaceCacheUpload buildSceneSurfaceCacheUpload(
    atlantis::world::BakedScene& baked,
    const std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry>& geometries,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& materials,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textures,
    std::uint64_t sceneGeneration,
    std::optional<atlantis::renderer::WorldProbeGridConfig> explicitConfig = std::nullopt,
    StaticVoxelSceneCache* outScrollCache = nullptr, std::uint64_t uploadRevision = 1U,
    bool mobilePreset = false);

}  // namespace atlantis::runtime::detail
