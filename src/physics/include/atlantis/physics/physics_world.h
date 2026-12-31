#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <memory>
#include <span>
#include <vector>

namespace atlantis::physics {

// Reports whether native Jolt Physics support was compiled into this binary.
[[nodiscard]] bool isPhysicsBackendAvailable() noexcept;

// Returns the deterministic build fingerprint stamped into derived .aphysshape blobs (Jolt commit, precision, layer schema).
[[nodiscard]] std::uint64_t physicsShapeCacheFingerprint() noexcept;

// Cooks CPU geometry (ConvexHull, TriangleMesh, HeightField, Compound) into a versioned .aphysshape binary blob.
[[nodiscard]] Result<std::vector<std::uint8_t>, PhysicsError> cookShapeToBlob(const ShapeCookDesc& desc);

// Validates magic, schema version, Jolt fingerprint, and payload integrity of an .aphysshape binary blob.
[[nodiscard]] Result<ShapeBlobInfo, PhysicsError> inspectShapeBlob(std::span<const std::uint8_t> blob);

// Returns static build-level Jolt determinism provenance (workerThreadCount = 0; Spec 0361 R3).
[[nodiscard]] PhysicsDeterminismInfo queryBuildDeterminismInfo();

// Validates header magic, format version, bounds, and 64-bit payload checksum of an APSN v1 snapshot blob.
[[nodiscard]] Result<SnapshotInfo, PhysicsError> inspectSnapshot(std::span<const std::uint8_t> snapshot);

class PhysicsWorldBatch;

// Independent deterministic 3D physics world backed privately by Jolt Physics (ADR 0378 D2, ADR 0382).
// All calls on a given PhysicsWorld instance must execute on its owning thread.
class PhysicsWorld {
 public:
  [[nodiscard]] static Result<std::unique_ptr<PhysicsWorld>, PhysicsError> create(
      const PhysicsWorldConfig& config);

  ~PhysicsWorld();
  PhysicsWorld(const PhysicsWorld&) = delete;
  PhysicsWorld& operator=(const PhysicsWorld&) = delete;
  PhysicsWorld(PhysicsWorld&&) noexcept;
  PhysicsWorld& operator=(PhysicsWorld&&) noexcept;

  [[nodiscard]] std::uint32_t worldId() const noexcept;
  [[nodiscard]] const PhysicsWorldConfig& config() const noexcept;

  // P0 atomic command batch (preserved verbatim for C ABI v1.34).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> applyCommands(
      std::span<const PhysicsCommand> commands,
      std::span<BodyHandle> outHandles = {},
      std::uint32_t* outFailedIndex = nullptr);

  // P1 atomic command batch supporting Kinematic, Sphere/Capsule, 32-bit filtering, CCD, AddForce, SetVelocity, MoveKinematic.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> applyCommandsV2(
      std::span<const PhysicsCommandV2> commands,
      std::span<BodyHandle> outHandles = {},
      std::uint32_t* outFailedIndex = nullptr);

  // P2 atomic command batch adding LocalCenter (origin vs COM), valid shape scaling, and cooked ShapeHandle bodies (Spec 0350 R1).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> applyCommandsV3(
      std::span<const PhysicsCommandV3> commands,
      std::span<BodyHandle> outHandles = {},
      std::uint32_t* outFailedIndex = nullptr);

  // Restores a validated .aphysshape blob into a world-owned Jolt shape handle (released via destroyShape or ~PhysicsWorld).
  [[nodiscard]] Result<ShapeHandle, PhysicsError> createShapeFromBlob(std::span<const std::uint8_t> blob);

  // Releases a world-owned cooked shape handle (existing live bodies retain their Jolt ShapeRefC until destroyed).
  [[nodiscard]] Result<bool, PhysicsError> destroyShape(ShapeHandle shape);

  // Returns the world-space center of mass of a live body (distinct from Entity Origin when LocalCenter != 0 or asymmetric Compound).
  [[nodiscard]] Result<std::array<float, 3>, PhysicsError> getBodyCenterOfMass(BodyHandle handle) const;

  // Extracts deterministic, bounded world-space debug wireframe segments from live Jolt shapes/bodies (zero GPU/RHI coupling).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> extractDebugSegments(
      const DebugDrawOptions& options,
      std::span<DebugLineSegment> outSegments,
      std::uint32_t* outRequired = nullptr) const;

  // Advances simulation by one fixed step; enforces single execution per strictly advancing tickIndex.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> step(float fixedDt, std::uint64_t tickIndex);

  // Copies deterministic handle-sorted changed body states without re-simulating; returns BufferTooSmall with *outRequired if undersized.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readChanges(
      std::span<BodyState> outStates,
      std::uint32_t* outRequired = nullptr) const;

  // Copies deterministic Exit-before-Enter sorted contact & trigger events from the latest step without re-simulating.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readEvents(
      std::span<PhysicsEvent> outEvents,
      std::uint32_t* outRequired = nullptr) const;

  // Executes deterministic batched spatial queries (Raycast, Overlap, ShapeCast); returns BufferTooSmall with *outRequiredHits if undersized.
  [[nodiscard]] Result<std::uint32_t, PhysicsError> queryBatch(
      std::span<const PhysicsQuery> queries,
      std::span<PhysicsQueryHit> outHits,
      std::span<PhysicsQueryRange> outRanges = {},
      std::uint32_t* outRequiredHits = nullptr) const;

  // P3 CharacterVirtual lifecycle, batched controls, immediate teleport & handle-sorted state readback (Spec 0354 R1 / ADR 0388).
  [[nodiscard]] Result<CharacterHandle, PhysicsError> createCharacter(const CharacterCreateDesc& desc);
  [[nodiscard]] Result<bool, PhysicsError> destroyCharacter(CharacterHandle handle);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> setCharacterControls(
      std::span<const CharacterControlInput> controls,
      std::uint32_t* outFailedIndex = nullptr);
  [[nodiscard]] Result<bool, PhysicsError> teleportCharacter(const CharacterTeleportDesc& teleport);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readCharacterStates(
      std::span<CharacterState> outStates,
      std::uint32_t* outRequired = nullptr) const;

  // P4-A two-body joint lifecycle, batched runtime motor/limit controls & handle-sorted state readback (Spec 0356 R1 / ADR 0390).
  [[nodiscard]] Result<JointHandle, PhysicsError> createJoint(const JointCreateDesc& desc);
  [[nodiscard]] Result<bool, PhysicsError> destroyJoint(JointHandle handle);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> setJointControls(
      std::span<const JointControlInput> controls,
      std::uint32_t* outFailedIndex = nullptr);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readJointStates(
      std::span<JointState> outStates,
      std::uint32_t* outRequired = nullptr) const;

  // P4-B articulated JPH::Ragdoll lifecycle, mode/pose drive, impulse & index-ordered pose readback (Spec 0359 R1 / ADR 0393 D1).
  [[nodiscard]] Result<RagdollHandle, PhysicsError> createRagdoll(const RagdollCreateDesc& desc);
  [[nodiscard]] Result<bool, PhysicsError> destroyRagdoll(RagdollHandle handle);
  [[nodiscard]] Result<bool, PhysicsError> setRagdollControl(const RagdollControlInput& control);
  [[nodiscard]] Result<bool, PhysicsError> addRagdollImpulse(RagdollHandle handle,
                                                             std::int32_t partIndex,
                                                             const std::array<float, 3>& impulse);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readRagdollPoses(
      RagdollHandle handle,
      std::span<RagdollPartState> outStates,
      std::uint32_t* outRequired = nullptr) const;

  // P4-B JPH::VehicleConstraint + WheeledVehicleController lifecycle, batched controls & state readback (Spec 0359 R2 / ADR 0393 D2).
  [[nodiscard]] Result<VehicleHandle, PhysicsError> createVehicle(const VehicleCreateDesc& desc);
  [[nodiscard]] Result<bool, PhysicsError> destroyVehicle(VehicleHandle handle);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> setVehicleControls(
      std::span<const VehicleControlInput> controls,
      std::uint32_t* outFailedIndex = nullptr);
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readVehicleStates(
      std::span<VehicleState> outStates,
      std::uint32_t* outRequired = nullptr) const;
  [[nodiscard]] Result<std::uint32_t, PhysicsError> readVehicleWheelStates(
      VehicleHandle handle,
      std::span<VehicleWheelState> outWheels,
      std::uint32_t* outRequired = nullptr) const;

  // P5 determinism provenance, canonical padding-free 64-bit FNV-1a state digest, and APSN v1 snapshots (Spec 0361 R2-R3).
  [[nodiscard]] PhysicsDeterminismInfo getDeterminismInfo() const;
  [[nodiscard]] Result<std::uint64_t, PhysicsError> computeStateDigest() const;
  [[nodiscard]] Result<std::uint32_t, PhysicsError> saveSnapshot(
      std::span<std::uint8_t> outBuffer,
      std::uint32_t* outRequiredBytes = nullptr) const;
  [[nodiscard]] Result<bool, PhysicsError> restoreSnapshot(std::span<const std::uint8_t> snapshot);

  [[nodiscard]] PhysicsWorldStats stats() const noexcept;

 private:
  friend class PhysicsWorldBatch;
  struct Impl;
  explicit PhysicsWorld(std::unique_ptr<Impl> impl) noexcept;

  // Internal batch worker hooks invoked strictly while PhysicsWorldBatch's owner thread waits synchronously (ADR 0395 D4).
  [[nodiscard]] Result<std::uint32_t, PhysicsError> stepFromBatchWorker(float fixedDt, std::uint64_t tickIndex);
  [[nodiscard]] Result<bool, PhysicsError> restoreSnapshotFromBatchWorker(std::span<const std::uint8_t> snapshot);
  [[nodiscard]] Result<std::uint64_t, PhysicsError> computeStateDigestFromBatchWorker() const;
  [[nodiscard]] std::uint64_t computeTopologyHashForBatch() const noexcept;

  std::unique_ptr<Impl> impl_;
};

}  // namespace atlantis::physics
