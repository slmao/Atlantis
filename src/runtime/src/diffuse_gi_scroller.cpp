#include "diffuse_gi_scroller.h"

#include "diffuse_gi_voxelizer.h"

namespace atlantis::runtime::detail {

AsyncDiffuseGiScroller::~AsyncDiffuseGiScroller() {
  {
    std::lock_guard<std::mutex> lock(mutex_);
    stop_ = true;
    pending_.reset();
    completed_.reset();
    completedFar_.reset();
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
  if (!req.cache || !req.cache->meshes || (!req.updateNear && !req.updateFar)) return;
  {
    std::lock_guard<std::mutex> lock(mutex_);
    if (stop_) return;
    if (req.sceneGeneration > activeGeneration_) {
      activeGeneration_ = req.sceneGeneration;
      completed_.reset();
      completedFar_.reset();
    } else if (req.sceneGeneration < activeGeneration_) {
      return;
    }
    if (pending_.has_value() && pending_->sceneGeneration == req.sceneGeneration) {
      pending_->cache = std::move(req.cache);
      if (req.updateNear) {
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
  return batch;
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::pollCompleted(
    std::uint64_t activeSceneGeneration) {
  auto batch = pollCompletedBatch(activeSceneGeneration);
  if (batch.near && batch.far) batch.near->farCascade = std::move(batch.far);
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
  return batch;
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::waitAndTake(
    std::uint64_t activeSceneGeneration) {
  auto batch = waitAndTakeBatch(activeSceneGeneration);
  if (batch.near && batch.far) batch.near->farCascade = std::move(batch.far);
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
    {
      std::unique_lock<std::mutex> lock(mutex_);
      cv_.wait(lock, [&] { return stop_ || pending_.has_value(); });
      if (stop_) return;
      req = std::move(*pending_);
      pending_.reset();
      if (req.sceneGeneration < activeGeneration_) {
        doneCv_.notify_all();
        continue;
      }
      inFlight_ = true;
    }

    std::optional<atlantis::renderer::SceneSurfaceCacheUpload> nearRes;
    if (req.updateNear) {
      nearRes = recenterVoxelScene(*req.cache, req.nearTargetCenter, req.sceneGeneration, req.nearUploadRevision,
                                   req.nearSnapCenter);
    }
    std::shared_ptr<atlantis::renderer::SceneSurfaceCacheUpload> farRes;
    if (req.updateFar && req.cache->hasFarCascade) {
      auto built = recenterVoxelScene(*req.cache, req.farTargetCenter, req.sceneGeneration, req.farUploadRevision,
                                      req.farSnapCenter, &req.cache->baseFarConfig);
      if (built.refusal.empty() && !built.bomWords.empty()) {
        farRes = std::make_shared<atlantis::renderer::SceneSurfaceCacheUpload>(std::move(built));
      }
    }

    {
      std::lock_guard<std::mutex> lock(mutex_);
      inFlight_ = false;
      if (!stop_ && req.sceneGeneration == activeGeneration_) {
        if (farRes) completedFar_ = farRes;
        if (nearRes && nearRes->refusal.empty() && !nearRes->bomWords.empty()) {
          if (completedFar_ && completedFar_->sceneGeneration == activeGeneration_) {
            nearRes->farCascade = completedFar_;
          }
          completed_ = std::move(*nearRes);
        } else if (farRes && completed_ && completed_->sceneGeneration == activeGeneration_) {
          completed_->farCascade = farRes;
        }
      }
    }
    doneCv_.notify_all();
  }
}

}  // namespace atlantis::runtime::detail
