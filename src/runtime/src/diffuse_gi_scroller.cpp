#include "diffuse_gi_scroller.h"

#include "diffuse_gi_voxelizer.h"

namespace atlantis::runtime::detail {

AsyncDiffuseGiScroller::~AsyncDiffuseGiScroller() {
  {
    std::lock_guard<std::mutex> lock(mutex_);
    stop_ = true;
    pending_.reset();
    completed_.reset();
  }
  cv_.notify_all();
  doneCv_.notify_all();
  if (worker_.joinable()) worker_.join();
}

void AsyncDiffuseGiScroller::request(std::shared_ptr<const StaticVoxelSceneCache> cache,
                                     std::array<float, 3> targetCenter, bool snapCenter,
                                     std::uint64_t sceneGeneration, std::uint64_t uploadRevision) {
  if (!cache || !cache->meshes) return;
  {
    std::lock_guard<std::mutex> lock(mutex_);
    if (stop_) return;
    if (sceneGeneration > activeGeneration_) {
      activeGeneration_ = sceneGeneration;
      completed_.reset();
    } else if (sceneGeneration < activeGeneration_) {
      return;
    }
    pending_ = Request{std::move(cache), targetCenter, snapCenter, sceneGeneration, uploadRevision};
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
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::pollCompleted(
    std::uint64_t activeSceneGeneration) {
  std::lock_guard<std::mutex> lock(mutex_);
  if (!completed_) return std::nullopt;
  if (completed_->sceneGeneration != activeSceneGeneration) {
    completed_.reset();
    return std::nullopt;
  }
  auto out = std::move(*completed_);
  completed_.reset();
  return out;
}

std::optional<atlantis::renderer::SceneSurfaceCacheUpload> AsyncDiffuseGiScroller::waitAndTake(
    std::uint64_t activeSceneGeneration) {
  std::unique_lock<std::mutex> lock(mutex_);
  doneCv_.wait(lock, [&] { return stop_ || (!pending_.has_value() && !inFlight_); });
  if (!completed_ || completed_->sceneGeneration != activeSceneGeneration) {
    completed_.reset();
    return std::nullopt;
  }
  auto out = std::move(*completed_);
  completed_.reset();
  return out;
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
    Request req{};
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

    auto result = recenterVoxelScene(*req.cache, req.targetCenter, req.sceneGeneration, req.uploadRevision,
                                     req.snapCenter);

    {
      std::lock_guard<std::mutex> lock(mutex_);
      inFlight_ = false;
      if (!stop_ && req.sceneGeneration == activeGeneration_ && result.refusal.empty() && !result.bomWords.empty()) {
        completed_ = std::move(result);
      }
    }
    doneCv_.notify_all();
  }
}

}  // namespace atlantis::runtime::detail
