#include <atlantis/runtime/lod_host.h>

#include <cmath>
#include <utility>

namespace atlantis::runtime {

bool LodHost::validateRegistration(const MeshLodGroupRegistration& reg) noexcept {
  if (reg.baseMeshGuid == atlantis::asset_system::AssetGuid{}) return false;
  if (reg.levelCount == 0U || reg.levelCount > atlantis::renderer::kMaxMeshLodLevels) return false;
  if (reg.shadowLodBias >= atlantis::renderer::kMaxMeshLodLevels) return false;
  if (!std::isfinite(reg.hysteresis) || reg.hysteresis < 0.0f || reg.hysteresis > 0.5f) return false;
  if (!std::isfinite(reg.cullScreenHeight) || reg.cullScreenHeight < 0.0f) return false;
  if (!std::isfinite(reg.boundingRadiusOverride) || reg.boundingRadiusOverride < 0.0f) return false;

  for (std::uint32_t i = 0; i < reg.levelCount; ++i) {
    if (reg.levelMeshGuids[i] == atlantis::asset_system::AssetGuid{}) return false;
    if (!std::isfinite(reg.minScreenHeights[i]) || reg.minScreenHeights[i] < 0.0f) return false;
    if (i > 0U && reg.minScreenHeights[i] > reg.minScreenHeights[i - 1U]) return false;
  }
  return true;
}

bool LodHost::validateGlobalBias(float lodBias, std::int32_t forcedLod) noexcept {
  if (!std::isfinite(lodBias) || lodBias < -8.0f || lodBias > 8.0f) return false;
  if (forcedLod < -1 || forcedLod >= static_cast<std::int32_t>(atlantis::renderer::kMaxMeshLodLevels)) return false;
  return true;
}

std::vector<atlantis::asset_system::AssetId> LodHost::registerResolvedGroup(
    atlantis::asset_system::AssetId baseMeshId, atlantis::renderer::MeshLodGroup group,
    std::vector<atlantis::asset_system::AssetId> pinnedMeshIds) {
  std::vector<atlantis::asset_system::AssetId> previousPins;
  if (auto it = groups_.find(baseMeshId); it != groups_.end()) {
    previousPins = std::move(it->second.pinnedMeshIds);
    it->second.group = group;
    it->second.pinnedMeshIds = std::move(pinnedMeshIds);
  } else {
    groups_.emplace(baseMeshId, RegisteredGroup{.group = group, .pinnedMeshIds = std::move(pinnedMeshIds)});
  }
  hysteresisSlots_.clear();
  return previousPins;
}

bool LodHost::unregisterGroup(atlantis::asset_system::AssetId baseMeshId,
                              std::vector<atlantis::asset_system::AssetId>& outReleasedPins) {
  outReleasedPins.clear();
  const auto it = groups_.find(baseMeshId);
  if (it == groups_.end()) return false;
  outReleasedPins = std::move(it->second.pinnedMeshIds);
  groups_.erase(it);
  hysteresisSlots_.clear();
  if (groups_.empty()) {
    lastPrimaryLodCounts_ = {};
    lastPrimaryLodCulled_ = 0;
  }
  return true;
}

bool LodHost::setGlobalBias(float lodBias, std::int32_t forcedLod) noexcept {
  if (!validateGlobalBias(lodBias, forcedLod)) return false;
  if (globalLodBias_ != lodBias || forcedLod_ != forcedLod) {
    globalLodBias_ = lodBias;
    forcedLod_ = forcedLod;
    hysteresisSlots_.clear();
  }
  return true;
}

const atlantis::renderer::MeshLodGroup* LodHost::findGroup(
    atlantis::asset_system::AssetId baseMeshId) const noexcept {
  if (groups_.empty()) return nullptr;
  const auto it = groups_.find(baseMeshId);
  return it != groups_.end() ? &it->second.group : nullptr;
}

std::optional<atlantis::asset_system::AssetId> LodHost::findBaseMeshForLevel(
    atlantis::asset_system::AssetId levelMeshId) const noexcept {
  if (groups_.empty()) return std::nullopt;
  if (groups_.contains(levelMeshId)) return levelMeshId;
  for (const auto& [baseId, entry] : groups_) {
    for (const auto pinnedId : entry.pinnedMeshIds) {
      if (pinnedId == levelMeshId) return baseId;
    }
  }
  return std::nullopt;
}

void LodHost::attachToDrawItem(atlantis::world::ecs::EntityId entity, atlantis::asset_system::AssetId meshAsset,
                               atlantis::renderer::DrawItem& item, bool trackHysteresis) {
  const auto* group = findGroup(meshAsset);
  if (group == nullptr) return;
  item.lodGroup = group;
  if (trackHysteresis) {
    auto [slotIt, inserted] = hysteresisSlots_.try_emplace(entity, atlantis::renderer::kInvalidLodHysteresisSlot);
    static_cast<void>(inserted);
    item.lodHysteresisSlot = &slotIt->second;
  } else {
    item.lodHysteresisSlot = nullptr;
  }
}

atlantis::renderer::LodCameraParams LodHost::makeCameraParams(
    const std::array<float, 3>& cameraWorldPosition, const std::array<float, 16>& projection) const noexcept {
  return atlantis::renderer::LodCameraParams{
      .cameraWorldPosition = cameraWorldPosition,
      .projectionYScale = std::fabs(projection[5]),
      .lodBias = globalLodBias_,
      .forcedLod = forcedLod_,
  };
}

void LodHost::recordFrameStats(const atlantis::renderer::FrameDrawStats& stats) noexcept {
  lastPrimaryLodCounts_ = stats.primaryLodCounts;
  lastPrimaryLodCulled_ = stats.primaryLodCulled;
}

RuntimeLodStats LodHost::stats() const noexcept {
  return RuntimeLodStats{
      .registeredGroups = static_cast<std::uint32_t>(groups_.size()),
      .primaryLodCounts = lastPrimaryLodCounts_,
      .primaryLodCulled = lastPrimaryLodCulled_,
      .globalLodBias = globalLodBias_,
      .forcedLod = forcedLod_,
  };
}

void LodHost::removeEntity(atlantis::world::ecs::EntityId entity) noexcept {
  hysteresisSlots_.erase(entity);
}

void LodHost::clearGroups() noexcept {
  groups_.clear();
  hysteresisSlots_.clear();
  lastPrimaryLodCounts_ = {};
  lastPrimaryLodCulled_ = 0;
}

}  // namespace atlantis::runtime
