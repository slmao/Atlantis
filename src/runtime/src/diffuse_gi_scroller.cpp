#include "diffuse_gi_scroller.h"

#include "diffuse_gi_voxelizer.h"

#include <algorithm>
#include <cmath>

namespace atlantis::runtime::detail {

AsyncDiffuseGiScroller::~AsyncDiffuseGiScroller() {
  {
    std::lock_guard<std::mutex> lock(mutex_);
    stop_ = true;
    pending_.reset();
    completed_.reset();
    completedFar_.reset();
    completedFarField_.reset();
  }
  cv_.notify_all();
  doneCv_.notify_all();
  if (worker_.joinable()) worker_.join();
}

void AsyncDiffuseGiScroller::request(std::shared_ptr<const StaticVoxelSceneCache> cache,
                                     std::array<float, 3> targetCenter, bool snapCenter,
                                     std::uint64_t sceneGeneration, std::uint64_t uploadRevision) {
  requestCascades(CascadeRequest{
      .cache = std::move(cache),
      .updateNear = true,
      .nearTargetCenter = targetCenter,
      .nearSnapCenter = snapCenter,
      .nearUploadRevision = uploadRevision,
      .updateFar = false,
      .sceneGeneration = sceneGeneration,
  });
}

void AsyncDiffuseGiScroller::requestCascades(CascadeRequest req) {
  if (!req.cache || !req.cache->meshes || (!req.updateNear && !req.updateFar && !req.updateFarField)) return;
  {
    std::lock_guard<std::mutex> lock(mutex_);
    if (stop_) return;
    if (req.sceneGeneration > activeGeneration_) {
      activeGeneration_ = req.sceneGeneration;
      completed_.reset();
      completedFar_.reset();
      completedFarField_.reset();
    } else if (req.sceneGeneration < activeGeneration_) {
      return;
    }
    if (pending_.has_value() && pending_->sceneGeneration == req.sceneGeneration) {
      pending_->cache = std::move(req.cache);
      if (req.updateNear) {
        const bool sameCenter = pending_->updateNear &&
                                std::fabs(pending_->nearTargetCenter[0] - req.nearTargetCenter[0]) <= 1e-4f &&
                                std::fabs(pending_->nearTargetCenter[1] - req.nearTargetCenter[1]) <= 1e-4f &&
                                std::fabs(pending_->nearTargetCenter[2] - req.nearTargetCenter[2]) <= 1e-4f &&
                                pending_->nearSnapCenter == req.nearSnapCenter;
        if (sameCenter && pending_->hasNearDirtyBounds && req.hasNearDirtyBounds) {
          pending_->nearGeometryDirty |= req.nearGeometryDirty;
          pending_->nearMaterialDirty |= req.nearMaterialDirty;
          for (std::size_t a = 0; a < 3U; ++a) {
            pending_->nearDirtyMin[a] = std::min(pending_->nearDirtyMin[a], req.nearDirtyMin[a]);
            pending_->nearDirtyMax[a] = std::max(pending_->nearDirtyMax[a], req.nearDirtyMax[a]);
          }
        } else if (!pending_->updateNear && req.hasNearDirtyBounds) {
          pending_->nearGeometryDirty = req.nearGeometryDirty;
          pending_->nearMaterialDirty = req.nearMaterialDirty;
          pending_->hasNearDirtyBounds = true;
          pending_->nearDirtyMin = req.nearDirtyMin;
          pending_->nearDirtyMax = req.nearDirtyMax;
        } else {
          pending_->hasNearDirtyBounds = false;
          pending_->nearGeometryDirty = true;
        }
        pending_->updateNear = true;
        pending_->nearTargetCenter = req.nearTargetCenter;
        pending_->nearSnapCenter = req.nearSnapCenter;
        pending_->nearUploadRevision = req.nearUploadRevision;
      }
      if (req.updateFar) {
        pending_->updateFar = true;
        pending_->farTargetCenter = req.farTargetCenter;
        pending_->farSnapCenter = req.farSnapCenter;
        pending_->farUploadRevision = req.farUploadRevision;
      }
      if (req.updateFarField) {
        pending_->updateFarField = true;
        pending_->farFieldFocusXZ = req.farFieldFocusXZ;
        pending_->farFieldUploadRevision = req.farFieldUploadRevision;
      }
    } else {
      pending_ = std::move(req);
    }
    if (!worker_.joinable()) {
      worker_ = std::thread(&AsyncDiffuseGiScroller::workerLoop, this);
    }
  }
  cv_.notify_one();
}

void AsyncDiffuseGiScroller::invalidate(std::uint64_t activeSceneGeneration) {
  std::lock_guard<std::mutex> lock(mutex_);
  if (activeSceneGeneration > activeGeneration_) activeGeneration_ = activeSceneGeneration;
  if (pending_ && pending_->sceneGeneration < activeGeneration_) pending_.reset();
  if (completed_ && completed_->sceneGeneration < activeGeneration_) completed_.reset();
  if (completedFar_ && completedFar_->sceneGeneration < activeGeneration_) completedFar_.reset();
  if (completedFarField_ && completedFarField_->sceneGeneration < activeGeneration_) completedFarField_.reset();
  if (seededNearState_ && seededNearState_->sceneGeneration < activeGeneration_) seededNearState_.reset();
}

void AsyncDiffuseGiScroller::seedNearState(const atlantis::renderer::SceneSurfaceCacheUpload& initialUpload) {
  if (initialUpload.bomWords.empty() || !initialUpload.refusal.empty()) return;
  IncrementalNearVoxelState seeded{};
  seeded.captureFrom(initialUpload);
  std::lock_guard<std::mutex> lock(mutex_);
  if (seeded.sceneGeneration >= activeGeneration_) {
    activeGeneration_ = seeded.sceneGeneration;
    seededNearState_ = std::move(seeded);
  }
}

AsyncDiffuseGiScroller::CompletedBatch AsyncDiffuseGiScroller::pollCompletedBatch(
    std::uint64_t activeSceneGeneration) {
  std::lock_guard<std::mutex> lock(mutex_);
  CompletedBatch batch{};
  if (completed_) {
    if (completed_->sceneGeneration == activeSceneGeneration) batch.near = std::move(*completed_);
    completed_.reset();
  }
  if (completedFar_) {
    if (completedFar_->sceneGeneration == activeSceneGeneration) batch.far = std::move(completedFar_);
    completedFar_.reset();
  }
  if (completedFarField_) {
    if (completedFarField_->sceneGeneration == activeSceneGeneration) batch.farField = std::move(completedFarField_);
    completedFarField_.reset();
  }
  return batch;
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::pollCompleted(
    std::uint64_t activeSceneGeneration) {
  auto batch = pollCompletedBatch(activeSceneGeneration);
  if (batch.near && batch.far) batch.near->farCascade = std::move(batch.far);
  if (batch.near && batch.farField) batch.near->farField = std::move(batch.farField);
  return std::move(batch.near);
}

AsyncDiffuseGiScroller::CompletedBatch AsyncDiffuseGiScroller::waitAndTakeBatch(
    std::uint64_t activeSceneGeneration) {
  std::unique_lock<std::mutex> lock(mutex_);
  doneCv_.wait(lock, [&] { return stop_ || (!pending_.has_value() && !inFlight_); });
  CompletedBatch batch{};
  if (completed_) {
    if (completed_->sceneGeneration == activeSceneGeneration) batch.near = std::move(*completed_);
    completed_.reset();
  }
  if (completedFar_) {
    if (completedFar_->sceneGeneration == activeSceneGeneration) batch.far = std::move(completedFar_);
    completedFar_.reset();
  }
  if (completedFarField_) {
    if (completedFarField_->sceneGeneration == activeSceneGeneration) batch.farField = std::move(completedFarField_);
    completedFarField_.reset();
  }
  return batch;
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::waitAndTake(
    std::uint64_t activeSceneGeneration) {
  auto batch = waitAndTakeBatch(activeSceneGeneration);
  if (batch.near && batch.far) batch.near->farCascade = std::move(batch.far);
  if (batch.near && batch.farField) batch.near->farField = std::move(batch.farField);
  return std::move(batch.near);
}

bool AsyncDiffuseGiScroller::hasPendingOrInFlight() const noexcept {
  std::lock_guard<std::mutex> lock(mutex_);
  return pending_.has_value() || inFlight_;
}

bool AsyncDiffuseGiScroller::workerStarted() const noexcept {
  std::lock_guard<std::mutex> lock(mutex_);
  return worker_.joinable();
}

void AsyncDiffuseGiScroller::workerLoop() {
  for (;;) {
    CascadeRequest req{};
    std::optional<IncrementalNearVoxelState> seeded;
    {
      std::unique_lock<std::mutex> lock(mutex_);
      cv_.wait(lock, [&] { return stop_ || pending_.has_value(); });
      if (stop_) return;
      req = std::move(*pending_);
      pending_.reset();
      if (seededNearState_) {
        seeded = std::move(seededNearState_);
        seededNearState_.reset();
      }
      if (req.sceneGeneration < activeGeneration_) {
        doneCv_.notify_all();
        continue;
      }
      inFlight_ = true;
    }
    if (seeded) workerNearState_ = std::move(*seeded);
    if (workerNearState_.sceneGeneration != req.sceneGeneration) workerNearState_.reset();

    std::optional<atlantis::renderer::SceneSurfaceCacheUpload> nearRes;
    if (req.updateNear) {
      if (req.hasNearDirtyBounds) {
        nearRes = updateIncrementalNearVoxelScene(workerNearState_, *req.cache, req.nearTargetCenter,
                                                  req.nearSnapCenter, req.sceneGeneration, req.nearUploadRevision,
                                                  req.nearGeometryDirty, req.nearMaterialDirty, req.nearDirtyMin,
                                                  req.nearDirtyMax);
      } else {
        nearRes = recenterVoxelScene(*req.cache, req.nearTargetCenter, req.sceneGeneration, req.nearUploadRevision,
                                     req.nearSnapCenter);
        if (nearRes && nearRes->refusal.empty() && !nearRes->bomWords.empty()) {
          workerNearState_.captureFrom(*nearRes);
        }
      }
    }
    std::shared_ptr<atlantis::renderer::SceneSurfaceCacheUpload> farRes;
    if (req.updateFar && req.cache->hasFarCascade) {
      auto built = recenterVoxelScene(*req.cache, req.farTargetCenter, req.sceneGeneration, req.farUploadRevision,
                                      req.farSnapCenter, &req.cache->baseFarConfig);
      if (built.refusal.empty() && !built.bomWords.empty()) {
        farRes = std::make_shared<atlantis::renderer::SceneSurfaceCacheUpload>(std::move(built));
      }
    }

    std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> farFieldRes;
    if (req.updateFarField && req.cache->farFieldScrollable) {
      farFieldRes = recenterFarFieldSkyGi(*req.cache, req.farFieldFocusXZ, req.sceneGeneration,
                                          req.farFieldUploadRevision);
    }

    {
      std::lock_guard<std::mutex> lock(mutex_);
      inFlight_ = false;
      if (!stop_ && req.sceneGeneration == activeGeneration_) {
        if (farRes) completedFar_ = farRes;
        if (farFieldRes) completedFarField_ = farFieldRes;
        if (nearRes && nearRes->refusal.empty() && !nearRes->bomWords.empty()) {
          if (completedFar_ && completedFar_->sceneGeneration == activeGeneration_) {
            nearRes->farCascade = completedFar_;
          }
          if (completedFarField_ && completedFarField_->sceneGeneration == activeGeneration_) {
            nearRes->farField = completedFarField_;
          }
          completed_ = std::move(*nearRes);
        } else {
          if (farRes && completed_ && completed_->sceneGeneration == activeGeneration_) {
            completed_->farCascade = farRes;
          }
          if (farFieldRes && completed_ && completed_->sceneGeneration == activeGeneration_) {
            completed_->farField = farFieldRes;
          }
        }
      }
    }
    doneCv_.notify_all();
  }
}

}  // namespace atlantis::runtime::detail
