#pragma once

#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/runtime/scene_load.h>

#include <array>
#include <condition_variable>
#include <cstdint>
#include <memory>
#include <mutex>
#include <optional>
#include <thread>

namespace atlantis::runtime::detail {

// Spec 0270 / ADR 0307 D1: Pure-CPU background worker for scrolling & dynamic GI re-voxelization (ADR-0004).
// Lazily spawns one worker thread on first request; Legacy mode never instantiates or starts it.
class AsyncDiffuseGiScroller {
 public:
  AsyncDiffuseGiScroller() = default;
  ~AsyncDiffuseGiScroller();

  AsyncDiffuseGiScroller(const AsyncDiffuseGiScroller&) = delete;
  AsyncDiffuseGiScroller& operator=(const AsyncDiffuseGiScroller&) = delete;

  // Non-blocking submit: coalesces rapid requests into a single latest slot.
  void request(std::shared_ptr<const StaticVoxelSceneCache> cache, std::array<float, 3> targetCenter,
               bool snapCenter, std::uint64_t sceneGeneration, std::uint64_t uploadRevision);

  // Discards any pending or completed work for prior scene generations.
  void invalidate(std::uint64_t activeSceneGeneration);

  // Non-blocking poll for completed upload matching activeSceneGeneration.
  [[nodiscard]] std::optional<atlantis::renderer::SceneSurfaceCacheUpload> pollCompleted(
      std::uint64_t activeSceneGeneration);

  // Blocking drain for deterministic offline capture (RuntimeApplication::captureImage()).
  [[nodiscard]] std::optional<atlantis::renderer::SceneSurfaceCacheUpload> waitAndTake(
      std::uint64_t activeSceneGeneration);

  [[nodiscard]] bool hasPendingOrInFlight() const noexcept;
  [[nodiscard]] bool workerStarted() const noexcept;

 private:
  struct Request {
    std::shared_ptr<const StaticVoxelSceneCache> cache;
    std::array<float, 3> targetCenter{0.0f, 0.0f, 0.0f};
    bool snapCenter = true;
    std::uint64_t sceneGeneration = 0;
    std::uint64_t uploadRevision = 0;
  };

  void workerLoop();

  mutable std::mutex mutex_;
  std::condition_variable cv_;
  std::condition_variable doneCv_;
  std::thread worker_;
  bool stop_ = false;
  bool inFlight_ = false;
  std::uint64_t activeGeneration_ = 0;
  std::optional<Request> pending_;
  std::optional<atlantis::renderer::SceneSurfaceCacheUpload> completed_;
};

}  // namespace atlantis::runtime::detail
