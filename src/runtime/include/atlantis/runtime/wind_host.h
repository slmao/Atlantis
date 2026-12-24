#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/runtime/lod_host.h>
#include <atlantis/runtime/scene_extraction.h>

#include <array>
#include <cstddef>
#include <optional>
#include <unordered_map>

namespace atlantis::runtime {

// Spec 0289 R3 / ADR 0326 D3: per-frame global vegetation wind parameters.
struct GlobalWindState {
  std::array<float, 2> directionXZ{1.0f, 0.0f};
  float strength = 0.0f;
  float timeSeconds = 0.0f;
  float gustFrequency = 1.2f;
  float gustSpatialScale = 0.25f;
  float flutterStrength = 0.15f;
  float heightScale = 1.0f;
};

// Spec 0289 R3 / ADR 0326 D3: AssetGuid-keyed vegetation wind profile (inherited across MeshLodGroup LODs).
struct MeshWindProfile {
  atlantis::asset_system::AssetGuid baseMeshGuid{};
  float amplitude = 0.0f;       // meters (>= 0)
  float heightAnchor = 0.0f;    // local-space Y below which displacement is strictly 0
  float frequencyScale = 1.0f;  // (> 0)
};

// Pure-CPU, zero-GPU-allocation Runtime host for global wind and mesh-GUID-keyed foliage sway profiles.
// Frame-thread-only; not thread-safe.
class WindHost {
 public:
  struct ResolvedProfile {
    float amplitude = 0.0f;
    float heightAnchor = 0.0f;
    float frequencyScale = 1.0f;
  };

  [[nodiscard]] static bool validateGlobalWind(const GlobalWindState& state) noexcept;
  [[nodiscard]] static bool validateMeshProfile(const MeshWindProfile& profile) noexcept;

  [[nodiscard]] bool setGlobalWind(const GlobalWindState& state) noexcept;
  [[nodiscard]] const GlobalWindState& globalWind() const noexcept { return globalWind_; }
  [[nodiscard]] VegetationWindData toUniformData() const noexcept;
  [[nodiscard]] atlantis::renderer::FrameWindParams toFrameWindParams() const noexcept;

  [[nodiscard]] bool registerMeshProfile(const MeshWindProfile& profile);
  [[nodiscard]] bool unregisterMeshProfile(const atlantis::asset_system::AssetGuid& baseMeshGuid) noexcept;

  [[nodiscard]] bool hasProfiles() const noexcept { return !profiles_.empty(); }
  [[nodiscard]] std::size_t profileCount() const noexcept { return profiles_.size(); }
  [[nodiscard]] bool isWindActive() const noexcept { return globalWind_.strength > 0.0f && !profiles_.empty(); }

  [[nodiscard]] std::optional<ResolvedProfile> findProfile(atlantis::asset_system::AssetId meshAsset,
                                                           const LodHost* lodHost = nullptr) const noexcept;
  void attachToDrawItem(atlantis::asset_system::AssetId meshAsset, atlantis::renderer::DrawItem& item,
                        const LodHost* lodHost = nullptr) const noexcept;

  void clearProfiles() noexcept { profiles_.clear(); }
  void clearAll() noexcept;

 private:
  GlobalWindState globalWind_{};
  std::unordered_map<atlantis::asset_system::AssetId, ResolvedProfile> profiles_;
};

}  // namespace atlantis::runtime
