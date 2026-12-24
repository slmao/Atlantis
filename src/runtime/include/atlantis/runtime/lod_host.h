#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/mesh_lod.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/world/ecs/entity_id.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Spec 0283 R3 / ADR 0320 D3: caller-supplied mesh LOD chain descriptor (AssetGuid-keyed).
struct MeshLodGroupRegistration {
  atlantis::asset_system::AssetGuid baseMeshGuid{};
  std::array<atlantis::asset_system::AssetGuid, atlantis::renderer::kMaxMeshLodLevels> levelMeshGuids{};
  std::array<float, atlantis::renderer::kMaxMeshLodLevels> minScreenHeights{};
  std::uint32_t levelCount = 0;
  std::uint32_t shadowLodBias = 0;
  float hysteresis = 0.02f;
  float cullScreenHeight = 0.0f;
  float boundingRadiusOverride = 0.0f;
};

// Live per-frame LOD selection diagnostics reported by LodHost / C ABI v1.17 / ILodView.
struct RuntimeLodStats {
  std::uint32_t registeredGroups = 0;
  std::array<std::uint32_t, atlantis::renderer::kMaxMeshLodLevels> primaryLodCounts{};
  std::uint32_t primaryLodCulled = 0;
  float globalLodBias = 0.0f;
  std::int32_t forcedLod = -1;
};

// Runtime-owned MeshLodGroup registry, per-entity hysteresis table, and live LOD telemetry.
// Holds zero GPU resources of its own; borrows stable Mesh* and skin Buffer* pointers owned by
// RuntimeApplication::meshResourceMap_ and AnimationHost (cleared before teardown / scene swap).
class LodHost {
 public:
  [[nodiscard]] static bool validateRegistration(const MeshLodGroupRegistration& reg) noexcept;
  [[nodiscard]] static bool validateGlobalBias(float lodBias, std::int32_t forcedLod) noexcept;

  // Registers or replaces a resolved MeshLodGroup for baseMeshId; returns previously pinned mesh IDs (if replaced).
  std::vector<atlantis::asset_system::AssetId> registerResolvedGroup(
      atlantis::asset_system::AssetId baseMeshId, atlantis::renderer::MeshLodGroup group,
      std::vector<atlantis::asset_system::AssetId> pinnedMeshIds);

  // Unregisters baseMeshId; returns true and populates outReleasedPins when found.
  [[nodiscard]] bool unregisterGroup(atlantis::asset_system::AssetId baseMeshId,
                                     std::vector<atlantis::asset_system::AssetId>& outReleasedPins);

  [[nodiscard]] bool setGlobalBias(float lodBias, std::int32_t forcedLod) noexcept;

  [[nodiscard]] bool hasGroups() const noexcept { return !groups_.empty(); }
  [[nodiscard]] std::size_t groupCount() const noexcept { return groups_.size(); }

  [[nodiscard]] const atlantis::renderer::MeshLodGroup* findGroup(
      atlantis::asset_system::AssetId baseMeshId) const noexcept;
  // Spec 0289 R3: resolves the owning baseMeshId when an entity references any level mesh of a registered MeshLodGroup.
  [[nodiscard]] std::optional<atlantis::asset_system::AssetId> findBaseMeshForLevel(
      atlantis::asset_system::AssetId levelMeshId) const noexcept;

  // Attaches matching MeshLodGroup and (when trackHysteresis) stable per-entity hysteresis slot onto item.
  void attachToDrawItem(atlantis::world::ecs::EntityId entity, atlantis::asset_system::AssetId meshAsset,
                        atlantis::renderer::DrawItem& item, bool trackHysteresis = true);

  [[nodiscard]] atlantis::renderer::LodCameraParams makeCameraParams(
      const std::array<float, 3>& cameraWorldPosition,
      const std::array<float, 16>& projection) const noexcept;

  void recordFrameStats(const atlantis::renderer::FrameDrawStats& stats) noexcept;
  [[nodiscard]] RuntimeLodStats stats() const noexcept;

  void removeEntity(atlantis::world::ecs::EntityId entity) noexcept;
  void clearHysteresis() noexcept { hysteresisSlots_.clear(); }
  void clearGroups() noexcept;

 private:
  struct EntityIdHash {
    [[nodiscard]] std::size_t operator()(const atlantis::world::ecs::EntityId& id) const noexcept {
      const std::uint64_t h = (static_cast<std::uint64_t>(id.index()) << 32U) ^ id.generation();
      return static_cast<std::size_t>(h ^ (h >> 33U));
    }
  };

  struct RegisteredGroup {
    atlantis::renderer::MeshLodGroup group{};
    std::vector<atlantis::asset_system::AssetId> pinnedMeshIds;
  };

  std::unordered_map<atlantis::asset_system::AssetId, RegisteredGroup> groups_;
  std::unordered_map<atlantis::world::ecs::EntityId, std::uint8_t, EntityIdHash> hysteresisSlots_;
  float globalLodBias_ = 0.0f;
  std::int32_t forcedLod_ = -1;
  std::array<std::uint32_t, atlantis::renderer::kMaxMeshLodLevels> lastPrimaryLodCounts_{};
  std::uint32_t lastPrimaryLodCulled_ = 0;
};

}  // namespace atlantis::runtime
