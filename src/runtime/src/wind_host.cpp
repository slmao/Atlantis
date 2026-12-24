#include <atlantis/runtime/wind_host.h>

#include <cmath>

namespace atlantis::runtime {
namespace {

constexpr float kDirLenSqEpsilon = 1e-8f;

}  // namespace

bool WindHost::validateGlobalWind(const GlobalWindState& state) noexcept {
  if (!std::isfinite(state.directionXZ[0]) || !std::isfinite(state.directionXZ[1])) return false;
  if (!std::isfinite(state.strength) || state.strength < 0.0f) return false;
  if (!std::isfinite(state.timeSeconds)) return false;
  if (!std::isfinite(state.gustFrequency) || state.gustFrequency < 0.0f) return false;
  if (!std::isfinite(state.gustSpatialScale) || state.gustSpatialScale < 0.0f) return false;
  if (!std::isfinite(state.flutterStrength) || state.flutterStrength < 0.0f) return false;
  if (!std::isfinite(state.heightScale) || state.heightScale <= 0.0f) return false;
  if (state.strength > 0.0f) {
    const float lenSq = state.directionXZ[0] * state.directionXZ[0] + state.directionXZ[1] * state.directionXZ[1];
    if (!std::isfinite(lenSq) || lenSq <= kDirLenSqEpsilon) return false;
  }
  return true;
}

bool WindHost::validateMeshProfile(const MeshWindProfile& profile) noexcept {
  if (profile.baseMeshGuid == atlantis::asset_system::AssetGuid{}) return false;
  if (!std::isfinite(profile.amplitude) || profile.amplitude < 0.0f) return false;
  if (!std::isfinite(profile.heightAnchor)) return false;
  if (!std::isfinite(profile.frequencyScale) || profile.frequencyScale <= 0.0f) return false;
  return true;
}

bool WindHost::setGlobalWind(const GlobalWindState& state) noexcept {
  if (!validateGlobalWind(state)) return false;
  GlobalWindState normalized = state;
  const float lenSq = state.directionXZ[0] * state.directionXZ[0] + state.directionXZ[1] * state.directionXZ[1];
  if (lenSq > kDirLenSqEpsilon) {
    const float invLen = 1.0f / std::sqrt(lenSq);
    normalized.directionXZ = {state.directionXZ[0] * invLen, state.directionXZ[1] * invLen};
  } else {
    normalized.directionXZ = {1.0f, 0.0f};
  }
  globalWind_ = normalized;
  return true;
}

VegetationWindData WindHost::toUniformData() const noexcept {
  VegetationWindData data{};
  data.directionStrengthTime[0] = globalWind_.directionXZ[0];
  data.directionStrengthTime[1] = globalWind_.directionXZ[1];
  data.directionStrengthTime[2] = globalWind_.strength;
  data.directionStrengthTime[3] = globalWind_.timeSeconds;
  data.params[0] = globalWind_.gustFrequency;
  data.params[1] = globalWind_.gustSpatialScale;
  data.params[2] = globalWind_.flutterStrength;
  data.params[3] = globalWind_.heightScale;
  return data;
}

atlantis::renderer::FrameWindParams WindHost::toFrameWindParams() const noexcept {
  return atlantis::renderer::FrameWindParams{
      .directionStrengthTime = {globalWind_.directionXZ[0], globalWind_.directionXZ[1], globalWind_.strength,
                                globalWind_.timeSeconds},
      .params = {globalWind_.gustFrequency, globalWind_.gustSpatialScale, globalWind_.flutterStrength,
                 globalWind_.heightScale},
  };
}

bool WindHost::registerMeshProfile(const MeshWindProfile& profile) {
  if (!validateMeshProfile(profile)) return false;
  const atlantis::asset_system::AssetId id = atlantis::asset_system::assetKey(profile.baseMeshGuid);
  profiles_[id] = ResolvedProfile{
      .amplitude = profile.amplitude,
      .heightAnchor = profile.heightAnchor,
      .frequencyScale = profile.frequencyScale,
  };
  return true;
}

bool WindHost::unregisterMeshProfile(const atlantis::asset_system::AssetGuid& baseMeshGuid) noexcept {
  if (baseMeshGuid == atlantis::asset_system::AssetGuid{}) return false;
  const atlantis::asset_system::AssetId id = atlantis::asset_system::assetKey(baseMeshGuid);
  return profiles_.erase(id) > 0U;
}

std::optional<WindHost::ResolvedProfile> WindHost::findProfile(atlantis::asset_system::AssetId meshAsset,
                                                               const LodHost* lodHost) const noexcept {
  if (profiles_.empty()) return std::nullopt;
  if (const auto it = profiles_.find(meshAsset); it != profiles_.end()) {
    return it->second;
  }
  if (lodHost != nullptr && lodHost->hasGroups()) {
    if (const auto baseId = lodHost->findBaseMeshForLevel(meshAsset); baseId.has_value()) {
      if (const auto it = profiles_.find(*baseId); it != profiles_.end()) {
        return it->second;
      }
    }
  }
  return std::nullopt;
}

void WindHost::attachToDrawItem(atlantis::asset_system::AssetId meshAsset, atlantis::renderer::DrawItem& item,
                                const LodHost* lodHost) const noexcept {
  if (const auto profile = findProfile(meshAsset, lodHost); profile.has_value()) {
    item.windAmplitude = profile->amplitude;
    item.windHeightAnchor = profile->heightAnchor;
    item.windFrequency = profile->frequencyScale;
  }
}

void WindHost::clearAll() noexcept {
  globalWind_ = GlobalWindState{};
  profiles_.clear();
}

}  // namespace atlantis::runtime
