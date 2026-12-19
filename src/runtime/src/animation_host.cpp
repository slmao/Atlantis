#include <atlantis/runtime/animation_host.h>

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/log.h>
#include <atlantis/world/ecs/world_components.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>

namespace atlantis::runtime {

namespace {

namespace fs = std::filesystem;
using namespace atlantis::asset_system;

[[nodiscard]] std::optional<std::vector<std::byte>> readBinaryFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  if (!in.is_open()) return std::nullopt;
  in.seekg(0, std::ios::end);
  const std::streamoff size = in.tellg();
  if (size <= 0) return std::nullopt;
  in.seekg(0, std::ios::beg);
  std::vector<std::byte> bytes(static_cast<std::size_t>(size));
  if (!in.read(reinterpret_cast<char*>(bytes.data()), size)) return std::nullopt;
  return bytes;
}

[[nodiscard]] std::array<float, 16> composeWorldMatrixColumnMajor(const atlantis::world::Transform& t) noexcept {
  const float cx = std::cos(t.localEulerAnglesRadians.x), sx = std::sin(t.localEulerAnglesRadians.x);
  const float cy = std::cos(t.localEulerAnglesRadians.y), sy = std::sin(t.localEulerAnglesRadians.y);
  const float cz = std::cos(t.localEulerAnglesRadians.z), sz = std::sin(t.localEulerAnglesRadians.z);
  const float r00 = cy * cz + sy * sx * sz;
  const float r01 = -cy * sz + sy * sx * cz;
  const float r02 = sy * cx;
  const float r10 = cx * sz;
  const float r11 = cx * cz;
  const float r12 = -sx;
  const float r20 = -sy * cz + cy * sx * sz;
  const float r21 = sy * sz + cy * sx * cz;
  const float r22 = cy * cx;
  return {
      r00 * t.localScale.x, r10 * t.localScale.x, r20 * t.localScale.x, 0.0f,
      r01 * t.localScale.y, r11 * t.localScale.y, r21 * t.localScale.y, 0.0f,
      r02 * t.localScale.z, r12 * t.localScale.z, r22 * t.localScale.z, 0.0f,
      t.localPosition.x, t.localPosition.y, t.localPosition.z, 1.0f,
  };
}

}  // namespace

void AnimationHost::clear() noexcept {
  animators_.clear();
  skinnedInstances_.clear();
  meshResources_.clear();
}

void AnimationHost::removeEntity(atlantis::world::ecs::EntityId entity) noexcept {
  animators_.erase(entity);
  skinnedInstances_.erase(entity);
}

void AnimationHost::registerMeshResource(AssetId meshAsset, std::optional<SkinAssetData> skin,
                                         std::optional<StaticMeshAssetData> bindPoseMesh, AnimationClipSet clips) {
  if (!skin.has_value() && clips.clips.empty()) return;
  MeshAnimationResource res;
  res.skin = std::move(skin);
  res.bindPoseMesh = std::move(bindPoseMesh);
  res.clips = std::move(clips);
  meshResources_.insert_or_assign(meshAsset, std::move(res));
}

void AnimationHost::unregisterMeshResource(AssetId meshAsset) noexcept {
  meshResources_.erase(meshAsset);
}

void AnimationHost::loadForScene(
    const std::string& assetCatalogPath,
    const std::unordered_map<AssetId, atlantis::renderer::Mesh>& loadedMeshes) {
  clear();
  if (assetCatalogPath.empty() || loadedMeshes.empty()) return;

  std::ifstream catalogIn(assetCatalogPath, std::ios::binary);
  if (!catalogIn.is_open()) return;
  const std::string catalogText((std::istreambuf_iterator<char>(catalogIn)), std::istreambuf_iterator<char>());
  const auto parsed = parseAssetCatalogRecords(catalogText);
  if (parsed.isErr()) return;

  const fs::path catalogDir = fs::path(assetCatalogPath).parent_path();
  std::error_code ec;
  for (const AssetCatalogRecord& rec : parsed.value()) {
    if (rec.type != CatalogAssetType::Mesh || !loadedMeshes.contains(rec.assetId)) continue;
    fs::path meshPath(rec.artifact);
    if (meshPath.is_relative()) meshPath = catalogDir / meshPath;
    fs::path metaPath(rec.metadata);
    if (metaPath.is_relative()) metaPath = catalogDir / metaPath;

    const fs::path skinPath = fs::path(meshPath.string() + ".askin");
    const fs::path animPath = fs::path(meshPath.string() + ".aanim");
    const bool hasSkin = fs::is_regular_file(skinPath, ec);
    const bool hasAnim = fs::is_regular_file(animPath, ec);
    if (!hasSkin && !hasAnim) continue;

    MeshAnimationResource res;
    if (hasSkin) {
      if (const auto bytes = readBinaryFile(skinPath)) {
        auto decodedSkin = decodeSkinArtifact(*bytes);
        if (decodedSkin.isOk()) {
          auto bindMesh = loadStaticMeshAsset(meshPath.string(), metaPath.string());
          if (bindMesh.isOk() && bindMesh.value().vertexCount() == decodedSkin.value().vertices.size()) {
            res.skin = std::move(decodedSkin.value());
            res.bindPoseMesh = std::move(bindMesh.value());
          } else {
            ATLANTIS_LOG_WARN("AnimationHost: failed loading bind-pose mesh for {}", skinPath.string());
          }
        } else {
          ATLANTIS_LOG_WARN("AnimationHost: invalid .askin {}: {}", skinPath.string(), toString(decodedSkin.error()));
        }
      }
    }
    if (hasAnim) {
      if (const auto bytes = readBinaryFile(animPath)) {
        auto decodedAnim = decodeAnimationArtifact(*bytes);
        if (decodedAnim.isOk()) {
          res.clips = std::move(decodedAnim.value());
        } else {
          ATLANTIS_LOG_WARN("AnimationHost: invalid .aanim {}: {}", animPath.string(), toString(decodedAnim.error()));
        }
      }
    }
    if (res.skin.has_value() || !res.clips.clips.empty()) {
      meshResources_.emplace(rec.assetId, std::move(res));
    }
  }
}

const AnimationHost::MeshAnimationResource* AnimationHost::resourceForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
    atlantis::world::ecs::EntityId* outEntity, AssetId* outMeshAsset) const noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value() || !scene.world.isValid(*entityOpt)) return nullptr;
  const auto rend = scene.world.get<atlantis::world::Renderable>(*entityOpt);
  if (rend.isErr()) return nullptr;
  const auto it = meshResources_.find(rend.value().meshAsset);
  if (it == meshResources_.end()) return nullptr;
  if (outEntity != nullptr) *outEntity = *entityOpt;
  if (outMeshAsset != nullptr) *outMeshAsset = rend.value().meshAsset;
  return &it->second;
}

std::uint32_t AnimationHost::clipCountForEntity(const atlantis::world::BakedScene& scene,
                                                const EntityGuid& entityGuid,
                                                std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const noexcept {
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity);
  return res != nullptr ? static_cast<std::uint32_t>(res->clips.clips.size()) : 0u;
}

std::optional<RuntimeAnimationClipInfo> AnimationHost::clipInfoForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid, std::uint32_t clipIndex,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const {
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity);
  if (res == nullptr || clipIndex >= res->clips.clips.size()) return std::nullopt;
  const AnimationClip& clip = res->clips.clips[clipIndex];
  RuntimeAnimationClipInfo info;
  info.name = clip.name;
  info.durationSeconds = clip.durationSeconds;
  info.isSkinned = res->skin.has_value();
  info.jointCount = res->skin.has_value() ? static_cast<std::uint32_t>(res->skin->joints.size()) : 0u;
  return info;
}

bool AnimationHost::playAnimation(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                  const atlantis::rhi::VertexInputLayout& vertexLayout,
                                  const EntityGuid& entityGuid, std::string_view clipName,
                                  bool loop, float speed, float blendDurationSeconds,
                                  std::optional<atlantis::world::ecs::EntityId> resolvedEntity) {
  if (!std::isfinite(speed) || !std::isfinite(blendDurationSeconds) || blendDurationSeconds < 0.0f) return false;
  atlantis::world::ecs::EntityId entity{};
  AssetId meshAsset = 0;
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity, &entity, &meshAsset);
  if (res == nullptr || res->clips.clips.empty()) return false;

  std::optional<std::uint32_t> clipIndex;
  for (std::uint32_t i = 0; i < res->clips.clips.size(); ++i) {
    if (res->clips.clips[i].name == clipName) {
      clipIndex = i;
      break;
    }
  }
  if (!clipIndex.has_value()) return false;

  // Lazily allocate a per-entity host-coherent 60B Mesh for skinned entities (Spec 0211 R3).
  if (res->skin.has_value() && res->bindPoseMesh.has_value() && !skinnedInstances_.contains(entity)) {
    const StaticMeshAssetData& bind = *res->bindPoseMesh;
    auto created = (bind.indexType() == MeshIndexType::Uint32)
                       ? atlantis::renderer::createMesh(device, vertexLayout, bind.vertexBytes().data(),
                                                        bind.vertexBytes().size(), bind.indices32().data(),
                                                        bind.indexCount(), "skinned_mesh")
                       : atlantis::renderer::createMesh(device, vertexLayout, bind.vertexBytes().data(),
                                                        bind.vertexBytes().size(), bind.indices().data(),
                                                        bind.indexCount(), "skinned_mesh");
    if (created.isErr()) return false;
    skinnedInstances_.emplace(entity, SkinnedMeshInstance{meshAsset, std::move(created.value())});
  }

  EntityAnimator& anim = animators_[entity];
  if (anim.playing && anim.meshAsset == meshAsset && blendDurationSeconds > 0.0f) {
    anim.hasPrevClip = true;
    anim.prevClipIndex = anim.clipIndex;
    anim.prevTimeSeconds = anim.timeSeconds;
    anim.prevLooping = anim.looping;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = blendDurationSeconds;
  } else {
    anim.hasPrevClip = false;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = 0.0f;
  }
  anim.entity = entity;
  anim.meshAsset = meshAsset;
  anim.clipIndex = *clipIndex;
  anim.timeSeconds = 0.0f;
  anim.speed = speed;
  anim.looping = loop;
  anim.playing = true;

  evaluateAnimator(scene, anim);
  return true;
}

bool AnimationHost::stopAnimation(const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
                                  std::optional<atlantis::world::ecs::EntityId> resolvedEntity) noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value()) return false;
  const auto it = animators_.find(*entityOpt);
  if (it == animators_.end()) return false;
  it->second.playing = false;
  it->second.hasPrevClip = false;
  return true;
}

void AnimationHost::stepAnimations(atlantis::world::BakedScene& scene, float deltaSeconds) {
  if (animators_.empty() || !std::isfinite(deltaSeconds) || deltaSeconds < 0.0f) return;
  for (auto& [key, anim] : animators_) {
    if (!anim.playing || !scene.world.isValid(anim.entity)) continue;
    const auto resIt = meshResources_.find(anim.meshAsset);
    if (resIt == meshResources_.end() || anim.clipIndex >= resIt->second.clips.clips.size()) continue;
    const AnimationClip& clip = resIt->second.clips.clips[anim.clipIndex];
    anim.timeSeconds += deltaSeconds * anim.speed;
    if (anim.looping && clip.durationSeconds > 0.0f) {
      anim.timeSeconds = wrapAnimationTime(anim.timeSeconds, clip.durationSeconds, true);
    } else if (!anim.looping && anim.timeSeconds >= clip.durationSeconds) {
      anim.timeSeconds = clip.durationSeconds;
      anim.playing = false;
    }
    if (anim.hasPrevClip) {
      anim.prevTimeSeconds += deltaSeconds * anim.speed;
      anim.blendElapsed += deltaSeconds;
      if (anim.blendElapsed >= anim.blendDuration) anim.hasPrevClip = false;
    }
    evaluateAnimator(scene, anim);
  }
}

void AnimationHost::evaluateAnimator(atlantis::world::BakedScene& scene, EntityAnimator& anim) {
  const auto resIt = meshResources_.find(anim.meshAsset);
  if (resIt == meshResources_.end() || anim.clipIndex >= resIt->second.clips.clips.size()) return;
  const MeshAnimationResource& res = resIt->second;
  const AnimationClip& clip = res.clips.clips[anim.clipIndex];

  if (res.skin.has_value() && res.bindPoseMesh.has_value()) {
    const auto instIt = skinnedInstances_.find(anim.entity);
    if (instIt != skinnedInstances_.end()) {
      initializeBindPose(*res.skin, scratchPose_);
      sampleSkinClip(clip, anim.timeSeconds, anim.looping, scratchPose_);
      std::span<const JointPoseTrs> finalPose = scratchPose_;
      if (anim.hasPrevClip && anim.blendDuration > 0.0f && anim.prevClipIndex < res.clips.clips.size()) {
        initializeBindPose(*res.skin, scratchPrevPose_);
        sampleSkinClip(res.clips.clips[anim.prevClipIndex], anim.prevTimeSeconds, anim.prevLooping, scratchPrevPose_);
        const float alpha = std::clamp(anim.blendElapsed / anim.blendDuration, 0.0f, 1.0f);
        blendSkinPoses(scratchPrevPose_, scratchPose_, alpha, scratchBlendedPose_);
        finalPose = scratchBlendedPose_;
      }
      computeSkinMatrices(*res.skin, finalPose, scratchGlobals_, scratchSkinMatrices_);
      void* mapped = instIt->second.mesh.vertexBuffer().mappedData();
      const std::size_t sizeBytes = res.bindPoseMesh->vertexBytes().size();
      if (mapped != nullptr && instIt->second.mesh.vertexBuffer().sizeBytes() >= sizeBytes) {
        (void)evaluateLinearBlendSkinning(res.bindPoseMesh->vertexBytes(), *res.skin, scratchSkinMatrices_,
                                          std::span<std::byte>(static_cast<std::byte*>(mapped), sizeBytes));
      }
    }
    return;
  }

  sampleSceneNodeClip(clip, anim.timeSeconds, anim.looping, scratchNodeSamples_);
  if (!scratchNodeSamples_.empty()) {
    NodePoseSample sample = scratchNodeSamples_.front();
    if (anim.hasPrevClip && anim.blendDuration > 0.0f && anim.prevClipIndex < res.clips.clips.size()) {
      sampleSceneNodeClip(res.clips.clips[anim.prevClipIndex], anim.prevTimeSeconds, anim.prevLooping,
                          scratchPrevNodeSamples_);
      if (!scratchPrevNodeSamples_.empty()) {
        const float alpha = std::clamp(anim.blendElapsed / anim.blendDuration, 0.0f, 1.0f);
        const JointPoseTrs fromArr[1] = {scratchPrevNodeSamples_.front().trs};
        const JointPoseTrs toArr[1] = {sample.trs};
        blendSkinPoses(fromArr, toArr, alpha, scratchBlendedPose_);
        if (!scratchBlendedPose_.empty()) sample.trs = scratchBlendedPose_[0];
      }
    }
    if (auto cur = scene.world.get<atlantis::world::Transform>(anim.entity); cur.isOk()) {
      atlantis::world::Transform t = cur.value();
      if (sample.hasTranslation) {
        t.localPosition = {sample.trs.translation[0], sample.trs.translation[1], sample.trs.translation[2]};
      }
      if (sample.hasRotation) {
        const auto e = quaternionToEulerYxz(sample.trs.rotation);
        t.localEulerAnglesRadians = {e[0], e[1], e[2]};
      }
      if (sample.hasScale) {
        t.localScale = {sample.trs.scale[0], sample.trs.scale[1], sample.trs.scale[2]};
      }
      (void)scene.world.set<atlantis::world::Transform>(anim.entity, t);
      (void)scene.world.set<atlantis::world::WorldMatrix>(
          anim.entity, atlantis::world::toWorldMatrix(composeWorldMatrixColumnMajor(t)));
    }
  }
}

std::optional<RuntimeAnimationState> AnimationHost::animationStateForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value()) return std::nullopt;
  const auto it = animators_.find(*entityOpt);
  if (it == animators_.end()) return std::nullopt;
  const EntityAnimator& anim = it->second;
  float duration = 0.0f;
  if (const auto resIt = meshResources_.find(anim.meshAsset);
      resIt != meshResources_.end() && anim.clipIndex < resIt->second.clips.clips.size()) {
    duration = resIt->second.clips.clips[anim.clipIndex].durationSeconds;
  }
  return RuntimeAnimationState{
      .playing = anim.playing,
      .looping = anim.looping,
      .clipIndex = anim.clipIndex,
      .timeSeconds = anim.timeSeconds,
      .durationSeconds = duration,
      .speed = anim.speed,
  };
}

}  // namespace atlantis::runtime
