#include <atlantis/physics/physics_batch.h>

#include "snapshot_and_digest.h"

#include <atomic>
#include <condition_variable>
#include <functional>
#include <mutex>
#include <thread>
#include <vector>

namespace atlantis::physics {

struct PhysicsWorldBatch::Impl {
  std::thread::id ownerThread = std::this_thread::get_id();
  std::uint32_t resolvedWorkerThreads = 0u;
  std::vector<std::unique_ptr<PhysicsWorld>> worlds;

  // Persistent worker pool woken per batch operation (zero per-tick thread creation; ADR 0395 D4).
  std::mutex poolMutex;
  std::condition_variable workCv;
  std::condition_variable doneCv;
  std::vector<std::thread> workers;
  std::uint64_t dispatchGeneration = 0u;
  std::uint32_t activeWorkers = 0u;
  std::uint32_t taskItemCount = 0u;
  std::atomic<std::uint32_t> nextItemIndex{0u};
  std::function<void(std::uint32_t)> taskFn;
  bool shutdown = false;

  [[nodiscard]] bool isOwnerThread() const noexcept { return std::this_thread::get_id() == ownerThread; }

  void startWorkers(std::uint32_t count) {
    resolvedWorkerThreads = count;
    if (count == 0u) return;
    workers.reserve(count);
    for (std::uint32_t i = 0u; i < count; ++i) {
      workers.emplace_back([this]() { workerLoop(); });
    }
  }

  void workerLoop() {
    std::uint64_t seenGen = 0u;
    for (;;) {
      {
        std::unique_lock<std::mutex> lock(poolMutex);
        workCv.wait(lock, [&]() { return shutdown || dispatchGeneration != seenGen; });
        if (shutdown) return;
        seenGen = dispatchGeneration;
      }

      const std::uint32_t count = taskItemCount;
      for (;;) {
        const std::uint32_t idx = nextItemIndex.fetch_add(1u, std::memory_order_relaxed);
        if (idx >= count) break;
        taskFn(idx);
      }

      {
        std::lock_guard<std::mutex> lock(poolMutex);
        if (--activeWorkers == 0u) {
          doneCv.notify_one();
        }
      }
    }
  }

  void runParallelFor(std::uint32_t count, const std::function<void(std::uint32_t)>& fn) {
    if (count == 0u) return;
    if (workers.empty() || count == 1u) {
      for (std::uint32_t i = 0u; i < count; ++i) {
        fn(i);
      }
      return;
    }

    {
      std::lock_guard<std::mutex> lock(poolMutex);
      taskFn = fn;
      taskItemCount = count;
      nextItemIndex.store(0u, std::memory_order_relaxed);
      activeWorkers = static_cast<std::uint32_t>(workers.size());
      ++dispatchGeneration;
    }
    workCv.notify_all();

    std::unique_lock<std::mutex> lock(poolMutex);
    doneCv.wait(lock, [&]() { return activeWorkers == 0u; });
    taskFn = nullptr;
  }

  ~Impl() {
    if (!workers.empty()) {
      {
        std::lock_guard<std::mutex> lock(poolMutex);
        shutdown = true;
      }
      workCv.notify_all();
      for (std::thread& t : workers) {
        if (t.joinable()) t.join();
      }
      workers.clear();
    }
    worlds.clear();
  }
};

PhysicsWorldBatch::PhysicsWorldBatch(std::unique_ptr<Impl> impl) noexcept : impl_(std::move(impl)) {}
PhysicsWorldBatch::~PhysicsWorldBatch() = default;
PhysicsWorldBatch::PhysicsWorldBatch(PhysicsWorldBatch&&) noexcept = default;
PhysicsWorldBatch& PhysicsWorldBatch::operator=(PhysicsWorldBatch&&) noexcept = default;

Result<std::unique_ptr<PhysicsWorldBatch>, PhysicsError> PhysicsWorldBatch::create(
    const PhysicsBatchConfig& config) {
  using R = Result<std::unique_ptr<PhysicsWorldBatch>, PhysicsError>;
  if (!isPhysicsBackendAvailable()) {
    return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable,
                               "Native Jolt Physics backend is not enabled in this build."});
  }
  if (config.worldCount == 0u || config.worldCount > kMaxPhysicsBatchWorlds) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "PhysicsBatchConfig.worldCount must be in [1, 256]."});
  }
  std::uint32_t resolvedWorkers = 0u;
  if (!detail::resolveWorkerThreadCount(config.batchWorkerThreads, kMaxPhysicsBatchWorkers, resolvedWorkers)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "PhysicsBatchConfig.batchWorkerThreads must be in [0, 16] or kAutoPhysicsWorkerThreads."});
  }

  // Force single-threaded JobSystem per batch world to prevent nested thread oversubscription (ADR 0395 D4).
  PhysicsWorldConfig perWorldCfg = config.worldConfig;
  perWorldCfg.workerThreadCount = 0u;

  auto impl = std::make_unique<Impl>();
  impl->ownerThread = std::this_thread::get_id();
  impl->worlds.reserve(config.worldCount);
  for (std::uint32_t i = 0u; i < config.worldCount; ++i) {
    auto w = PhysicsWorld::create(perWorldCfg);
    if (!w.isOk()) {
      return R::Err(w.error());
    }
    impl->worlds.push_back(std::move(w.value()));
  }
  impl->startWorkers(resolvedWorkers);
  return R::Ok(std::unique_ptr<PhysicsWorldBatch>(new PhysicsWorldBatch(std::move(impl))));
}

std::uint32_t PhysicsWorldBatch::worldCount() const noexcept {
  return impl_ ? static_cast<std::uint32_t>(impl_->worlds.size()) : 0u;
}

std::uint32_t PhysicsWorldBatch::workerThreadCount() const noexcept {
  return impl_ ? impl_->resolvedWorkerThreads : 0u;
}

PhysicsWorld* PhysicsWorldBatch::world(std::uint32_t index) noexcept {
  if (!impl_ || index >= impl_->worlds.size()) return nullptr;
  return impl_->worlds[index].get();
}

const PhysicsWorld* PhysicsWorldBatch::world(std::uint32_t index) const noexcept {
  if (!impl_ || index >= impl_->worlds.size()) return nullptr;
  return impl_->worlds[index].get();
}

Result<std::uint32_t, PhysicsError> PhysicsWorldBatch::stepBatch(float fixedDt,
                                                                 std::uint64_t tickIndex,
                                                                 std::span<const std::uint8_t> activeMask) {
  using R = Result<std::uint32_t, PhysicsError>;
  if (!impl_) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorldBatch is moved-from."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "stepBatch must be called on the batch owner thread."});
  }
  const std::uint32_t count = static_cast<std::uint32_t>(impl_->worlds.size());
  if (!activeMask.empty() && activeMask.size() != count) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "stepBatch activeMask size must be empty or equal to worldCount."});
  }

  std::vector<std::uint8_t> stepped(count, 0u);
  std::vector<PhysicsError> errors(count);
  std::vector<std::uint8_t> hasError(count, 0u);

  impl_->runParallelFor(count, [&](std::uint32_t idx) {
    if (!activeMask.empty() && activeMask[idx] == 0u) return;
    auto res = impl_->worlds[idx]->stepFromBatchWorker(fixedDt, tickIndex);
    if (!res.isOk()) {
      errors[idx] = res.error();
      hasError[idx] = 1u;
    } else {
      stepped[idx] = 1u;
    }
  });

  std::uint32_t steppedCount = 0u;
  for (std::uint32_t i = 0u; i < count; ++i) {
    if (hasError[i] != 0u) {
      return R::Err(errors[i]);
    }
    steppedCount += stepped[i];
  }
  return R::Ok(steppedCount);
}

Result<std::uint32_t, PhysicsError> PhysicsWorldBatch::computeDigests(std::span<std::uint64_t> outDigests) const {
  using R = Result<std::uint32_t, PhysicsError>;
  if (!impl_) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorldBatch is moved-from."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "computeDigests must be called on the batch owner thread."});
  }
  const std::uint32_t count = static_cast<std::uint32_t>(impl_->worlds.size());
  if (outDigests.size() < count) {
    return R::Err(PhysicsError{PhysicsErrorCode::BufferTooSmall,
                               "computeDigests output span is smaller than worldCount."});
  }

  std::vector<PhysicsError> errors(count);
  std::vector<std::uint8_t> hasError(count, 0u);

  impl_->runParallelFor(count, [&](std::uint32_t idx) {
    auto res = impl_->worlds[idx]->computeStateDigestFromBatchWorker();
    if (!res.isOk()) {
      errors[idx] = res.error();
      hasError[idx] = 1u;
    } else {
      outDigests[idx] = res.value();
    }
  });

  for (std::uint32_t i = 0u; i < count; ++i) {
    if (hasError[i] != 0u) {
      return R::Err(errors[i]);
    }
  }
  return R::Ok(count);
}

Result<std::uint32_t, PhysicsError> PhysicsWorldBatch::restoreSnapshots(
    std::span<const std::span<const std::uint8_t>> snapshots) {
  using R = Result<std::uint32_t, PhysicsError>;
  if (!impl_) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorldBatch is moved-from."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(
        PhysicsError{PhysicsErrorCode::Refused, "restoreSnapshots must be called on the batch owner thread."});
  }
  const std::uint32_t count = static_cast<std::uint32_t>(impl_->worlds.size());
  const bool broadcast = (snapshots.size() == 1u);
  if (!broadcast && snapshots.size() != count) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "restoreSnapshots count must be 1 (broadcast) or equal to worldCount."});
  }
  // Pre-validate every non-empty snapshot envelope AND every target world's topologyHash on owner thread before mutating any world.
  std::vector<std::uint64_t> expectedTopologyHashes(snapshots.size(), 0u);
  for (std::size_t i = 0u; i < snapshots.size(); ++i) {
    if (snapshots[i].empty()) continue;
    auto info = inspectSnapshot(snapshots[i]);
    if (!info.isOk()) return R::Err(info.error());
    expectedTopologyHashes[i] = info.value().topologyHash;
  }
  for (std::uint32_t idx = 0u; idx < count; ++idx) {
    const std::size_t snapIdx = broadcast ? 0u : static_cast<std::size_t>(idx);
    if (snapshots[snapIdx].empty()) continue;
    if (impl_->worlds[idx]->computeTopologyHashForBatch() != expectedTopologyHashes[snapIdx]) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "APSN snapshot topologyHash mismatch on batch world " + std::to_string(idx) + "."});
    }
  }

  std::vector<std::uint8_t> restored(count, 0u);
  std::vector<PhysicsError> errors(count);
  std::vector<std::uint8_t> hasError(count, 0u);

  impl_->runParallelFor(count, [&](std::uint32_t idx) {
    const std::span<const std::uint8_t> blob = broadcast ? snapshots[0] : snapshots[idx];
    if (blob.empty()) return;
    auto res = impl_->worlds[idx]->restoreSnapshotFromBatchWorker(blob);
    if (!res.isOk()) {
      errors[idx] = res.error();
      hasError[idx] = 1u;
    } else {
      restored[idx] = 1u;
    }
  });

  std::uint32_t restoredCount = 0u;
  for (std::uint32_t i = 0u; i < count; ++i) {
    if (hasError[i] != 0u) return R::Err(errors[i]);
    restoredCount += restored[i];
  }
  return R::Ok(restoredCount);
}

}  // namespace atlantis::physics
