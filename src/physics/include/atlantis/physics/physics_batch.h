#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/physics/physics_world.h>
#include <atlantis/result.h>

#include <cstdint>
#include <memory>
#include <span>

namespace atlantis::physics {

// Inter-world parallel arena owning 1..256 independent single-threaded PhysicsWorld instances (Spec 0361 R4 / ADR 0395 D4).
// All external calls must execute on the batch owner thread; batch workers join before stepBatch/restoreSnapshots return.
class PhysicsWorldBatch {
 public:
  [[nodiscard]] static Result<std::unique_ptr<PhysicsWorldBatch>, PhysicsError> create(
      const PhysicsBatchConfig& config);

  ~PhysicsWorldBatch();
  PhysicsWorldBatch(const PhysicsWorldBatch&) = delete;
  PhysicsWorldBatch& operator=(const PhysicsWorldBatch&) = delete;
  PhysicsWorldBatch(PhysicsWorldBatch&&) noexcept;
  PhysicsWorldBatch& operator=(PhysicsWorldBatch&&) noexcept;

  [[nodiscard]] std::uint32_t worldCount() const noexcept;
  [[nodiscard]] std::uint32_t workerThreadCount() const noexcept;

  // Returns a non-owning pointer to world[index], valid for the lifetime of this batch.
  [[nodiscard]] PhysicsWorld* world(std::uint32_t index) noexcept;
  [[nodiscard]] const PhysicsWorld* world(std::uint32_t index) const noexcept;

  // Advances all (or activeMask[i] != 0) worlds by one fixed step; returns number of worlds stepped.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> stepBatch(
      float fixedDt,
      std::uint64_t tickIndex,
      std::span<const std::uint8_t> activeMask = {});

  // Computes canonical 64-bit FNV-1a state digests for every world in [0, worldCount()).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> computeDigests(std::span<std::uint64_t> outDigests) const;

  // Restores APSN v1 snapshots across worlds in parallel (empty span skips world[i]; single-entry broadcast supported if snapshots.size() == 1).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> restoreSnapshots(
      std::span<const std::span<const std::uint8_t>> snapshots);

 private:
  struct Impl;
  explicit PhysicsWorldBatch(std::unique_ptr<Impl> impl) noexcept;

  std::unique_ptr<Impl> impl_;
};

}  // namespace atlantis::physics
