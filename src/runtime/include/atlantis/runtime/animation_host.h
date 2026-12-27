#pragma once

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/animation_eval.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <atlantis/asset_system/static_mesh_asset_data.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/device.h>
#include <atlantis/world/ecs/entity_id.h>
#include <atlantis/world/scene_instantiation.h>

#include <array>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Manages companion .askin/.aanim assets, per-entity animators, per-mesh GPU skin buffers,
// and the dual-tier GPU joint palette SSBO (Spec 0211 / Spec 0251 / ADR 0291).
struct RuntimeAnimationClipInfo {
  std::string name;
  float durationSeconds = 0.0f;
  bool isSkinned = false;
  std::uint32_t jointCount = 0;
  std::string clipId;
  std::string sourceGuid;
};

struct RuntimeAnimationState {
  bool playing = false;
  bool looping = false;
  std::uint32_t clipIndex = 0;
  float timeSeconds = 0.0f;
  float durationSeconds = 0.0f;
  float speed = 1.0f;
};

// Spec 0251 / ADR 0291 D1: 24-byte immutable per-vertex skin attribute record (binding 2).
struct GpuSkinVertex {
  std::uint16_t joints[4]{0, 0, 0, 0};
  float weights[4]{1.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(GpuSkinVertex) == 24);

// Spec 0251 / ADR 0291 D1: 48-byte row-major 3x4 affine skinning matrix stored in jointPaletteBuffer (set 0, binding 9).
struct SkinMatrix3x4 {
  float row0[4]{1.0f, 0.0f, 0.0f, 0.0f};
  float row1[4]{0.0f, 1.0f, 0.0f, 0.0f};
  float row2[4]{0.0f, 0.0f, 1.0f, 0.0f};
};
static_assert(sizeof(SkinMatrix3x4) == 48);

struct EntitySkinBinding {
  const atlantis::rhi::Buffer* skinBuffer = nullptr;
  std::uint32_t jointPaletteOffset = 0;
  std::uint32_t prevJointPaletteOffset = 0;
};

// Spec 0251 R5 / ADR 0291 D5: batched animation playback item (C ABI v1.11).
struct PlayAnimationBatchItem {
  atlantis::asset_system::EntityGuid entity{};
  std::uint32_t clipIndex = 0;
  float startTimeSeconds = 0.0f;
  float speed = 1.0f;
  float blendDurationSeconds = 0.0f;
  bool loop = true;
  bool restartIfSameClip = false;
};

// Spec 0279 A4 R1 / ADR 0316: batched multi-clip absolute-time pose submission (C ABI v1.14).
inline constexpr std::uint32_t kMaxAnimationPoseSamples = 4U;

struct AnimationPoseSample {
  std::uint32_t clipIndex = 0;
  float timeSeconds = 0.0f;
  float weight = 0.0f;
  bool looping = true;
};

struct AnimationPoseCommand {
  atlantis::asset_system::EntityGuid entity{};
  std::uint32_t sampleCount = 0;  // 0 releases pose-driven mode; 1..4 blends absolute-time clips.
  bool forceDynamicPath = false;
  std::array<AnimationPoseSample, kMaxAnimationPoseSamples> samples{};
};

// Spec 0282 A5 R1 / ADR 0319: layered masked overlay pose submission, joint queries, and bone sockets (C ABI v1.16).
inline constexpr std::uint32_t kMaxOverlayPoseSamples = 2U;

struct AnimationJointInfo {
  std::string name;
  std::int32_t parentIndex = -1;
};

struct AnimationLayeredPoseCommand {
  atlantis::asset_system::EntityGuid entity{};
  std::uint32_t baseSampleCount = 0;  // 0 releases pose-driven mode; 1..4 blends base samples.
  bool forceDynamicPath = false;
  std::array<AnimationPoseSample, kMaxAnimationPoseSamples> baseSamples{};
  std::uint32_t overlaySampleCount = 0;  // 0..2 overlay samples blended via Override mode.
  std::uint32_t overlayMaskId = 0;       // 0 = full-body 1.0; >0 = registered bone mask ID.
  float overlayWeight = 0.0f;            // 0..1 layer envelope weight.
  std::array<AnimationPoseSample, kMaxOverlayPoseSamples> overlaySamples{};
};

struct AnimationSocketDesc {
  atlantis::asset_system::EntityGuid entity{};
  std::string socketName;
  std::uint32_t jointIndex = 0;
  atlantis::asset_system::JointPoseTrs localOffset{};
};

struct AnimationSocketPose {
  bool valid = false;
  atlantis::world::Transform transform{};
  std::array<float, 16> worldMatrix{1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
                                    0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
};

struct SceneRigCandidate {
  atlantis::asset_system::EntityGuid rootGuid{};
  std::vector<atlantis::asset_system::EntityGuid> partGuids;
};

struct SceneNodeParentLink {
  atlantis::asset_system::EntityGuid childGuid{};
  atlantis::asset_system::EntityGuid parentGuid{};
};

// Spec 0276 A2 R1: isolated absolute-time Clip Preview sampling with stale-request guard (ADR 0313).
struct PreviewSampleRequest {
  atlantis::asset_system::EntityGuid entityGuid{};
  std::optional<atlantis::world::ecs::EntityId> resolvedEntity{};
  std::string clipId;
  std::string clipName;
  float absoluteTimeSeconds = 0.0f;
  bool looping = false;
  bool bindPose = false;
  std::uint64_t sessionId = 0;
  std::uint64_t documentRevision = 0;
  std::uint64_t requestSeq = 0;
};

struct PreviewSampleOutcome {
  bool ok = false;
  bool staleDiscarded = false;
  std::uint64_t sessionId = 0;
  std::uint64_t documentRevision = 0;
  std::uint64_t requestSeq = 0;
  float sampledTimeSeconds = 0.0f;
  float normalizedTime = 0.0f;
  std::vector<std::array<float, 3>> jointWorldPositions;
  std::vector<std::int32_t> jointParents;
};

// Spec 0311 R4 / ADR 0345 D4: per-frame and cumulative animation evaluation, cache, and socket telemetry.
struct AnimationHostStats {
  std::uint32_t activeRoots = 0;
  std::uint32_t crowdCachedEntities = 0;
  std::uint32_t sharedPaletteParts = 0;
  std::uint32_t framePoseEvaluations = 0;
  std::uint32_t framePoseCacheHits = 0;
  std::uint32_t registeredSockets = 0;
  std::uint32_t activeSocketAttachments = 0;
  std::uint32_t socketOrderRebuilds = 0;
  std::uint64_t crowdBakeCount = 0;
  std::uint64_t totalPoseEvaluations = 0;
  std::uint64_t totalPoseCacheHits = 0;
  std::uint64_t paletteCapacityBytes = 0;
};

class AnimationHost {
 public:
  // Above this active animator count on a single skinned mesh, steady non-blending poses share a
  // lazily baked 60 Hz clip table in the static prefix of jointPaletteBuffer_ (ADR 0291 D4).
  static constexpr std::uint32_t kCrowdPoseCacheThreshold = 16U;
  static constexpr float kCrowdPoseSampleRateHz = 60.0f;

  void clear() noexcept;
  void removeEntity(atlantis::world::ecs::EntityId entity) noexcept;
  void registerMeshResource(atlantis::asset_system::AssetId meshAsset,
                            std::optional<atlantis::asset_system::SkinAssetData> skin,
                            std::optional<atlantis::asset_system::StaticMeshAssetData> bindPoseMesh,
                            atlantis::asset_system::AnimationClipSet clips);
  void registerClipIds(atlantis::asset_system::AssetId meshAsset, std::vector<std::string> clipIds);
  void registerClipIdentities(atlantis::asset_system::AssetId meshAsset, std::vector<std::string> clipIds,
                              std::vector<std::string> clipSourceGuids);
  void unregisterMeshResource(atlantis::asset_system::AssetId meshAsset) noexcept;

  // Spec 0273 A1 R4: binds a (possibly non-Renderable) character root to compatible skinned child part entities.
  [[nodiscard]] bool bindCharacterRig(const atlantis::world::BakedScene& scene,
                                      atlantis::world::ecs::EntityId rootEntity,
                                      std::span<const atlantis::world::ecs::EntityId> partEntities);
  [[nodiscard]] bool addCharacterRigPart(const atlantis::world::BakedScene& scene,
                                         atlantis::world::ecs::EntityId rootEntity,
                                         atlantis::world::ecs::EntityId partEntity);
  void unbindCharacterRig(atlantis::world::ecs::EntityId rootEntity) noexcept;
  void autoBindSceneCharacterRigs(const atlantis::world::BakedScene& scene,
                                  std::span<const SceneRigCandidate> candidates);
  void registerSceneHierarchy(const atlantis::world::BakedScene& scene,
                              std::span<const SceneNodeParentLink> parentLinks);

  // Opportunistically loads sibling .askin/.aanim/.animlib.json files for meshes in loadedMeshes (fast no-op for static scenes).
  void loadForScene(const std::string& assetCatalogPath,
                    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh>& loadedMeshes);

  // Spec 0283 R3 / ADR 0320 D2: loads sibling .askin + uploads per-vertex GPU skin buffer for a single catalog mesh
  // (used when registering coarser LOD meshes of a skinned character). Returns true iff a valid skin buffer is ready.
  [[nodiscard]] bool ensureMeshSkinLoaded(const std::string& assetCatalogPath,
                                          atlantis::asset_system::AssetId meshAsset,
                                          const atlantis::renderer::Mesh& mesh,
                                          atlantis::rhi::Device& device);

  [[nodiscard]] const atlantis::rhi::Buffer* skinBufferForMesh(
      atlantis::asset_system::AssetId meshAsset) const noexcept;
  [[nodiscard]] std::uint32_t jointCountForMesh(
      atlantis::asset_system::AssetId meshAsset) const noexcept;

  [[nodiscard]] std::uint32_t clipCountForEntity(const atlantis::world::BakedScene& scene,
                                                 const atlantis::asset_system::EntityGuid& entityGuid,
                                                 std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const noexcept;

  [[nodiscard]] std::optional<RuntimeAnimationClipInfo> clipInfoForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::uint32_t clipIndex, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const;

  [[nodiscard]] std::string clipIdForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::uint32_t clipIndex, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const;

  [[nodiscard]] std::string clipSourceGuidForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::uint32_t clipIndex, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const;

  [[nodiscard]] std::optional<std::uint32_t> findClipIndexByIdentity(
      atlantis::asset_system::AssetId meshAsset, std::string_view sourceGuid, std::string_view clipId) const noexcept;

  [[nodiscard]] bool playAnimation(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                   const atlantis::asset_system::EntityGuid& entityGuid,
                                   std::string_view clipName, bool loop, float speed, float blendDurationSeconds,
                                   std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {});

  // Resolves persistent ClipId independent of source clip array order (Spec 0273 R4).
  [[nodiscard]] bool playAnimationByClipId(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                           const atlantis::asset_system::EntityGuid& entityGuid,
                                           std::string_view clipId, bool loop, float speed, float blendDurationSeconds,
                                           std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {});

  // Spec 0251 R5: applies a batch of playback commands in one pass with optional phase offset.
  [[nodiscard]] bool playAnimationBatch(
      atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
      std::span<const PlayAnimationBatchItem> items,
      std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities = {});

  // Spec 0279 A4 R1 / ADR 0316: applies C#-clocked absolute-time multi-clip pose commands atomically.
  [[nodiscard]] bool submitAnimationPoses(
      atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
      std::span<const AnimationPoseCommand> commands,
      std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities = {});

  // Spec 0282 A5 R1 / ADR 0319: bone masks, layered masked overlay poses, joint info, and pre-IBM bone sockets.
  [[nodiscard]] std::optional<AnimationJointInfo> jointInfoForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::uint32_t jointIndex, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const;

  [[nodiscard]] bool setBoneMask(std::uint32_t maskId, std::span<const float> jointWeights);

  [[nodiscard]] bool submitAnimationLayeredPoses(
      atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
      std::span<const AnimationLayeredPoseCommand> commands,
      std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities = {});

  [[nodiscard]] bool setSocket(const atlantis::world::BakedScene& scene, const AnimationSocketDesc& desc,
                               std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {});

  [[nodiscard]] bool removeSocket(const atlantis::world::BakedScene& scene,
                                  const atlantis::asset_system::EntityGuid& entityGuid,
                                  std::string_view socketName,
                                  std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) noexcept;

  [[nodiscard]] std::optional<AnimationSocketPose> evaluateSocketWorldPose(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::string_view socketName, std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {});

  [[nodiscard]] bool attachEntityToSocket(const atlantis::world::BakedScene& scene,
                                          const atlantis::asset_system::EntityGuid& hostEntityGuid,
                                          std::string_view socketName,
                                          const atlantis::asset_system::EntityGuid& attachedEntityGuid,
                                          std::optional<atlantis::world::ecs::EntityId> resolvedHost = {},
                                          std::optional<atlantis::world::ecs::EntityId> resolvedAttached = {});

  void detachEntityFromSocket(atlantis::world::ecs::EntityId attachedEntity) noexcept;

  void syncSocketAttachments(atlantis::world::BakedScene& scene);

  // Spec 0311 R1/R4: explicit pose cache invalidation hook (for future physics/IK writers) and per-frame telemetry.
  void invalidatePoseCache(atlantis::world::ecs::EntityId entity) noexcept;
  void beginFrameStats() noexcept;
  [[nodiscard]] AnimationHostStats stats() const noexcept;

  [[nodiscard]] bool isPoseDriven(atlantis::world::ecs::EntityId entity) const noexcept {
    const auto it = animators_.find(entity);
    return it != animators_.end() && it->second.poseDriven;
  }

  [[nodiscard]] bool stopAnimation(const atlantis::world::BakedScene& scene,
                                   const atlantis::asset_system::EntityGuid& entityGuid,
                                   std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) noexcept;

  // Optional zero-alloc predicate returning false for inactive entities to freeze playback (Spec 0271 R4).
  using EntityActivePredicate = bool (*)(atlantis::world::ecs::EntityId, const void*) noexcept;

  void stepAnimations(atlantis::world::BakedScene& scene, float deltaSeconds,
                      EntityActivePredicate isActive = nullptr, const void* userData = nullptr);

  [[nodiscard]] std::optional<RuntimeAnimationState> animationStateForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::optional<atlantis::world::ecs::EntityId> resolvedEntity = {}) const noexcept;

  // Spec 0276 A2 R1: isolated absolute-time preview sampling (never mutates gameplay clocks or emits gameplay events).
  [[nodiscard]] PreviewSampleOutcome sampleClipPreview(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                                       const PreviewSampleRequest& request);
  void clearClipPreview(atlantis::world::BakedScene& scene, atlantis::world::ecs::EntityId entity) noexcept;
  void clearAllClipPreviews(atlantis::world::BakedScene& scene) noexcept;
  [[nodiscard]] bool hasActiveClipPreview(atlantis::world::ecs::EntityId entity) const noexcept {
    return previewOverrides_.contains(entity);
  }
  [[nodiscard]] std::size_t activeClipPreviewCount() const noexcept { return previewOverrides_.size(); }

  // Evaluates dynamic poses / bakes crowd clip caches into jointPaletteBuffer_ once before frame draw or capture.
  // Returns nullptr when no skinned animators are active (0 B allocated on static scenes).
  [[nodiscard]] atlantis::rhi::Buffer* prepareGpuPalette(atlantis::rhi::Device& device);

  // O(1) hot-path check returning shared mesh skinBuffer + resolved palette offset (null when unskinned/static).
  [[nodiscard]] EntitySkinBinding skinBindingForEntity(atlantis::world::ecs::EntityId entity) const noexcept {
    if (!partSkinBindings_.empty()) {
      if (const auto pit = partSkinBindings_.find(entity);
          pit != partSkinBindings_.end() && pit->second.generation == partBindingGeneration_) {
        const auto resIt = meshResources_.find(pit->second.meshAsset);
        if (resIt != meshResources_.end() && resIt->second.skinBuffer) {
          return {resIt->second.skinBuffer.get(), pit->second.resolvedJointBase, pit->second.prevResolvedJointBase};
        }
      }
    }
    if (!previewOverrides_.empty()) {
      if (const auto pvIt = previewOverrides_.find(entity); pvIt != previewOverrides_.end() && pvIt->second.hasSkinBuffer) {
        const auto resIt = meshResources_.find(pvIt->second.meshAsset);
        if (resIt != meshResources_.end() && resIt->second.skinBuffer) {
          return {resIt->second.skinBuffer.get(), pvIt->second.resolvedJointBase, pvIt->second.prevResolvedJointBase};
        }
      }
    }
    if (animators_.empty()) return {};
    const auto it = animators_.find(entity);
    if (it == animators_.end() || !it->second.hasSkinBuffer) return {};
    const auto resIt = meshResources_.find(it->second.meshAsset);
    if (resIt == meshResources_.end() || !resIt->second.skinBuffer) return {};
    return {resIt->second.skinBuffer.get(), it->second.resolvedJointBase, it->second.prevResolvedJointBase};
  }

  [[nodiscard]] bool hasSkinnedAnimators() const noexcept;
  [[nodiscard]] atlantis::rhi::Buffer* jointPaletteBuffer() const noexcept { return jointPaletteBuffer_.get(); }
  [[nodiscard]] std::uint32_t jointPaletteCapacityJoints() const noexcept { return jointPaletteCapacityJoints_; }
  [[nodiscard]] std::size_t staticPaletteJointCount() const noexcept { return staticPaletteHost_.size(); }
  [[nodiscard]] std::uint64_t crowdBakeCount() const noexcept { return crowdBakeCount_; }
  [[nodiscard]] std::size_t crowdCachedMeshCount() const noexcept;
  [[nodiscard]] std::uint32_t lastEvaluatedPoseCount() const noexcept { return framePoseEvaluations_; }
  [[nodiscard]] std::uint32_t lastSharedPalettePartCount() const noexcept { return lastSharedPalettePartCount_; }
  [[nodiscard]] std::size_t characterRigCount() const noexcept { return characterRigs_.size(); }

 private:
  struct EntityIdHash {
    [[nodiscard]] std::size_t operator()(const atlantis::world::ecs::EntityId& id) const noexcept {
      const std::uint64_t h = (static_cast<std::uint64_t>(id.index()) << 32u) ^ id.generation();
      return static_cast<std::size_t>(h ^ (h >> 33u));
    }
  };

  struct CrowdClipRange {
    std::uint32_t baseJointOffset = 0;
    std::uint32_t frameCount = 0;
    float durationSeconds = 0.0f;
  };

  struct CrowdClipCache {
    bool baked = false;
    std::uint32_t jointCount = 0;
    std::vector<CrowdClipRange> clips;
  };

  struct MeshAnimationResource {
    std::optional<atlantis::asset_system::SkinAssetData> skin;
    std::unique_ptr<atlantis::rhi::Buffer> skinBuffer;
    atlantis::asset_system::AnimationClipSet clips;
    std::vector<std::string> clipIds;
    std::vector<std::string> clipSourceGuids;
    CrowdClipCache crowdCache;
    std::uint64_t skeletonLayoutVersion = 1;
  };

  struct CharacterRigPart {
    atlantis::world::ecs::EntityId entity{};
    atlantis::asset_system::AssetId meshAsset = 0;
    bool sharePrimaryPalette = false;
    std::vector<std::int32_t> partToPrimaryJoint;
    std::uint32_t resolvedJointBase = 0;
    std::uint32_t prevResolvedJointBase = 0;
    bool hasPrevResolvedJointBase = false;
  };

  struct CharacterRig {
    atlantis::world::ecs::EntityId rootEntity{};
    atlantis::asset_system::AssetId primaryMeshAsset = 0;
    atlantis::asset_system::SkeletonDescriptor primarySkeleton;
    std::vector<CharacterRigPart> parts;
  };

  struct PartSkinBindingEntry {
    atlantis::asset_system::AssetId meshAsset = 0;
    std::uint32_t resolvedJointBase = 0;
    std::uint32_t prevResolvedJointBase = 0;
    std::uint64_t generation = 0;
  };

  struct EntityAnimator {
    atlantis::world::ecs::EntityId entity{};
    atlantis::asset_system::AssetId meshAsset = 0;
    std::uint32_t clipIndex = 0;
    float timeSeconds = 0.0f;
    float speed = 1.0f;
    bool looping = true;
    bool playing = false;
    bool hasSkinBuffer = false;
    std::uint32_t resolvedJointBase = 0;
    std::uint32_t prevResolvedJointBase = 0;
    bool hasPrevResolvedJointBase = false;
    bool hasPrevClip = false;
    std::uint32_t prevClipIndex = 0;
    float prevTimeSeconds = 0.0f;
    float prevSpeed = 1.0f;
    bool prevLooping = true;
    bool hasFrozenFromPose = false;
    std::vector<atlantis::asset_system::JointPoseTrs> frozenFromPose;
    bool hasFrozenFromNode = false;
    atlantis::asset_system::NodePoseSample frozenFromNode{};
    float blendElapsed = 0.0f;
    float blendDuration = 0.0f;
    // Spec 0279 A4 R1: C#-clocked multi-clip pose submission (skipped by native stepAnimations).
    bool poseDriven = false;
    bool forceDynamicPath = false;
    std::uint32_t poseSampleCount = 0;
    std::array<AnimationPoseSample, kMaxAnimationPoseSamples> poseSamples{};
    // Spec 0282 A5 R1: single masked Override overlay layer.
    std::uint32_t overlaySampleCount = 0;
    std::uint32_t overlayMaskId = 0;
    float overlayWeight = 0.0f;
    std::array<AnimationPoseSample, kMaxOverlayPoseSamples> overlaySamples{};
    // Spec 0311 R1: per-driver pose version invalidating only this driver's cached pre-IBM globals.
    std::uint64_t poseVersion = 1;
  };

  struct SocketEntry {
    std::string name;
    std::uint32_t jointIndex = 0;
    atlantis::asset_system::JointPoseTrs localOffset{};
  };

  struct SocketAttachment {
    atlantis::world::ecs::EntityId hostEntity{};
    std::string socketName;
  };

  struct SocketSyncEntry {
    atlantis::world::ecs::EntityId attachedEntity{};
    atlantis::world::ecs::EntityId hostEntity{};
    std::uint32_t socketIndex = 0;
  };

  [[nodiscard]] MeshAnimationResource* mutableResourceForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
      atlantis::world::ecs::EntityId* outEntity = nullptr,
      atlantis::asset_system::AssetId* outMeshAsset = nullptr) noexcept;

  [[nodiscard]] const MeshAnimationResource* resourceForEntity(
      const atlantis::world::BakedScene& scene, const atlantis::asset_system::EntityGuid& entityGuid,
      std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
      atlantis::world::ecs::EntityId* outEntity = nullptr,
      atlantis::asset_system::AssetId* outMeshAsset = nullptr) const noexcept;

  struct MeshAnimatorCounts {
    std::uint32_t playing = 0;
    std::uint32_t stopped = 0;
  };

  [[nodiscard]] static bool isCrowdCacheEligible(const EntityAnimator& anim, bool isCharacterRigRoot,
                                                 bool hasSockets) noexcept;
  [[nodiscard]] static bool shouldUseStaticCrowdCache(const MeshAnimationResource& res, const EntityAnimator& anim,
                                                      const MeshAnimatorCounts& counts, bool hasSockets = false) noexcept;
  struct PreviewOverride {
    atlantis::world::ecs::EntityId entity{};
    atlantis::asset_system::AssetId meshAsset = 0;
    std::uint32_t clipIndex = 0;
    float absoluteTimeSeconds = 0.0f;
    bool looping = false;
    bool bindPose = false;
    bool hasSkinBuffer = false;
    std::uint32_t resolvedJointBase = 0;
    std::uint32_t prevResolvedJointBase = 0;
    bool hasPrevResolvedJointBase = false;
    std::uint64_t sessionId = 0;
    std::uint64_t documentRevision = 0;
    std::uint64_t requestSeq = 0;
    std::uint64_t poseVersion = 1;
    std::optional<atlantis::world::Transform> savedRigidTransform{};
  };

  // Spec 0311 R1 / ADR 0345 D1: unified driver-keyed pre-IBM global joint matrix cache shared by sockets and GPU skinning.
  struct CachedDriverPose {
    std::vector<std::array<float, 16>> globals;
    atlantis::asset_system::AssetId meshAsset = 0;
    std::uint64_t skeletonLayoutVersion = 0;
    std::uint64_t driverPoseVersion = 0;
    std::uint64_t globalInvalidationGen = 0;
    std::uint64_t previewSessionId = 0;
    std::uint64_t previewRevision = 0;
    std::uint64_t previewRequestSeq = 0;
    bool isPreview = false;
    bool valid = false;
  };

  void resetFrameCountersIfNextFrame() noexcept {
    if (paletteCompletedSinceReset_ && !frameStatsExplicitlyStarted_) {
      framePoseEvaluations_ = 0;
      framePoseCacheHits_ = 0;
      paletteCompletedSinceReset_ = false;
    }
  }
  void markGlobalPoseDirty() noexcept {
    paletteDirty_ = true;
    ++globalPoseInvalidationGen_;
  }
  void markPaletteDirtyOnly() noexcept { paletteDirty_ = true; }
  [[nodiscard]] bool isDrivenRigPart(atlantis::world::ecs::EntityId entity,
                                     atlantis::world::ecs::EntityId* outRoot = nullptr) const noexcept {
    const auto it = partToRigRoot_.find(entity);
    if (it == partToRigRoot_.end() || it->second == entity) return false;
    if (outRoot != nullptr) *outRoot = it->second;
    return true;
  }
  [[nodiscard]] const std::vector<std::array<float, 16>>* ensureDriverGlobals(
      atlantis::world::ecs::EntityId driverEntity, atlantis::asset_system::AssetId driverMeshAsset,
      const MeshAnimationResource& driverRes, const EntityAnimator* driverAnim,
      const PreviewOverride* driverPreview);
  [[nodiscard]] std::optional<AnimationSocketPose> evaluateSocketWorldPoseEntry(
      const atlantis::world::BakedScene& scene, atlantis::world::ecs::EntityId entity,
      const SocketEntry& socket);
  void rebuildSocketSyncOrder();
  [[nodiscard]] bool ensureMeshSkinBuffer(MeshAnimationResource& res, atlantis::rhi::Device& device);
  void compactStaticPalette();
  void bakeCrowdClipCache(MeshAnimationResource& res);
  void captureBlendSource(const MeshAnimationResource& res, EntityAnimator& anim, float blendDurationSeconds);
  void sampleCurrentSkinnedPose(const MeshAnimationResource& res, const EntityAnimator& anim,
                                std::vector<atlantis::asset_system::JointPoseTrs>& outPose);
  [[nodiscard]] bool sampleCurrentRigidPose(const MeshAnimationResource& res, const EntityAnimator& anim,
                                            atlantis::asset_system::NodePoseSample& outNode);
  [[nodiscard]] std::array<float, 16> composeRigidWorldMatrix(
      const atlantis::world::BakedScene& scene, atlantis::world::ecs::EntityId entity,
      const atlantis::world::Transform& localTransform) const noexcept;
  void syncRigidParentTransforms(atlantis::world::BakedScene& scene);
  void evaluateRigidAnimator(atlantis::world::BakedScene& scene, const MeshAnimationResource& res,
                             const EntityAnimator& anim);
  [[nodiscard]] bool playAnimationAtClipIndex(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                              atlantis::world::ecs::EntityId entity,
                                              atlantis::asset_system::AssetId meshAsset,
                                              MeshAnimationResource& res, std::uint32_t clipIndex,
                                              bool loop, float speed, float blendDurationSeconds);
  [[nodiscard]] bool ensureRigSkinBuffers(const CharacterRig& rig, atlantis::rhi::Device& device);

  std::unordered_map<atlantis::asset_system::AssetId, MeshAnimationResource> meshResources_;
  std::unordered_map<atlantis::world::ecs::EntityId, EntityAnimator, EntityIdHash> animators_;
  std::unordered_map<atlantis::world::ecs::EntityId, PreviewOverride, EntityIdHash> previewOverrides_;
  std::unordered_map<atlantis::world::ecs::EntityId, CharacterRig, EntityIdHash> characterRigs_;
  std::unordered_map<atlantis::world::ecs::EntityId, atlantis::world::ecs::EntityId, EntityIdHash> parentEntities_;
  std::unordered_map<atlantis::world::ecs::EntityId, atlantis::world::ecs::EntityId, EntityIdHash> partToRigRoot_;
  std::unordered_map<atlantis::world::ecs::EntityId, PartSkinBindingEntry, EntityIdHash> partSkinBindings_;
  std::unordered_map<std::uint32_t, std::vector<float>> boneMasks_;
  std::unordered_map<atlantis::world::ecs::EntityId, std::vector<SocketEntry>, EntityIdHash> entitySockets_;
  std::unordered_map<atlantis::world::ecs::EntityId, CachedDriverPose, EntityIdHash> driverPoseCache_;
  std::unordered_map<atlantis::world::ecs::EntityId, SocketAttachment, EntityIdHash> socketAttachments_;
  std::vector<SocketSyncEntry> socketSyncOrder_;
  bool socketSyncOrderDirty_ = false;
  std::uint32_t socketOrderRebuildCount_ = 0;
  std::unordered_map<atlantis::asset_system::AssetId, MeshAnimatorCounts> scratchMeshCounts_;

  std::vector<SkinMatrix3x4> staticPaletteHost_;
  bool staticPaletteDirty_ = false;
  bool staticPaletteNeedsCompaction_ = false;
  bool paletteDirty_ = false;
  bool frameStatsExplicitlyStarted_ = false;
  bool paletteCompletedSinceReset_ = false;
  std::uint64_t nextSkeletonLayoutVersion_ = 1;
  std::uint64_t nextPreviewPoseVersion_ = 1;
  std::uint64_t globalPoseInvalidationGen_ = 1;
  std::uint64_t partBindingGeneration_ = 1;
  std::uint64_t crowdBakeCount_ = 0;
  std::uint32_t lastActiveRootCount_ = 0;
  std::uint32_t lastCrowdCachedEntityCount_ = 0;
  std::uint32_t framePoseEvaluations_ = 0;
  std::uint32_t framePoseCacheHits_ = 0;
  std::uint64_t totalPoseEvaluations_ = 0;
  std::uint64_t totalPoseCacheHits_ = 0;
  std::uint32_t lastSharedPalettePartCount_ = 0;
  std::unique_ptr<atlantis::rhi::Buffer> jointPaletteBuffer_;
  std::uint32_t jointPaletteCapacityJoints_ = 0;
  // Spec 0332 / ADR 0366: dual-half dynamic ping-pong inside jointPaletteBuffer_ for previous-frame skin matrices.
  std::uint32_t dynamicHalfCapacityJoints_ = 0;
  std::uint32_t dynamicHalfIndex_ = 0;
  bool prevPaletteOffsetsSynced_ = true;

  // Reusable zero-allocation scratch buffers for pose evaluation.
  std::vector<atlantis::asset_system::JointPoseTrs> scratchPose_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchPrevPose_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchBlendedPose_;
  std::array<std::vector<atlantis::asset_system::JointPoseTrs>, kMaxAnimationPoseSamples> scratchMultiPoses_;
  std::array<std::vector<atlantis::asset_system::JointPoseTrs>, kMaxOverlayPoseSamples> scratchOverlayPoses_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchOverlayBlended_;
  std::vector<atlantis::asset_system::JointPoseTrs> scratchLayerBase_;
  std::vector<std::array<float, 16>> scratchGlobals_;
  std::vector<std::array<float, 16>> scratchSkinMatrices_;
  std::vector<atlantis::asset_system::NodePoseSample> scratchNodeSamples_;
  std::vector<atlantis::asset_system::NodePoseSample> scratchPrevNodeSamples_;
  std::unordered_map<atlantis::world::ecs::EntityId, std::uint8_t, EntityIdHash> scratchSocketSyncState_;
};

}  // namespace atlantis::runtime
