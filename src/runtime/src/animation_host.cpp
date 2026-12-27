#include <atlantis/runtime/animation_host.h>

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/mesh_artifact.h>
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

constexpr std::uint32_t kInitialJointPaletteCapacity = 2048U;
constexpr std::uint32_t kMaxCrowdFramesPerClip = 3600U;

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

[[nodiscard]] SkinMatrix3x4 packSkinMatrix3x4(const std::array<float, 16>& colMajor) noexcept {
  return SkinMatrix3x4{
      .row0 = {colMajor[0], colMajor[4], colMajor[8], colMajor[12]},
      .row1 = {colMajor[1], colMajor[5], colMajor[9], colMajor[13]},
      .row2 = {colMajor[2], colMajor[6], colMajor[10], colMajor[14]},
  };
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

[[nodiscard]] std::array<float, 16> mulMat4ColMajor(const std::array<float, 16>& a,
                                                    const std::array<float, 16>& b) noexcept {
  std::array<float, 16> r{};
  for (int col = 0; col < 4; ++col) {
    for (int row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (int k = 0; k < 4; ++k) {
        sum += a[static_cast<std::size_t>(k * 4 + row)] * b[static_cast<std::size_t>(col * 4 + k)];
      }
      r[static_cast<std::size_t>(col * 4 + row)] = sum;
    }
  }
  return r;
}

void writeSkinPaletteFromGlobals(const SkinAssetData& skin, std::span<const std::array<float, 16>> globals,
                                 SkinMatrix3x4* outJoints) noexcept {
  const std::size_t n = std::min(skin.joints.size(), globals.size());
  for (std::size_t j = 0; j < n; ++j) {
    outJoints[j] = packSkinMatrix3x4(mulMat4ColMajor(globals[j], skin.joints[j].inverseBindMatrix));
  }
}

}  // namespace

const std::vector<std::array<float, 16>>* AnimationHost::ensureDriverGlobals(
    atlantis::world::ecs::EntityId driverEntity, AssetId driverMeshAsset, const MeshAnimationResource& driverRes,
    const EntityAnimator* driverAnim, const PreviewOverride* driverPreview) {
  if (!driverRes.skin.has_value()) return nullptr;
  const std::uint64_t expectedPoseVer =
      (driverPreview != nullptr) ? driverPreview->poseVersion
                                 : ((driverAnim != nullptr) ? driverAnim->poseVersion : 0U);
  const bool wantPreview = (driverPreview != nullptr);

  if (const auto it = driverPoseCache_.find(driverEntity); it != driverPoseCache_.end()) {
    const CachedDriverPose& c = it->second;
    const bool previewMatch = (c.isPreview == wantPreview) &&
                              (!wantPreview ||
                               (c.previewSessionId == driverPreview->sessionId &&
                                c.previewRevision == driverPreview->documentRevision &&
                                c.previewRequestSeq == driverPreview->requestSeq));
    if (c.valid && c.meshAsset == driverMeshAsset &&
        c.skeletonLayoutVersion == driverRes.skeletonLayoutVersion &&
        c.driverPoseVersion == expectedPoseVer &&
        c.globalInvalidationGen == globalPoseInvalidationGen_ &&
        c.globals.size() == driverRes.skin->joints.size() && previewMatch) {
      ++framePoseCacheHits_;
      ++totalPoseCacheHits_;
      return &c.globals;
    }
  }

  if (driverPreview != nullptr) {
    initializeBindPose(*driverRes.skin, scratchBlendedPose_);
    if (!driverPreview->bindPose && driverPreview->clipIndex < driverRes.clips.clips.size()) {
      sampleSkinClip(driverRes.clips.clips[driverPreview->clipIndex], driverPreview->absoluteTimeSeconds,
                     driverPreview->looping, scratchBlendedPose_);
    }
  } else if (driverAnim != nullptr) {
    sampleCurrentSkinnedPose(driverRes, *driverAnim, scratchBlendedPose_);
  } else {
    initializeBindPose(*driverRes.skin, scratchBlendedPose_);
  }

  CachedDriverPose& entry = driverPoseCache_[driverEntity];
  computeSkinMatrices(*driverRes.skin, scratchBlendedPose_, entry.globals, scratchSkinMatrices_);
  entry.meshAsset = driverMeshAsset;
  entry.skeletonLayoutVersion = driverRes.skeletonLayoutVersion;
  entry.driverPoseVersion = expectedPoseVer;
  entry.globalInvalidationGen = globalPoseInvalidationGen_;
  entry.isPreview = wantPreview;
  entry.previewSessionId = wantPreview ? driverPreview->sessionId : 0U;
  entry.previewRevision = wantPreview ? driverPreview->documentRevision : 0U;
  entry.previewRequestSeq = wantPreview ? driverPreview->requestSeq : 0U;
  entry.valid = true;

  ++framePoseEvaluations_;
  ++totalPoseEvaluations_;
  return &entry.globals;
}

void AnimationHost::invalidatePoseCache(atlantis::world::ecs::EntityId entity) noexcept {
  atlantis::world::ecs::EntityId driver = entity;
  if (const auto partIt = partToRigRoot_.find(entity); partIt != partToRigRoot_.end()) {
    driver = partIt->second;
  }
  if (auto anIt = animators_.find(driver); anIt != animators_.end()) ++anIt->second.poseVersion;
  if (auto pvIt = previewOverrides_.find(driver); pvIt != previewOverrides_.end()) {
    pvIt->second.poseVersion = ++nextPreviewPoseVersion_;
  }
  if (auto cIt = driverPoseCache_.find(driver); cIt != driverPoseCache_.end()) cIt->second.valid = false;
  markPaletteDirtyOnly();
}

void AnimationHost::beginFrameStats() noexcept {
  framePoseEvaluations_ = 0;
  framePoseCacheHits_ = 0;
  frameStatsExplicitlyStarted_ = true;
  paletteCompletedSinceReset_ = false;
}

AnimationHostStats AnimationHost::stats() const noexcept {
  std::uint32_t regSockets = 0;
  for (const auto& [_, list] : entitySockets_) {
    regSockets += static_cast<std::uint32_t>(list.size());
  }
  return AnimationHostStats{
      .activeRoots = lastActiveRootCount_,
      .crowdCachedEntities = lastCrowdCachedEntityCount_,
      .sharedPaletteParts = lastSharedPalettePartCount_,
      .framePoseEvaluations = framePoseEvaluations_,
      .framePoseCacheHits = framePoseCacheHits_,
      .registeredSockets = regSockets,
      .activeSocketAttachments = static_cast<std::uint32_t>(socketAttachments_.size()),
      .socketOrderRebuilds = socketOrderRebuildCount_,
      .crowdBakeCount = crowdBakeCount_,
      .totalPoseEvaluations = totalPoseEvaluations_,
      .totalPoseCacheHits = totalPoseCacheHits_,
      .paletteCapacityBytes = static_cast<std::uint64_t>(jointPaletteCapacityJoints_) * sizeof(SkinMatrix3x4),
  };
}

void AnimationHost::clear() noexcept {
  animators_.clear();
  previewOverrides_.clear();
  characterRigs_.clear();
  parentEntities_.clear();
  partToRigRoot_.clear();
  partSkinBindings_.clear();
  boneMasks_.clear();
  entitySockets_.clear();
  driverPoseCache_.clear();
  socketAttachments_.clear();
  socketSyncOrder_.clear();
  socketSyncOrderDirty_ = false;
  socketOrderRebuildCount_ = 0;
  scratchSocketSyncState_.clear();
  scratchMeshCounts_.clear();
  meshResources_.clear();
  staticPaletteHost_.clear();
  staticPaletteDirty_ = false;
  staticPaletteNeedsCompaction_ = false;
  paletteDirty_ = false;
  frameStatsExplicitlyStarted_ = false;
  paletteCompletedSinceReset_ = false;
  globalPoseInvalidationGen_ = 1;
  partBindingGeneration_ = 1;
  crowdBakeCount_ = 0;
  lastActiveRootCount_ = 0;
  lastCrowdCachedEntityCount_ = 0;
  framePoseEvaluations_ = 0;
  framePoseCacheHits_ = 0;
  totalPoseEvaluations_ = 0;
  totalPoseCacheHits_ = 0;
  lastSharedPalettePartCount_ = 0;
  jointPaletteBuffer_.reset();
  jointPaletteCapacityJoints_ = 0;
  dynamicHalfCapacityJoints_ = 0;
  dynamicHalfIndex_ = 0;
  prevPaletteOffsetsSynced_ = true;
}

void AnimationHost::removeEntity(atlantis::world::ecs::EntityId entity) noexcept {
  if (const auto partIt = partToRigRoot_.find(entity); partIt != partToRigRoot_.end()) {
    const atlantis::world::ecs::EntityId root = partIt->second;
    const auto rigIt = characterRigs_.find(root);
    if (rigIt != characterRigs_.end()) {
      std::erase_if(rigIt->second.parts, [entity](const CharacterRigPart& p) { return p.entity == entity; });
    }
    partToRigRoot_.erase(partIt);
    partSkinBindings_.erase(entity);
    invalidatePoseCache(root);
  }
  if (characterRigs_.contains(entity)) unbindCharacterRig(entity);
  parentEntities_.erase(entity);
  std::erase_if(parentEntities_, [entity](const auto& kv) { return kv.second == entity; });
  bool socketTopologyChanged = false;
  if (entitySockets_.erase(entity) > 0U) socketTopologyChanged = true;
  driverPoseCache_.erase(entity);
  if (socketAttachments_.erase(entity) > 0U) socketTopologyChanged = true;
  if (std::erase_if(socketAttachments_, [entity](const auto& kv) { return kv.second.hostEntity == entity; }) > 0U) {
    socketTopologyChanged = true;
  }
  if (socketTopologyChanged) socketSyncOrderDirty_ = true;
  if (previewOverrides_.erase(entity) > 0U) {
    markPaletteDirtyOnly();
  }
  if (animators_.erase(entity) > 0U) {
    markPaletteDirtyOnly();
  }
}

void AnimationHost::registerMeshResource(AssetId meshAsset, std::optional<SkinAssetData> skin,
                                         std::optional<StaticMeshAssetData> bindPoseMesh, AnimationClipSet clips) {
  static_cast<void>(bindPoseMesh);
  if (!skin.has_value() && clips.clips.empty()) return;
  if (const auto existing = meshResources_.find(meshAsset);
      existing != meshResources_.end() && existing->second.crowdCache.baked) {
    staticPaletteNeedsCompaction_ = true;
    paletteDirty_ = true;
  }
  MeshAnimationResource res;
  res.skin = std::move(skin);
  res.clips = std::move(clips);
  res.skeletonLayoutVersion = ++nextSkeletonLayoutVersion_;
  meshResources_.insert_or_assign(meshAsset, std::move(res));
  markPaletteDirtyOnly();
}

void AnimationHost::registerClipIds(AssetId meshAsset, std::vector<std::string> clipIds) {
  if (auto it = meshResources_.find(meshAsset); it != meshResources_.end()) {
    it->second.clipIds = std::move(clipIds);
  }
}

void AnimationHost::registerClipIdentities(AssetId meshAsset, std::vector<std::string> clipIds,
                                           std::vector<std::string> clipSourceGuids) {
  if (auto it = meshResources_.find(meshAsset); it != meshResources_.end()) {
    it->second.clipIds = std::move(clipIds);
    it->second.clipSourceGuids = std::move(clipSourceGuids);
  }
}

void AnimationHost::unregisterMeshResource(AssetId meshAsset) noexcept {
  std::erase_if(animators_, [meshAsset](const auto& kv) { return kv.second.meshAsset == meshAsset; });
  std::erase_if(previewOverrides_, [meshAsset](const auto& kv) { return kv.second.meshAsset == meshAsset; });
  for (auto it = characterRigs_.begin(); it != characterRigs_.end();) {
    if (it->second.primaryMeshAsset == meshAsset) {
      for (const CharacterRigPart& p : it->second.parts) {
        partToRigRoot_.erase(p.entity);
        partSkinBindings_.erase(p.entity);
      }
      it = characterRigs_.erase(it);
    } else {
      std::erase_if(it->second.parts, [&](const CharacterRigPart& p) {
        if (p.meshAsset != meshAsset) return false;
        partToRigRoot_.erase(p.entity);
        partSkinBindings_.erase(p.entity);
        return true;
      });
      ++it;
    }
  }
  if (const auto it = meshResources_.find(meshAsset); it != meshResources_.end()) {
    if (it->second.crowdCache.baked) staticPaletteNeedsCompaction_ = true;
    meshResources_.erase(it);
  }
  scratchMeshCounts_.erase(meshAsset);
  markGlobalPoseDirty();
}

bool AnimationHost::bindCharacterRig(const atlantis::world::BakedScene& scene,
                                     atlantis::world::ecs::EntityId rootEntity,
                                     std::span<const atlantis::world::ecs::EntityId> partEntities) {
  if (!scene.world.isValid(rootEntity) || partEntities.empty()) return false;
  unbindCharacterRig(rootEntity);

  CharacterRig rig;
  rig.rootEntity = rootEntity;
  const SkinAssetData* primarySkin = nullptr;

  for (const auto partEntity : partEntities) {
    if (!scene.world.isValid(partEntity)) continue;
    // Enforce single deterministic owning rig root per skinned part (N02).
    if (partToRigRoot_.contains(partEntity)) {
      ATLANTIS_LOG_WARN("AnimationHost: refusing to bind part already owned by another character rig");
      continue;
    }
    if (std::any_of(rig.parts.begin(), rig.parts.end(),
                    [partEntity](const CharacterRigPart& existing) { return existing.entity == partEntity; })) {
      continue;
    }
    const auto rend = scene.world.get<atlantis::world::Renderable>(partEntity);
    if (rend.isErr()) continue;
    const auto resIt = meshResources_.find(rend.value().meshAsset);
    if (resIt == meshResources_.end() || !resIt->second.skin.has_value()) continue;
    const SkinAssetData& partSkin = *resIt->second.skin;

    CharacterRigPart part;
    part.entity = partEntity;
    part.meshAsset = rend.value().meshAsset;
    if (primarySkin == nullptr) {
      primarySkin = &partSkin;
      rig.primaryMeshAsset = part.meshAsset;
      rig.primarySkeleton = buildSkeletonDescriptor("rig_primary", partSkin.joints);
      part.sharePrimaryPalette = true;
    } else if (areSkinsPaletteCompatible(*primarySkin, partSkin)) {
      part.sharePrimaryPalette = true;
    } else {
      const auto partSkel = buildSkeletonDescriptor("rig_part", partSkin.joints);
      const auto remap = computeSkeletonRemap(partSkel, rig.primarySkeleton);
      if (!remap.compatible) {
        ATLANTIS_LOG_WARN("AnimationHost: skipping incompatible rig part mesh {} ({})",
                          part.meshAsset, remap.diagnostics.empty() ? "skeleton mismatch" : remap.diagnostics.front().message);
        continue;
      }
      part.sharePrimaryPalette = false;
      part.partToPrimaryJoint = remap.sourceToTarget;
    }
    rig.parts.push_back(std::move(part));
  }

  if (rig.parts.empty()) return false;
  for (const CharacterRigPart& p : rig.parts) {
    partToRigRoot_[p.entity] = rootEntity;
    if (p.entity != rootEntity) {
      animators_.erase(p.entity);
      previewOverrides_.erase(p.entity);
    }
    driverPoseCache_.erase(p.entity);
  }
  driverPoseCache_.erase(rootEntity);
  characterRigs_.insert_or_assign(rootEntity, std::move(rig));
  markPaletteDirtyOnly();
  return true;
}

bool AnimationHost::addCharacterRigPart(const atlantis::world::BakedScene& scene,
                                        atlantis::world::ecs::EntityId rootEntity,
                                        atlantis::world::ecs::EntityId partEntity) {
  auto rigIt = characterRigs_.find(rootEntity);
  if (rigIt == characterRigs_.end() || !scene.world.isValid(partEntity)) return false;
  if (partToRigRoot_.contains(partEntity)) return false;
  const auto rend = scene.world.get<atlantis::world::Renderable>(partEntity);
  if (rend.isErr()) return false;
  const auto resIt = meshResources_.find(rend.value().meshAsset);
  const auto primaryResIt = meshResources_.find(rigIt->second.primaryMeshAsset);
  if (resIt == meshResources_.end() || !resIt->second.skin.has_value() ||
      primaryResIt == meshResources_.end() || !primaryResIt->second.skin.has_value()) {
    return false;
  }

  CharacterRigPart part;
  part.entity = partEntity;
  part.meshAsset = rend.value().meshAsset;
  if (areSkinsPaletteCompatible(*primaryResIt->second.skin, *resIt->second.skin)) {
    part.sharePrimaryPalette = true;
  } else {
    const auto partSkel = buildSkeletonDescriptor("rig_part", resIt->second.skin->joints);
    const auto remap = computeSkeletonRemap(partSkel, rigIt->second.primarySkeleton);
    if (!remap.compatible) return false;
    part.sharePrimaryPalette = false;
    part.partToPrimaryJoint = remap.sourceToTarget;
  }
  partToRigRoot_[partEntity] = rootEntity;
  if (partEntity != rootEntity) {
    animators_.erase(partEntity);
    previewOverrides_.erase(partEntity);
  }
  driverPoseCache_.erase(partEntity);
  driverPoseCache_.erase(rootEntity);
  rigIt->second.parts.push_back(std::move(part));
  markPaletteDirtyOnly();
  return true;
}

void AnimationHost::unbindCharacterRig(atlantis::world::ecs::EntityId rootEntity) noexcept {
  if (const auto it = characterRigs_.find(rootEntity); it != characterRigs_.end()) {
    for (const CharacterRigPart& p : it->second.parts) {
      partToRigRoot_.erase(p.entity);
      partSkinBindings_.erase(p.entity);
      driverPoseCache_.erase(p.entity);
    }
    driverPoseCache_.erase(rootEntity);
    characterRigs_.erase(it);
    markPaletteDirtyOnly();
  }
}

void AnimationHost::autoBindSceneCharacterRigs(const atlantis::world::BakedScene& scene,
                                               std::span<const SceneRigCandidate> candidates) {
  for (const SceneRigCandidate& c : candidates) {
    const auto rootOpt = scene.entities.find(c.rootGuid);
    if (!rootOpt.has_value() || !scene.world.isValid(*rootOpt)) continue;
    if (scene.world.get<atlantis::world::Renderable>(*rootOpt).isOk()) continue;
    std::vector<atlantis::world::ecs::EntityId> parts;
    parts.reserve(c.partGuids.size());
    for (const EntityGuid& pg : c.partGuids) {
      if (const auto pOpt = scene.entities.find(pg); pOpt.has_value()) parts.push_back(*pOpt);
    }
    if (!parts.empty()) (void)bindCharacterRig(scene, *rootOpt, parts);
  }
}

bool AnimationHost::hasSkinnedAnimators() const noexcept {
  for (const auto& [entity, anim] : animators_) {
    if (anim.hasSkinBuffer) return true;
  }
  for (const auto& [entity, pv] : previewOverrides_) {
    if (pv.hasSkinBuffer) return true;
  }
  return false;
}

std::size_t AnimationHost::crowdCachedMeshCount() const noexcept {
  std::size_t count = 0;
  for (const auto& [id, res] : meshResources_) {
    if (res.crowdCache.baked) ++count;
  }
  return count;
}

void AnimationHost::registerSceneHierarchy(const atlantis::world::BakedScene& scene,
                                           std::span<const SceneNodeParentLink> parentLinks) {
  parentEntities_.clear();
  parentEntities_.reserve(parentLinks.size());
  for (const SceneNodeParentLink& link : parentLinks) {
    const auto child = scene.entities.find(link.childGuid);
    const auto parent = scene.entities.find(link.parentGuid);
    if (!child.has_value() || !parent.has_value() || *child == *parent) continue;
    parentEntities_[*child] = *parent;
  }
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
  struct CachedAnimLib {
    fs::path path;
    std::string filename;
    std::string stem;
    AnimationLibraryManifest manifest;
  };
  std::unordered_map<std::string, std::vector<CachedAnimLib>> dirLibCache;

  auto getDirLibs = [&](const fs::path& dir) -> const std::vector<CachedAnimLib>& {
    const std::string dirKey = dir.lexically_normal().string();
    if (const auto it = dirLibCache.find(dirKey); it != dirLibCache.end()) return it->second;
    std::vector<fs::path> libPaths;
    if (fs::is_directory(dir, ec)) {
      for (const auto& entry : fs::directory_iterator(dir, ec)) {
        if (!entry.is_regular_file(ec)) continue;
        const std::string fname = entry.path().filename().string();
        if (fname.size() > 13 && fname.ends_with(".animlib.json")) libPaths.push_back(entry.path());
      }
    }
    std::sort(libPaths.begin(), libPaths.end(), [](const fs::path& a, const fs::path& b) {
      return a.filename().string() < b.filename().string();
    });
    std::vector<CachedAnimLib> libs;
    for (const fs::path& p : libPaths) {
      std::ifstream libIn(p, std::ios::binary);
      if (!libIn.is_open()) continue;
      const std::string txt((std::istreambuf_iterator<char>(libIn)), {});
      auto parsedLib = parseAnimationLibraryManifest(txt);
      if (parsedLib.isErr()) {
        ATLANTIS_LOG_WARN("AnimationHost: invalid .animlib.json {}", p.string());
        continue;
      }
      const std::string fname = p.filename().string();
      libs.push_back(CachedAnimLib{
          .path = p,
          .filename = fname,
          .stem = fname.substr(0, fname.size() - 13),
          .manifest = std::move(parsedLib.value()),
      });
    }
    return dirLibCache.emplace(dirKey, std::move(libs)).first->second;
  };

  auto meshStemOf = [](const fs::path& p) -> std::string {
    const std::string fn = p.filename().string();
    if (fn.size() > 6 && fn.ends_with(".amesh")) return fn.substr(0, fn.size() - 6);
    if (fn.size() > 5 && fn.ends_with(".mesh")) return fn.substr(0, fn.size() - 5);
    return p.stem().string();
  };

  for (const AssetCatalogRecord& rec : parsed.value()) {
    if (rec.type != CatalogAssetType::Mesh) continue;
    const auto meshIt = loadedMeshes.find(rec.assetId);
    if (meshIt == loadedMeshes.end()) continue;
    fs::path meshPath(rec.artifact);
    if (meshPath.is_relative()) meshPath = catalogDir / meshPath;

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
          const std::size_t expectedVbBytes = decodedSkin.value().vertices.size() * kMeshArtifactVertexStrideBytes;
          if (!decodedSkin.value().joints.empty() &&
              meshIt->second.vertexBuffer().sizeBytes() == expectedVbBytes) {
            res.skin = std::move(decodedSkin.value());
          } else {
            ATLANTIS_LOG_WARN("AnimationHost: vertex count mismatch between mesh and {}", skinPath.string());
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
      // Spec 0303 R4 / ADR 0338 D2: deterministic .animlib.json matching + per-clip (sourceGuid, clipId) + external artifactPath loading.
      const fs::path importDir = meshPath.parent_path();
      const auto& candidates = getDirLibs(importDir);
      const std::string meshStem = meshStemOf(meshPath);
      const std::string meshGuidStr = toString(rec.guid);
      const std::string baseAnimFile = animPath.filename().string();
      std::optional<SkeletonDescriptor> meshSkel;
      if (res.skin.has_value()) meshSkel = buildSkeletonDescriptor(meshStem, res.skin->joints);

      const CachedAnimLib* bestLib = nullptr;
      int bestScore = 0;
      std::size_t bestClipCount = 0;
      for (const CachedAnimLib& cand : candidates) {
        const AnimationLibraryManifest& m = cand.manifest;
        if (meshSkel.has_value() && !m.skeleton.signature.empty() && m.skeleton.signature != meshSkel->signature) {
          continue;
        }
        bool guidMatch = false;
        bool baseMatch = false;
        for (const AnimationLibraryPart& p : m.parts) {
          if (!p.meshAssetGuid.empty() && p.meshAssetGuid == meshGuidStr) guidMatch = true;
          if (!p.baseName.empty() && p.baseName == meshStem) baseMatch = true;
        }
        if (!m.parts.empty() && !guidMatch && !baseMatch) continue;

        bool artifactMatch = false;
        for (const AnimationLibraryClip& c : m.clips) {
          if (!c.artifactPath.empty() &&
              (c.artifactPath == baseAnimFile || fs::path(c.artifactPath).filename().string() == baseAnimFile)) {
            artifactMatch = true;
            break;
          }
        }
        const bool stemMatch = (cand.stem == meshStem) ||
                               (meshStem.size() > cand.stem.size() && meshStem.starts_with(cand.stem) &&
                                meshStem[cand.stem.size()] == '_');
        const bool skelMatch =
            meshSkel.has_value() && !m.skeleton.signature.empty() && m.skeleton.signature == meshSkel->signature;

        int score = (guidMatch ? 1000 : 0) + (baseMatch ? 500 : 0) + (artifactMatch ? 300 : 0) +
                    (stemMatch ? 200 : 0) + (skelMatch ? 100 : 0);
        if (score == 0 && candidates.size() == 1 && m.parts.empty() && m.clips.size() == res.clips.clips.size()) {
          score = 1;
        }
        if (score > bestScore || (score > 0 && score == bestScore && m.clips.size() > bestClipCount)) {
          bestScore = score;
          bestClipCount = m.clips.size();
          bestLib = &cand;
        }
      }

      if (bestLib != nullptr) {
        const AnimationLibraryManifest& m = bestLib->manifest;
        res.clipIds.assign(res.clips.clips.size(), {});
        res.clipSourceGuids.assign(res.clips.clips.size(), {});
        std::vector<bool> baseUsed(res.clips.clips.size(), false);
        std::vector<bool> libUsed(m.clips.size(), false);

        auto isExternalArtifact = [&](const AnimationLibraryClip& c) {
          return !c.artifactPath.empty() && c.artifactPath != baseAnimFile &&
                 fs::path(c.artifactPath).filename().string() != baseAnimFile;
        };

        // Pass 1: exact sourceClipIndex + clip name match for base-file clips.
        for (std::size_t li = 0; li < m.clips.size(); ++li) {
          const AnimationLibraryClip& c = m.clips[li];
          if (isExternalArtifact(c)) continue;
          if (c.sourceClipIndex < res.clips.clips.size() && !baseUsed[c.sourceClipIndex] &&
              res.clips.clips[c.sourceClipIndex].name == c.name) {
            res.clipIds[c.sourceClipIndex] = c.clipId;
            res.clipSourceGuids[c.sourceClipIndex] = m.sourceGuid;
            baseUsed[c.sourceClipIndex] = true;
            libUsed[li] = true;
          }
        }
        // Pass 2: remaining base-file clips matched by name + closest duration.
        for (std::size_t li = 0; li < m.clips.size(); ++li) {
          if (libUsed[li]) continue;
          const AnimationLibraryClip& c = m.clips[li];
          if (isExternalArtifact(c)) continue;
          std::optional<std::size_t> bestBase;
          float bestDiff = 1e30f;
          for (std::size_t bi = 0; bi < res.clips.clips.size(); ++bi) {
            if (baseUsed[bi] || res.clips.clips[bi].name != c.name) continue;
            const float diff = std::abs(res.clips.clips[bi].durationSeconds - c.durationSeconds);
            if (!bestBase.has_value() || diff < bestDiff) {
              bestBase = bi;
              bestDiff = diff;
            }
          }
          if (bestBase.has_value()) {
            res.clipIds[*bestBase] = c.clipId;
            res.clipSourceGuids[*bestBase] = m.sourceGuid;
            baseUsed[*bestBase] = true;
            libUsed[li] = true;
          }
        }

        // Pass 3: load external appended .aanim clips referenced by artifactPath (with skeleton remap when bone order differs).
        struct LoadedExternalAanim {
          bool attempted = false;
          bool ok = false;
          AnimationClipSet set;
          std::vector<bool> used;
        };
        std::unordered_map<std::string, LoadedExternalAanim> extCache;
        std::optional<SkeletonRemapTable> cachedRemap;
        bool remapChecked = false;
        bool needsRemap = false;
        if (meshSkel.has_value() && !m.skeleton.bones.empty()) {
          if (m.skeleton.bones.size() != meshSkel->bones.size()) {
            needsRemap = true;
          } else {
            for (std::size_t j = 0; j < meshSkel->bones.size(); ++j) {
              if (m.skeleton.bones[j].path != meshSkel->bones[j].path) {
                needsRemap = true;
                break;
              }
            }
          }
        }

        for (std::size_t li = 0; li < m.clips.size(); ++li) {
          if (libUsed[li]) continue;
          const AnimationLibraryClip& c = m.clips[li];
          if (c.artifactPath.empty()) continue;
          fs::path extPath(c.artifactPath);
          if (extPath.is_relative()) extPath = bestLib->path.parent_path() / extPath;
          const std::string extKey = extPath.lexically_normal().string();
          LoadedExternalAanim& slot = extCache[extKey];
          if (!slot.attempted) {
            slot.attempted = true;
            if (const auto bytes = readBinaryFile(extPath)) {
              auto dec = decodeAnimationArtifact(*bytes);
              if (dec.isOk()) {
                slot.ok = true;
                slot.set = std::move(dec.value());
                slot.used.assign(slot.set.clips.size(), false);
              } else {
                ATLANTIS_LOG_WARN("AnimationHost: invalid external .aanim {}: {}", extPath.string(),
                                  toString(dec.error()));
              }
            } else {
              ATLANTIS_LOG_WARN("AnimationHost: missing external .aanim referenced by {}: {}",
                                bestLib->filename, extPath.string());
            }
          }
          if (!slot.ok) continue;

          std::optional<std::size_t> matchedIdx;
          if (c.sourceClipIndex < slot.set.clips.size() && !slot.used[c.sourceClipIndex] &&
              slot.set.clips[c.sourceClipIndex].name == c.name) {
            matchedIdx = c.sourceClipIndex;
          } else {
            float bestDiff = 1e30f;
            for (std::size_t ei = 0; ei < slot.set.clips.size(); ++ei) {
              if (slot.used[ei] || slot.set.clips[ei].name != c.name) continue;
              const float diff = std::abs(slot.set.clips[ei].durationSeconds - c.durationSeconds);
              if (!matchedIdx.has_value() || diff < bestDiff) {
                matchedIdx = ei;
                bestDiff = diff;
              }
            }
          }
          if (!matchedIdx.has_value()) continue;
          slot.used[*matchedIdx] = true;
          libUsed[li] = true;

          AnimationClip clipToAdd = slot.set.clips[*matchedIdx];
          if (needsRemap && meshSkel.has_value()) {
            if (!remapChecked) {
              remapChecked = true;
              cachedRemap = computeSkeletonRemap(m.skeleton, *meshSkel);
              if (!cachedRemap->compatible) {
                ATLANTIS_LOG_WARN("AnimationHost: incompatible skeleton remap for external clips in {}",
                                  bestLib->filename);
              }
            }
            if (!cachedRemap.has_value() || !cachedRemap->compatible) continue;
            clipToAdd = remapAnimationClipToSkeleton(clipToAdd, *cachedRemap);
          }
          res.clips.clips.push_back(std::move(clipToAdd));
          res.clipIds.push_back(c.clipId);
          res.clipSourceGuids.push_back(m.sourceGuid);
        }
      }
      res.skeletonLayoutVersion = ++nextSkeletonLayoutVersion_;
      meshResources_.emplace(rec.assetId, std::move(res));
    }
  }
}

bool AnimationHost::ensureMeshSkinLoaded(const std::string& assetCatalogPath, AssetId meshAsset,
                                         const atlantis::renderer::Mesh& mesh, atlantis::rhi::Device& device) {
  if (const auto existing = meshResources_.find(meshAsset); existing != meshResources_.end()) {
    if (!existing->second.skin.has_value()) return false;
    return ensureMeshSkinBuffer(existing->second, device) && existing->second.skinBuffer != nullptr;
  }
  if (assetCatalogPath.empty()) return false;

  std::ifstream catalogIn(assetCatalogPath, std::ios::binary);
  if (!catalogIn.is_open()) return false;
  const std::string catalogText((std::istreambuf_iterator<char>(catalogIn)), std::istreambuf_iterator<char>());
  const auto parsed = parseAssetCatalogRecords(catalogText);
  if (parsed.isErr()) return false;

  const fs::path catalogDir = fs::path(assetCatalogPath).parent_path();
  std::error_code ec;
  for (const AssetCatalogRecord& rec : parsed.value()) {
    if (rec.type != CatalogAssetType::Mesh || rec.assetId != meshAsset) continue;
    fs::path meshPath(rec.artifact);
    if (meshPath.is_relative()) meshPath = catalogDir / meshPath;
    const fs::path skinPath = fs::path(meshPath.string() + ".askin");
    if (!fs::is_regular_file(skinPath, ec)) return false;

    const auto bytes = readBinaryFile(skinPath);
    if (!bytes) return false;
    auto decodedSkin = decodeSkinArtifact(*bytes);
    if (decodedSkin.isErr()) {
      ATLANTIS_LOG_WARN("AnimationHost: invalid LOD .askin {}: {}", skinPath.string(), toString(decodedSkin.error()));
      return false;
    }
    const std::size_t expectedVbBytes = decodedSkin.value().vertices.size() * kMeshArtifactVertexStrideBytes;
    if (decodedSkin.value().joints.empty() || mesh.vertexBuffer().sizeBytes() != expectedVbBytes) {
      ATLANTIS_LOG_WARN("AnimationHost: vertex count mismatch between LOD mesh and {}", skinPath.string());
      return false;
    }

    MeshAnimationResource res;
    res.skin = std::move(decodedSkin.value());
    res.skeletonLayoutVersion = ++nextSkeletonLayoutVersion_;
    if (!ensureMeshSkinBuffer(res, device) || res.skinBuffer == nullptr) return false;
    meshResources_.emplace(meshAsset, std::move(res));
    return true;
  }
  return false;
}

const atlantis::rhi::Buffer* AnimationHost::skinBufferForMesh(AssetId meshAsset) const noexcept {
  const auto it = meshResources_.find(meshAsset);
  return (it != meshResources_.end() && it->second.skinBuffer != nullptr) ? it->second.skinBuffer.get() : nullptr;
}

std::uint32_t AnimationHost::jointCountForMesh(AssetId meshAsset) const noexcept {
  const auto it = meshResources_.find(meshAsset);
  if (it == meshResources_.end() || !it->second.skin.has_value()) return 0U;
  return static_cast<std::uint32_t>(it->second.skin->joints.size());
}

AnimationHost::MeshAnimationResource* AnimationHost::mutableResourceForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
    atlantis::world::ecs::EntityId* outEntity, AssetId* outMeshAsset) noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value() || !scene.world.isValid(*entityOpt)) return nullptr;
  AssetId meshAsset = 0;
  if (const auto rend = scene.world.get<atlantis::world::Renderable>(*entityOpt); rend.isOk()) {
    meshAsset = rend.value().meshAsset;
  } else if (const auto rigIt = characterRigs_.find(*entityOpt); rigIt != characterRigs_.end()) {
    meshAsset = rigIt->second.primaryMeshAsset;
  } else {
    return nullptr;
  }
  const auto it = meshResources_.find(meshAsset);
  if (it == meshResources_.end()) return nullptr;
  if (outEntity != nullptr) *outEntity = *entityOpt;
  if (outMeshAsset != nullptr) *outMeshAsset = meshAsset;
  return &it->second;
}

const AnimationHost::MeshAnimationResource* AnimationHost::resourceForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity,
    atlantis::world::ecs::EntityId* outEntity, AssetId* outMeshAsset) const noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value() || !scene.world.isValid(*entityOpt)) return nullptr;
  AssetId meshAsset = 0;
  if (const auto rend = scene.world.get<atlantis::world::Renderable>(*entityOpt); rend.isOk()) {
    meshAsset = rend.value().meshAsset;
  } else if (const auto rigIt = characterRigs_.find(*entityOpt); rigIt != characterRigs_.end()) {
    meshAsset = rigIt->second.primaryMeshAsset;
  } else {
    return nullptr;
  }
  const auto it = meshResources_.find(meshAsset);
  if (it == meshResources_.end()) return nullptr;
  if (outEntity != nullptr) *outEntity = *entityOpt;
  if (outMeshAsset != nullptr) *outMeshAsset = meshAsset;
  return &it->second;
}

bool AnimationHost::ensureMeshSkinBuffer(MeshAnimationResource& res, atlantis::rhi::Device& device) {
  if (!res.skin.has_value()) return true;
  if (res.skinBuffer != nullptr) return true;
  const std::size_t vCount = res.skin->vertices.size();
  if (vCount == 0 || res.skin->joints.empty()) return false;
  auto created = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Vertex,
      .sizeBytes = vCount * sizeof(GpuSkinVertex),
      .debugName = "skin_weights_vb",
  });
  if (created.isErr() || !created.value()->mappedData()) return false;
  auto* dst = static_cast<GpuSkinVertex*>(created.value()->mappedData());
  for (std::size_t i = 0; i < vCount; ++i) {
    const SkinVertexInfluence& src = res.skin->vertices[i];
    for (int k = 0; k < 4; ++k) {
      dst[i].joints[k] = src.joints[k];
      dst[i].weights[k] = src.weights[k];
    }
  }
  res.skinBuffer = std::move(created.value());
  return true;
}

bool AnimationHost::isCrowdCacheEligible(const EntityAnimator& anim, bool isCharacterRigRoot,
                                         bool hasSockets) noexcept {
  const bool hasActiveOverlay = anim.poseDriven && anim.overlaySampleCount > 0U && anim.overlayWeight > 1e-6f;
  return !isCharacterRigRoot && !anim.hasPrevClip && !anim.hasFrozenFromPose && !hasSockets &&
         !hasActiveOverlay && !anim.forceDynamicPath && !(anim.poseDriven && anim.poseSampleCount > 1U);
}

bool AnimationHost::shouldUseStaticCrowdCache(const MeshAnimationResource& res, const EntityAnimator& anim,
                                              const MeshAnimatorCounts& counts, bool hasSockets) noexcept {
  if (!res.crowdCache.baked || !isCrowdCacheEligible(anim, false, hasSockets) ||
      anim.clipIndex >= res.crowdCache.clips.size()) {
    return false;
  }
  if (anim.playing) return counts.playing > kCrowdPoseCacheThreshold;
  return counts.playing > kCrowdPoseCacheThreshold || counts.stopped > kCrowdPoseCacheThreshold;
}

void AnimationHost::compactStaticPalette() {
  if (!staticPaletteNeedsCompaction_) return;
  staticPaletteNeedsCompaction_ = false;
  std::size_t totalJoints = 0;
  for (const auto& [assetId, res] : meshResources_) {
    if (!res.crowdCache.baked) continue;
    for (const CrowdClipRange& range : res.crowdCache.clips) {
      totalJoints += static_cast<std::size_t>(range.frameCount) * res.crowdCache.jointCount;
    }
  }
  std::vector<SkinMatrix3x4> compacted;
  compacted.reserve(totalJoints);
  for (auto& [assetId, res] : meshResources_) {
    if (!res.crowdCache.baked) continue;
    for (CrowdClipRange& range : res.crowdCache.clips) {
      const std::size_t count = static_cast<std::size_t>(range.frameCount) * res.crowdCache.jointCount;
      const std::uint32_t newBase = static_cast<std::uint32_t>(compacted.size());
      if (count > 0) {
        const SkinMatrix3x4* src = staticPaletteHost_.data() + range.baseJointOffset;
        compacted.insert(compacted.end(), src, src + count);
      }
      range.baseJointOffset = newBase;
    }
  }
  staticPaletteHost_ = std::move(compacted);
  staticPaletteDirty_ = true;
}

void AnimationHost::bakeCrowdClipCache(MeshAnimationResource& res) {
  if (res.crowdCache.baked || !res.skin.has_value() || res.skin->joints.empty()) return;
  const std::uint32_t jointCount = static_cast<std::uint32_t>(res.skin->joints.size());
  res.crowdCache.jointCount = jointCount;
  res.crowdCache.clips.clear();
  res.crowdCache.clips.reserve(res.clips.clips.size());

  for (const AnimationClip& clip : res.clips.clips) {
    const std::uint32_t baseOffset = static_cast<std::uint32_t>(staticPaletteHost_.size());
    std::uint32_t frameCount = 1U;
    if (clip.durationSeconds > 0.0f) {
      const auto rawFrames = static_cast<std::uint32_t>(std::ceil(clip.durationSeconds * kCrowdPoseSampleRateHz)) + 1U;
      frameCount = std::clamp(rawFrames, 2U, kMaxCrowdFramesPerClip);
    }
    const std::size_t neededJoints = static_cast<std::size_t>(frameCount) * jointCount;
    staticPaletteHost_.resize(static_cast<std::size_t>(baseOffset) + neededJoints);
    for (std::uint32_t f = 0; f < frameCount; ++f) {
      const float t = (frameCount > 1U && clip.durationSeconds > 0.0f)
                          ? (clip.durationSeconds * static_cast<float>(f) / static_cast<float>(frameCount - 1U))
                          : 0.0f;
      initializeBindPose(*res.skin, scratchPose_);
      sampleSkinClip(clip, t, false, scratchPose_);
      computeSkinMatrices(*res.skin, scratchPose_, scratchGlobals_, scratchSkinMatrices_);
      SkinMatrix3x4* dst = staticPaletteHost_.data() + baseOffset + static_cast<std::size_t>(f) * jointCount;
      for (std::uint32_t j = 0; j < jointCount; ++j) {
        dst[j] = packSkinMatrix3x4(scratchSkinMatrices_[j]);
      }
    }
    res.crowdCache.clips.push_back(CrowdClipRange{baseOffset, frameCount, clip.durationSeconds});
  }
  res.crowdCache.baked = true;
  ++crowdBakeCount_;
  staticPaletteDirty_ = true;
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
  if (clipIndex < res->clipIds.size()) info.clipId = res->clipIds[clipIndex];
  if (clipIndex < res->clipSourceGuids.size()) info.sourceGuid = res->clipSourceGuids[clipIndex];
  return info;
}

std::string AnimationHost::clipIdForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid, std::uint32_t clipIndex,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const {
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity);
  if (res == nullptr || clipIndex >= res->clipIds.size()) return {};
  return res->clipIds[clipIndex];
}

std::string AnimationHost::clipSourceGuidForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid, std::uint32_t clipIndex,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const {
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity);
  if (res == nullptr || clipIndex >= res->clipSourceGuids.size()) return {};
  return res->clipSourceGuids[clipIndex];
}

std::optional<std::uint32_t> AnimationHost::findClipIndexByIdentity(
    AssetId meshAsset, std::string_view sourceGuid, std::string_view clipId) const noexcept {
  if (clipId.empty()) return std::nullopt;
  const auto it = meshResources_.find(meshAsset);
  if (it == meshResources_.end()) return std::nullopt;
  const MeshAnimationResource& res = it->second;
  const std::size_t n = std::min(res.clipIds.size(), res.clips.clips.size());
  if (!sourceGuid.empty()) {
    for (std::size_t i = 0; i < n; ++i) {
      if (res.clipIds[i] == clipId && i < res.clipSourceGuids.size() && res.clipSourceGuids[i] == sourceGuid) {
        return static_cast<std::uint32_t>(i);
      }
    }
  }
  std::optional<std::uint32_t> uniqueMatch;
  for (std::size_t i = 0; i < n; ++i) {
    if (res.clipIds[i] != clipId) continue;
    if (!sourceGuid.empty() && i < res.clipSourceGuids.size() && !res.clipSourceGuids[i].empty()) continue;
    if (uniqueMatch.has_value()) return std::nullopt;
    uniqueMatch = static_cast<std::uint32_t>(i);
  }
  return uniqueMatch;
}

bool AnimationHost::ensureRigSkinBuffers(const CharacterRig& rig, atlantis::rhi::Device& device) {
  for (const CharacterRigPart& p : rig.parts) {
    auto it = meshResources_.find(p.meshAsset);
    if (it == meshResources_.end() || !it->second.skin.has_value()) continue;
    if (!ensureMeshSkinBuffer(it->second, device)) return false;
  }
  return true;
}

bool AnimationHost::playAnimationAtClipIndex(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                             atlantis::world::ecs::EntityId entity, AssetId meshAsset,
                                             MeshAnimationResource& res, std::uint32_t clipIndex,
                                             bool loop, float speed, float blendDurationSeconds) {
  if (atlantis::world::ecs::EntityId owningRoot{}; isDrivenRigPart(entity, &owningRoot)) {
    ATLANTIS_LOG_WARN("AnimationHost: refusing direct playAnimation on driven rig part (drive owning root instead)");
    return false;
  }
  if (res.skin.has_value() && !ensureMeshSkinBuffer(res, device)) return false;
  if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
    if (!ensureRigSkinBuffers(rigIt->second, device)) return false;
  }

  EntityAnimator& anim = animators_[entity];
  if (anim.poseDriven) {
    ATLANTIS_LOG_WARN("AnimationHost: refusing direct playAnimation on pose-driven entity (release pose mode first)");
    return false;
  }
  if (anim.playing && anim.meshAsset == meshAsset && blendDurationSeconds > 0.0f) {
    captureBlendSource(res, anim, blendDurationSeconds);
  } else {
    anim.hasPrevClip = false;
    anim.hasFrozenFromPose = false;
    anim.hasFrozenFromNode = false;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = 0.0f;
  }
  anim.entity = entity;
  anim.meshAsset = meshAsset;
  anim.clipIndex = clipIndex;
  anim.timeSeconds = 0.0f;
  anim.speed = speed;
  anim.looping = loop;
  anim.playing = true;
  anim.hasSkinBuffer = res.skin.has_value() && res.skinBuffer != nullptr;
  ++anim.poseVersion;

  if (anim.hasSkinBuffer) {
    resetFrameCountersIfNextFrame();
    markPaletteDirtyOnly();
  } else {
    evaluateRigidAnimator(scene, res, anim);
  }
  return true;
}

bool AnimationHost::playAnimation(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                  const EntityGuid& entityGuid, std::string_view clipName,
                                  bool loop, float speed, float blendDurationSeconds,
                                  std::optional<atlantis::world::ecs::EntityId> resolvedEntity) {
  if (!std::isfinite(speed) || !std::isfinite(blendDurationSeconds) || blendDurationSeconds < 0.0f) return false;
  atlantis::world::ecs::EntityId entity{};
  AssetId meshAsset = 0;
  MeshAnimationResource* res = mutableResourceForEntity(scene, entityGuid, resolvedEntity, &entity, &meshAsset);
  if (res == nullptr || res->clips.clips.empty()) return false;

  std::optional<std::uint32_t> clipIndex;
  std::uint32_t matchCount = 0;
  for (std::uint32_t i = 0; i < res->clips.clips.size(); ++i) {
    if (res->clips.clips[i].name == clipName) {
      if (!clipIndex.has_value()) clipIndex = i;
      ++matchCount;
    }
  }
  if (matchCount == 0) return false;
  if (matchCount > 1) {
    ATLANTIS_LOG_WARN("AnimationHost: ambiguous clip name '{}' ({} matches) on mesh asset {}",
                      clipName, matchCount, meshAsset);
    return false;
  }
  return playAnimationAtClipIndex(scene, device, entity, meshAsset, *res, *clipIndex, loop, speed, blendDurationSeconds);
}

bool AnimationHost::playAnimationByClipId(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                          const EntityGuid& entityGuid, std::string_view clipId,
                                          bool loop, float speed, float blendDurationSeconds,
                                          std::optional<atlantis::world::ecs::EntityId> resolvedEntity) {
  if (clipId.empty() || !std::isfinite(speed) || !std::isfinite(blendDurationSeconds) || blendDurationSeconds < 0.0f) {
    return false;
  }
  atlantis::world::ecs::EntityId entity{};
  AssetId meshAsset = 0;
  MeshAnimationResource* res = mutableResourceForEntity(scene, entityGuid, resolvedEntity, &entity, &meshAsset);
  if (res == nullptr || res->clips.clips.empty()) return false;

  for (std::uint32_t i = 0; i < res->clipIds.size() && i < res->clips.clips.size(); ++i) {
    if (res->clipIds[i] == clipId) {
      return playAnimationAtClipIndex(scene, device, entity, meshAsset, *res, i, loop, speed, blendDurationSeconds);
    }
  }
  return false;
}

bool AnimationHost::playAnimationBatch(
    atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
    std::span<const PlayAnimationBatchItem> items,
    std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities) {
  if (items.empty()) return true;
  // Pass 1: validate every item before mutating animator state so malformed batches fail atomically.
  for (std::size_t i = 0; i < items.size(); ++i) {
    const PlayAnimationBatchItem& item = items[i];
    if (!std::isfinite(item.startTimeSeconds) || item.startTimeSeconds < 0.0f ||
        !std::isfinite(item.speed) || !std::isfinite(item.blendDurationSeconds) || item.blendDurationSeconds < 0.0f) {
      return false;
    }
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, item.entity, resolved, &entity, &meshAsset);
    if (res == nullptr || item.clipIndex >= res->clips.clips.size()) return false;
    if (isDrivenRigPart(entity)) {
      ATLANTIS_LOG_WARN("AnimationHost: refusing direct playAnimationBatch on driven rig part");
      return false;
    }
    if (const auto existing = animators_.find(entity); existing != animators_.end() && existing->second.poseDriven) {
      ATLANTIS_LOG_WARN("AnimationHost: refusing direct playAnimationBatch on pose-driven entity");
      return false;
    }
    if (res->skin.has_value() && !ensureMeshSkinBuffer(*res, device)) return false;
  }

  // Pass 2: apply all validated commands.
  for (std::size_t i = 0; i < items.size(); ++i) {
    const PlayAnimationBatchItem& item = items[i];
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, item.entity, resolved, &entity, &meshAsset);
    const AnimationClip& clip = res->clips.clips[item.clipIndex];
    EntityAnimator& anim = animators_[entity];
    const bool sameActiveClip =
        anim.playing && anim.meshAsset == meshAsset && anim.clipIndex == item.clipIndex;
    if (sameActiveClip && !item.restartIfSameClip) {
      anim.speed = item.speed;
      anim.looping = item.loop;
      continue;
    }

    if (anim.playing && anim.meshAsset == meshAsset && item.blendDurationSeconds > 0.0f &&
        anim.clipIndex != item.clipIndex) {
      captureBlendSource(*res, anim, item.blendDurationSeconds);
    } else {
      anim.hasPrevClip = false;
      anim.hasFrozenFromPose = false;
      anim.hasFrozenFromNode = false;
      anim.blendElapsed = 0.0f;
      anim.blendDuration = 0.0f;
    }
    anim.entity = entity;
    anim.meshAsset = meshAsset;
    anim.clipIndex = item.clipIndex;
    anim.timeSeconds = wrapAnimationTime(item.startTimeSeconds, clip.durationSeconds, item.loop);
    anim.speed = item.speed;
    anim.looping = item.loop;
    anim.playing = true;
    anim.hasSkinBuffer = res->skin.has_value() && res->skinBuffer != nullptr;
    ++anim.poseVersion;

    if (anim.hasSkinBuffer) {
      resetFrameCountersIfNextFrame();
      markPaletteDirtyOnly();
    } else {
      evaluateRigidAnimator(scene, *res, anim);
    }
  }
  return true;
}

bool AnimationHost::submitAnimationPoses(
    atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
    std::span<const AnimationPoseCommand> commands,
    std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities) {
  if (commands.empty()) return true;

  // Pass 1: atomic validation of every command before mutating animator state (Spec 0279 R1 / ADR 0316).
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const AnimationPoseCommand& cmd = commands[i];
    if (cmd.sampleCount > kMaxAnimationPoseSamples) return false;
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    if (cmd.sampleCount == 0U) {
      const auto entityOpt = resolved.has_value() ? resolved : scene.entities.find(cmd.entity);
      if (!entityOpt.has_value()) return false;
      if (isDrivenRigPart(*entityOpt)) {
        ATLANTIS_LOG_WARN("AnimationHost: refusing submitAnimationPoses release on driven rig part");
        return false;
      }
      continue;
    }
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, cmd.entity, resolved, &entity, &meshAsset);
    if (res == nullptr || res->clips.clips.empty()) return false;
    if (isDrivenRigPart(entity)) {
      ATLANTIS_LOG_WARN("AnimationHost: refusing direct submitAnimationPoses on driven rig part");
      return false;
    }
    float weightSum = 0.0f;
    for (std::uint32_t s = 0; s < cmd.sampleCount; ++s) {
      const AnimationPoseSample& smp = cmd.samples[s];
      if (smp.clipIndex >= res->clips.clips.size() || !std::isfinite(smp.timeSeconds) || smp.timeSeconds < 0.0f ||
          !std::isfinite(smp.weight) || smp.weight < 0.0f) {
        return false;
      }
      weightSum += smp.weight;
    }
    if (weightSum <= 1e-8f) return false;
    if (res->skin.has_value() && !ensureMeshSkinBuffer(*res, device)) return false;
    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      if (!ensureRigSkinBuffers(rigIt->second, device)) return false;
    }
  }

  // Pass 2: apply pose commands in place (zero per-tick heap allocations).
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const AnimationPoseCommand& cmd = commands[i];
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    if (cmd.sampleCount == 0U) {
      const auto entityOpt = resolved.has_value() ? resolved : scene.entities.find(cmd.entity);
      if (const auto it = animators_.find(*entityOpt); it != animators_.end()) {
        it->second.poseDriven = false;
        it->second.forceDynamicPath = false;
        it->second.poseSampleCount = 0;
        it->second.overlaySampleCount = 0;
        it->second.overlayMaskId = 0;
        it->second.overlayWeight = 0.0f;
        it->second.playing = false;
        ++it->second.poseVersion;
        if (auto cIt = driverPoseCache_.find(*entityOpt); cIt != driverPoseCache_.end()) cIt->second.valid = false;
        if (it->second.hasSkinBuffer) {
          resetFrameCountersIfNextFrame();
          markPaletteDirtyOnly();
        }
      }
      continue;
    }
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, cmd.entity, resolved, &entity, &meshAsset);
    EntityAnimator& anim = animators_[entity];
    anim.entity = entity;
    anim.meshAsset = meshAsset;
    anim.poseDriven = true;
    anim.forceDynamicPath = cmd.forceDynamicPath;
    anim.poseSampleCount = cmd.sampleCount;
    anim.overlaySampleCount = 0;
    anim.overlayMaskId = 0;
    anim.overlayWeight = 0.0f;
    std::uint32_t primaryIdx = 0U;
    float bestWeight = -1.0f;
    for (std::uint32_t s = 0; s < cmd.sampleCount; ++s) {
      const AnimationClip& clip = res->clips.clips[cmd.samples[s].clipIndex];
      anim.poseSamples[s] = cmd.samples[s];
      anim.poseSamples[s].timeSeconds =
          wrapAnimationTime(cmd.samples[s].timeSeconds, clip.durationSeconds, cmd.samples[s].looping);
      if (anim.poseSamples[s].weight > bestWeight) {
        bestWeight = anim.poseSamples[s].weight;
        primaryIdx = s;
      }
    }
    anim.clipIndex = anim.poseSamples[primaryIdx].clipIndex;
    anim.timeSeconds = anim.poseSamples[primaryIdx].timeSeconds;
    anim.looping = anim.poseSamples[primaryIdx].looping;
    anim.speed = 1.0f;
    anim.playing = true;
    anim.hasPrevClip = false;
    anim.hasFrozenFromPose = false;
    anim.hasFrozenFromNode = false;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = 0.0f;
    anim.hasSkinBuffer = res->skin.has_value() && res->skinBuffer != nullptr;
    ++anim.poseVersion;
    if (anim.hasSkinBuffer) {
      resetFrameCountersIfNextFrame();
      markPaletteDirtyOnly();
    } else {
      evaluateRigidAnimator(scene, *res, anim);
    }
  }
  return true;
}

std::optional<AnimationJointInfo> AnimationHost::jointInfoForEntity(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid, std::uint32_t jointIndex,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) const {
  const MeshAnimationResource* res = resourceForEntity(scene, entityGuid, resolvedEntity);
  if (res == nullptr || !res->skin.has_value() || jointIndex >= res->skin->joints.size()) return std::nullopt;
  const SkinJoint& j = res->skin->joints[jointIndex];
  return AnimationJointInfo{.name = j.name, .parentIndex = j.parentIndex};
}

bool AnimationHost::setBoneMask(std::uint32_t maskId, std::span<const float> jointWeights) {
  if (maskId == 0U || jointWeights.size() > kMaxSkinJoints) return false;
  if (jointWeights.empty()) {
    if (boneMasks_.erase(maskId) > 0U) markGlobalPoseDirty();
    return true;
  }
  std::vector<float> clamped;
  clamped.reserve(jointWeights.size());
  for (float w : jointWeights) {
    if (!std::isfinite(w)) return false;
    clamped.push_back(std::clamp(w, 0.0f, 1.0f));
  }
  boneMasks_.insert_or_assign(maskId, std::move(clamped));
  markGlobalPoseDirty();
  return true;
}

bool AnimationHost::submitAnimationLayeredPoses(
    atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
    std::span<const AnimationLayeredPoseCommand> commands,
    std::span<const std::optional<atlantis::world::ecs::EntityId>> resolvedEntities) {
  if (commands.empty()) return true;

  // Pass 1: atomic validation of base samples, overlay samples, and registered bone mask IDs (Spec 0282 R1).
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const AnimationLayeredPoseCommand& cmd = commands[i];
    if (cmd.baseSampleCount > kMaxAnimationPoseSamples || cmd.overlaySampleCount > kMaxOverlayPoseSamples) return false;
    if (!std::isfinite(cmd.overlayWeight) || cmd.overlayWeight < 0.0f || cmd.overlayWeight > 1.0f) return false;
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    if (cmd.baseSampleCount == 0U) {
      const auto entityOpt = resolved.has_value() ? resolved : scene.entities.find(cmd.entity);
      if (!entityOpt.has_value()) return false;
      if (isDrivenRigPart(*entityOpt)) {
        ATLANTIS_LOG_WARN("AnimationHost: refusing submitAnimationLayeredPoses release on driven rig part");
        return false;
      }
      continue;
    }
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, cmd.entity, resolved, &entity, &meshAsset);
    if (res == nullptr || res->clips.clips.empty()) return false;
    if (isDrivenRigPart(entity)) {
      ATLANTIS_LOG_WARN("AnimationHost: refusing direct submitAnimationLayeredPoses on driven rig part");
      return false;
    }
    float baseWeightSum = 0.0f;
    for (std::uint32_t s = 0; s < cmd.baseSampleCount; ++s) {
      const AnimationPoseSample& smp = cmd.baseSamples[s];
      if (smp.clipIndex >= res->clips.clips.size() || !std::isfinite(smp.timeSeconds) || smp.timeSeconds < 0.0f ||
          !std::isfinite(smp.weight) || smp.weight < 0.0f) {
        return false;
      }
      baseWeightSum += smp.weight;
    }
    if (baseWeightSum <= 1e-8f) return false;
    if (cmd.overlaySampleCount > 0U) {
      if (cmd.overlayMaskId != 0U && !boneMasks_.contains(cmd.overlayMaskId)) return false;
      float overlayWeightSum = 0.0f;
      for (std::uint32_t s = 0; s < cmd.overlaySampleCount; ++s) {
        const AnimationPoseSample& smp = cmd.overlaySamples[s];
        if (smp.clipIndex >= res->clips.clips.size() || !std::isfinite(smp.timeSeconds) || smp.timeSeconds < 0.0f ||
            !std::isfinite(smp.weight) || smp.weight < 0.0f) {
          return false;
        }
        overlayWeightSum += smp.weight;
      }
      if (overlayWeightSum <= 1e-8f) return false;
    }
    if (res->skin.has_value() && !ensureMeshSkinBuffer(*res, device)) return false;
    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      if (!ensureRigSkinBuffers(rigIt->second, device)) return false;
    }
  }

  // Pass 2: apply layered pose commands in place (zero per-tick heap allocations).
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const AnimationLayeredPoseCommand& cmd = commands[i];
    const auto resolved = (i < resolvedEntities.size()) ? resolvedEntities[i] : std::nullopt;
    if (cmd.baseSampleCount == 0U) {
      const auto entityOpt = resolved.has_value() ? resolved : scene.entities.find(cmd.entity);
      if (const auto it = animators_.find(*entityOpt); it != animators_.end()) {
        it->second.poseDriven = false;
        it->second.forceDynamicPath = false;
        it->second.poseSampleCount = 0;
        it->second.overlaySampleCount = 0;
        it->second.overlayMaskId = 0;
        it->second.overlayWeight = 0.0f;
        it->second.playing = false;
        ++it->second.poseVersion;
        if (auto cIt = driverPoseCache_.find(*entityOpt); cIt != driverPoseCache_.end()) cIt->second.valid = false;
        if (it->second.hasSkinBuffer) {
          resetFrameCountersIfNextFrame();
          markPaletteDirtyOnly();
        }
      }
      continue;
    }
    atlantis::world::ecs::EntityId entity{};
    AssetId meshAsset = 0;
    MeshAnimationResource* res = mutableResourceForEntity(scene, cmd.entity, resolved, &entity, &meshAsset);
    EntityAnimator& anim = animators_[entity];
    anim.entity = entity;
    anim.meshAsset = meshAsset;
    anim.poseDriven = true;
    anim.forceDynamicPath = cmd.forceDynamicPath;
    anim.poseSampleCount = cmd.baseSampleCount;
    std::uint32_t primaryIdx = 0U;
    float bestWeight = -1.0f;
    for (std::uint32_t s = 0; s < cmd.baseSampleCount; ++s) {
      const AnimationClip& clip = res->clips.clips[cmd.baseSamples[s].clipIndex];
      anim.poseSamples[s] = cmd.baseSamples[s];
      anim.poseSamples[s].timeSeconds =
          wrapAnimationTime(cmd.baseSamples[s].timeSeconds, clip.durationSeconds, cmd.baseSamples[s].looping);
      if (anim.poseSamples[s].weight > bestWeight) {
        bestWeight = anim.poseSamples[s].weight;
        primaryIdx = s;
      }
    }
    anim.overlaySampleCount = cmd.overlaySampleCount;
    anim.overlayMaskId = cmd.overlayMaskId;
    anim.overlayWeight = (cmd.overlaySampleCount > 0U) ? cmd.overlayWeight : 0.0f;
    for (std::uint32_t s = 0; s < cmd.overlaySampleCount; ++s) {
      const AnimationClip& clip = res->clips.clips[cmd.overlaySamples[s].clipIndex];
      anim.overlaySamples[s] = cmd.overlaySamples[s];
      anim.overlaySamples[s].timeSeconds =
          wrapAnimationTime(cmd.overlaySamples[s].timeSeconds, clip.durationSeconds, cmd.overlaySamples[s].looping);
    }
    anim.clipIndex = anim.poseSamples[primaryIdx].clipIndex;
    anim.timeSeconds = anim.poseSamples[primaryIdx].timeSeconds;
    anim.looping = anim.poseSamples[primaryIdx].looping;
    anim.speed = 1.0f;
    anim.playing = true;
    anim.hasPrevClip = false;
    anim.hasFrozenFromPose = false;
    anim.hasFrozenFromNode = false;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = 0.0f;
    anim.hasSkinBuffer = res->skin.has_value() && res->skinBuffer != nullptr;
    ++anim.poseVersion;
    if (anim.hasSkinBuffer) {
      resetFrameCountersIfNextFrame();
      markPaletteDirtyOnly();
    } else {
      evaluateRigidAnimator(scene, *res, anim);
    }
  }
  return true;
}

bool AnimationHost::setSocket(const atlantis::world::BakedScene& scene, const AnimationSocketDesc& desc,
                              std::optional<atlantis::world::ecs::EntityId> resolvedEntity) {
  if (desc.socketName.empty()) return false;
  atlantis::world::ecs::EntityId entity{};
  const MeshAnimationResource* res = resourceForEntity(scene, desc.entity, resolvedEntity, &entity);
  if (res == nullptr || !res->skin.has_value() || desc.jointIndex >= res->skin->joints.size()) return false;
  for (int k = 0; k < 3; ++k) {
    if (!std::isfinite(desc.localOffset.translation[k]) || !std::isfinite(desc.localOffset.scale[k])) return false;
  }
  for (int k = 0; k < 4; ++k) {
    if (!std::isfinite(desc.localOffset.rotation[k])) return false;
  }
  const bool hadSockets = entitySockets_.contains(entity);
  auto& list = entitySockets_[entity];
  for (SocketEntry& existing : list) {
    if (existing.name == desc.socketName) {
      existing.jointIndex = desc.jointIndex;
      existing.localOffset = desc.localOffset;
      return true;
    }
  }
  list.push_back(SocketEntry{.name = desc.socketName, .jointIndex = desc.jointIndex, .localOffset = desc.localOffset});
  socketSyncOrderDirty_ = true;
  if (!hadSockets) markPaletteDirtyOnly();
  return true;
}

bool AnimationHost::removeSocket(const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
                                 std::string_view socketName,
                                 std::optional<atlantis::world::ecs::EntityId> resolvedEntity) noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value()) return false;
  const auto it = entitySockets_.find(*entityOpt);
  if (it == entitySockets_.end()) return false;
  const std::size_t removed =
      std::erase_if(it->second, [socketName](const SocketEntry& s) { return s.name == socketName; });
  if (removed == 0U) return false;
  if (it->second.empty()) {
    entitySockets_.erase(it);
    markPaletteDirtyOnly();
  }
  std::erase_if(socketAttachments_, [&](const auto& kv) {
    return kv.second.hostEntity == *entityOpt && kv.second.socketName == socketName;
  });
  socketSyncOrderDirty_ = true;
  return true;
}

std::optional<AnimationSocketPose> AnimationHost::evaluateSocketWorldPoseEntry(
    const atlantis::world::BakedScene& scene, atlantis::world::ecs::EntityId entity, const SocketEntry& socket) {
  AssetId entityMeshAsset = 0;
  const MeshAnimationResource* res = resourceForEntity(scene, EntityGuid{}, entity, nullptr, &entityMeshAsset);
  if (res == nullptr || !res->skin.has_value() || socket.jointIndex >= res->skin->joints.size()) return std::nullopt;

  // Resolve driving root/preview/animator identically to prepareGpuPalette() so skin and sockets never diverge (Spec 0311 R1).
  atlantis::world::ecs::EntityId driverEntity = entity;
  AssetId driverMeshAsset = entityMeshAsset;
  const MeshAnimationResource* driverRes = res;
  const PreviewOverride* driverPreview = nullptr;
  const EntityAnimator* driverAnim = nullptr;
  const CharacterRigPart* rigPart = nullptr;

  if (const auto rootIt = partToRigRoot_.find(entity); rootIt != partToRigRoot_.end()) {
    if (const auto rigIt = characterRigs_.find(rootIt->second); rigIt != characterRigs_.end()) {
      const auto pvIt = previewOverrides_.find(rootIt->second);
      const auto anIt = animators_.find(rootIt->second);
      if (pvIt != previewOverrides_.end() || anIt != animators_.end()) {
        if (const auto primaryResIt = meshResources_.find(rigIt->second.primaryMeshAsset);
            primaryResIt != meshResources_.end() && primaryResIt->second.skin.has_value()) {
          driverEntity = rootIt->second;
          driverMeshAsset = rigIt->second.primaryMeshAsset;
          driverRes = &primaryResIt->second;
          if (pvIt != previewOverrides_.end()) {
            driverPreview = &pvIt->second;
          } else {
            driverAnim = &anIt->second;
          }
          for (const CharacterRigPart& p : rigIt->second.parts) {
            if (p.entity == entity) {
              rigPart = &p;
              break;
            }
          }
        }
      }
    }
  }
  if (driverPreview == nullptr && driverAnim == nullptr) {
    if (const auto pvIt = previewOverrides_.find(entity); pvIt != previewOverrides_.end()) {
      driverPreview = &pvIt->second;
    } else if (const auto anIt = animators_.find(entity); anIt != animators_.end()) {
      driverAnim = &anIt->second;
    }
  }

  const std::vector<std::array<float, 16>>* globalsPtr =
      ensureDriverGlobals(driverEntity, driverMeshAsset, *driverRes, driverAnim, driverPreview);
  if (globalsPtr == nullptr) return std::nullopt;

  std::uint32_t resolvedJointIndex = socket.jointIndex;
  if (rigPart != nullptr && !rigPart->sharePrimaryPalette) {
    const std::int32_t mappedIdx =
        (socket.jointIndex < rigPart->partToPrimaryJoint.size()) ? rigPart->partToPrimaryJoint[socket.jointIndex] : -1;
    resolvedJointIndex =
        (mappedIdx >= 0 && static_cast<std::size_t>(mappedIdx) < globalsPtr->size())
            ? static_cast<std::uint32_t>(mappedIdx)
            : static_cast<std::uint32_t>(globalsPtr->size());
  }

  std::array<float, 16> entityWorld{1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
                                    0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
  if (const auto wm = scene.world.get<atlantis::world::WorldMatrix>(entity); wm.isOk()) {
    entityWorld = atlantis::world::toColumnMajor(wm.value());
  } else if (const auto tr = scene.world.get<atlantis::world::Transform>(entity); tr.isOk()) {
    entityWorld = composeWorldMatrixColumnMajor(tr.value());
  }

  const std::array<float, 16> worldMat =
      evaluateSocketWorldMatrix(entityWorld, *globalsPtr, resolvedJointIndex, socket.localOffset);
  const JointPoseTrs trs = decomposeAffineMat4ToTrs(worldMat);
  const auto euler = quaternionToEulerYxz(trs.rotation);
  AnimationSocketPose out{};
  out.valid = true;
  out.worldMatrix = worldMat;
  out.transform.localPosition = {trs.translation[0], trs.translation[1], trs.translation[2]};
  out.transform.localEulerAnglesRadians = {euler[0], euler[1], euler[2]};
  out.transform.localScale = {trs.scale[0], trs.scale[1], trs.scale[2]};
  return out;
}

std::optional<AnimationSocketPose> AnimationHost::evaluateSocketWorldPose(
    const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid, std::string_view socketName,
    std::optional<atlantis::world::ecs::EntityId> resolvedEntity) {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value() || !scene.world.isValid(*entityOpt)) return std::nullopt;
  const auto sockMapIt = entitySockets_.find(*entityOpt);
  if (sockMapIt == entitySockets_.end()) return std::nullopt;
  for (const SocketEntry& s : sockMapIt->second) {
    if (s.name == socketName) {
      return evaluateSocketWorldPoseEntry(scene, *entityOpt, s);
    }
  }
  return std::nullopt;
}

bool AnimationHost::attachEntityToSocket(const atlantis::world::BakedScene& scene, const EntityGuid& hostEntityGuid,
                                         std::string_view socketName, const EntityGuid& attachedEntityGuid,
                                         std::optional<atlantis::world::ecs::EntityId> resolvedHost,
                                         std::optional<atlantis::world::ecs::EntityId> resolvedAttached) {
  const auto attachedOpt = resolvedAttached.has_value() ? resolvedAttached : scene.entities.find(attachedEntityGuid);
  if (!attachedOpt.has_value() || !scene.world.isValid(*attachedOpt)) return false;
  if (socketName.empty()) {
    if (socketAttachments_.erase(*attachedOpt) > 0U) socketSyncOrderDirty_ = true;
    return true;
  }
  const auto hostOpt = resolvedHost.has_value() ? resolvedHost : scene.entities.find(hostEntityGuid);
  if (!hostOpt.has_value() || !scene.world.isValid(*hostOpt) || *hostOpt == *attachedOpt) return false;
  const auto sockIt = entitySockets_.find(*hostOpt);
  if (sockIt == entitySockets_.end()) return false;
  const bool found = std::any_of(sockIt->second.begin(), sockIt->second.end(),
                                 [socketName](const SocketEntry& s) { return s.name == socketName; });
  if (!found) return false;
  // Reject multi-hop socket attachment cycles A -> B -> ... -> A (N02).
  atlantis::world::ecs::EntityId cur = *hostOpt;
  const std::size_t maxHops = socketAttachments_.size() + 1U;
  for (std::size_t hop = 0; hop < maxHops; ++hop) {
    if (cur == *attachedOpt) return false;
    const auto parentIt = socketAttachments_.find(cur);
    if (parentIt == socketAttachments_.end()) break;
    cur = parentIt->second.hostEntity;
  }
  socketAttachments_[*attachedOpt] = SocketAttachment{.hostEntity = *hostOpt, .socketName = std::string(socketName)};
  socketSyncOrderDirty_ = true;
  return true;
}

void AnimationHost::detachEntityFromSocket(atlantis::world::ecs::EntityId attachedEntity) noexcept {
  if (socketAttachments_.erase(attachedEntity) > 0U) socketSyncOrderDirty_ = true;
}

void AnimationHost::rebuildSocketSyncOrder() {
  socketSyncOrder_.clear();
  socketSyncOrder_.reserve(socketAttachments_.size());
  scratchSocketSyncState_.clear();
  auto visit = [&](auto& self, atlantis::world::ecs::EntityId attached) -> void {
    if (scratchSocketSyncState_.contains(attached)) return;
    const auto linkIt = socketAttachments_.find(attached);
    if (linkIt == socketAttachments_.end()) return;
    scratchSocketSyncState_[attached] = 1U;
    const SocketAttachment& link = linkIt->second;
    if (socketAttachments_.contains(link.hostEntity)) {
      self(self, link.hostEntity);
    }
    if (const auto sockIt = entitySockets_.find(link.hostEntity); sockIt != entitySockets_.end()) {
      for (std::uint32_t i = 0; i < sockIt->second.size(); ++i) {
        if (sockIt->second[i].name == link.socketName) {
          socketSyncOrder_.push_back(SocketSyncEntry{
              .attachedEntity = attached,
              .hostEntity = link.hostEntity,
              .socketIndex = i,
          });
          break;
        }
      }
    }
    scratchSocketSyncState_[attached] = 2U;
  };
  for (const auto& [attached, _] : socketAttachments_) {
    visit(visit, attached);
  }
  socketSyncOrderDirty_ = false;
  ++socketOrderRebuildCount_;
}

void AnimationHost::syncRigidParentTransforms(atlantis::world::BakedScene& scene) {
  if (parentEntities_.empty()) return;
  for (const auto& [entity, anim] : animators_) {
    if (anim.hasSkinBuffer || !scene.world.isValid(entity) || !parentEntities_.contains(entity)) continue;
    if (const auto cur = scene.world.get<atlantis::world::Transform>(entity); cur.isOk()) {
      (void)scene.world.set<atlantis::world::WorldMatrix>(
          entity, atlantis::world::toWorldMatrix(composeRigidWorldMatrix(scene, entity, cur.value())));
    }
  }
  for (const auto& [entity, pv] : previewOverrides_) {
    if (pv.hasSkinBuffer || !scene.world.isValid(entity) || !parentEntities_.contains(entity)) continue;
    if (const auto cur = scene.world.get<atlantis::world::Transform>(entity); cur.isOk()) {
      (void)scene.world.set<atlantis::world::WorldMatrix>(
          entity, atlantis::world::toWorldMatrix(composeRigidWorldMatrix(scene, entity, cur.value())));
    }
  }
}

void AnimationHost::syncSocketAttachments(atlantis::world::BakedScene& scene) {
  syncRigidParentTransforms(scene);
  if (socketAttachments_.empty()) return;
  if (socketSyncOrderDirty_) rebuildSocketSyncOrder();
  for (const SocketSyncEntry& item : socketSyncOrder_) {
    if (!scene.world.isValid(item.attachedEntity) || !scene.world.isValid(item.hostEntity)) continue;
    const auto sockIt = entitySockets_.find(item.hostEntity);
    if (sockIt == entitySockets_.end() || item.socketIndex >= sockIt->second.size()) continue;
    const auto pose = evaluateSocketWorldPoseEntry(scene, item.hostEntity, sockIt->second[item.socketIndex]);
    if (pose.has_value() && pose->valid) {
      (void)scene.world.set<atlantis::world::Transform>(item.attachedEntity, pose->transform);
      (void)scene.world.set<atlantis::world::WorldMatrix>(
          item.attachedEntity, atlantis::world::toWorldMatrix(pose->worldMatrix));
    }
  }
}

bool AnimationHost::stopAnimation(const atlantis::world::BakedScene& scene, const EntityGuid& entityGuid,
                                  std::optional<atlantis::world::ecs::EntityId> resolvedEntity) noexcept {
  const auto entityOpt = resolvedEntity.has_value() ? resolvedEntity : scene.entities.find(entityGuid);
  if (!entityOpt.has_value()) return false;
  if (isDrivenRigPart(*entityOpt)) {
    ATLANTIS_LOG_WARN("AnimationHost: refusing direct stopAnimation on driven rig part");
    return false;
  }
  const auto it = animators_.find(*entityOpt);
  if (it == animators_.end()) return false;
  it->second.playing = false;
  it->second.poseDriven = false;
  it->second.forceDynamicPath = false;
  it->second.poseSampleCount = 0;
  it->second.overlaySampleCount = 0;
  it->second.overlayMaskId = 0;
  it->second.overlayWeight = 0.0f;
  it->second.hasPrevClip = false;
  it->second.hasFrozenFromPose = false;
  it->second.hasFrozenFromNode = false;
  it->second.blendElapsed = 0.0f;
  it->second.blendDuration = 0.0f;
  ++it->second.poseVersion;
  if (auto cIt = driverPoseCache_.find(*entityOpt); cIt != driverPoseCache_.end()) cIt->second.valid = false;
  if (it->second.hasSkinBuffer) {
    resetFrameCountersIfNextFrame();
    markPaletteDirtyOnly();
  }
  return true;
}

void AnimationHost::stepAnimations(atlantis::world::BakedScene& scene, float deltaSeconds,
                                   EntityActivePredicate isActive, const void* userData) {
  if (animators_.empty() || !std::isfinite(deltaSeconds) || deltaSeconds < 0.0f) return;
  bool anySkinnedStepped = false;
  for (auto& [key, anim] : animators_) {
    if (!anim.playing || anim.poseDriven || !scene.world.isValid(anim.entity)) continue;
    if (isActive != nullptr && !isActive(anim.entity, userData)) continue;
    const auto resIt = meshResources_.find(anim.meshAsset);
    if (resIt == meshResources_.end() || anim.clipIndex >= resIt->second.clips.clips.size()) continue;
    const AnimationClip& clip = resIt->second.clips.clips[anim.clipIndex];
    anim.timeSeconds += deltaSeconds * anim.speed;
    if (anim.looping && clip.durationSeconds > 0.0f) {
      anim.timeSeconds = wrapAnimationTime(anim.timeSeconds, clip.durationSeconds, true);
    } else if (!anim.looping && anim.timeSeconds >= clip.durationSeconds) {
      anim.timeSeconds = clip.durationSeconds;
      anim.playing = false;
      anim.hasPrevClip = false;
      anim.hasFrozenFromPose = false;
      anim.hasFrozenFromNode = false;
      anim.blendElapsed = 0.0f;
      anim.blendDuration = 0.0f;
    }
    if (anim.hasPrevClip) {
      if (!anim.hasFrozenFromPose && !anim.hasFrozenFromNode) {
        anim.prevTimeSeconds += deltaSeconds * anim.prevSpeed;
        if (anim.prevClipIndex < resIt->second.clips.clips.size()) {
          const AnimationClip& prevClip = resIt->second.clips.clips[anim.prevClipIndex];
          anim.prevTimeSeconds = wrapAnimationTime(anim.prevTimeSeconds, prevClip.durationSeconds, anim.prevLooping);
        }
      }
      anim.blendElapsed += deltaSeconds;
      if (anim.blendElapsed >= anim.blendDuration) {
        anim.hasPrevClip = false;
        anim.hasFrozenFromPose = false;
        anim.hasFrozenFromNode = false;
        anim.blendElapsed = 0.0f;
        anim.blendDuration = 0.0f;
      }
    }
    if (anim.hasSkinBuffer) {
      ++anim.poseVersion;
      anySkinnedStepped = true;
    } else if (!previewOverrides_.contains(anim.entity)) {
      evaluateRigidAnimator(scene, resIt->second, anim);
    }
  }
  if (anySkinnedStepped) {
    if (!frameStatsExplicitlyStarted_) {
      framePoseEvaluations_ = 0;
      framePoseCacheHits_ = 0;
      paletteCompletedSinceReset_ = false;
    }
    markPaletteDirtyOnly();
  }
}

atlantis::rhi::Buffer* AnimationHost::prepareGpuPalette(atlantis::rhi::Device& device) {
  bool historyInvalidated = false;
  if (staticPaletteNeedsCompaction_) {
    compactStaticPalette();
    historyInvalidated = true;
  }
  if (animators_.empty() && previewOverrides_.empty()) return nullptr;
  if (!paletteDirty_ && jointPaletteBuffer_ != nullptr) {
    if (!prevPaletteOffsetsSynced_) {
      for (auto& [_, anim] : animators_) {
        anim.prevResolvedJointBase = anim.resolvedJointBase;
        anim.hasPrevResolvedJointBase = true;
      }
      for (auto& [_, pv] : previewOverrides_) {
        pv.prevResolvedJointBase = pv.resolvedJointBase;
        pv.hasPrevResolvedJointBase = true;
      }
      for (auto& [_, rig] : characterRigs_) {
        for (auto& part : rig.parts) {
          part.prevResolvedJointBase = part.resolvedJointBase;
          part.hasPrevResolvedJointBase = true;
        }
      }
      for (auto& [_, entry] : partSkinBindings_) {
        entry.prevResolvedJointBase = entry.resolvedJointBase;
      }
      prevPaletteOffsetsSynced_ = true;
    }
    return jointPaletteBuffer_.get();
  }

  for (auto& [meshAsset, counts] : scratchMeshCounts_) {
    counts = {};
  }
  std::uint32_t skinnedAnimatorCount = 0;
  for (const auto& [entity, anim] : animators_) {
    if (!anim.hasSkinBuffer || previewOverrides_.contains(entity)) continue;
    ++skinnedAnimatorCount;
    if (!isCrowdCacheEligible(anim, characterRigs_.contains(entity), entitySockets_.contains(entity))) {
      continue;
    }
    MeshAnimatorCounts& counts = scratchMeshCounts_[anim.meshAsset];
    if (anim.playing) {
      ++counts.playing;
    } else {
      ++counts.stopped;
    }
  }
  std::uint32_t skinnedPreviewCount = 0;
  for (const auto& [entity, pv] : previewOverrides_) {
    if (pv.hasSkinBuffer) ++skinnedPreviewCount;
  }
  if (skinnedAnimatorCount == 0 && skinnedPreviewCount == 0) {
    paletteDirty_ = false;
    return nullptr;
  }

  for (const auto& [meshAsset, counts] : scratchMeshCounts_) {
    if (counts.playing <= kCrowdPoseCacheThreshold && counts.stopped <= kCrowdPoseCacheThreshold) continue;
    if (auto it = meshResources_.find(meshAsset); it != meshResources_.end() && !it->second.crowdCache.baked) {
      bakeCrowdClipCache(it->second);
    }
  }

  std::uint32_t dynamicJointsNeeded = 0;
  auto addEntityJointDemand = [&](atlantis::world::ecs::EntityId entity, AssetId meshAsset, bool forceDynamic,
                                  const EntityAnimator* animPtr) {
    const auto resIt = meshResources_.find(meshAsset);
    if (resIt == meshResources_.end() || !resIt->second.skin.has_value()) return;
    const MeshAnimationResource& res = resIt->second;
    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      (void)ensureRigSkinBuffers(rigIt->second, device);
      dynamicJointsNeeded += static_cast<std::uint32_t>(res.skin->joints.size());
      for (const CharacterRigPart& part : rigIt->second.parts) {
        if (part.sharePrimaryPalette) continue;
        if (const auto pRes = meshResources_.find(part.meshAsset);
            pRes != meshResources_.end() && pRes->second.skin.has_value()) {
          dynamicJointsNeeded += static_cast<std::uint32_t>(pRes->second.skin->joints.size());
        }
      }
      return;
    }
    if (forceDynamic || animPtr == nullptr) {
      dynamicJointsNeeded += static_cast<std::uint32_t>(res.skin->joints.size());
      return;
    }
    const auto cntIt = scratchMeshCounts_.find(meshAsset);
    const MeshAnimatorCounts counts = (cntIt != scratchMeshCounts_.end()) ? cntIt->second : MeshAnimatorCounts{};
    if (!shouldUseStaticCrowdCache(res, *animPtr, counts, entitySockets_.contains(entity))) {
      dynamicJointsNeeded += static_cast<std::uint32_t>(res.skin->joints.size());
    }
  };
  for (const auto& [entity, anim] : animators_) {
    if (!anim.hasSkinBuffer || previewOverrides_.contains(entity)) continue;
    addEntityJointDemand(entity, anim.meshAsset, false, &anim);
  }
  for (const auto& [entity, pv] : previewOverrides_) {
    if (!pv.hasSkinBuffer) continue;
    addEntityJointDemand(entity, pv.meshAsset, true, nullptr);
  }

  const std::uint32_t staticJointCount = static_cast<std::uint32_t>(staticPaletteHost_.size());
  if (staticPaletteDirty_) historyInvalidated = true;
  if (dynamicJointsNeeded > dynamicHalfCapacityJoints_) {
    std::uint32_t nextHalf = dynamicHalfCapacityJoints_ > 0U ? dynamicHalfCapacityJoints_ : 256U;
    while (nextHalf < dynamicJointsNeeded) nextHalf *= 2U;
    dynamicHalfCapacityJoints_ = nextHalf;
    historyInvalidated = true;
  }
  const std::uint32_t totalJointsNeeded = staticJointCount + 2U * dynamicHalfCapacityJoints_;
  if (totalJointsNeeded == 0) {
    paletteDirty_ = false;
    return jointPaletteBuffer_.get();
  }

  if (!jointPaletteBuffer_ || jointPaletteCapacityJoints_ < totalJointsNeeded) {
    if (jointPaletteBuffer_ != nullptr) (void)device.waitIdle();
    std::uint32_t newCap = jointPaletteCapacityJoints_ > 0 ? jointPaletteCapacityJoints_ : kInitialJointPaletteCapacity;
    while (newCap < totalJointsNeeded) newCap *= 2U;
    auto created = device.createBuffer({
        .purpose = atlantis::rhi::BufferPurpose::Storage,
        .sizeBytes = static_cast<std::size_t>(newCap) * sizeof(SkinMatrix3x4),
        .debugName = "skin_joint_palette",
    });
    if (created.isErr() || !created.value()->mappedData()) return nullptr;
    jointPaletteBuffer_ = std::move(created.value());
    jointPaletteCapacityJoints_ = newCap;
    if (staticJointCount > 0) staticPaletteDirty_ = true;
    historyInvalidated = true;
  }

  auto* mapped = static_cast<SkinMatrix3x4*>(jointPaletteBuffer_->mappedData());
  if (staticPaletteDirty_ && staticJointCount > 0) {
    std::memcpy(mapped, staticPaletteHost_.data(), static_cast<std::size_t>(staticJointCount) * sizeof(SkinMatrix3x4));
    staticPaletteDirty_ = false;
  }

  if (historyInvalidated) {
    dynamicHalfIndex_ = 0U;
    for (auto& [_, anim] : animators_) anim.hasPrevResolvedJointBase = false;
    for (auto& [_, pv] : previewOverrides_) pv.hasPrevResolvedJointBase = false;
    for (auto& [_, rig] : characterRigs_) {
      for (auto& part : rig.parts) part.hasPrevResolvedJointBase = false;
    }
  } else {
    dynamicHalfIndex_ = 1U - dynamicHalfIndex_;
  }

  ++partBindingGeneration_;
  if (partBindingGeneration_ == 0U) {
    partSkinBindings_.clear();
    partBindingGeneration_ = 1U;
  }
  lastActiveRootCount_ = 0;
  lastCrowdCachedEntityCount_ = 0;
  lastSharedPalettePartCount_ = 0;

  std::uint32_t dynamicCursor = staticJointCount + dynamicHalfIndex_ * dynamicHalfCapacityJoints_;
  auto writeRigParts = [&](CharacterRig& rig, std::uint32_t primaryBase, std::uint32_t primaryPrevBase,
                           std::span<const std::array<float, 16>> primaryGlobals) {
    for (CharacterRigPart& part : rig.parts) {
      if (part.sharePrimaryPalette) {
        part.prevResolvedJointBase = primaryPrevBase;
        part.resolvedJointBase = primaryBase;
        part.hasPrevResolvedJointBase = true;
        partSkinBindings_[part.entity] = {part.meshAsset, primaryBase, primaryPrevBase, partBindingGeneration_};
        ++lastSharedPalettePartCount_;
      } else if (const auto pResIt = meshResources_.find(part.meshAsset);
                 pResIt != meshResources_.end() && pResIt->second.skin.has_value()) {
        const SkinAssetData& pSkin = *pResIt->second.skin;
        const std::uint32_t pJoints = static_cast<std::uint32_t>(pSkin.joints.size());
        SkinMatrix3x4* dst = mapped + dynamicCursor;
        for (std::uint32_t j = 0; j < pJoints; ++j) {
          const std::int32_t mappedIdx =
              (j < part.partToPrimaryJoint.size()) ? part.partToPrimaryJoint[j] : -1;
          if (mappedIdx >= 0 && static_cast<std::size_t>(mappedIdx) < primaryGlobals.size()) {
            const auto skinMat = mulMat4ColMajor(primaryGlobals[static_cast<std::size_t>(mappedIdx)],
                                                 pSkin.joints[j].inverseBindMatrix);
            dst[j] = packSkinMatrix3x4(skinMat);
          } else {
            dst[j] = SkinMatrix3x4{};
          }
        }
        const std::uint32_t prevPartBase =
            (part.hasPrevResolvedJointBase && !historyInvalidated) ? part.resolvedJointBase : dynamicCursor;
        part.prevResolvedJointBase = prevPartBase;
        part.resolvedJointBase = dynamicCursor;
        part.hasPrevResolvedJointBase = true;
        partSkinBindings_[part.entity] = {part.meshAsset, dynamicCursor, prevPartBase, partBindingGeneration_};
        dynamicCursor += pJoints;
      }
    }
  };

  for (auto& [entity, anim] : animators_) {
    if (!anim.hasSkinBuffer || previewOverrides_.contains(entity)) continue;
    const auto resIt = meshResources_.find(anim.meshAsset);
    if (resIt == meshResources_.end() || !resIt->second.skin.has_value() ||
        anim.clipIndex >= resIt->second.clips.clips.size()) {
      continue;
    }
    const MeshAnimationResource& res = resIt->second;

    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      const std::uint32_t primaryJointCount = static_cast<std::uint32_t>(res.skin->joints.size());
      const std::uint32_t primaryBase = dynamicCursor;
      const auto* globals = ensureDriverGlobals(entity, anim.meshAsset, res, &anim, nullptr);
      if (globals != nullptr) {
        writeSkinPaletteFromGlobals(*res.skin, *globals, mapped + primaryBase);
        ++lastActiveRootCount_;
        const std::uint32_t prevBase =
            (anim.hasPrevResolvedJointBase && !historyInvalidated) ? anim.resolvedJointBase : primaryBase;
        anim.prevResolvedJointBase = prevBase;
        anim.resolvedJointBase = primaryBase;
        anim.hasPrevResolvedJointBase = true;
        dynamicCursor += primaryJointCount;
        writeRigParts(rigIt->second, primaryBase, prevBase, *globals);
      }
      continue;
    }

    const auto cntIt = scratchMeshCounts_.find(anim.meshAsset);
    const MeshAnimatorCounts counts = (cntIt != scratchMeshCounts_.end()) ? cntIt->second : MeshAnimatorCounts{};
    if (shouldUseStaticCrowdCache(res, anim, counts, entitySockets_.contains(entity))) {
      const CrowdClipRange& range = res.crowdCache.clips[anim.clipIndex];
      const float wrapped = wrapAnimationTime(anim.timeSeconds, range.durationSeconds, anim.looping);
      const float u = (range.durationSeconds > 0.0f) ? std::clamp(wrapped / range.durationSeconds, 0.0f, 1.0f) : 0.0f;
      std::uint32_t frameIdx =
          (range.frameCount > 1U) ? static_cast<std::uint32_t>(std::lround(u * static_cast<float>(range.frameCount - 1U)))
                                  : 0U;
      if (frameIdx >= range.frameCount) frameIdx = range.frameCount - 1U;
      const std::uint32_t newBase = range.baseJointOffset + frameIdx * res.crowdCache.jointCount;
      anim.prevResolvedJointBase =
          (anim.hasPrevResolvedJointBase && !historyInvalidated) ? anim.resolvedJointBase : newBase;
      anim.resolvedJointBase = newBase;
      anim.hasPrevResolvedJointBase = true;
      ++lastCrowdCachedEntityCount_;
    } else {
      const std::uint32_t jCount = static_cast<std::uint32_t>(res.skin->joints.size());
      const auto* globals = ensureDriverGlobals(entity, anim.meshAsset, res, &anim, nullptr);
      if (globals != nullptr) {
        writeSkinPaletteFromGlobals(*res.skin, *globals, mapped + dynamicCursor);
        ++lastActiveRootCount_;
        anim.prevResolvedJointBase =
            (anim.hasPrevResolvedJointBase && !historyInvalidated) ? anim.resolvedJointBase : dynamicCursor;
        anim.resolvedJointBase = dynamicCursor;
        anim.hasPrevResolvedJointBase = true;
        dynamicCursor += jCount;
      }
    }
  }

  // Isolated absolute-time Clip Preview overrides (Spec 0276 A2 R1 / Spec 0311 R1).
  for (auto& [entity, pv] : previewOverrides_) {
    if (!pv.hasSkinBuffer) continue;
    const auto resIt = meshResources_.find(pv.meshAsset);
    if (resIt == meshResources_.end() || !resIt->second.skin.has_value()) continue;
    const MeshAnimationResource& res = resIt->second;
    const auto* globals = ensureDriverGlobals(entity, pv.meshAsset, res, nullptr, &pv);
    if (globals == nullptr) continue;
    const std::uint32_t primaryJointCount = static_cast<std::uint32_t>(res.skin->joints.size());
    const std::uint32_t primaryBase = dynamicCursor;
    writeSkinPaletteFromGlobals(*res.skin, *globals, mapped + primaryBase);
    ++lastActiveRootCount_;
    const std::uint32_t prevBase =
        (pv.hasPrevResolvedJointBase && !historyInvalidated) ? pv.resolvedJointBase : primaryBase;
    pv.prevResolvedJointBase = prevBase;
    pv.resolvedJointBase = primaryBase;
    pv.hasPrevResolvedJointBase = true;
    dynamicCursor += primaryJointCount;
    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      writeRigParts(rigIt->second, primaryBase, prevBase, *globals);
    }
  }

  paletteDirty_ = false;
  prevPaletteOffsetsSynced_ = false;
  frameStatsExplicitlyStarted_ = false;
  paletteCompletedSinceReset_ = true;
  return jointPaletteBuffer_.get();
}

void AnimationHost::captureBlendSource(const MeshAnimationResource& res, EntityAnimator& anim,
                                       float blendDurationSeconds) {
  const bool midActiveBlend =
      anim.hasPrevClip && anim.blendDuration > 0.0f && anim.blendElapsed < anim.blendDuration &&
      anim.clipIndex < res.clips.clips.size();
  if (midActiveBlend) {
    // Freeze the current blended pose once so A -> B -> C interrupts stay continuous at O(1) cost (Spec 0271 R5).
    if (res.skin.has_value()) {
      sampleCurrentSkinnedPose(res, anim, scratchBlendedPose_);
      anim.frozenFromPose = scratchBlendedPose_;
      anim.hasFrozenFromPose = !anim.frozenFromPose.empty();
      anim.hasFrozenFromNode = false;
    } else {
      NodePoseSample frozen{};
      anim.hasFrozenFromNode = sampleCurrentRigidPose(res, anim, frozen);
      if (anim.hasFrozenFromNode) anim.frozenFromNode = std::move(frozen);
      anim.hasFrozenFromPose = false;
    }
    anim.hasPrevClip = true;
    anim.blendElapsed = 0.0f;
    anim.blendDuration = blendDurationSeconds;
    return;
  }

  anim.hasPrevClip = true;
  anim.prevClipIndex = anim.clipIndex;
  anim.prevTimeSeconds = anim.timeSeconds;
  anim.prevSpeed = anim.speed;
  anim.prevLooping = anim.looping;
  anim.hasFrozenFromPose = false;
  anim.hasFrozenFromNode = false;
  anim.blendElapsed = 0.0f;
  anim.blendDuration = blendDurationSeconds;
}

void AnimationHost::sampleCurrentSkinnedPose(const MeshAnimationResource& res, const EntityAnimator& anim,
                                             std::vector<JointPoseTrs>& outPose) {
  auto applyOverlayIfActive = [&](std::vector<JointPoseTrs>& targetPose) {
    if (!anim.poseDriven || anim.overlaySampleCount == 0U || anim.overlayWeight <= 1e-6f) return;
    std::span<const float> maskWeights{};
    if (anim.overlayMaskId != 0U) {
      const auto maskIt = boneMasks_.find(anim.overlayMaskId);
      if (maskIt == boneMasks_.end()) return;
      maskWeights = maskIt->second;
    }
    std::array<std::span<const JointPoseTrs>, kMaxOverlayPoseSamples> oSpans{};
    std::array<float, kMaxOverlayPoseSamples> oWeights{};
    std::uint32_t oValid = 0;
    for (std::uint32_t i = 0; i < anim.overlaySampleCount && i < kMaxOverlayPoseSamples; ++i) {
      const AnimationPoseSample& s = anim.overlaySamples[i];
      if (s.weight <= 0.0f || s.clipIndex >= res.clips.clips.size()) continue;
      initializeBindPose(*res.skin, scratchOverlayPoses_[oValid]);
      sampleSkinClip(res.clips.clips[s.clipIndex], s.timeSeconds, s.looping, scratchOverlayPoses_[oValid]);
      oSpans[oValid] = scratchOverlayPoses_[oValid];
      oWeights[oValid] = s.weight;
      ++oValid;
    }
    if (oValid == 0U) return;
    if (oValid == 1U) {
      scratchOverlayBlended_ = scratchOverlayPoses_[0];
    } else {
      blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>>(oSpans.data(), oValid),
                          std::span<const float>(oWeights.data(), oValid), scratchOverlayBlended_);
    }
    scratchLayerBase_ = targetPose;
    applyMaskedSkinPoseOverlay(scratchLayerBase_, scratchOverlayBlended_, maskWeights, anim.overlayWeight, targetPose);
  };

  if (anim.poseDriven && anim.poseSampleCount > 0U) {
    if (anim.poseSampleCount == 1U) {
      const AnimationPoseSample& s = anim.poseSamples[0];
      initializeBindPose(*res.skin, outPose);
      if (s.clipIndex < res.clips.clips.size()) {
        sampleSkinClip(res.clips.clips[s.clipIndex], s.timeSeconds, s.looping, outPose);
      }
      applyOverlayIfActive(outPose);
      return;
    }
    std::array<std::span<const JointPoseTrs>, kMaxAnimationPoseSamples> spans{};
    std::array<float, kMaxAnimationPoseSamples> weights{};
    std::uint32_t valid = 0;
    for (std::uint32_t i = 0; i < anim.poseSampleCount && i < kMaxAnimationPoseSamples; ++i) {
      const AnimationPoseSample& s = anim.poseSamples[i];
      if (s.weight <= 0.0f || s.clipIndex >= res.clips.clips.size()) continue;
      initializeBindPose(*res.skin, scratchMultiPoses_[valid]);
      sampleSkinClip(res.clips.clips[s.clipIndex], s.timeSeconds, s.looping, scratchMultiPoses_[valid]);
      spans[valid] = scratchMultiPoses_[valid];
      weights[valid] = s.weight;
      ++valid;
    }
    if (valid > 0U) {
      blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>>(spans.data(), valid),
                          std::span<const float>(weights.data(), valid), outPose);
      applyOverlayIfActive(outPose);
      return;
    }
  }
  const AnimationClip& clip = res.clips.clips[anim.clipIndex];
  initializeBindPose(*res.skin, scratchPose_);
  sampleSkinClip(clip, anim.timeSeconds, anim.looping, scratchPose_);
  if (anim.hasPrevClip && anim.blendDuration > 0.0f) {
    const float alpha = std::clamp(anim.blendElapsed / anim.blendDuration, 0.0f, 1.0f);
    if (anim.hasFrozenFromPose && anim.frozenFromPose.size() == scratchPose_.size()) {
      blendSkinPoses(anim.frozenFromPose, scratchPose_, alpha, outPose);
      return;
    }
    if (anim.prevClipIndex < res.clips.clips.size()) {
      initializeBindPose(*res.skin, scratchPrevPose_);
      sampleSkinClip(res.clips.clips[anim.prevClipIndex], anim.prevTimeSeconds, anim.prevLooping, scratchPrevPose_);
      blendSkinPoses(scratchPrevPose_, scratchPose_, alpha, outPose);
      return;
    }
  }
  outPose = scratchPose_;
}

bool AnimationHost::sampleCurrentRigidPose(const MeshAnimationResource& res, const EntityAnimator& anim,
                                           NodePoseSample& outNode) {
  // Multi-sample weighted blending for pose-driven rigid entities (N03).
  if (anim.poseDriven && anim.poseSampleCount > 0U) {
    std::array<JointPoseTrs, kMaxAnimationPoseSamples> trsSamples{};
    std::array<std::span<const JointPoseTrs>, kMaxAnimationPoseSamples> spans{};
    std::array<float, kMaxAnimationPoseSamples> weights{};
    std::uint32_t valid = 0U;
    bool anyT = false, anyR = false, anyS = false;
    std::string nodeName;
    for (std::uint32_t i = 0; i < anim.poseSampleCount && i < kMaxAnimationPoseSamples; ++i) {
      const AnimationPoseSample& s = anim.poseSamples[i];
      if (s.weight <= 0.0f || s.clipIndex >= res.clips.clips.size()) continue;
      sampleSceneNodeClip(res.clips.clips[s.clipIndex], s.timeSeconds, s.looping, scratchNodeSamples_);
      if (scratchNodeSamples_.empty()) continue;
      const NodePoseSample& sample = scratchNodeSamples_.front();
      if (valid == 0U) nodeName = sample.nodeName;
      trsSamples[valid] = sample.trs;
      spans[valid] = std::span<const JointPoseTrs>(&trsSamples[valid], 1U);
      weights[valid] = s.weight;
      anyT |= sample.hasTranslation;
      anyR |= sample.hasRotation;
      anyS |= sample.hasScale;
      ++valid;
    }
    if (valid == 0U) return false;
    outNode = NodePoseSample{};
    outNode.nodeName = std::move(nodeName);
    outNode.hasTranslation = anyT;
    outNode.hasRotation = anyR;
    outNode.hasScale = anyS;
    if (valid == 1U) {
      outNode.trs = trsSamples[0];
    } else {
      blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>>(spans.data(), valid),
                          std::span<const float>(weights.data(), valid), scratchBlendedPose_);
      if (scratchBlendedPose_.empty()) return false;
      outNode.trs = scratchBlendedPose_[0];
    }
    if (anim.overlaySampleCount > 0U && anim.overlayWeight > 1e-6f) {
      std::array<JointPoseTrs, kMaxOverlayPoseSamples> oTrs{};
      std::array<std::span<const JointPoseTrs>, kMaxOverlayPoseSamples> oSpans{};
      std::array<float, kMaxOverlayPoseSamples> oWeights{};
      std::uint32_t oValid = 0U;
      for (std::uint32_t i = 0; i < anim.overlaySampleCount && i < kMaxOverlayPoseSamples; ++i) {
        const AnimationPoseSample& s = anim.overlaySamples[i];
        if (s.weight <= 0.0f || s.clipIndex >= res.clips.clips.size()) continue;
        sampleSceneNodeClip(res.clips.clips[s.clipIndex], s.timeSeconds, s.looping, scratchPrevNodeSamples_);
        if (scratchPrevNodeSamples_.empty()) continue;
        const NodePoseSample& sample = scratchPrevNodeSamples_.front();
        oTrs[oValid] = sample.trs;
        oSpans[oValid] = std::span<const JointPoseTrs>(&oTrs[oValid], 1U);
        oWeights[oValid] = s.weight;
        outNode.hasTranslation |= sample.hasTranslation;
        outNode.hasRotation |= sample.hasRotation;
        outNode.hasScale |= sample.hasScale;
        ++oValid;
      }
      if (oValid > 0U) {
        JointPoseTrs overlayPose = oTrs[0];
        if (oValid > 1U) {
          blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>>(oSpans.data(), oValid),
                              std::span<const float>(oWeights.data(), oValid), scratchOverlayBlended_);
          if (!scratchOverlayBlended_.empty()) overlayPose = scratchOverlayBlended_[0];
        }
        const JointPoseTrs fromArr[1] = {outNode.trs};
        const JointPoseTrs toArr[1] = {overlayPose};
        blendSkinPoses(fromArr, toArr, std::clamp(anim.overlayWeight, 0.0f, 1.0f), scratchBlendedPose_);
        if (!scratchBlendedPose_.empty()) outNode.trs = scratchBlendedPose_[0];
      }
    }
    return true;
  }

  const AnimationClip& clip = res.clips.clips[anim.clipIndex];
  sampleSceneNodeClip(clip, anim.timeSeconds, anim.looping, scratchNodeSamples_);
  if (scratchNodeSamples_.empty()) return false;
  outNode = scratchNodeSamples_.front();
  if (anim.hasPrevClip && anim.blendDuration > 0.0f) {
    const float alpha = std::clamp(anim.blendElapsed / anim.blendDuration, 0.0f, 1.0f);
    if (anim.hasFrozenFromNode) {
      const JointPoseTrs fromArr[1] = {anim.frozenFromNode.trs};
      const JointPoseTrs toArr[1] = {outNode.trs};
      blendSkinPoses(fromArr, toArr, alpha, scratchBlendedPose_);
      if (!scratchBlendedPose_.empty()) outNode.trs = scratchBlendedPose_[0];
      outNode.hasTranslation |= anim.frozenFromNode.hasTranslation;
      outNode.hasRotation |= anim.frozenFromNode.hasRotation;
      outNode.hasScale |= anim.frozenFromNode.hasScale;
      return true;
    }
    if (anim.prevClipIndex < res.clips.clips.size()) {
      sampleSceneNodeClip(res.clips.clips[anim.prevClipIndex], anim.prevTimeSeconds, anim.prevLooping,
                          scratchPrevNodeSamples_);
      if (!scratchPrevNodeSamples_.empty()) {
        const JointPoseTrs fromArr[1] = {scratchPrevNodeSamples_.front().trs};
        const JointPoseTrs toArr[1] = {outNode.trs};
        blendSkinPoses(fromArr, toArr, alpha, scratchBlendedPose_);
        if (!scratchBlendedPose_.empty()) outNode.trs = scratchBlendedPose_[0];
      }
    }
  }
  return true;
}

std::array<float, 16> AnimationHost::composeRigidWorldMatrix(
    const atlantis::world::BakedScene& scene, atlantis::world::ecs::EntityId entity,
    const atlantis::world::Transform& localTransform) const noexcept {
  std::array<float, 16> worldM = composeWorldMatrixColumnMajor(localTransform);
  auto parentIt = parentEntities_.find(entity);
  if (parentIt == parentEntities_.end()) return worldM;
  atlantis::world::ecs::EntityId cur = parentIt->second;
  for (std::uint32_t depth = 0U; depth < 32U && scene.world.isValid(cur); ++depth) {
    const auto grandIt = parentEntities_.find(cur);
    if (grandIt == parentEntities_.end()) {
      if (const auto wm = scene.world.get<atlantis::world::WorldMatrix>(cur); wm.isOk()) {
        return mulMat4ColMajor(atlantis::world::toColumnMajor(wm.value()), worldM);
      }
      if (const auto pt = scene.world.get<atlantis::world::Transform>(cur); pt.isOk()) {
        return mulMat4ColMajor(composeWorldMatrixColumnMajor(pt.value()), worldM);
      }
      break;
    }
    if (const auto pt = scene.world.get<atlantis::world::Transform>(cur); pt.isOk()) {
      worldM = mulMat4ColMajor(composeWorldMatrixColumnMajor(pt.value()), worldM);
    }
    cur = grandIt->second;
  }
  return worldM;
}

void AnimationHost::evaluateRigidAnimator(atlantis::world::BakedScene& scene, const MeshAnimationResource& res,
                                          const EntityAnimator& anim) {
  NodePoseSample sample{};
  if (!sampleCurrentRigidPose(res, anim, sample)) return;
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
        anim.entity, atlantis::world::toWorldMatrix(composeRigidWorldMatrix(scene, anim.entity, t)));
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

PreviewSampleOutcome AnimationHost::sampleClipPreview(atlantis::world::BakedScene& scene, atlantis::rhi::Device& device,
                                                      const PreviewSampleRequest& req) {
  PreviewSampleOutcome out;
  out.sessionId = req.sessionId;
  out.documentRevision = req.documentRevision;
  out.requestSeq = req.requestSeq;
  if (!std::isfinite(req.absoluteTimeSeconds)) return out;

  atlantis::world::ecs::EntityId entity{};
  AssetId meshAsset = 0;
  MeshAnimationResource* res = mutableResourceForEntity(scene, req.entityGuid, req.resolvedEntity, &entity, &meshAsset);
  if (res == nullptr) return out;
  if (isDrivenRigPart(entity)) {
    ATLANTIS_LOG_WARN("AnimationHost: refusing direct sampleClipPreview on driven rig part");
    return out;
  }

  // Discard stale out-of-order preview requests for the same session (Spec 0276 A2 R1).
  if (req.sessionId != 0) {
    if (const auto prevIt = previewOverrides_.find(entity);
        prevIt != previewOverrides_.end() && prevIt->second.sessionId == req.sessionId) {
      if (req.documentRevision < prevIt->second.documentRevision ||
          (req.documentRevision == prevIt->second.documentRevision && req.requestSeq < prevIt->second.requestSeq)) {
        out.staleDiscarded = true;
        return out;
      }
    }
  }

  std::uint32_t clipIndex = 0;
  float duration = 0.0f;
  if (!req.bindPose) {
    bool found = false;
    if (!req.clipId.empty()) {
      for (std::uint32_t i = 0; i < res->clipIds.size() && i < res->clips.clips.size(); ++i) {
        if (res->clipIds[i] == req.clipId) {
          clipIndex = i;
          found = true;
          break;
        }
      }
    } else if (!req.clipName.empty()) {
      std::uint32_t matches = 0;
      for (std::uint32_t i = 0; i < res->clips.clips.size(); ++i) {
        if (res->clips.clips[i].name == req.clipName) {
          clipIndex = i;
          ++matches;
        }
      }
      found = (matches == 1u);
    }
    if (!found) return out;
    duration = res->clips.clips[clipIndex].durationSeconds;
  }

  if (res->skin.has_value()) {
    if (!ensureMeshSkinBuffer(*res, device)) return out;
    if (const auto rigIt = characterRigs_.find(entity); rigIt != characterRigs_.end()) {
      if (!ensureRigSkinBuffers(rigIt->second, device)) return out;
    }
  }

  PreviewOverride& pv = previewOverrides_[entity];
  if (!res->skin.has_value() && !pv.savedRigidTransform.has_value()) {
    if (auto cur = scene.world.get<atlantis::world::Transform>(entity); cur.isOk()) {
      pv.savedRigidTransform = cur.value();
    }
  }
  pv.entity = entity;
  pv.meshAsset = meshAsset;
  pv.clipIndex = clipIndex;
  pv.absoluteTimeSeconds = req.bindPose ? 0.0f : wrapAnimationTime(req.absoluteTimeSeconds, duration, req.looping);
  pv.looping = req.looping;
  pv.bindPose = req.bindPose;
  pv.hasSkinBuffer = res->skin.has_value() && res->skinBuffer != nullptr;
  pv.sessionId = req.sessionId;
  pv.documentRevision = req.documentRevision;
  pv.requestSeq = req.requestSeq;
  pv.poseVersion = ++nextPreviewPoseVersion_;

  out.sampledTimeSeconds = pv.absoluteTimeSeconds;
  out.normalizedTime = (duration > 0.0f && !req.bindPose) ? std::clamp(pv.absoluteTimeSeconds / duration, 0.0f, 1.0f) : 0.0f;

  if (res->skin.has_value()) {
    resetFrameCountersIfNextFrame();
    const auto* globals = ensureDriverGlobals(entity, meshAsset, *res, nullptr, &pv);
    if (globals != nullptr) {
      out.jointWorldPositions.reserve(globals->size());
      out.jointParents.reserve(res->skin->joints.size());
      for (std::size_t j = 0; j < res->skin->joints.size() && j < globals->size(); ++j) {
        out.jointWorldPositions.push_back({(*globals)[j][12], (*globals)[j][13], (*globals)[j][14]});
        out.jointParents.push_back(res->skin->joints[j].parentIndex);
      }
    }
    markPaletteDirtyOnly();
  } else if (auto cur = scene.world.get<atlantis::world::Transform>(entity); cur.isOk()) {
    atlantis::world::Transform t = pv.savedRigidTransform.value_or(cur.value());
    if (!req.bindPose) {
      sampleSceneNodeClip(res->clips.clips[clipIndex], pv.absoluteTimeSeconds, req.looping, scratchNodeSamples_);
      if (!scratchNodeSamples_.empty()) {
        const NodePoseSample& s = scratchNodeSamples_.front();
        if (s.hasTranslation) t.localPosition = {s.trs.translation[0], s.trs.translation[1], s.trs.translation[2]};
        if (s.hasRotation) {
          const auto e = quaternionToEulerYxz(s.trs.rotation);
          t.localEulerAnglesRadians = {e[0], e[1], e[2]};
        }
        if (s.hasScale) t.localScale = {s.trs.scale[0], s.trs.scale[1], s.trs.scale[2]};
      }
    }
    (void)scene.world.set<atlantis::world::Transform>(entity, t);
    (void)scene.world.set<atlantis::world::WorldMatrix>(
        entity, atlantis::world::toWorldMatrix(composeRigidWorldMatrix(scene, entity, t)));
  }

  out.ok = true;
  return out;
}

void AnimationHost::clearClipPreview(atlantis::world::BakedScene& scene,
                                     atlantis::world::ecs::EntityId entity) noexcept {
  const auto it = previewOverrides_.find(entity);
  if (it == previewOverrides_.end()) return;
  if (it->second.savedRigidTransform.has_value() && scene.world.isValid(entity)) {
    const auto t = *it->second.savedRigidTransform;
    (void)scene.world.set<atlantis::world::Transform>(entity, t);
    (void)scene.world.set<atlantis::world::WorldMatrix>(
        entity, atlantis::world::toWorldMatrix(composeRigidWorldMatrix(scene, entity, t)));
  }
  const bool wasSkinned = it->second.hasSkinBuffer;
  previewOverrides_.erase(it);
  if (auto cIt = driverPoseCache_.find(entity); cIt != driverPoseCache_.end()) cIt->second.valid = false;
  if (auto anIt = animators_.find(entity); anIt != animators_.end()) ++anIt->second.poseVersion;
  if (wasSkinned) {
    if (animators_.empty() && previewOverrides_.empty()) partSkinBindings_.clear();
    resetFrameCountersIfNextFrame();
    markPaletteDirtyOnly();
  } else if (const auto animIt = animators_.find(entity); animIt != animators_.end()) {
    if (const auto resIt = meshResources_.find(animIt->second.meshAsset); resIt != meshResources_.end()) {
      evaluateRigidAnimator(scene, resIt->second, animIt->second);
    }
  }
}

void AnimationHost::clearAllClipPreviews(atlantis::world::BakedScene& scene) noexcept {
  std::vector<atlantis::world::ecs::EntityId> keys;
  keys.reserve(previewOverrides_.size());
  for (const auto& [entity, _] : previewOverrides_) keys.push_back(entity);
  for (const auto entity : keys) clearClipPreview(scene, entity);
}

}  // namespace atlantis::runtime
