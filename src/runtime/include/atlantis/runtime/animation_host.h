#pragma once

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/animation_eval.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/static_mesh_asset_data.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/types.h>
#include <atlantis/world/ecs/entity_id.h>
#include <atlantis/world/scene_instantiation.h>

#include <array>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Manages companion .askin/.aanim assets, per-entity animators, and host-coherent 60B skinned meshes (Spec 0211 R3).
struct RuntimeAnimationClipInfo {
  std::string name;
  float durationSeconds = 0.0f;
  bool isSkinned = false;
  std::uint32_t jointCount = 0;
};

struct RuntimeAnimationState {
  bool playing = false;
  bool looping = false;
  std::uint32_t clipIndex = 0;
  float timeSeconds = 0.0f;
  float durationSeconds = 0.0f;
  float speed = 1.0f;
};

class AnimationHost {
 public:
  void clear() noexcept;
  void removeEntity(atlantis::world::ecs::EntityId entity) noexcept;
  void registerMeshResource(atlantis::asset_system::AssetId meshAsset,
                            std::optional<atlantis::asset_system::SkinAssetData> skin,
                            std::optional<atlantis::asset_system::StaticMeshAssetData> bindPoseMesh,
                            atlantis::asset_system::AnimationClipSet clips);
  void unregisterMeshResource(atlantis::asset_system::AssetId meshAsset) noexcept;

  // Opportunistically loads sibling .askin/.aanim files for meshes in loadedMeshes (fast no-op for static scenes).
  void loadForScene(const std::string& assetCatalogPath,
                    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh>& loadedMeshes);

  [[nodiscard]] std::uint32_t clipCountForEntity(const atlantis::world::BakedScene& scene,
                                                 const atlantis::asset_system::EntityGuid& entityGuid,
                                                 std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const noexcept;

  [[nodiscard]] std::optional<RuntimeAnimationClipInfo> clipInfoForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::uint32_t clipIndex, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const;

  [[nodiscard]] bool playAnimation(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                   const atlantis::rhi::VertexInputLayout& vertexLayout,
                                   const atlantis::asset_system::EntityGuid& entityGuid,
                                   std::string_view clipName, bool loop, float speed, float blendDurationSeconds,
                                   std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {});

  [[nodiscard]] bool stopAnimation(const atlantis::world::BakedScene& scene,
                                   const atlantis::asset_system::EntityGuid& entityGuid,
                                   std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) noexcept;

  void stepAnimations(atlantis::world::BakedScene& scene, float deltaSeconds);

  [[nodiscard]] std::optional<RuntimeAnimationState> animationStateForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const noexcept;

  // O(1) hot-path check returning per-entity skinned Mesh* or nullptr for static meshes.
  [[nodiscard]] const atlantis::renderer::Mesh* skinnedMeshForEntity(
      atlantis::world::ecs::EntityId entity) const noexcept {
    if (skinnedInstances_.empty()) return nullptr;
    const auto it = skinnedInstances_.find(entity);
    return it != skinnedInstances_.end() ? &it->second.mesh : nullptr;
  }

 private:
  struct EntityIdHash {
    [[nodiscard]] std::size_t operator()(const atlantis::world::ecs::EntityId& id) const noexcept {
      const std::uint64_t h = (static_cast<std::uint64_t>(id.index()) << 32u) ^ id.generation();
      return static_cast<std::size_t>(h ^ (h >> 33u));
    }
  };
  struct MeshAnimationResource {
    std::optional<atlantis::asset_system::SkinAssetData> skin;
    std::optional<atlantis::asset_system::StaticMeshAssetData> bindPoseMesh;
    atlantis::asset_system::AnimationClipSet clips;
  };

  struct SkinnedMeshInstance {
    atlantis::asset_system::AssetId meshAsset = 0;
    atlantis::renderer::Mesh mesh;
  };

  struct EntityAnimator {
    atlantis::world::ecs::EntityId entity{};
    atlantis::asset_system::AssetId meshAsset = 0;
    std::uint32_t clipIndex = 0;
    float timeSeconds = 0.0f;
    float speed = 1.0f;
    bool looping = true;
    bool playing = false;
    bool hasPrevClip = false;
    std::uint32_t prevClipIndex = 0;
    float prevTimeSeconds = 0.0f;
    bool prevLooping = true;
    float blendElapsed = 0.0f;
    float blendDuration = 0.0f;
  };

  [[nodiscard]] const MeshAnimationResource* resourceForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
      atlantis::world::ecs::EntityId* outEntity = nullptr,
      atlantis::asset_system::AssetId* outMeshAsset = nullptr) const noexcept;

  void evaluateAnimator(atlantis::world::BakedScene& scene, EntityAnimator& anim);

  std::unordered_map<atlantis::asset_system::AssetId, MeshAnimationResource> meshResources_;
  std::unordered_map<atlantis::world::ecs::EntityId, SkinnedMeshInstance, EntityIdHash> skinnedInstances_;
  std::unordered_map<atlantis::world::ecs::EntityId, EntityAnimator, EntityIdHash> animators_;
  // Reusable scratch buffers for zero-allocation per-frame evaluation.
  std::vector<atlantis::asset_system::JointPoseTrs> scratchPose_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchPrevPose_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchBlendedPose_;
  std::vector<std::array<float, 16>> scratchGlobals_;
  std::vector<std::array<float, 16>> scratchSkinMatrices_;
  std::vector<atlantis::asset_system::NodePoseSample> scratchNodeSamples_;
  std::vector<atlantis::asset_system::NodePoseSample> scratchPrevNodeSamples_;
};

}  // namespace atlantis::runtime
