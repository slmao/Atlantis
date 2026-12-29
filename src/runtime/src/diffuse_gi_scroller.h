#pragma once

#include "diffuse_gi_voxelizer.h"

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
  // Spec 0284 R3: independent Near / Far cascade scroll request on the single existing worker thread.
  struct CascadeRequest {
    std::shared_ptr<const StaticVoxelSceneCache> cache;
    bool updateNear = true;
    std::array<float, 3> nearTargetCenter{0.0f, 0.0f, 0.0f};
    bool nearSnapCenter = true;
    std::uint64_t nearUploadRevision = 0;
    // Spec 0340 / ADR 0374: optional dirty-column incremental update metadata (unset -> full Near rebuild).
    bool nearGeometryDirty = true;
    bool nearMaterialDirty = false;
    bool hasNearDirtyBounds = false;
    std::array<float, 3> nearDirtyMin{0.0f, 0.0f, 0.0f};
    std::array<float, 3> nearDirtyMax{0.0f, 0.0f, 0.0f};
    bool updateFar = false;
    std::array<float, 3> farTargetCenter{0.0f, 0.0f, 0.0f};
    bool farSnapCenter = true;
    std::uint64_t farUploadRevision = 0;
    bool updateFarField = false;
    std::array<float, 2> farFieldFocusXZ{0.0f, 0.0f};
    std::uint64_t farFieldUploadRevision = 0;
    std::uint64_t sceneGeneration = 0;
  };

  struct CompletedBatch {
    std::optional<atlantis::renderer::SceneSurfaceCacheUpload> near;
    std::shared_ptr<atlantis::renderer::SceneSurfaceCacheUpload> far;
    std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> farField;
    [[nodiscard]] bool empty() const noexcept { return !near.has_value() && !far && !farField; }
  };

  AsyncDiffuseGiScroller() = default;
  ~AsyncDiffuseGiScroller();

  AsyncDiffuseGiScroller(const AsyncDiffuseGiScroller&) = delete;
  AsyncDiffuseGiScroller& operator=(const AsyncDiffuseGiScroller&) = delete;

  // Non-blocking submit: coalesces rapid Near and/or Far requests into a single latest slot without dropping either.
  void request(std::shared_ptr<const StaticVoxelSceneCache> cache, std::array<float, 3> targetCenter,
               bool snapCenter, std::uint64_t sceneGeneration, std::uint64_t uploadRevision);
  void requestCascades(CascadeRequest req);

  // Discards any pending or completed work for prior scene generations.
  void invalidate(std::uint64_t activeSceneGeneration);

  // Seeds worker's retained Near incremental state right after initial scene load so the first edit is incremental.
  void seedNearState(const atlantis::renderer::SceneSurfaceCacheUpload& initialUpload);

  // Non-blocking poll for completed upload(s) matching activeSceneGeneration.
  [[nodiscard]] std::optional<atlantis::renderer::SceneSurfaceCacheUpload> pollCompleted(
      std::uint64_t activeSceneGeneration);
  [[nodiscard]] CompletedBatch pollCompletedBatch(std::uint64_t activeSceneGeneration);

  // Blocking drain for deterministic offline capture (RuntimeApplication::captureImage()).
  [[nodiscard]] std::optional<atlantis::renderer::SceneSurfaceCacheUpload> waitAndTake(
      std::uint64_t activeSceneGeneration);
  [[nodiscard]] CompletedBatch waitAndTakeBatch(std::uint64_t activeSceneGeneration);

  [[nodiscard]] bool hasPendingOrInFlight() const noexcept;
  [[nodiscard]] bool workerStarted() const noexcept;

 private:
  void workerLoop();

  mutable std::mutex mutex_;
  std::condition_variable cv_;
  std::condition_variable doneCv_;
  std::thread worker_;
  bool stop_ = false;
  bool inFlight_ = false;
  std::uint64_t activeGeneration_ = 0;
  std::optional<CascadeRequest> pending_;
  std::optional<atlantis::renderer::SceneSurfaceCacheUpload> completed_;
  std::shared_ptr<atlantis::renderer::SceneSurfaceCacheUpload> completedFar_;
  std::shared_ptr<atlantis::renderer::FarFieldSkyGiData> completedFarField_;
  std::optional<IncrementalNearVoxelState> seededNearState_;
  IncrementalNearVoxelState workerNearState_;
};

}  // namespace atlantis::runtime::detail
